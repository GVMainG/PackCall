using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using PackCall.Core.Hosting;

namespace PackCall.Operators.Telegram.TelegramBot;

/// <summary>Хранит настройки оператора Telegram: фиктивный эндпоинт для test или идентификатор живого чата для prod.</summary>
public sealed class TelegramOperatorSettings
{
    private const string OfficialBaseUrl = "https://api.telegram.org";

    private TelegramOperatorSettings(Uri? endpoint = null, long? liveChatId = null)
    {
        Endpoint = endpoint;
        LiveChatId = liveChatId;
    }

    public Uri? Endpoint { get; }
    public long? LiveChatId { get; }

    /// <summary>
    /// Разбирает настройки Telegram для окружения; недопустимые значения дают PackCallConfigurationException.
    /// </summary>
    public static TelegramOperatorSettings Parse(IConfiguration configuration, PackCallEnvironment environment)
    {
        var rawUrl = configuration["TELEGRAM_API_BASE_URL"]?.Trim();
        if (environment == PackCallEnvironment.Prod)
        {
            if (!string.IsNullOrEmpty(rawUrl)
                && !rawUrl.Equals(OfficialBaseUrl, StringComparison.OrdinalIgnoreCase)
                && !rawUrl.Equals(OfficialBaseUrl + "/", StringComparison.OrdinalIgnoreCase))
                throw new PackCallConfigurationException("TelegramInvalidBaseUrl");

            if (!long.TryParse(configuration["TELEGRAM_TEST_CHAT_ID"], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out var chatId) || chatId == 0)
                throw new PackCallConfigurationException("TelegramInvalidTestChatId");

            return new(liveChatId: chatId);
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
        return new(endpoint.Uri);
    }

    /// <summary>Проверяет живой эндпоинт Telegram вызовом getMe; без живого чата возвращает null.</summary>
    public Task<(Uri Endpoint, long BotId)?> ValidateLiveEndpointAsync(IConfiguration configuration, CancellationToken ct = default) =>
        ValidateLiveEndpointAsync(configuration, TelegramSender.VerifyBotAsync, ct);

    /// <summary>Проверяет токен и эндпоинт Telegram; неверный токен даёт PackCallConfigurationException.</summary>
    internal async Task<(Uri Endpoint, long BotId)?> ValidateLiveEndpointAsync(IConfiguration configuration,
        Func<Uri, CancellationToken, Task<long>> getMe, CancellationToken ct = default)
    {
        if (LiveChatId is null) return null;

        var token = configuration["TELEGRAM_BOT_TOKEN"]?.Trim();
        if (token is null || !Regex.IsMatch(token, @"\A[0-9]+:[a-zA-Z0-9_-]+\z"))
            throw new PackCallConfigurationException("TelegramInvalidBotToken");

        var endpoint = new Uri($"{OfficialBaseUrl}/bot{token}/sendMessage");
        var botId = await getMe(new Uri(endpoint, "getMe"), ct);
        return (endpoint, botId);
    }
}
