using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Api.Models;
using PackCall.Core.Entities;
using PackCall.Core.Subscriptions;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Contacts")]
public sealed class ContactsSearchApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task SearchFindsContactByNameEmailAndChatId()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var anna = await CreateAsync(client, "Анна", ("email", "anna@example.com"), ("telegram", "42"));
        await CreateAsync(client, "Борис", ("email", "boris@example.com"));
        var maria = await CreateAsync(client, "Анна Мария", ("email", "maria@example.com"));
        var viktor = await CreateAsync(client, "Виктор", ("telegram", "43"));

        var byName = await SearchAsync(client, "анна");
        Assert.Equal(new[] { anna, maria }.Order(), byName.Items.Select(contact => contact.Id).Order());
        Assert.Equal(byName.Items.Select(contact => contact.Id).Order(),
            (await SearchAsync(client, "АННА")).Items.Select(contact => contact.Id).Order());
        Assert.Equal(byName.Items.Select(contact => contact.Id).Order(),
            (await SearchAsync(client, "  анна  ")).Items.Select(contact => contact.Id).Order());

        // Один и тот же контакт находится по каждому из его адресов.
        Assert.Equal(anna, Assert.Single((await SearchAsync(client, "anna@example.com")).Items).Id);
        Assert.Equal(anna, Assert.Single((await SearchAsync(client, "42")).Items).Id);
        var partial = await SearchAsync(client, "4");
        Assert.Equal(new[] { anna, viktor }.Order(), partial.Items.Select(contact => contact.Id).Order());
        Assert.Equal(4, (await SearchAsync(client, "")).TotalCount);
        Assert.Equal(4, (await SearchAsync(client, "   ")).TotalCount);
        Assert.Equal(0, (await SearchAsync(client, "нет такого")).TotalCount);
    }

    [PostgresFact]
    public async Task ChannelFilterCombinesWithSearchAndPagination()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var anna = await CreateAsync(client, "Анна", ("email", "anna@example.com"), ("telegram", "42"));
        var boris = await CreateAsync(client, "Борис", ("email", "boris@example.com"));
        var maria = await CreateAsync(client, "Мария", ("email", "maria@example.com"));
        var viktor = await CreateAsync(client, "Виктор", ("telegram", "43"));

        var telegram = await PageAsync(client, "channel=telegram");
        Assert.Equal(new[] { anna, viktor }.Order(), telegram.Items.Select(contact => contact.Id).Order());
        var emailIds = new[] { anna, boris, maria }.Order().ToArray();
        var email = await PageAsync(client, "channel=email&pageSize=1");
        Assert.Equal((3, 3), (email.TotalCount, email.TotalPages));
        Assert.Equal(emailIds[0], Assert.Single(email.Items).Id);
        var second = await PageAsync(client, "channel=email&pageSize=1&pageNumber=2");
        Assert.Equal(emailIds[1], Assert.Single(second.Items).Id);
        Assert.Equal(emailIds[2], Assert.Single((await PageAsync(client, "channel=email&pageSize=1&pageNumber=3")).Items).Id);

        Assert.Equal(anna, Assert.Single((await PageAsync(client, "channel=telegram&search=42")).Items).Id);
        // Поиск матчит любой адрес контакта; фильтр канала требует наличия канала у контакта.
        Assert.Equal(anna, Assert.Single((await PageAsync(client, "channel=email&search=42")).Items).Id);
        Assert.Equal(0, (await PageAsync(client, "channel=email&search=43")).TotalCount);
    }

    [PostgresFact]
    public async Task RejectsUnknownChannelAndOversizedSearch()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var unknown = await client.GetAsync("/api/contacts?channel=sms");
        await AssertProblemAsync(unknown, HttpStatusCode.BadRequest);
        using var wrongCase = await client.GetAsync("/api/contacts?channel=Email");
        await AssertProblemAsync(wrongCase, HttpStatusCode.BadRequest);
        using var oversized = await client.GetAsync("/api/contacts?search=" + new string('a', 256));
        await AssertProblemAsync(oversized, HttpStatusCode.BadRequest);
        using var missingFilter = await client.GetAsync("/api/contacts?botId=777");
        await AssertProblemAsync(missingFilter, HttpStatusCode.BadRequest);
        using var wrongBot = await client.GetAsync("/api/contacts?subscribed=true&botId=0");
        await AssertProblemAsync(wrongBot, HttpStatusCode.BadRequest);
    }

    [PostgresFact]
    public async Task SubscriptionFilterTracksBotAddressAndConfirmation()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var anna = await CreateAsync(client, "Анна", ("email", "anna@example.com"), ("telegram", "42"));
        var viktor = await CreateAsync(client, "Виктор", ("telegram", "43"));
        await CreateAsync(client, "Только Email", ("email", "email-only@example.com"));

        Assert.Equal(0, (await PageAsync(client, "subscribed=true")).TotalCount);
        Assert.Equal(new[] { anna, viktor }.Order(),
            (await PageAsync(client, "subscribed=false")).Items.Select(contact => contact.Id).Order());

        await using (var scope = _provider!.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var session = TelegramRegistrationSession.Create(777, 42);
            session.Confirm(anna, DateTime.UtcNow);
            db.TelegramRegistrationSessions.Add(session);
            await db.SaveChangesAsync();
        }
        Assert.Equal(anna, Assert.Single((await PageAsync(client, "subscribed=true")).Items).Id);
        Assert.Equal(viktor, Assert.Single((await PageAsync(client, "subscribed=false")).Items).Id);
        Assert.Equal(anna, Assert.Single((await PageAsync(client, "subscribed=true&botId=777")).Items).Id);
        Assert.Equal(0, (await PageAsync(client, "subscribed=true&botId=778")).TotalCount);
        Assert.Equal(new[] { anna, viktor }.Order(),
            (await PageAsync(client, "subscribed=false&botId=778")).Items.Select(contact => contact.Id).Order());

        using (var changed = await client.PatchAsJsonAsync($"/api/contacts/{anna}", new
        {
            channels = new[]
            {
                new { channel = "email", address = "anna@example.com" },
                new { channel = "telegram", address = "44" }
            }
        }))
            Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        Assert.Equal(0, (await PageAsync(client, "subscribed=true")).TotalCount);

        await using (var scope = _provider!.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlAsync($"UPDATE telegram_registration_sessions SET unsubscribed_at = clock_timestamp()");
        }
        Assert.Equal(0, (await PageAsync(client, "subscribed=true")).TotalCount);
        Assert.Equal(new[] { anna, viktor }.Order(),
            (await PageAsync(client, "subscribed=false")).Items.Select(contact => contact.Id).Order());
    }

    [PostgresFact]
    public async Task SearchTreatsLikeWildcardsLiterally()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var percent = await CreateAsync(client, null, ("email", "100%@example.com"));
        var underscore = await CreateAsync(client, null, ("email", "a_b@example.com"));
        await CreateAsync(client, null, ("email", "plain@example.com"));

        Assert.Equal(percent, Assert.Single((await SearchAsync(client, "100%")).Items).Id);
        Assert.Equal(percent, Assert.Single((await SearchAsync(client, "%")).Items).Id);
        Assert.Equal(underscore, Assert.Single((await SearchAsync(client, "a_b")).Items).Id);
        Assert.Equal(0, (await SearchAsync(client, "\\")).TotalCount);
    }

    private static async Task<Guid> CreateAsync(HttpClient client, string? displayName,
        params (string Channel, string Address)[] channels)
    {
        using var response = await client.PostAsJsonAsync("/api/contacts", new
        {
            displayName,
            channels = channels.Select(pair => new { channel = pair.Channel, address = pair.Address }).ToArray()
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ContactResponse>())!.Id;
    }

    private static Task<PageResponse<ContactResponse>> SearchAsync(HttpClient client, string search) =>
        PageAsync(client, "search=" + Uri.EscapeDataString(search));

    private static async Task<PageResponse<ContactResponse>> PageAsync(HttpClient client, string query)
    {
        var page = await client.GetFromJsonAsync<PageResponse<ContactResponse>>("/api/contacts?" + query);
        return page!;
    }

    private static async Task AssertProblemAsync(HttpResponseMessage response, HttpStatusCode status)
    {
        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((int)status, body.GetProperty("status").GetInt32());
    }
}
