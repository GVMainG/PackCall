using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators.Email.UnisenderGo;

/// <summary>
/// Описывает и регистрирует оператор email/UnisenderGo: локальный эмулятор в test и официальный HTTPS API в prod.
/// Канальный ключ email остаётся у тестовых моков: пара регистрируется только под собственным ключом.
/// Исключён из состава поставки (#142): реализация сохранена, но каталог и Worker маршрут не обнаруживают.
/// </summary>
[ExcludeFromDelivery]
public sealed class UnisenderGoModule : IOperatorModule
{
    private (UnisenderGoSettings Settings, bool Test)? _snapshot;

    public OperatorKey Key => UnisenderGoSettings.PairKey;

    public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test, PackCallEnvironment.Prod];

    /// <inheritdoc/>
    public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment)
    {
        _snapshot = null;
        if (!OperatorConfiguration.EnabledFlag(configuration, Key))
            return OperatorRouteDescription.Disabled;
        // Маршрут описывается без секрета: ключ читает только Worker при регистрации.
        var settings = UnisenderGoSettings.Parse(configuration, environment);
        _snapshot = (settings, environment == PackCallEnvironment.Test);
        return new OperatorRouteDescription(true, null);
    }

    /// <inheritdoc/>
    public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
    {
        var (settings, test) = _snapshot
            ?? throw new InvalidOperationException("Operator route must be described before Worker registration.");
        var apiKey = test ? UnisenderGoSettings.TestApiKey : ProdApiKey(configuration);
        services.AddKeyedSingleton<IMessageSender>(Key, (provider, _) =>
            new UnisenderGoSender(settings.Endpoint, apiKey, settings.Subject, settings.FromEmail,
                provider.GetService<ILogger<UnisenderGoSender>>(), settings.Timeout));
        // Сетевой подготовки нет: пара готова сразу после регистрации.
        services.AddKeyedSingleton<IOperatorReadiness>(Key, ReadyOperatorReadiness.Instance);
        return Task.CompletedTask;
    }

    /// <summary>Читает ключ API только в Worker; отсутствие ключа даёт безопасный код ошибки без значения.</summary>
    internal static string ProdApiKey(IConfiguration configuration)
    {
        var apiKey = configuration["UNISENDER_GO_API_KEY"]?.Trim();
        if (string.IsNullOrEmpty(apiKey))
            throw new PackCallConfigurationException("UnisenderGoInvalidApiKey");
        return apiKey;
    }
}
