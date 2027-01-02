using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Core.Subscriptions;
using PackCall.Infrastructure;
using PackCall.Operators;
using PackCall.Worker.Background;
using PackCall.Infrastructure.Repositories;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public sealed class TelegramSubscriberWorkerTests : PostgresTestBase
{
    private const long BotId = 777;
    private const long ChatId = 12345;

    [PostgresFact]
    public async Task SubscriberWaitsForReadyRouteAndSavesOffsets()
    {
        var transport = new FakeTransport();
        var email = new FakeEmailSender();
        var key = TelegramBotModule.RouteKey;
        var services = new ServiceCollection();
        services.AddSingleton(_provider!.GetRequiredService<IDbContextFactory<AppDbContext>>());
        services.AddScoped<ITelegramRegistrationRepository, TelegramRegistrationRepository>();
        services.AddSingleton<ITelegramRegistrationEmailSender>(email);
        services.AddScoped<TelegramRegistrationService>();
        services.AddKeyedSingleton<ITelegramRegistrationTransport>(key, transport);
        await using var provider = services.BuildServiceProvider();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["TELEGRAM_BOT_TOKEN"] = "123:test-marker"
        }).Build();
        var settings = TelegramOperatorTests.Parse("prod");
        var initializer = new TelegramWorkerInitializer(settings, configuration, (_, _) => Task.FromResult(BotId), null, key);
        var worker = new TelegramSubscriberWorker(provider, [initializer]);

        Assert.False(await worker.ProcessUpdatesOnceAsync(default));
        Assert.Empty(transport.Offsets);
        Assert.Equal(OperatorPreparationStatus.Ready, await initializer.TryPrepareAsync(default));
        transport.Updates = [new TelegramUpdate(41, ChatId, "user@example.test", true)];
        Assert.True(await worker.ProcessUpdatesOnceAsync(default));
        Assert.Equal([null], transport.Offsets);
        Assert.Single(email.Sent);
        Assert.Single(transport.Sent);
        Assert.Equal(41, await new TelegramRegistrationRepository(_provider!.GetRequiredService<IDbContextFactory<AppDbContext>>()).GetLastUpdateIdAsync(BotId, default));

        transport.Updates = [new TelegramUpdate(42, ChatId, email.Sent[0].Code, true)];
        await worker.ProcessUpdatesOnceAsync(default);
        Assert.Equal([null, 42L], transport.Offsets);
        await using var db = await _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        var contact = Assert.Single(db.Contacts.Include(row => row.Channels));
        Assert.Equal(2, contact.Channels.Count);
        Assert.Equal(42, await new TelegramRegistrationRepository(_provider!.GetRequiredService<IDbContextFactory<AppDbContext>>()).GetLastUpdateIdAsync(BotId, default));
    }

    [PostgresFact]
    public async Task PollingLockAllowsOneWorkerPerBotAndSeparatesBots()
    {
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var firstWorker = new TelegramRegistrationRepository(factory);
        var secondWorker = new TelegramRegistrationRepository(factory);
        await using var owner = await firstWorker.TryAcquirePollingLockAsync(BotId, default);

        Assert.NotNull(owner);
        Assert.Null(await secondWorker.TryAcquirePollingLockAsync(BotId, default));
        await using var otherBot = await secondWorker.TryAcquirePollingLockAsync(BotId + 1, default);
        Assert.NotNull(otherBot);
    }

    private sealed class FakeTransport : ITelegramRegistrationTransport
    {
        public IReadOnlyList<TelegramUpdate> Updates { get; set; } = [];
        public List<long?> Offsets { get; } = [];
        public List<(long ChatId, string Text)> Sent { get; } = [];

        public Task<IReadOnlyList<TelegramUpdate>> GetUpdatesAsync(Uri endpoint, long? offset, CancellationToken ct)
        {
            Offsets.Add(offset);
            return Task.FromResult(Updates);
        }

        public Task SendMessageAsync(Uri endpoint, long chatId, string text, CancellationToken ct)
        {
            Sent.Add((chatId, text));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeEmailSender : ITelegramRegistrationEmailSender
    {
        public List<(string Email, string Code)> Sent { get; } = [];
        public Task SendCodeAsync(string email, string code, CancellationToken ct)
        {
            Sent.Add((email, code));
            return Task.CompletedTask;
        }
    }
}
