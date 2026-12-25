namespace PackCall.Core.Sending;

/// <summary>Определяет наличие оператора у канала и готовность точной пары канал/оператор к обслуживанию.</summary>
public interface IChannelOperatorAvailability
{
    bool HasOperator(string channel);

    // Готовность точной пары к обслуживанию; false по умолчанию — существующие фейки не объявляют пары готовыми без явной реализации.
    bool IsReady(OperatorKey key) => false;
}
