using System.Security.Cryptography;
using System.Text;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;

namespace PackCall.Core.Subscriptions;

/// <summary>Проводит личный диалог Telegram от первого сообщения до подтверждённой привязки.</summary>
public sealed class TelegramRegistrationService(ITelegramRegistrationRepository repository,
    ITelegramRegistrationEmailSender emailSender)
{
    private static readonly TimeSpan CodeLifetime = TimeSpan.FromMinutes(10);
    private const int MaximumCodeAttempts = 5;

    public async Task<TelegramRegistrationReply?> HandleAsync(long botId, TelegramUpdate update, CancellationToken ct)
    {
        if (!update.IsPrivate || update.ChatId == 0) return null;
        var now = await repository.GetUtcNowAsync(ct);
        var session = await repository.GetOrCreateSessionAsync(botId, update.ChatId, ct);
        var text = update.Text?.Trim();
        if (text?.Equals("/stop", StringComparison.OrdinalIgnoreCase) == true)
        {
            if (session.ConfirmedAt is null)
                return new TelegramRegistrationReply(update.ChatId, "Подписка не активна.");
            var wasActive = session.UnsubscribedAt is null;
            if (!await repository.SetSubscriptionAsync(botId, update.ChatId, false, now, ct, update.UpdateId))
                return null;
            return new TelegramRegistrationReply(update.ChatId,
                wasActive ? "Подписка отменена." : "Подписка уже отменена.");
        }
        if (session.ConfirmedAt is not null)
        {
            if (text?.Equals("/start", StringComparison.OrdinalIgnoreCase) == true)
            {
                var resuming = session.UnsubscribedAt is not null;
                if (!await repository.SetSubscriptionAsync(botId, update.ChatId, true, now, ct, update.UpdateId))
                    return null;
                if (resuming) return new TelegramRegistrationReply(update.ChatId, "Подписка возобновлена.");
            }
            return new TelegramRegistrationReply(update.ChatId, "Подписка уже подтверждена.");
        }

        if (IsSixDigits(text))
            return await ConfirmAsync(session, text!, now, ct);
        if (!string.IsNullOrWhiteSpace(text) && !text.Equals("/start", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var email = ContactChannel.Create(ContactChannel.Email, text).Address;
                return await AcceptEmailAsync(session, email, now, ct);
            }
            catch (ContactValidationException)
            {
            }
        }
        return new TelegramRegistrationReply(update.ChatId, "Введите email для подтверждения подписки.");
    }

    private async Task<TelegramRegistrationReply> AcceptEmailAsync(TelegramRegistrationSession session,
        string email, DateTime now, CancellationToken ct)
    {
        if (session.Email != email || session.CodeExpiresAt <= now || session.CodeAttempts >= MaximumCodeAttempts)
        {
            session.SetEmail(email, RandomNumberGenerator.GetBytes(32), now.Add(CodeLifetime), now);
            await repository.SaveSessionAsync(session, ct);
        }
        if (session.CodeSentAt is null)
        {
            await emailSender.SendCodeAsync(email, TelegramRegistrationCode.Create(session), ct);
            session.MarkCodeSent(now);
            await repository.SaveSessionAsync(session, ct);
        }
        return new TelegramRegistrationReply(session.ChatId, "Код отправлен на указанный email. Введите его в этом диалоге.");
    }

    private async Task<TelegramRegistrationReply> ConfirmAsync(TelegramRegistrationSession session,
        string code, DateTime now, CancellationToken ct)
    {
        if (session.Email is null || session.CodeSalt is null || session.CodeExpiresAt is null)
            return new TelegramRegistrationReply(session.ChatId, "Сначала введите email.");
        if (session.CodeExpiresAt <= now || session.CodeAttempts >= MaximumCodeAttempts)
            return new TelegramRegistrationReply(session.ChatId, "Код недействителен. Отправьте /start для новой регистрации.");
        var expected = TelegramRegistrationCode.Create(session);
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(code), Encoding.ASCII.GetBytes(expected)))
        {
            session.RegisterFailedAttempt(now);
            await repository.SaveSessionAsync(session, ct);
            return new TelegramRegistrationReply(session.ChatId, "Код не совпадает. Проверьте код из последнего письма.");
        }

        var linked = await repository.ConfirmContactAsync(session, now, ct);
        return linked.Conflict
            ? new TelegramRegistrationReply(session.ChatId, "Эти Email и chat ID нельзя связать одной подпиской. Обратитесь к оператору.")
            : new TelegramRegistrationReply(session.ChatId, "Подписка подтверждена.");
    }

    private static bool IsSixDigits(string? value) => value is { Length: 6 } && value.All(char.IsAsciiDigit);
}
