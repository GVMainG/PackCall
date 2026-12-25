using PackCall.Core.Entities;

namespace PackCall.Core.Repositorys
{
    /// <summary>Определяет операции хранилища кампаний: чтение, создание со снимком, смену статусов и удаление.</summary>
    public interface ICampaignRepository
    {
        Task<Campaign?> GetAsync(Guid id, CancellationToken ct);
        Task<CampaignDetails?> GetDetailsAsync(Guid id, CancellationToken ct);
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
        Task<bool> TryUpdateDraftDetailsAsync(Campaign campaign, CancellationToken ct);
        /// <summary>Сохраняет только статус и даты, если статус в БД всё ещё равен ожидаемому.</summary>
        Task<bool> TryUpdateStatusAsync(Campaign campaign, CampaignStatus expectedStatus, CancellationToken ct);
        /// <summary>
        /// Атомарно закрепляет незакреплённые маршруты и меняет статус, если он равен ожидаемому.
        /// False — проигравший конкурентный старт: ключи не перезаписаны, статус не изменён.
        /// </summary>
        Task<bool> TryStartAsync(Campaign campaign, CampaignStatus expectedStatus,
            IReadOnlyList<(string Channel, string Operator)> routes, CancellationToken ct);
        Task<int> CompleteFinishedCampaignsAsync(CancellationToken ct);
        Task<bool> TryPublishDraftAsync(Campaign campaign, CancellationToken ct);
        Task<CampaignDeleteResult> DeleteIfInactiveAsync(Guid id, CancellationToken ct);
        Task DeleteIfFormingAsync(Guid id, CancellationToken ct);
    }

    /// <summary>Перечисляет исходы удаления неактивной кампании: не найдена, удалена, ещё активна.</summary>
    public enum CampaignDeleteResult
    {
        NotFound,
        Deleted,
        Active
    }
}
