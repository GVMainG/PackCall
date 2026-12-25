using PackCall.Core.Channels;
using PackCall.Core.Exceptions;

namespace PackCall.Core.Entities;

/// <summary>Хранит нормализованный адрес контакта в канале и задаёт имена поддерживаемых каналов.</summary>
public sealed class ContactChannel
{
    public const string Email = "email";
    public const string Telegram = "telegram";

    private ContactChannel() { }

    public Guid Id { get; private set; }
    public Guid ContactId { get; private set; }
    public string Channel { get; private set; } = null!;
    public string Address { get; private set; } = null!;
    public Contact Contact { get; private set; } = null!;

    /// <summary>
    /// Создаёт адрес канала, нормализуя его через реестр; некорректный адрес даёт ContactValidationException.
    /// </summary>
    internal static ContactChannel Create(string channel, string? address)
    {
        var normalized = ChannelRegistry.Resolve(channel).NormalizeAddress(address);
        if (!ChannelStorageText.IsValid(normalized, 255))
            throw new ContactValidationException("Адрес канала должен содержать от 1 до 255 корректных символов Unicode, включая непробельный символ. U+0000 запрещён.");
        return new ContactChannel { Channel = channel, Address = normalized };
    }

    /// <summary>Заменяет адрес на проверенный адрес из другого экземпляра.</summary>
    internal void UpdateAddress(ContactChannel validated) => Address = validated.Address;
}
