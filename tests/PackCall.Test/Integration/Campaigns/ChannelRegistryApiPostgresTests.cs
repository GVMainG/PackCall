using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Channels;
using PackCall.Core.Exceptions;
using PackCall.Infrastructure;

namespace PackCall.Core.Test;

[Collection("ChannelRegistry")]
[Trait("Category", "Integration")]
[Trait("Module", "Channels")]
public sealed class ChannelRegistryApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task ChannelWith32CharacterNameAndNoOperatorIsVisibleAndCreatesDraft()
    {
        var name = "Probe" + new string('x', 26) + "🚀";
        var probe = new ProbeChannel(name);
        using var registration = ChannelRegistry.Register(probe);
        Assert.Same(probe, ChannelRegistry.Resolve(name));
        await using var app = await StartApiAsync(mapOpenApi: true);
        using var client = CreateClient(app);

        var apiChannels = await client.GetFromJsonAsync<string[]>("/api/channels");
        Assert.NotNull(apiChannels);
        Assert.Equal(ChannelRegistry.Names, apiChannels);
        Assert.Contains(name, apiChannels);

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
        var contactParameters = document.RootElement.GetProperty("paths").GetProperty("/api/contacts")
            .GetProperty("get").GetProperty("parameters").EnumerateArray()
            .Select(parameter => parameter.GetProperty("name").GetString()).ToArray();
        Assert.Contains("subscribed", contactParameters);
        Assert.Contains("botId", contactParameters);

        using var createdContact = await client.PostAsJsonAsync("/api/contacts", new
        {
            channels = new[] { new { channel = name, address = " 42 " } }
        });
        Assert.Equal(HttpStatusCode.Created, createdContact.StatusCode);
        var contact = await createdContact.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("42", contact.GetProperty("channels")[0].GetProperty("address").GetString());

        using var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Probe draft", messageText = "text", selection = "all", channels = new[] { name }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var campaign = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Draft", campaign.GetProperty("status").GetString());
        var campaignId = campaign.GetProperty("id").GetGuid();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(name, await db.CampaignChannels.Where(row => row.CampaignId == campaignId)
            .Select(row => row.Channel).SingleAsync());

        // Пробный канал не имеет отправителя: старт отклоняется, черновик сохраняется.
        using var started = await client.PostAsync($"/api/campaigns/{campaignId}/start", null);
        Assert.Equal(HttpStatusCode.Conflict, started.StatusCode);
        var problem = await started.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains(name, problem.GetProperty("detail").GetString());
    }

    [PostgresFact]
    public async Task FailedReplacementKeepsOriginalAddresses()
    {
        var boundaryAddress = new string('x', 254) + "🚀";
        using var registration = ChannelRegistry.Register(new ProbeChannel(normalize: address => address switch
        {
            "too-long" => boundaryAddress + "x",
            "empty" => "",
            "blank" => " \t",
            "nul" => "x\0y",
            "malformed" => new string('\uD800', 1),
            _ => boundaryAddress
        }));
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
        var createdContact = await created.Content.ReadFromJsonAsync<JsonElement>();
        var path = $"/api/contacts/{createdContact.GetProperty("id").GetGuid()}";
        var original = await client.GetFromJsonAsync<JsonElement>(path);
        var probeAddress = Assert.Single(original.GetProperty("channels").EnumerateArray(),
            entry => entry.GetProperty("channel").GetString() == "probe");
        Assert.Equal(boundaryAddress, probeAddress.GetProperty("address").GetString());

        var invalidSets = new[]
        {
            new[] { new { channel = "email", address = "new@example.com" }, new { channel = "telegram", address = "0" } },
            new[] { new { channel = "email", address = "new@example.com" }, new { channel = "email", address = "second@example.com" } },
            new[] { new { channel = "probe", address = "new" }, new { channel = "Probe", address = "other" } },
            new[] { new { channel = "probe", address = " " } },
            new[] { new { channel = "sms", address = "42" } },
            new[] { new { channel = "email", address = "new@example.com" }, new { channel = "probe", address = "too-long" } },
            new[] { new { channel = "probe", address = "empty" } },
            new[] { new { channel = "probe", address = "blank" } },
            new[] { new { channel = "probe", address = "nul" } },
            new[] { new { channel = "probe", address = "malformed" } }
        };
        foreach (var channels in invalidSets)
        {
            using var response = await client.PatchAsJsonAsync(path, new { channels });
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            var stored = await client.GetFromJsonAsync<JsonElement>(path);
            Assert.Equal(original.GetProperty("channels").GetRawText(), stored.GetProperty("channels").GetRawText());
            Assert.Equal(original.GetProperty("updatedAt").GetDateTimeOffset(), stored.GetProperty("updatedAt").GetDateTimeOffset());
        }
    }
}

// Пробный третий канал: живёт только в тестовой сборке и не поставляется.
internal sealed class ProbeChannel(string name = "probe", Func<string?, string>? normalize = null) : IChannel
{
    public string Name => name;
    public string? ValidateMessage(string text) => null;

    public string NormalizeAddress(string? address)
    {
        if (normalize is not null)
            return normalize(address);
        var value = address?.Trim() ?? "";
        if (value.Length == 0)
            throw new ContactValidationException("Укажите адрес пробного канала.");
        return value;
    }
}
