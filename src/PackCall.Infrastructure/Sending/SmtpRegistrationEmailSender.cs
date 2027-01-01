using System.Net;
using System.Net.Mail;
using Microsoft.Extensions.Configuration;
using PackCall.Core.Hosting;
using PackCall.Core.Subscriptions;

namespace PackCall.Infrastructure.Sending;

/// <summary>Отправляет служебный код подтверждения через SMTP без журналирования письма и кода.</summary>
public sealed class SmtpRegistrationEmailSender(IConfiguration configuration) : ITelegramRegistrationEmailSender
{
    public async Task SendCodeAsync(string email, string code, CancellationToken ct)
    {
        var host = configuration["TELEGRAM_SMTP_HOST"]?.Trim();
        var fromAddress = configuration["TELEGRAM_SMTP_FROM"]?.Trim();
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(fromAddress))
            throw new PackCallConfigurationException("TelegramRegistrationSmtpInvalid");
        if (!int.TryParse(configuration["TELEGRAM_SMTP_PORT"], out var port) || port is < 1 or > 65535)
            port = 25;
        if (!bool.TryParse(configuration["TELEGRAM_SMTP_USE_SSL"], out var useSsl))
            useSsl = false;
        var username = configuration["TELEGRAM_SMTP_USERNAME"]?.Trim();
        var password = configuration["TELEGRAM_SMTP_PASSWORD"];
        if (!string.IsNullOrEmpty(username) != !string.IsNullOrEmpty(password))
            throw new PackCallConfigurationException("TelegramRegistrationSmtpInvalid");

        try
        {
            using var message = new MailMessage(new MailAddress(fromAddress), new MailAddress(email));
            message.Subject = "PackCall: код подтверждения Telegram";
            message.Body = $"Код подтверждения: {code}\nКод действует 10 минут и принимается один раз.";
            using var client = new SmtpClient(host, port)
            {
                EnableSsl = useSsl,
                UseDefaultCredentials = false,
                Timeout = 5000
            };
            if (!string.IsNullOrEmpty(username))
                client.Credentials = new NetworkCredential(username, password);
            await client.SendMailAsync(message).WaitAsync(ct);
        }
        catch (Exception error) when (error is SmtpException or InvalidOperationException or FormatException or IOException)
        {
            throw new InvalidOperationException("TelegramRegistrationEmailFailed");
        }
    }
}