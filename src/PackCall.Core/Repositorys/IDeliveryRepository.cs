using PackCall.Core.Entities;
using PackCall.Core.Sending;

namespace PackCall.Core.Repositorys
{
    /// <summary>Определяет операции хранилища доставок: формирование из снимка, захват с закреплением и завершение.</summary>
    public interface IDeliveryRepository
    {
        /// <summary>Атомарно записывает доставки по снимку кампании в Forming и возвращает число вставок.</summary>
        Task<int> FormDeliveriesFromSnapshotAsync(Guid campaignId, CancellationToken ct);
        /// <summary>Возвращает доставку по идентификатору или null, если она не найдена.</summary>
        Task<Delivery?> Get(Guid id, CancellationToken ct);
        /// <summary>Возвращает свежее состояние доставки без использования отслеживаемого снимка EF.</summary>
        Task<Delivery?> GetFresh(Guid id, CancellationToken ct);
        /// <summary>Возвращает страницу в порядке Id и общее число доставок кампании; нумерация с 1.</summary>
        Task<PageResult<Delivery>> GetPage(Guid campaignId, int pageNumber, int pageSize, CancellationToken ct);

        /// <summary>
        /// Атомарно выбирает не более <paramref name="batchSize"/> доставок со статусом "Ожидает"
        /// только у запущенных кампаний,
        /// переводит их в "Отправляется", записывает идентификатор воркера и срок закрепления
        /// и возвращает только успешно захваченные доставки.
        /// Закреплённые доставки отбираются по доступным включённым парам канал/оператор из
        /// <paramref name="allowed"/> до LIMIT; null — все включённые пары, пустой набор — ничего.
        /// Legacy-доставки без оператора доступны только набору с владельцем зарегистрированного канального ключа.
        /// </summary>
        Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
            int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
            IReadOnlySet<OperatorKey>? allowed = null);

        /// <summary>
        /// Регистрирует следующую попытку только при действующем закреплении и запущенной кампании.
        /// Подтверждение регистрации служит границей права на вызов оператора.
        /// </summary>
        /// <returns>Номер зарегистрированной попытки или null, если право не подтверждено.</returns>
        Task<int?> RegisterAttemptAsync(Guid deliveryId, string workerId, DateTime lockExpiresAt, CancellationToken ct,
            long? subscriptionBotId = null);

        /// <summary>
        /// Атомарно возвращает доставки со статусом "Отправляется" и истёкшим сроком закрепления
        /// в статус "Ожидает" либо в конечный "Исход неизвестен" при исчерпании лимита неопределённых исходов.
        /// Зарегистрированная попытка без исхода расходует одну неопределённость и назначает время повтора.
        /// Возвращает затронутые доставки.
        /// </summary>
        Task<IReadOnlyList<Delivery>> ReleaseExpiredLocksAsync(CancellationToken ct);

        /// <summary>
        /// Фиксирует отказ при оставшейся неопределённости прежней попытки: расходует лимит повторов
        /// и назначает следующий повтор либо конечный Unknown. Только для действующего закрепления.
        /// </summary>
        /// <returns>Обновлённая доставка или null, если закрепление уже изменилось.</returns>
        Task<Delivery?> TryRecordUncertainRejectionAsync(
            Guid deliveryId, string workerId, DateTime lockExpiresAt, CancellationToken ct);

        /// <summary>Возвращает неотправленную доставку в Waiting только при совпадении владельца и срока закрепления.</summary>
        /// <returns>Освобождённая доставка или null, если закрепление уже изменилось.</returns>
        Task<Delivery?> ReleaseCapturedAsync(
            Guid deliveryId, string workerId, DateTime lockExpiresAt, DateTime now, CancellationToken ct);

        /// <summary>Назначает время возврата в очередь только для ещё действующего закрепления.</summary>
        Task<bool> DeferCapturedAsync(
            Guid deliveryId, string workerId, DateTime lockExpiresAt, TimeSpan retryAfter, CancellationToken ct);

        Task<Delivery?> RescheduleCapturedAsync(Guid deliveryId, string workerId, DateTime lockExpiresAt,
            TimeSpan retryAfter, bool attempted, CancellationToken ct);

        /// <summary>
        /// Сохраняет конечный результат только для исходного, ещё действующего закрепления.
        /// Возвращает false при отклонении; ошибки хранения и отмена распространяются вызывающему коду.
        /// </summary>
        Task<bool> TryCompleteAsync(Delivery delivery, string? workerId, DateTime? lockExpiresAt, CancellationToken ct);

        /// <summary>
        /// Проверяет, есть ли у кампании доставки в статусах "Ожидает" или "Отправляется".
        /// </summary>
        Task<bool> HasPendingDeliveriesAsync(Guid campaignId, CancellationToken ct);

        /// <summary>
        /// Выявляет пропуски журнала: нумерованные записи не покрывают диапазон 1..transition_count.
        /// Строки без номера до введения нумерации не учитываются и пропуск не создают.
        /// </summary>
        Task<IReadOnlyList<DeliveryJournalGap>> GetJournalGapsAsync(Guid campaignId, CancellationToken ct);

        /// <summary>
        /// Применяет проверенный поздний успех зарегистрированной попытки без действующего закрепления.
        /// Не понижает Sent и не удваивает счётчики; повторное подтверждение идемпотентно.
        /// </summary>
        /// <returns>Результат записи или null, если доставка уже Sent, попытка неизвестна или доставка удалена.</returns>
        Task<LateSuccessResult?> TryApplyLateSuccessAsync(Guid deliveryId, int attemptNo, CancellationToken ct);

        /// <summary>Прекращает незапущенные попытки повтора в подтверждённой цепочке.</summary>
        Task<IReadOnlyList<RetryCancellation>> CancelSupersededRetriesAsync(Guid? rootId, CancellationToken ct);
    }
}
