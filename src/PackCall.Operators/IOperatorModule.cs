using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Diagnostics;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators;

/// <summary>Описывает маршрут модуля: включённость, безопасный профиль измерений и потребность в изоляции.</summary>
public sealed record OperatorRouteDescription(bool Enabled, OperatorMeasurementProfile? MeasurementProfile,
    bool RequiresIsolation = false)
{
    public static OperatorRouteDescription Disabled { get; } = new(false, null);
    public OperatorBroadcastSettings? Broadcast { get; init; }
}

/// <summary>
/// Определяет модуль оператора: ключ пары, разрешённые окружения, описание маршрута и регистрацию зависимостей воркера.
/// </summary>
public interface IOperatorModule
{
    OperatorKey Key { get; }
    // Окружения, в которых модуль разрешён; включённый модуль вне своего окружения останавливает запуск.
    IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; }
    /// <summary>Описывает маршрут модуля в окружении: включённость, профиль измерений и потребность в изоляции.</summary>
    OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment);
    /// <summary>Регистрирует зависимости включённого модуля в воркере из снимка, сохранённого DescribeRoute.</summary>
    Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct);
}
