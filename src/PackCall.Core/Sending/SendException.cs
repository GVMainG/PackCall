using PackCall.Core.Diagnostics;

namespace PackCall.Core.Sending;

/// <summary>Ожидаемый отказ отправки с безопасным кодом и категорией измерения.</summary>
public abstract class SendException(string code, Outcome outcome) : Exception(code), IMeasuredFailure
{
    public Outcome MeasurementOutcome { get; } = outcome;
}
