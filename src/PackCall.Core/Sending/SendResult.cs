namespace PackCall.Core.Sending;

/// <summary>Прямое подтверждение оператора для поздней сверки: числовой чат и положительный message_id.</summary>
public sealed record SendConfirmation(long ChatId, long MessageId);

/// <summary>Результат вызова канала отправки.</summary>
/// <param name="IsSuccess">Провайдер подтвердил приём сообщения; доставка адресату неизвестна.</param>
/// <param name="Error">Причина ошибки оператора, если вызов завершился ошибкой.</param>
public sealed record SendResult(bool IsSuccess, string? Error = null)
{
    public TimeSpan? RetryAfter { get; private init; }
    public bool ReleaseCapture { get; private init; }
    public bool MissingRetryAfter { get; private init; }

    /// <summary>Данные прямого подтверждения оператора, если канал их возвращает.</summary>
    public SendConfirmation? Confirmation { get; private init; }

    /// <summary>Создаёт успешный результат, когда провайдер подтвердил приём сообщения.</summary>
    public static SendResult Success(SendConfirmation? confirmation = null) => new(true) { Confirmation = confirmation };

    /// <summary>Создаёт результат ошибки с причиной отказа оператора.</summary>
    public static SendResult Failure(string error) =>
        new(false, Error: error);

    /// <summary>
    /// Создаёт результат ограничения частоты с временем повтора; неположительное время даёт ArgumentOutOfRangeException.
    /// </summary>
    public static SendResult RateLimited(TimeSpan retryAfter)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(retryAfter, TimeSpan.Zero);
        return new(false) { RetryAfter = retryAfter };
    }

    public static SendResult Reschedule(TimeSpan retryAfter, bool missingRetryAfter = false) =>
        RateLimited(retryAfter) with { ReleaseCapture = true, MissingRetryAfter = missingRetryAfter };
}
