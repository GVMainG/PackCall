using System.Net.Mail;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;

namespace PackCall.Core.Channels;

/// <summary>Описывает канал email: нормализует адрес в нижний регистр и не ограничивает текст сообщения.</summary>
public sealed class EmailChannel : IChannel
{
    public string Name => ContactChannel.Email;
    public string? ValidateMessage(string text) => null;

    public string NormalizeAddress(string? address)
    {
        var value = (address?.Trim() ?? "").ToLowerInvariant();
        if (value.Length > 255 || value.Contains('\0') || !MailAddress.TryCreate(value, out var email) ||
            !string.Equals(email.Address, value, StringComparison.Ordinal))
            throw new ContactValidationException("Укажите корректный email длиной не более 255 символов.");
        return value;
    }
}
