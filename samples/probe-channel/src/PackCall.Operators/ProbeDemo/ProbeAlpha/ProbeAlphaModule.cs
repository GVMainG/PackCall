using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Operators.ProbeDemo;

namespace PackCall.Operators.ProbeDemo.ProbeAlpha;

// Образец оператора пробного канала: собственный флаг включения, обнаруживается сканированием Operators.
public sealed class ProbeAlphaModule : IOperatorModule
{
    public OperatorKey Key => new("probe-demo", "ProbeAlpha");

    public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

    public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment) =>
        OperatorModules.EnabledFlag(configuration, "Operators:ProbeAlpha:Enabled", legacy: false)
            ? new OperatorRouteDescription(true, null)
            : OperatorRouteDescription.Disabled;

    public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
    {
        services.AddKeyedSingleton<IMessageSender>(Key, new ProbeSender("ProbeAlpha"));
        return Task.CompletedTask;
    }
}
