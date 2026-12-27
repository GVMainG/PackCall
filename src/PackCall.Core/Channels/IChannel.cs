namespace PackCall.Core.Channels;

// Стратегия канала: имя, нормализация адреса и лимит текста в скалярных значениях Unicode.
public interface IChannel
{
    string Name { get; }

    // Бросает ContactValidationException, если адрес недопустим.
    string NormalizeAddress(string? address);

    // null — без лимита.
    int? MaxMessageLength { get; }
}
