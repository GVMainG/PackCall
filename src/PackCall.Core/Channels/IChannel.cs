namespace PackCall.Core.Channels;

/// <summary>Определяет стратегию канала: имя, нормализацию адреса и проверку текста сообщения.</summary>
public interface IChannel
{
    string Name { get; }

    /// <summary>Нормализует адрес канала и бросает ContactValidationException, если адрес недопустим.</summary>
    string NormalizeAddress(string? address);

    /// <summary>Проверяет текст сообщения после общих проверок и возвращает причину отказа или null.</summary>
    string? ValidateMessage(string text);
}
