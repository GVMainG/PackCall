using PackCall.Core.Entities;
using PackCall.Core.Exceptions;

namespace PackCall.Core.Services;

/// <summary>Сценарии управления кампаниями для API.</summary>
/// <remarks>
/// Все операции поддерживают отмену через CancellationToken и могут выбросить
/// OperationCanceledException. Ошибки инфраструктуры передаются вызывающему коду.
/// Возвращаемые сущности используются внутри приложения; API преобразует их в HTTP-модели.
/// Нумерация страниц начинается с 1, размер страницы должен быть положительным.
/// </remarks>
public interface ICampaignService
{
    /// <summary>Создаёт черновик и доставки по снимку выборки. Null в contactIds означает все контакты.</summary>
    /// <remarks>
    /// При формировании доставок кампания имеет статус Forming и недоступна для изменения
    /// или запуска. После формирования доставок статус становится Draft.
    /// При ошибке или отмене создания предпринимается попытка удалить частичную кампанию.
    /// Без ключа идемпотентности каждый вызов создаёт новую кампанию. С ключом повтор совпадающего
    /// запроса возвращает прежнюю кампанию (включая стадию Forming), а изменённый запрос даёт конфликт.
    /// </remarks>
    /// <exception cref="ArgumentException">Выборка контактов или каналов некорректна.</exception>
    /// <exception cref="CampaignFormationException">Не удалось сформировать кампанию.</exception>
    /// <exception cref="CampaignContactsNotFoundException">Один или несколько выбранных контактов отсутствуют.</exception>
    /// <exception cref="CampaignRouteAmbiguousException">Канал имеет несколько включённых операторов без явного выбора.</exception>
    /// <exception cref="CampaignIdempotencyConflictException">Ключ уже использован с другим запросом.</exception>
    Task<Campaign> CreateCampaignAsync(string name, string messageText,
        IReadOnlyList<Guid>? contactIds, IReadOnlyList<string?> channels, CancellationToken ct,
        IReadOnlyList<(string Channel, string Name)>? operators = null, string? idempotencyKey = null,
        decimal telegramBudgetStars = 0);

    Task<Campaign> CreateRetryAsync(Guid parentId, IReadOnlyList<DeliveryStatus> statuses,
        IReadOnlyList<(string Channel, string Name)> operators, CancellationToken ct, decimal telegramBudgetStars = 0);

    /// <summary>Изменяет название и сообщение черновика и возвращает сохранённую кампанию.</summary>
    /// <exception cref="KeyNotFoundException">Кампания не найдена.</exception>
    /// <exception cref="InvalidOperationException">Кампания формируется, запущена, приостановлена или завершена.</exception>
    /// <exception cref="ArgumentException">Название или сообщение не заполнены.</exception>
    Task<Campaign> UpdateCampaignAsync(Guid campaignId, string name, string messageText, CancellationToken ct);

    /// <summary>Удаляет кампанию, если она не находится в обработке.</summary>
    /// <returns>True, если кампания удалена; false, если она не найдена.</returns>
    /// <exception cref="InvalidOperationException">Кампания находится в обработке или приостановлена.</exception>
    Task<bool> DeleteCampaignAsync(Guid campaignId, CancellationToken ct);

    /// <summary>Отменяет формирование: удаляет кампанию, только если она ещё Forming.</summary>
    /// <remarks>
    /// Проверка статуса атомарна: если формирование уже завершилось, черновик сохраняется.
    /// При отмене незавершённая кампания удаляется вместе с доставками.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">Кампания не найдена.</exception>
    /// <exception cref="DomainException">Кампания больше не формируется.</exception>
    Task CancelFormingAsync(Guid campaignId, CancellationToken ct);

    /// <summary>Запускает черновик; повторный запуск запущенной кампании не изменяет даты или доставки.</summary>
    /// <remarks>
    /// Закреплённый оператор должен оставаться включённым; незакреплённый маршрут закрепляется
    /// единственным включённым оператором канала. Возобновление закреплённый выбор не меняет.
    /// </remarks>
    /// <exception cref="KeyNotFoundException">Кампания не найдена.</exception>
    /// <exception cref="InvalidStatusTransitionException">Текущий статус не допускает запуск.</exception>
    /// <exception cref="ArgumentException">Название или сообщение не заполнены.</exception>
    /// <exception cref="ChannelOperatorUnavailableException">Выбранный оператор канала выключен или отсутствует.</exception>
    /// <exception cref="CampaignRouteAmbiguousException">Канал имеет несколько включённых операторов без закреплённого выбора.</exception>
    Task<Campaign> StartCampaignAsync(Guid campaignId, CancellationToken ct);

    /// <summary>Приостанавливает запущенную кампанию; уже начатые отправки могут завершиться.</summary>
    /// <remarks>Повторная пауза не меняет даты. Остальные доставки сохраняются для возобновления.</remarks>
    /// <exception cref="KeyNotFoundException">Кампания не найдена.</exception>
    /// <exception cref="DomainException">Текущий статус не допускает паузу или изменился конкурентно.</exception>
    Task<Campaign> PauseCampaignAsync(Guid campaignId, CancellationToken ct);

    /// <summary>Возобновляет приостановленную кампанию, сохраняя дату первого запуска.</summary>
    /// <remarks>Если все доставки уже завершены, кампания завершается сразу.</remarks>
    /// <exception cref="KeyNotFoundException">Кампания не найдена.</exception>
    /// <exception cref="DomainException">Текущий статус не допускает возобновление или изменился конкурентно.</exception>
    Task<Campaign> ResumeCampaignAsync(Guid campaignId, CancellationToken ct, bool confirmCurrent = false);

    /// <summary>Возвращает кампанию или null, если она не найдена.</summary>
    Task<Campaign?> GetCampaignAsync(Guid campaignId, CancellationToken ct);

    /// <summary>Возвращает кампанию и статистику в одном снимке данных или null.</summary>
    Task<CampaignDetails?> GetCampaignDetailsAsync(Guid campaignId, CancellationToken ct);

    /// <summary>Возвращает доставку или null, если она не найдена.</summary>
    Task<Delivery?> GetDeliveryAsync(Guid deliveryId, CancellationToken ct);

    /// <summary>Возвращает получателя или null, если он не найден.</summary>
    Task<Contact?> GetRecipientAsync(Guid recipientId, CancellationToken ct);

    /// <summary>Добавляет получателя в аудиторию будущих кампаний.</summary>
    /// <exception cref="ArgumentException">Email пуст или некорректен.</exception>
    /// <exception cref="DomainException">Получатель с таким email уже существует.</exception>
    Task<Contact> CreateRecipientAsync(string email, CancellationToken ct);

    /// <summary>Возвращает страницу всех получателей в порядке Id.</summary>
    Task<PageResult<Contact>> GetRecipientsAsync(int pageNumber, int pageSize, CancellationToken ct);

    /// <summary>Возвращает страницу кампаний в порядке Id и общее число кампаний.</summary>
    /// <exception cref="ArgumentOutOfRangeException">Номер или размер страницы меньше 1.</exception>
    Task<PageResult<Campaign>> GetCampaignsAsync(int pageNumber, int pageSize, CancellationToken ct);

    /// <summary>Возвращает страницу доставок кампании в порядке Id и общее число её доставок.</summary>
    /// <remarks>Для отсутствующей кампании возвращается пустая страница.</remarks>
    /// <exception cref="ArgumentOutOfRangeException">Номер или размер страницы меньше 1.</exception>
    Task<PageResult<Delivery>> GetDeliveriesAsync(Guid campaignId, int pageNumber, int pageSize, CancellationToken ct);
}
