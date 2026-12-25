using System.Text.Json;

namespace PackCall.Operators;

/// <summary>
/// Отправляет HTTP-запросы тестовых операторов с таймаутом и лимитом ответа, переводя сбои в тестовые исключения.
/// </summary>
internal sealed class OperatorHttpTransport(Uri endpoint, TimeSpan timeout, bool useProxy = true) : IDisposable
{
    private const int MaximumResponseBytes = 4096;

    // Не передаём URL или тело запроса диагностике HttpClientFactory и не распространяем трассировку.
    private readonly HttpMessageInvoker _client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false, UseCookies = false, UseProxy = useProxy, ActivityHeadersPropagator = null
    });

    public async Task<TResult> SendAsync<TResult>(Func<HttpContent> createContent,
        Func<HttpResponseMessage, CancellationToken, CancellationToken, Task<TResult>> readResponse,
        CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = createContent() };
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

    public static async Task<JsonDocument> ReadJsonAsync(HttpContent content, CancellationToken ct,
        JsonDocumentOptions options = default)
    {
        var stream = await content.ReadAsStreamAsync(ct);
        // Читаем дополнительный байт, чтобы отличить ровно 4096 байт от переполнения.
        var bytes = new byte[MaximumResponseBytes + 1];
        var count = await stream.ReadAtLeastAsync(bytes, bytes.Length, throwOnEndOfStream: false, cancellationToken: ct);
        if (count > MaximumResponseBytes) throw new TestOperatorProtocolException();
        return JsonDocument.Parse(bytes.AsMemory(0, count), options);
    }

    public void Dispose() => _client.Dispose();
}
