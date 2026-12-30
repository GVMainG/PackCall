namespace PackCall.Core.Sending;

/// <summary>Оператор, который получает разрешение квоты до регистрации попытки.</summary>
public interface IQuotaControlledSender : IMessageSender
{
    Task<SendResult?> SendWhenAdmittedAsync(SendRequest request,
        Func<CancellationToken, Task<bool>> registerAttempt, CancellationToken ct);
}
