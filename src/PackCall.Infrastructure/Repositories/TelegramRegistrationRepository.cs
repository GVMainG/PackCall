using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;
using PackCall.Core.Entities;
using PackCall.Core.Subscriptions;

namespace PackCall.Infrastructure.Repositories;

/// <summary>Сохраняет регистрационные сессии и привязывает контакт одной транзакцией PostgreSQL.</summary>
public sealed class TelegramRegistrationRepository(IDbContextFactory<AppDbContext> factory)
    : ITelegramRegistrationRepository
{
    public async Task<DateTime> GetUtcNowAsync(CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        return await db.Database.SqlQuery<DateTime>($"SELECT clock_timestamp() AS \"Value\"").SingleAsync(ct);
    }

    public async Task<TelegramRegistrationSession> GetOrCreateSessionAsync(long botId, long chatId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var id = Guid.NewGuid();
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO telegram_registration_sessions
                (id, bot_id, chat_id, code_attempts, created_at, updated_at)
            VALUES ({id}, {botId}, {chatId}, 0, clock_timestamp(), clock_timestamp())
            ON CONFLICT (bot_id, chat_id) DO NOTHING
            """, ct);
        return await db.TelegramRegistrationSessions.AsNoTracking()
            .SingleAsync(row => row.BotId == botId && row.ChatId == chatId, ct);
    }

    public async Task SaveSessionAsync(TelegramRegistrationSession session, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        db.TelegramRegistrationSessions.Update(session);
        await db.SaveChangesAsync(ct);
    }

    public async Task<TelegramContactLinkResult> ConfirmContactAsync(TelegramRegistrationSession session,
        DateTime now, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        try
        {
            var locked = await db.TelegramRegistrationSessions.FromSqlInterpolated($"""
                SELECT * FROM telegram_registration_sessions
                WHERE bot_id = {session.BotId} AND chat_id = {session.ChatId}
                FOR UPDATE
                """).SingleAsync(ct);
            if (locked.ConfirmedAt is not null)
                return new TelegramContactLinkResult(locked.ContactId, false);

            var email = locked.Email!;
            var chatId = locked.ChatId.ToString();
            var channels = await db.ContactChannels.Include(row => row.Contact).ThenInclude(contact => contact.Channels)
                .Where(row => row.Channel == ContactChannel.Email && row.Address == email
                    || row.Channel == ContactChannel.Telegram && row.Address == chatId).ToListAsync(ct);
            var emailContact = channels.SingleOrDefault(row => row.Channel == ContactChannel.Email)?.Contact;
            var chatContact = channels.SingleOrDefault(row => row.Channel == ContactChannel.Telegram)?.Contact;
            if (emailContact is not null && chatContact is not null && emailContact.Id != chatContact.Id)
                return new TelegramContactLinkResult(null, true);

            var contact = emailContact ?? chatContact;
            if (contact is null)
            {
                contact = Contact.Create([(ContactChannel.Email, email), (ContactChannel.Telegram, chatId)], now);
                db.Contacts.Add(contact);
            }
            else
            {
                var channelConflict = contact.Channels.Any(row =>
                    row.Channel == ContactChannel.Email && row.Address != email ||
                    row.Channel == ContactChannel.Telegram && row.Address != chatId);
                if (channelConflict)
                    return new TelegramContactLinkResult(null, true);
                var addresses = contact.Channels.Select(row => (row.Channel, (string?)row.Address)).ToList();
                if (channels.All(row => row.Channel != ContactChannel.Email))
                    addresses.Add((ContactChannel.Email, email));
                if (channels.All(row => row.Channel != ContactChannel.Telegram))
                    addresses.Add((ContactChannel.Telegram, chatId));
                contact.ReplaceAddresses(addresses, now);
            }

            locked.Confirm(contact.Id, now);
            await db.SaveChangesAsync(ct);
            await transaction.CommitAsync(ct);
            return new TelegramContactLinkResult(contact.Id, false);
        }
        catch (DbUpdateException error) when (error.InnerException is PostgresException { SqlState: "23505" })
        {
            return new TelegramContactLinkResult(null, true);
        }
    }

    public async Task<long?> GetLastUpdateIdAsync(long botId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var offset = await db.TelegramBotUpdateOffsets.AsNoTracking().SingleOrDefaultAsync(row => row.BotId == botId, ct);
        return offset?.LastUpdateId;
    }

    public async Task<bool> SetSubscriptionAsync(long botId, long chatId, bool subscribed, DateTime now, CancellationToken ct,
        long? updateId = null)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var updated = await db.Database.ExecuteSqlAsync($"""
            UPDATE telegram_registration_sessions
            SET unsubscribed_at = CASE WHEN {subscribed} THEN NULL ELSE {now} END, updated_at = {now}
            WHERE bot_id = {botId} AND chat_id = {chatId} AND confirmed_at IS NOT NULL
              AND ({updateId}::bigint IS NULL OR NOT EXISTS (
                  SELECT 1 FROM telegram_bot_update_offsets
                  WHERE bot_id = {botId} AND last_update_id >= {updateId}))
            """, ct);
        if (updated == 1 && updateId is { } confirmedUpdateId)
            await SaveLastUpdateIdAsync(db, botId, confirmedUpdateId, ct);
        await transaction.CommitAsync(ct);
        return updated == 1;
    }

    public async Task<IAsyncDisposable?> TryAcquirePollingLockAsync(long botId, CancellationToken ct)
    {
        var db = await factory.CreateDbContextAsync(ct);
        var transaction = await db.Database.BeginTransactionAsync(ct);
        var lease = new PollingLease(db, transaction);
        try
        {
            var botKey = botId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            // Двухчастный ключ отделяет опрос Telegram от других advisory-блокировок базы.
            var acquired = await db.Database.SqlQuery<bool>($"""
                SELECT pg_try_advisory_xact_lock(hashtext('packcall_telegram_subscriber'), hashtext({botKey})) AS "Value"
                """).SingleAsync(ct);
            if (acquired)
                return lease;
        }
        catch
        {
            await lease.DisposeAsync();
            throw;
        }
        await lease.DisposeAsync();
        return null;
    }

    public async Task SaveLastUpdateIdAsync(long botId, long updateId, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        await SaveLastUpdateIdAsync(db, botId, updateId, ct);
    }

    private static Task<int> SaveLastUpdateIdAsync(AppDbContext db, long botId, long updateId, CancellationToken ct) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO telegram_bot_update_offsets (bot_id, last_update_id, updated_at)
            VALUES ({botId}, {updateId}, clock_timestamp())
            ON CONFLICT (bot_id) DO UPDATE
            SET last_update_id = GREATEST(telegram_bot_update_offsets.last_update_id, EXCLUDED.last_update_id),
                updated_at = clock_timestamp()
            """, ct);

    private sealed class PollingLease(AppDbContext db, IDbContextTransaction transaction) : IAsyncDisposable
    {
        public async ValueTask DisposeAsync()
        {
            await transaction.DisposeAsync();
            await db.DisposeAsync();
        }
    }
}
