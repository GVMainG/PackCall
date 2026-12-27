namespace PackCall.Core.Diagnostics;

/// <summary>Безопасный неизменяемый снимок настроек оператора для измерений: без URL, токенов и иных секретов.</summary>
public sealed record OperatorMeasurementProfile(string Mode, TimeSpan Timeout, bool SimulateErrors)
{
    public static OperatorMeasurementProfile Default { get; } = new("inprocess", TimeSpan.FromSeconds(5), false);
}
