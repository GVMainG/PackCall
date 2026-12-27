namespace PackCall.Core.Exceptions;

public sealed class CampaignMessageValidationException(string reason) : ArgumentException(reason, "messageText")
{
    public string Reason { get; } = reason;
}
