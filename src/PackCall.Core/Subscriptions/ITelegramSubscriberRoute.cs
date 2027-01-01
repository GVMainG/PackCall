using PackCall.Core.Sending;

namespace PackCall.Core.Subscriptions;

/// <summary>Предоставляет готовность живого маршрута для входящих событий.</summary>
public interface ITelegramSubscriberRoute
{
    OperatorKey Key { get; }
    bool IsReady { get; }
    (Uri Endpoint, long BotId)? Prepared { get; }
}