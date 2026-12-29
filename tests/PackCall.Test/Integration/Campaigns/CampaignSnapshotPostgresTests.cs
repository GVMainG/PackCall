using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Channels;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Repositorys;
using PackCall.Core.Services;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Collection("ChannelRegistry")]
[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class CampaignSnapshotPostgresTests : PostgresTestBase
{
    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CoreCreationChecksMessageRulesBeforeWriting(bool snapshotOnly)
    {
        var format = new FormatChannel();
        using var registration = ChannelRegistry.Register(format);
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = GetCampaignService(scope);
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var contact = await contacts.CreateAsync(Contact.Create(
            [(ContactChannel.Telegram, "42"), (ContactChannel.Email, "user@example.com"), (format.Name, "probe")],
            DateTime.UtcNow), default);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var telegramBoundary = new string('t', 4095) + "😀";
        var overBoundary = telegramBoundary + "t";
        var invalid = new (string Text, string[] Channels, string Reason)[]
        {
            (overBoundary, [ContactChannel.Telegram], "4096 символов"),
            (" \t", [ContactChannel.Email], "Укажите текст"),
            ("te\0xt", [ContactChannel.Email], "нулевой символ"),
            ("text" + new string('\uD800', 1), [ContactChannel.Email], "некорректные символы Unicode"),
            ("text", [format.Name, ContactChannel.Email, format.Name], FormatChannel.InvalidMessage)
        };
        foreach (var (messageText, channels, reason) in invalid)
        {
            var error = await Assert.ThrowsAsync<CampaignMessageValidationException>(() => CreateAsync(messageText, channels));
            Assert.Equal("messageText", error.ParamName);
            Assert.Contains(reason, error.Reason);
            await AssertEmptyCampaigns(db);
        }
        Assert.Equal(1, format.ValidationCount);

        var valid = new (string Text, string[] Channels)[]
        {
            (telegramBoundary, [ContactChannel.Telegram]),
            (overBoundary, [ContactChannel.Email]),
            ("[text] " + overBoundary, [format.Name, ContactChannel.Email, format.Name])
        };
        foreach (var (messageText, channels) in valid)
        {
            var id = await CreateAsync(messageText, channels);
            var campaign = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
            Assert.Equal(messageText, campaign.MessageText);
            Assert.Equal(snapshotOnly ? CampaignStatus.Forming : CampaignStatus.Draft, campaign.Status);
            Assert.Equal(contact.Id, await db.CampaignContacts.Where(row => row.CampaignId == id)
                .Select(row => row.ContactId).SingleAsync());
            var expectedChannels = channels.Distinct().Order(StringComparer.Ordinal).ToArray();
            var storedChannels = await db.CampaignChannels.Where(row => row.CampaignId == id).Select(row => row.Channel).ToArrayAsync();
            Assert.Equal(expectedChannels, storedChannels.Order(StringComparer.Ordinal));
            var deliveries = await db.Deliveries.AsNoTracking().Where(row => row.CampaignId == id).ToArrayAsync();
            Assert.Equal(snapshotOnly ? [] : expectedChannels, deliveries.Select(row => row.Channel).Order(StringComparer.Ordinal));
            Assert.All(deliveries, row => Assert.Equal(contact.Id, row.ContactId));
        }
        Assert.Equal(2, format.ValidationCount);

        async Task<Guid> CreateAsync(string messageText, string[] channels) =>
            snapshotOnly
                ? await campaigns.CreateCampaignSnapshotAsync("Test", messageText, [contact.Id], channels, default)
                : (await campaigns.CreateCampaignAsync("Test", messageText, [contact.Id], channels, default)).Id;
    }

    [PostgresFact]
    public async Task AllContactsSnapshotSurvivesNewContactAndAddressReplacement()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = GetCampaignService(scope);
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var email = await campaigns.CreateRecipientAsync("before@example.com", default);
        var telegram = await contacts.CreateAsync(Contact.Create([(ContactChannel.Telegram, "123")], DateTime.UtcNow), default);
        var existingCampaign = await campaigns.CreateCampaignAsync("Existing", "Text", null, [ContactChannel.Email], default);

        var id = await campaigns.CreateCampaignSnapshotAsync("All", "Text", null, [ContactChannel.Email], default);
        await using var observer = _provider!.CreateAsyncScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        await AssertSnapshot(db, id, [email.Id, telegram.Id], [ContactChannel.Email]);
        var existingDelivery = await db.Deliveries.AsNoTracking().SingleAsync(d => d.CampaignId == existingCampaign.Id);
        Assert.Equal("before@example.com", existingDelivery.AddressSnapshot);

        await campaigns.CreateRecipientAsync("new@example.com", default);
        var changed = await contacts.ReplaceAddressesAsync(email.Id, [(ContactChannel.Email, "after@example.com")], default);
        Assert.Equal("after@example.com", changed?.Email);

        await AssertSnapshot(db, id, [email.Id, telegram.Id], [ContactChannel.Email]);
        var persistedDelivery = await db.Deliveries.AsNoTracking().SingleAsync();
        Assert.Equal(existingDelivery.Id, persistedDelivery.Id);
        Assert.Equal(existingDelivery.AddressSnapshot, persistedDelivery.AddressSnapshot);
    }

    [PostgresFact]
    public async Task ExplicitSnapshotStoresOnlySelectedContactsAndDistinctChannels()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = GetCampaignService(scope);
        Assert.Same(scope.ServiceProvider.GetRequiredService<ICampaignService>(), campaigns);
        var chosen = await campaigns.CreateRecipientAsync("chosen@example.com", default);
        await campaigns.CreateRecipientAsync("excluded@example.com", default);

        var id = await campaigns.CreateCampaignSnapshotAsync("Explicit", "Text", [chosen.Id, chosen.Id],
            [ContactChannel.Telegram, ContactChannel.Email, ContactChannel.Telegram], default);

        await using var observer = _provider!.CreateAsyncScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        await AssertSnapshot(db, id, [chosen.Id], [ContactChannel.Email, ContactChannel.Telegram]);

        var reader = GetCampaignService(observer);
        Assert.Same(observer.ServiceProvider.GetRequiredService<ICampaignService>(), reader);
        Assert.NotSame(campaigns, reader);
        var persisted = (await reader.GetCampaignAsync(id, default))!;
        Assert.Equal("Explicit", persisted.Name);
        Assert.Equal("Text", persisted.MessageText);
        persisted.StatusFromFormingToDraft();
        var repository = observer.ServiceProvider.GetRequiredService<ICampaignRepository>();
        Assert.True(await repository.TryUpdateStatusAsync(persisted, CampaignStatus.Forming, default));
        await campaigns.UpdateCampaignAsync(id, "Edited", "Updated text", default);
        await AssertSnapshot(db, id, [chosen.Id], [ContactChannel.Email, ContactChannel.Telegram], CampaignStatus.Draft);
        Assert.True(await campaigns.DeleteCampaignAsync(id, default));
        await AssertEmptyCampaigns(db);
    }

    [PostgresFact]
    public async Task ExplicitSnapshotKeepsContactWithoutAddressInSelectedChannel()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = GetCampaignService(scope);
        var contact = await campaigns.CreateRecipientAsync("email-only@example.com", default);
        var id = await campaigns.CreateCampaignSnapshotAsync("Telegram", "Text", [contact.Id], [ContactChannel.Telegram], default);

        await using var observer = _provider!.CreateAsyncScope();
        await AssertSnapshot(observer.ServiceProvider.GetRequiredService<AppDbContext>(), id, [contact.Id], [ContactChannel.Telegram]);
    }

    [PostgresFact]
    public async Task AllContactsAllowsEmptyDirectory()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var id = await GetCampaignService(scope).CreateCampaignSnapshotAsync("Empty directory", "Text", null, [ContactChannel.Email], default);

        await using var observer = _provider!.CreateAsyncScope();
        await AssertSnapshot(observer.ServiceProvider.GetRequiredService<AppDbContext>(), id, [], [ContactChannel.Email]);
    }

    [PostgresFact]
    public async Task InvalidSelectionsLeaveNoCampaignData()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = GetCampaignService(scope);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var emptyContacts = await Assert.ThrowsAsync<ArgumentException>(() =>
            campaigns.CreateCampaignSnapshotAsync("Invalid", "Text", [], [ContactChannel.Email], default));
        Assert.Equal("contactIds", emptyContacts.ParamName);
        await AssertEmptyCampaigns(db);

        foreach (string?[] channels in new string?[][] { [], ["sms"], ["Email"], [null] })
        {
            var invalidChannels = await Assert.ThrowsAsync<ArgumentException>(() =>
                campaigns.CreateCampaignSnapshotAsync("Invalid", "Text", null, channels, default));
            Assert.Equal("channels", invalidChannels.ParamName);
            await AssertEmptyCampaigns(db);
        }
    }

    [PostgresFact]
    public async Task MissingExplicitContactRollsBackAndAllowsAnotherCreationInTheSameScope()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = GetCampaignService(scope);
        var contact = await campaigns.CreateRecipientAsync("found@example.com", default);
        var error = await Assert.ThrowsAsync<CampaignContactsNotFoundException>(() => campaigns.CreateCampaignSnapshotAsync(
            "Missing contact", "Text", [contact.Id, Guid.NewGuid()], [ContactChannel.Email, ContactChannel.Telegram], default));
        Assert.Equal("contactIds", error.ParamName);
        Assert.Contains("не найдены", error.Message);

        await using var observer = _provider!.CreateAsyncScope();
        var db = observer.ServiceProvider.GetRequiredService<AppDbContext>();
        await AssertEmptyCampaigns(db);
        var id = await campaigns.CreateCampaignSnapshotAsync("Valid", "Text", [contact.Id], [ContactChannel.Email], default);
        await AssertSnapshot(db, id, [contact.Id], [ContactChannel.Email]);
        Assert.Equal(1, await db.Campaigns.CountAsync());
    }

    private static async Task AssertSnapshot(AppDbContext db, Guid id, Guid[] contacts, string[] channels,
        CampaignStatus status = CampaignStatus.Forming)
    {
        Assert.Equal(status, await db.Campaigns.Where(c => c.Id == id).Select(c => c.Status).SingleAsync());
        var actualContacts = await db.CampaignContacts.Where(c => c.CampaignId == id).Select(c => c.ContactId).ToArrayAsync();
        Assert.Equal(contacts.Order(), actualContacts.Order());
        var actualChannels = await db.CampaignChannels.Where(c => c.CampaignId == id).Select(c => c.Channel).ToArrayAsync();
        Assert.Equal(channels.Order(StringComparer.Ordinal), actualChannels.Order(StringComparer.Ordinal));
        Assert.False(await db.Deliveries.AnyAsync(d => d.CampaignId == id));
    }
}
