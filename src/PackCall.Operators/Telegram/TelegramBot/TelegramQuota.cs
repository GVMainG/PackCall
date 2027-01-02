using PackCall.Core.Sending;

namespace PackCall.Operators.Telegram.TelegramBot;

/// <summary>Предоставляет разрешения на отправку и паузы квоты конкретного бота через общее хранилище.</summary>
public sealed class TelegramQuota(ISendQuotaStore store, long quotaId, TimeSpan interval, TimeSpan[]? circuitIntervals = null,
    OperatorKey? route = null)
    : ITelegramQuota
{
    internal static readonly TimeSpan[] DefaultCircuitIntervals =
        [TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(120),
         TimeSpan.FromSeconds(240), TimeSpan.FromSeconds(300)];
    private readonly OperatorKey _route = route ?? TelegramBotModule.RouteKey;

    internal long BotId => quotaId;
    /// <inheritdoc/>
    public async Task WaitForPermitAsync(CancellationToken ct)
    {
        await store.BindRouteAsync(_route, quotaId, ct);
        await store.WaitForPermitAsync(quotaId, interval, ct);
    }

    internal async Task<TelegramSendPermit> WaitForDeliveryPermitAsync(CancellationToken ct)
    {
        await store.BindRouteAsync(_route, quotaId, ct);
        return await store.WaitForDeliveryPermitAsync(quotaId, interval, ct);
    }

    internal Task<TimeSpan?> GetDispatchDelayAsync(Guid? probeId, CancellationToken ct) =>
        store.GetTelegramDispatchDelayAsync(quotaId, probeId, ct);

    internal Task RecordFeedbackAsync(Guid? probeId, TelegramFeedback feedback, CancellationToken ct) =>
        store.RecordTelegramFeedbackAsync(quotaId, probeId, feedback, circuitIntervals ?? DefaultCircuitIntervals, ct);

    /// <inheritdoc/>
    public Task PauseAsync(TimeSpan retryAfter, CancellationToken ct) => store.PauseAsync(quotaId, retryAfter, ct);

    public Task<bool> TryReserveStarsAsync(Guid campaignId, CancellationToken ct) =>
        store.TryReserveTelegramStarsAsync(campaignId, ct);

    public Task RefundStarsAsync(Guid campaignId, CancellationToken ct) => store.RefundTelegramStarsAsync(campaignId, ct);
}
