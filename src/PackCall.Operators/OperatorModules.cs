using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Core.Channels;
using PackCall.Core.Diagnostics;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators;

// Включённые пары операторов; публикуются после успешного описания маршрутов.
public sealed class ConfiguredOperators(IReadOnlyList<OperatorKey> keys)
{
    public IReadOnlyList<OperatorKey> Keys { get; } = keys;
}

public static class OperatorModules
{
    // API строит только каталог известных и включённых маршрутов, без регистрации отправителей.
    public static IServiceCollection AddOperatorCatalog(this IServiceCollection services,
        IConfiguration configuration, PackCallEnvironment environment) =>
        services.AddOperatorCatalog(configuration, environment, Discover());

    // Явный список — для тестов: порядок обхода не влияет ни на разрешение, ни на текст ошибки.
    public static IServiceCollection AddOperatorCatalog(this IServiceCollection services,
        IConfiguration configuration, PackCallEnvironment environment, IReadOnlyList<IOperatorModule> modules)
    {
        Publish(services, DescribeAll(configuration, environment, modules));
        return services;
    }

    public static Task<IServiceCollection> AddWorkerOperatorsAsync(this IServiceCollection services,
        IConfiguration configuration, PackCallEnvironment environment, CancellationToken ct = default) =>
        services.AddWorkerOperatorsAsync(configuration, environment, Discover(), ct);

    public static async Task<IServiceCollection> AddWorkerOperatorsAsync(this IServiceCollection services,
        IConfiguration configuration, PackCallEnvironment environment,
        IReadOnlyList<IOperatorModule> modules, CancellationToken ct = default)
    {
        var described = DescribeAll(configuration, environment, modules);
        foreach (var (module, route) in described)
            if (route.Enabled)
                await module.RegisterWorkerAsync(services, configuration, ct);
        // Только после успешной регистрации зависимостей Worker публикует маршруты и профиль.
        Publish(services, described);
        return services;
    }

    private static (IOperatorModule Module, OperatorRouteDescription Route)[] DescribeAll(
        IConfiguration configuration, PackCallEnvironment environment, IReadOnlyList<IOperatorModule> modules)
    {
        if (environment == PackCallEnvironment.Prod && configuration["TEST_SENDER_MODE"] is not null)
            throw new PackCallConfigurationException(
                "TEST_SENDER_MODE: invalid or missing configuration. Test operators email/EmailMockAgnostic " +
                "and email/EmailMockAgnosticHttp are not supported in prod.");
        // Явная опечатка режима отличается от отсутствия переменной и останавливает запуск до регистрации.
        if (environment == PackCallEnvironment.Test && configuration["TEST_SENDER_MODE"] is { } senderMode
            && senderMode.Trim().ToLowerInvariant() is not ("inprocess" or "http"))
            throw new PackCallConfigurationException("TEST_SENDER_MODE: invalid or missing configuration.");
        var ordered = modules.OrderBy(module => module.Key.Channel, StringComparer.Ordinal)
            .ThenBy(module => module.Key.Name, StringComparer.Ordinal).ToArray();
        var channels = ChannelRegistry.Names.ToHashSet(StringComparer.Ordinal);
        var keys = new HashSet<OperatorKey>();
        foreach (var module in ordered)
        {
            var key = module.Key;
            var channel = key.Channel ?? "";
            var name = key.Name ?? "";
            // Лимиты столбцов channel varchar(32)/operator varchar(64) в AppDbContext; PostgreSQL считает код-поинты.
            if (channel.EnumerateRunes().Count() > 32)
                throw new PackCallConfigurationException(
                    $"Channel '{channel}' exceeds 32 characters for operator module {key}.");
            if (name.EnumerateRunes().Count() > 64)
                throw new PackCallConfigurationException(
                    $"Operator name '{name}' exceeds 64 characters for operator module {key}.");
            if (InvalidStoredName(channel))
                throw new PackCallConfigurationException($"Invalid channel name '{channel}' for operator module {key}.");
            if (InvalidStoredName(name))
                throw new PackCallConfigurationException($"Invalid operator name '{name}' for operator module {key}.");
            if (!channels.Contains(channel))
                throw new PackCallConfigurationException($"Unknown channel '{channel}' for operator module {key}.");
            if (!keys.Add(key))
                throw new PackCallConfigurationException($"Duplicate operator module key {key}.");
        }
        var described = new List<(IOperatorModule, OperatorRouteDescription)>(ordered.Length);
        foreach (var module in ordered)
        {
            var route = module.DescribeRoute(configuration, environment);
            if (route.Enabled && !module.SupportedEnvironments.Contains(environment))
                throw new PackCallConfigurationException(
                    $"Operator module {module.Key} is not supported in PACKCALL_ENVIRONMENT={environment.ToString().ToLowerInvariant()}.");
            described.Add((module, route));
        }
        return [.. described];
    }

    private static void Publish(IServiceCollection services,
        IReadOnlyList<(IOperatorModule Module, OperatorRouteDescription Route)> described)
    {
        services.TryAddSingleton<IChannelOperatorAvailability, KeyedChannelOperatorAvailability>();
        // Известные пары — все обнаруженные модули; включённые — те, у кого DescribeRoute вернул Enabled.
        foreach (var (module, route) in described)
            services.AddOperatorRoute(module.Key, route.Enabled);
        var enabled = described.Where(entry => entry.Route.Enabled).Select(entry => entry.Module.Key).ToList();
        var profiles = described.Where(entry => entry.Route.Enabled)
            .Select(entry => entry.Route.MeasurementProfile).OfType<OperatorMeasurementProfile>().ToList();
        services.AddSingleton(new ConfiguredOperators(enabled));
        services.AddSingleton(profiles.FirstOrDefault(profile => profile.Mode == "http")
            ?? profiles.FirstOrDefault() ?? OperatorMeasurementProfile.Default);
    }

    private static bool InvalidStoredName(string value) =>
        value.Length == 0 || value.EnumerateRunes().Any(rune => rune.Value == 0 || Rune.IsWhiteSpace(rune));

    internal static bool EnabledFlag(IConfiguration configuration, string key, bool legacy)
    {
        var raw = configuration[key];
        if (raw is null) return legacy;
        if (!bool.TryParse(raw.Trim(), out var value))
            throw new PackCallConfigurationException($"{key}: invalid or missing configuration.");
        return value;
    }

    internal static string LegacySenderMode(IConfiguration configuration) =>
        configuration["TEST_SENDER_MODE"]?.Trim().ToLowerInvariant() ?? "";

    internal static IReadOnlyList<IOperatorModule> Discover() =>
        typeof(OperatorModules).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && !type.IsInterface && typeof(IOperatorModule).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) is not null)
            .Select(type => (IOperatorModule)Activator.CreateInstance(type)!).ToArray();
}
