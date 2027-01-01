using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace PackCall.Core.Subscriptions;

internal static class TelegramRegistrationCode
{
    public static string Create(TelegramRegistrationSession session)
    {
        if (session.Email is null || session.CodeSalt is null)
            throw new InvalidOperationException("Registration code requires email and salt.");
        var payload = Encoding.UTF8.GetBytes($"{session.BotId}:{session.ChatId}:{session.Email}");
        var hash = HMACSHA256.HashData(session.CodeSalt, payload);
        return (BinaryPrimitives.ReadUInt32BigEndian(hash) % 1_000_000).ToString("D6");
    }
}