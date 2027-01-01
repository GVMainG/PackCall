using PackCall.Core.Entities;

namespace PackCall.Core.Repositorys;

/// <summary>
/// Заранее заданная аудитория рассылок MVP.
/// </summary>
public interface IContactRepository
{
    /// <summary>Возвращает контакт с адресами или null; при заданном канале только контакты с этим каналом.</summary>
    Task<Contact?> GetContactAsync(Guid id, CancellationToken ct, string? channel = null);
    /// <summary>Возвращает страницу контактов в порядке Id; канал ограничивает выборку контактами с этим каналом,
    /// поиск — регистронезависимое вхождение в имя или любой адрес.</summary>
    Task<PageResult<Contact>> GetContactsAsync(int pageNumber, int pageSize, CancellationToken ct,
        string? channel = null, string? search = null, bool? subscribed = null, long? botId = null);
    /// <summary>Сохраняет контакт. Адрес, занятый в том же канале, отклоняется.</summary>
    Task<Contact> CreateAsync(Contact contact, CancellationToken ct);
    /// <summary>Сохраняет пакет контактов; возвращает признак сохранения для каждого контакта.
    /// Адрес, занятый в БД или более ранней записью пакета, пропускается без дубля.</summary>
    Task<IReadOnlyList<bool>> ImportAsync(IReadOnlyList<Contact> contacts, CancellationToken ct);
    /// <summary>Атомарно заменяет адреса. Возвращает null, если контакт не найден.</summary>
    Task<Contact?> ReplaceAddressesAsync(Guid id, IEnumerable<(string Channel, string? Address)> addresses,
        CancellationToken ct);
}
