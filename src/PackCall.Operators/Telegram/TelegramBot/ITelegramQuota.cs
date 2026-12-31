namespace PackCall.Operators.Telegram.TelegramBot;

/// <summary>Определяет ожидание разрешения на отправку в Telegram и паузу квоты.</summary>
public interface ITelegramQuota
{
    /// <summary>Ожидает разрешения на отправку в Telegram с учётом квоты бота.</summary>
    Task WaitForPermitAsync(CancellationToken ct);
    /// <summary>Приостанавливает квоту бота на время retryAfter после ограничения частоты.</summary>
    Task PauseAsync(TimeSpan retryAfter, CancellationToken ct);
    Task<bool> TryReserveStarsAsync(Guid campaignId, CancellationToken ct) => Task.FromResult(false);
    Task RefundStarsAsync(Guid campaignId, CancellationToken ct) => Task.CompletedTask;
}
