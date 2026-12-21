using System.Globalization;
using Microsoft.Extensions.Configuration;
using PackCall.Core.Diagnostics;
using PackCall.Core.Hosting;

namespace PackCall.Infrastructure.Hosting;

public enum TestSenderMode { Inprocess, Http }

public sealed record TestOperatorSettings(TestSenderMode Mode, bool SimulateErrors, Uri? OperatorUrl = null, TimeSpan? Timeout = null)
{
    public static TestOperatorSettings Parse(IConfiguration configuration)
    {
        var environment = PackCallConfiguration.ParseEnvironment(configuration);
        if (environment == PackCallEnvironment.Prod)
            throw new PackCallConfigurationException("PACKCALL_ENVIRONMENT=prod is not supported");
        var mode = configuration["TEST_SENDER_MODE"]?.Trim().ToLowerInvariant() switch
        {
            "inprocess" => TestSenderMode.Inprocess,
            "http" => TestSenderMode.Http,
            _ => throw Invalid("TEST_SENDER_MODE")
        };
        return Parse(configuration, mode);
    }

    internal static TestOperatorSettings Parse(IConfiguration configuration, TestSenderMode mode,
        IConfigurationSection? section = null)
    {
        var rawBool = section?["SimulateErrors"] ?? configuration["TEST_SIMULATE_ERRORS"];
        var simulate = false;
        if (rawBool is not null && !bool.TryParse(rawBool.Trim(), out simulate)) throw Invalid("TEST_SIMULATE_ERRORS");
        Uri? url = null;
        var seconds = 5d;
        if (mode == TestSenderMode.Http)
        {
            if (!Uri.TryCreate(section?["Url"] ?? configuration["TEST_OPERATOR_URL"], UriKind.Absolute, out url)
                || (url.Scheme != "http" && url.Scheme != "https") || string.IsNullOrEmpty(url.Host)
                || url.UserInfo.Length != 0 || url.Query.Length != 0 || url.Fragment.Length != 0 || url.AbsolutePath != "/")
                throw Invalid("TEST_OPERATOR_URL");
            var timeout = section?["TimeoutSeconds"] ?? configuration["TEST_OPERATOR_TIMEOUT_SECONDS"];
            if (timeout is not null && (!double.TryParse(timeout, NumberStyles.Float, CultureInfo.InvariantCulture, out seconds)
                || !double.IsFinite(seconds) || seconds <= 0 || seconds > 30)) throw Invalid("TEST_OPERATOR_TIMEOUT_SECONDS");
        }
        return new(mode, simulate, url, // CancelAfter использует целые миллисекунды. Округляем вверх, чтобы положительный тайм-аут не стал нулевым.
            TimeSpan.FromMilliseconds(Math.Max(1, Math.Ceiling(seconds * 1000))));
    }

    internal OperatorMeasurementProfile ToMeasurementProfile() =>
        new(Mode == TestSenderMode.Http ? "http" : "inprocess",
            Timeout is { } timeout && timeout > TimeSpan.Zero ? timeout : TimeSpan.FromSeconds(5), SimulateErrors);

    private static PackCallConfigurationException Invalid(string key) => new($"{key}: invalid or missing configuration.");
}
