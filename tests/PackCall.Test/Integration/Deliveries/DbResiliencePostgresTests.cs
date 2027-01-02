using System.Diagnostics;
using FakeItEasy;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Services;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

// #150 (3.5): неясный результат фиксации перечитывается, подтверждение сохраняется из памяти без нового HTTP.
[Collection("Measurement")]
[Trait("Category", "Integration")]
[Trait("Module", "Deliveries")]
public class DbResiliencePostgresTests : PostgresTestBase
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    [PostgresFact]
    public async Task LostPersistAcknowledgement_RereadsAndRetriesWithoutNewHttp()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var target = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var repository = A.Fake<IDeliveryRepository>(o => o.Wrapping(target));
        // Первый ответ фиксации потерян: запись не применена, подтверждение остаётся в памяти.
        A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._))
            .Throws(new NpgsqlException("injected_lost_acknowledgement")).Once();
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            scope.ServiceProvider.GetRequiredService<PackCall.Core.Journaling.IDeliveryStatusJournal>());

        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await service.ProcessAsync(delivery, CancellationToken.None);

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Equal(1, stored.OutcomeCount);
        Assert.Single(_sender.Requests);
        Assert.Equal(CampaignStatus.Completed,
            (await scope.ServiceProvider.GetRequiredService<ICampaignRepository>().GetAsync(campaignId, CancellationToken.None))!.Status);
        Assert.Empty(await target.GetJournalGapsAsync(campaignId, CancellationToken.None));
    }

    [PostgresFact]
    public async Task UnknownCommit_AlreadyApplied_DoesNotDoubleWrite()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var target = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var repository = A.Fake<IDeliveryRepository>(o => o.Wrapping(target));
        // Коммит применён, ответ потерян: перечитывание подтверждает успех без повторной записи.
        A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._))
            .ReturnsLazily(async (Delivery row, string? owner, DateTime? expiry, CancellationToken ct) =>
            {
                Assert.True(await target.TryCompleteAsync(row, owner, expiry, ct));
                return await Task.FromException<bool>(new NpgsqlException("injected_lost_acknowledgement"));
            });
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            scope.ServiceProvider.GetRequiredService<PackCall.Core.Journaling.IDeliveryStatusJournal>());

        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await service.ProcessAsync(delivery, CancellationToken.None);

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(1, stored.OutcomeCount);
        Assert.Single(_sender.Requests);
        A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [PostgresFact]
    public async Task PersistFailureBeyondDeadline_PropagatesAndRecoveryCountsUnknown()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var target = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var repository = A.Fake<IDeliveryRepository>(o => o.Wrapping(target));
        A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._))
            .Throws(new NpgsqlException("injected_connection_loss"));
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            scope.ServiceProvider.GetRequiredService<PackCall.Core.Journaling.IDeliveryStatusJournal>(),
            persistRetryTimeout: TimeSpan.FromSeconds(2));

        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await Assert.ThrowsAsync<NpgsqlException>(() => service.ProcessAsync(delivery, CancellationToken.None));
        Assert.Equal(DeliveryStatus.InProgress, (await ReadDelivery(delivery.Id)).DeliveryStatus);
        Assert.Single(_sender.Requests);

        // Ограниченное восстановление: зарегистрированная попытка без исхода расходует неопределённость.
        await using (var expire = _provider!.CreateAsyncScope())
            await expire.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {delivery.Id}");
        var recovery = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        Assert.Equal(1, await recovery.ReleaseExpiredLocksAsync(CancellationToken.None));
        var recovered = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Waiting, recovered.DeliveryStatus);
        Assert.Equal(1, recovered.UnknownCount);
        Assert.Single(_sender.Requests);
    }

    // #178 (3.1.1): краткий отказ БД не прерывает штатный повтор сохранения подтверждения.
    [PostgresFact]
    public async Task SixSecondOutage_WorkerRunning_PersistsConfirmationWithSingleSend()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var target = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var repository = A.Fake<IDeliveryRepository>(o => o.Wrapping(target));
        var outage = Stopwatch.StartNew();
        A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._))
            .ReturnsLazily((Delivery row, string? owner, DateTime? expiry, CancellationToken ct) =>
                outage.Elapsed < TimeSpan.FromSeconds(6)
                    ? Task.FromException<bool>(new NpgsqlException("injected_outage"))
                    : target.TryCompleteAsync(row, owner, expiry, ct));
        A.CallTo(() => repository.GetFresh(A<Guid>._, A<CancellationToken>._))
            .ReturnsLazily((Guid id, CancellationToken ct) =>
                outage.Elapsed < TimeSpan.FromSeconds(6)
                    ? Task.FromException<Delivery?>(new NpgsqlException("injected_outage"))
                    : target.GetFresh(id, ct));
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            scope.ServiceProvider.GetRequiredService<PackCall.Core.Journaling.IDeliveryStatusJournal>());

        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await service.ProcessAsync(delivery, CancellationToken.None);

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Equal(1, stored.OutcomeCount);
        Assert.Equal(0, stored.UnknownCount);
        Assert.Single(_sender.Requests);
        Assert.Equal(CampaignStatus.Completed,
            (await scope.ServiceProvider.GetRequiredService<ICampaignRepository>().GetAsync(campaignId, CancellationToken.None))!.Status);
        Assert.Empty(await target.GetJournalGapsAsync(campaignId, CancellationToken.None));
    }

    [PostgresFact]
    public async Task SixSecondOutage_LeaseExpired_LateSuccessAppliesWithoutSecondSend()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var target = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var repository = A.Fake<IDeliveryRepository>(o => o.Wrapping(target));
        var outage = Stopwatch.StartNew();
        A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._))
            .ReturnsLazily((Delivery row, string? owner, DateTime? expiry, CancellationToken ct) =>
                outage.Elapsed < TimeSpan.FromSeconds(6)
                    ? Task.FromException<bool>(new NpgsqlException("injected_outage"))
                    : target.TryCompleteAsync(row, owner, expiry, ct));
        A.CallTo(() => repository.GetFresh(A<Guid>._, A<CancellationToken>._))
            .ReturnsLazily((Guid id, CancellationToken ct) =>
                outage.Elapsed < TimeSpan.FromSeconds(6)
                    ? Task.FromException<Delivery?>(new NpgsqlException("injected_outage"))
                    : target.GetFresh(id, ct));
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            scope.ServiceProvider.GetRequiredService<PackCall.Core.Journaling.IDeliveryStatusJournal>());

        // Закрепление истекает во время отказа: поздний успех применяется без нового вызова отправителя.
        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", TimeSpan.FromSeconds(2), CancellationToken.None));
        await service.ProcessAsync(delivery, CancellationToken.None);

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(1, stored.OutcomeCount);
        Assert.Single(_sender.Requests);
        await using (var shift = _provider!.CreateAsyncScope())
            await shift.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE deliveries SET next_attempt_at = clock_timestamp() - interval '1 second' WHERE id = {delivery.Id}");
        var recovery = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        Assert.Equal(0, await recovery.ReleaseExpiredLocksAsync(CancellationToken.None));
        Assert.Empty(await recovery.CaptureBatchAsync(1, "worker-B", Lease, CancellationToken.None));
        Assert.Single(_sender.Requests);
    }

    [PostgresFact]
    public async Task LostAcknowledgement_OutageDelaysReread_DoesNotDoubleWrite()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var target = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var repository = A.Fake<IDeliveryRepository>(o => o.Wrapping(target));
        var outage = Stopwatch.StartNew();
        // Коммит применён, ответ потерян; перечитывание тоже отказывает, пока идёт краткий обрыв.
        A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._))
            .ReturnsLazily(async (Delivery row, string? owner, DateTime? expiry, CancellationToken ct) =>
            {
                Assert.True(await target.TryCompleteAsync(row, owner, expiry, ct));
                return await Task.FromException<bool>(new NpgsqlException("injected_lost_acknowledgement"));
            });
        A.CallTo(() => repository.GetFresh(A<Guid>._, A<CancellationToken>._))
            .ReturnsLazily((Guid id, CancellationToken ct) =>
                outage.Elapsed < TimeSpan.FromSeconds(6)
                    ? Task.FromException<Delivery?>(new NpgsqlException("injected_outage"))
                    : target.GetFresh(id, ct));
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            scope.ServiceProvider.GetRequiredService<PackCall.Core.Journaling.IDeliveryStatusJournal>());

        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await service.ProcessAsync(delivery, CancellationToken.None);

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(1, stored.OutcomeCount);
        Assert.Single(_sender.Requests);
        A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [PostgresFact]
    public async Task PersistRereadTimeout_WorkerRunning_RetriesWithoutNewHttp()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var target = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var repository = A.Fake<IDeliveryRepository>(o => o.Wrapping(target));
        A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._))
            .Throws(new NpgsqlException("injected_lost_acknowledgement")).Once();
        var reads = 0;
        A.CallTo(() => repository.GetFresh(A<Guid>._, A<CancellationToken>._))
            .ReturnsLazily(async (Guid id, CancellationToken ct) =>
            {
                if (Interlocked.Increment(ref reads) == 1)
                    await Task.Delay(System.Threading.Timeout.InfiniteTimeSpan, ct);
                return await target.GetFresh(id, ct);
            });
        var service = new DeliveryProcessingService(repository,
            scope.ServiceProvider.GetRequiredService<ICampaignRepository>(), (_, _) => _sender,
            scope.ServiceProvider.GetRequiredService<PackCall.Core.Journaling.IDeliveryStatusJournal>());

        var delivery = Assert.Single(await service.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await service.ProcessAsync(delivery, CancellationToken.None).WaitAsync(Timeout);

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Equal(1, stored.OutcomeCount);
        Assert.Equal(2, reads);
        Assert.Single(_sender.Requests);
        A.CallTo(() => repository.TryCompleteAsync(A<Delivery>._, A<string?>._, A<DateTime?>._, A<CancellationToken>._))
            .MustHaveHappenedTwiceExactly();
    }

    [PostgresFact]
    public async Task SixSecondDatabaseLockAfterProviderSuccess_PersistsSingleSend()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var delivery = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await using var blocker = new NpgsqlConnection(_connectionString);
        await blocker.OpenAsync();
        await using var transaction = await blocker.BeginTransactionAsync();
        var locked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _sender.AsyncHandler = async (request, ct) =>
        {
            await using var command = new NpgsqlCommand(
                "SELECT id FROM deliveries WHERE id = @id FOR UPDATE", blocker, transaction);
            command.Parameters.AddWithValue("id", request.DeliveryId);
            await command.ExecuteScalarAsync(ct);
            locked.TrySetResult();
            return Result(true);
        };

        var processing = processor.ProcessAsync(delivery, CancellationToken.None);
        await locked.Task.WaitAsync(Timeout);
        await Task.Delay(TimeSpan.FromSeconds(6));
        await transaction.CommitAsync();
        await processing.WaitAsync(Timeout);

        var stored = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(1, stored.AttemptCount);
        Assert.Equal(1, stored.OutcomeCount);
        Assert.Equal(0, stored.UnknownCount);
        Assert.Single(_sender.Requests);
        Assert.Equal(CampaignStatus.Completed,
            (await scope.ServiceProvider.GetRequiredService<ICampaignRepository>().GetAsync(campaignId, CancellationToken.None))!.Status);
        Assert.Empty(await scope.ServiceProvider.GetRequiredService<IDeliveryRepository>()
            .GetJournalGapsAsync(campaignId, CancellationToken.None));
    }
}
