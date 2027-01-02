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
public sealed class TelegramSender(Uri endpoint, ITelegramQuota quota, long? allowedChatId = null,
    ILogger<TelegramSender>? logger = null, bool paid = false, TimeProvider? timeProvider = null,
    long? subscriptionBotId = null)
    : IQuotaControlledSender, ISubscriptionAwareSender, IDisposable
{
    internal const string TokenRejected = "TelegramBotTokenRejected";
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonDocumentOptions ResponseOptions = new() { AllowDuplicateProperties = false };
    private readonly OperatorHttpTransport _transport = new(useProxy: false);

    public long? SubscriptionBotId => subscriptionBotId;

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
        if (!chatAllowed)
            return await registerAttempt(ct) ? SendResult.Failure("TelegramChatNotAllowed") : null;

        var sharedQuota = quota as TelegramQuota;
        var permit = default(TelegramSendPermit);
        if (sharedQuota is null)
            await quota.WaitForPermitAsync(ct);
        else
            permit = await sharedQuota.WaitForDeliveryPermitAsync(ct);
        if (permit.RetryAfter is { } delay)
            return SendResult.Reschedule(delay);
        if (permit.ProbeId is { } probeId && !await VerifyProbeAsync(sharedQuota!, probeId, request.DeliveryId, ct))
            return SendResult.Reschedule(TimeSpan.FromSeconds(1));
        if (!await registerAttempt(ct))
            return null;

        ct.ThrowIfCancellationRequested();
        if (paid && !await quota.TryReserveStarsAsync(request.CampaignId, ct))
            return SendResult.Failure("TelegramBudgetUnavailable");

        if (sharedQuota is not null && await sharedQuota.GetDispatchDelayAsync(permit.ProbeId, ct) is { } dispatchDelay)
        {
            if (paid)
                await RefundStarsAsync(request);
            return SendResult.Reschedule(dispatchDelay);
        }

        SendResult result;
        try
        {
            result = await _transport.SendAsync(endpoint, RequestTimeout,
                () => new StringContent(paid
                    ? JsonSerializer.Serialize(new { chat_id = chatId, text = request.MessageText, allow_paid_broadcast = true })
                    : JsonSerializer.Serialize(new { chat_id = chatId, text = request.MessageText }), Encoding.UTF8, "application/json"),
                (response, deadline, cancellationToken) => ReadResponseAsync(response, deadline, cancellationToken, request.DeliveryId, chatId), ct);
        }
        catch (TestOperatorException error)
        {
            await RecordFeedbackAsync(sharedQuota, permit.ProbeId, Classify(error), request.DeliveryId);
            throw;
        }

        if (result.RetryAfter is { } retryAfter)
            await RecordPauseAsync(retryAfter, request.DeliveryId);
        await RecordFeedbackAsync(sharedQuota, permit.ProbeId, result switch
        {
            { MissingRetryAfter: true } => TelegramFeedback.RateLimitedWithoutDelay,
            { RetryAfter: not null } => TelegramFeedback.RateLimited,
            _ => TelegramFeedback.Definitive
        }, request.DeliveryId);
        if (paid && !result.IsSuccess)
            await RefundStarsAsync(request);
        return result;
    }

    private async Task<bool> VerifyProbeAsync(TelegramQuota sharedQuota, Guid probeId, Guid deliveryId, CancellationToken ct)
    {
        try
        {
            var botId = await ReadBotIdentityAsync(new Uri(endpoint, "getMe"), ct);
            if (sharedQuota.BotId == 0 || botId == sharedQuota.BotId)
                return true;
            await RecordFeedbackAsync(sharedQuota, probeId, TelegramFeedback.Inconclusive, deliveryId);
        }
        catch (TestOperatorException error)
        {
            await RecordFeedbackAsync(sharedQuota, probeId, Classify(error), deliveryId);
        }
        catch (PackCallConfigurationException)
        {
            await RecordFeedbackAsync(sharedQuota, probeId, TelegramFeedback.Inconclusive, deliveryId);
        }
        return false;
    }

    private static TelegramFeedback Classify(TestOperatorException error) => error switch
    {
        TestOperatorServiceException or TestOperatorTransportException or TestOperatorTimeoutException =>
            TelegramFeedback.TemporaryFailure,
        _ => TelegramFeedback.Inconclusive
    };

    private async Task RecordFeedbackAsync(TelegramQuota? sharedQuota, Guid? probeId, TelegramFeedback feedback, Guid deliveryId)
    {
        if (sharedQuota is null || probeId is null && feedback == TelegramFeedback.Inconclusive)
            return;
        using var persistDeadline = new CancellationTokenSource(RequestTimeout);
        try
        {
            await sharedQuota.RecordFeedbackAsync(probeId, feedback, persistDeadline.Token);
        }
        catch (Exception error) when (error is SendQuotaStoreException ||
            error is OperationCanceledException && persistDeadline.IsCancellationRequested)
        {
            logger?.LogWarning("TelegramCircuitUpdateFailed: доставка {DeliveryId}", deliveryId);
        }
    }

    private async Task RecordPauseAsync(TimeSpan retryAfter, Guid deliveryId)
    {
        using var persistDeadline = new CancellationTokenSource(RequestTimeout);
        try
        {
            await quota.PauseAsync(retryAfter, persistDeadline.Token);
        }
        catch (Exception error) when (error is SendQuotaStoreException ||
            error is OperationCanceledException && persistDeadline.IsCancellationRequested)
        {
            var reason = error is SendQuotaStoreException storeError ? storeError.Reason : "Timeout";
            logger?.LogWarning("TelegramQuotaPauseFailed: доставка {DeliveryId}, причина {Reason}", deliveryId, reason);
        }
    }

    private async Task RefundStarsAsync(SendRequest request)
    {
        using var persistDeadline = new CancellationTokenSource(RequestTimeout);
        try
        {
            await quota.RefundStarsAsync(request.CampaignId, persistDeadline.Token);
        }
        catch (Exception error) when (error is SendQuotaStoreException ||
            error is OperationCanceledException && persistDeadline.IsCancellationRequested)
        {
            logger?.LogWarning("TelegramStarsRefundFailed: доставка {DeliveryId}", request.DeliveryId);
        }
    }

    /// <summary>Проверяет токен бота вызовом getMe; сбой даёт PackCallConfigurationException.</summary>
    internal static async Task<long> VerifyBotAsync(Uri endpoint, CancellationToken ct)
    {
        try
        {
            return await ReadBotIdentityAsync(endpoint, ct);
        }
        catch (TestOperatorException error)
        {
            throw new PackCallConfigurationException($"TelegramGetMeFailed ({error.Message})");
        }
    }

    private static async Task<long> ReadBotIdentityAsync(Uri endpoint, CancellationToken ct)
    {
        using var transport = new OperatorHttpTransport(useProxy: false);
        return await transport.SendAsync(endpoint, RequestTimeout,
            static () => new StringContent("{}", Encoding.UTF8, "application/json"),
            ReadBotAsync, ct);
    }

    /// <summary>Читает ответ getMe и возвращает идентификатор бота; отказ токена даёт ошибку конфигурации.</summary>
    private static async Task<long> ReadBotAsync(HttpResponseMessage response, CancellationToken deadline, CancellationToken ct)
    {
        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            throw new PackCallConfigurationException(TokenRejected);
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
            && !root.TryGetProperty("result", out _)
            && root.TryGetProperty("error_code", out var error) && error.ValueKind == JsonValueKind.Number
            && error.TryGetInt32(out var errorCode) && errorCode == (int)status)
        {
            if (status != HttpStatusCode.TooManyRequests)
                return SendResult.Failure(status == HttpStatusCode.BadRequest ? "TelegramValidation" : "TelegramRejected");
            TimeSpan? pause = null;
            if (root.TryGetProperty("parameters", out var parameters) && parameters.ValueKind == JsonValueKind.Object
                && parameters.TryGetProperty("retry_after", out var retry) && retry.ValueKind == JsonValueKind.Number
                && retry.TryGetInt64(out var seconds) && seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds)
                pause = TimeSpan.FromSeconds(seconds);
            if (pause is null && response.Headers.RetryAfter is { } header)
                pause = header.Delta ?? header.Date - (timeProvider ?? TimeProvider.System).GetUtcNow();
            if (pause is { } retryAfter && retryAfter > TimeSpan.Zero)
            {
                logger?.LogInformation("TelegramRateLimited: доставка {DeliveryId}, повтор через {RetryAfterSeconds} с",
                    deliveryId, retryAfter.TotalSeconds);
                return SendResult.Reschedule(retryAfter);
            }
            logger?.LogWarning("TelegramRateLimited: доставка {DeliveryId}, срок отсутствует, пауза 60 с", deliveryId);
            return SendResult.Reschedule(TimeSpan.FromSeconds(60), missingRetryAfter: true);
        }

        throw new TestOperatorProtocolException();
    }

    /// <summary>Извлекает объект result из успешного ответа Bot API; иначе возвращает false.</summary>
    private static bool TryReadResult(JsonElement root, out JsonElement result)
    {
        result = default;
        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("ok", out var ok) && ok.ValueKind == JsonValueKind.True
            && !root.TryGetProperty("error_code", out _)
            && root.TryGetProperty("result", out result) && result.ValueKind == JsonValueKind.Object;
    }

    /// <summary>Освобождает HTTP-транспорт.</summary>
    public void Dispose() => _transport.Dispose();
}
