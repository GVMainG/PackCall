using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Operators.ProbeDemo;

namespace PackCall.Operators.ProbeDemo.ProbeBeta;

// Второй образец оператора пробного канала: независимый флаг и собственный отправитель под ключом-парой.
public sealed class ProbeBetaModule : IOperatorModule
{
    public OperatorKey Key => new("probe-demo", "ProbeBeta");

    public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

    public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment) =>
        OperatorModules.EnabledFlag(configuration, "Operators:ProbeBeta:Enabled", legacy: false)
            ? new OperatorRouteDescription(true, null)
            : OperatorRouteDescription.Disabled;

    public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
    {
        services.AddKeyedSingleton<IMessageSender>(Key, new ProbeSender("ProbeBeta"));
        return Task.CompletedTask;
    }
}
