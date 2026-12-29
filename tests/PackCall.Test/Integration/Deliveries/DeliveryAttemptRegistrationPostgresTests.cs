using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

// #148 (3.2): захват отделён от регистрации попытки; HTTP только после подтверждённого права,
// восстановление учитывает зарегистрированную попытку без исхода.
[Collection("Measurement")]
[Trait("Category", "Integration")]
[Trait("Module", "Deliveries")]
public class DeliveryAttemptRegistrationPostgresTests : PostgresTestBase
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    [PostgresFact]
    public async Task CrashBeforeRegistration_RecoveryReturnsToQueueWithoutConsumingAttempt()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var delivery = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));

        await ExpireLease(delivery.Id);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        var recovered = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Waiting, recovered.DeliveryStatus);
        Assert.Equal(0, recovered.AttemptCount);
        Assert.Equal(0, recovered.UnknownCount);
        Assert.Equal(0, recovered.OutcomeCount);

        var second = Assert.Single(await processor.CaptureBatchAsync(1, "worker-B", Lease, CancellationToken.None));
        Assert.Equal(delivery.Id, second.Id);
        await processor.ProcessAsync(second, CancellationToken.None);
        var sent = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, sent.DeliveryStatus);
        Assert.Equal(1, sent.AttemptCount);
        Assert.Equal(0, sent.UnknownCount);
        Assert.Single(_sender.Requests);
    }

    [PostgresFact]
    public async Task CrashAfterRegistration_RecoveryCountsOneUnknownWithoutOperatorCall()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
        var delivery = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        Assert.Equal(1, await repository.RegisterAttemptAsync(
            delivery.Id, "worker-A", delivery.LockExpiresAt!.Value, CancellationToken.None));

        await ExpireLease(delivery.Id);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        var recovered = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Waiting, recovered.DeliveryStatus);
        Assert.Equal(1, recovered.AttemptCount);
        Assert.Equal(1, recovered.UnknownCount);
        Assert.Equal(1, recovered.OutcomeCount);
        // Worker мог упасть до HTTP: оператор не вызывался.
        Assert.Empty(_sender.Requests);
        Assert.Equal(0, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));

        // Политика повторов назначает задержку; сдвигаем её для немедленного повторного захвата.
        await using (var advance = _provider!.CreateAsyncScope())
            await advance.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE deliveries SET next_attempt_at = clock_timestamp() - interval '1 second' WHERE id = {delivery.Id}");
        var second = Assert.Single(await processor.CaptureBatchAsync(1, "worker-B", Lease, CancellationToken.None));
        await processor.ProcessAsync(second, CancellationToken.None);
        var sent = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Sent, sent.DeliveryStatus);
        Assert.Equal(2, sent.AttemptCount);
        Assert.Equal(1, sent.UnknownCount);
        Assert.Equal(2, sent.OutcomeCount);
        Assert.Single(_sender.Requests);
    }

    [PostgresFact]
    public async Task StaleWorkerWithoutConfirmedRight_DoesNotCallOperator()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var stale = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        await ExpireLease(stale.Id);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        var current = Assert.Single(await processor.CaptureBatchAsync(1, "worker-B", Lease, CancellationToken.None));

        // Устаревшее закрепление не даёт права на вызов: регистрация отклоняется до HTTP.
        await processor.ProcessAsync(stale, CancellationToken.None);
        Assert.Empty(_sender.Requests);
        var stored = await ReadDelivery(stale.Id);
        Assert.Equal(DeliveryStatus.InProgress, stored.DeliveryStatus);
        Assert.Equal("worker-B", stored.WorkerId);
        Assert.Equal(0, stored.AttemptCount);

        await processor.ProcessAsync(current, CancellationToken.None);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(stale.Id)).DeliveryStatus);
        Assert.Single(_sender.Requests);
        Assert.Equal(stale.Id, _sender.Requests[0].DeliveryId);
    }

    [PostgresFact]
    public async Task ConfirmedRateLimit_ResolvesAttemptWithoutUnknownOnRecovery()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var delivery = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, CancellationToken.None));
        _sender.Handler = _ => SendResult.RateLimited(TimeSpan.FromSeconds(30));
        await processor.ProcessAsync(delivery, CancellationToken.None);
        var deferred = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.InProgress, deferred.DeliveryStatus);
        Assert.Equal(1, deferred.AttemptCount);
        Assert.Equal(1, deferred.OutcomeCount);
        Assert.Equal(0, deferred.UnknownCount);

        await ExpireLease(delivery.Id);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        var recovered = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Waiting, recovered.DeliveryStatus);
        Assert.Equal(0, recovered.UnknownCount);
        Assert.Equal(1, recovered.OutcomeCount);
        Assert.Single(_sender.Requests);
    }

    private async Task ExpireLease(Guid deliveryId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
    }
}
