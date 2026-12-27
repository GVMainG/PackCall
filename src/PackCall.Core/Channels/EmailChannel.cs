using System.Net.Mail;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;

namespace PackCall.Core.Channels;

/// <summary>Описывает канал email: нормализует адрес в нижний регистр и не ограничивает текст сообщения.</summary>
public sealed class EmailChannel : IChannel
{
    public string Name => ContactChannel.Email;
    /// <summary>Всегда возвращает null, потому что текст сообщения email не ограничивается.</summary>
    public string? ValidateMessage(string text) => null;

    /// <summary>
    /// Приводит email к нижнему регистру; некорректный адрес или длина свыше 255 символов дают ContactValidationException.
    /// </summary>
    public string NormalizeAddress(string? address)
    {
        var value = (address?.Trim() ?? "").ToLowerInvariant();
        if (value.Length > 255 || value.Contains('\0') || !MailAddress.TryCreate(value, out var email) ||
            !string.Equals(email.Address, value, StringComparison.Ordinal))
            throw new ContactValidationException("Укажите корректный email длиной не более 255 символов.");
        return value;
    }
}
