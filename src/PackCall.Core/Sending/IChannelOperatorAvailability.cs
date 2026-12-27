namespace PackCall.Core.Sending;

/// <summary>Определяет наличие оператора у канала и готовность точной пары канал/оператор к обслуживанию.</summary>
public interface IChannelOperatorAvailability
{
    /// <summary>Проверяет, есть ли у канала хотя бы один зарегистрированный оператор.</summary>
    bool HasOperator(string channel);

    /// <summary>Проверяет готовность точной пары канал/оператор к обслуживанию; по умолчанию возвращает false.</summary>
    /// <remarks>Значение по умолчанию false не даёт существующим фейкам объявлять пары готовыми без явной реализации.</remarks>
    bool IsReady(OperatorKey key) => false;
}
