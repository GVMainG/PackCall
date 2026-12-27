using PackCall.Core.Sending;

namespace PackCall.Operators.Email.EmailMockAgnostic;

/// <summary>
/// Имитирует отправку email внутри процесса и отклоняет примерно 1 % запросов при включённой симуляции ошибок.
/// </summary>
public sealed class MockEmailSender(bool simulateErrors, Func<double>? nextDouble = null) : IMessageSender
{
    /// <inheritdoc/>
    public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EmailRequestValidation.Validate(request);
        var result = simulateErrors && (nextDouble?.Invoke() ?? Random.Shared.NextDouble()) < 0.01
            ? SendResult.Failure("SimulatedOperatorRejected") : SendResult.Success();
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(result);
    }
}
