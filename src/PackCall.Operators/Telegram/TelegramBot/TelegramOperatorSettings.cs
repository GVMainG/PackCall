using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using PackCall.Core.Hosting;

namespace PackCall.Operators.Telegram.TelegramBot;

/// <summary>Хранит настройки фиктивного или живого маршрута Telegram.</summary>
public sealed class TelegramOperatorSettings
{
    private const string OfficialBaseUrl = "https://api.telegram.org";

    private TelegramOperatorSettings(bool paid, int messagesPerSecond, TimeSpan[] circuitIntervals,
        Uri? endpoint = null, string tokenSetting = "TELEGRAM_BOT_TOKEN")
    {
        Paid = paid;
        MessagesPerSecond = messagesPerSecond;
        CircuitIntervals = circuitIntervals;
        Endpoint = endpoint;
        TokenSetting = tokenSetting;
    }

    public Uri? Endpoint { get; }
    internal string TokenSetting { get; }
    public bool Paid { get; }
    public int MessagesPerSecond { get; }
    internal TimeSpan[] CircuitIntervals { get; }

    /// <summary>
    /// Разбирает настройки Telegram для окружения; недопустимые значения дают PackCallConfigurationException.
    /// </summary>
    public static TelegramOperatorSettings Parse(IConfiguration configuration, PackCallEnvironment environment,
        bool liveTest = false)
    {
        var paid = configuration["TELEGRAM_BROADCAST_MODE"]?.Trim() switch
        {
            null or "" or "free" => false,
            "paid" => true,
            _ => throw new PackCallConfigurationException("TelegramInvalidBroadcastMode")
        };
        var maximumRate = paid ? 1000 : 30;
        var speed = configuration["TELEGRAM_MESSAGES_PER_SECOND"];
        var messagesPerSecond = maximumRate;
        if (!string.IsNullOrWhiteSpace(speed) &&
            (!int.TryParse(speed, NumberStyles.Integer, CultureInfo.InvariantCulture, out messagesPerSecond)
             || messagesPerSecond < 1 || messagesPerSecond > maximumRate))
            throw new PackCallConfigurationException("TelegramInvalidMessagesPerSecond");
        var circuitIntervals = ParseCircuitIntervals(configuration["TELEGRAM_CIRCUIT_INTERVALS_SECONDS"]);

        var rawUrl = configuration["TELEGRAM_API_BASE_URL"]?.Trim();
        if (environment == PackCallEnvironment.Prod || liveTest)
        {
            if (liveTest && !string.IsNullOrEmpty(configuration["TELEGRAM_BOT_TOKEN"]))
                throw new PackCallConfigurationException("TelegramFakeTokenForbidden");
            if (environment == PackCallEnvironment.Prod
                && !string.IsNullOrEmpty(configuration["TELEGRAM_TEST_BOT_TOKEN"]))
                throw new PackCallConfigurationException("TelegramTestTokenForbidden");
            if (!liveTest && !string.IsNullOrEmpty(rawUrl)
                && !rawUrl.Equals(OfficialBaseUrl, StringComparison.OrdinalIgnoreCase)
                && !rawUrl.Equals(OfficialBaseUrl + "/", StringComparison.OrdinalIgnoreCase))
                throw new PackCallConfigurationException("TelegramInvalidBaseUrl");

            if (configuration["TELEGRAM_TEST_CHAT_ID"] is not null)
                throw new PackCallConfigurationException("TelegramTestChatIdRemoved");

            return new(paid, messagesPerSecond, circuitIntervals,
                tokenSetting: liveTest ? "TELEGRAM_TEST_BOT_TOKEN" : "TELEGRAM_BOT_TOKEN");
        }

        // test: только поддельный Bot API; реальный токен и внешний адрес запрещены.
        if (!string.IsNullOrEmpty(configuration["TELEGRAM_BOT_TOKEN"]))
            throw new PackCallConfigurationException("TelegramFakeTokenForbidden");

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https") || string.IsNullOrEmpty(url.Host)
            || url.Query.Length != 0 || url.Fragment.Length != 0
            || url.GetLeftPart(UriPartial.Authority).Contains('@')
            || url.IdnHost.TrimEnd('.').Equals("api.telegram.org", StringComparison.OrdinalIgnoreCase))
            throw new PackCallConfigurationException("TelegramInvalidBaseUrl");

        var endpoint = new UriBuilder(url) { Path = url.AbsolutePath.TrimEnd('/') + "/botpackcall-fake/sendMessage" };
        return new(paid, messagesPerSecond, circuitIntervals, endpoint.Uri);
    }

    private static TimeSpan[] ParseCircuitIntervals(string? setting)
    {
        if (string.IsNullOrWhiteSpace(setting))
            return TelegramQuota.DefaultCircuitIntervals;

        var values = setting.Split(',', StringSplitOptions.TrimEntries);
        var intervals = new TimeSpan[values.Length];
        for (var index = 0; index < values.Length; index++)
        {
            if (!int.TryParse(values[index], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds) || seconds <= 0)
                throw new PackCallConfigurationException("TelegramInvalidCircuitIntervals");
            intervals[index] = TimeSpan.FromSeconds(seconds);
        }
        return intervals;
    }

    /// <summary>Проверяет живой эндпоинт Telegram вызовом getMe; для фиктивного маршрута возвращает null.</summary>
    public Task<(Uri Endpoint, long BotId)?> ValidateLiveEndpointAsync(IConfiguration configuration, CancellationToken ct = default) =>
        ValidateLiveEndpointAsync(configuration, TelegramSender.VerifyBotAsync, ct);

    /// <summary>Проверяет токен и эндпоинт Telegram; неверный токен даёт PackCallConfigurationException.</summary>
    internal async Task<(Uri Endpoint, long BotId)?> ValidateLiveEndpointAsync(IConfiguration configuration,
        Func<Uri, CancellationToken, Task<long>> getMe, CancellationToken ct = default)
    {
        if (Endpoint is not null) return null;
        var endpoint = GetLiveEndpoint(configuration, TokenSetting);
        var botId = await getMe(new Uri(endpoint, "getMe"), ct);
        return (endpoint, botId);
    }

    internal static Uri GetLiveEndpoint(IConfiguration configuration, string tokenSetting = "TELEGRAM_BOT_TOKEN")
    {
        var token = configuration[tokenSetting]?.Trim();
        if (token is null || !Regex.IsMatch(token, @"\A[0-9]+:[a-zA-Z0-9_-]+\z"))
            throw new PackCallConfigurationException("TelegramInvalidBotToken");

        return new Uri($"{OfficialBaseUrl}/bot{token}/sendMessage");
    }
}
