using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Sending;

namespace PackCall.Core.Services;

/// <summary>Сценарии фоновой обработки доставок для обработчика в API.</summary>
/// <remarks>
/// Все операции поддерживают отмену через CancellationToken и могут выбросить
/// OperationCanceledException. Ошибки инфраструктуры передаются вызывающему коду.
/// Атомарность захвата и сохранение результатов обеспечивают реализации репозиториев.
/// </remarks>
public interface IDeliveryProcessingService
{
    /// <summary>Атомарно захватывает ожидающие доставки запущенных кампаний и фиксирует захват в журнале.</summary>
    /// <returns>Не более batchSize доставок, закреплённых за указанным воркером.</returns>
    /// <remarks>Повторный вызов захватывает следующий доступный пакет, не ранее захваченные доставки.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">Размер пакета или срок закрепления не положителен.</exception>
    /// <exception cref="ArgumentException">Идентификатор воркера не заполнен.</exception>
    Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
        int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
        IReadOnlySet<OperatorKey>? allowed = null);

    /// <summary>Обрабатывает одну доставку из захваченного пакета и проверяет завершение её кампании.</summary>
    /// <remarks>
    /// Подтверждение приёма провайдером переводит доставку в Sent, явная ошибка — в Failed.
    /// Повторная обработка конечной доставки запрещена.
    /// При исключении отправителя доставка остаётся закреплённой до восстановления по сроку.
    /// Подтверждённое ограничение частоты с retry_after назначает новый срок возврата.
    /// Вызывающий обработчик передаёт только доставку, захваченную им, до истечения закрепления.
    /// При паузе кампании не начинает отправку и освобождает доставку для последующего возобновления.
    /// </remarks>
    /// <exception cref="ArgumentNullException">Доставка равна null.</exception>
    /// <exception cref="DomainException">Доставка не в обработке или кампания не запущена и не приостановлена.</exception>
    /// <exception cref="KeyNotFoundException">Кампания доставки не найдена.</exception>
    /// <param name="ct">Отмена обработки: истечение закрепления, остановка вызовов или остановка процесса.</param>
    /// <param name="shutdownCt">
    /// Отмена остановки процесса. Повтор сохранения подтверждения переживает истечение закрепления
    /// и краткий отказ БД в пределах своего срока; при остановке процесса этот токен прерывает повтор.
    /// </param>
    /// <param name="canStart">Проверяет допуск Worker непосредственно перед регистрацией попытки.</param>
    Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null);

    /// <summary>
    /// Возвращает доставки с истёкшим закреплением в Waiting, записывает возврат в журнал
    /// и завершает активные кампании без незавершённых доставок.
    /// Зарегистрированная попытка без исхода расходует неопределённость; при исчерпании лимита доставка получает Unknown.
    /// </summary>
    /// <returns>Количество возвращённых доставок; повторный вызов не затрагивает уже возвращённые доставки.</returns>
    Task<int> ReleaseExpiredLocksAsync(CancellationToken ct);

    /// <summary>Завершает запущенную кампанию, если у неё нет ожидающих или обрабатываемых доставок.</summary>
    /// <returns>True, если кампания завершена этим вызовом; иначе false.</returns>
    /// <remarks>
    /// Ошибочные доставки не препятствуют завершению. Повторная проверка завершённой кампании не меняет даты.
    /// Запущенная кампания без доставок также может быть завершена.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">Кампания не найдена.</exception>
    Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct);
}
