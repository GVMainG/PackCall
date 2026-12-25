namespace PackCall.Core.Sending;

/// <summary>Определяет ключ пары канал/имя для Keyed DI с равенством по значению.</summary>
public readonly record struct OperatorKey(string Channel, string Name)
{
    /// <summary>Возвращает строку вида Channel/Name.</summary>
    public override string ToString() => $"{Channel}/{Name}";
}
