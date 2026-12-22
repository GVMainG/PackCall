using PackCall.Core.Entities;

namespace PackCall.Core.Repositorys;

/// <summary>
/// Заранее заданная аудитория рассылок MVP.
/// </summary>
public interface IContactRepository
{
    Task<Contact?> GetContactAsync(Guid id, CancellationToken ct, string? channel = null);
    Task<PageResult<Contact>> GetContactsAsync(int pageNumber, int pageSize, CancellationToken ct, string? channel = null);
    /// <summary>Сохраняет контакт. Адрес, занятый в том же канале, отклоняется.</summary>
    Task<Contact> CreateAsync(Contact contact, CancellationToken ct);
    /// <summary>Атомарно заменяет адреса. Возвращает null, если контакт не найден.</summary>
    Task<Contact?> ReplaceAddressesAsync(Guid id, IEnumerable<(string Channel, string? Address)> addresses,
        CancellationToken ct);
}
