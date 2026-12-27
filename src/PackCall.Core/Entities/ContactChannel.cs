using PackCall.Core.Channels;

namespace PackCall.Core.Entities;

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

    internal static ContactChannel Create(string channel, string? address)
    {
        var normalized = ChannelRegistry.Resolve(channel).NormalizeAddress(address);
        return new ContactChannel { Channel = channel, Address = normalized };
    }

    internal void UpdateAddress(ContactChannel validated) => Address = validated.Address;
}
