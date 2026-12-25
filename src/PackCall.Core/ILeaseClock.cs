namespace PackCall.Core;

/// <summary>Время БД используется только для расчёта оставшегося срока закрепления с запасом перед отправкой.</summary>
public interface ILeaseClock
{
    /// <summary>Возвращает текущее время UTC по часам базы данных.</summary>
    Task<DateTime> GetUtcNowAsync(CancellationToken ct);
}
