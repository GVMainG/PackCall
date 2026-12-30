using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators.Telegram.TelegramBot;

/// <summary>Отправляет сообщения через Telegram Bot API с соблюдением квоты и обработкой ограничений частоты.</summary>
public sealed class TelegramSender(Uri endpoint, ITelegramQuota quota, long? allowedChatId = null, ILogger<TelegramSender>? logger = null)
    : IQuotaControlledSender, IDisposable
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonDocumentOptions ResponseOptions = new() { AllowDuplicateProperties = false };
    private readonly OperatorHttpTransport _transport = new(endpoint, RequestTimeout, useProxy: false);

    /// <inheritdoc/>
    public async Task<SendResult> SendAsync(SendRequest request, CancellationToken ct) =>
        (await SendWhenAdmittedAsync(request, static _ => Task.FromResult(true), ct))!;

    /// <inheritdoc/>
    public async Task<SendResult?> SendWhenAdmittedAsync(SendRequest request,
        Func<CancellationToken, Task<bool>> registerAttempt, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (request.Channel != ContactChannel.Telegram || request.Address.Contains('\0')
            || !long.TryParse(request.Address, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var chatId)
            || chatId == 0)
            throw new TestOperatorValidationException();

        var chatAllowed = allowedChatId is null || chatId == allowedChatId;
        if (chatAllowed)
            await quota.WaitForPermitAsync(ct);
        if (!await registerAttempt(ct))
            return null;
        ct.ThrowIfCancellationRequested();
        if (!chatAllowed)
            return SendResult.Failure("TelegramChatNotAllowed");

        var result = await _transport.SendAsync(
            () => new StringContent(JsonSerializer.Serialize(new { chat_id = chatId, text = request.MessageText }),
                Encoding.UTF8, "application/json"),
            (response, deadline, cancellationToken) => ReadResponseAsync(response, deadline, cancellationToken, request.DeliveryId, chatId), ct);
        if (result.RetryAfter is { } retryAfter)
        {
            using var persistDeadline = new CancellationTokenSource(RequestTimeout);
            try
            {
                await quota.PauseAsync(retryAfter, persistDeadline.Token);
            }
            catch (Exception error) when (error is SendQuotaStoreException ||
                error is OperationCanceledException && persistDeadline.IsCancellationRequested)
            {
                // Даже при сбое общей паузы передаём подтверждённый retry_after для записи срока этой доставки.
                var reason = error is SendQuotaStoreException storeError ? storeError.Reason : "Timeout";
                logger?.LogWarning("TelegramQuotaPauseFailed: доставка {DeliveryId}, причина {Reason}",
                    request.DeliveryId, reason);
            }
        }
        return result;
    }

    /// <summary>Проверяет токен бота вызовом getMe; сбой даёт PackCallConfigurationException.</summary>
    internal static async Task<long> VerifyBotAsync(Uri endpoint, CancellationToken ct)
    {
        using var transport = new OperatorHttpTransport(endpoint, RequestTimeout, useProxy: false);
        try
        {
            return await transport.SendAsync(static () => new StringContent("{}", Encoding.UTF8, "application/json"),
                ReadBotAsync, ct);
        }
        catch (TestOperatorException error)
        {
            throw new PackCallConfigurationException($"TelegramGetMeFailed ({error.Message})");
        }
    }

    /// <summary>Читает ответ getMe и возвращает идентификатор бота; отказ токена даёт ошибку конфигурации.</summary>
    private static async Task<long> ReadBotAsync(HttpResponseMessage response, CancellationToken deadline, CancellationToken ct)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.NotFound)
            throw new PackCallConfigurationException("TelegramBotTokenRejected");
        if ((int)response.StatusCode >= 500) throw new TestOperatorServiceException();
        if (response.StatusCode != HttpStatusCode.OK) throw new TestOperatorProtocolException();

        using var json = await OperatorHttpTransport.ReadJsonAsync(response.Content, deadline, ResponseOptions);
        ct.ThrowIfCancellationRequested();
        if (TryReadResult(json.RootElement, out var bot)
            && bot.TryGetProperty("is_bot", out var isBot) && isBot.ValueKind == JsonValueKind.True
            && bot.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.TryGetInt64(out var botId) && botId > 0)
            return botId;
        throw new TestOperatorProtocolException();
    }

    /// <summary>Разбирает ответ Bot API в результат отправки, включая ограничение частоты с retry_after.</summary>
    private async Task<SendResult> ReadResponseAsync(HttpResponseMessage response,
        CancellationToken deadline, CancellationToken ct, Guid deliveryId, long chatId)
    {
        var status = response.StatusCode;
        if ((int)status >= 500) throw new TestOperatorServiceException();
        if (status is not (HttpStatusCode.OK or HttpStatusCode.BadRequest or HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests))
            throw new TestOperatorProtocolException();

        using var json = await OperatorHttpTransport.ReadJsonAsync(response.Content, deadline, ResponseOptions);
        ct.ThrowIfCancellationRequested();
        var root = json.RootElement;
        if (status == HttpStatusCode.OK && TryReadResult(root, out var result)
            && result.TryGetProperty("message_id", out var id) && id.ValueKind == JsonValueKind.Number
            && id.TryGetInt64(out var messageId) && messageId > 0)
        {
            // Поздняя сверка требует числовой чат из ответа: несовпадение с запросом — ошибка протокола.
            if (!result.TryGetProperty("chat", out var chat) || chat.ValueKind != JsonValueKind.Object
                || !chat.TryGetProperty("id", out var chatIdElement) || chatIdElement.ValueKind != JsonValueKind.Number
                || !chatIdElement.TryGetInt64(out var responseChatId) || responseChatId != chatId)
                throw new TestOperatorProtocolException();
            if (allowedChatId is not null)
                logger?.LogInformation("Telegram accepted delivery {DeliveryId} with message ID {TelegramMessageId}",
                    deliveryId, messageId);
            return SendResult.Success(new SendConfirmation(responseChatId, messageId));
        }

        if (status != HttpStatusCode.OK && root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.False
            && root.TryGetProperty("error_code", out var error) && error.ValueKind == JsonValueKind.Number
            && error.TryGetInt32(out var errorCode) && errorCode == (int)status)
        {
            if (status != HttpStatusCode.TooManyRequests)
                return SendResult.Failure(status == HttpStatusCode.BadRequest ? "TelegramValidation" : "TelegramRejected");
            if (root.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("retry_after", out var retry) && retry.ValueKind == JsonValueKind.Number
                && retry.TryGetInt32(out var seconds) && seconds > 0)
            {
                logger?.LogInformation("TelegramRateLimited: доставка {DeliveryId}, повтор через {RetryAfterSeconds} с",
                    deliveryId, seconds);
                return SendResult.RateLimited(TimeSpan.FromSeconds(seconds));
            }
        }

        throw new TestOperatorProtocolException();
    }

    /// <summary>Извлекает объект result из успешного ответа Bot API; иначе возвращает false.</summary>
    private static bool TryReadResult(JsonElement root, out JsonElement result)
    {
        result = default;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
            && root.TryGetProperty("result", out result) && result.ValueKind == JsonValueKind.Object;
    }

    /// <summary>Освобождает HTTP-транспорт.</summary>
    public void Dispose() => _transport.Dispose();
}
