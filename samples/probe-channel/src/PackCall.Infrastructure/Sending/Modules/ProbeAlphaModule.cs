using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Hosting;

namespace PackCall.Infrastructure.Sending.Modules;

// Образец оператора пробного канала: собственный флаг включения, обнаруживается сканированием Infrastructure.
public sealed class ProbeAlphaModule : IOperatorModule
{
    public OperatorKey Key => new("probe-demo", "ProbeAlpha");

    public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

    public bool IsEnabled(IConfiguration configuration) =>
        OperatorModules.EnabledFlag(configuration, "Operators:ProbeAlpha:Enabled", legacy: false);

    public Task RegisterAsync(IServiceCollection services, IConfiguration configuration, PackCallEnvironment environment,
        OperatorHostRole role, CancellationToken ct)
    {
        services.AddKeyedSingleton<IMessageSender>(Key, new ProbeSender("ProbeAlpha"));
        return Task.CompletedTask;
    }
}
