using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PackCall.Core.Channels;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Exceptions;

namespace PackCall.Core.Services;

/// <summary>
/// Управляет жизненным циклом кампании и получателями: создание со снимком, формирование доставок, старт, пауза и завершение.
/// </summary>
public sealed class CampaignService(
    ICampaignRepository campaignRepository,
    IDeliveryRepository deliveryRepository,
    IContactRepository recipientRepository,
    IOperatorCatalog catalog,
    CampaignSendingOptions? sendingOptions = null,
    TimeProvider? timeProvider = null) : ICampaignService
{
    private readonly CampaignSendingOptions _sendingOptions = sendingOptions ?? new();
    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;
    /// <summary>Создаёт кампанию со снимком выборки в статусе Forming и возвращает её идентификатор.</summary>
    public async Task<Guid> CreateCampaignSnapshotAsync(string name, string messageText,
        IReadOnlyList<Guid>? contactIds, IReadOnlyList<string?> channels, CancellationToken ct)
    {
        var (contacts, channelSnapshot, _) = ValidateSelection(contactIds, channels, null, ct);
        ValidateMessage(messageText, channelSnapshot);
        var campaign = CreateFormingCampaign(name, messageText);
        if (!await campaignRepository.CreateWithSnapshotAsync(campaign, contacts, channelSnapshot, ct))
            throw new CampaignContactsNotFoundException();
        return campaign.Id;
    }

    /// <inheritdoc/>
    public async Task<Campaign> CreateCampaignAsync(string name, string messageText,
        IReadOnlyList<Guid>? contactIds, IReadOnlyList<string?> channels, CancellationToken ct,
        IReadOnlyList<(string Channel, string Name)>? operators = null, string? idempotencyKey = null,
        decimal telegramBudgetStars = 0)
    {
        var (contacts, channelSnapshot, selectedOperators) = ValidateSelection(contactIds, channels, operators, ct);
        ValidateMessage(messageText, channelSnapshot);
        ValidateTelegramBudget(telegramBudgetStars, channelSnapshot);
        (string Current, string? Legacy)? fingerprint = idempotencyKey is null
            ? null
            : RequestFingerprints(name, messageText, contacts, channelSnapshot, selectedOperators, telegramBudgetStars);
        if (idempotencyKey is not null)
        {
            var replay = await campaignRepository.GetByIdempotencyKeyAsync(idempotencyKey, ct);
            if (replay is not null)
                return ReplayOrConflict(replay, fingerprint!.Value);
        }

        var campaign = CreateFormingCampaign(name, messageText, telegramBudgetStars);
        if (idempotencyKey is not null)
            campaign.AttachIdempotency(idempotencyKey, fingerprint!.Value.Current);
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
        catch (CampaignIdempotencyKeyTakenException)
        {
            // Конкурентный запрос с тем же ключом опередил создание: возвращаем его кампанию, даже в Forming.
            var replay = await campaignRepository.GetByIdempotencyKeyAsync(idempotencyKey!, CancellationToken.None);
            if (replay is not null)
                return ReplayOrConflict(replay, fingerprint!.Value);
            throw new DomainException("Ключ идемпотентности освобождён конкурентным удалением. Повторите запрос.");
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

    /// <summary>Возвращает прежнюю кампанию при совпадении отпечатка запроса; иначе бросает конфликт ключа.</summary>
    private static Campaign ReplayOrConflict(Campaign existing, (string Current, string? Legacy) fingerprint) =>
        existing.IdempotencyFingerprint is { } stored && (stored == fingerprint.Current || stored == fingerprint.Legacy)
            ? existing
            : throw new CampaignIdempotencyConflictException();

    /// <summary>Отпечаток нормализованного запроса: порядок ID и каналов не меняет совпадение.</summary>
    /// <remarks>
    /// JSON экранирует переводы строк, поэтому поля нельзя склеить в одинаковое представление.
    /// Legacy-отпечаток сохраняет воспроизведение ключей, записанных до beta.3.1; для них коллизию
    /// полей различить нельзя, поэтому он применяется только к совпадению и не записывается в новые кампании.
    /// </remarks>
    private static (string Current, string? Legacy) RequestFingerprints(string name, string messageText, Guid[]? contacts,
        List<string> channels, Dictionary<string, string>? operators, decimal telegramBudgetStars)
    {
        var orderedOperators = (operators ?? []).OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new[] { pair.Key, pair.Value }).ToArray();
        object?[] fields =
        [
            name,
            messageText,
            contacts?.Order().ToArray(),
            channels.Order(StringComparer.Ordinal).ToArray(),
            orderedOperators
        ];
        if (telegramBudgetStars > 0)
            return (Hash(JsonSerializer.Serialize<object?[]>([.. fields, (long)(telegramBudgetStars * 10)])), null);
        var canonical = JsonSerializer.Serialize(fields);
        var legacy = string.Join('\n',
            name,
            messageText,
            contacts is null ? "all" : string.Join(',', contacts.Order()),
            string.Join(',', channels.Order(StringComparer.Ordinal)),
            string.Join(',', (operators ?? []).OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => pair.Key + '=' + pair.Value)));
        return (Hash(canonical), Hash(legacy));

        static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }

    /// <summary>Проверяет выборку контактов, каналов и операторов, возвращая снимок для создания кампании.</summary>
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
        var knownChannels = ChannelRegistry.Names;
        foreach (var channel in selectedChannels)
        {
            if (channel is null || !knownChannels.Contains(channel, StringComparer.Ordinal))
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
            ResolveImplicitOperator(channel);
        }

        return (selectedContacts, channelSnapshot, selectedOperators);
    }

    /// <summary>
    /// Проверяет текст сообщения и ограничения каналов; бросает CampaignMessageValidationException при нарушении.
    /// </summary>
    private static void ValidateMessage(string messageText, IReadOnlyList<string> channels)
    {
        if (!ChannelStorageText.IsValid(messageText, int.MaxValue))
        {
            if (string.IsNullOrWhiteSpace(messageText))
                throw new CampaignMessageValidationException("Укажите текст сообщения.");
            if (messageText.Contains('\0'))
                throw new CampaignMessageValidationException("Текст сообщения содержит нулевой символ.");
            throw new CampaignMessageValidationException("Текст сообщения содержит некорректные символы Unicode.");
        }

        string? firstFailure = null;
        foreach (var channel in channels)
        {
            var failure = ChannelRegistry.Resolve(channel).ValidateMessage(messageText);
            firstFailure ??= failure;
        }
        if (firstFailure is not null)
            throw new CampaignMessageValidationException(firstFailure);
    }

    /// <summary>
    /// Возвращает единственного включённого оператора канала или null; при нескольких бросает CampaignRouteAmbiguousException.
    /// </summary>
    private string? ResolveImplicitOperator(string channel)
    {
        var names = catalog.Routes.Where(route => route.Enabled && route.Channel == channel)
            .Select(route => route.Name).ToArray();
        return names switch
        {
            [] => null,
            [var name] => name,
            _ => throw new CampaignRouteAmbiguousException(channel, names)
        };
    }

    /// <summary>Формирует доставки по снимку кампании и возвращает число созданных доставок.</summary>
    public Task<int> FormDeliveriesFromSnapshotAsync(Guid campaignId, CancellationToken ct) =>
        deliveryRepository.FormDeliveriesFromSnapshotAsync(campaignId, ct);

    /// <summary>Создаёт кампанию и переводит её в статус Forming.</summary>
    private static Campaign CreateFormingCampaign(string name, string messageText, decimal telegramBudgetStars = 0)
    {
        var campaign = Campaign.Create(name, messageText, telegramBudgetStars);
        campaign.StatusFromDraftToForming();
        return campaign;
    }

    /// <inheritdoc/>
    public async Task<Campaign> UpdateCampaignAsync(Guid campaignId, string name, string messageText, CancellationToken ct)
    {
        var campaign = await GetRequiredCampaignAsync(campaignId, ct);
        if (campaign.Status == CampaignStatus.Draft && messageText != campaign.MessageText)
            ValidateMessage(messageText, await campaignRepository.GetChannelsAsync(campaignId, ct));

        campaign.UpdateDetails(name, messageText, DateTime.UtcNow);
        ct.ThrowIfCancellationRequested();
        if (await campaignRepository.TryUpdateDraftDetailsAsync(campaign, ct))
            return campaign;

        await GetRequiredCampaignAsync(campaignId, ct);
        throw new DomainException("Статус кампании изменился другим запросом. Повторите операцию.");
    }

    public async Task<Campaign> CreateRetryAsync(Guid parentId, IReadOnlyList<DeliveryStatus> statuses,
        IReadOnlyList<(string Channel, string Name)> operators, CancellationToken ct, decimal telegramBudgetStars = 0)
    {
        if (statuses.Count == 0 || statuses.Any(status => status is not (DeliveryStatus.Failed or DeliveryStatus.Unknown)))
            throw new ArgumentException("Выберите Failed, Unknown или обе категории.", nameof(statuses));

        var pinned = new Dictionary<string, string>(StringComparer.Ordinal);
        if (operators.Count > 0 || telegramBudgetStars != 0)
        {
            var channels = await campaignRepository.GetChannelsAsync(parentId, ct);
            ValidateTelegramBudget(telegramBudgetStars, channels);
            foreach (var (channel, name) in operators)
            {
                if (!catalog.Routes.Any(route => route.Channel == channel && route.Name == name) ||
                    !channels.Contains(channel, StringComparer.Ordinal) || !pinned.TryAdd(channel, name))
                    throw new ArgumentException($"Недопустимый выбор оператора: '{channel}/{name}'.", nameof(operators));
            }
        }

        return await campaignRepository.CreateRetryAsync(parentId, statuses, pinned, ct, telegramBudgetStars);
    }

    private static void ValidateTelegramBudget(decimal telegramBudgetStars, IReadOnlyList<string> channels)
    {
        if (!Campaign.IsValidTelegramBudget(telegramBudgetStars) ||
            telegramBudgetStars > 0 && !channels.Contains(ContactChannel.Telegram, StringComparer.Ordinal))
            throw new ArgumentException("Для Telegram укажите неотрицательный бюджет Stars с точностью до 0,1.",
                nameof(telegramBudgetStars));
    }

    /// <inheritdoc/>
    public async Task<bool> DeleteCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var result = await campaignRepository.DeleteIfInactiveAsync(campaignId, ct);
        if (result == CampaignDeleteResult.Active)
            throw new InvalidOperationException("Нельзя удалить запущенную или приостановленную кампанию.");
        if (result == CampaignDeleteResult.HasRetries)
            throw new DomainException("У кампании есть связанные повторы.");
        return result == CampaignDeleteResult.Deleted;
    }

    /// <inheritdoc/>
    public async Task CancelFormingAsync(Guid campaignId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (await campaignRepository.TryCancelFormingAsync(campaignId, ct))
            return;
        // Проигравшая отмена: черновик уже опубликован либо кампания удалена другим запросом.
        await GetRequiredCampaignAsync(campaignId, ct);
        throw new DomainException("Кампания больше не формируется. Повторите операцию.");
    }

    /// <inheritdoc/>
    public async Task<Campaign> StartCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        var campaign = await GetRequiredCampaignAsync(campaignId, ct);

        if (campaign.Status == CampaignStatus.InProgress)
            return campaign;
        if (campaign.ParentCampaignId.HasValue && await campaignRepository.TryCompleteFinishedRetryAsync(campaign.Id, ct))
            return await GetRequiredCampaignAsync(campaign.Id, ct);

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
                var name = ResolveImplicitOperator(channel) ?? throw new ChannelOperatorUnavailableException(channel);
                toPin.Add((channel, name));
            }
        }
        ct.ThrowIfCancellationRequested();
        var now = _time.GetUtcNow().UtcDateTime;
        campaign.StatusFromDraftToInProgress(now, _sendingOptions.MaxSendingAge);
        if (!await deliveryRepository.HasPendingDeliveriesAsync(campaign.Id, ct))
            campaign.StatusFromInProgressToCompleted(now);
        // Закрепление ключей и CAS статуса — одна транзакция; проигравший конкурентный старт получает конфликт.
        if (!await campaignRepository.TryStartAsync(campaign, CampaignStatus.Draft, toPin, ct))
        {
            // Конкурентное удаление даёт 404, конкурентный старт — 409 без перезаписи ключей.
            var current = await GetRequiredCampaignAsync(campaignId, ct);
            if (current.ParentCampaignId.HasValue && current.Status == CampaignStatus.Completed && current.StartedAt is null)
                return current;
            throw new DomainException("Статус кампании изменился другим запросом. Повторите операцию.");
        }
        return campaign;
    }

    /// <inheritdoc/>
    public async Task<Campaign> PauseCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        var campaign = await GetRequiredCampaignAsync(campaignId, ct);
        var previousStatus = campaign.Status;
        campaign.StatusFromInProgressToPaused(DateTime.UtcNow);
        return await SaveStatusChangeAsync(campaign, previousStatus, ct);
    }

    /// <inheritdoc/>
    public async Task<Campaign> ResumeCampaignAsync(Guid campaignId, CancellationToken ct, bool confirmCurrent = false)
    {
        var campaign = await GetRequiredCampaignAsync(campaignId, ct);
        var previousStatus = campaign.Status;
        var now = _time.GetUtcNow().UtcDateTime;
        campaign.StatusFromPausedToInProgress(now);

        if (!await deliveryRepository.HasPendingDeliveriesAsync(campaign.Id, ct))
            campaign.StatusFromInProgressToCompleted(now);
        else if (previousStatus == CampaignStatus.Paused && campaign.HasExpired(now))
        {
            if (!confirmCurrent)
                throw new CampaignExpiredException();

            campaign.ConfirmSendingIsCurrent(now, _sendingOptions.MaxSendingAge);
        }

        var saved = await SaveStatusChangeAsync(campaign, previousStatus, ct);
        if (previousStatus != CampaignStatus.Paused || saved.Status != CampaignStatus.InProgress)
            return saved;

        // Последнее подтверждение могло прийти на паузе. После записи возобновления завершаем проверку независимо от запроса.
        if (await deliveryRepository.HasPendingDeliveriesAsync(saved.Id, CancellationToken.None))
            return saved;

        var current = await campaignRepository.GetAsync(saved.Id, CancellationToken.None);
        if (current?.Status != CampaignStatus.InProgress)
            return current ?? saved;

        current.StatusFromInProgressToCompleted(_time.GetUtcNow().UtcDateTime);
        if (await campaignRepository.TryUpdateStatusAsync(current, CampaignStatus.InProgress, CancellationToken.None))
            return current;
        return await campaignRepository.GetAsync(saved.Id, CancellationToken.None) ?? saved;
    }

    /// <summary>
    /// Сохраняет смену статуса, если прежний статус совпадает; иначе разрешает конкурентный переход
    /// или бросает DomainException.
    /// </summary>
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
        if (current.Status == campaign.Status)
            return current;
        throw new DomainException("Статус кампании изменился другим запросом. Повторите операцию.");
    }

    /// <inheritdoc/>
    public async Task<Campaign?> GetCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await campaignRepository.GetAsync(campaignId, ct);
    }

    /// <inheritdoc/>
    public Task<CampaignDetails?> GetCampaignDetailsAsync(Guid campaignId, CancellationToken ct) =>
        campaignRepository.GetDetailsAsync(campaignId, ct);

    /// <inheritdoc/>
    public async Task<Delivery?> GetDeliveryAsync(Guid deliveryId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return await deliveryRepository.Get(deliveryId, ct);
    }

    /// <inheritdoc/>
    public Task<Contact?> GetRecipientAsync(Guid recipientId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return recipientRepository.GetContactAsync(recipientId, ct, ContactChannel.Email);
    }

    /// <inheritdoc/>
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

    /// <inheritdoc/>
    public Task<PageResult<Contact>> GetRecipientsAsync(int pageNumber, int pageSize, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ct.ThrowIfCancellationRequested();
        ArgumentOutOfRangeException.ThrowIfGreaterThan((pageNumber - 1L) * pageSize, int.MaxValue, nameof(pageNumber));
        return recipientRepository.GetContactsAsync(pageNumber, pageSize, ct, ContactChannel.Email);
    }

    /// <inheritdoc/>
    public Task<PageResult<Campaign>> GetCampaignsAsync(int pageNumber, int pageSize, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ct.ThrowIfCancellationRequested();
        return campaignRepository.GetPage(pageNumber, pageSize, ct);
    }

    /// <inheritdoc/>
    public Task<PageResult<Delivery>> GetDeliveriesAsync(Guid campaignId, int pageNumber, int pageSize, CancellationToken ct)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(pageNumber, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ct.ThrowIfCancellationRequested();
        return deliveryRepository.GetPage(campaignId, pageNumber, pageSize, ct);
    }

    /// <summary>Возвращает кампанию или бросает KeyNotFoundException, если она не найдена.</summary>
    private async Task<Campaign> GetRequiredCampaignAsync(Guid campaignId, CancellationToken ct)
    {
        return await GetCampaignAsync(campaignId, ct)
            ?? throw new KeyNotFoundException($"Кампания {campaignId} не найдена.");
    }
}
