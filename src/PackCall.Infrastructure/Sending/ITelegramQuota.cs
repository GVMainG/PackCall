namespace PackCall.Infrastructure.Sending;

public interface ITelegramQuota
{
    Task WaitForPermitAsync(CancellationToken ct);
    Task PauseAsync(TimeSpan retryAfter, CancellationToken ct);
}
