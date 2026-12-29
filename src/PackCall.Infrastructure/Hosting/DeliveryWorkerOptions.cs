namespace PackCall.Infrastructure.Hosting;

/// <summary>Настройки фоновой обработки доставок.</summary>
public sealed class DeliveryWorkerOptions
{
    public const string SectionName = "DeliveryWorker";

    /// <summary>Количество параллельных обработчиков.</summary>
    public int Parallelism { get; set; } = 4;
    /// <summary>Максимальное число доставок в пакете одного обработчика; обрабатываются по очереди.</summary>
    public int BatchSize { get; set; } = 10;
    /// <summary>Срок закрепления всего пакета, включая ожидание обработки.</summary>
    public TimeSpan LockDuration { get; set; } = TimeSpan.FromSeconds(90);
    public TimeSpan IdleDelay { get; set; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan RecoveryInterval { get; set; } = TimeSpan.FromSeconds(15);
    public TimeSpan ErrorDelay { get; set; } = TimeSpan.FromSeconds(5);
    /// <summary>Срок ожидания доступности БД и схемы при запуске Worker.</summary>
    public TimeSpan DbWaitTimeout { get; set; } = TimeSpan.FromSeconds(60);
    /// <summary>Общий срок уже начатых вызовов при штатной остановке.</summary>
    public TimeSpan ShutdownCallTimeout { get; set; } = TimeSpan.FromSeconds(20);
    /// <summary>Срок записи результатов после прерывания вызовов при штатной остановке.</summary>
    public TimeSpan ShutdownWriteTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Проверяет допустимость настроек обработки: диапазоны параллелизма, пакета и задержек.</summary>
    public bool IsValid() =>
        Parallelism is >= 1 and <= 64 &&
        BatchSize >= 1 &&
        LockDuration >= TimeSpan.FromSeconds(10) &&
        IdleDelay > TimeSpan.Zero &&
        RecoveryInterval > TimeSpan.Zero &&
        ErrorDelay > TimeSpan.Zero &&
        DbWaitTimeout > TimeSpan.Zero &&
        ShutdownCallTimeout > TimeSpan.Zero &&
        ShutdownWriteTimeout > TimeSpan.Zero &&
        RecoveryInterval < TimeSpan.FromMinutes(2) &&
        LockDuration <= TimeSpan.FromMinutes(2) - RecoveryInterval;
}
