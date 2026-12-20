namespace PackCall.Infrastructure.Sending;

// Ключ-пара для Keyed DI: value-equality различает операторов одного канала.
public readonly record struct OperatorKey(string Channel, string Name)
{
    public override string ToString() => $"{Channel}/{Name}";
}
