using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Subscriptions;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Repositories;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public sealed class TelegramRegistrationServiceTests : PostgresTestBase
{
    private const long BotId = 777;
    private const long ChatId = 12345;

    [Theory]
    [InlineData("/start")]
    [InlineData("hello")]
    public async Task StartAndFirstMessageRequestEmailOnlyInPrivateChat(string text)
    {
        var (service, email, _) = CreateService();
        var reply = await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, text, true), default);

        Assert.NotNull(reply);
        Assert.Equal(ChatId, reply.ChatId);
        Assert.Contains("email", reply.Text);
        Assert.Empty(email.Sent);
        var session = await SessionAsync();
        Assert.Null(session.Email);
        Assert.Null(await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, "user@example.test", false), default));
        Assert.Null((await SessionAsync()).Email);
    }

    [PostgresFact]
    public async Task ValidEmailSendsCodeToOriginalDialog()
    {
        var (service, email, _) = CreateService();
        var reply = await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "User@Example.Test", true), default);

        Assert.NotNull(reply);
        Assert.Equal(ChatId, reply.ChatId);
        var sent = Assert.Single(email.Sent);
        Assert.Equal("user@example.test", sent.Email);
        Assert.Matches("^[0-9]{6}$", sent.Code);
        Assert.NotNull((await SessionAsync()).CodeSentAt);
    }

    [PostgresFact]
    public async Task SmtpFailureRetriesSameCode()
    {
        var (service, email, _) = CreateService();
        email.Failure = new InvalidOperationException("synthetic-smtp-failure");
        var update = new TelegramUpdate(1, ChatId, "user@example.test", true);
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.HandleAsync(BotId, update, default));
        email.Failure = null;
        await service.HandleAsync(BotId, update, default);

        Assert.Equal(2, email.Sent.Count);
        Assert.Equal(email.Sent[0].Code, email.Sent[1].Code);
        Assert.NotNull((await SessionAsync()).CodeSentAt);
    }

    [PostgresFact]
    public async Task ConfirmationCreatesSingleContactWithBothAddresses()
    {
        var (service, email, _) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "user@example.test", true), default);
        var reply = await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);

        Assert.Equal("Подписка подтверждена.", reply?.Text);
        var contact = Assert.Single(await ContactsAsync());
        Assert.Equal([(ContactChannel.Email, "user@example.test"), (ContactChannel.Telegram, ChatId.ToString())],
            contact.Channels.OrderBy(row => row.Channel).Select(row => (row.Channel, row.Address)).ToArray());
        Assert.Equal(contact.Id, (await SessionAsync()).ContactId);
        await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);
        Assert.Single(await ContactsAsync());
        Assert.Single(email.Sent);
    }

    [Theory]
    [InlineData(ContactChannel.Email)]
    [InlineData(ContactChannel.Telegram)]
    public async Task ConfirmationCompletesExistingContact(string existingChannel)
    {
        var existing = await CreateContactAsync((existingChannel, existingChannel == ContactChannel.Email ? "user@example.test" : ChatId.ToString()));
        var (service, email, _) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "user@example.test", true), default);
        await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);

        var contact = Assert.Single(await ContactsAsync());
        Assert.Equal(existing.Id, contact.Id);
        Assert.Equal(2, contact.Channels.Count);
        Assert.Contains(contact.Channels, row => row.Channel == ContactChannel.Email && row.Address == "user@example.test");
        Assert.Contains(contact.Channels, row => row.Channel == ContactChannel.Telegram && row.Address == ChatId.ToString());
    }

    [PostgresFact]
    public async Task RepeatedConfirmationKeepsSameContactWithoutDuplicates()
    {
        var existing = await CreateContactAsync((ContactChannel.Email, "user@example.test"), (ContactChannel.Telegram, ChatId.ToString()));
        var (service, email, _) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "user@example.test", true), default);
        await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);
        await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);

        var contact = Assert.Single(await ContactsAsync());
        Assert.Equal(existing.Id, contact.Id);
        Assert.Equal(2, contact.Channels.Count);
        Assert.Single(email.Sent);
    }

    [PostgresFact]
    public async Task ConfirmationDoesNotMergeDifferentContacts()
    {
        var emailContact = await CreateContactAsync((ContactChannel.Email, "user@example.test"));
        var telegramContact = await CreateContactAsync((ContactChannel.Telegram, ChatId.ToString()));
        var (service, email, _) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "user@example.test", true), default);
        var reply = await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);

        Assert.Contains("нельзя связать одной подпиской", reply?.Text);
        Assert.Null((await SessionAsync()).ConfirmedAt);
        Assert.Equal(2, (await ContactsAsync()).Count);
        await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);
        Assert.Equal(2, (await ContactsAsync()).Count);
        Assert.NotEqual(emailContact.Id, telegramContact.Id);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConfirmationWithOccupiedChannelReturnsConflictWithoutChanges(bool differentChat)
    {
        await CreateContactAsync(
            (ContactChannel.Email, "user@example.test"), (ContactChannel.Telegram, ChatId.ToString()));
        var existing = Assert.Single(await ContactsAsync());
        var sessionChat = differentChat ? ChatId + 1 : ChatId;
        var enteredEmail = differentChat ? "user@example.test" : "other@example.test";
        var (service, email, _) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, sessionChat, enteredEmail, true), default);

        var reply = await service.HandleAsync(BotId, new TelegramUpdate(2, sessionChat, email.Sent[0].Code, true), default);

        Assert.Contains("Обратитесь к оператору.", reply?.Text);
        var contact = Assert.Single(await ContactsAsync());
        Assert.Equal(existing.Id, contact.Id);
        Assert.Equal(existing.UpdatedAt, contact.UpdatedAt);
        Assert.Equal([(ContactChannel.Email, "user@example.test"), (ContactChannel.Telegram, ChatId.ToString())],
            contact.Channels.OrderBy(row => row.Channel).Select(row => (row.Channel, row.Address)).ToArray());
        var session = await SessionAsync(sessionChat);
        Assert.Null(session.ConfirmedAt);
        Assert.Null(session.ContactId);

        var repeated = await service.HandleAsync(BotId, new TelegramUpdate(2, sessionChat, email.Sent[0].Code, true), default);
        Assert.Equal(reply?.Text, repeated?.Text);
        Assert.Single(email.Sent);
        Assert.Single(await ContactsAsync());
    }

    [PostgresFact]
    public async Task WrongAndAlreadyUsedCodeDoNotChangeContact()
    {
        var existing = await CreateContactAsync((ContactChannel.Email, "user@example.test"));
        var (service, email, _) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "user@example.test", true), default);
        var valid = email.Sent[0].Code;
        var wrong = valid == "000000" ? "000001" : "000000";
        await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, wrong, true), default);
        Assert.Single((await ContactsAsync()).Single().Channels);
        Assert.Equal(1, (await SessionAsync()).CodeAttempts);

        await service.HandleAsync(BotId, new TelegramUpdate(3, ChatId, valid, true), default);
        await service.HandleAsync(BotId, new TelegramUpdate(3, ChatId, valid, true), default);
        var contact = Assert.Single(await ContactsAsync());
        Assert.Equal(existing.Id, contact.Id);
        Assert.Equal(2, contact.Channels.Count);
        Assert.Single(email.Sent);
    }

    [PostgresFact]
    public async Task ExpiredCodeIsRejected()
    {
        var (service, email, repository) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "user@example.test", true), default);
        await using var db = await CreateDbAsync();
        await db.Database.ExecuteSqlAsync($"UPDATE telegram_registration_sessions SET code_expires_at = clock_timestamp() - interval '1 minute'");
        var reply = await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);

        Assert.Contains("недействителен", reply?.Text);
        Assert.Empty(await ContactsAsync());
        Assert.Null((await SessionAsync()).ConfirmedAt);
    }

    [PostgresFact]
    public async Task UpdateOffsetIsMonotonic()
    {
        var repository = new TelegramRegistrationRepository(_provider!.GetRequiredService<IDbContextFactory<AppDbContext>>());
        await repository.SaveLastUpdateIdAsync(BotId, 10, default);
        await repository.SaveLastUpdateIdAsync(BotId, 5, default);
        await repository.SaveLastUpdateIdAsync(BotId, 12, default);
        Assert.Equal(12, await repository.GetLastUpdateIdAsync(BotId, default));
    }

    [PostgresFact]
    public async Task StopAndStartChangeSubscriptionWithoutNewContactOrEmail()
    {
        var (service, email, _) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "user@example.test", true), default);
        await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);

        Assert.Equal("Подписка отменена.", (await service.HandleAsync(BotId,
            new TelegramUpdate(3, ChatId, "/stop", true), default))?.Text);
        Assert.NotNull((await SessionAsync()).UnsubscribedAt);
        Assert.Equal("Подписка уже отменена.", (await service.HandleAsync(BotId,
            new TelegramUpdate(4, ChatId, "/stop", true), default))?.Text);
        Assert.Equal("Подписка возобновлена.", (await service.HandleAsync(BotId,
            new TelegramUpdate(5, ChatId, "/start", true), default))?.Text);
        Assert.Null((await SessionAsync()).UnsubscribedAt);
        Assert.Equal("Подписка уже подтверждена.", (await service.HandleAsync(BotId,
            new TelegramUpdate(6, ChatId, "/start", true), default))?.Text);
        Assert.Single(await ContactsAsync());
        Assert.Single(email.Sent);
    }

    [PostgresFact]
    public async Task DelayedStartCannotUndoLaterStop()
    {
        var (service, email, repository) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "user@example.test", true), default);
        await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);
        var otherRepository = new TelegramRegistrationRepository(
            _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>());
        var otherWorker = new TelegramRegistrationService(otherRepository, email);
        var start = new TelegramUpdate(3, ChatId, "/start", true);
        await service.HandleAsync(BotId, start, default);
        await repository.SaveLastUpdateIdAsync(BotId, 3, default);
        await otherWorker.HandleAsync(BotId, new TelegramUpdate(4, ChatId, "/stop", true), default);
        await otherRepository.SaveLastUpdateIdAsync(BotId, 4, default);

        var delayed = await service.HandleAsync(BotId, start, default);

        Assert.Null(delayed);
        Assert.NotNull((await SessionAsync()).UnsubscribedAt);
        Assert.Equal(4, await repository.GetLastUpdateIdAsync(BotId, default));
        var resumed = await otherWorker.HandleAsync(BotId, new TelegramUpdate(5, ChatId, "/start", true), default);
        Assert.Equal("Подписка возобновлена.", resumed?.Text);
        Assert.Null((await SessionAsync()).UnsubscribedAt);
    }

    [PostgresFact]
    public async Task StopAffectsOnlySelectedBot()
    {
        var (service, email, _) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "user@example.test", true), default);
        await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId, email.Sent[0].Code, true), default);
        await service.HandleAsync(BotId + 1, new TelegramUpdate(3, ChatId, "user@example.test", true), default);
        await service.HandleAsync(BotId + 1, new TelegramUpdate(4, ChatId, email.Sent[1].Code, true), default);

        await service.HandleAsync(BotId, new TelegramUpdate(5, ChatId, "/stop", true), default);

        await using var db = await CreateDbAsync();
        var sessions = await db.TelegramRegistrationSessions.OrderBy(row => row.BotId).ToListAsync();
        Assert.NotNull(sessions[0].UnsubscribedAt);
        Assert.Null(sessions[1].UnsubscribedAt);
        Assert.Equal(sessions[0].ContactId, sessions[1].ContactId);
        Assert.Single(await ContactsAsync());
    }

    [PostgresFact]
    public async Task CodeFromAnotherChatIsRejected()
    {
        var (service, email, _) = CreateService();
        await service.HandleAsync(BotId, new TelegramUpdate(1, ChatId, "user@example.test", true), default);
        await service.HandleAsync(BotId, new TelegramUpdate(2, ChatId + 1, "other@example.test", true), default);
        var reply = await service.HandleAsync(BotId, new TelegramUpdate(3, ChatId + 1, email.Sent[0].Code, true), default);

        Assert.Contains("не совпадает", reply?.Text);
        Assert.Empty(await ContactsAsync());
        Assert.Null((await SessionAsync()).ConfirmedAt);
    }

    private (TelegramRegistrationService Service, FakeEmailSender Email, ITelegramRegistrationRepository Repository) CreateService()
    {
        var repository = new TelegramRegistrationRepository(_provider!.GetRequiredService<IDbContextFactory<AppDbContext>>());
        var email = new FakeEmailSender();
        return (new TelegramRegistrationService(repository, email), email, repository);
    }

    private async Task<TelegramRegistrationSession> SessionAsync(long chatId = ChatId)
    {
        await using var db = await CreateDbAsync();
        return await db.TelegramRegistrationSessions.SingleAsync(row => row.BotId == BotId && row.ChatId == chatId);
    }

    private async Task<List<Contact>> ContactsAsync()
    {
        await using var db = await CreateDbAsync();
        return await db.Contacts.Include(contact => contact.Channels).ToListAsync();
    }

    private async Task<Contact> CreateContactAsync(params (string Channel, string? Address)[] addresses)
    {
        await using var db = await CreateDbAsync();
        var contact = Contact.Create(addresses, DateTime.UtcNow);
        db.Contacts.Add(contact);
        await db.SaveChangesAsync();
        return contact;
    }

    private async Task<AppDbContext> CreateDbAsync() =>
        await _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();

    private sealed class FakeEmailSender : ITelegramRegistrationEmailSender
    {
        public List<(string Email, string Code)> Sent { get; } = [];
        public Exception? Failure { get; set; }

        public Task SendCodeAsync(string email, string code, CancellationToken ct)
        {
            Sent.Add((email, code));
            if (Failure is not null) return Task.FromException(Failure);
            return Task.CompletedTask;
        }
    }
}
