using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

/// <summary>Определяет наличие оператора и готовность пары по keyed-регистрациям IMessageSender и IOperatorReadiness.</summary>
internal sealed class KeyedChannelOperatorAvailability(
    IServiceProviderIsKeyedService services, IServiceProvider provider)
    : IChannelOperatorAvailability
{
    /// <inheritdoc/>
    public bool HasOperator(string channel) =>
        services.IsKeyedService(typeof(IMessageSender), channel);

    /// <summary>Проверяет наличие отправителя пары и готовность оператора, если она зарегистрирована.</summary>
    public bool IsReady(OperatorKey key) =>
        services.IsKeyedService(typeof(IMessageSender), key)
        && (!services.IsKeyedService(typeof(IOperatorReadiness), key)
            || provider.GetKeyedService<IOperatorReadiness>(key)?.IsReady == true);
}
