using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using PackCall.Core.Entities;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

public sealed class TelegramSender(Uri endpoint) : IMessageSender, IDisposable
{
    private const int MaximumResponseBytes = 4096;
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);
    // Bypass HttpClientFactory logging and disable outgoing trace propagation.
    private readonly HttpMessageInvoker _client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = false, ActivityHeadersPropagator = null
    });

    public async Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Channel != ContactChannel.Telegram || request.Address.Contains('\0')
            || !long.TryParse(request.Address, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chatId)
            || chatId == 0)
            throw new TestOperatorValidationException();

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(Timeout);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { chat_id = chatId, text = request.MessageText }),
                    Encoding.UTF8, "application/json")
            };
            using var response = await _client.SendAsync(message, deadline.Token);
            var status = response.StatusCode;
            if ((int)status >= 500) throw new TestOperatorServiceException();
            if (status is not (HttpStatusCode.OK or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden))
                throw new TestOperatorProtocolException();

            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var bytes = new byte[MaximumResponseBytes + 1];
            var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false,
                cancellationToken: deadline.Token);
            if (count > MaximumResponseBytes) throw new TestOperatorProtocolException();
            using var json = JsonDocument.Parse(bytes.AsMemory(0, count), new JsonDocumentOptions
            {
                AllowDuplicateProperties = false
            });
            ct.ThrowIfCancellationRequested();
            return Classify(status, json.RootElement);
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (OperationCanceledException) { throw new TestOperatorTimeoutException(); }
        catch (JsonException) { throw new TestOperatorProtocolException(); }
        catch (HttpRequestException) { throw new TestOperatorTransportException(); }
        catch (IOException) { throw new TestOperatorTransportException(); }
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

    public void Dispose() => _client.Dispose();
}
