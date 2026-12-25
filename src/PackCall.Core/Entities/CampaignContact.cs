namespace PackCall.Core.Entities;
/// <summary>Хранит связь кампании с контактом, выбранным при формировании.</summary>
public sealed class CampaignContact
{
    public CampaignContact(Guid campaignId, Guid contactId)
    {
        CampaignId = campaignId;
        ContactId = contactId;
    }

    public Guid CampaignId { get; private set; }
    public Guid ContactId { get; private set; }
}
