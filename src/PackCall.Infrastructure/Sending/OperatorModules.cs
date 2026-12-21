using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Core.Channels;
using PackCall.Core.Diagnostics;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Infrastructure.Sending;

// Включённые пары операторов; Api читает настроенные маршруты без создания отправителей.
public sealed class ConfiguredOperators(IReadOnlyList<OperatorKey> keys)
{
    public IReadOnlyList<OperatorKey> Keys { get; } = keys;
}

public static class OperatorModules
{
    public static Task<IServiceCollection> AddOperatorModules(this IServiceCollection services,
        IConfiguration configuration, OperatorHostRole role, CancellationToken ct = default) =>
        services.AddOperatorModules(configuration, PackCallConfiguration.ParseEnvironment(configuration), role, ct);

    public static Task<IServiceCollection> AddOperatorModules(this IServiceCollection services,
        IConfiguration configuration, OperatorHostRole role, IReadOnlyList<IOperatorModule> modules, CancellationToken ct = default)
        => services.AddOperatorModules(configuration, PackCallConfiguration.ParseEnvironment(configuration), role, modules, ct);

    public static Task<IServiceCollection> AddOperatorModules(this IServiceCollection services,
        IConfiguration configuration, PackCallEnvironment environment, OperatorHostRole role, CancellationToken ct = default) =>
        services.AddOperatorModules(configuration, environment, role, Discover(), ct);

    // Явный список — для тестов: порядок обхода не влияет ни на разрешение, ни на текст ошибки.
    public static async Task<IServiceCollection> AddOperatorModules(this IServiceCollection services,
        IConfiguration configuration, PackCallEnvironment environment, OperatorHostRole role,
        IReadOnlyList<IOperatorModule> modules, CancellationToken ct = default)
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
            // Лимиты столбцов channel varchar(32)/operator varchar(64) в AppDbContext; PostgreSQL считает код-пойнты.
            if (module.Key.Channel.EnumerateRunes().Count() > 32)
                throw new PackCallConfigurationException(
                    $"Channel '{module.Key.Channel}' exceeds 32 characters for operator module {module.Key}.");
            if (module.Key.Name.EnumerateRunes().Count() > 64)
                throw new PackCallConfigurationException(
                    $"Operator name '{module.Key.Name}' exceeds 64 characters for operator module {module.Key}.");
            if (!channels.Contains(module.Key.Channel))
                throw new PackCallConfigurationException($"Unknown channel '{module.Key.Channel}' for operator module {module.Key}.");
            if (!keys.Add(module.Key))
                throw new PackCallConfigurationException($"Duplicate operator module key {module.Key}.");
        }
        services.TryAddSingleton<IChannelOperatorAvailability, KeyedChannelOperatorAvailability>();
        var enabled = new List<OperatorKey>();
        var profiles = new List<OperatorMeasurementProfile>();
        foreach (var module in ordered)
        {
            if (!module.IsEnabled(configuration)) continue;
            if (!module.SupportedEnvironments.Contains(environment))
                throw new PackCallConfigurationException(
                    $"Operator module {module.Key} is not supported in PACKCALL_ENVIRONMENT={PackCallConfiguration.Name(environment)}.");
            await module.RegisterAsync(services, configuration, environment, role, ct);
            enabled.Add(module.Key);
            if (module.MeasurementProfile(configuration) is { } profile)
                profiles.Add(profile);
        }
        // Известные пары — все обнаруженные модули; включённые — прошедшие IsEnabled.
        foreach (var module in ordered)
            services.AddOperatorRoute(module.Key, enabled.Contains(module.Key));
        services.AddSingleton(new ConfiguredOperators(enabled));
        services.AddSingleton(profiles.FirstOrDefault(profile => profile.Mode == "http")
            ?? profiles.FirstOrDefault() ?? OperatorMeasurementProfile.Default);
        return services;
    }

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

    private static IReadOnlyList<IOperatorModule> Discover() =>
        typeof(OperatorModules).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && !type.IsInterface && typeof(IOperatorModule).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) is not null)
            .Select(type => (IOperatorModule)Activator.CreateInstance(type)!).ToArray();
}
