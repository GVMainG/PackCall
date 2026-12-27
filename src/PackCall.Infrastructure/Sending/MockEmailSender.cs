using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

public interface IOperatorRandom { double NextDouble(); }
public sealed class OperatorRandom : IOperatorRandom
{
    public double NextDouble() => Random.Shared.NextDouble();
}

public sealed class MockEmailSender(IOperatorRandom random, bool simulateErrors) : IMessageSender
{
    public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EmailRequestValidation.Validate(request);
        var result = simulateErrors && random.NextDouble() < 0.01
            ? SendResult.Failure("SimulatedOperatorRejected") : SendResult.Success();
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(result);
    }
}
