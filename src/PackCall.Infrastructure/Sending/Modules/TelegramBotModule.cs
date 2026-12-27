using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Infrastructure.Sending.Modules;

public sealed class TelegramBotModule : IOperatorModule
{
    private const string EnabledKey = "Operators:telegram-bot:Enabled";

    public OperatorKey Key => new(ContactChannel.Telegram, "telegram-bot");

    // Legacy-предикат повторяет Parse: null/disabled выключают, любое иное значение (в т.ч. неверное) доходит до валидации.
    public bool IsEnabled(IConfiguration configuration) => OperatorModules.EnabledFlag(configuration, EnabledKey,
        configuration["TELEGRAM_SEND_MODE"]?.Trim().ToLowerInvariant() is not (null or "disabled"));

    public async Task RegisterAsync(IServiceCollection services, IConfiguration configuration, OperatorHostRole role, CancellationToken ct)
    {
        var settings = TelegramOperatorSettings.Parse(configuration);
        if (settings.Endpoint is null && settings.LiveChatId is null)
            throw new PackCallConfigurationException($"Operator module {Key} is enabled but Telegram is disabled.");
        // Токен через getMe проверяет только Worker; в Api live остаётся availability-маркером.
        var liveBot = role == OperatorHostRole.Worker ? await settings.ValidateLiveEndpointAsync(configuration, ct) : null;
        services.AddTelegramOperator(settings, liveBot);
        services.AddKeyedTelegramSender(Key, settings, liveBot);
    }
}
