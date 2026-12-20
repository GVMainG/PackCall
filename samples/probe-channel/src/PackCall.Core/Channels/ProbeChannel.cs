using PackCall.Core.Exceptions;

namespace PackCall.Core.Channels;

// Образец пробного канала: копируется в src/PackCall.Core/Channels, обнаруживается реестром при старте.
public sealed class ProbeChannel : IChannel
{
    public string Name => "probe-demo";

    public int? MaxMessageLength => null;

    public string NormalizeAddress(string? address)
    {
        var value = (address ?? "").Trim().ToLowerInvariant();
        if (value.Length == 0 || value.Any(char.IsWhiteSpace))
            throw new ContactValidationException("Укажите адрес пробного канала без пробелов.");
        return value;
    }
}
