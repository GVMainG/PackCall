namespace PackCall.Worker.Background;

/// <summary>Хранит идентификатор воркера, составленный из имени хоста и GUID.</summary>
public sealed record WorkerIdentity(string Id)
{
    /// <summary>Создаёт идентификатор воркера из имени хоста и GUID.</summary>
    internal static string CreateId()
    {
        // GUID различает процессы на одном хосте, а усечение имени укладывает ID в ограничение БД.
        var host = Environment.MachineName;
        return $"{host[..Math.Min(host.Length, 200)]}-{Guid.NewGuid():N}";
    }
}
