namespace PackCall.Core.Sending;

/// <summary>Описывает запись каталога: пару канал/имя оператора, включённость и потребность в изоляции.</summary>
public sealed record OperatorRoute(string Channel, string Name, bool Enabled, bool RequiresIsolation = false)
{
    public OperatorBroadcastSettings? Broadcast { get; init; }
}

public sealed record OperatorBroadcastSettings(string Mode, int MessagesPerSecond);

/// <summary>Предоставляет каталог пар операторов: все обнаруженные модули и включённые настройками.</summary>
public interface IOperatorCatalog
{
    IReadOnlyList<OperatorRoute> Routes { get; }

    /// <summary>Возвращает пару-владельца канального ключа канала; по умолчанию возвращает null.</summary>
    /// <remarks>null означает, что legacy-доставки без закреплённого оператора этот канал не обслуживает.</remarks>
    OperatorKey? LegacyOwner(string channel) => null;
}
