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
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using PackCall.Api.Controllers;
using PackCall.Core.Channels;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Operators.ProbeDemo;
using PackCall.Worker.Background;
using Serilog;

namespace PackCall.Core.Test;

// Проба расширения E08-REQ-25/26: канал и два оператора подключены только новыми файлами образцов.
// Эквиваленты SM-2 (снимок выборки) и SM-6 (остановка/устаревший результат) на пробном канале.
[Collection("ChannelRegistry")]
[Trait("Category", "Integration")]
[Trait("Module", "Probe")]
public sealed class ProbeChannelPostgresTests : PostgresTestBase
{
    private static readonly OperatorKey AlphaKey = new("probe-demo", "ProbeAlpha");
    private static readonly OperatorKey BetaKey = new("probe-demo", "ProbeBeta");
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    [PostgresFact]
    public async Task ProbeChannelAndBothOperators_AreDiscoveredAfterBuild()
    {
        await using var app = await StartProbeApiAsync();
        using var client = CreateClient(app);

        var channels = await client.GetFromJsonAsync<string[]>("/api/channels");
        Assert.NotNull(channels);
        Assert.Equal(ChannelRegistry.Names, channels);
        Assert.Contains("probe-demo", channels);
        var configured = app.Services.GetRequiredService<ConfiguredOperators>().Keys;
        Assert.Contains(AlphaKey, configured);
        Assert.Contains(BetaKey, configured);

        using var created = await client.PostAsJsonAsync("/api/contacts", new
        {
            channels = new[] { new { channel = "probe-demo", address = " Alpha-1 " } }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var contact = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("alpha-1", contact.GetProperty("channels")[0].GetProperty("address").GetString());

        foreach (var invalid in new[] { " ", "has space" })
        {
            using var rejected = await client.PostAsJsonAsync("/api/contacts", new
            {
                channels = new[] { new { channel = "probe-demo", address = invalid } }
            });
            Assert.Equal(HttpStatusCode.BadRequest, rejected.StatusCode);
        }
    }

    [PostgresFact]
    public async Task TwoCampaigns_ExplicitOperators_EachConfirmsItsDeliveries()
    {
        await using var app = await StartProbeApiAsync();
        using var client = CreateClient(app);
        var withProbe = await CreateContactAsync(client, ("probe-demo", "alpha-1"), ("email", "both@example.test"));
        var probeOnly = await CreateContactAsync(client, ("probe-demo", "beta-1"));
        await CreateContactAsync(client, ("email", "outside@example.test"));

        var alpha = await CreateCampaignAsync(client, "ProbeAlpha");
        var beta = await CreateCampaignAsync(client, "ProbeBeta");
        foreach (var id in new[] { alpha, beta })
        {
            using var started = await client.PostAsync($"/api/campaigns/{id}/start", null);
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        }
        Assert.Equal("ProbeAlpha", await ReadPinnedOperatorAsync(alpha));
        Assert.Equal("ProbeBeta", await ReadPinnedOperatorAsync(beta));

        await using var workerProvider = await BuildProbeWorkerProviderAsync();
        // Каждый модуль зарегистрировал собственный отправитель под ключом-парой.
        var alphaSender = Assert.IsType<ProbeSender>(workerProvider.GetRequiredKeyedService<IMessageSender>(AlphaKey));
        var betaSender = Assert.IsType<ProbeSender>(workerProvider.GetRequiredKeyedService<IMessageSender>(BetaKey));
        Assert.Equal("ProbeAlpha", alphaSender.OperatorName);
        Assert.Equal("ProbeBeta", betaSender.OperatorName);

        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(workerProvider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(FastOptions()), logger, new WorkerIdentity("worker-A"));
        using var deadline = new CancellationTokenSource(Timeout);
        await worker.StartAsync(deadline.Token);
        try
        {
            await WaitUntilAsync(async () =>
                await CampaignCompletedAsync(alpha, deadline.Token) && await CampaignCompletedAsync(beta, deadline.Token));
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(Timeout);
            await worker.StopAsync(shutdown.Token);
        }

        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deliveries = await db.Deliveries.AsNoTracking().OrderBy(d => d.Id).ToListAsync(deadline.Token);
        // Контакт без probe-demo-адреса не даёт доставку; по две доставки на кампанию, все Sent.
        Assert.Equal(4, deliveries.Count);
        Assert.All(deliveries, d =>
        {
            Assert.Equal("probe-demo", d.Channel);
            Assert.Equal(DeliveryStatus.Sent, d.DeliveryStatus);
            Assert.Equal(d.CampaignId == alpha ? "ProbeAlpha" : "ProbeBeta", d.Operator);
        });
        string[] expectedAddresses = ["alpha-1", "beta-1"];
        Assert.Equal(expectedAddresses, deliveries.Where(d => d.CampaignId == alpha)
            .Select(d => d.AddressSnapshot).Order().ToArray());
        Assert.Equal(expectedAddresses, deliveries.Where(d => d.CampaignId == beta)
            .Select(d => d.AddressSnapshot).Order().ToArray());
        Assert.Equal(2, await db.Deliveries.CountAsync(d => d.ContactId == withProbe, deadline.Token));
        Assert.Equal(2, await db.Deliveries.CountAsync(d => d.ContactId == probeOnly, deadline.Token));
        foreach (var delivery in deliveries)
            await AssertTerminal(delivery, success: true);
        Assert.Equal("ProbeAlpha", await ReadPinnedOperatorAsync(alpha));
        Assert.Equal("ProbeBeta", await ReadPinnedOperatorAsync(beta));
    }

    [PostgresFact]
    public async Task SnapshotSurvivesAddressPatch_NoExtraOrRepeatCalls()
    {
        await using var app = await StartProbeApiAsync();
        using var client = CreateClient(app);
        var both = await CreateContactAsync(client, ("probe-demo", "keep-1"), ("email", "keep@example.test"));
        var probeOnly = await CreateContactAsync(client, ("probe-demo", "keep-2"));
        var emailOnly = await CreateContactAsync(client, ("email", "later@example.test"));

        Guid id;
        using (var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Probe SM-2", messageText = "SM-2 message", selection = "contactIds",
            contactIds = new[] { both, probeOnly, emailOnly }, channels = new[] { "probe-demo" },
            operators = new[] { new { channel = "probe-demo", name = "ProbeAlpha" } }
        }))
        {
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var original = await ReadDraftAsync(db, id);
        Guid[] expectedContacts = [both, probeOnly];
        Assert.Equal(expectedContacts.Order().ToArray(), original.Select(d => d.ContactId).Order().ToArray());

        await PatchContactAsync(client, both, ("probe-demo", "changed-1"), ("email", "keep@example.test"));
        await PatchContactAsync(client, emailOnly, ("email", "later@example.test"), ("probe-demo", "added-1"));
        Assert.Equal(original.Select(Snapshot), (await ReadDraftAsync(db, id)).Select(Snapshot));

        var alphaFake = new FakeMessageSender();
        var betaFake = new FakeMessageSender();
        await using var workerProvider = await BuildProbeWorkerProviderAsync(alphaFake, betaFake);
        using var started = await client.PostAsync($"/api/campaigns/{id}/start", null);
        Assert.Equal(HttpStatusCode.OK, started.StatusCode);

        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(workerProvider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(FastOptions()), logger, new WorkerIdentity("worker-A"));
        using var deadline = new CancellationTokenSource(Timeout);
        await worker.StartAsync(deadline.Token);
        try
        {
            await WaitUntilAsync(async () => await CampaignCompletedAsync(id, deadline.Token));
        }
        finally
        {
            using var shutdown = new CancellationTokenSource(Timeout);
            await worker.StopAsync(shutdown.Token);
        }

        var calls = alphaFake.Requests;
        Assert.Equal(2, calls.Count);
        Assert.Equal(2, calls.Select(c => c.DeliveryId).Distinct().Count());
        Assert.Equal(original.OrderBy(d => d.Id).Select(d => d.Id), calls.OrderBy(c => c.DeliveryId).Select(c => c.DeliveryId));
        Assert.All(calls, call =>
        {
            Assert.Equal(id, call.CampaignId);
            Assert.Equal("probe-demo", call.Channel);
            Assert.Equal("SM-2 message", call.MessageText);
            Assert.Equal(original.Single(d => d.Id == call.DeliveryId).AddressSnapshot, call.Address);
        });
        Assert.Empty(betaFake.Requests);
        foreach (var delivery in original)
            await AssertTerminal(delivery, success: true);
    }

    [PostgresFact]
    public async Task WorkerStopAndExpiredLease_RecoverWithoutFalseTerminal()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocking = new FakeMessageSender
        {
            AsyncHandler = async (_, ct) => { entered.TrySetResult(); return await release.Task.WaitAsync(ct); }
        };
        await using var stoppedProvider = await BuildProbeWorkerProviderAsync(blocking);
        var (campaignId, deliveryId) = await CreateStartedProbeCampaignAsync(stoppedProvider);

        using var logger = new LoggerConfiguration().CreateLogger();
        using (var worker = new DeliveryWorker(stoppedProvider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(FastOptions()), logger, new WorkerIdentity("worker-A")))
        {
            using var deadline = new CancellationTokenSource(Timeout);
            await worker.StartAsync(deadline.Token);
            await entered.Task.WaitAsync(deadline.Token);
            await WaitUntilAsync(async () => (await ReadDelivery(deliveryId)).DeliveryStatus == DeliveryStatus.InProgress);
            using var shutdown = new CancellationTokenSource(Timeout);
            await worker.StopAsync(shutdown.Token);
        }

        // Неизвестный исход остановки не создаёт ложных Sent/Failed: терминальной записи нет.
        var afterStop = await ReadDelivery(deliveryId);
        Assert.Equal(DeliveryStatus.InProgress, afterStop.DeliveryStatus);
        Assert.Null(afterStop.CompletedAt);
        Assert.Equal(CampaignStatus.InProgress, await ReadCampaignStatusAsync(campaignId));
        Assert.DoesNotContain(JournalEntries(await Journal(deliveryId)), TerminalEntry);

        await ExpireLeaseAsync(stoppedProvider, deliveryId);
        await using var recoveredProvider = await BuildProbeWorkerProviderAsync();
        using (var worker = new DeliveryWorker(recoveredProvider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(FastOptions()), logger, new WorkerIdentity("worker-B")))
        {
            using var deadline = new CancellationTokenSource(Timeout);
            await worker.StartAsync(deadline.Token);
            try
            {
                await WaitUntilAsync(async () =>
                    (await ReadDelivery(deliveryId)).DeliveryStatus == DeliveryStatus.Sent &&
                    await CampaignCompletedAsync(campaignId, deadline.Token));
            }
            finally
            {
                using var shutdown = new CancellationTokenSource(Timeout);
                await worker.StopAsync(shutdown.Token);
            }
        }
        release.TrySetResult(SendResult.Success());

        var final = await ReadDelivery(deliveryId);
        Assert.Equal(DeliveryStatus.Sent, final.DeliveryStatus);
        Assert.Equal("ProbeAlpha", final.Operator);
        Assert.Null(final.WorkerId);
        Assert.Null(final.LockExpiresAt);
        Assert.NotNull(final.CompletedAt);
        var entries = JournalEntries(await Journal(deliveryId));
        (int, int, string?)[] expectedJournal = [(0, 1, null), (1, 0, null), (0, 1, null), (1, 2, "AcceptedByProvider")];
        Assert.Equal(expectedJournal, entries.Select(e => (e.Previous, e.New, e.Result)).ToArray());
        Assert.Equal("worker-B", entries.Single(TerminalEntry).WorkerId);
    }

    [PostgresFact]
    public async Task LateResultAfterRecapture_IsNotApplied()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var fake = new FakeMessageSender
        {
            AsyncHandler = (_, _) => { entered.TrySetResult(); return release.Task; }
        };
        await using var provider = await BuildProbeWorkerProviderAsync(fake);
        var (campaignId, deliveryId) = await CreateStartedProbeCampaignAsync(provider);

        await using var scope = provider.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var old = Assert.Single(await processor.CaptureBatchAsync(1, "old", Lease, default));
        Assert.Equal(deliveryId, old.Id);
        Assert.Equal("ProbeAlpha", old.Operator);
        using var observation = new ProcessingObservation();
        var late = processor.ProcessAsync(old, default);
        await entered.Task.WaitAsync(Timeout);

        await ExpireLeaseAsync(provider, deliveryId);
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(default));
        var next = Assert.Single(await processor.CaptureBatchAsync(1, "new", Lease, default));
        Assert.Equal(deliveryId, next.Id);
        fake.AsyncHandler = null;
        fake.Handler = _ => SendResult.Success();
        await processor.ProcessAsync(next, default);

        var before = Snapshot(await ReadDelivery(deliveryId));
        var journal = await Journal(deliveryId);
        release.SetResult(SendResult.Success());
        await late.WaitAsync(Timeout);
        Assert.Equal(Outcome.StaleResult, observation.Outcome);
        Assert.Equal(before, Snapshot(await ReadDelivery(deliveryId)));
        Assert.Equal(journal, await Journal(deliveryId));
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(deliveryId)).DeliveryStatus);
        Assert.Equal(CampaignStatus.Completed, await ReadCampaignStatusAsync(campaignId));
    }

    private static DeliveryWorkerOptions FastOptions() => new()
    {
        Parallelism = 1,
        BatchSize = 10,
        LockDuration = TimeSpan.FromSeconds(30),
        IdleDelay = TimeSpan.FromMilliseconds(20),
        RecoveryInterval = TimeSpan.FromMilliseconds(50),
        ErrorDelay = TimeSpan.FromMilliseconds(20)
    };

    // Хост API с оркестратором модулей: оба пробных оператора включены собственными флагами.
    private async Task<WebApplication> StartProbeApiAsync()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TEST_SENDER_MODE"] = null,
            ["Operators:ProbeAlpha:Enabled"] = "true",
            ["Operators:ProbeBeta:Enabled"] = "true"
        });
        builder.Services.AddStorage(_connectionString).AddCampaignManagement();
        await builder.Services.AddOperatorModules(builder.Configuration,
            PackCallConfiguration.ParseEnvironment(builder.Configuration), OperatorHostRole.Api);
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

    // Worker-провайдер с обнаруженными модулями; переданные отправители подменяют keyed-регистрации для учёта вызовов.
    private async Task<ServiceProvider> BuildProbeWorkerProviderAsync(FakeMessageSender? alpha = null, FakeMessageSender? beta = null)
    {
        var services = new ServiceCollection();
        services.AddStorage(_connectionString).AddDeliveryProcessing();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["Operators:ProbeAlpha:Enabled"] = "true",
            ["Operators:ProbeBeta:Enabled"] = "true"
        }).Build();
        await services.AddOperatorModules(configuration, PackCallConfiguration.ParseEnvironment(configuration), OperatorHostRole.Worker);
        if (alpha is not null)
        {
            services.RemoveAllKeyed<IMessageSender>(AlphaKey);
            services.AddKeyedSingleton<IMessageSender>(AlphaKey, alpha);
        }
        if (beta is not null)
        {
            services.RemoveAllKeyed<IMessageSender>(BetaKey);
            services.AddKeyedSingleton<IMessageSender>(BetaKey, beta);
        }
        services.AddScoped<ICampaignService, CampaignService>();
        return services.BuildServiceProvider();
    }

    private async Task<(Guid CampaignId, Guid DeliveryId)> CreateStartedProbeCampaignAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var contact = await contacts.CreateAsync(
            Contact.Create([("probe-demo", "sm6-1")], DateTime.UtcNow), default);
        var campaign = await campaigns.CreateCampaignAsync("Probe SM-6", "text", [contact.Id],
            ["probe-demo"], default, [("probe-demo", "ProbeAlpha")]);
        await campaigns.StartCampaignAsync(campaign.Id, default);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deliveryId = await db.Deliveries.AsNoTracking().Where(d => d.CampaignId == campaign.Id)
            .Select(d => d.Id).SingleAsync();
        return (campaign.Id, deliveryId);
    }

    private async Task ExpireLeaseAsync(ServiceProvider provider, Guid deliveryId)
    {
        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
    }

    private static async Task<Guid> CreateContactAsync(HttpClient client, params (string Channel, string Address)[] channels)
    {
        using var response = await client.PostAsJsonAsync("/api/contacts", new
        {
            channels = channels.Select(c => new { channel = c.Channel, address = c.Address }).ToArray()
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<Guid> CreateCampaignAsync(HttpClient client, string operatorName)
    {
        using var response = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = $"Probe {operatorName}", messageText = "probe message", selection = "all",
            channels = new[] { "probe-demo" },
            operators = new[] { new { channel = "probe-demo", name = operatorName } }
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task PatchContactAsync(HttpClient client, Guid contactId, params (string Channel, string Address)[] channels)
    {
        using var response = await client.PatchAsJsonAsync($"/api/contacts/{contactId}", new
        {
            channels = channels.Select(c => new { channel = c.Channel, address = c.Address }).ToArray()
        });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private async Task<string?> ReadPinnedOperatorAsync(Guid campaignId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.CampaignChannels.AsNoTracking()
            .Where(row => row.CampaignId == campaignId && row.Channel == "probe-demo")
            .Select(row => row.Operator).SingleAsync();
    }

    private async Task<CampaignStatus> ReadCampaignStatusAsync(Guid campaignId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Campaigns.AsNoTracking().Where(c => c.Id == campaignId).Select(c => c.Status).SingleAsync();
    }

    private async Task<bool> CampaignCompletedAsync(Guid campaignId, CancellationToken ct)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.Campaigns.AnyAsync(c => c.Id == campaignId && c.Status == CampaignStatus.Completed, ct);
    }

    private static async Task<Delivery[]> ReadDraftAsync(AppDbContext db, Guid campaignId)
    {
        Assert.Equal(CampaignStatus.Draft, await db.Campaigns.Where(c => c.Id == campaignId).Select(c => c.Status).SingleAsync());
        var rows = await db.Deliveries.AsNoTracking().Where(d => d.CampaignId == campaignId).OrderBy(d => d.Id).ToArrayAsync();
        Assert.All(rows, d => Assert.Equal(DeliveryStatus.Waiting, d.DeliveryStatus));
        return rows;
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> probe)
    {
        using var deadline = new CancellationTokenSource(Timeout);
        while (!await probe())
            await Task.Delay(25, deadline.Token);
    }

    private static (int Previous, int New, string? Result, string? WorkerId)[] JournalEntries(string journal)
    {
        using var document = JsonDocument.Parse(journal);
        return document.RootElement.EnumerateArray().Select(entry => (
            entry.GetProperty("previous_status").GetInt32(),
            entry.GetProperty("new_status").GetInt32(),
            entry.GetProperty("operator_result").ValueKind == JsonValueKind.Null ? null : entry.GetProperty("operator_result").GetString(),
            entry.GetProperty("worker_id").ValueKind == JsonValueKind.Null ? null : entry.GetProperty("worker_id").GetString()
        )).ToArray();
    }

    private static bool TerminalEntry((int Previous, int New, string? Result, string? WorkerId) entry) =>
        entry.New is 2 or -1;
}
