using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using PackCall.Api.Models;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class CampaignReachApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task PlannedReachCountsContactOnceWithAnyAvailableChannel()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        var both = await CreateAsync(client, ("email", "reach-both@example.com"), ("telegram", "41"));
        var emailOnly = await CreateAsync(client, ("email", "reach-email@example.com"));
        var telegramOnly = await CreateAsync(client, ("telegram", "42"));

        using var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Охват", messageText = "Текст", selection = "contactIds",
            contactIds = new[] { both, emailOnly, telegramOnly }, channels = new[] { "email" }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var card = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}");
        var formation = card.GetProperty("formation");
        Assert.Equal(3, formation.GetProperty("selectedContactCount").GetInt64());
        Assert.Equal(2, formation.GetProperty("createdDeliveryCount").GetInt32());
        Assert.Equal(2, formation.GetProperty("plannedReachCount").GetInt64());
        Assert.Equal(1, formation.GetProperty("skippedDeliveryCount").GetInt64());
    }

    [PostgresFact]
    public async Task PlannedReachOfAllSelectionCountsContactsWithDeliveries()
    {
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        await CreateAsync(client, ("email", "reach-all@example.com"));
        await CreateAsync(client, ("telegram", "43"));

        using var created = await client.PostAsJsonAsync("/api/campaigns",
            new { name = "Охват all", messageText = "Текст", selection = "all", channels = new[] { "email" } });
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var formation = (await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{id}")).GetProperty("formation");
        Assert.Equal(2, formation.GetProperty("selectedContactCount").GetInt64());
        Assert.Equal(1, formation.GetProperty("plannedReachCount").GetInt64());
    }

    [PostgresFact]
    public async Task EnvironmentEndpointReturnsConfiguredValue()
    {
        var previous = Environment.GetEnvironmentVariable("PACKCALL_ENVIRONMENT");
        try
        {
            Environment.SetEnvironmentVariable("PACKCALL_ENVIRONMENT", "test");
            await using var app = await StartApiAsync();
            using var client = CreateClient(app);
            var body = await client.GetFromJsonAsync<JsonElement>("/api/environment");
            Assert.Equal("test", body.GetProperty("environment").GetString());

            Environment.SetEnvironmentVariable("PACKCALL_ENVIRONMENT", null);
            await using var unset = await StartApiAsync();
            using var unsetClient = CreateClient(unset);
            var unknown = await unsetClient.GetFromJsonAsync<JsonElement>("/api/environment");
            Assert.Equal("unknown", unknown.GetProperty("environment").GetString());
        }
        finally
        {
            Environment.SetEnvironmentVariable("PACKCALL_ENVIRONMENT", previous);
        }
    }

    private static async Task<Guid> CreateAsync(HttpClient client, params (string Channel, string Address)[] channels)
    {
        using var response = await client.PostAsJsonAsync("/api/contacts", new
        {
            channels = channels.Select(pair => new { channel = pair.Channel, address = pair.Address }).ToArray()
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ContactResponse>())!.Id;
    }
}
