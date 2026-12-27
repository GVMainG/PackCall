using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Infrastructure.Sending;

// HttpMessageInvoker поверх SocketsHttpHandler обходит журналирование HttpClientFactory и диагностику HttpClient.
// Адаптер не выводит URL запроса или его содержимое.
public sealed class HttpTestEmailSender : IMessageSender, IDisposable
{
    private const int MaximumResponseBytes = 4096;
    private readonly HttpMessageInvoker _client;
    private readonly Uri _endpoint;
    private readonly TimeSpan _timeout;
    private readonly bool _simulateErrors;

    public HttpTestEmailSender(TestOperatorSettings settings)
    {
        _simulateErrors = settings.SimulateErrors;
        _endpoint = new Uri(settings.OperatorUrl!, "v1/email/send");
        _timeout = settings.Timeout ?? TimeSpan.FromSeconds(5);
        _client = new HttpMessageInvoker(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false,
            ActivityHeadersPropagator = null
        });
    }

    public async Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EmailRequestValidation.Validate(request);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);
        try
        {
            using var message = new HttpRequestMessage(HttpMethod.Post, _endpoint)
            {
                Content = JsonContent.Create(new
                {
                    delivery_id = request.DeliveryId, campaign_id = request.CampaignId,
                    recipient_id = request.ContactId, recipient_email = request.Address,
                    message_text = request.MessageText, simulate_errors = _simulateErrors
                })
            };
            using var response = await _client.SendAsync(message, deadline.Token);
            ct.ThrowIfCancellationRequested();
            if (response.StatusCode == HttpStatusCode.UnprocessableEntity) throw new TestOperatorValidationException();
            if ((int)response.StatusCode >= 500) throw new TestOperatorServiceException();
            if (response.StatusCode != HttpStatusCode.OK
                || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
                throw new TestOperatorProtocolException();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var outcome = await ReadOutcomeAsync(stream, deadline.Token);
            ct.ThrowIfCancellationRequested();
            return outcome;
        }
        catch (Exception) when (ct.IsCancellationRequested)
        {
            throw new OperationCanceledException(ct);
        }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new TestOperatorTimeoutException();
        }
        catch (JsonException) { throw new TestOperatorProtocolException(); }
        catch (HttpRequestException) { throw new TestOperatorTransportException(); }
        catch (IOException) { throw new TestOperatorTransportException(); }
    }

    private static async Task<SendResult> ReadOutcomeAsync(Stream stream, CancellationToken ct)
    {
        // Дополнительный байт позволяет отличить ответ ровно по лимиту от превышения лимита.
        var bytes = new byte[MaximumResponseBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
        if (count > MaximumResponseBytes) throw new TestOperatorProtocolException();
        using var json = JsonDocument.Parse(bytes.AsMemory(0, count));
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2
            || !root.TryGetProperty("result", out var result) || result.ValueKind != JsonValueKind.String
            || !root.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String)
            throw new TestOperatorProtocolException();

        // Только явный ответ оператора даёт основание выставить Sent или Failed.
        return (result.GetString(), code.GetString()) switch
        {
            ("accepted", "AcceptedByProvider") => SendResult.Success(),
            ("rejected", "SimulatedOperatorRejected") => SendResult.Failure("SimulatedOperatorRejected"),
            _ => throw new TestOperatorProtocolException()
        };
    }

    public void Dispose() => _client.Dispose();
}
