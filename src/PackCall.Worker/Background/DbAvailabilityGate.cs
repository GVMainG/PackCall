namespace PackCall.Worker.Background;

/// <summary>Признак доступности БД: при обрыве Worker прекращает новые захваты и регистрации до проверки соединения.</summary>
public sealed class DbAvailabilityGate
{
    private int _available = 1;

    /// <summary>Доступна ли БД для новых захватов и регистраций.</summary>
    public bool IsAvailable => Volatile.Read(ref _available) == 1;

    /// <summary>Отмечает потерю связи с БД.</summary>
    public void MarkUnavailable() => Interlocked.Exchange(ref _available, 0);

    /// <summary>Отмечает восстановленную и проверенную связь с БД.</summary>
    public void MarkAvailable() => Interlocked.Exchange(ref _available, 1);
}
