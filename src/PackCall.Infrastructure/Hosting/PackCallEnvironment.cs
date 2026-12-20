using Microsoft.Extensions.Configuration;

namespace PackCall.Infrastructure.Hosting;

/// <summary>Единственный источник режима отправки: test — только эмуляторы, prod — реальный транспорт.</summary>
public static class PackCallEnvironment
{
    public const string Test = "test";
    public const string Prod = "prod";

    public static string Parse(IConfiguration configuration)
    {
        if (configuration["TELEGRAM_SEND_MODE"] is not null)
            throw new PackCallConfigurationException(
                "TELEGRAM_SEND_MODE: invalid or missing configuration. This switch is removed; " +
                "set PACKCALL_ENVIRONMENT=test|prod and Operators:telegram-bot:Enabled=true|false.");
        var environment = configuration["PACKCALL_ENVIRONMENT"]?.Trim().ToLowerInvariant();
        if (environment is not (Test or Prod))
            throw new PackCallConfigurationException(
                "PACKCALL_ENVIRONMENT: invalid or missing configuration. Allowed values: test, prod.");
        return environment;
    }
}
