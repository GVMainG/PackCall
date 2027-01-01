namespace PackCall.Core.Subscriptions;

public interface ITelegramRegistrationEmailSender
{
    Task SendCodeAsync(string email, string code, CancellationToken ct);
}