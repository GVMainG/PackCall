using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Api.Controllers;
using PackCall.Core.Entities;
using PackCall.Core.Repositorys;
using PackCall.Core.Services;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Infrastructure.Sending;
using Serilog;

namespace PackCall.Core.Test;

// Маршрут кампании на хосте с AddOperatorModules: явный выбор, неоднозначность, конкурентный старт.
[Trait("Category", "Integration")]
[Trait("Module", "Campaigns")]
public sealed class CampaignRouteApiPostgresTests : PostgresTestBase
{
    private static readonly (string Key, string? Value)[] BothEmails =
    [
        ("Operators:EmailMockAgnostic:Enabled", "true"),
        ("Operators:EmailMockAgnosticHttp:Enabled", "true"),
        ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:12345")
    ];

    private static readonly (string Key, string? Value)[] LocalEmail =
    [
        ("Operators:EmailMockAgnostic:Enabled", "true")
    ];

    private static readonly (string Key, string? Value)[] HttpEmail =
    [
        ("Operators:EmailMockAgnosticHttp:Enabled", "true"),
        ("Operators:EmailMockAgnosticHttp:Url", "http://localhost:12345")
    ];

    [PostgresFact]
    public async Task TwoCampaigns_WithDifferentEmailOperators_StoreDifferentKeys()
    {
        await using var app = await StartRouteApiAsync(BothEmails);
        using var client = CreateClient(app);
        await CreateEmailContactAsync();

        var first = await CreateCampaignAsync(client, new[] { new { channel = "email", name = "EmailMockAgnostic" } });
        var second = await CreateCampaignAsync(client, new[] { new { channel = "email", name = "EmailMockAgnosticHttp" } });

        Assert.Equal("EmailMockAgnostic", await ReadPinnedOperatorAsync(first));
        Assert.Equal("EmailMockAgnosticHttp", await ReadPinnedOperatorAsync(second));
        foreach (var id in new[] { first, second })
        {
            using var started = await client.PostAsync($"/api/campaigns/{id}/start", null);
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
            Assert.Equal("InProgress", (await started.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        }
        Assert.Equal("EmailMockAgnostic", await ReadPinnedOperatorAsync(first));
        Assert.Equal("EmailMockAgnosticHttp", await ReadPinnedOperatorAsync(second));
    }

    [PostgresFact]
    public async Task ForeignOrUnknownPair_RejectedBeforeCreation()
    {
        await using var app = await StartRouteApiAsync(LocalEmail);
        using var client = CreateClient(app);
        await CreateEmailContactAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        var invalid = new object[]
        {
            // Пара другого канала и неизвестное имя: 400 до создания кампании.
            new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "email", name = "telegram-bot" } } },
            new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "email", name = "NoSuchOperator" } } },
            new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "telegram", name = "telegram-bot" } } },
            new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "sms", name = "operator" } } },
            new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "email", name = "EmailMockAgnostic" }, new { channel = "email", name = "EmailMockAgnostic" } } },
            new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "email", name = " " } } }
        };
        foreach (var body in invalid)
        {
            using var response = await client.PostAsJsonAsync("/api/campaigns", body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            await AssertEmptyCampaigns(db);
        }
    }

    [PostgresFact]
    public async Task AmbiguousRoutes_RejectCreationAndStartWithoutDeliveries()
    {
        await using var app = await StartRouteApiAsync(BothEmails);
        using var client = CreateClient(app);
        await CreateEmailContactAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        using var ambiguous = await client.PostAsJsonAsync("/api/campaigns",
            new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" } });
        Assert.Equal(HttpStatusCode.BadRequest, ambiguous.StatusCode);
        Assert.Equal("application/problem+json", ambiguous.Content.Headers.ContentType?.MediaType);
        var problem = await ambiguous.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("EmailMockAgnostic", problem.GetProperty("detail").GetString());
        Assert.Contains("EmailMockAgnosticHttp", problem.GetProperty("detail").GetString());
        await AssertEmptyCampaigns(db);

        // Незакреплённый маршрут (легаси-состояние): неоднозначность при старте не меняет статус и доставки.
        var id = await CreateCampaignAsync(client, new[] { new { channel = "email", name = "EmailMockAgnostic" } });
        await db.Database.ExecuteSqlRawAsync("UPDATE campaign_channels SET operator = NULL");
        using var rejected = await client.PostAsync($"/api/campaigns/{id}/start", null);
        Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        var stored = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
        Assert.Equal(CampaignStatus.Draft, stored.Status);
        Assert.Null(stored.StartedAt);
        Assert.All(await db.Deliveries.AsNoTracking().Where(row => row.CampaignId == id).ToListAsync(),
            delivery => Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus));
    }

    [PostgresFact]
    public async Task ConcurrentStarts_PinRouteOnceAndLoserGetsConflict()
    {
        using var deadline = new CancellationTokenSource(Timeout);
        var ct = deadline.Token;
        await using var app = await StartRouteApiAsync(LocalEmail);
        using var client = CreateClient(app);
        await CreateEmailContactAsync();
        var id = await CreateCampaignAsync(client);
        await using var scope = _provider!.CreateAsyncScope();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var winnerPid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
        var winner = await campaigns.StartCampaignAsync(id, ct);
        Assert.Equal(CampaignStatus.InProgress, winner.Status);
        var competing = client.PostAsync($"/api/campaigns/{id}/start", null, ct);
        await WaitForBlockedRequest(winnerPid, competing, ct);
        await transaction.CommitAsync(ct);

        using var response = await competing;
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("EmailMockAgnostic", await ReadPinnedOperatorAsync(id));
        Assert.Equal(CampaignStatus.InProgress,
            await db.Campaigns.AsNoTracking().Where(row => row.Id == id).Select(row => row.Status).SingleAsync(ct));
    }

    // Регрессия AB-BA deadlock: конкурентные старт незакреплённого черновика и удаление без барьера.
    [PostgresFact]
    public async Task ConcurrentStartAndDeleteWithoutBarrier_OnlyContractStatuses()
    {
        await using var app = await StartRouteApiAsync(LocalEmail);
        using var client = CreateClient(app);
        await CreateEmailContactAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        for (var round = 0; round < 10; round++)
        {
            var id = await CreateCampaignAsync(client);
            var startTask = client.PostAsync($"/api/campaigns/{id}/start", null);
            var deleteTask = client.DeleteAsync($"/api/campaigns/{id}");
            var responses = await Task.WhenAll(startTask, deleteTask);
            using var start = responses[0];
            using var delete = responses[1];

            // Никаких 500 и deadlock-исключений: только контрактные ответы.
            Assert.Contains((int)start.StatusCode, new[] { 200, 409, 404 });
            Assert.Contains((int)delete.StatusCode, new[] { 204, 409, 404 });
            if (delete.StatusCode == HttpStatusCode.NoContent)
            {
                Assert.Equal(HttpStatusCode.NotFound, start.StatusCode);
                Assert.False(await db.Campaigns.AsNoTracking().AnyAsync(row => row.Id == id));
            }
            else
            {
                Assert.Equal(HttpStatusCode.OK, start.StatusCode);
                Assert.Equal(HttpStatusCode.Conflict, delete.StatusCode);
                Assert.Equal(CampaignStatus.InProgress,
                    await db.Campaigns.AsNoTracking().Where(row => row.Id == id).Select(row => row.Status).SingleAsync());
                Assert.Equal("EmailMockAgnostic", await ReadPinnedOperatorAsync(id));
            }
        }
    }

    [PostgresFact]
    public async Task DisabledPinnedOperator_StartReturns409WithoutSubstitution()
    {
        await using var both = await StartRouteApiAsync(BothEmails);
        using var bothClient = CreateClient(both);
        await CreateEmailContactAsync();
        var id = await CreateCampaignAsync(bothClient, new[] { new { channel = "email", name = "EmailMockAgnosticHttp" } });

        await using var localOnly = await StartRouteApiAsync(LocalEmail);
        using var client = CreateClient(localOnly);
        using var rejected = await client.PostAsync($"/api/campaigns/{id}/start", null);

        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        Assert.Contains("email", (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
        Assert.Equal("EmailMockAgnosticHttp", await ReadPinnedOperatorAsync(id));
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
        Assert.Equal(CampaignStatus.Draft, stored.Status);
        Assert.Null(stored.StartedAt);
    }

    [PostgresFact]
    public async Task PauseResume_AfterSettingsChange_KeepPinnedRoute()
    {
        await using var first = await StartRouteApiAsync(LocalEmail);
        using var firstClient = CreateClient(first);
        await CreateEmailContactAsync();
        var id = await CreateCampaignAsync(firstClient);
        using var started = await firstClient.PostAsync($"/api/campaigns/{id}/start", null);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.Equal("EmailMockAgnostic", await ReadPinnedOperatorAsync(id));
        using var paused = await firstClient.PostAsync($"/api/campaigns/{id}/pause", null);
        Assert.Equal(HttpStatusCode.OK, paused.StatusCode);

        await using var second = await StartRouteApiAsync(HttpEmail);
        using var secondClient = CreateClient(second);
        using var resumed = await secondClient.PostAsync($"/api/campaigns/{id}/resume", null);

        Assert.Equal(HttpStatusCode.OK, resumed.StatusCode);
        Assert.Equal("InProgress", (await resumed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("status").GetString());
        Assert.Equal("EmailMockAgnostic", await ReadPinnedOperatorAsync(id));
    }

    [PostgresFact]
    public async Task ZeroEnabledOperators_DraftAllowedAndStartRejected()
    {
        await using var app = await StartRouteApiAsync();
        using var client = CreateClient(app);
        await CreateEmailContactAsync();

        var id = await CreateCampaignAsync(client);

        using var rejected = await client.PostAsync($"/api/campaigns/{id}/start", null);
        Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
        Assert.Null(await ReadPinnedOperatorAsync(id));
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(CampaignStatus.Draft,
            await db.Campaigns.AsNoTracking().Where(row => row.Id == id).Select(row => row.Status).SingleAsync());
    }

    [PostgresFact]
    public async Task LegacyRequest_SingleEnabledOperator_PinsExpectedRouteOnStart()
    {
        await using var app = await StartRouteApiAsync(LocalEmail);
        using var client = CreateClient(app);
        await CreateEmailContactAsync();

        var id = await CreateCampaignAsync(client);
        Assert.Null(await ReadPinnedOperatorAsync(id));

        using var started = await client.PostAsync($"/api/campaigns/{id}/start", null);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.Equal("EmailMockAgnostic", await ReadPinnedOperatorAsync(id));
    }

    // Хост с оркестратором модулей; legacy-переключатель окружения не должен включать модули неявно.
    private async Task<WebApplication> StartRouteApiAsync(params (string Key, string? Value)[] settings)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        var configuration = new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TEST_SENDER_MODE"] = null
        };
        foreach (var (key, value) in settings)
            configuration[key] = value;
        builder.Configuration.AddInMemoryCollection(configuration);
        builder.Services.AddStorage(_connectionString).AddCampaignManagement();
        await builder.Services.AddOperatorModules(builder.Configuration, OperatorHostRole.Api);
        builder.Services.AddSingleton<ILogger>(Log.Logger);
        builder.Services.AddControllers().AddApplicationPart(typeof(ContactsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddProblemDetails();
        var handler = typeof(ContactsController).Assembly.GetType(
            "PackCall.Api.Middleware.ApiExceptionHandler", throwOnError: true)!;
        builder.Services.AddSingleton(typeof(IExceptionHandler), handler);
        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private async Task CreateEmailContactAsync()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        await contacts.CreateAsync(Contact.Create([(ContactChannel.Email, "user@example.com")], DateTime.UtcNow), default);
    }

    private static async Task<Guid> CreateCampaignAsync(HttpClient client, object? operators = null)
    {
        using var response = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Route", messageText = "text", selection = "all", channels = new[] { "email" }, operators
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private async Task<string?> ReadPinnedOperatorAsync(Guid campaignId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.CampaignChannels.AsNoTracking()
            .Where(row => row.CampaignId == campaignId && row.Channel == "email")
            .Select(row => row.Operator).SingleAsync();
    }

    private async Task WaitForBlockedRequest(int winnerPid, Task competingRequest, CancellationToken ct)
    {
        await using var observer = new NpgsqlConnection(_connectionString);
        await observer.OpenAsync(ct);
        await using var waiting = new NpgsqlCommand("""
            SELECT EXISTS (SELECT FROM pg_stat_activity WHERE @winner = ANY(pg_blocking_pids(pid)))
            """, observer);
        waiting.Parameters.AddWithValue("winner", winnerPid);
        while (!(bool)(await waiting.ExecuteScalarAsync(ct))!)
        {
            Assert.False(competingRequest.IsCompleted);
            await Task.Delay(10, ct);
        }
    }
}
