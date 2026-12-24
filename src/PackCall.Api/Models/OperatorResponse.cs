namespace PackCall.Api.Models;

/// <summary>Включённая пара канал/имя оператора из каталога модулей.</summary>
public sealed record OperatorResponse(string Channel, string Name);
