namespace PackCall.Infrastructure.Hosting;

/// <summary>Настройки ограничения автоматических повторов доставки.</summary>
public sealed class DeliveryRetryOptions
{
    public const string SectionName = "DeliveryRetry";

    /// <summary>Лимит неопределённых исходов; по исчерпании доставка получает Unknown.</summary>
    public int MaxUnknownOutcomes { get; set; } = 3;

    /// <summary>Базовая задержка после первой неопределённости.</summary>
    public TimeSpan FirstDelay { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Базовая задержка после второй и последующих неопределённостей.</summary>
    public TimeSpan SecondDelay { get; set; } = TimeSpan.FromSeconds(120);

    /// <summary>Случайная добавка к базовой задержке; по умолчанию диапазоны 30–36 и 120–144 секунды.</summary>
    public TimeSpan Jitter { get; set; } = TimeSpan.FromSeconds(6);

    /// <summary>Проверяет допустимость политики повторов.</summary>
    public bool IsValid() =>
        MaxUnknownOutcomes >= 1 &&
        FirstDelay > TimeSpan.Zero &&
        SecondDelay > TimeSpan.Zero &&
        Jitter >= TimeSpan.Zero;
}
