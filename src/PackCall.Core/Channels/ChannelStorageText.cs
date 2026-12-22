using System.Text;

namespace PackCall.Core.Channels;

internal static class ChannelStorageText
{
    public static bool IsValid(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value))
            return false;

        var index = 0;
        for (var length = 0; index < value.Length; length++)
        {
            if (length == maxLength || !Rune.TryGetRuneAt(value, index, out var rune) || rune.Value == 0)
                return false;
            index += rune.Utf16SequenceLength;
        }

        return true;
    }
}
