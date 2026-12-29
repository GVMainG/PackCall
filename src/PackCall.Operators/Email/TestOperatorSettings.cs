using System.Globalization;
using Microsoft.Extensions.Configuration;
using PackCall.Core.Diagnostics;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators.Email;

/// <summary>Перечисляет режимы тестового отправителя: внутрипроцессный и по HTTP.</summary>
public enum TestSenderMode { Inprocess, Http }

/// <summary>Хранит настройки тестового email-оператора: режим, симуляцию ошибок, URL и таймаут.</summary>
public sealed record TestOperatorSettings(TestSenderMode Mode, bool SimulateErrors, Uri? OperatorUrl = null, TimeSpan? Timeout = null)
{
    /// <summary>Разбирает режим тестового отправителя; prod и некорректный режим дают PackCallConfigurationException.</summary>
    public static TestOperatorSettings Parse(IConfiguration configuration, PackCallEnvironment environment)
    {
        if (environment == PackCallEnvironment.Prod)
            throw new PackCallConfigurationException("PACKCALL_ENVIRONMENT=prod is not supported");
        var mode = configuration["TEST_SENDER_MODE"]?.Trim().ToLowerInvariant() switch
        {
            "inprocess" => TestSenderMode.Inprocess,
            "http" => TestSenderMode.Http,
            _ => throw Invalid("TEST_SENDER_MODE")
        };
        return ParseLegacy(configuration, mode);
    }

    /// <summary>Читает переходный режим TEST_SENDER_MODE или null; в prod он запрещён.</summary>
    /// <remarks>Переходные TEST_* читает только адаптер Email; опечатка режима останавливает запуск.</remarks>
    internal static string? LegacySenderMode(IConfiguration configuration, PackCallEnvironment environment)
    {
        if (environment == PackCallEnvironment.Prod && configuration["TEST_SENDER_MODE"] is not null)
            throw new PackCallConfigurationException(
                "TEST_SENDER_MODE: invalid or missing configuration. Test operators email/EmailMockAgnostic " +
                "and email/EmailMockAgnosticHttp are not supported in prod.");
        var raw = configuration["TEST_SENDER_MODE"];
        if (raw is null) return null;
        return raw.Trim().ToLowerInvariant() switch
        {
            "inprocess" => "inprocess",
            "http" => "http",
            _ => throw Invalid("TEST_SENDER_MODE")
        };
    }

    /// <summary>
    /// Разбирает настройки по ключу пары и режиму; некорректные значения дают PackCallConfigurationException.
    /// </summary>
    internal static TestOperatorSettings Parse(IConfiguration configuration, OperatorKey key, TestSenderMode mode)
    {
        var simulateValue = OperatorConfiguration.GetValue(configuration, key, "SimulateErrors", "TEST_SIMULATE_ERRORS");
        var simulate = false;
        if (simulateValue.Value is not null && !bool.TryParse(simulateValue.Value.Trim(), out simulate))
            throw Invalid(simulateValue.Key);
        Uri? url = null;
        var seconds = 5d;
        if (mode == TestSenderMode.Http)
        {
            var urlValue = OperatorConfiguration.GetValue(configuration, key, "Url", "TEST_OPERATOR_URL");
            if (!Uri.TryCreate(urlValue.Value, UriKind.Absolute, out url)
                || (url.Scheme != "http" && url.Scheme != "https") || string.IsNullOrEmpty(url.Host)
                || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 || url.AbsolutePath != "/")
                throw Invalid(urlValue.Key);
            var timeoutValue = OperatorConfiguration.GetValue(configuration, key, "TimeoutSeconds",
                "TEST_OPERATOR_TIMEOUT_SECONDS");
            if (timeoutValue.Value is not null && (!double.TryParse(timeoutValue.Value, NumberStyles.Float,
                    CultureInfo.InvariantCulture, out seconds)
                || !double.IsFinite(seconds) || seconds <= 0 || seconds > 30)) throw Invalid(timeoutValue.Key);
        }
        return new(mode, simulate, url, // CancelAfter использует целые миллисекунды. Округляем вверх, чтобы положительный тайм-аут не стал нулевым.
            TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(seconds * 1000))));
    }

    /// <summary>Разбирает настройки из переходных ключей TEST_* для заданного режима.</summary>
    private static TestOperatorSettings ParseLegacy(IConfiguration configuration, TestSenderMode mode)
    {
        var rawBool = configuration["TEST_SIMULATE_ERRORS"];
        var simulate = false;
        if (rawBool is not null && !bool.TryParse(rawBool.Trim(), out simulate)) throw Invalid("TEST_SIMULATE_ERRORS");
        Uri? url = null;
        var seconds = 5d;
        if (mode == TestSenderMode.Http)
        {
            if (!Uri.TryCreate(configuration["TEST_OPERATOR_URL"], UriKind.Absolute, out url)
                || (url.Scheme != "http" && url.Scheme != "https") || string.IsNullOrEmpty(url.Host)
                || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 || url.AbsolutePath != "/")
                throw Invalid("TEST_OPERATOR_URL");
            var timeout = configuration["TEST_OPERATOR_TIMEOUT_SECONDS"];
            if (timeout is not null && (!double.TryParse(timeout, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
                || !double.IsFinite(seconds) || seconds <= 0 || seconds > 30)) throw Invalid("TEST_OPERATOR_TIMEOUT_SECONDS");
        }
        return new(mode, simulate, url, TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(seconds * 1000))));
    }

    /// <summary>Строит профиль измерений из режима, таймаута и симуляции ошибок.</summary>
    internal OperatorMeasurementProfile ToMeasurementProfile() =>
        new(Mode == TestSenderMode.Http ? "http" : "inprocess",
            Timeout is { } timeout && timeout > TimeSpan.Zero ? timeout : TimeSpan.FromSeconds(5), SimulateErrors);

    /// <summary>Создаёт исключение некорректного ключа конфигурации.</summary>
    private static PackCallConfigurationException Invalid(string key) => new($"{key}: invalid or missing configuration.");
}
