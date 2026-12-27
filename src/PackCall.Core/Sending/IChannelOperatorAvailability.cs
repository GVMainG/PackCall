namespace PackCall.Core.Sending;

public interface IChannelOperatorAvailability
{
    bool HasOperator(string channel);

    // Готовность точной пары к обслуживанию; false по умолчанию — существующие фейки не объявляют пары готовыми без явной реализации.
    bool IsReady(OperatorKey key) => false;
}
