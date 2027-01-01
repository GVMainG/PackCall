using System.Text.Json;

namespace PackCall.Operators;

/// <summary>
/// Отправляет HTTP-запросы тестовых операторов с таймаутом и лимитом ответа, переводя сбои в тестовые исключения.
/// </summary>
internal sealed class OperatorHttpTransport(Uri endpoint, TimeSpan timeout, bool useProxy = true) : IDisposable
{
    private const int DefaultMaximumResponseBytes = 4096;

    // Не передаём URL или тело запроса диагностике HttpClientFactory и не распространяем трассировку.
    private readonly HttpMessageInvoker _client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = useProxy, ActivityHeadersPropagator = null
    });

    /// <summary>Отправляет POST-запрос с таймаутом и необязательными заголовками, читает ответ и переводит сбои в тестовые исключения.</summary>
    public async Task<TResult> SendAsync<TResult>(Func<HttpContent> createContent,
        Func<HttpResponseMessage, CancellationToken, CancellationToken, Task<TResult>> readResponse,
        CancellationToken ct, IReadOnlyDictionary<string, string>? requestHeaders = null)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = createContent() };
            // Заголовки конкретного запроса (например, секретный ключ) не попадают в URL и диагностику.
            if (requestHeaders is not null)
                foreach (var (name, value) in requestHeaders)
                    request.Headers.TryAddWithoutValidation(name, value);
            using var response = await _client.SendAsync(request, deadline.Token);
            return await readResponse(response, deadline.Token, ct);
        }
        catch (Exception) when (ct.IsCancellationRequested) { throw new OperationCanceledException(ct); }
        catch (OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
            throw new TestOperatorTimeoutException();
        }
        catch (JsonException) { throw new TestOperatorProtocolException(); }
        catch (HttpRequestException) { throw new TestOperatorTransportException(); }
        catch (IOException) { throw new TestOperatorTransportException(); }
    }

    /// <summary>Читает JSON ответа с заданным лимитом; переполнение даёт TestOperatorProtocolException.</summary>
    public static async Task<JsonDocument> ReadJsonAsync(HttpContent content, CancellationToken ct,
        JsonDocumentOptions options = default, int maximumResponseBytes = DefaultMaximumResponseBytes)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximumResponseBytes);
        var stream = await content.ReadAsStreamAsync(ct);
        // Читаем дополнительный байт, чтобы отличить точный лимит от переполнения.
        var bytes = new byte[maximumResponseBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
        if (count > maximumResponseBytes) throw new TestOperatorProtocolException();
        return JsonDocument.Parse(bytes.AsMemory(0, count), options);
    }

    /// <summary>Освобождает HTTP-клиент.</summary>
    public void Dispose() => _client.Dispose();
}
