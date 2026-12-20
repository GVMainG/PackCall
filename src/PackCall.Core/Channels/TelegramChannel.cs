using System.Globalization;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;

namespace PackCall.Core.Channels;

public sealed class TelegramChannel : IChannel
{
    public string Name => ContactChannel.Telegram;
    public int? MaxMessageLength => 4096;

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
