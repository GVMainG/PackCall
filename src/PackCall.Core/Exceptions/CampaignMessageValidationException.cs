namespace PackCall.Core.Exceptions;

/// <summary>Возникает, когда текст сообщения кампании не проходит проверку выбранного канала.</summary>
public sealed class CampaignMessageValidationException(string reason) : ArgumentException(reason, "messageText")
{
    public string Reason { get; } = reason;
}
