using System.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using PackCall.Core;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Repositorys;

namespace PackCall.Infrastructure.Repositories;

/// <summary>Реализует хранилище кампаний в PostgreSQL: атомарное создание со снимком и условные смены статусов.</summary>
public sealed class CampaignRepository(AppDbContext dbContext, IDbContextFactory<AppDbContext> factory) : ICampaignRepository
{
    /// <inheritdoc/>
    public Task<Campaign?> GetAsync(Guid id, CancellationToken ct) =>
        dbContext.Campaigns
            .AsNoTracking()
            .SingleOrDefaultAsync(campaign => campaign.Id == id, ct);

    /// <inheritdoc/>
    public Task<Campaign?> GetByIdempotencyKeyAsync(string key, CancellationToken ct) =>
        dbContext.Campaigns.AsNoTracking()
            .SingleOrDefaultAsync(campaign => campaign.IdempotencyKey == key, ct);

    /// <inheritdoc/>
    public async Task<CampaignDetails?> GetDetailsAsync(Guid id, CancellationToken ct)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var campaign = await GetAsync(id, ct);
        if (campaign is null)
            return null;

        var contacts = await dbContext.CampaignContacts.LongCountAsync(contact => contact.CampaignId == id, ct);
        var channels = await GetChannelsAsync(id, ct);
        var deliveries = await CountDeliveriesAsync(id, ct);
        // Планируемый охват: уникальные контакты хотя бы с одной созданной доставкой.
        var reach = await dbContext.Deliveries.Where(delivery => delivery.CampaignId == id)
            .Select(delivery => delivery.ContactId).Distinct().LongCountAsync(ct);
        await transaction.CommitAsync(ct);
        return new CampaignDetails(campaign, deliveries, contacts, channels.Order(StringComparer.Ordinal).ToArray(), reach);
    }

    /// <summary>Считает доставки кампании по статусам для статистики.</summary>
    private async Task<DeliveryStatusCounts> CountDeliveriesAsync(Guid campaignId, CancellationToken ct)
    {
        var counts = await dbContext.Deliveries.AsNoTracking()
            .Where(delivery => delivery.CampaignId == campaignId)
            .GroupBy(delivery => delivery.DeliveryStatus)
            .Select(group => new { Status = group.Key, Count = group.Count() })
            .ToListAsync(ct);

        int Count(DeliveryStatus status) => counts.FirstOrDefault(item => item.Status == status)?.Count ?? 0;
        return new DeliveryStatusCounts(counts.Sum(item => item.Count),
            Count(DeliveryStatus.Waiting), Count(DeliveryStatus.InProgress),
            Count(DeliveryStatus.Sent), Count(DeliveryStatus.Failed),
            Count(DeliveryStatus.Unknown), Count(DeliveryStatus.Cancelled));
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> GetChannelsAsync(Guid id, CancellationToken ct) =>
        await dbContext.CampaignChannels.Where(channel => channel.CampaignId == id)
            .Select(channel => channel.Channel).ToListAsync(ct);

    /// <inheritdoc/>
    public async Task<IReadOnlyList<(string Channel, string? Operator)>> GetRoutesAsync(Guid id, CancellationToken ct) =>
        await dbContext.CampaignChannels.AsNoTracking()
            .Where(row => row.CampaignId == id)
            .OrderBy(row => row.Channel)
            .Select(row => new ValueTuple<string, string?>(row.Channel, row.Operator))
            .ToArrayAsync(ct);

    /// <inheritdoc/>
    public Task<PageResult<Campaign>> GetPage(int pageNumber, int pageSize, CancellationToken ct) =>
        Pagination.ReadPageAsync(dbContext.Campaigns.AsNoTracking(), campaign => campaign.Id, pageNumber, pageSize, ct);

    /// <inheritdoc/>
    public async Task<bool> CreateWithSnapshotAsync(Campaign campaign, Guid[]? contactIds,
        IReadOnlyList<string> channels, CancellationToken ct,
        IReadOnlyDictionary<string, string>? operators = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        db.Campaigns.Add(campaign);
        db.CampaignChannels.AddRange(channels.Select(channel => new CampaignChannel(campaign.Id, channel,
            operators?.GetValueOrDefault(channel))));
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ix_campaigns_idempotency_key" })
        {
            throw new CampaignIdempotencyKeyTakenException(exception);
        }

        if (contactIds is null)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO campaign_contacts (campaign_id, contact_id)
                SELECT {campaign.Id}, id FROM contacts
                """, ct);
        }
        else
        {
            var inserted = await db.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO campaign_contacts (campaign_id, contact_id)
                SELECT {campaign.Id}, id FROM contacts WHERE id = ANY({contactIds})
                """, ct);
            if (inserted != contactIds.Length)
                return false;
        }

        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    /// <inheritdoc/>
    public async Task<bool> TryUpdateDraftDetailsAsync(Campaign campaign, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(campaign);

        var updated = await dbContext.Campaigns
            .Where(row => row.Id == campaign.Id && row.Status == CampaignStatus.Draft)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Name, campaign.Name)
                .SetProperty(row => row.MessageText, campaign.MessageText)
                .SetProperty(row => row.UpdatedAt, campaign.UpdatedAt), ct);
        return updated == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> TryUpdateStatusAsync(Campaign campaign, CampaignStatus expectedStatus, CancellationToken ct)
    {
        var updated = await dbContext.Campaigns
            .Where(row => row.Id == campaign.Id && row.Status == expectedStatus)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.Status, campaign.Status)
                .SetProperty(row => row.UpdatedAt, campaign.UpdatedAt)
                .SetProperty(row => row.StartedAt, campaign.StartedAt)
                .SetProperty(row => row.CompletedAt, campaign.CompletedAt), ct);
        return updated == 1;
    }

    /// <inheritdoc/>
    public async Task<bool> TryStartAsync(Campaign campaign, CampaignStatus expectedStatus,
        IReadOnlyList<(string Channel, string Operator)> routes, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var externalTransaction = dbContext.Database.CurrentTransaction;
        var transaction = externalTransaction ?? await dbContext.Database.BeginTransactionAsync(ct);
        await using var ownedTransaction = externalTransaction is null ? transaction : null;
        var savepoint = externalTransaction is null ? null : $"campaign_start_{Guid.NewGuid():N}";
        if (savepoint is not null)
            await transaction.CreateSavepointAsync(savepoint, CancellationToken.None);

        var started = false;
        Exception? startError = null;
        try
        {
            // Сначала CAS статуса, как у DeleteIfInactiveAsync: единый порядок блокировок исключает deadlock.
            if (!await TryUpdateStatusAsync(campaign, expectedStatus, ct))
                return false;
            foreach (var (channel, operatorName) in routes)
            {
                var pinned = await dbContext.CampaignChannels
                    .Where(row => row.CampaignId == campaign.Id && row.Channel == channel && row.Operator == null)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Operator, operatorName), ct);
                if (pinned != 1)
                    return false;
            }
            ct.ThrowIfCancellationRequested();
            // Доставки без ключа наследуют закреплённый маршрут, включая маршруты, заданные при создании.
            await dbContext.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE deliveries AS delivery
                SET operator = route.operator
                FROM campaign_channels AS route
                WHERE delivery.campaign_id = {campaign.Id}
                  AND route.campaign_id = delivery.campaign_id
                  AND route.channel = delivery.channel
                  AND delivery.operator IS NULL
                  AND route.operator IS NOT NULL
                """, ct);
            ct.ThrowIfCancellationRequested();
            if (ownedTransaction is not null)
                await ownedTransaction.CommitAsync(CancellationToken.None);
            started = true;
            return true;
        }
        catch (Exception error)
        {
            startError = error;
            throw;
        }
        finally
        {
            if (savepoint is not null)
            {
                try
                {
                    if (!started)
                        await transaction.RollbackToSavepointAsync(savepoint, CancellationToken.None);
                    await transaction.ReleaseSavepointAsync(savepoint, CancellationToken.None);
                }
                catch (Exception cleanupError) when (startError is not null)
                {
                    startError.Data["CampaignStartSavepointCleanupException"] = cleanupError;
                }
            }
        }
    }

    /// <inheritdoc/>
    public Task<int> CompleteFinishedCampaignsAsync(CancellationToken ct) =>
        dbContext.Database.ExecuteSqlInterpolatedAsync($"""
            WITH ready AS MATERIALIZED (
                SELECT campaign.id, clock_timestamp() AS completed_at
                FROM campaigns campaign
                WHERE campaign.status = {(int)CampaignStatus.InProgress}
                  AND NOT EXISTS (
                      SELECT 1 FROM deliveries delivery
                      WHERE delivery.campaign_id = campaign.id
                        AND delivery.delivery_status IN ({(int)DeliveryStatus.Waiting}, {(int)DeliveryStatus.InProgress})
                  )
            )
            UPDATE campaigns campaign
            SET status = {(int)CampaignStatus.Completed},
                completed_at = ready.completed_at, updated_at = ready.completed_at
            FROM ready
            WHERE campaign.id = ready.id AND campaign.status = {(int)CampaignStatus.InProgress}
            """, ct);

    /// <inheritdoc/>
    public async Task<CampaignDeleteResult> DeleteIfInactiveAsync(Guid id, CancellationToken ct)
    {
        // Блокировка строки привязывает причину отказа к тому же статусу, по которому решается удаление.
        var results = await dbContext.Database.SqlQuery<int>($"""
            WITH current_campaign AS (
                SELECT id, status FROM campaigns WHERE id = {id} FOR UPDATE
            ), deleted AS (
                DELETE FROM campaigns USING current_campaign
                WHERE campaigns.id = current_campaign.id
                    AND current_campaign.status NOT IN ({(int)CampaignStatus.InProgress}, {(int)CampaignStatus.Paused})
                RETURNING campaigns.id
            )
            SELECT CASE
                WHEN EXISTS (SELECT 1 FROM deleted) THEN {(int)CampaignDeleteResult.Deleted}
                WHEN EXISTS (SELECT 1 FROM current_campaign) THEN {(int)CampaignDeleteResult.Active}
                ELSE {(int)CampaignDeleteResult.NotFound}
            END
            """).ToListAsync(ct);
        return (CampaignDeleteResult)results.Single();
    }

    /// <inheritdoc/>
    public async Task<bool> TryPublishDraftAsync(Campaign campaign, CancellationToken ct)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(ct);
        if (!await TryUpdateStatusAsync(campaign, CampaignStatus.Forming, ct))
            return false;

        // После отправки COMMIT нужно дождаться результата независимо от отмены запроса.
        ct.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    /// <inheritdoc/>
    public async Task DeleteIfFormingAsync(Guid id, CancellationToken ct) =>
        await dbContext.Campaigns
            .Where(campaign => campaign.Id == id && campaign.Status == CampaignStatus.Forming)
            .ExecuteDeleteAsync(ct);

    /// <inheritdoc/>
    public async Task<bool> TryCancelFormingAsync(Guid id, CancellationToken ct) =>
        await dbContext.Campaigns
            .Where(campaign => campaign.Id == id && campaign.Status == CampaignStatus.Forming)
            .ExecuteDeleteAsync(ct) == 1;
}
