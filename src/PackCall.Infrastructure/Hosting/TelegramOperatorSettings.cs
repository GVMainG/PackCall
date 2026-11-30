using Microsoft.Extensions.Configuration;

namespace PackCall.Infrastructure.Hosting;

public sealed class TelegramOperatorSettings
{
    private TelegramOperatorSettings(Uri? endpoint) => Endpoint = endpoint;

    public Uri? Endpoint { get; }

    public static TelegramOperatorSettings Parse(IConfiguration configuration)
    {
        var mode = configuration["TELEGRAM_SEND_MODE"]?.Trim().ToLowerInvariant();
        if (mode is null or "disabled") return new(null);
        if (mode == "live") throw new PackCallConfigurationException("TelegramLiveUnsupported");
        if (mode != "fake") throw new PackCallConfigurationException("TelegramInvalidMode");

        if (!string.IsNullOrEmpty(configuration["TELEGRAM_BOT_TOKEN"]))
            throw new PackCallConfigurationException("TelegramFakeTokenForbidden");

        var rawUrl = configuration["TELEGRAM_API_BASE_URL"]?.Trim();
        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var url)
            || url.Scheme is not ("http" or "https") || string.IsNullOrEmpty(url.Host)
            || url.Query.Length != 0 || url.Fragment.Length != 0
            || url.GetLeftPart(UriPartial.Authority).Contains('@')
            || url.IdnHost.TrimEnd('.').Equals("api.telegram.org", StringComparison.OrdinalIgnoreCase))
            throw new PackCallConfigurationException("TelegramInvalidBaseUrl");

        var endpoint = new UriBuilder(url) { Path = url.AbsolutePath.TrimEnd('/') + "/botpackcall-fake/sendMessage" };
        return new(endpoint.Uri);
    }
}
