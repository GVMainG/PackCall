using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Infrastructure.Sending.Modules;

// Второй образец оператора пробного канала: независимый флаг и собственный отправитель под ключом-парой.
public sealed class ProbeBetaModule : IOperatorModule
{
    public OperatorKey Key => new("probe-demo", "ProbeBeta");

    public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

    public bool IsEnabled(IConfiguration configuration) =>
        OperatorModules.EnabledFlag(configuration, "Operators:ProbeBeta:Enabled", legacy: false);

    public Task RegisterAsync(IServiceCollection services, IConfiguration configuration, PackCallEnvironment environment,
        OperatorHostRole role, CancellationToken ct)
    {
        services.AddKeyedSingleton<IMessageSender>(Key, new ProbeSender("ProbeBeta"));
        return Task.CompletedTask;
    }
}
