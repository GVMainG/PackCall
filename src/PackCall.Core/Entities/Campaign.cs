using PackCall.Core.Exceptions;

namespace PackCall.Core.Entities;

/// <summary>
/// Доменная сущность: состояние одной кампании и правила его изменения.
/// </summary>
public sealed class Campaign
{
    public const decimal MaximumTelegramBudgetStars = 999_999_999_999_999.9m;

    public Guid Id { get; private set; }
    public string Name { get; private set; } = null!;
    public string MessageText { get; private set; } = null!;
    public CampaignStatus Status { get; private set; }
    public DateTime? CreatedAt { get; private set; }
    public DateTime? UpdatedAt { get; private set; }
    public DateTime? StartedAt { get; private set; }
    public DateTime? ExpiresAt { get; private set; }
    public DateTime? CompletedAt { get; private set; }
    public Guid? ParentCampaignId { get; private set; }
    public Guid? RootCampaignId { get; private set; }
    public string? IdempotencyKey { get; private set; }
    public string? IdempotencyFingerprint { get; private set; }
    public decimal TelegramBudgetStars { get; private set; }
    public decimal TelegramReservedStars { get; private set; }

    public ICollection<Delivery> Deliveries { get; private set; } = new List<Delivery>();

    private Campaign() { }

    /// <summary>Закрепляет ключ идемпотентности и отпечаток запроса до сохранения кампании.</summary>
    public void AttachIdempotency(string key, string fingerprint)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(fingerprint);
        IdempotencyKey = key;
        IdempotencyFingerprint = fingerprint;
    }

    /// <summary>Создаёт кампанию в статусе черновика с новым идентификатором и датами создания.</summary>
    public static Campaign Create(string name, string messageText, decimal telegramBudgetStars = 0)
    {
        if (!IsValidTelegramBudget(telegramBudgetStars))
            throw new ArgumentOutOfRangeException(nameof(telegramBudgetStars));
        var now = DateTime.UtcNow;

        var result = new Campaign
        {
            Id = Guid.NewGuid(),
            Name = name,
            MessageText = messageText,
            TelegramBudgetStars = telegramBudgetStars,
            Status = CampaignStatus.Draft,
            CreatedAt = now,
            UpdatedAt = now
        };

        return result;
    }

    public static bool IsValidTelegramBudget(decimal stars) =>
        stars is >= 0 and <= MaximumTelegramBudgetStars && decimal.Round(stars, 1) == stars;

    public static Campaign CreateRetry(Campaign parent, decimal telegramBudgetStars = 0)
    {
        var retry = Create(parent.Name, parent.MessageText, telegramBudgetStars);
        retry.ParentCampaignId = parent.Id;
        retry.RootCampaignId = parent.RootCampaignId ?? parent.Id;
        return retry;
    }

    /// <summary>Изменяет название и текст черновика; для нечерновика бросает InvalidOperationException.</summary>
    public void UpdateDetails(string name, string messageText, DateTime now)
    {
        if (Status != CampaignStatus.Draft)
            throw new InvalidOperationException("Редактировать можно только кампанию в статусе черновика.");

        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        if (ParentCampaignId is not null && messageText != MessageText)
            throw new DomainException("Текст связанного повтора должен совпадать с исходным.");
        if (messageText != MessageText)
            ArgumentException.ThrowIfNullOrWhiteSpace(messageText);

        Name = name;
        MessageText = messageText;
        UpdatedAt = now;
    }

    #region Смена статусов

    /// <summary>Блокирует изменение и запуск кампании на время создания доставок.</summary>
    public void StatusFromDraftToForming()
    {
        EnsureTransition(CampaignStatus.Forming);
        Status = CampaignStatus.Forming;
        UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>Делает кампанию доступной после создания всех доставок.</summary>
    public void StatusFromFormingToDraft()
    {
        EnsureTransition(CampaignStatus.Draft);
        Status = CampaignStatus.Draft;
        UpdatedAt = DateTime.UtcNow;
    }

    /// <summary>
    /// Переводит кампанию из черновика в состояние обработки и устанавливает даты начала и изменения.
    /// </summary>
    /// <remarks>
    /// Если кампания уже находится в состоянии обработки, метод не изменяет её состояние и даты.
    /// </remarks>
    /// <exception cref="InvalidStatusTransitionException">
    /// Кампания находится в состоянии, отличном от черновика или обработки.
    /// </exception>
    /// <exception cref="ArgumentNullException">
    /// Название или текст сообщения кампании равны <see langword="null" />.
    /// </exception>
    /// <exception cref="ArgumentException">
    /// Название или текст сообщения кампании пусты либо состоят только из пробельных символов.
    /// </exception>
    public void StatusFromDraftToInProgress() =>
        StatusFromDraftToInProgress(DateTime.UtcNow, TimeSpan.FromHours(2));

    public void StatusFromDraftToInProgress(DateTime now, TimeSpan maxSendingAge)
    {
        if (Status == CampaignStatus.InProgress)
            return;
        if (Status != CampaignStatus.Draft)
            throw new InvalidStatusTransitionException(nameof(Campaign), Status, CampaignStatus.InProgress);

        ArgumentException.ThrowIfNullOrWhiteSpace(Name);
        ArgumentException.ThrowIfNullOrWhiteSpace(MessageText);

        Status = CampaignStatus.InProgress;
        StartedAt = now;
        ExpiresAt = now + maxSendingAge;
        UpdatedAt = now;
    }

    /// <summary>Приостанавливает запущенную кампанию; повторная пауза не меняет даты.</summary>
    public void StatusFromInProgressToPaused(DateTime now)
    {
        if (Status == CampaignStatus.Paused)
            return;
        EnsureTransition(CampaignStatus.Paused);
        Status = CampaignStatus.Paused;
        UpdatedAt = now;
    }

    /// <summary>Возобновляет кампанию, сохраняя дату первого запуска.</summary>
    public void StatusFromPausedToInProgress(DateTime now)
    {
        if (Status == CampaignStatus.InProgress)
            return;
        if (Status != CampaignStatus.Paused)
            throw new InvalidStatusTransitionException(nameof(Campaign), Status, CampaignStatus.InProgress);
        Status = CampaignStatus.InProgress;
        UpdatedAt = now;
    }

    public bool HasExpired(DateTime now) => ExpiresAt <= now;

    public void ConfirmSendingIsCurrent(DateTime now, TimeSpan maxSendingAge) =>
        ExpiresAt = now + maxSendingAge;

    /// <summary>
    /// Переводит кампанию из статуса "Запущена" в статус "Завершена"
    /// и устанавливает даты завершения и изменения.
    /// </summary>
    /// <param name="now">Дата и время завершения в UTC.</param>
    /// <remarks>Повторный вызов для завершённой кампании не изменяет её состояние.</remarks>
    /// <exception cref="InvalidStatusTransitionException">Кампания находится в статусе, отличном от "Запущена".</exception>
    public void StatusFromInProgressToCompleted(DateTime now)
    {
        if (Status == CampaignStatus.Completed)
            return;
        EnsureTransition(CampaignStatus.Completed);

        Status = CampaignStatus.Completed;
        CompletedAt = now;
        UpdatedAt = now;
    }

    /// <summary>Проверяет допустимость перехода статуса и бросает InvalidStatusTransitionException при запрете.</summary>
    private void EnsureTransition(CampaignStatus target)
    {
        if (!CampaignStatusTransitions.CanTransition(Status, target))
            throw new InvalidStatusTransitionException(nameof(Campaign), Status, target);
    }

    #endregion Смена статусов
}
