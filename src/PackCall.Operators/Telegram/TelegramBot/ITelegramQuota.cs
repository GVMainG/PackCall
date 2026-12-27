namespace PackCall.Operators.Telegram.TelegramBot;

public interface ITelegramQuota
{
    Task WaitForPermitAsync(CancellationToken ct);
    Task PauseAsync(TimeSpan retryAfter, CancellationToken ct);
}
