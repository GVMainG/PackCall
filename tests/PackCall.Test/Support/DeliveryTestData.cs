using PackCall.Core.Entities;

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
    public static Delivery CreateDelivery(Guid campaignId, Guid contactId, string address, DateTime now)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        var delivery = (Delivery)Activator.CreateInstance(typeof(Delivery), nonPublic: true)!;
        Set(delivery, nameof(Delivery.Id), Guid.NewGuid());
        Set(delivery, nameof(Delivery.CampaignId), campaignId);
        Set(delivery, nameof(Delivery.ContactId), contactId);
        // Изменения контакта после формирования кампании не меняют адрес этой доставки.
        Set(delivery, nameof(Delivery.AddressSnapshot), address.Trim().ToLowerInvariant());
        Set(delivery, nameof(Delivery.DeliveryStatus), DeliveryStatus.Waiting);
        Set(delivery, nameof(Delivery.CreatedAt), now);
        Set(delivery, nameof(Delivery.UpdatedAt), now);
        return delivery;
    }

    public static Delivery CreateDelivery(Campaign campaign, Contact contact, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(campaign);
        ArgumentNullException.ThrowIfNull(contact);
        if (contact.Id == Guid.Empty)
            throw new ArgumentException("Получатель должен иметь идентификатор.", nameof(contact));

        var delivery = CreateDelivery(campaign.Id, contact.Id, contact.Email, now);
        Set(delivery, nameof(Delivery.Campaign), campaign);
        Set(delivery, nameof(Delivery.Contact), contact);
        return delivery;
    }

    public static void SetCapturedForTest(this Delivery delivery, string workerId, DateTime lockExpiresAt, DateTime? now = null)
    {
        Set(delivery, nameof(Delivery.DeliveryStatus), DeliveryStatus.InProgress);
        Set(delivery, nameof(Delivery.WorkerId), workerId);
        Set(delivery, nameof(Delivery.LockExpiresAt), lockExpiresAt);
        Set(delivery, nameof(Delivery.UpdatedAt), now ?? DateTime.UtcNow);
    }

    public static void SetWaitingForTest(this Delivery delivery, DateTime now)
    {
        Set(delivery, nameof(Delivery.DeliveryStatus), DeliveryStatus.Waiting);
        Set(delivery, nameof(Delivery.WorkerId), null);
        Set(delivery, nameof(Delivery.LockExpiresAt), null);
        Set(delivery, nameof(Delivery.UpdatedAt), now);
    }

    private static void Set(Delivery delivery, string property, object? value) =>
        typeof(Delivery).GetProperty(property)!.SetValue(delivery, value);
}
