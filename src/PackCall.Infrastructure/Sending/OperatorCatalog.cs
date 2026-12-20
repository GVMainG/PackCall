using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

// Агрегирует DI-регистрации маршрутов: дубль пары от оркестратора и обёртки не удваивает операторов.
internal sealed class OperatorCatalog(IEnumerable<OperatorRoute> routes) : IOperatorCatalog
{
    public IReadOnlyList<OperatorRoute> Routes { get; } = routes
        .GroupBy(route => (route.Channel, route.Name))
        .Select(group => new OperatorRoute(group.Key.Channel, group.Key.Name, group.Any(route => route.Enabled)))
        .OrderBy(route => route.Channel, StringComparer.Ordinal)
        .ThenBy(route => route.Name, StringComparer.Ordinal)
        .ToArray();
}

public static class OperatorCatalogExtensions
{
    // Пару добавляют и оркестратор модулей, и переходные обёртки: тестовые хосты получают каталог без AddOperatorModules.
    public static IServiceCollection AddOperatorRoute(this IServiceCollection services, OperatorKey key, bool enabled)
    {
        services.TryAddSingleton<IOperatorCatalog, OperatorCatalog>();
        services.AddSingleton(new OperatorRoute(key.Channel, key.Name, enabled));
        return services;
    }
}
