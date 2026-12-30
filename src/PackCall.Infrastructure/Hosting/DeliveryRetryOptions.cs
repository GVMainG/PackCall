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

    /// <summary>Доля случайной добавки к базовой задержке; 0.2 даёт 30–36 и 120–144 секунды по умолчанию.</summary>
    public double JitterFactor { get; set; } = 0.2;

    /// <summary>Базовая задержка после указанного числа неопределённостей: нижняя граница диапазона.</summary>
    public TimeSpan BaseDelay(int unknownCount) => unknownCount <= 1 ? FirstDelay : SecondDelay;

    /// <summary>Верхняя граница диапазона: базовая задержка плюс случайная добавка.</summary>
    public TimeSpan MaxDelay(int unknownCount) =>
        BaseDelay(unknownCount) + TimeSpan.FromTicks((long)Math.Round(BaseDelay(unknownCount).Ticks * JitterFactor));

    /// <summary>Проверяет допустимость политики повторов.</summary>
    public bool IsValid() =>
        MaxUnknownOutcomes >= 1 &&
        FirstDelay > TimeSpan.Zero &&
        SecondDelay > TimeSpan.Zero &&
        JitterFactor is >= 0 and <= 1;
}
