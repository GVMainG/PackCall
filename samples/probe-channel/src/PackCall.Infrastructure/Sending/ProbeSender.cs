using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

// Тестовое подтверждение пробной доставки: реальной отправки нет, только окружение test.
public sealed class ProbeSender(string operatorName) : IMessageSender
{
    public string OperatorName { get; } = operatorName;

    public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct) =>
        Task.FromResult(SendResult.Success());
}
