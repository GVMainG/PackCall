using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PackCall.Infrastructure.Sending;

public enum OperatorHostRole { Api, Worker }

public interface IOperatorModule
{
    OperatorKey Key { get; }
    // Окружения, в которых модуль разрешён; включённый модуль вне своего окружения останавливает запуск.
    IReadOnlyList<string> SupportedEnvironments { get; }
    bool IsEnabled(IConfiguration configuration);
    Task RegisterAsync(IServiceCollection services, IConfiguration configuration, OperatorHostRole role, CancellationToken ct);
}
