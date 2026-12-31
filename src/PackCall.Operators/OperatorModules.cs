using System.Text;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Core.Channels;
using PackCall.Core.Diagnostics;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators;

/// <summary>Содержит ключи включённых пар операторов, опубликованные после описания маршрутов.</summary>
public sealed class ConfiguredOperators(IReadOnlyList<OperatorKey> keys)
{
    public IReadOnlyList<OperatorKey> Keys { get; } = keys;
}

/// <summary>
/// Обнаруживает модули операторов, проверяет их конфигурацию и регистрирует маршруты и зависимости воркера в DI.
/// </summary>
public static class OperatorModules
{
    /// <summary>Строит каталог известных и включённых маршрутов для API без регистрации отправителей.</summary>
    public static IServiceCollection AddOperatorCatalog(this IServiceCollection services,
        IConfiguration configuration, PackCallEnvironment environment) =>
        services.AddOperatorCatalog(configuration, environment, Discover());

    /// <summary>Строит каталог маршрутов по явному списку модулей.</summary>
    /// <remarks>Явный список используется для тестов; порядок обхода не влияет ни на разрешение, ни на текст ошибки.</remarks>
    public static IServiceCollection AddOperatorCatalog(this IServiceCollection services,
        IConfiguration configuration, PackCallEnvironment environment, IReadOnlyList<IOperatorModule> modules)
    {
        Publish(services, DescribeAll(configuration, environment, modules));
        return services;
    }

    /// <summary>Регистрирует зависимости воркера обнаруженных модулей и публикует маршруты.</summary>
    public static Task<IServiceCollection> AddWorkerOperatorsAsync(this IServiceCollection services,
        IConfiguration configuration, PackCallEnvironment environment, CancellationToken ct = default) =>
        services.AddWorkerOperatorsAsync(configuration, environment, Discover(), ct);

    /// <summary>Регистрирует зависимости включённых модулей воркера и публикует маршруты и профиль.</summary>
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

    /// <summary>Проверяет модули и конфигурацию, описывает маршруты и возвращает пары модуль/маршрут.</summary>
    private static (IOperatorModule Module, OperatorRouteDescription Route)[] DescribeAll(
        IConfiguration configuration, PackCallEnvironment environment, IReadOnlyList<IOperatorModule> modules)
    {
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
        OperatorConfiguration.Validate(configuration, ordered);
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

    /// <summary>Публикует маршруты, включённые пары и профиль измерений в DI.</summary>
    private static void Publish(IServiceCollection services,
        IReadOnlyList<(IOperatorModule Module, OperatorRouteDescription Route)> described)
    {
        services.TryAddSingleton<IChannelOperatorAvailability, KeyedChannelOperatorAvailability>();
        // Известные пары — все обнаруженные модули; включённые — те, у кого DescribeRoute вернул Enabled.
        foreach (var (module, route) in described)
            services.AddOperatorRoute(module.Key, route.Enabled, requiresIsolation: route.RequiresIsolation,
                broadcast: route.Broadcast);
        var enabled = described.Where(entry => entry.Route.Enabled).Select(entry => entry.Module.Key).ToList();
        var profiles = described.Where(entry => entry.Route.Enabled)
            .Select(entry => entry.Route.MeasurementProfile).OfType<OperatorMeasurementProfile>().ToList();
        services.AddSingleton(new ConfiguredOperators(enabled));
        services.AddSingleton(profiles.FirstOrDefault(profile => profile.Mode == "http")
            ?? profiles.FirstOrDefault() ?? OperatorMeasurementProfile.Default);
    }

    /// <summary>Возвращает true, если имя пустое или содержит нулевой либо пробельный символ.</summary>
    private static bool InvalidStoredName(string value) =>
        value.Length == 0 || value.EnumerateRunes().Any(rune => rune.Value == 0 || Rune.IsWhiteSpace(rune));

    /// <summary>
    /// Обнаруживает модули операторов в сборке с конструктором без параметров.
    /// Модули, помеченные <see cref="ExcludeFromDeliveryAttribute"/>, исключаются из состава поставки.
    /// </summary>
    internal static IReadOnlyList<IOperatorModule> Discover() =>
        typeof(OperatorModules).Assembly.GetTypes()
            .Where(type => !type.IsAbstract && !type.IsInterface && typeof(IOperatorModule).IsAssignableFrom(type)
                && type.GetConstructor(Type.EmptyTypes) is not null
                && !type.IsDefined(typeof(ExcludeFromDeliveryAttribute), inherit: false))
            .Select(type => (IOperatorModule)Activator.CreateInstance(type)!).ToArray();
}
