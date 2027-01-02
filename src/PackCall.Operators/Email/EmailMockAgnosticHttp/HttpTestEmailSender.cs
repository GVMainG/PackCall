using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PackCall.Core.Sending;

namespace PackCall.Operators.Email.EmailMockAgnosticHttp;

/// <summary>Отправляет email через HTTP-эндпоинт тестового оператора и классифицирует его JSON-ответ.</summary>
public sealed class HttpTestEmailSender(TestOperatorSettings settings) : IMessageSender, IDisposable
{
    private readonly OperatorHttpTransport _transport = new();
    private readonly Uri _endpoint = new(settings.OperatorUrl!, "v1/email/send");
    private readonly TimeSpan _timeout = settings.Timeout ?? TimeSpan.FromSeconds(5);
    private readonly bool _simulateErrors = settings.SimulateErrors;

    /// <inheritdoc/>
    public async Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        EmailRequestValidation.Validate(request);
        return await _transport.SendAsync(_endpoint, _timeout, () => JsonContent.Create(new
        {
            delivery_id = request.DeliveryId, campaign_id = request.CampaignId,
            recipient_id = request.ContactId, recipient_email = request.Address,
            message_text = request.MessageText, simulate_errors = _simulateErrors
        }), ReadResponseAsync, ct);
    }

    /// <summary>Читает ответ оператора, проверяя статус и тип содержимого, и классифицирует результат.</summary>
    private static async Task<SendResult> ReadResponseAsync(HttpResponseMessage response,
        CancellationToken deadline, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (response.StatusCode == HttpStatusCode.UnprocessableEntity) throw new TestOperatorValidationException();
        if ((int)response.StatusCode >= 500) throw new TestOperatorServiceException();
        if (response.StatusCode != HttpStatusCode.OK
            || !string.Equals(response.Content.Headers.ContentType?.MediaType, "application/json", StringComparison.OrdinalIgnoreCase))
            throw new TestOperatorProtocolException();

        using var json = await OperatorHttpTransport.ReadJsonAsync(response.Content, deadline);
        var outcome = Classify(json.RootElement);
        ct.ThrowIfCancellationRequested();
        return outcome;
    }

    /// <summary>
    /// Разбирает JSON-ответ оператора в результат отправки; неизвестный ответ даёт TestOperatorProtocolException.
    /// </summary>
    private static SendResult Classify(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || root.GetPropertyCount() != 2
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

    /// <summary>Освобождает HTTP-транспорт.</summary>
    public void Dispose() => _transport.Dispose();
}
