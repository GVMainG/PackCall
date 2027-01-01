using Microsoft.EntityFrameworkCore;
using PackCall.Core.Entities;
using PackCall.Core;
using PackCall.Core.Repositorys;
using PackCall.Core.Exceptions;
using Npgsql;

namespace PackCall.Infrastructure.Repositories;

/// <summary>
/// Реализует хранилище контактов в PostgreSQL, переводя конфликты адресов и взаимоблокировки в доменные исключения.
/// </summary>
public sealed class ContactRepository(AppDbContext dbContext, IDbContextFactory<AppDbContext> factory) : IContactRepository
{
    /// <inheritdoc/>
    public async Task<Contact> CreateAsync(Contact contact, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contact);
        await using var db = await factory.CreateDbContextAsync(ct);
        db.Contacts.Add(contact);
        await SaveAsync(db, ct);
        return contact;
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<bool>> ImportAsync(IReadOnlyList<Contact> contacts, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(contacts);
        if (contacts.Count == 0)
            return [];

        await using var db = await factory.CreateDbContextAsync(ct);
        var pairs = contacts.SelectMany(contact => contact.Channels)
            .Select(channel => (channel.Channel, channel.Address)).Distinct().ToArray();
        var channels = pairs.Select(pair => pair.Channel).Distinct().ToArray();
        var addresses = pairs.Select(pair => pair.Address).Distinct().ToArray();
        var occupied = (await db.ContactChannels.AsNoTracking()
            .Where(row => channels.Contains(row.Channel) && addresses.Contains(row.Address))
            .Select(row => new { row.Channel, row.Address }).ToListAsync(ct))
            .Select(row => (row.Channel, row.Address)).ToHashSet();

        var saved = new bool[contacts.Count];
        var pending = new List<(int Index, Contact Contact)>();
        for (var index = 0; index < contacts.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var contact = contacts[index];
            if (contact.Channels.Any(channel => occupied.Contains((channel.Channel, channel.Address))))
                continue;
            foreach (var channel in contact.Channels)
                occupied.Add((channel.Channel, channel.Address));
            saved[index] = true;
            pending.Add((index, contact));
        }

        if (pending.Count == 0)
            return saved;
        db.Contacts.AddRange(pending.Select(item => item.Contact));
        try
        {
            await SaveAsync(db, ct);
        }
        catch (ContactAddressConflictException)
        {
            // Конкурентная запись заняла адрес после предварительной проверки: сохраняем по одной записи.
            db.ChangeTracker.Clear();
            foreach (var (index, contact) in pending)
            {
                ct.ThrowIfCancellationRequested();
                db.Contacts.Add(contact);
                try
                {
                    await SaveAsync(db, ct);
                }
                catch (ContactAddressConflictException)
                {
                    saved[index] = false;
                }
                Detach(db, contact);
            }
        }
        return saved;
    }

    /// <summary>Снимает контакт и его адреса с отслеживания, чтобы пакет не удерживал их в трекере.</summary>
    private static void Detach(AppDbContext db, Contact contact)
    {
        db.Entry(contact).State = EntityState.Detached;
        foreach (var channel in contact.Channels)
            db.Entry(channel).State = EntityState.Detached;
    }

    /// <inheritdoc/>
    public async Task<Contact?> ReplaceAddressesAsync(Guid id,
        IEnumerable<(string Channel, string? Address)> addresses, CancellationToken ct)
    {
        try
        {
            return await ReplaceInTransactionAsync(id, addresses, ct);
        }
        catch (Exception exception) when (IsDeadlock(exception))
        {
            throw new ContactWriteDeadlockException(exception);
        }
    }

    /// <summary>Заменяет адреса контакта в транзакции с блокировкой строки; возвращает null, если контакт не найден.</summary>
    private async Task<Contact?> ReplaceInTransactionAsync(Guid id,
        IEnumerable<(string Channel, string? Address)> addresses, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        // Сериализуем замены одного контакта до чтения его текущих адресов.
        var contact = await db.Contacts.FromSqlInterpolated($"SELECT * FROM contacts WHERE id = {id} FOR NO KEY UPDATE")
            .AsAsyncEnumerable().FirstOrDefaultAsync(ct);
        if (contact is null)
            return null;

        await db.Entry(contact).Collection(item => item.Channels).LoadAsync(ct);
        contact.ReplaceAddresses(addresses, DateTime.UtcNow);
        await SaveAsync(db, ct);
        await transaction.CommitAsync(ct);
        return contact;
    }

    /// <summary>Сохраняет изменения, переводя конфликт адреса и взаимоблокировку в доменные исключения.</summary>
    private static async Task SaveAsync(AppDbContext db, CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException exception) when (exception.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "ix_contact_channels_channel_address" })
        {
            throw new ContactAddressConflictException(exception);
        }
        catch (Exception exception) when (IsDeadlock(exception))
        {
            throw new ContactWriteDeadlockException(exception);
        }
    }

    /// <summary>Определяет, является ли исключение взаимоблокировкой PostgreSQL, включая вложенные.</summary>
    private static bool IsDeadlock(Exception? exception) => exception switch
    {
        PostgresException { SqlState: PostgresErrorCodes.DeadlockDetected } => true,
        DbUpdateException or InvalidOperationException => IsDeadlock(exception.InnerException),
        _ => false
    };

    /// <inheritdoc/>
    public Task<Contact?> GetContactAsync(Guid id, CancellationToken ct, string? channel = null) =>
        ReadContacts(channel, null, null, null).Include(contact => contact.Channels)
            .SingleOrDefaultAsync(contact => contact.Id == id, ct);

    /// <inheritdoc/>
    public async Task<PageResult<Contact>> GetContactsAsync(
        int pageNumber, int pageSize, CancellationToken ct, string? channel = null, string? search = null,
        bool? subscribed = null, long? botId = null)
    {
        var query = ReadContacts(channel, search, subscribed, botId);
        var totalCount = await query.CountAsync(ct);
        var offset = (pageNumber - 1L) * pageSize;
        if (offset >= totalCount)
            return new PageResult<Contact>([], totalCount);

        var items = await query.Include(contact => contact.Channels)
            .OrderBy(contact => contact.Id).Skip((int)offset).Take(pageSize).ToListAsync(ct);
        return new PageResult<Contact>(items, totalCount);
    }

    /// <summary>Строит запрос контактов без отслеживания: канал ограничивает наличием канала, поиск — вхождением в имя или адрес.</summary>
    private IQueryable<Contact> ReadContacts(string? channel, string? search, bool? subscribed, long? botId)
    {
        var contacts = dbContext.Contacts.AsNoTracking();
        if (channel is not null)
            contacts = contacts.Where(contact => contact.Channels.Any(address => address.Channel == channel));
        if (search is not null)
        {
            // Спецсимволы LIKE экранируются: поиск трактует запрос буквально.
            var pattern = "%" + search.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
            contacts = contacts.Where(contact =>
                (contact.DisplayName != null && EF.Functions.ILike(contact.DisplayName, pattern, "\\")) ||
                contact.Channels.Any(address => EF.Functions.ILike(address.Address, pattern, "\\")));
        }
        if (subscribed is not null)
        {
            contacts = contacts.Where(contact => contact.Channels.Any(address => address.Channel == ContactChannel.Telegram));
            contacts = subscribed.Value
                ? contacts.Where(contact => contact.Channels.Any(address => address.Channel == ContactChannel.Telegram
                    && dbContext.TelegramRegistrationSessions.Any(session => session.ContactId == contact.Id
                        && session.ChatId.ToString() == address.Address && session.ConfirmedAt != null
                        && session.UnsubscribedAt == null && (botId == null || session.BotId == botId))))
                : contacts.Where(contact => contact.Channels.Any(address => address.Channel == ContactChannel.Telegram
                    && !dbContext.TelegramRegistrationSessions.Any(session => session.ContactId == contact.Id
                        && session.ChatId.ToString() == address.Address && session.ConfirmedAt != null
                        && session.UnsubscribedAt == null && (botId == null || session.BotId == botId))));
        }
        return contacts;
    }
}
