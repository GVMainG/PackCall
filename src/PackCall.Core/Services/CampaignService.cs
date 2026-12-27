using PackCall.Core.Channels;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Exceptions;

namespace PackCall.Core.Services;

// Управляет жизненным циклом кампании и формирует очередь доставок для её аудитории.
public sealed class CampaignService(
    ICampaignRepository campaignRepository,
    IDeliveryRepository deliveryRepository,
    IContactRepository recipientRepository,
    IOperatorCatalog catalog) : ICampaignService
{
    public async Task<Guid> CreateCampaignSnapshotAsync(string name, string messageText,
        IReadOnlyList<Guid>? contactIds, IReadOnlyList<string?> channels, CancellationToken ct)
    {
        var (contacts, channelSnapshot, _) = ValidateSelection(contactIds, channels, null, ct);
        var campaign = CreateFormingCampaign(name, messageText);
        if (!await campaignRepository.CreateWithSnapshotAsync(campaign, contacts, channelSnapshot, ct))
            throw new CampaignContactsNotFoundException();
        return campaign.Id;
    }

    public async Task<Campaign> CreateCampaignAsync(string name, string messageText,
        IReadOnlyList<Guid>? contactIds, IReadOnlyList<string?> channels, CancellationToken ct,
        IReadOnlyList<(string Channel, string Name)>? operators = null)
    {
        var (contacts, channelSnapshot, selectedOperators) = ValidateSelection(contactIds, channels, operators, ct);
        var campaign = CreateFormingCampaign(name, messageText);
        try
        {
            if (await campaignRepository.CreateWithSnapshotAsync(campaign, contacts, channelSnapshot, ct, selectedOperators))
            {
                await FormDeliveriesFromSnapshotAsync(campaign.Id, ct);
                ct.ThrowIfCancellationRequested();
                campaign.StatusFromFormingToDraft();
                if (!await campaignRepository.TryPublishDraftAsync(campaign, ct))
                    throw new InvalidOperationException("Не удалось перевести формируемую кампанию в черновик.");
                return campaign;
            }
        }
        catch (Exception creationError)
        {
            try
            {
                // Отмена запроса не должна прерывать удаление уже сохранённой части кампании.
                await campaignRepository.DeleteIfFormingAsync(campaign.Id, CancellationToken.None);
            }
            catch (Exception cleanupError)
            {
                throw new CampaignFormationException(new AggregateException(
                    "Не удалось удалить частично сформированную кампанию.", creationError, cleanupError));
            }
            if (creationError is OperationCanceledException && ct.IsCancellationRequested)
                throw;
            throw new CampaignFormationException(creationError);
        }

        throw new CampaignContactsNotFoundException();
    }

    private (Guid[]? Contacts, List<string> Channels, Dictionary<string, string>? Operators) ValidateSelection(
        IReadOnlyList<Guid>? contactIds, IReadOnlyList<string?> channels,
        IReadOnlyList<(string Channel, string Name)>? operators, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(channels);
        var selectedContacts = contactIds?.Distinct().ToArray();
        if (selectedContacts is { Length: 0 })
            throw new ArgumentException("Укажите хотя бы один контакт.", nameof(contactIds));

        var selectedChannels = channels.Distinct(StringComparer.Ordinal).ToArray();
        if (selectedChannels.Length == 0)
            throw new ArgumentException("Укажите хотя бы один канал.", nameof(channels));

        var channelSnapshot = new List<string>(selectedChannels.Length);
        foreach (var channel in selectedChannels)
        {
            if (channel is null || !ChannelRegistry.Names.Contains(channel, StringComparer.Ordinal))
                throw new ArgumentException($"Неизвестный канал: '{channel}'.", nameof(channels));
            channelSnapshot.Add(channel);
        }

        Dictionary<string, string>? selectedOperators = null;
        if (operators is not null)
        {
            selectedOperators = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (channel, name) in operators)
            {
                if (!channelSnapshot.Contains(channel, StringComparer.Ordinal))
                    throw new ArgumentException(
                        $"Оператор '{name}' выбран для канала '{channel}', которого нет в channels.", nameof(operators));
                if (!catalog.Routes.Any(route => route.Channel == channel && route.Name == name))
                    throw new ArgumentException($"Неизвестная пара оператора: '{channel}/{name}'.", nameof(operators));
                if (!selectedOperators.TryAdd(channel, name))
                    throw new ArgumentException($"Канал '{channel}' выбран в operators более одного раза.", nameof(operators));
            }
        }

        // Неоднозначность ловится до создания: черновик без явного выбора не должен скрывать конфликт маршрутов.
        foreach (var channel in channelSnapshot)
        {
            if (selectedOperators is not null && selectedOperators.ContainsKey(channel))
                continue;
            var enabled = EnabledOperators(channel);
            if (enabled.Count > 1)
                throw new CampaignRouteAmbiguousException(channel, enabled.Select(route => route.Name).ToArray());
        }

        return (selectedContacts, channelSnapshot, selectedOperators);
    }

    private IReadOnlyList<OperatorRoute> EnabledOperators(string channel) =>
        catalog.Routes.Where(route => route.Enabled && route.Channel == channel).ToArray();

    public Task<int> FormDeliveriesFromSnapshotAsync(Guid campaignId, CancellationToken ct) =>
        deliveryRepository.FormDeliveriesFromSnapshotAsync(campaignId, ct);

    private static Campaign CreateFormingCampaign(string name, string messageText)
    {
        var campaign = Campaign.Create(name, messageText);
        campaign.StatusFromDraftToForming();
        return campaign;
    }

    public async Task<Campaign> UpdateCampaignAsync(Guid campaignId, string name, string messageText, CancellationToken ct)
    {
        var campaign = await GetRequiredCampaignAsync(campaignId, ct);
        // Переименование не проверяет старый текст заново; статус и обязательные поля проверяет UpdateDetails.
        if (campaign.Status == CampaignStatus.Draft && messageText != campaign.MessageText &&
            !string.IsNullOrWhiteSpace(messageText))
        {
            var runeCount = messageText.EnumerateRunes().Count();
            foreach (var channel in await campaignRepository.GetChannelsAsync(campaignId, ct))
            {
                if (ChannelRegistry.Resolve(channel).MaxMessageLength is { } limit && runeCount > limit)
                    throw new ArgumentException($"Для {channel} текст сообщения должен содержать не более {limit} символов.", nameof(messageText));
            }
        }
        campaign.UpdateDetails(name, messageText, DateTime.UtcNow);
        ct.ThrowIfCancellationRequested();
        return await campaignRepository.UpdateAsync(campaign, ct);
    }

    public async Task<bool> DeleteCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = await campaignRepository.DeleteIfInactiveAsync(campaignId, ct);
        if (result == CampaignDeleteResult.Active)
            throw new InvalidOperationException("Нельзя удалить запущенную или приостановленную кампанию.");
        return result == CampaignDeleteResult.Deleted;
    }

    public async Task<Campaign> StartCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        var campaign = await GetRequiredCampaignAsync(campaignId, ct);

        if (campaign.Status == CampaignStatus.InProgress)
            return campaign;

        ct.ThrowIfCancellationRequested();
        var toPin = new List<(string Channel, string Operator)>();
        if (campaign.Status == CampaignStatus.Draft)
        {
            foreach (var (channel, pinned) in await campaignRepository.GetRoutesAsync(campaignId, ct))
            {
                if (pinned is not null)
                {
                    // INV-2: закреплённый ключ не подменяется альтернативой, даже если она включена.
                    if (!catalog.Routes.Any(route => route.Enabled && route.Channel == channel && route.Name == pinned))
                        throw new ChannelOperatorUnavailableException(channel);
                    continue;
                }
                var enabled = EnabledOperators(channel);
                if (enabled.Count == 0)
                    throw new ChannelOperatorUnavailableException(channel);
                if (enabled.Count > 1)
                    throw new CampaignRouteAmbiguousException(channel, enabled.Select(route => route.Name).ToArray());
                toPin.Add((channel, enabled[0].Name));
            }
        }
        ct.ThrowIfCancellationRequested();
        campaign.StatusFromDraftToInProgress();
        if (!await deliveryRepository.HasPendingDeliveriesAsync(campaign.Id, ct))
            campaign.StatusFromInProgressToCompleted(DateTime.UtcNow);
        // Закрепление ключей и CAS статуса — одна транзакция; проигравший конкурентный старт получает конфликт.
        if (!await campaignRepository.TryStartAsync(campaign, CampaignStatus.Draft, toPin, ct))
        {
            // Конкурентное удаление даёт 404, конкурентный старт — 409 без перезаписи ключей.
            await GetRequiredCampaignAsync(campaignId, ct);
            throw new DomainException("Статус кампании изменился другим запросом. Повторите операцию.");
        }
        return campaign;
    }

    public async Task<Campaign> PauseCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        var campaign = await GetRequiredCampaignAsync(campaignId, ct);
        var previousStatus = campaign.Status;
        campaign.StatusFromInProgressToPaused(DateTime.UtcNow);
        return await SaveStatusChangeAsync(campaign, previousStatus, ct);
    }

    public async Task<Campaign> ResumeCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        var campaign = await GetRequiredCampaignAsync(campaignId, ct);
        var previousStatus = campaign.Status;
        campaign.StatusFromPausedToInProgress(DateTime.UtcNow);
        return await ActivateCampaignAsync(campaign, previousStatus, ct);
    }

    private async Task<Campaign> ActivateCampaignAsync(Campaign campaign, CampaignStatus previousStatus, CancellationToken ct)
    {
        if (!await deliveryRepository.HasPendingDeliveriesAsync(campaign.Id, ct))
            campaign.StatusFromInProgressToCompleted(DateTime.UtcNow);

        var saved = await SaveStatusChangeAsync(campaign, previousStatus, ct);
        if (previousStatus != CampaignStatus.Paused || saved.Status != CampaignStatus.InProgress)
            return saved;

        // Последнее подтверждение могло прийти на паузе. После записи возобновления завершаем проверку независимо от запроса.
        if (await deliveryRepository.HasPendingDeliveriesAsync(saved.Id, CancellationToken.None))
            return saved;

        var current = await campaignRepository.GetAsync(saved.Id, CancellationToken.None);
        if (current?.Status != CampaignStatus.InProgress)
            return current ?? saved;

        current.StatusFromInProgressToCompleted(DateTime.UtcNow);
        if (await campaignRepository.TryUpdateStatusAsync(current, CampaignStatus.InProgress, CancellationToken.None))
            return current;
        return await campaignRepository.GetAsync(saved.Id, CancellationToken.None) ?? saved;
    }

    private async Task<Campaign> SaveStatusChangeAsync(Campaign campaign, CampaignStatus previousStatus, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (previousStatus == campaign.Status ||
            await campaignRepository.TryUpdateStatusAsync(campaign, previousStatus, ct))
            return campaign;

        var current = await GetRequiredCampaignAsync(campaign.Id, ct);
        if (previousStatus == CampaignStatus.Paused &&
            current.Status is CampaignStatus.InProgress or CampaignStatus.Completed)
            return current;
        if (current.Status == campaign.Status &&
            (previousStatus != CampaignStatus.Draft || campaign.Status != CampaignStatus.Completed))
            return current;
        throw new DomainException("Статус кампании изменился другим запросом. Повторите операцию.");
    }

    public async Task<Campaign?> GetCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await campaignRepository.GetAsync(campaignId, ct);
    }

    public Task<CampaignDetails?> GetCampaignDetailsAsync(Guid campaignId, CancellationToken ct) =>
        campaignRepository.GetDetailsAsync(campaignId, ct);

    public async Task<Delivery?> GetDeliveryAsync(Guid deliveryId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await deliveryRepository.Get(deliveryId, ct);
    }

    public Task<Contact?> GetRecipientAsync(Guid recipientId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return recipientRepository.GetAsync(recipientId, ct);
    }

    public async Task<Contact> CreateRecipientAsync(string email, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        Contact recipient;
        try
        {
            recipient = Contact.Create([(ContactChannel.Email, email)], DateTime.UtcNow);
        }
        catch (ContactValidationException exception)
        {
            throw new ArgumentException(exception.Message, nameof(email), exception);
        }

        try
        {
            return await recipientRepository.CreateAsync(recipient, ct);
        }
        catch (ContactAddressConflictException exception)
        {
            throw new RecipientAlreadyExistsException(exception);
        }
    }

    public Task<PageResult<Contact>> GetRecipientsAsync(int pageNumber, int pageSize, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ct.ThrowIfCancellationRequested();
        return recipientRepository.GetPageAsync(pageNumber, pageSize, ct);
    }

    public Task<PageResult<Campaign>> GetCampaignsAsync(int pageNumber, int pageSize, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ct.ThrowIfCancellationRequested();
        return campaignRepository.GetPage(pageNumber, pageSize, ct);
    }

    public Task<PageResult<Delivery>> GetDeliveriesAsync(Guid campaignId, int pageNumber, int pageSize, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ct.ThrowIfCancellationRequested();
        return deliveryRepository.GetPage(campaignId, pageNumber, pageSize, ct);
    }

    private async Task<Campaign> GetRequiredCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        return await GetCampaignAsync(campaignId, ct)
            ?? throw new KeyNotFoundException($"Кампания {campaignId} не найдена.");
    }
}
