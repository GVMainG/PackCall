using PackCall.Core.Entities;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Core.Test;

/// <summary>
/// Prepares persisted delivery snapshots for tests. Production capture and release
/// update these fields directly in SQL, then EF materializes the private setters.
/// </summary>
internal static class DeliveryTestData
{
    /// <summary>
    /// Локальная конструкция доставки для тестов: повторяет семантику удалённой
    /// фабрики Delivery.Create (приватный конструктор EF + приватные сеттеры).
    /// </summary>
    public static Delivery CreateDelivery(Guid campaignId, Guid contactId, string address, DateTime now,
        string? operatorName = null, string? channel = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        var delivery = (Delivery)Activator.CreateInstance(typeof(Delivery), nonPublic: true)!;
        Set(delivery, nameof(Delivery.Id), Guid.NewGuid());
        Set(delivery, nameof(Delivery.CampaignId), campaignId);
        Set(delivery, nameof(Delivery.ContactId), contactId);
        // Изменения контакта после формирования кампании не меняют адрес этой доставки.
        Set(delivery, nameof(Delivery.AddressSnapshot), address.Trim().ToLowerInvariant());
        Set(delivery, nameof(Delivery.Channel), channel ?? ContactChannel.Email);
        Set(delivery, nameof(Delivery.Operator), operatorName);
        Set(delivery, nameof(Delivery.DeliveryStatus), DeliveryStatus.Waiting);
        Set(delivery, nameof(Delivery.CreatedAt), now);
        Set(delivery, nameof(Delivery.UpdatedAt), now);
        return delivery;
    }

    public static Delivery CreateDelivery(Campaign campaign, Contact contact, DateTime now,
        string? operatorName = null)
    {
        ArgumentNullException.ThrowIfNull(campaign);
        ArgumentNullException.ThrowIfNull(contact);
        if (contact.Id == Guid.Empty)
            throw new ArgumentException("Получатель должен иметь идентификатор.", nameof(contact));

        var delivery = CreateDelivery(campaign.Id, contact.Id, contact.Email, now, operatorName);
        Set(delivery, nameof(Delivery.Campaign), campaign);
        Set(delivery, nameof(Delivery.Contact), contact);
        return delivery;
    }

    public static void SetCapturedForTest(this Delivery delivery, string workerId, DateTime lockExpiresAt,
        DateTime? now = null, string? operatorName = null)
    {
        Set(delivery, nameof(Delivery.DeliveryStatus), DeliveryStatus.InProgress);
        Set(delivery, nameof(Delivery.WorkerId), workerId);
        Set(delivery, nameof(Delivery.LockExpiresAt), lockExpiresAt);
        Set(delivery, nameof(Delivery.UpdatedAt), now ?? DateTime.UtcNow);
        // Захват не меняет маршрут; оператор задаётся только явно (формирование/backfill).
        if (operatorName is not null)
            Set(delivery, nameof(Delivery.Operator), operatorName);
    }

    public static void SetOperatorForTest(this Delivery delivery, string? operatorName)
    {
        Set(delivery, nameof(Delivery.Operator), operatorName);
    }

    public static void SetWaitingForTest(this Delivery delivery, DateTime now)
    {
        Set(delivery, nameof(Delivery.DeliveryStatus), DeliveryStatus.Waiting);
        Set(delivery, nameof(Delivery.WorkerId), null);
        Set(delivery, nameof(Delivery.LockExpiresAt), null);
        Set(delivery, nameof(Delivery.UpdatedAt), now);
    }

    public static void SetAttemptCountersForTest(this Delivery delivery, int attemptCount,
        int outcomeCount = 0, int unknownCount = 0)
    {
        Set(delivery, nameof(Delivery.AttemptCount), attemptCount);
        Set(delivery, nameof(Delivery.OutcomeCount), outcomeCount);
        Set(delivery, nameof(Delivery.UnknownCount), unknownCount);
    }

    /// <summary>Повторяет политику повторов: неопределённость расходует лимит, исчерпание даёт конечный Unknown.</summary>
    public static void ApplyUncertainOutcomeForTest(this Delivery delivery, DateTime now, DeliveryRetryOptions retry)
    {
        var unknown = delivery.UnknownCount + 1;
        Set(delivery, nameof(Delivery.UnknownCount), unknown);
        Set(delivery, nameof(Delivery.OutcomeCount), delivery.OutcomeCount + 1);
        if (unknown >= retry.MaxUnknownOutcomes)
        {
            delivery.StatusFromInProgressToUnknown(now);
            Set(delivery, nameof(Delivery.NextAttemptAt), null);
        }
        else
        {
            delivery.SetWaitingForTest(now);
            delivery.CountTransitionForTest();
            Set(delivery, nameof(Delivery.NextAttemptAt), now + (unknown == 1 ? retry.FirstDelay : retry.SecondDelay));
        }
    }

    public static void SetNextAttemptForTest(this Delivery delivery, DateTime? nextAttemptAt) =>
        Set(delivery, nameof(Delivery.NextAttemptAt), nextAttemptAt);

    public static void SetOutcomeForTest(this Delivery delivery) =>
        Set(delivery, nameof(Delivery.OutcomeCount), delivery.OutcomeCount + 1);

    /// <summary>Отражает выделение номера перехода вместе с изменением состояния в SQL.</summary>
    public static void CountTransitionForTest(this Delivery delivery) =>
        Set(delivery, nameof(Delivery.TransitionCount), delivery.TransitionCount + 1);

    /// <summary>Моделирует неприменённый коммит: сущность возвращается в состояние до terminal.</summary>
    public static void RevertTerminalForTest(this Delivery delivery, string workerId, DateTime lockExpiresAt)
    {
        Set(delivery, nameof(Delivery.DeliveryStatus), DeliveryStatus.InProgress);
        Set(delivery, nameof(Delivery.CompletedAt), null);
        Set(delivery, nameof(Delivery.WorkerId), workerId);
        Set(delivery, nameof(Delivery.LockExpiresAt), lockExpiresAt);
        Set(delivery, nameof(Delivery.TransitionCount), delivery.TransitionCount - 1);
    }

    /// <summary>Повторяет SQL позднего успеха: Sent без понижения, счётчики не удваиваются.</summary>
    public static void SetLateSentForTest(this Delivery delivery, DateTime now, int attemptNo)
    {
        Set(delivery, nameof(Delivery.DeliveryStatus), DeliveryStatus.Sent);
        Set(delivery, nameof(Delivery.CompletedAt), delivery.CompletedAt ?? now);
        Set(delivery, nameof(Delivery.WorkerId), null);
        Set(delivery, nameof(Delivery.LockExpiresAt), null);
        Set(delivery, nameof(Delivery.NextAttemptAt), null);
        Set(delivery, nameof(Delivery.OutcomeCount), Math.Max(delivery.OutcomeCount, attemptNo));
        Set(delivery, nameof(Delivery.TransitionCount), delivery.TransitionCount + 1);
        Set(delivery, nameof(Delivery.UpdatedAt), now);
    }

    private static void Set(Delivery delivery, string property, object? value) =>
        typeof(Delivery).GetProperty(property)!.SetValue(delivery, value);
}
