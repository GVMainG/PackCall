using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using PackCall.Core.Entities;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

public sealed class TelegramSender(Uri endpoint) : IMessageSender, IDisposable
{
    private readonly OperatorHttpTransport _transport = new(endpoint, TimeSpan.FromSeconds(5), useProxy: false);

    public async Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Channel != ContactChannel.Telegram || request.Address.Contains('\0')
            || !long.TryParse(request.Address, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chatId)
            || chatId == 0)
            throw new TestOperatorValidationException();

        return await _transport.SendAsync(
            () => new StringContent(JsonSerializer.Serialize(new { chat_id = chatId, text = request.MessageText }),
                Encoding.UTF8, "application/json"), ReadResponseAsync, ct);
    }

    private static async Task<SendResult> ReadResponseAsync(HttpResponseMessage response,
        CancellationToken deadline, CancellationToken ct)
    {
        var status = response.StatusCode;
        if ((int)status >= 500) throw new TestOperatorServiceException();
        if (status is not (HttpStatusCode.OK or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden))
            throw new TestOperatorProtocolException();

        using var json = await OperatorHttpTransport.ReadJsonAsync(response.Content, deadline,
            new JsonDocumentOptions { AllowDuplicateProperties = false });
        ct.ThrowIfCancellationRequested();
        return Classify(status, json.RootElement);
    }

    private static SendResult Classify(HttpStatusCode status, JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("ok", out var ok))
            throw new TestOperatorProtocolException();

        if (status == HttpStatusCode.OK && ok.ValueKind == JsonValueKind.True
            && root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Object
            && result.TryGetProperty("message_id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.TryGetInt64(out var messageId) && messageId > 0)
            return SendResult.Success();

        if (status != HttpStatusCode.OK && ok.ValueKind == JsonValueKind.False
            && root.TryGetProperty("error_code", out var error) && error.ValueKind == JsonValueKind.Number
            && error.TryGetInt32(out var errorCode) && errorCode == (int)status)
            return SendResult.Failure(status == HttpStatusCode.BadRequest ? "TelegramValidation" : "TelegramRejected");

        throw new TestOperatorProtocolException();
    }

    public void Dispose() => _transport.Dispose();
}
