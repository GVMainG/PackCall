using System.Net.Mail;
using PackCall.Core.Entities;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

internal static class EmailRequestValidation
{
    public static void Validate(SendRequest request)
    {
        if (request is null || request.Channel != ContactChannel.Email
            || request.DeliveryId == Guid.Empty || request.CampaignId == Guid.Empty || request.ContactId == Guid.Empty
            || string.IsNullOrWhiteSpace(request.MessageText)
            || string.IsNullOrEmpty(request.Address) || request.Address.Length > 255
            || request.Address.Contains('\r') || request.Address.Contains('\n')
            || !MailAddress.TryCreate(request.Address, out var address) || address.Address != request.Address)
            throw new TestOperatorValidationException();
    }
}
