using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace PackCall.Infrastructure.Sending;

public enum OperatorHostRole { Api, Worker }

public interface IOperatorModule
{
    OperatorKey Key { get; }
    bool IsEnabled(IConfiguration configuration);
    Task RegisterAsync(IServiceCollection services, IConfiguration configuration, OperatorHostRole role, CancellationToken ct);
}
