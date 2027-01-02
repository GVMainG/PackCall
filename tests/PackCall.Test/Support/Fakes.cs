using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Journaling;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Core.Test;

internal sealed class FakeCampaignRepository : ICampaignRepository
{
    public Task<Campaign> CreateRetryAsync(Guid parentId, IReadOnlyList<DeliveryStatus> statuses,
        IReadOnlyDictionary<string, string> operators, CancellationToken ct, decimal telegramBudgetStars = 0) =>
        throw new NotSupportedException();

    public Task<bool> TryCompleteFinishedRetryAsync(Guid campaignId, CancellationToken ct) => Task.FromResult(false);

    private readonly Dictionary<Guid, Campaign> _store = new();
    private readonly Dictionary<Guid, CampaignStatus> _statuses = new();
    private readonly Dictionary<Guid, (Contact[] Contacts, IReadOnlyList<string> Channels)> _snapshots = new();
    private readonly Dictionary<(Guid CampaignId, string Channel), string?> _operators = new();
    private readonly FakeDeliveryRepository? _deliveries;
    private readonly FakeContactRepository? _contacts;

    public FakeCampaignRepository(FakeDeliveryRepository? deliveries = null, FakeContactRepository? contacts = null)
    {
        _deliveries = deliveries;
        _contacts = contacts;
        if (deliveries is not null && contacts is not null)
            deliveries.OnFormSnapshotDeliveries = FormEmailDeliveriesAsync;
    }

    public int UpdateCount { get; private set; }
    public Action? OnGet { get; set; }
    public Action? AfterCreate { get; set; }
    public Action? OnTryUpdateStatus { get; set; }
    public Action<Campaign, Guid[]?, IReadOnlyList<string>>? OnCreateSnapshot { get; set; }
    public Func<Task>? BeforePublishDraft { get; set; }

    public Task<Campaign?> GetAsync(Guid id, CancellationToken ct)
    {
        OnGet?.Invoke();
        return Task.FromResult(_store.GetValueOrDefault(id));
    }

    public Task<Campaign?> GetByIdempotencyKeyAsync(string key, CancellationToken ct) =>
        Task.FromResult(_store.Values.SingleOrDefault(campaign => campaign.IdempotencyKey == key));

    public Task<IReadOnlyList<string>> GetChannelsAsync(Guid id, CancellationToken ct) =>
        Task.FromResult(_snapshots.GetValueOrDefault(id).Channels ?? []);

    public Task<IReadOnlyList<(string Channel, string? Operator)>> GetRoutesAsync(Guid id, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<(string Channel, string? Operator)>>(
            (_snapshots.GetValueOrDefault(id).Channels ?? [])
            .Select(channel => (Channel: channel, Operator: _operators.GetValueOrDefault((id, channel))))
            .OrderBy(route => route.Channel, StringComparer.Ordinal)
            .ToArray());

    public async Task<CampaignDetails?> GetDetailsAsync(Guid id, CancellationToken ct)
    {
        var campaign = await GetAsync(id, ct);
        if (campaign is null)
            return null;

        var counts = _deliveries is null ? new DeliveryStatusCounts(0, 0, 0, 0, 0, 0, 0)
            : _deliveries.CountStatuses(id);
        var (contacts, channels) = _snapshots.GetValueOrDefault(id);
        var reach = _deliveries is null ? 0
            : _deliveries.Items.Where(delivery => delivery.CampaignId == id)
                .Select(delivery => delivery.ContactId).Distinct().LongCount();
        var confirmedReach = _deliveries is null ? 0
            : _deliveries.Items.Where(delivery => delivery.CampaignId == id && delivery.DeliveryStatus == DeliveryStatus.Sent)
                .Select(delivery => delivery.ContactId).Distinct().LongCount();
        return new CampaignDetails(campaign, counts, contacts?.LongLength ?? 0,
            channels?.Order(StringComparer.Ordinal).ToArray() ?? [], reach, confirmedReach);
    }

    public Task<PageResult<Campaign>> GetPage(int pageNumber, int pageSize, CancellationToken ct)
    {
        var items = _store.Values
            .OrderBy(c => c.Id)
            .Skip((pageNumber - 1) * pageSize)
            .Take(pageSize)
            .ToList();
        return Task.FromResult(new PageResult<Campaign>(items, _store.Count));
    }

    public Task<Campaign> Create(Campaign campaign, CancellationToken ct)
    {
        _store[campaign.Id] = campaign;
        _statuses[campaign.Id] = campaign.Status;
        foreach (var delivery in campaign.Deliveries)
            _deliveries?.Add(delivery);
        AfterCreate?.Invoke();
        return Task.FromResult(campaign);
    }

    public async Task<bool> CreateWithSnapshotAsync(Campaign campaign, Guid[]? contactIds,
        IReadOnlyList<string> channels, CancellationToken ct,
        IReadOnlyDictionary<string, string>? operators = null)
    {
        ct.ThrowIfCancellationRequested();
        OnCreateSnapshot?.Invoke(campaign, contactIds, channels);
        if (campaign.IdempotencyKey is not null
            && _store.Values.Any(existing => existing.IdempotencyKey == campaign.IdempotencyKey))
            throw new CampaignIdempotencyKeyTakenException(new InvalidOperationException("Ключ занят."));
        var contacts = _contacts ?? throw new NotSupportedException("Для формирования нужен справочник контактов.");
        var selected = contacts.Items.Where(contact => contactIds is null || contactIds.Contains(contact.Id)).ToArray();
        if (contactIds is not null && selected.Length != contactIds.Length)
            return false;

        _snapshots.Add(campaign.Id, (selected, channels.ToArray()));
        foreach (var channel in channels)
            _operators[(campaign.Id, channel)] = operators?.GetValueOrDefault(channel);
        await Create(campaign, ct);
        return true;
    }

    private Task<int> FormEmailDeliveriesAsync(Guid campaignId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (contacts, channels) = _snapshots[campaignId];
        if (_statuses[campaignId] != CampaignStatus.Forming)
            throw new InvalidOperationException("Формирование доступно только для кампании в Forming.");
        if (channels.Any(channel => channel != ContactChannel.Email))
            throw new NotSupportedException("Подмена формирует только email-доставки.");

        var campaign = _store[campaignId];
        var deliveries = contacts.Where(contact => contact.Channels.Any(channel => channel.Channel == ContactChannel.Email))
            .Select(contact => DeliveryTestData.CreateDelivery(campaign, contact, DateTime.UtcNow)).ToArray();
        foreach (var delivery in deliveries)
            _deliveries!.Add(delivery);
        return Task.FromResult(deliveries.Length);
    }

    public async Task<bool> TryPublishDraftAsync(Campaign campaign, CancellationToken ct)
    {
        if (BeforePublishDraft is not null)
            await BeforePublishDraft();
        return await TryUpdateStatusAsync(campaign, CampaignStatus.Forming, ct);
    }

    public Task<bool> TryUpdateDraftDetailsAsync(Campaign campaign, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!_statuses.TryGetValue(campaign.Id, out var status) || status != CampaignStatus.Draft)
            return Task.FromResult(false);

        _store[campaign.Id].UpdateDetails(campaign.Name, campaign.MessageText, campaign.UpdatedAt!.Value);
        UpdateCount++;
        return Task.FromResult(true);
    }

    private Task<Campaign> UpdateAsync(Campaign campaign, CancellationToken ct)
    {
        if (!_store.ContainsKey(campaign.Id))
            throw new KeyNotFoundException($"Кампания {campaign.Id} не найдена.");
        _store[campaign.Id] = campaign;
        _statuses[campaign.Id] = campaign.Status;
        UpdateCount++;
        return Task.FromResult(campaign);
    }

    public async Task<bool> TryUpdateStatusAsync(Campaign campaign, CampaignStatus expectedStatus, CancellationToken ct)
    {
        OnTryUpdateStatus?.Invoke();
        if (!_statuses.TryGetValue(campaign.Id, out var status) || status != expectedStatus)
            return false;
        await UpdateAsync(campaign, ct);
        return true;
    }

    public async Task<bool> TryStartAsync(Campaign campaign, CampaignStatus expectedStatus,
        IReadOnlyList<(string Channel, string Operator)> routes, CancellationToken ct)
    {
        // Порядок как в БД: CAS статуса, затем закрепление; неудача закрепления откатывает статус и ключи.
        if (!await TryUpdateStatusAsync(campaign, expectedStatus, ct))
            return false;
        var pinned = new List<(Guid CampaignId, string Channel)>();
        var backfilled = new List<Delivery>();
        foreach (var (channel, operatorName) in routes)
        {
            var key = (campaign.Id, channel);
            if (!_operators.TryGetValue(key, out var current) || current is not null)
            {
                foreach (var applied in pinned)
                    _operators[applied] = null;
                foreach (var delivery in backfilled)
                    delivery.SetOperatorForTest(null);
                _statuses[campaign.Id] = expectedStatus;
                return false;
            }
            _operators[key] = operatorName;
            pinned.Add(key);
            // Backfill как в БД: сформированные доставки наследуют закрепление маршрута.
            if (_deliveries is not null)
                foreach (var delivery in _deliveries.Items.Where(delivery =>
                    delivery.CampaignId == campaign.Id && delivery.Channel == channel && delivery.Operator is null))
                {
                    delivery.SetOperatorForTest(operatorName);
                    backfilled.Add(delivery);
                }
        }
        return true;
    }

    public async Task<int> CompleteFinishedCampaignsAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var completed = 0;
        foreach (var campaign in _store.Values.Where(campaign => campaign.Status == CampaignStatus.InProgress).ToArray())
        {
            IEnumerable<Delivery> deliveries = _deliveries is null ? campaign.Deliveries : _deliveries.Items;
            if (deliveries.Any(delivery => delivery.CampaignId == campaign.Id &&
                    delivery.DeliveryStatus is DeliveryStatus.Waiting or DeliveryStatus.InProgress))
                continue;
            campaign.StatusFromInProgressToCompleted(DateTime.UtcNow);
            await UpdateAsync(campaign, ct);
            completed++;
        }
        return completed;
    }

    public Task<CampaignDeleteResult> DeleteIfInactiveAsync(Guid id, CancellationToken ct)
    {
        if (!_statuses.TryGetValue(id, out var status))
            return Task.FromResult(CampaignDeleteResult.NotFound);
        if (status is CampaignStatus.InProgress or CampaignStatus.Paused)
            return Task.FromResult(CampaignDeleteResult.Active);
        _store.Remove(id);
        _statuses.Remove(id);
        _snapshots.Remove(id);
        foreach (var key in _operators.Keys.Where(key => key.CampaignId == id).ToArray())
            _operators.Remove(key);
        _deliveries?.RemoveByCampaign(id);
        return Task.FromResult(CampaignDeleteResult.Deleted);
    }

    public async Task DeleteIfFormingAsync(Guid id, CancellationToken ct)
    {
        if (_statuses.TryGetValue(id, out var status) && status == CampaignStatus.Forming)
            await DeleteIfInactiveAsync(id, ct);
    }

    public async Task<bool> TryCancelFormingAsync(Guid id, CancellationToken ct)
    {
        if (!_statuses.TryGetValue(id, out var status) || status != CampaignStatus.Forming)
            return false;
        await DeleteIfInactiveAsync(id, ct);
        return true;
    }
}

internal sealed class FakeContactRepository : IContactRepository
{
    public List<Contact> Items { get; } = new();

    public Task<Contact?> GetContactAsync(Guid id, CancellationToken ct, string? channel = null) =>
        Task.FromResult(ReadContacts(channel).SingleOrDefault(contact => contact.Id == id));

    public Task<PageResult<Contact>> GetContactsAsync(
        int pageNumber, int pageSize, CancellationToken ct, string? channel = null, string? search = null,
        bool? subscribed = null, long? botId = null)
    {
        var contacts = ReadContacts(channel)
            .Where(contact => search is null
                || (contact.DisplayName?.Contains(search, StringComparison.OrdinalIgnoreCase) ?? false)
                || contact.Channels.Any(address => address.Address.Contains(search, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(contact => contact.Id).ToList();
        var offset = (int)Math.Min((pageNumber - 1L) * pageSize, contacts.Count);
        return Task.FromResult(new PageResult<Contact>(contacts.Skip(offset).Take(pageSize).ToList(), contacts.Count));
    }

    private IEnumerable<Contact> ReadContacts(string? channel) => channel is null
        ? Items
        : Items.Where(contact => contact.Channels.Any(address => address.Channel == channel));

    public Task<Contact> CreateAsync(Contact recipient, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EnsureUnique(recipient.Id, recipient.Channels);
        Items.Add(recipient);
        return Task.FromResult(recipient);
    }

    public Task<IReadOnlyList<bool>> ImportAsync(IReadOnlyList<Contact> contacts, CancellationToken ct)
    {
        var saved = new bool[contacts.Count];
        for (var index = 0; index < contacts.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                EnsureUnique(contacts[index].Id, contacts[index].Channels);
                Items.Add(contacts[index]);
                saved[index] = true;
            }
            catch (ContactAddressConflictException)
            {
                saved[index] = false;
            }
        }
        return Task.FromResult<IReadOnlyList<bool>>(saved);
    }

    public Task<Contact?> ReplaceAddressesAsync(Guid id,
        IEnumerable<(string Channel, string? Address)> addresses, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var contact = Items.SingleOrDefault(item => item.Id == id);
        if (contact is not null)
        {
            var now = DateTime.UtcNow;
            var proposed = Contact.Create(addresses, now);
            EnsureUnique(id, proposed.Channels);
            contact.ReplaceAddresses(proposed.Channels.Select(c => (c.Channel, (string?)c.Address)), now);
        }
        return Task.FromResult(contact);
    }

    private void EnsureUnique(Guid ownId, IEnumerable<ContactChannel> addresses)
    {
        var existing = Items.Where(item => item.Id != ownId).SelectMany(item => item.Channels);
        if (existing.Select(c => (c.Channel, c.Address)).Intersect(addresses.Select(c => (c.Channel, c.Address))).Any())
            throw new ContactAddressConflictException();
    }
}

internal sealed class FakeDeliveryRepository : IDeliveryRepository
{
    public Task<IReadOnlyList<RetryCancellation>> CancelSupersededRetriesAsync(Guid? rootId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<RetryCancellation>>([]);

    private readonly List<Delivery> _store = new();

    public FakeDeliveryRepository()
    {
    }

    public IReadOnlyList<Delivery> Items => _store;

    /// <summary>Каталог доступных пар: без него захват не фильтрует по маршрутам (legacy-поведение фейка).</summary>
    public TestCatalog? Catalog { get; set; }

    /// <summary>Доступность канальных ключей для legacy NULL; null — ни один ключ не зарегистрирован (зеркало IChannelOperatorAvailability).</summary>
    public Func<string, bool>? HasChannelOperator { get; set; }

    /// <summary>Готовность пары-владельца канального ключа для legacy NULL.</summary>
    public Func<OperatorKey, bool>? IsOperatorReady { get; set; }

    public Func<Guid, CancellationToken, Task<int>>? OnFormSnapshotDeliveries { get; set; }

    public Task<int> FormDeliveriesFromSnapshotAsync(Guid campaignId, CancellationToken ct) =>
        (OnFormSnapshotDeliveries ?? throw new NotSupportedException())(campaignId, ct);

    public void Add(Delivery delivery) => _store.Add(delivery);

    public void RemoveByCampaign(Guid campaignId) =>
        _store.RemoveAll(delivery => delivery.CampaignId == campaignId);

    public Task<Delivery?> Get(Guid id, CancellationToken ct) =>
        Task.FromResult(_store.SingleOrDefault(d => d.Id == id));

    public Task<Delivery?> GetFresh(Guid id, CancellationToken ct) => Get(id, ct);

    public Task<PageResult<Delivery>> GetPage(Guid campaignId, int pageNumber, int pageSize, CancellationToken ct)
    {
        var deliveries = _store.Where(d => d.CampaignId == campaignId).OrderBy(d => d.Id).ToList();
        var items = deliveries.Skip((pageNumber - 1) * pageSize).Take(pageSize).ToList();
        return Task.FromResult(new PageResult<Delivery>(items, deliveries.Count));
    }

    public DeliveryStatusCounts CountStatuses(Guid campaignId)
    {
        var counts = new Dictionary<DeliveryStatus, int>();
        var total = 0;
        foreach (var delivery in _store)
        {
            if (delivery.CampaignId != campaignId) continue;
            total++;
            var status = delivery.DeliveryStatus;
            counts[status] = counts.GetValueOrDefault(status) + 1;
        }
        return new DeliveryStatusCounts(total,
            counts.GetValueOrDefault(DeliveryStatus.Waiting),
            counts.GetValueOrDefault(DeliveryStatus.InProgress),
            counts.GetValueOrDefault(DeliveryStatus.Sent),
            counts.GetValueOrDefault(DeliveryStatus.Failed),
            counts.GetValueOrDefault(DeliveryStatus.Unknown),
            counts.GetValueOrDefault(DeliveryStatus.Cancelled));
    }

    public Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
        int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
        IReadOnlySet<OperatorKey>? allowed = null)
    {
        var now = DateTime.UtcNow;
        var routes = Catalog?.Routes.Where(route => route.Enabled &&
            (allowed is null || allowed.Contains(new OperatorKey(route.Channel, route.Name)))).ToArray();
        var captured = new List<Delivery>();
        foreach (var delivery in _store)
        {
            if (captured.Count >= batchSize)
                break;
            if (delivery.DeliveryStatus != DeliveryStatus.Waiting)
                continue;
            if (delivery.NextAttemptAt > now)
                continue;
            if (Catalog is not null && (routes!.Length == 0 || !routes.Any(route => route.Channel == delivery.Channel &&
                    (delivery.Operator is null
                        ? Catalog.LegacyOwner(delivery.Channel) is { } owner
                          && route.Name == owner.Name
                          && HasChannelOperator?.Invoke(delivery.Channel) == true
                          && IsOperatorReady?.Invoke(owner) == true
                        : route.Name == delivery.Operator))))
                continue;
            if (Catalog is null && allowed is not null &&
                (delivery.Operator is null || !allowed.Contains(new OperatorKey(delivery.Channel, delivery.Operator))))
                continue;
            if (delivery.Campaign is not null && delivery.Campaign.Status != CampaignStatus.InProgress)
                continue;

            delivery.SetCapturedForTest(workerId, now + lockDuration, now);
            delivery.CountTransitionForTest();
            captured.Add(delivery);
        }

        return Task.FromResult<IReadOnlyList<Delivery>>(captured);
    }

    public Task<int?> RegisterAttemptAsync(Guid deliveryId, string workerId, DateTime lockExpiresAt, CancellationToken ct,
        long? subscriptionBotId = null)
    {
        var delivery = _store.SingleOrDefault(row => row.Id == deliveryId &&
            row.DeliveryStatus == DeliveryStatus.InProgress && row.WorkerId == workerId &&
            row.LockExpiresAt == lockExpiresAt && lockExpiresAt > DateTime.UtcNow &&
            (row.Campaign is null || row.Campaign.Status == CampaignStatus.InProgress));
        if (delivery is null)
            return Task.FromResult<int?>(null);
        // Как и SQL-репозиторий, фейк не трогает сущность в памяти: номер применяет сервис.
        // Одно закрепление регистрирует одну попытку: повторная регистрация возвращает тот же номер.
        return Task.FromResult<int?>(delivery.AttemptCount > delivery.OutcomeCount
            ? delivery.AttemptCount : delivery.AttemptCount + 1);
    }

    public Task<IReadOnlyList<Delivery>> ReleaseExpiredLocksAsync(CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var released = _store.Where(d => d.DeliveryStatus == DeliveryStatus.InProgress &&
            d.LockExpiresAt is not null && d.LockExpiresAt <= now).ToList();
        foreach (var delivery in released)
        {
            if (delivery.AttemptCount > delivery.OutcomeCount)
                delivery.ApplyUncertainOutcomeForTest(now, Retry);
            else
            {
                delivery.SetWaitingForTest(now);
                delivery.CountTransitionForTest();
                delivery.SetNextAttemptForTest(null);
            }
        }
        return Task.FromResult<IReadOnlyList<Delivery>>(released);
    }

    public DeliveryRetryOptions Retry { get; set; } = new();

    public Task<Delivery?> TryRecordUncertainRejectionAsync(
        Guid deliveryId, string workerId, DateTime lockExpiresAt, CancellationToken ct)
    {
        var delivery = _store.SingleOrDefault(row => row.Id == deliveryId &&
            row.DeliveryStatus == DeliveryStatus.InProgress && row.WorkerId == workerId &&
            row.LockExpiresAt == lockExpiresAt && lockExpiresAt > DateTime.UtcNow);
        if (delivery is null)
            return Task.FromResult<Delivery?>(null);
        delivery.ApplyUncertainOutcomeForTest(DateTime.UtcNow, Retry);
        return Task.FromResult<Delivery?>(delivery);
    }

    public Task<Delivery?> ReleaseCapturedAsync(
        Guid deliveryId, string workerId, DateTime lockExpiresAt, DateTime now, CancellationToken ct)
    {
        var delivery = _store.SingleOrDefault(row => row.Id == deliveryId &&
            row.DeliveryStatus == DeliveryStatus.InProgress && row.WorkerId == workerId && row.LockExpiresAt == lockExpiresAt);
        delivery?.SetWaitingForTest(now);
        delivery?.CountTransitionForTest();
        return Task.FromResult(delivery);
    }

    public Task<Delivery?> RescheduleCapturedAsync(Guid deliveryId, string workerId, DateTime lockExpiresAt,
        TimeSpan retryAfter, bool attempted, CancellationToken ct) => throw new NotSupportedException();

    public Task<bool> DeferCapturedAsync(
        Guid deliveryId, string workerId, DateTime lockExpiresAt, TimeSpan retryAfter, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        var delivery = _store.SingleOrDefault(row => row.Id == deliveryId &&
            row.DeliveryStatus == DeliveryStatus.InProgress && row.WorkerId == workerId &&
            row.LockExpiresAt == lockExpiresAt && lockExpiresAt > now);
        delivery?.SetCapturedForTest(workerId, now + retryAfter, now);
        delivery?.SetOutcomeForTest();
        return Task.FromResult(delivery is not null);
    }

    public Func<Task<bool>>? CompleteHandler { get; set; }
    public int PendingChecks { get; private set; }
    public async Task<bool> TryCompleteAsync(Delivery delivery, string? workerId, DateTime? lockExpiresAt, CancellationToken ct)
    {
        var applied = CompleteHandler is not null ? await CompleteHandler()
            : workerId is not null && lockExpiresAt > DateTime.UtcNow;
        if (applied)
            delivery.SetOutcomeForTest();
        return applied;
    }

    public Task<bool> HasPendingDeliveriesAsync(Guid campaignId, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        PendingChecks++;
        return Task.FromResult(_store.Any(d => d.CampaignId == campaignId &&
            d.DeliveryStatus is DeliveryStatus.Waiting or DeliveryStatus.InProgress));
    }

    // Фейк не хранит журнал: пропуски проверяются интеграционными тестами на PostgreSQL.
    public Task<IReadOnlyList<DeliveryJournalGap>> GetJournalGapsAsync(Guid campaignId, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<DeliveryJournalGap>>([]);

    public Task<LateSuccessResult?> TryApplyLateSuccessAsync(Guid deliveryId, int attemptNo, CancellationToken ct)
    {
        var delivery = _store.SingleOrDefault(row => row.Id == deliveryId);
        if (delivery is null || attemptNo < 1 || attemptNo > delivery.AttemptCount ||
            !_lateApplied.Add(deliveryId))
            return Task.FromResult<LateSuccessResult?>(null);
        var previous = delivery.DeliveryStatus;
        var now = DateTime.UtcNow;
        delivery.SetLateSentForTest(now, attemptNo);
        return Task.FromResult<LateSuccessResult?>(new LateSuccessResult(
            delivery.Id, delivery.CampaignId, previous, delivery.TransitionCount, delivery.UpdatedAt, delivery.CompletedAt));
    }

    private readonly HashSet<Guid> _lateApplied = [];
}

internal sealed class FakeMessageSender : IMessageSender
{
    public Func<SendRequest, SendResult>? Handler { get; set; }
    public Func<SendRequest, CancellationToken, Task<SendResult>>? AsyncHandler { get; set; }

    public List<SendRequest> Requests { get; } = new();

    public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
    {
        Requests.Add(request);
        return AsyncHandler?.Invoke(request, ct) ??
            Task.FromResult(Handler?.Invoke(request) ?? SendResult.Success());
    }
}

internal sealed class FakeJournal : IDeliveryStatusJournal
{
    public bool Fail { get; set; }
    public Action? OnAppend { get; set; }
    public List<StatusChangeEntry> Entries { get; } = new();
    public int BatchCount { get; private set; }
    public Task AppendAsync(StatusChangeEntry entry, CancellationToken ct)
    {
        OnAppend?.Invoke();
        if (Fail) throw new IOException("secret-canary");
        Entries.Add(entry);
        return Task.CompletedTask;
    }

    public Task AppendBatchAsync(IReadOnlyList<StatusChangeEntry> entries, CancellationToken ct)
    {
        OnAppend?.Invoke();
        if (Fail) throw new IOException("secret-canary");
        BatchCount++;
        Entries.AddRange(entries);
        return Task.CompletedTask;
    }
}

internal sealed class TestOperators : IChannelOperatorAvailability
{
    private readonly HashSet<string>? _channels;
    private readonly HashSet<OperatorKey>? _pairs;

    public TestOperators(params string[] channels) => _channels = [.. channels];
    private TestOperators(HashSet<OperatorKey> pairs) => _pairs = pairs;

    public static TestOperators ForPairs(params OperatorKey[] keys) => new(new HashSet<OperatorKey>(keys));

    public bool HasOperator(string channel) => _pairs is null
        ? _channels!.Contains(channel)
        : _pairs.Any(key => key.Channel == channel);

    public bool IsReady(OperatorKey key) => _pairs is null
        ? _channels!.Contains(key.Channel)
        : _pairs.Contains(key);
}

// Каталог пар для unit-тестов: Items изменяется, имитируя смену настроек между операциями.
internal sealed class TestCatalog : IOperatorCatalog
{
    public TestCatalog(params OperatorRoute[] routes) => Items = [.. routes];

    public List<OperatorRoute> Items { get; }
    public Dictionary<string, OperatorKey> LegacyOwners { get; } = new(StringComparer.Ordinal);
    public IReadOnlyList<OperatorRoute> Routes => Items;
    public OperatorKey? LegacyOwner(string channel) =>
        LegacyOwners.TryGetValue(channel, out var owner) ? owner : null;

    public static TestCatalog WithEmail(params string[] names) =>
        new(names.Select(name => new OperatorRoute(ContactChannel.Email, name, true)).ToArray());
}

internal sealed class TestLeaseClock(Func<DateTime>? read = null) : ILeaseClock
{
    public Task<DateTime> GetUtcNowAsync(CancellationToken ct) => Task.FromResult(read?.Invoke() ?? DateTime.UtcNow);
}

internal sealed class TestTime(Func<long> timestamp, long frequency = 1000, Func<DateTimeOffset>? utc = null) : TimeProvider
{
    public override long TimestampFrequency => frequency;
    public override long GetTimestamp() => timestamp();
    public override DateTimeOffset GetUtcNow() => utc?.Invoke() ?? DateTimeOffset.UtcNow;
}
