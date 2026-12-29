using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

// #148 (3.3): DeliveryRetry — интервалы, перезапуск, три неопределённости, отказ после тайм-аута и исключение 429.
[Collection("Measurement")]
[Trait("Category", "Integration")]
[Trait("Module", "Deliveries")]
public class DeliveryRetryPostgresTests : PostgresTestBase
{
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    [PostgresFact]
    public async Task ThreeUnknownsWith429Between_StopRetriesAndCompleteCampaign()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();

        // Попытка 1: тайм-аут, восстановление назначает задержку 30–36 секунд.
        var first = await CaptureAsync(processor, "worker-A");
        _sender.Handler = _ => throw new InvalidOperationException("Ответ оператора неизвестен");
        await Record.ExceptionAsync(() => processor.ProcessAsync(first, CancellationToken.None));
        await ExpireLease(first.Id);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        var afterFirst = await ReadDelivery(first.Id);
        Assert.Equal(DeliveryStatus.Waiting, afterFirst.DeliveryStatus);
        Assert.Equal(1, afterFirst.AttemptCount);
        Assert.Equal(1, afterFirst.UnknownCount);
        AssertDelayInRange(afterFirst, 30, 36);

        // До назначенного времени захват пуст, в том числе новым обработчиком после перезапуска.
        Assert.Empty(await processor.CaptureBatchAsync(1, "worker-B", Lease, CancellationToken.None));
        await using (var restarted = _provider!.CreateAsyncScope())
            Assert.Empty(await restarted.ServiceProvider.GetRequiredService<IDeliveryProcessingService>()
                .CaptureBatchAsync(1, "worker-R", Lease, CancellationToken.None));
        await AdvanceRetry(first.Id);

        // Попытка 2: подтверждённый 429 не расходует лимит неопределённостей.
        var second = await CaptureAsync(processor, "worker-B");
        _sender.Handler = _ => SendResult.RateLimited(TimeSpan.FromSeconds(1));
        await processor.ProcessAsync(second, CancellationToken.None);
        var deferred = await ReadDelivery(second.Id);
        Assert.Equal(DeliveryStatus.InProgress, deferred.DeliveryStatus);
        Assert.Equal(2, deferred.AttemptCount);
        Assert.Equal(2, deferred.OutcomeCount);
        Assert.Equal(1, deferred.UnknownCount);
        await ExpireLease(second.Id);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        var after429 = await ReadDelivery(second.Id);
        Assert.Equal(DeliveryStatus.Waiting, after429.DeliveryStatus);
        Assert.Equal(1, after429.UnknownCount);
        Assert.Null(after429.NextAttemptAt);

        // Попытка 3: тайм-аут, задержка 120–144 секунды.
        var third = await CaptureAsync(processor, "worker-C");
        _sender.Handler = _ => throw new InvalidOperationException("Ответ оператора неизвестен");
        await Record.ExceptionAsync(() => processor.ProcessAsync(third, CancellationToken.None));
        await ExpireLease(third.Id);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        var afterThird = await ReadDelivery(third.Id);
        Assert.Equal(2, afterThird.UnknownCount);
        AssertDelayInRange(afterThird, 120, 144);
        await AdvanceRetry(third.Id);

        // Попытка 4: третья неопределённость прекращает автоматические повторы.
        var fourth = await CaptureAsync(processor, "worker-D");
        await Record.ExceptionAsync(() => processor.ProcessAsync(fourth, CancellationToken.None));
        await ExpireLease(fourth.Id);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        var final = await ReadDelivery(fourth.Id);
        Assert.Equal(DeliveryStatus.Unknown, final.DeliveryStatus);
        Assert.Equal(4, final.AttemptCount);
        Assert.Equal(3, final.UnknownCount);
        Assert.Equal(4, final.OutcomeCount);
        Assert.NotNull(final.CompletedAt);
        Assert.Null(final.NextAttemptAt);
        Assert.Equal(CampaignStatus.Completed, (await campaigns.GetCampaignAsync(campaignId, CancellationToken.None))!.Status);

        // Повторное сохранение не меняет счётчики и не создаёт новых вызовов.
        Assert.Equal(0, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        Assert.Empty(await processor.CaptureBatchAsync(1, "worker-E", Lease, CancellationToken.None));
        var repeated = await ReadDelivery(fourth.Id);
        Assert.Equal(4, repeated.AttemptCount);
        Assert.Equal(3, repeated.UnknownCount);
        Assert.Equal(4, repeated.OutcomeCount);
        Assert.Equal(4, _sender.Requests.Count);
    }

    [PostgresFact]
    public async Task RejectionAfterUnknown_ContinuesUntilLimitWithoutFailed()
    {
        var campaignId = await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();

        // Попытка 1: тайм-аут оставляет неопределённость.
        var first = await CaptureAsync(processor, "worker-A");
        _sender.Handler = _ => throw new InvalidOperationException("Ответ оператора неизвестен");
        await Record.ExceptionAsync(() => processor.ProcessAsync(first, CancellationToken.None));
        await ExpireLease(first.Id);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
        await AdvanceRetry(first.Id);

        // Попытка 2: явный отказ не доказывает провал первой попытки и не даёт Failed.
        var second = await CaptureAsync(processor, "worker-B");
        _sender.Handler = _ => SendResult.Failure("declined");
        await processor.ProcessAsync(second, CancellationToken.None);
        var afterRejection = await ReadDelivery(second.Id);
        Assert.Equal(DeliveryStatus.Waiting, afterRejection.DeliveryStatus);
        Assert.Equal(2, afterRejection.UnknownCount);
        Assert.Equal(2, afterRejection.AttemptCount);
        AssertDelayInRange(afterRejection, 120, 144);
        await AdvanceRetry(second.Id);

        // Попытка 3: лимит исчерпан, итог Unknown вместо ложного Failed.
        var third = await CaptureAsync(processor, "worker-C");
        await processor.ProcessAsync(third, CancellationToken.None);
        var final = await ReadDelivery(third.Id);
        Assert.Equal(DeliveryStatus.Unknown, final.DeliveryStatus);
        Assert.Equal(3, final.UnknownCount);
        Assert.Equal(3, final.AttemptCount);
        Assert.Equal(CampaignStatus.Completed, (await campaigns.GetCampaignAsync(campaignId, CancellationToken.None))!.Status);
        Assert.Equal(3, _sender.Requests.Count);
    }

    [PostgresFact]
    public async Task RateLimitSeries_DoesNotConsumeUnknownLimit()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        _sender.Handler = _ => SendResult.RateLimited(TimeSpan.FromSeconds(1));

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            var delivery = await CaptureAsync(processor, $"worker-{attempt}");
            await processor.ProcessAsync(delivery, CancellationToken.None);
            await ExpireLease(delivery.Id);
            Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(CancellationToken.None));
            var recovered = await ReadDelivery(delivery.Id);
            Assert.Equal(DeliveryStatus.Waiting, recovered.DeliveryStatus);
            Assert.Equal(attempt, recovered.AttemptCount);
            Assert.Equal(0, recovered.UnknownCount);
            Assert.Null(recovered.NextAttemptAt);
        }
        Assert.Equal(3, _sender.Requests.Count);
    }

    private async Task<Delivery> CaptureAsync(IDeliveryProcessingService processor, string workerId) =>
        Assert.Single(await processor.CaptureBatchAsync(1, workerId, Lease, CancellationToken.None));

    private static void AssertDelayInRange(Delivery delivery, double minSeconds, double maxSeconds)
    {
        Assert.NotNull(delivery.NextAttemptAt);
        var delay = (delivery.NextAttemptAt!.Value - delivery.UpdatedAt).TotalSeconds;
        // Допуск на расхождение вызовов clock_timestamp() внутри одного оператора SQL.
        Assert.InRange(delay, minSeconds, maxSeconds + 0.05);
    }

    private async Task ExpireLease(Guid deliveryId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
    }

    private async Task AdvanceRetry(Guid deliveryId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE deliveries SET next_attempt_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
    }
}
