using FakeItEasy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Journaling;
using PackCall.Core.Repositorys;
using PackCall.Core.Services;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Worker.Background;
using Serilog;

namespace PackCall.Core.Test;

[Collection("Measurement")]
[Trait("Category", "Integration")]
[Trait("Module", "Workers")]
public class WorkerPostgresTests : PostgresTestBase
{
    [PostgresTheory]
    [InlineData(false, true)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task Recovery_ReconcilesTerminalDeliveriesOnlyForActiveCampaigns(bool paused, bool accepted)
    {
        var id = await CreateStartedCampaignAsync();
        _sender.Handler = _ => Result(accepted);
        Guid deliveryId;
        await using (var scope = _provider!.CreateAsyncScope())
        {
            var services = scope.ServiceProvider;
            // Сбой сверки кампании после terminal: восстановление обязано досверить кампанию.
            var faultCampaigns = A.Fake<ICampaignRepository>(o => o.Wrapping(services.GetRequiredService<ICampaignRepository>()));
            A.CallTo(() => faultCampaigns.TryUpdateStatusAsync(A<Campaign>._, A<CampaignStatus>._, A<CancellationToken>._))
                .Throws(new IOException("injected_campaign_completion_failure")).Once();
            var processor = new DeliveryProcessingService(
                services.GetRequiredService<IDeliveryRepository>(),
                faultCampaigns,
                (_, _) => _sender,
                new FaultAfterTerminalJournal(services.GetRequiredService<IDeliveryStatusJournal>()));
            var delivery = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", TimeSpan.FromSeconds(90), default));
            deliveryId = delivery.Id;
            await Assert.ThrowsAsync<IOException>(() => processor.ProcessAsync(delivery, default));
            await AssertTerminal(delivery, accepted);

            var campaign = await services.GetRequiredService<ICampaignRepository>().GetAsync(id, default);
            Assert.NotNull(campaign);
            Assert.Equal(CampaignStatus.InProgress, campaign.Status);
            Assert.Null(campaign.CompletedAt);
            if (paused)
                await services.GetRequiredService<ICampaignService>().PauseCampaignAsync(id, default);
        }

        var deliveryBefore = Snapshot(await ReadDelivery(deliveryId));
        var journalBefore = await Journal(deliveryId);
        Assert.Single(_sender.Requests);

        await using var recoveryScope = _provider!.CreateAsyncScope();
        var recovery = recoveryScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var campaigns = recoveryScope.ServiceProvider.GetRequiredService<ICampaignRepository>();
        var before = (await campaigns.GetAsync(id, default))!;
        Guid? pendingCampaignId = null;
        if (!paused)
        {
            var control = recoveryScope.ServiceProvider.GetRequiredService<ICampaignService>();
            var pending = await control.CreateCampaignAsync(
                "Ожидающая рассылка", "Сообщение", null, [ContactChannel.Email], default);
            pendingCampaignId = pending.Id;
            await control.StartCampaignAsync(pending.Id, default);
            var waiting = await recoveryScope.ServiceProvider.GetRequiredService<AppDbContext>().Deliveries
                .AsNoTracking().SingleAsync(delivery => delivery.CampaignId == pending.Id);
            Assert.Equal(DeliveryStatus.Waiting, waiting.DeliveryStatus);
        }

        var dbBeforeRecovery = await DatabaseNow();
        Assert.Equal(0, await recovery.ReleaseExpiredLocksAsync(default));
        var after = (await campaigns.GetAsync(id, default))!;
        Assert.Equal(paused ? CampaignStatus.Paused : CampaignStatus.Completed, after.Status);
        Assert.NotNull(before.StartedAt);
        Assert.Equal(before.StartedAt, after.StartedAt);
        if (paused)
        {
            Assert.Null(after.CompletedAt);
            Assert.Equal(before.UpdatedAt, after.UpdatedAt);
        }
        else
        {
            Assert.NotNull(after.CompletedAt);
            Assert.Equal(after.CompletedAt, after.UpdatedAt);
            Assert.True(after.CompletedAt >= dbBeforeRecovery);
        }

        Assert.Equal(0, await recovery.ReleaseExpiredLocksAsync(default));
        var repeated = (await campaigns.GetAsync(id, default))!;
        Assert.Equal(after.Status, repeated.Status);
        Assert.Equal(after.StartedAt, repeated.StartedAt);
        Assert.Equal(after.CompletedAt, repeated.CompletedAt);
        Assert.Equal(after.UpdatedAt, repeated.UpdatedAt);
        Assert.Equal(deliveryBefore, Snapshot(await ReadDelivery(deliveryId)));
        Assert.Equal(journalBefore, await Journal(deliveryId));
        Assert.Single(_sender.Requests);
        if (pendingCampaignId is { } waitingId)
        {
            var waitingCampaign = (await campaigns.GetAsync(waitingId, default))!;
            Assert.Equal(CampaignStatus.InProgress, waitingCampaign.Status);
            Assert.Null(waitingCampaign.CompletedAt);
        }
    }

    [PostgresTheory]
    [InlineData(DeliveryStatus.Waiting, false)]
    [InlineData(DeliveryStatus.Waiting, true)]
    [InlineData(DeliveryStatus.InProgress, false)]
    [InlineData(DeliveryStatus.InProgress, true)]
    public async Task Recovery_KeepsCampaignActiveWithPendingDelivery(DeliveryStatus status, bool legacy)
    {
        var id = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (status == DeliveryStatus.InProgress)
            Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", TimeSpan.FromSeconds(90), default));
        if (legacy)
            await context.Deliveries.Where(delivery => delivery.CampaignId == id)
                .ExecuteUpdateAsync(update => update.SetProperty(delivery => delivery.AddressSnapshot, (string?)null));

        var deliveryBefore = await context.Deliveries.AsNoTracking().SingleAsync(delivery => delivery.CampaignId == id);
        Assert.Equal(status, deliveryBefore.DeliveryStatus);
        Assert.Equal(legacy, deliveryBefore.AddressSnapshot is null);
        var journalBefore = await Journal(deliveryBefore.Id);

        Assert.Equal(0, await processor.ReleaseExpiredLocksAsync(default));
        var campaign = await scope.ServiceProvider.GetRequiredService<ICampaignRepository>().GetAsync(id, default);
        Assert.NotNull(campaign);
        Assert.Equal(CampaignStatus.InProgress, campaign.Status);
        Assert.Null(campaign.CompletedAt);
        Assert.Equal(Snapshot(deliveryBefore), Snapshot(await ReadDelivery(deliveryBefore.Id)));
        Assert.Equal(journalBefore, await Journal(deliveryBefore.Id));
        Assert.Empty(_sender.Requests);
    }

    [PostgresFact]
    public async Task Capture_UsesOneDatabaseTimestamp_RecoveryPreservesLeaseReplacedWhileWaiting()
    {
        await CreateStartedCampaignAsync(2);
        await using var scope = _provider!.CreateAsyncScope();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await context.Database.OpenConnectionAsync();
        var capturePid = ((NpgsqlConnection)context.Database.GetDbConnection()).ProcessID;
        await using var captureBlocker = new NpgsqlConnection(_connectionString);
        await captureBlocker.OpenAsync();
        await using var captureTransaction = await captureBlocker.BeginTransactionAsync();
        await using (var tableLock = new NpgsqlCommand("LOCK TABLE deliveries IN ACCESS EXCLUSIVE MODE", captureBlocker, captureTransaction))
            await tableLock.ExecuteNonQueryAsync();
        var capture = repository.CaptureBatchAsync(2, "old", TimeSpan.FromSeconds(60), CancellationToken.None);
        await WaitBlocked(capturePid);
        var before = await DatabaseNow();
        await captureTransaction.CommitAsync();
        var batch = await capture.WaitAsync(Timeout);
        var after = await DatabaseNow();
        Assert.Equal(2, batch.Count);
        Assert.Single(batch.Select(d => d.LockExpiresAt).Distinct());
        Assert.All(batch, d => {
            Assert.InRange(d.UpdatedAt, before, after);
            Assert.Equal(d.UpdatedAt.AddSeconds(60), d.LockExpiresAt);
        });
        Assert.Empty(await repository.ReleaseExpiredLocksAsync(CancellationToken.None));
        await context.Database.ExecuteSqlRawAsync("UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second'");
        await context.Database.OpenConnectionAsync();
        var pid = ((NpgsqlConnection)context.Database.GetDbConnection()).ProcessID;
        await using var blocker = new NpgsqlConnection(_connectionString);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        await using (var locked = new NpgsqlCommand("SELECT id FROM deliveries ORDER BY id FOR UPDATE", blocker, transaction))
            await locked.ExecuteNonQueryAsync();
        var recovery = repository.ReleaseExpiredLocksAsync(CancellationToken.None);
        await WaitBlocked(pid);
        await using (var renewed = new NpgsqlCommand("UPDATE deliveries SET worker_id='new', lock_expires_at=clock_timestamp()+interval '60 seconds'", blocker, transaction))
            await renewed.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        Assert.Empty(await recovery.WaitAsync(Timeout));
        var rows = await context.Deliveries.AsNoTracking().ToListAsync();
        Assert.All(rows, d => Assert.Equal("new", d.WorkerId));
    }

    [PostgresFact]
    public async Task SchemaGate_WaitsForExactHistory_RejectsUnknown_ObservesCancellation()
    {
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var stop = new CancellationTokenSource();
        var lifetime = A.Fake<IHostApplicationLifetime>(o => o.Strict());
        A.CallTo(() => lifetime.ApplicationStopping).Returns(stop.Token);
        A.CallTo(() => lifetime.StopApplication()).Invokes(stop.Cancel);
        var gate = new SchemaGate(factory, lifetime, logger, PackCallEnvironment.Test);
        using var deadline = new CancellationTokenSource(Timeout);
        var waiting = gate.StartingAsync(deadline.Token);
        Assert.False(waiting.IsCompleted);
        await using var db = await factory.CreateDbContextAsync();
        // Фикстура сеет маркер окружения: гейт сверяет его после сверки схемы.
        await db.Database.ExecuteSqlRawAsync("INSERT INTO packcall_environment (environment, bound_at) VALUES ('test', clock_timestamp())");
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE \"__EFMigrationsHistory\" (\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL)");
        foreach (var id in db.Database.GetMigrations())
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"__EFMigrationsHistory\" VALUES ({id}, '10.0.4')");
        await waiting.WaitAsync(Timeout);
        await db.Database.ExecuteSqlRawAsync("INSERT INTO \"__EFMigrationsHistory\" VALUES ('20990101000000_Unknown','10.0.4')");
        await Assert.ThrowsAsync<InvalidOperationException>(() => gate.StartingAsync(deadline.Token));
        await db.Database.ExecuteSqlRawAsync("TRUNCATE \"__EFMigrationsHistory\"");
        var cancelled = gate.StartingAsync(deadline.Token);
        lifetime.StopApplication();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled.WaitAsync(TimeSpan.FromSeconds(4)));
        Assert.False(deadline.IsCancellationRequested);
    }

    [PostgresFact]
    public async Task RestorationPending_BlocksStartupUntilReconciled()
    {
        var campaignId = await CreateStartedCampaignAsync();
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        using var logger = new LoggerConfiguration().CreateLogger();
        using var stop = new CancellationTokenSource();
        var lifetime = A.Fake<IHostApplicationLifetime>(o => o.Strict());
        A.CallTo(() => lifetime.ApplicationStopping).Returns(stop.Token);
        var gate = new SchemaGate(factory, lifetime, logger, PackCallEnvironment.Test);
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("INSERT INTO packcall_environment (environment, bound_at) VALUES ('test', clock_timestamp())");
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE \"__EFMigrationsHistory\" (\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL)");
        foreach (var id in db.Database.GetMigrations())
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"__EFMigrationsHistory\" VALUES ({id}, '10.0.4')");
        await db.Database.ExecuteSqlRawAsync("INSERT INTO packcall_restoration_state (id, pending, updated_at) VALUES (1, true, clock_timestamp())");

        // Прерванное восстановление: запрет действует, кампании не отправляются.
        await Assert.ThrowsAsync<PackCallConfigurationException>(() => gate.StartingAsync(CancellationToken.None));
        await using (var scope = _provider!.CreateAsyncScope())
            Assert.Equal(CampaignStatus.InProgress,
                (await scope.ServiceProvider.GetRequiredService<ICampaignRepository>().GetAsync(campaignId, CancellationToken.None))!.Status);

        // Повторное завершение процедуры: паузы и сверка снимают запрет.
        await db.Database.ExecuteSqlRawAsync("UPDATE campaigns SET status = 4, updated_at = clock_timestamp() WHERE status = 1");
        await db.Database.ExecuteSqlRawAsync("UPDATE packcall_restoration_state SET pending = false, updated_at = clock_timestamp() WHERE id = 1");
        await gate.StartingAsync(CancellationToken.None).WaitAsync(Timeout);
        await using (var scope = _provider!.CreateAsyncScope())
            Assert.Equal(CampaignStatus.Paused,
                (await scope.ServiceProvider.GetRequiredService<ICampaignRepository>().GetAsync(campaignId, CancellationToken.None))!.Status);
    }

    [PostgresFact]
    public async Task VerifyAsync_NormalReconnect_KeepsCampaignStatuses()
    {
        var campaignId = await CreateStartedCampaignAsync();
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync("INSERT INTO packcall_environment (environment, bound_at) VALUES ('test', clock_timestamp())");
        await db.Database.ExecuteSqlRawAsync("CREATE TABLE \"__EFMigrationsHistory\" (\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL)");
        foreach (var id in db.Database.GetMigrations())
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"__EFMigrationsHistory\" VALUES ({id}, '10.0.4')");

        Assert.True(await SchemaGate.VerifyAsync(db, PackCallEnvironment.Test, CancellationToken.None));
        Assert.True(await SchemaGate.VerifyAsync(db, PackCallEnvironment.Test, CancellationToken.None));

        await using var scope = _provider!.CreateAsyncScope();
        Assert.Equal(CampaignStatus.InProgress,
            (await scope.ServiceProvider.GetRequiredService<ICampaignRepository>().GetAsync(campaignId, CancellationToken.None))!.Status);
    }

    // #178 (3.1.2): остановка и потеря связи до допуска не дают ни регистрации, ни HTTP-вызова.
    [PostgresFact]
    public async Task StopDuringLeaseCheck_NoRegistrationNoHttp()
    {
        await CreateStartedCampaignAsync();
        var deliveryId = await SingleDeliveryIdAsync();
        var clock = new GatedLeaseClock();
        await using var provider = BuildWorkerProvider(services => services.AddSingleton<ILeaseClock>(clock));
        using var worker = CreateWorker(provider, new DbAvailabilityGate());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await clock.Entered.Task.WaitAsync(Timeout);
            var captured = await ReadDelivery(deliveryId);
            Assert.Equal(DeliveryStatus.InProgress, captured.DeliveryStatus);
            Assert.Equal(0, captured.AttemptCount);
            var stop = worker.StopAsync(CancellationToken.None);
            clock.Release.TrySetResult();
            await stop.WaitAsync(Timeout);
            Assert.Empty(_sender.Requests);
            var stored = await ReadDelivery(deliveryId);
            Assert.Equal(0, stored.AttemptCount);
            Assert.Equal(DeliveryStatus.InProgress, stored.DeliveryStatus);
        }
        finally
        {
            clock.Release.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [PostgresFact]
    public async Task GateClosedDuringLeaseCheck_NoRegistrationNoHttp()
    {
        await CreateStartedCampaignAsync();
        var deliveryId = await SingleDeliveryIdAsync();
        var clock = new GatedLeaseClock();
        var gate = new DbAvailabilityGate();
        await using var provider = BuildWorkerProvider(services => services.AddSingleton<ILeaseClock>(clock));
        using var worker = CreateWorker(provider, gate);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await clock.Entered.Task.WaitAsync(Timeout);
            gate.MarkUnavailable();
            clock.Release.TrySetResult();
            await Task.Delay(300);
            Assert.Empty(_sender.Requests);
            var stored = await ReadDelivery(deliveryId);
            Assert.Equal(0, stored.AttemptCount);
            Assert.Equal(DeliveryStatus.InProgress, stored.DeliveryStatus);
        }
        finally
        {
            clock.Release.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [PostgresFact]
    public async Task Reconnect_ProbeVerifiesSchemaAndMarkerBeforeCaptureResumes()
    {
        await CreateStartedCampaignAsync();
        var deliveryId = await SingleDeliveryIdAsync();
        await using var db = await _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TABLE \"__EFMigrationsHistory\" (\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL)");
        var migrations = db.Database.GetMigrations().Order().ToArray();
        // Отстающая схема: проверка возвращает отказ без остановки Worker, захваты не возобновляются.
        foreach (var id in migrations.SkipLast(1))
            await db.Database.ExecuteSqlInterpolatedAsync($"INSERT INTO \"__EFMigrationsHistory\" VALUES ({id}, '10.0.4')");
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO packcall_environment (environment, bound_at) VALUES ('test', clock_timestamp())");
        var gate = new DbAvailabilityGate();
        gate.MarkUnavailable();
        await using var provider = BuildWorkerProvider();
        using var worker = CreateWorker(provider, gate);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await Task.Delay(300);
            Assert.False(gate.IsAvailable);
            Assert.Empty(_sender.Requests);
            Assert.Equal(DeliveryStatus.Waiting, (await ReadDelivery(deliveryId)).DeliveryStatus);
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO \"__EFMigrationsHistory\" VALUES ({migrations[^1]}, '10.0.4')");
            using var deadline = new CancellationTokenSource(Timeout);
            while ((await ReadDelivery(deliveryId)).DeliveryStatus != DeliveryStatus.Sent)
                await Task.Delay(20, deadline.Token);
            Assert.True(gate.IsAvailable);
            Assert.Single(_sender.Requests);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    private async Task<Guid> SingleDeliveryIdAsync()
    {
        await using var scope = _provider!.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Deliveries
            .Select(delivery => delivery.Id).SingleAsync();
    }

    private ServiceProvider BuildWorkerProvider(Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection();
        AddServices(services);
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private static DeliveryWorker CreateWorker(IServiceProvider provider, DbAvailabilityGate gate) =>
        new(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DeliveryWorkerOptions
            {
                Parallelism = 1,
                BatchSize = 1,
                LockDuration = TimeSpan.FromSeconds(30),
                IdleDelay = TimeSpan.FromMilliseconds(20),
                RecoveryInterval = TimeSpan.FromMilliseconds(50),
                ErrorDelay = TimeSpan.FromMilliseconds(50)
            }),
            new LoggerConfiguration().CreateLogger(), gate: gate);

    private sealed class FaultAfterTerminalJournal(IDeliveryStatusJournal inner) : IDeliveryStatusJournal
    {
        public async Task AppendAsync(StatusChangeEntry entry, CancellationToken ct)
        {
            await inner.AppendAsync(entry, ct);
            if (entry.NewStatus is DeliveryStatus.Sent or DeliveryStatus.Failed)
                throw new IOException("injected_after_terminal_journal");
        }

        public async Task AppendBatchAsync(IReadOnlyList<StatusChangeEntry> entries, CancellationToken ct)
        {
            await inner.AppendBatchAsync(entries, ct);
            if (entries.Any(entry => entry.NewStatus is DeliveryStatus.Sent or DeliveryStatus.Failed))
                throw new IOException("injected_after_terminal_journal");
        }
    }
}
