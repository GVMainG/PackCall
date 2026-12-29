using System.Text;

namespace PackCall.Core.Channels;

/// <summary>
/// Проверяет корректность текста канала: непустой, без U+0000 и в пределах лимита скалярных значений Unicode.
/// </summary>
internal static class ChannelStorageText
{
    /// <summary>Проверяет, что текст непустой, без U+0000 и не длиннее лимита в скалярных значениях Unicode.</summary>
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
