using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Sending;

namespace PackCall.Operators;

internal sealed class KeyedChannelOperatorAvailability(IServiceProviderIsKeyedService services, bool telegramLiveConfigured = false,
    Func<bool>? telegramReady = null)
    : IChannelOperatorAvailability
{
    public bool HasOperator(string channel) =>
        channel == ContactChannel.Telegram && telegramReady is not null
            ? telegramReady()
            : telegramLiveConfigured && channel == ContactChannel.Telegram
              || services.IsKeyedService(typeof(IMessageSender), channel);
}
