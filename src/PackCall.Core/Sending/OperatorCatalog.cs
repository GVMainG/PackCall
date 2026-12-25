namespace PackCall.Core.Sending;

/// <summary>Описывает запись каталога: пару канал/имя оператора, включённость и потребность в изоляции.</summary>
public sealed record OperatorRoute(string Channel, string Name, bool Enabled, bool RequiresIsolation = false);

/// <summary>Предоставляет каталог пар операторов: все обнаруженные модули и включённые настройками.</summary>
public interface IOperatorCatalog
{
    IReadOnlyList<OperatorRoute> Routes { get; }

    // Пара-владелец канального ключа, зарегистрированного Worker; null — legacy NULL канал не обслуживает.
    OperatorKey? LegacyOwner(string channel) => null;
}
