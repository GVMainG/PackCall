namespace PackCall.Core.Channels;

// Стратегия канала: имя, нормализация адреса и проверка текста сообщения.
public interface IChannel
{
    string Name { get; }

    // Бросает ContactValidationException, если адрес недопустим.
    string NormalizeAddress(string? address);

    // Получает текст после общих проверок. Возвращает причину отказа или null.
    string? ValidateMessage(string text);
}
