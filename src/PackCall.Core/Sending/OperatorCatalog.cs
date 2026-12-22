namespace PackCall.Core.Sending;

// Запись каталога: пара канал/имя оператора и признак включения настройками.
public sealed record OperatorRoute(string Channel, string Name, bool Enabled);

// Каталог пар операторов: известные — все обнаруженные модули, включённые — разрешённые настройками.
public interface IOperatorCatalog
{
    IReadOnlyList<OperatorRoute> Routes { get; }

    // Пара-владелец канального ключа, зарегистрированного Worker; null — legacy NULL канал не обслуживает.
    OperatorKey? LegacyOwner(string channel) => null;
}
