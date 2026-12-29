namespace PackCall.Core.Exceptions;

/// <summary>Возникает, когда оператор канала кампании отсутствует или выключен.</summary>
public sealed class ChannelOperatorUnavailableException(string channel)
    : DomainException($"Для канала «{channel}» отсутствует оператор отправки.");
