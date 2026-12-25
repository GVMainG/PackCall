namespace PackCall.Operators.Telegram.TelegramBot;

/// <summary>Определяет ожидание разрешения на отправку в Telegram и паузу квоты.</summary>
public interface ITelegramQuota
{
    Task WaitForPermitAsync(CancellationToken ct);
    Task PauseAsync(TimeSpan retryAfter, CancellationToken ct);
}
