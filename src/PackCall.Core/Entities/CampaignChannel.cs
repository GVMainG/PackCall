namespace PackCall.Core.Entities;
public sealed class CampaignChannel
{
    // Имя параметра совпадает со свойством: EF связывает параметры конструктора только по именам.
    public CampaignChannel(Guid campaignId, string channel, string? @operator = null)
    {
        CampaignId = campaignId;
        Channel = channel;
        Operator = @operator;
    }

    public Guid CampaignId { get; private set; }
    public string Channel { get; private set; }
    // Закреплённый ключ маршрута; null — маршрут ещё не закреплён.
    public string? Operator { get; private set; }
}
