namespace PackCall.Core.Entities;
/// <summary>
/// Хранит маршрут кампании: канал и закреплённый оператор. Имена параметров совпадают со свойствами для привязки конструктора EF.
/// </summary>
public sealed class CampaignChannel(Guid campaignId, string channel, string? @operator = null)
{
    public Guid CampaignId { get; private set; } = campaignId;
    public string Channel { get; private set; } = channel;
    // Закреплённый ключ маршрута; null — маршрут ещё не закреплён.
    public string? Operator { get; private set; } = @operator;
}
