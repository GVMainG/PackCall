using System.Globalization;
using System.Net.Mail;
using Microsoft.Extensions.Configuration;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators.Email.UnisenderGo;

/// <summary>Хранит настройки оператора Unisender Go: эндпоинт отправки, тему, адрес отправителя и таймаут запроса.</summary>
public sealed class UnisenderGoSettings
{
    internal const string OfficialEndpoint = "https://goapi.unisender.ru/ru/transactional/api/v1/email/send.json";
    // Фиксированный тестовый ключ: эмулятор принимает только его, реальный ключ в test запрещён.
    internal const string TestApiKey = "0";
    private const string SendPath = "/ru/transactional/api/v1/email/send.json";
    private const string OfficialHost = "goapi.unisender.ru";
    private const string DefaultTestSubject = "PackCall test";
    private const string DefaultTestFromEmail = "noreply@packcall.test";

    internal static readonly OperatorKey PairKey = new(ContactChannel.Email, "UnisenderGo");

    private UnisenderGoSettings(Uri endpoint, string subject, string fromEmail, TimeSpan timeout)
    {
        Endpoint = endpoint;
        Subject = subject;
        FromEmail = fromEmail;
        Timeout = timeout;
    }

    public Uri Endpoint { get; }
    public string Subject { get; }
    public string FromEmail { get; }
    public TimeSpan Timeout { get; }

    /// <summary>
    /// Разбирает canonical-настройки Unisender Go для окружения; недопустимые значения дают PackCallConfigurationException.
    /// Ключ API здесь не читается: в test его наличие запрещено, в prod ключ читает только Worker.
    /// </summary>
    public static UnisenderGoSettings Parse(IConfiguration configuration, PackCallEnvironment environment)
    {
        var urlValue = OperatorConfiguration.GetValue(configuration, PairKey, "Url");
        var rawUrl = urlValue.Value?.Trim();
        Uri endpoint;
        if (environment == PackCallEnvironment.Prod)
        {
            // prod: разрешён только официальный endpoint; транспорт ходит напрямую в HTTPS API.
            if (!string.IsNullOrEmpty(rawUrl)
                && !rawUrl.Equals(OfficialEndpoint, StringComparison.OrdinalIgnoreCase)
                && !rawUrl.Equals(OfficialEndpoint + "/", StringComparison.OrdinalIgnoreCase))
                throw new PackCallConfigurationException("UnisenderGoInvalidUrl");
            endpoint = new Uri(OfficialEndpoint);
        }
        else
        {
            // test: только локальный эмулятор; реальный ключ и официальный хост запрещены.
            if (!string.IsNullOrEmpty(configuration["UNISENDER_GO_API_KEY"]))
                throw new PackCallConfigurationException("UnisenderGoFakeKeyForbidden");
            if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var url)
                || url.Scheme is not ("http" or "https") || string.IsNullOrEmpty(url.Host)
                || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0
                || url.AbsolutePath != "/"
                || url.IdnHost.TrimEnd('.').Equals(OfficialHost, StringComparison.OrdinalIgnoreCase))
                throw Invalid(urlValue.Key);
            endpoint = new UriBuilder(url) { Path = SendPath }.Uri;
        }

        var subjectValue = OperatorConfiguration.GetValue(configuration, PairKey, "Subject");
        var subject = subjectValue.Value?.Trim();
        if (string.IsNullOrEmpty(subject))
        {
            if (environment == PackCallEnvironment.Prod) throw Invalid(subjectValue.Key);
            subject = DefaultTestSubject;
        }

        var fromValue = OperatorConfiguration.GetValue(configuration, PairKey, "FromEmail");
        var fromEmail = fromValue.Value?.Trim();
        if (string.IsNullOrEmpty(fromEmail))
        {
            if (environment == PackCallEnvironment.Prod) throw Invalid(fromValue.Key);
            fromEmail = DefaultTestFromEmail;
        }
        else if (!MailAddress.TryCreate(fromEmail, out var address) || address.Address != fromEmail)
            throw Invalid(fromValue.Key);

        var timeoutValue = OperatorConfiguration.GetValue(configuration, PairKey, "TimeoutSeconds");
        var seconds = 5d;
        if (timeoutValue.Value is not null && (!double.TryParse(timeoutValue.Value, NumberStyles.Float,
                CultureInfo.InvariantCulture, out seconds)
            || !double.IsFinite(seconds) || seconds <= 0 || seconds > 30)) throw Invalid(timeoutValue.Key);
        // CancelAfter использует целые миллисекунды; округляем вверх, чтобы положительный таймаут не стал нулевым.
        var timeout = TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(seconds * 1000)));
        return new(endpoint, subject, fromEmail, timeout);
    }

    /// <summary>Создаёт исключение некорректного ключа конфигурации без раскрытия значения.</summary>
    private static PackCallConfigurationException Invalid(string key) => new($"{key}: invalid or missing configuration.");
}
