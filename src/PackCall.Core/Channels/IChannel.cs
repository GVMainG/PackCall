namespace PackCall.Core.Channels;

/// <summary>Определяет стратегию канала: имя, нормализацию адреса и проверку текста сообщения.</summary>
public interface IChannel
{
    string Name { get; }

    // Бросает ContactValidationException, если адрес недопустим.
    string NormalizeAddress(string? address);

    // Получает текст после общих проверок. Возвращает причину отказа или null.
    string? ValidateMessage(string text);
}
