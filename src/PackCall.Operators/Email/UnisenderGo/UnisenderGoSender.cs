using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PackCall.Core.Sending;

namespace PackCall.Operators.Email.UnisenderGo;

/// <summary>Отправляет email через Unisender Go API: ключ в заголовке X-API-KEY, идемпотентность по DeliveryId.</summary>
public sealed class UnisenderGoSender(Uri endpoint, string apiKey, string subject, string fromEmail,
    ILogger<UnisenderGoSender>? logger = null, TimeSpan? timeout = null) : IMessageSender, IDisposable
{
    private static readonly JsonDocumentOptions ResponseOptions = new() { AllowDuplicateProperties = false };
    private readonly OperatorHttpTransport _transport = new(endpoint, timeout ?? TimeSpan.FromSeconds(5), useProxy: false);
    private readonly IReadOnlyDictionary<string, string> _headers = new Dictionary<string, string> { ["X-API-KEY"] = apiKey };

    /// <inheritdoc/>
    public async Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EmailRequestValidation.Validate(request);
        return await _transport.SendAsync(
            () => new StringContent(JsonSerializer.Serialize(new
            {
                message = new
                {
                    recipients = new[] { new { email = request.Address } },
                    body = new { plaintext = request.MessageText },
                    subject,
                    from_email = fromEmail,
                    idempotence_key = request.DeliveryId.ToString()
                }
            }), Encoding.UTF8, "application/json"),
            (response, deadline, token) => ReadResponseAsync(response, deadline, token, request), ct, _headers);
    }

    /// <summary>Разбирает ответ API в результат отправки; неизвестный исход даёт исключение, а не терминальную запись.</summary>
    private async Task<SendResult> ReadResponseAsync(HttpResponseMessage response,
        CancellationToken deadline, CancellationToken ct, SendRequest request)
    {
        var status = response.StatusCode;
        if ((int)status >= 500) throw new TestOperatorServiceException();
        if (status == HttpStatusCode.TooManyRequests) return ReadRateLimit(response, request.DeliveryId);
        if (status is not (HttpStatusCode.OK or HttpStatusCode.BadRequest)) throw new TestOperatorProtocolException();

        using var json = await OperatorHttpTransport.ReadJsonAsync(response.Content, deadline, ResponseOptions);
        ct.ThrowIfCancellationRequested();
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object) throw new TestOperatorProtocolException();

        if (status == HttpStatusCode.OK)
        {
            if (root.TryGetProperty("status", out var statusValue) && statusValue.ValueKind == JsonValueKind.String
                && statusValue.GetString() == "success"
                && root.TryGetProperty("job_id", out var job) && job.ValueKind == JsonValueKind.String
                && !string.IsNullOrEmpty(job.GetString())
                && (!root.TryGetProperty("failed_emails", out var failed) || failed.ValueKind == JsonValueKind.Object))
            {
                // Sent только при однозначном приёме именно нашего адресата.
                if (failed.ValueKind == JsonValueKind.Object && failed.TryGetProperty(request.Address, out _))
                    return SendResult.Failure("UnisenderGoRejected");
                logger?.LogInformation("UnisenderGo accepted delivery {DeliveryId} with job ID {UnisenderGoJobId}",
                    request.DeliveryId, job.GetString());
                return SendResult.Success();
            }
            throw new TestOperatorProtocolException();
        }

        // HTTP 400: код 204 — явный отказ всем адресатам, 1573 — дубликат ключа с неизвестным исходом первой попытки.
        if (root.TryGetProperty("status", out var errorStatus) && errorStatus.ValueKind == JsonValueKind.String
            && errorStatus.GetString() == "error"
            && root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number
            && code.TryGetInt32(out var apiCode))
        {
            if (apiCode == 204) return SendResult.Failure("UnisenderGoRejected");
            if (apiCode == 1573) throw new UnisenderGoDuplicateException();
        }
        throw new TestOperatorProtocolException();
    }

    /// <summary>Читает Retry-After ограничения частоты; без положительной паузы исход неизвестен.</summary>
    private SendResult ReadRateLimit(HttpResponseMessage response, Guid deliveryId)
    {
        var retry = response.Headers.RetryAfter;
        var delay = retry?.Delta ?? (retry?.Date is { } date ? date - DateTimeOffset.UtcNow : null);
        if (delay is not { } pause || pause <= TimeSpan.Zero) throw new TestOperatorProtocolException();
        logger?.LogInformation("UnisenderGoRateLimited: доставка {DeliveryId}, повтор через {RetryAfterSeconds} с",
            deliveryId, (int)Math.Ceiling(pause.TotalSeconds));
        return SendResult.RateLimited(pause);
    }

    /// <summary>Освобождает HTTP-транспорт.</summary>
    public void Dispose() => _transport.Dispose();
}
