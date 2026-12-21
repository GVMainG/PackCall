using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Diagnostics;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

public enum OperatorHostRole { Api, Worker }

public interface IOperatorModule
{
    OperatorKey Key { get; }
    // Окружения, в которых модуль разрешён; включённый модуль вне своего окружения останавливает запуск.
    IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; }
    bool IsEnabled(IConfiguration configuration);
    Task RegisterAsync(IServiceCollection services, IConfiguration configuration, PackCallEnvironment environment,
        OperatorHostRole role, CancellationToken ct);
    OperatorMeasurementProfile? MeasurementProfile(IConfiguration configuration) => null;
}
