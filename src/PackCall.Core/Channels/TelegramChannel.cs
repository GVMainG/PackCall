using System.Globalization;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;

namespace PackCall.Core.Channels;

/// <summary>Описывает канал telegram: нормализует chat ID к целому числу и ограничивает сообщение 4096 символами.</summary>
public sealed class TelegramChannel : IChannel
{
    public string Name => ContactChannel.Telegram;
    /// <summary>Возвращает причину отказа, если текст превышает 4096 символов Unicode, иначе null.</summary>
    public string? ValidateMessage(string text)
    {
        const int limit = 4096;
        return text.EnumerateRunes().Count() > limit
            ? $"Для {Name} текст сообщения должен содержать не более {limit} символов."
            : null;
    }

    /// <summary>
    /// Приводит chat ID к ненулевому целому числу Int64; некорректное значение даёт ContactValidationException.
    /// </summary>
    public string NormalizeAddress(string? address)
    {
        var value = address?.Trim() ?? "";
        if (value.Contains('\0') ||
            !long.TryParse(value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chatId) ||
            chatId == 0)
            throw new ContactValidationException("Telegram chat ID должен быть ненулевым целым числом в диапазоне Int64.");
        return chatId.ToString(CultureInfo.InvariantCulture);
    }
}
