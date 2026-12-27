using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Channels;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Collection("ChannelRegistry")]
[Trait("Category", "Integration")]
[Trait("Module", "Channels")]
public sealed class ChannelRegistryApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task ProbeChannelIsVisibleInApiOpenApiAndRegistryAndCreatesDraft()
    {
        using var registration = ChannelRegistry.Register(new ProbeChannel());
        await using var app = await StartApiAsync(mapOpenApi: true);
        using var client = CreateClient(app);

        var apiChannels = await client.GetFromJsonAsync<string[]>("/api/channels");
        Assert.NotNull(apiChannels);
        Assert.Equal(ChannelRegistry.Names, apiChannels);
        Assert.Contains("probe", apiChannels);

        using var document = JsonDocument.Parse(await client.GetStringAsync("/openapi/v1.json"));
        var enumValues = document.RootElement
            .GetProperty("components").GetProperty("schemas").GetProperty("CreateCampaignRequest")
            .GetProperty("properties").GetProperty("channels").GetProperty("items").GetProperty("enum");
        Assert.Equal(ChannelRegistry.Names, enumValues.EnumerateArray().Select(value => value.GetString()!).ToArray());
        // Оба перечисления каналов совпадают с реестром и GET /api/channels после расширения.
        var operatorEnum = document.RootElement
            .GetProperty("components").GetProperty("schemas").GetProperty("CampaignOperatorRequest")
            .GetProperty("properties").GetProperty("channel").GetProperty("enum");
        Assert.Equal(ChannelRegistry.Names, operatorEnum.EnumerateArray().Select(value => value.GetString()!).ToArray());

        using var createdContact = await client.PostAsJsonAsync("/api/contacts", new
        {
            channels = new[] { new { channel = "probe", address = " 42 " } }
        });
        Assert.Equal(HttpStatusCode.Created, createdContact.StatusCode);
        var contact = await createdContact.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("42", contact.GetProperty("channels")[0].GetProperty("address").GetString());

        using var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Probe draft", messageText = "text", selection = "all", channels = new[] { "probe" }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var campaign = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Draft", campaign.GetProperty("status").GetString());
        var campaignId = campaign.GetProperty("id").GetGuid();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("probe", await db.CampaignChannels.Where(row => row.CampaignId == campaignId)
            .Select(row => row.Channel).SingleAsync());

        // Пробный канал не имеет отправителя: старт отклоняется, черновик сохраняется.
        using var started = await client.PostAsync($"/api/campaigns/{campaignId}/start", null);
        Assert.Equal(HttpStatusCode.Conflict, started.StatusCode);
        var problem = await started.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("probe", problem.GetProperty("detail").GetString());
    }

    [PostgresFact]
    public async Task FailedReplacementKeepsOriginalAddresses()
    {
        using var registration = ChannelRegistry.Register(new ProbeChannel());
        await using var app = await StartApiAsync();
        using var client = CreateClient(app);
        using var created = await client.PostAsJsonAsync("/api/contacts", new
        {
            channels = new[]
            {
                new { channel = "email", address = "original@example.com" },
                new { channel = "telegram", address = "42" },
                new { channel = "probe", address = " 42 " }
            }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var original = await created.Content.ReadFromJsonAsync<JsonElement>();
        var contactId = original.GetProperty("id").GetGuid();

        var invalidSets = new object[]
        {
            new[] { new { channel = "email", address = "new@example.com" }, new { channel = "telegram", address = "0" } },
            new[] { new { channel = "email", address = "new@example.com" }, new { channel = "email", address = "second@example.com" } },
            new[] { new { channel = "probe", address = "new" }, new { channel = "Probe", address = "other" } },
            new[] { new { channel = "probe", address = " " } },
            new[] { new { channel = "sms", address = "42" } }
        };
        foreach (var channels in invalidSets)
        {
            using var response = await client.PatchAsJsonAsync($"/api/contacts/{contactId}", new { channels });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        var stored = await client.GetFromJsonAsync<JsonElement>($"/api/contacts/{contactId}");
        Assert.Equal(original.GetProperty("channels").GetRawText(), stored.GetProperty("channels").GetRawText());
    }
}

// Пробный третий канал: живёт только в тестовой сборке и не поставляется.
internal sealed class ProbeChannel : IChannel
{
    public string Name => "probe";
    public int? MaxMessageLength => null;

    public string NormalizeAddress(string? address)
    {
        var value = address?.Trim() ?? "";
        if (value.Length == 0)
            throw new ContactValidationException("Укажите адрес пробного канала.");
        return value;
    }
}
