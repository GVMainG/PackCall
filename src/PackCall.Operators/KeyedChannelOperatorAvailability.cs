using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Sending;

namespace PackCall.Operators;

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

/// <summary>Предоставляет синглтон маркера готовности, всегда сообщающий о готовности пары.</summary>
internal sealed class ReadyOperatorReadiness : IOperatorReadiness
{
    public static ReadyOperatorReadiness Instance { get; } = new();
    public bool IsReady => true;
}
