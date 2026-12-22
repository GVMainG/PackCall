using System.Data.Common;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Repositories;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class CampaignStartRollbackPostgresTests : PostgresTestBase
{
    private const string EmailOperator = "EmailMockAgnostic";
    private const string TelegramOperator = "telegram-bot";
    private const string ExistingDeliveryOperator = "previous-telegram";
    private const string RejectBackfill =
        "ALTER TABLE deliveries ADD CONSTRAINT reject_start_backfill CHECK (operator IS NULL)";

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SecondRouteAlreadyPinned_RollsBackStartAndAllowsRetry(bool externalTransaction)
    {
        var id = await CreateDraftAsync();
        await using var db = CreateContext();
        var repository = CreateRepository(db);
        await using var transaction = await BeginOwnerTransactionAsync(db, id, externalTransaction);
        var before = await ReadSnapshotAsync(db, id);
        var start = await ReadForStartAsync(db, id);

        Assert.False(await repository.TryStartAsync(start, CampaignStatus.Draft,
            [(ContactChannel.Email, EmailOperator), (ContactChannel.Telegram, "other-telegram")], default));

        await AssertRolledBackAsync(db, transaction, id, before);
        await AssertCanRetryAsync(db, repository, id);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliveryBackfillFails_RollsBackStartAndPreservesOriginalError(bool externalTransaction)
    {
        var id = await CreateDraftAsync();
        await using var db = CreateContext();
        var repository = CreateRepository(db);
        await db.Database.ExecuteSqlRawAsync(RejectBackfill);
        await using var transaction = await BeginOwnerTransactionAsync(db, id, externalTransaction);
        var before = await ReadSnapshotAsync(db, id);
        var start = await ReadForStartAsync(db, id);

        var error = await Assert.ThrowsAsync<PostgresException>(() => repository.TryStartAsync(
            start, CampaignStatus.Draft, [(ContactChannel.Email, EmailOperator)], default));
        Assert.Equal(PostgresErrorCodes.CheckViolation, error.SqlState);
        Assert.Equal("reject_start_backfill", error.ConstraintName);

        if (transaction is null)
        {
            await AssertRolledBackAsync(db, transaction, id, before);
        }
        else
        {
            Assert.Equal(before, await ReadSnapshotAsync(db, id));
            await transaction.CreateSavepointAsync("owner_retry");
        }

        await db.Database.ExecuteSqlRawAsync("ALTER TABLE deliveries DROP CONSTRAINT reject_start_backfill");
        await AssertCanRetryAsync(db, repository, id);

        if (transaction is not null)
        {
            // Отменяем только успешный повтор, чтобы проверить фиксацию исходного состояния владельцем.
            await transaction.RollbackToSavepointAsync("owner_retry");
            await transaction.ReleaseSavepointAsync("owner_retry");
            await AssertRolledBackAsync(db, transaction, id, before);
        }
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SavepointCleanupFailure_PreservesPrimaryErrorWhenPresent(bool backfillFails)
    {
        var id = await CreateDraftAsync();
        var cleanupError = new InvalidOperationException("Savepoint release failed");
        await using var db = CreateContext(new FailSavepointRelease(cleanupError));
        var repository = CreateRepository(db);
        if (backfillFails)
            await db.Database.ExecuteSqlRawAsync(RejectBackfill);
        await using var transaction = await db.Database.BeginTransactionAsync();
        var start = await ReadForStartAsync(db, id);

        var error = await Record.ExceptionAsync(() => repository.TryStartAsync(
            start, CampaignStatus.Draft, [(ContactChannel.Email, EmailOperator)], default));

        if (backfillFails)
        {
            var primary = Assert.IsType<PostgresException>(error);
            Assert.Equal(PostgresErrorCodes.CheckViolation, primary.SqlState);
            Assert.Same(cleanupError, primary.Data["CampaignStartSavepointCleanupException"]);
        }
        else
        {
            Assert.Same(cleanupError, error);
        }
    }

    [PostgresTheory]
    [InlineData(false, "UPDATE campaigns AS ")]
    [InlineData(true, "UPDATE campaigns AS ")]
    [InlineData(false, "UPDATE deliveries AS delivery")]
    [InlineData(true, "UPDATE deliveries AS delivery")]
    public async Task CancellationAfterWrite_RollsBackStartAndAllowsRetry(bool externalTransaction, string commandPrefix)
    {
        var id = await CreateDraftAsync();
        using var request = new CancellationTokenSource();
        await using var db = CreateContext(new CancelAfterWrite(request, commandPrefix));
        var repository = CreateRepository(db);
        await using var transaction = await BeginOwnerTransactionAsync(db, id, externalTransaction);
        var before = await ReadSnapshotAsync(db, id);
        var start = await ReadForStartAsync(db, id);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => repository.TryStartAsync(
            start, CampaignStatus.Draft, [(ContactChannel.Email, EmailOperator)], request.Token));
        Assert.Equal(request.Token, error.CancellationToken);

        if (transaction is null)
        {
            await AssertRolledBackAsync(db, transaction, id, before);
        }
        else
        {
            Assert.Equal(before, await ReadSnapshotAsync(db, id));
            Assert.Equal(1, await db.Campaigns.Where(campaign => campaign.Id == id)
                .ExecuteUpdateAsync(setters => setters.SetProperty(campaign => campaign.MessageText, "Owner change after cancellation")));
            var ownerSnapshot = await ReadSnapshotAsync(db, id);
            await transaction.CommitAsync();
            await using var observer = CreateContext();
            var owner = await observer.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
            Assert.Equal(("Owner change", "Owner change after cancellation"), (owner.Name, owner.MessageText));
            Assert.Equal(ownerSnapshot, await ReadSnapshotAsync(observer, id));
        }

        Assert.Equal(1, await db.Deliveries.Where(row => row.CampaignId == id && row.Channel == ContactChannel.Telegram)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Operator, ExistingDeliveryOperator)));
        await AssertCanRetryAsync(db, repository, id, ExistingDeliveryOperator);
        var afterRetry = await ReadSnapshotAsync(db, id);
        await using var scope = _provider!.CreateAsyncScope();
        var repeated = await GetCampaignService(scope).StartCampaignAsync(id, default);
        Assert.Equal(CampaignStatus.InProgress, repeated.Status);
        Assert.Equal(afterRetry, await ReadSnapshotAsync(db, id));
    }

    private async Task<Guid> CreateDraftAsync()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var contacts = services.GetRequiredService<IContactRepository>();
        await contacts.CreateAsync(Contact.Create(
            [(ContactChannel.Email, "before@example.com"), (ContactChannel.Telegram, "12345")], DateTime.UtcNow), default);
        var campaign = await GetCampaignService(scope).CreateCampaignAsync(
            "Draft", "Text", null, [ContactChannel.Email, ContactChannel.Telegram], default);
        var db = services.GetRequiredService<AppDbContext>();
        await db.CampaignChannels.Where(row => row.CampaignId == campaign.Id && row.Channel == ContactChannel.Telegram)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Operator, TelegramOperator));
        return campaign.Id;
    }

    private AppDbContext CreateContext(params IInterceptor[] interceptors) =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_connectionString).AddInterceptors(interceptors).Options);

    private CampaignRepository CreateRepository(AppDbContext db) =>
        new(db, _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>());

    private static async Task<IDbContextTransaction?> BeginOwnerTransactionAsync(
        AppDbContext db, Guid id, bool externalTransaction)
    {
        if (!externalTransaction)
            return null;

        var transaction = await db.Database.BeginTransactionAsync();
        await db.Campaigns.Where(campaign => campaign.Id == id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(campaign => campaign.Name, "Owner change"));
        return transaction;
    }

    private static async Task<Campaign> ReadForStartAsync(AppDbContext db, Guid id)
    {
        var campaign = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
        Assert.Equal(CampaignStatus.Draft, campaign.Status);
        campaign.StatusFromDraftToInProgress();
        return campaign;
    }

    private static async Task<string> ReadSnapshotAsync(AppDbContext db, Guid id)
    {
        var campaign = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
        var routes = await db.CampaignChannels.AsNoTracking().Where(row => row.CampaignId == id)
            .OrderBy(row => row.Channel).ToArrayAsync();
        var contacts = await db.CampaignContacts.Where(row => row.CampaignId == id)
            .Select(row => row.ContactId).OrderBy(contactId => contactId).ToArrayAsync();
        var deliveries = await db.Deliveries.AsNoTracking().Where(row => row.CampaignId == id)
            .OrderBy(row => row.Channel).ToArrayAsync();
        return JsonSerializer.Serialize(new { campaign, routes, contacts, deliveries = deliveries.Select(Snapshot) });
    }

    private async Task AssertRolledBackAsync(AppDbContext db, IDbContextTransaction? transaction, Guid id, string before)
    {
        Assert.Equal(before, await ReadSnapshotAsync(db, id));
        if (transaction is not null)
            await transaction.CommitAsync();
        await using var observer = CreateContext();
        Assert.Equal(before, await ReadSnapshotAsync(observer, id));
    }

    private static async Task AssertCanRetryAsync(AppDbContext db, CampaignRepository repository, Guid id,
        string telegramDeliveryOperator = TelegramOperator)
    {
        var retry = await ReadForStartAsync(db, id);
        Assert.True(await repository.TryStartAsync(retry, CampaignStatus.Draft, [(ContactChannel.Email, EmailOperator)], default));
        var stored = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
        Assert.Equal(CampaignStatus.InProgress, stored.Status);
        Assert.NotNull(stored.StartedAt);
        Assert.Equal([(ContactChannel.Email, EmailOperator), (ContactChannel.Telegram, TelegramOperator)],
            await repository.GetRoutesAsync(id, default));
        var deliveries = await db.Deliveries.AsNoTracking().Where(row => row.CampaignId == id)
            .OrderBy(row => row.Channel).ToArrayAsync();
        Assert.Collection(deliveries,
            email => Assert.Equal((ContactChannel.Email, EmailOperator, "before@example.com"),
                (email.Channel, email.Operator, email.AddressSnapshot)),
            telegram => Assert.Equal((ContactChannel.Telegram, telegramDeliveryOperator, "12345"),
                (telegram.Channel, telegram.Operator, telegram.AddressSnapshot)));
    }

    private sealed class FailSavepointRelease(Exception error) : DbTransactionInterceptor
    {
        public override Task ReleasedSavepointAsync(DbTransaction transaction, TransactionEventData eventData,
            CancellationToken cancellationToken = default) => Task.FromException(error);
    }

    private sealed class CancelAfterWrite(CancellationTokenSource request, string commandPrefix) : DbCommandInterceptor
    {
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (cancellationToken == request.Token && command.CommandText.StartsWith(commandPrefix, StringComparison.Ordinal))
                request.Cancel();
            return ValueTask.FromResult(result);
        }
    }
}
