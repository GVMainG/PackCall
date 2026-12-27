using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Sending;

namespace PackCall.Operators;

internal sealed class KeyedChannelOperatorAvailability(
    IServiceProviderIsKeyedService services, IServiceProvider provider)
    : IChannelOperatorAvailability
{
    public bool HasOperator(string channel) =>
        services.IsKeyedService(typeof(IMessageSender), channel);

    public bool IsReady(OperatorKey key) =>
        services.IsKeyedService(typeof(IMessageSender), key)
        && (!services.IsKeyedService(typeof(IOperatorReadiness), key)
            || provider.GetKeyedService<IOperatorReadiness>(key)?.IsReady == true);
}

internal sealed class ReadyOperatorReadiness : IOperatorReadiness
{
    public static ReadyOperatorReadiness Instance { get; } = new();
    public bool IsReady => true;
}
