namespace PackCall.Core.Sending;

/// <summary>Предоставляет идентификатор бота, для которого требуется действующая подписка.</summary>
public interface ISubscriptionAwareSender
{
    long? SubscriptionBotId { get; }
}