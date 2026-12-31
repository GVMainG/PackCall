using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators;

/// <summary>
/// Определяет пару-владельца канального ключа, зарегистрированного в Worker: только его набор захватывает legacy NULL.
/// </summary>
internal sealed record LegacyChannelOwner(OperatorKey Owner);

/// <summary>
/// Агрегирует DI-регистрации маршрутов в каталог без дублей пар и с проверкой единственности legacy-владельцев.
/// </summary>
internal sealed class OperatorCatalog : IOperatorCatalog
{
    private readonly Dictionary<string, OperatorKey> _legacyOwners;

    public OperatorCatalog(IEnumerable<OperatorRoute> routes, IEnumerable<LegacyChannelOwner> legacyOwners)
    {
        Routes = routes
            .GroupBy(route => (route.Channel, route.Name))
            .Select(group => new OperatorRoute(group.Key.Channel, group.Key.Name, group.Any(route => route.Enabled),
                group.Any(route => route.RequiresIsolation))
            {
                Broadcast = group.Select(route => route.Broadcast).FirstOrDefault(settings => settings is not null)
            })
            .OrderBy(route => route.Channel, StringComparer.Ordinal)
            .ThenBy(route => route.Name, StringComparer.Ordinal)
            .ToArray();
        var enabled = Routes.Where(route => route.Enabled)
            .Select(route => new OperatorKey(route.Channel, route.Name)).ToHashSet();
        var owners = legacyOwners.Select(entry => entry.Owner).Where(enabled.Contains).Distinct().ToArray();
        foreach (var group in owners.GroupBy(owner => owner.Channel, StringComparer.Ordinal))
        {
            var candidates = group.OrderBy(owner => owner.Name, StringComparer.Ordinal).ToArray();
            if (candidates.Length > 1)
                throw new PackCallConfigurationException(
                    $"Ambiguous legacy channel key owner for channel '{group.Key}': {string.Join(", ", candidates)}.");
        }
        _legacyOwners = owners.ToDictionary(owner => owner.Channel, owner => owner, StringComparer.Ordinal);
    }

    public IReadOnlyList<OperatorRoute> Routes { get; }

    /// <summary>Возвращает пару-владельца канального ключа канала или null, если она не зарегистрирована.</summary>
    public OperatorKey? LegacyOwner(string channel) =>
        _legacyOwners.TryGetValue(channel, out var owner) ? owner : null;
}

/// <summary>Добавляет в коллекцию DI маршруты операторов и владельцев legacy-канальных ключей.</summary>
public static class OperatorCatalogExtensions
{
    /// <summary>Добавляет маршрут оператора в каталог DI и при флаге legacy публикует владельца канального ключа.</summary>
    /// <remarks>
    /// Пару добавляют оркестратор и тестовые обёртки потребителей; legacy-ключ публикует только
    /// зарегистрировавший его модуль.
    /// </remarks>
    public static IServiceCollection AddOperatorRoute(this IServiceCollection services, OperatorKey key, bool enabled,
        bool legacyChannelKey = false, bool requiresIsolation = false, OperatorBroadcastSettings? broadcast = null)
    {
        services.TryAddSingleton<IOperatorCatalog, OperatorCatalog>();
        services.AddSingleton(new OperatorRoute(key.Channel, key.Name, enabled, requiresIsolation) { Broadcast = broadcast });
        if (legacyChannelKey)
            services.AddLegacyChannelOwner(key);
        return services;
    }

    /// <summary>Публикует владельца legacy-канального ключа в каталоге DI.</summary>
    internal static IServiceCollection AddLegacyChannelOwner(this IServiceCollection services, OperatorKey key)
    {
        services.TryAddSingleton<IOperatorCatalog, OperatorCatalog>();
        services.AddSingleton(new LegacyChannelOwner(key));
        return services;
    }
}
