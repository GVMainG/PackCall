namespace PackCall.Api.Models;

/// <summary>Включённая пара канал/имя оператора из каталога модулей.</summary>
public sealed record OperatorResponse(string Channel, string Name)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public PackCall.Core.Sending.OperatorBroadcastSettings? Broadcast { get; init; }
}
