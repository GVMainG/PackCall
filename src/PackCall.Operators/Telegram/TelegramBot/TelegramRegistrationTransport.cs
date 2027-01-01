using System.Net;
using System.Text;
using System.Text.Json;
using PackCall.Core.Subscriptions;

namespace PackCall.Operators.Telegram.TelegramBot;

/// <summary>Читает входящие события и отправляет служебные ответы через Bot API.</summary>
public sealed class TelegramRegistrationTransport : ITelegramRegistrationTransport
{
    private static readonly JsonDocumentOptions ResponseOptions = new() { AllowDuplicateProperties = false };

    public async Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(Uri endpoint, long? offset, CancellationToken ct)
    {
        using var transport = new OperatorHttpTransport(new Uri(endpoint, "getUpdates"), TimeSpan.FromSeconds(30), useProxy: false);
        return await transport.SendAsync(
            () => new StringContent(JsonSerializer.Serialize(new { offset = offset ?? 0, timeout = 20, allowed_updates = new[] { "message" } }),
                Encoding.UTF8, "application/json"),
            async (response, deadline, cancellationToken) =>
            {
                if (response.StatusCode != HttpStatusCode.OK) throw new TestOperatorProtocolException();
                using var json = await OperatorHttpTransport.ReadJsonAsync(response.Content, deadline, ResponseOptions, 1_048_576);
                var updates = new List<TelegramUpdate>();
                foreach (var item in RequiredResult(json.RootElement).EnumerateArray())
                {
                    if (!item.TryGetProperty("update_id", out var idElement) || !idElement.TryGetInt64(out var updateId) || updateId <= 0)
                        throw new TestOperatorProtocolException();
                    if (!item.TryGetProperty("message", out var message) || message.ValueKind != JsonValueKind.Object
                        || !message.TryGetProperty("chat", out var chat) || chat.ValueKind != JsonValueKind.Object
                        || !chat.TryGetProperty("id", out var chatIdElement) || !chatIdElement.TryGetInt64(out var chatId))
                    {
                        updates.Add(new TelegramUpdate(updateId, 0, null, false));
                        continue;
                    }
                    var isPrivate = chat.TryGetProperty("type", out var type) && type.GetString() == "private";
                    var text = message.TryGetProperty("text", out var textElement) && textElement.ValueKind == JsonValueKind.String
                        ? textElement.GetString() : null;
                    updates.Add(new TelegramUpdate(updateId, chatId, text, isPrivate));
                }
                return updates;
            }, ct);
    }

    public async Task SendMessageAsync(Uri endpoint, long chatId, string text, CancellationToken ct)
    {
        using var transport = new OperatorHttpTransport(endpoint, TimeSpan.FromSeconds(5), useProxy: false);
        await transport.SendAsync(
            () => new StringContent(JsonSerializer.Serialize(new { chat_id = chatId, text }), Encoding.UTF8, "application/json"),
            async (response, deadline, cancellationToken) =>
            {
                if (response.StatusCode != HttpStatusCode.OK) throw new TestOperatorProtocolException();
                using var json = await OperatorHttpTransport.ReadJsonAsync(response.Content, deadline, ResponseOptions);
                var result = RequiredResult(json.RootElement);
                if (!result.TryGetProperty("message_id", out var id) || !id.TryGetInt64(out var messageId) || messageId <= 0
                    || !result.TryGetProperty("chat", out var chat) || chat.ValueKind != JsonValueKind.Object
                    || !chat.TryGetProperty("id", out var chatElement) || !chatElement.TryGetInt64(out var responseChatId)
                    || responseChatId != chatId)
                    throw new TestOperatorProtocolException();
                return true;
            }, ct);
    }

    private static JsonElement RequiredResult(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
            && root.TryGetProperty("result", out var result))
            return result;
        throw new TestOperatorProtocolException();
    }
}
