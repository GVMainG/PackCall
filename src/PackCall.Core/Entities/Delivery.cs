using PackCall.Core.Exceptions;

namespace PackCall.Core.Entities;

/// <summary>
/// Доменная сущность: работа по отправке сообщения одному получателю
/// и правила смены её статуса.
/// </summary>
public sealed class Delivery
{
    public Guid Id { get; private set; }
    public Guid CampaignId { get; private set; }
    public Guid ContactId { get; private set; }
    public Guid? ParentDeliveryId { get; private set; }
    public Guid? RootDeliveryId { get; private set; }
    public Guid? AcceptedByDeliveryId { get; private set; }
    public Guid? AcceptedByCampaignId { get; private set; }
    public Guid? CancelledByDeliveryId { get; private set; }
    public Guid? CancelledByCampaignId { get; private set; }

    /// <summary>
    /// Снимок адреса получателя на момент создания доставки.
    /// </summary>
    public string? AddressSnapshot { get; private set; }
    public string Channel { get; private set; } = "email";

    /// <summary>
    /// Закреплённый оператор канала (маршрутные метаданные, не снимок); NULL — legacy-маршрут по каналу.
    /// </summary>
    public string? Operator { get; private set; }

    public DeliveryStatus DeliveryStatus { get; private set; }
    public DateTime CreatedAt { get; private set; }
    public DateTime UpdatedAt { get; private set; }
    public DateTime? CompletedAt { get; private set; }

    /// <summary>
    /// Идентификатор воркера, захватившего доставку для обработки.
    /// </summary>
    public string? WorkerId { get; private set; }

    /// <summary>
    /// Срок, до которого доставка закреплена за воркером.
    /// </summary>
    public DateTime? LockExpiresAt { get; private set; }

    /// <summary>
    /// Число зарегистрированных попыток отправки; номер последней попытки.
    /// </summary>
    public int AttemptCount { get; private set; }

    /// <summary>
    /// Число неопределённых исходов, расходующих лимит автоматических повторов.
    /// </summary>
    public int UnknownCount { get; private set; }

    /// <summary>
    /// Время следующей попытки после неопределённого исхода; null — повтор не назначен.
    /// </summary>
    public DateTime? NextAttemptAt { get; private set; }
    public DateTime? LastProgressAt { get; private set; }

    /// <summary>
    /// Число зафиксированных смен состояния; с ним сверяются номера переходов журнала.
    /// </summary>
    public int TransitionCount { get; private set; }

    /// <summary>
    /// Число попыток с зафиксированным исходом; восстановление сверяет его с числом регистраций.
    /// </summary>
    public int OutcomeCount { get; private set; }

    public Campaign Campaign { get; private set; } = null!;
    public Contact Contact { get; private set; } = null!;

    private Delivery() { }

    /// <summary>
    /// Фиксирует номер зарегистрированной попытки перед вызовом оператора.
    /// Допустим следующий по порядку номер либо тот же номер при повторной регистрации того же закрепления.
    /// </summary>
    public void RegisterAttempt(int attemptNo)
    {
        if (attemptNo != AttemptCount + 1 && attemptNo != AttemptCount)
            throw new ArgumentOutOfRangeException(nameof(attemptNo), "Номер попытки должен быть следующим по порядку.");
        AttemptCount = attemptNo;
    }

    #region Смена статусов

    /// <summary>
    /// Переводит доставку из "Отправляется" в конечный статус "Отправлено"
    /// после подтверждения приёма сообщения провайдером.
    /// </summary>
    public void StatusFromInProgressToSent(DateTime now) => Complete(DeliveryStatus.Sent, now);

    /// <summary>
    /// Переводит доставку из "Отправляется" в конечный статус "Ошибка".
    /// </summary>
    public void StatusFromInProgressToFailed(DateTime now) => Complete(DeliveryStatus.Failed, now);

    /// <summary>
    /// Переводит доставку в конечный статус "Исход неизвестен" после исчерпания лимита неопределённых исходов.
    /// </summary>
    public void StatusFromInProgressToUnknown(DateTime now) => Complete(DeliveryStatus.Unknown, now);

    /// <summary>
    /// Переводит доставку в конечный статус, очищая закрепление; бросает InvalidStatusTransitionException при запрете.
    /// </summary>
    private void Complete(DeliveryStatus target, DateTime now)
    {
        if (!DeliveryStatusTransitions.CanTransition(DeliveryStatus, target))
            throw new InvalidStatusTransitionException(nameof(Delivery), DeliveryStatus, target);

        CompletedAt = now;
        UpdatedAt = now;
        WorkerId = null;
        LockExpiresAt = null;
        DeliveryStatus = target;
        TransitionCount++;
    }

    #endregion Смена статусов
}
