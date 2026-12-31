namespace PackCall.Core.Sending;

/// <summary>Общее хранилище квоты отправки с числовым ключом и интервалом между слотами.</summary>
public interface ISendQuotaStore
{
    Task BindRouteAsync(OperatorKey route, long quotaId, CancellationToken ct) => Task.CompletedTask;

    /// <summary>Ожидает разрешения на отправку в рамках квоты с заданным интервалом между слотами.</summary>
    Task WaitForPermitAsync(long quotaId, TimeSpan interval, CancellationToken ct);
    async Task<TelegramSendPermit> WaitForDeliveryPermitAsync(long quotaId, TimeSpan interval, CancellationToken ct)
    {
        await WaitForPermitAsync(quotaId, interval, ct);
        return default;
    }
    /// <summary>Откладывает следующий слот квоты на заданное время после ограничения частоты.</summary>
    Task PauseAsync(long quotaId, TimeSpan retryAfter, CancellationToken ct);
    Task<bool> TryReserveTelegramStarsAsync(Guid campaignId, CancellationToken ct) => Task.FromResult(false);
    Task RefundTelegramStarsAsync(Guid campaignId, CancellationToken ct) => Task.CompletedTask;
    Task<TimeSpan?> GetTelegramDispatchDelayAsync(long quotaId, Guid? probeId, CancellationToken ct) =>
        Task.FromResult<TimeSpan?>(probeId.HasValue ? TimeSpan.FromSeconds(1) : null);
    Task RecordTelegramFeedbackAsync(long quotaId, Guid? probeId, TelegramFeedback feedback,
        TimeSpan[] circuitIntervals, CancellationToken ct) => Task.CompletedTask;
}

public readonly record struct TelegramSendPermit(TimeSpan? RetryAfter, Guid? ProbeId = null);

public enum TelegramFeedback
{
    Definitive,
    TemporaryFailure,
    RateLimited,
    RateLimitedWithoutDelay,
    Inconclusive
}
