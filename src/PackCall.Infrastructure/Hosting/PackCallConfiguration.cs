using Microsoft.Extensions.Configuration;
using PackCall.Core.Hosting;

namespace PackCall.Infrastructure.Hosting;

/// <summary>Единственный разбор окружения и связанных ключей конфигурации вне Core.</summary>
public static class PackCallConfiguration
{
    /// <summary>
    /// Разбирает окружение из PACKCALL_ENVIRONMENT; некорректное значение даёт PackCallConfigurationException.
    /// </summary>
    public static PackCallEnvironment ParseEnvironment(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration["TELEGRAM_SEND_MODE"] is not null)
            throw new PackCallConfigurationException(
                "TELEGRAM_SEND_MODE: invalid or missing configuration. This switch is removed; " +
                "set PACKCALL_ENVIRONMENT=test|prod and Operators:telegram-bot:Enabled=true|false.");
        if (!TryParse(configuration["PACKCALL_ENVIRONMENT"], out var environment))
            throw new PackCallConfigurationException(
                "PACKCALL_ENVIRONMENT: invalid or missing configuration. Allowed values: test, prod.");
        return environment;
    }

    /// <summary>Разбирает строку test или prod в окружение; иначе возвращает false.</summary>
    public static bool TryParse(string? value, out PackCallEnvironment environment)
    {
        switch (value?.Trim().ToLowerInvariant())
        {
            case "test":
                environment = PackCallEnvironment.Test;
                return true;
            case "prod":
                environment = PackCallEnvironment.Prod;
                return true;
            default:
                environment = default;
                return false;
        }
    }

    /// <summary>Возвращает имя окружения test или prod; неизвестное значение даёт ArgumentOutOfRangeException.</summary>
    public static string Name(PackCallEnvironment environment) => environment switch
    {
        PackCallEnvironment.Test => "test",
        PackCallEnvironment.Prod => "prod",
        _ => throw new ArgumentOutOfRangeException(nameof(environment), environment, null)
    };
}
