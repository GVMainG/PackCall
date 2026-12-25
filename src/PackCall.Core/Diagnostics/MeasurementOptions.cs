namespace PackCall.Core.Diagnostics;

/// <summary>Сбор включается явно. Содержимое конфигурации и переменные окружения не экспортируются.</summary>
public sealed record MeasurementOptions
{
    public bool Enabled { get; init; }
    public Guid SessionId { get; init; }
    public string OutputDirectory { get; init; } = "";
    public TimeSpan Interval { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Проверяет настройки включённого сбора; бросает ArgumentException при незаполненных полях или неположительном интервале.
    /// </summary>
    public void Validate()
    {
        if (Enabled && (SessionId == Guid.Empty || string.IsNullOrWhiteSpace(OutputDirectory) || Interval <= TimeSpan.Zero))
            throw new ArgumentException("Invalid measurement settings.");
    }
}

/// <summary>Фиксирует действующие настройки воркера для метаданных сессии измерений.</summary>
public sealed record EffectiveMeasurementSettings(
    int Parallelism, int BatchSize, double LockDurationSeconds,
    double RecoveryIntervalSeconds, double IdleDelaySeconds, double ErrorDelaySeconds,
    double HttpTimeoutSeconds, bool SimulateErrors, string OperatorMode);
