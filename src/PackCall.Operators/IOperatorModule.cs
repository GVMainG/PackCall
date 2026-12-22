using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Diagnostics;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Operators;

// Неизменяемый результат описания маршрута: включённость, безопасный профиль измерений и потребность в изоляции.
public sealed record OperatorRouteDescription(bool Enabled, OperatorMeasurementProfile? MeasurementProfile,
    bool RequiresIsolation = false)
{
    public static OperatorRouteDescription Disabled { get; } = new(false, null);
}

public interface IOperatorModule
{
    OperatorKey Key { get; }
    // Окружения, в которых модуль разрешён; включённый модуль вне своего окружения останавливает запуск.
    IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; }
    OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment);
    // Только Worker: зависимости включённого модуля из снимка, сохранённого DescribeRoute.
    Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct);
}
