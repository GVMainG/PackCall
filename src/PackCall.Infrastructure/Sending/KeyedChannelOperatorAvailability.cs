using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Sending;

namespace PackCall.Infrastructure.Sending;

internal sealed class KeyedChannelOperatorAvailability(IServiceProviderIsKeyedService services, bool telegramLiveConfigured = false)
    : IChannelOperatorAvailability
{
    public bool HasOperator(string channel) => telegramLiveConfigured && channel == ContactChannel.Telegram
        || services.IsKeyedService(typeof(IMessageSender), channel);
}
