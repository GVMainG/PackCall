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
using PackCall.Operators;
using Serilog;

namespace PackCall.Core.Test;

// Маршрут кампании на хосте с AddOperatorCatalog: явный выбор, неоднозначность, конкурентный старт.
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

    private static readonly (string Key, string? Value)[] MixedOperators =
    [
        .. BothEmails,
        ("Operators:telegram-bot:Enabled", "true"),
        ("TELEGRAM_API_BASE_URL", "http://localhost:12345")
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
    public async Task MixedCampaign_StartPreservesExplicitEmailAndPinsTelegram()
    {
        await using var app = await StartRouteApiAsync(MixedOperators);
        using var client = CreateClient(app);
        await CreateEmailContactAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var mixed = await contacts.CreateAsync(Contact.Create(
            [(ContactChannel.Email, "mixed@example.com"), (ContactChannel.Telegram, "12345")], DateTime.UtcNow), default);
        var id = await CreateCampaignAsync(client,
            new[] { new { channel = "email", name = "EmailMockAgnosticHttp" } }, ["email", "telegram"]);
        await contacts.ReplaceAddressesAsync(mixed.Id,
            [(ContactChannel.Email, "after@example.com"), (ContactChannel.Telegram, "67890")], default);

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var repository = scope.ServiceProvider.GetRequiredService<ICampaignRepository>();
        Assert.Equal([("email", "EmailMockAgnosticHttp"), ("telegram", null)], await repository.GetRoutesAsync(id, default));

        using var started = await client.PostAsync($"/api/campaigns/{id}/start", null);

        Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        Assert.Equal([("email", "EmailMockAgnosticHttp"), ("telegram", "telegram-bot")],
            await repository.GetRoutesAsync(id, default));
        var deliveries = await db.Deliveries.AsNoTracking().Where(row => row.CampaignId == id)
            .OrderBy(row => row.Channel).ThenBy(row => row.AddressSnapshot).ToArrayAsync();
        Assert.Collection(deliveries,
            email => Assert.Equal((mixed.Id, "email", "EmailMockAgnosticHttp", "mixed@example.com"),
                (email.ContactId, email.Channel, email.Operator, email.AddressSnapshot)),
            email => Assert.Equal(("email", "EmailMockAgnosticHttp", "user@example.com"),
                (email.Channel, email.Operator, email.AddressSnapshot)),
            telegram => Assert.Equal((mixed.Id, "telegram", "telegram-bot", "12345"),
                (telegram.ContactId, telegram.Channel, telegram.Operator, telegram.AddressSnapshot)));
    }

    [PostgresFact]
    public async Task ForeignOrUnknownPair_RejectedBeforeCreation()
    {
        await using var app = await StartRouteApiAsync(LocalEmail);
        using var client = CreateClient(app);
        await CreateEmailContactAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        // Причина каждой ошибки закреплена в errors.operators единого problem+json.
        var invalid = new (object Body, string Reason)[]
        {
            // Пара другого канала и неизвестное имя: 400 до создания кампании.
            (new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "email", name = "telegram-bot" } } },
                "Неизвестная пара оператора: 'email/telegram-bot'"),
            (new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "email", name = "NoSuchOperator" } } },
                "Неизвестная пара оператора: 'email/NoSuchOperator'"),
            (new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "telegram", name = "telegram-bot" } } },
                "отсутствует в channels"),
            (new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "sms", name = "operator" } } },
                "Допустимые каналы"),
            (new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "email", name = "EmailMockAgnostic" }, new { channel = "email", name = "EmailMockAgnostic" } } },
                "более одного раза"),
            (new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" },
                operators = new[] { new { channel = "email", name = " " } } },
                "Укажите имя оператора")
        };
        foreach (var (body, reason) in invalid)
        {
            using var response = await client.PostAsJsonAsync("/api/campaigns", body);
            Assert.Contains(reason, await AssertOperatorsProblemAsync(response));
            await AssertEmptyCampaigns(db);
        }
    }

    [PostgresFact]
    public async Task AmbiguousRoutes_RejectCreationAndStartWithoutDeliveries()
    {
        // Исторический режим оставляет выбор новой кампании неоднозначным.
        await using var app = await StartRouteApiAsync([.. BothEmails, ("TEST_SENDER_MODE", "http")]);
        using var client = CreateClient(app);
        await CreateEmailContactAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        using var ambiguous = await client.PostAsJsonAsync("/api/campaigns",
            new { name = "Route", messageText = "text", selection = "all", channels = new[] { "email" } });
        var creationReasons = await AssertOperatorsProblemAsync(ambiguous);
        Assert.Contains("EmailMockAgnostic,", creationReasons);
        Assert.Contains("EmailMockAgnosticHttp", creationReasons);
        Assert.Contains("Укажите оператора явно в поле operators", creationReasons);
        await AssertEmptyCampaigns(db);

        // Незакреплённый маршрут (легаси-состояние): неоднозначность при старте не меняет статус и доставки.
        var id = await CreateCampaignAsync(client, new[] { new { channel = "email", name = "EmailMockAgnostic" } });
        await db.Database.ExecuteSqlRawAsync("UPDATE campaign_channels SET operator = NULL");
        using var rejected = await client.PostAsync($"/api/campaigns/{id}/start", null);
        var startReasons = await AssertOperatorsProblemAsync(rejected);
        Assert.Contains("EmailMockAgnostic,", startReasons);
        Assert.Contains("EmailMockAgnosticHttp", startReasons);
        Assert.Contains("Обеспечьте единственный доступный маршрут", startReasons);
        Assert.DoesNotContain("Укажите оператора явно в поле operators", startReasons);
        var stored = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
        Assert.Equal(CampaignStatus.Draft, stored.Status);
        Assert.Null(stored.StartedAt);
        Assert.All(await db.Deliveries.AsNoTracking().Where(row => row.CampaignId == id).ToListAsync(),
            delivery => Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus));
    }

    // Второй модуль включён на другом хосте после создания: старт даёт подсказку операции без поля operators.
    [PostgresFact]
    public async Task AmbiguousStart_AfterSecondModuleEnabledOnAnotherHost_ReturnsStartHint()
    {
        await using var local = await StartRouteApiAsync(LocalEmail);
        using var localClient = CreateClient(local);
        await CreateEmailContactAsync();
        var id = await CreateCampaignAsync(localClient);
        Assert.Null(await ReadPinnedOperatorAsync(id));

        await using var both = await StartRouteApiAsync(BothEmails);
        using var bothClient = CreateClient(both);
        using var rejected = await bothClient.PostAsync($"/api/campaigns/{id}/start", null);

        var reasons = await AssertOperatorsProblemAsync(rejected);
        Assert.Contains("EmailMockAgnostic,", reasons);
        Assert.Contains("EmailMockAgnosticHttp", reasons);
        Assert.Contains("Обеспечьте единственный доступный маршрут", reasons);
        Assert.DoesNotContain("Укажите оператора явно в поле operators", reasons);
        Assert.Null(await ReadPinnedOperatorAsync(id));
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id);
        Assert.Equal(CampaignStatus.Draft, stored.Status);
        Assert.Null(stored.StartedAt);
        var delivery = await db.Deliveries.AsNoTracking().SingleAsync(row => row.CampaignId == id);
        Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus);
        Assert.Null(delivery.Operator);
    }

    [PostgresFact]
    public async Task ConcurrentStarts_PinRouteOnceAndLoserGetsConflict()
    {
        using var deadline = new CancellationTokenSource(Timeout);
        var ct = deadline.Token;
        // Победитель использует локальный Email из PostgresTestBase, проигравший выбирает HTTP.
        await using var app = await StartRouteApiAsync(HttpEmail);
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
        var delivery = await db.Deliveries.AsNoTracking().SingleAsync(row => row.CampaignId == id, ct);
        Assert.Equal(("EmailMockAgnostic", "user@example.com"), (delivery.Operator, delivery.AddressSnapshot));
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentStartAndPatch_PreservesSnapshotAndReturnsCommittedDetails(bool startFirst)
    {
        await using var app = await StartRouteApiAsync(MixedOperators);
        using var client = CreateClient(app);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var repository = scope.ServiceProvider.GetRequiredService<ICampaignRepository>();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var contact = await contacts.CreateAsync(Contact.Create(
            [(ContactChannel.Email, "mixed@example.com"), (ContactChannel.Telegram, "12345")], DateTime.UtcNow), default);
        var id = await CreateCampaignAsync(client,
            new[] { new { channel = "email", name = "EmailMockAgnosticHttp" } }, ["email", "telegram"]);
        await contacts.ReplaceAddressesAsync(contact.Id,
            [(ContactChannel.Email, "after@example.com"), (ContactChannel.Telegram, "67890")], default);

        using var deadline = new CancellationTokenSource(Timeout);
        var ct = deadline.Token;
        var draft = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id, ct);
        var expectedDeliveries = await ReadRaceDeliveriesAsync(db, id, ct);
        Assert.Collection(expectedDeliveries,
            email => Assert.Equal((contact.Id, "email", "EmailMockAgnosticHttp", "mixed@example.com", DeliveryStatus.Waiting),
                (email.ContactId, email.Channel, email.Operator, email.AddressSnapshot, email.DeliveryStatus)),
            telegram => Assert.Equal((contact.Id, "telegram", null, "12345", DeliveryStatus.Waiting),
                (telegram.ContactId, telegram.Channel, telegram.Operator, telegram.AddressSnapshot, telegram.DeliveryStatus)));
        expectedDeliveries[1].SetOperatorForTest("telegram-bot");
        const string editedName = "Edited route";
        const string editedText = "Edited text";

        Campaign? startedByWinner = null;
        IReadOnlyList<(string Channel, string? Operator)> startedRoutes = [];
        Guid[] startedContacts = [];
        string[] startedDeliveries = [];
        HttpResponseMessage response;
        await using (var transaction = await db.Database.BeginTransactionAsync(ct))
        {
            var winnerPid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            Task<HttpResponseMessage> competing;
            if (startFirst)
            {
                await campaigns.StartCampaignAsync(id, ct);
                startedByWinner = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id, ct);
                startedRoutes = await repository.GetRoutesAsync(id, ct);
                startedContacts = await ReadContactIdsAsync();
                startedDeliveries = (await ReadRaceDeliveriesAsync(db, id, ct)).Select(Snapshot).ToArray();
                competing = client.PatchAsJsonAsync($"/api/campaigns/{id}", new { name = editedName, messageText = editedText }, ct);
            }
            else
            {
                await campaigns.UpdateCampaignAsync(id, editedName, editedText, ct);
                competing = client.PostAsync($"/api/campaigns/{id}/start", null, ct);
            }

            await WaitForBlockedRequest(winnerPid, competing, ct);
            await transaction.CommitAsync(ct);
            response = await competing;
        }

        using (response)
        {
            Assert.Equal(startFirst ? HttpStatusCode.Conflict : HttpStatusCode.OK, response.StatusCode);
            var body = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
            if (startFirst)
            {
                Assert.Equal(409, body.GetProperty("status").GetInt32());
            }
            else
            {
                Assert.Equal("InProgress", body.GetProperty("status").GetString());
                Assert.Equal(editedName, body.GetProperty("name").GetString());
                Assert.Equal(editedText, body.GetProperty("messageText").GetString());
            }
        }

        var stored = await db.Campaigns.AsNoTracking().SingleAsync(row => row.Id == id, ct);
        Assert.Equal(CampaignStatus.InProgress, stored.Status);
        Assert.NotNull(stored.StartedAt);
        Assert.Equal(draft.CreatedAt, stored.CreatedAt);
        Assert.Null(stored.CompletedAt);
        Assert.Equal(startFirst ? draft.Name : editedName, stored.Name);
        Assert.Equal(startFirst ? draft.MessageText : editedText, stored.MessageText);
        var storedRoutes = await repository.GetRoutesAsync(id, ct);
        var storedContacts = await ReadContactIdsAsync();
        var storedDeliveries = (await ReadRaceDeliveriesAsync(db, id, ct)).Select(Snapshot).ToArray();
        if (startedByWinner is not null)
        {
            Assert.Equal(JsonSerializer.Serialize(startedByWinner), JsonSerializer.Serialize(stored));
            Assert.Equal(startedRoutes, storedRoutes);
            Assert.Equal(startedContacts, storedContacts);
            Assert.Equal(startedDeliveries, storedDeliveries);
        }

        Assert.Equal([("email", "EmailMockAgnosticHttp"), ("telegram", "telegram-bot")], storedRoutes);
        Assert.Equal([contact.Id], storedContacts);
        Assert.Equal(expectedDeliveries.Select(Snapshot), storedDeliveries);

        Task<Guid[]> ReadContactIdsAsync() => db.CampaignContacts.AsNoTracking()
            .Where(row => row.CampaignId == id).Select(row => row.ContactId).Order().ToArrayAsync(ct);
    }

    [PostgresFact]
    public async Task ConcurrentDeleteAndPatch_DeleteWinsAndPatchGetsNotFound()
    {
        await using var app = await StartRouteApiAsync(LocalEmail);
        using var client = CreateClient(app);
        var id = await CreateCampaignAsync(client);
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        using var deadline = new CancellationTokenSource(Timeout);
        var ct = deadline.Token;

        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        var winnerPid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
        Assert.True(await campaigns.DeleteCampaignAsync(id, ct));
        var competing = client.PatchAsJsonAsync($"/api/campaigns/{id}", new { name = "Deleted route" }, ct);
        await WaitForBlockedRequest(winnerPid, competing, ct);
        await transaction.CommitAsync(ct);

        using var response = await competing;
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.False(await db.Campaigns.AsNoTracking().AnyAsync(row => row.Id == id, ct));
    }

    private static Task<Delivery[]> ReadRaceDeliveriesAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        db.Deliveries.AsNoTracking().Where(row => row.CampaignId == id).OrderBy(row => row.Channel).ToArrayAsync(ct);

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
        var delivery = await db.Deliveries.AsNoTracking().SingleAsync(row => row.CampaignId == id);
        Assert.Equal(("EmailMockAgnosticHttp", "user@example.com", DeliveryStatus.Waiting),
            (delivery.Operator, delivery.AddressSnapshot, delivery.DeliveryStatus));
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
        Assert.Equal("application/problem+json", rejected.Content.Headers.ContentType?.MediaType);
        Assert.Contains("email", (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("detail").GetString());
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
            ["TEST_SENDER_MODE"] = null,
            ["Operators:telegram-bot:Enabled"] = "false",
            ["TELEGRAM_SEND_MODE"] = null,
            ["TELEGRAM_BOT_TOKEN"] = null,
            ["TELEGRAM_TEST_CHAT_ID"] = null
        };
        foreach (var (key, value) in settings)
            configuration[key] = value;
        builder.Configuration.AddInMemoryCollection(configuration);
        builder.Services.AddStorage(_connectionString).AddCampaignManagement();
        builder.Services.AddOperatorCatalog(builder.Configuration, PackCallConfiguration.ParseEnvironment(builder.Configuration));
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

    private static async Task<Guid> CreateCampaignAsync(HttpClient client, object? operators = null, string[]? channels = null)
    {
        using var response = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Route", messageText = "text", selection = "all", channels = channels ?? ["email"], operators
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

    // Единый формат ошибок выбора: 400 application/problem+json, причина под ключом operators.
    private static async Task<string> AssertOperatorsProblemAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var problem = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(400, problem.GetProperty("status").GetInt32());
        var field = problem.GetProperty("errors").EnumerateObject()
            .Single(entry => string.Equals(entry.Name, "operators", StringComparison.OrdinalIgnoreCase));
        return string.Join(" ", field.Value.EnumerateArray().Select(message => message.GetString()));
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
