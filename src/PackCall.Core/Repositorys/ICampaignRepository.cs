using PackCall.Core.Entities;

namespace PackCall.Core.Repositorys
{
    /// <summary>Определяет операции хранилища кампаний: чтение, создание со снимком, смену статусов и удаление.</summary>
    public interface ICampaignRepository
    {
        /// <summary>Возвращает кампанию по идентификатору или null, если она не найдена.</summary>
        Task<Campaign?> GetAsync(Guid id, CancellationToken ct);
        /// <summary>Возвращает кампанию с этим ключом идемпотентности или null.</summary>
        Task<Campaign?> GetByIdempotencyKeyAsync(string key, CancellationToken ct);
        /// <summary>Возвращает кампанию со статистикой доставок и итогами формирования в одном снимке или null.</summary>
        Task<CampaignDetails?> GetDetailsAsync(Guid id, CancellationToken ct);
        /// <summary>Возвращает каналы, сохранённые в снимке кампании.</summary>
        Task<IReadOnlyList<string>> GetChannelsAsync(Guid id, CancellationToken ct);
        /// <summary>Маршруты кампании в порядке канала: закреплённый оператор или null.</summary>
        Task<IReadOnlyList<(string Channel, string? Operator)>> GetRoutesAsync(Guid id, CancellationToken ct);
        /// <summary>
        /// Возвращает страницу в порядке Id и общее число кампаний; нумерация с 1.
        /// </summary>
        Task<PageResult<Campaign>> GetPage(int pageNumber, int pageSize, CancellationToken ct);
        /// <summary>Атомарно сохраняет кампанию и снимок. Возвращает false, если выбранный контакт отсутствует.</summary>
        Task<bool> CreateWithSnapshotAsync(Campaign campaign, Guid[]? contactIds,
            IReadOnlyList<string> channels, CancellationToken ct,
            IReadOnlyDictionary<string, string>? operators = null);
        Task<Campaign> CreateRetryAsync(Guid parentId, IReadOnlyList<DeliveryStatus> statuses,
            IReadOnlyDictionary<string, string> operators, CancellationToken ct, decimal telegramBudgetStars = 0);
        /// <summary>Сохраняет название и текст, если кампания всё ещё черновик; возвращает false при смене статуса.</summary>
        Task<bool> TryUpdateDraftDetailsAsync(Campaign campaign, CancellationToken ct);
        /// <summary>Сохраняет только статус и даты, если статус в БД всё ещё равен ожидаемому.</summary>
        Task<bool> TryUpdateStatusAsync(Campaign campaign, CampaignStatus expectedStatus, CancellationToken ct);
        /// <summary>
        /// Атомарно закрепляет незакреплённые маршруты и меняет статус, если он равен ожидаемому.
        /// False — проигравший конкурентный старт: ключи не перезаписаны, статус не изменён.
        /// </summary>
        Task<bool> TryStartAsync(Campaign campaign, CampaignStatus expectedStatus,
            IReadOnlyList<(string Channel, string Operator)> routes, CancellationToken ct);
        /// <summary>Завершает запущенные кампании без незавершённых доставок и возвращает число завершённых.</summary>
        Task<int> CompleteFinishedCampaignsAsync(CancellationToken ct);
        /// <summary>Завершает непустой связанный повтор из Draft или Paused, если все исходы конечны.</summary>
        Task<bool> TryCompleteFinishedRetryAsync(Guid campaignId, CancellationToken ct);
        /// <summary>Переводит формируемую кампанию в черновик; возвращает false, если статус уже не Forming.</summary>
        Task<bool> TryPublishDraftAsync(Campaign campaign, CancellationToken ct);
        /// <summary>Удаляет неактивную кампанию и возвращает исход: не найдена, удалена или ещё активна.</summary>
        Task<CampaignDeleteResult> DeleteIfInactiveAsync(Guid id, CancellationToken ct);
        /// <summary>Удаляет кампанию в статусе Forming, если она существует.</summary>
        Task DeleteIfFormingAsync(Guid id, CancellationToken ct);
        /// <summary>Атомарно удаляет кампанию, только если она ещё Forming; false — статус изменился или кампания исчезла.</summary>
        Task<bool> TryCancelFormingAsync(Guid id, CancellationToken ct);
    }

    /// <summary>Перечисляет исходы удаления неактивной кампании: не найдена, удалена, ещё активна.</summary>
    public enum CampaignDeleteResult
    {
        NotFound,
        Deleted,
        Active,
        HasRetries
    }
}
