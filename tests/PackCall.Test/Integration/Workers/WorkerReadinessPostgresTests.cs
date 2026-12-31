using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Services;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Operators.Telegram.TelegramBot;
using PackCall.Worker.Background;
using Serilog;

namespace PackCall.Core.Test;

// E09-REQ-19/20: реальные SchemaGate, маркер PostgreSQL, ожидающая доставка и порядок подготовки Worker.
[Trait("Category", "Integration")]
[Trait("Module", "Workers")]
public sealed class WorkerReadinessPostgresTests : PostgresTestBase
{
    private static readonly OperatorKey LocalKey = new(ContactChannel.Email, "EmailMockAgnostic");
    private static readonly OperatorKey HttpKey = new(ContactChannel.Email, "EmailMockAgnosticHttp");
    private static readonly OperatorKey TelegramKey = new(ContactChannel.Telegram, "telegram-bot");
    private static readonly TimeSpan QuotaInterval = TimeSpan.FromMilliseconds(33.5);

    [PostgresFact]
    public async Task ForeignMarkerStopsBeforeTelegramInitializersAndLeavesWaitingDeliveryUntouched()
    {
        await PrepareSchemaGateAsync("test");
        var campaignId = await CreateStartedCampaignAsync();
        var deliveryId = await DeliveryIdAsync(campaignId);
        var beforeDelivery = await ReadDelivery(deliveryId);
        var beforeJournal = await Journal(deliveryId);
        var probe = new ReadinessProbe();
        var getMeCalls = 0;
        IOperatorModule[] modules =
        [
            new TelegramBotModule((_, _) =>
            {
                Interlocked.Increment(ref getMeCalls);
                return Task.FromResult(777L);
            })
        ];
        using var host = await BuildHostAsync(ProdTelegramConfig(), PackCallEnvironment.Prod, modules,
            afterOperators: services =>
                services.AddKeyedSingleton<IWorkerOperatorInitializer>(TelegramKey, new ReadyObserver(probe)),
            configureServices: services => AddProbe(services, probe));

        var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => host.StartAsync());

        Assert.Contains("Database environment marker is 'test'", error.Message);
        Assert.Contains("PACKCALL_ENVIRONMENT is 'prod'", error.Message);
        Assert.Equal(0, Volatile.Read(ref getMeCalls));
        Assert.Equal(0, probe.Count("pair-ready"));
        Assert.Equal(0, probe.Count("capture-enter"));
        Assert.Equal(0, probe.Count("recovery"));
        Assert.Equal(Snapshot(beforeDelivery), Snapshot(await ReadDelivery(deliveryId)));
        Assert.Equal(beforeJournal, await Journal(deliveryId));
        await StopQuietlyAsync(host);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TelegramReadinessDoesNotBlockEmailOrRecovery(bool rejected)
    {
        await PrepareSchemaGateAsync("test");
        var telegramId = await SeedTelegramDeliveryAsync("99999");
        var emailId = await DeliveryIdAsync(await CreateStartedCampaignAsync());
        await using (var db = await _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync())
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE deliveries SET delivery_status = {(int)DeliveryStatus.InProgress}, worker_id = 'stopped-worker',
                    lock_expires_at = clock_timestamp() - interval '1 second'
                WHERE id = {emailId}
                """);

        var probe = new ReadinessProbe();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var getMeCalls = 0;
        var sendCalls = 0;
        await using var server = await OperatorServer.Start(async context =>
        {
            Interlocked.Increment(ref sendCalls);
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"ok":true,"result":{"message_id":1,"chat":{"id":99999}}}""");
        });
        IOperatorModule[] modules =
        [
            new PackCall.Operators.Email.EmailMockAgnostic.EmailMockAgnosticModule(),
            new TelegramBotModule(async (_, ct) =>
            {
                if (Interlocked.Increment(ref getMeCalls) > 1)
                    return 777L;
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                throw new PackCallConfigurationException(rejected
                    ? TelegramSender.TokenRejected
                    : "TelegramGetMeFailed");
            })
        ];
        var configuration = Config(PackCallEnvironment.Test, ("Operators:EmailMockAgnostic:Enabled", "true"),
            ("Operators:telegram-bot:Enabled", "true"), ("TELEGRAM_API_BASE_URL", server.Url.ToString()));
        using var host = await BuildHostAsync(configuration, PackCallEnvironment.Test, modules,
            configureServices: services => AddProbe(services, probe));

        await host.StartAsync().WaitAsync(Timeout);
        await entered.Task.WaitAsync(Timeout);
        await WaitUntilAsync(async () => await DeliveryStatusAsync(emailId) == DeliveryStatus.Sent, Timeout);
        Assert.True(probe.Count("recovery") > 0);
        Assert.Equal(DeliveryStatus.Waiting, await DeliveryStatusAsync(telegramId));
        Assert.Equal(0, Volatile.Read(ref sendCalls));
        release.TrySetResult();

        if (rejected)
        {
            var readiness = host.Services.GetServices<IHostedService>().OfType<WorkerReadinessGate>().Single();
            await readiness.ExecuteTask!.WaitAsync(Timeout);
            Assert.Equal(1, Volatile.Read(ref getMeCalls));
            Assert.Equal(DeliveryStatus.Waiting, await DeliveryStatusAsync(telegramId));
            Assert.Equal(0, Volatile.Read(ref sendCalls));
        }
        else
        {
            await WaitUntilAsync(async () => await DeliveryStatusAsync(telegramId) == DeliveryStatus.Sent, Timeout);
            Assert.Equal(2, Volatile.Read(ref getMeCalls));
            Assert.Equal(1, Volatile.Read(ref sendCalls));
        }
        await StopQuietlyAsync(host);
    }

    [PostgresFact]
    public async Task SuccessfulGetMeOrdersReadinessThenCaptureAndSetsQuotaForBothTelegramKeysBeforeProcessing()
    {
        await PrepareSchemaGateAsync("prod");
        var deliveryId = await SeedTelegramDeliveryAsync("99999");
        var probe = new ReadinessProbe
        {
            CaptureGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
        };
        var quota = new RecordingQuotaStore();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var getMeCalls = 0;
        IOperatorModule[] modules =
        [
            new TelegramBotModule(async (_, ct) =>
            {
                Interlocked.Increment(ref getMeCalls);
                probe.Record("getme-enter");
                entered.TrySetResult();
                await release.Task.WaitAsync(ct);
                probe.Record("getme-success");
                return 777L;
            })
        ];
        using var host = await BuildHostAsync(ProdTelegramConfig(), PackCallEnvironment.Prod, modules,
            afterOperators: services =>
                services.AddKeyedSingleton<IWorkerOperatorInitializer>(TelegramKey, new ReadyObserver(probe)),
            beforeGate: services => services.AddSingleton<IHostedService>(new SchemaReadyObserver(probe)),
            configureServices: services =>
            {
                services.AddSingleton<ISendQuotaStore>(quota);
                AddProbe(services, probe);
            });

        await host.StartAsync().WaitAsync(Timeout);
        await entered.Task.WaitAsync(Timeout);
        await WaitUntilAsync(() => Task.FromResult(probe.Count("recovery") > 0), Timeout);
        Assert.Equal(0, probe.Count("pair-ready"));
        Assert.Equal(0, probe.Count("capture"));
        Assert.Equal(DeliveryStatus.Waiting, await DeliveryStatusAsync(deliveryId));
        release.TrySetResult();
        await WaitUntilAsync(() => Task.FromResult(probe.Count("pair-ready") == 1), Timeout);

        Assert.Equal(1, Volatile.Read(ref getMeCalls));
        Assert.True(probe.IndexOf("schema-ready") >= 0);
        Assert.True(probe.IndexOf("getme-enter") > probe.IndexOf("schema-ready"));
        Assert.True(probe.IndexOf("getme-success") > probe.IndexOf("getme-enter"));
        Assert.True(probe.IndexOf("pair-ready") > probe.IndexOf("getme-success"));
        Assert.Equal(0, probe.Count("capture"));

        var pairSender = Assert.IsType<TelegramSender>(host.Services.GetRequiredKeyedService<IMessageSender>(TelegramKey));
        var channelSender = Assert.IsType<TelegramSender>(
            host.Services.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram));
        Assert.NotSame(pairSender, channelSender);
        var allowed = new SendRequest(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            ContactChannel.Telegram, "12345", "text");
        await Assert.ThrowsAsync<StopAfterQuotaWait>(() => pairSender.SendAsync(allowed, default));
        await Assert.ThrowsAsync<StopAfterQuotaWait>(() => channelSender.SendAsync(allowed, default));
        var waits = quota.Waits;
        Assert.Equal(2, waits.Count);
        Assert.All(waits, wait =>
        {
            Assert.Equal(777L, wait.QuotaId);
            Assert.Equal(QuotaInterval, wait.Interval);
        });
        Assert.Empty(quota.Pauses);
        Assert.Equal(0, probe.Count("capture"));

        probe.CaptureGate!.TrySetResult();
        await WaitUntilAsync(async () => await DeliveryStatusAsync(deliveryId) == DeliveryStatus.Failed, Timeout);

        Assert.Equal(1, probe.Count("capture"));
        Assert.True(probe.IndexOf("capture") > probe.IndexOf("pair-ready"));
        var stored = await ReadDelivery(deliveryId);
        Assert.Equal(DeliveryStatus.Failed, stored.DeliveryStatus);
        Assert.Null(stored.WorkerId);
        Assert.NotNull(stored.CompletedAt);
        using var journal = JsonDocument.Parse(await Journal(deliveryId));
        Assert.Contains(journal.RootElement.EnumerateArray(), entry =>
            entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Failed
            && entry.GetProperty("operator_result").GetString() == "TelegramChatNotAllowed");
        // Запрещённый чат не дошёл до квоты и HTTP: реальной отправки не было.
        Assert.Equal(2, quota.Waits.Count);
        await host.StopAsync().WaitAsync(Timeout);
    }

    [PostgresFact]
    public async Task RejectedRegistrationLeavesWaitingDeliveryAndCorrectedWorkerProcessesIt()
    {
        await PrepareSchemaGateAsync("test");
        var campaignId = await CreateStartedCampaignAsync();
        var deliveryId = await DeliveryIdAsync(campaignId);
        var beforeDelivery = await ReadDelivery(deliveryId);
        Assert.Equal("EmailMockAgnostic", beforeDelivery.Operator);
        var beforeJournal = await Journal(deliveryId);
        var configuration = TestEmailConfig();

        var missingProbe = new ReadinessProbe();
        using (var missingHost = await BuildHostAsync(configuration, PackCallEnvironment.Test, null,
            afterOperators: services => services.RemoveAllKeyed<IMessageSender>(LocalKey),
            configureServices: services => AddProbe(services, missingProbe)))
        {
            var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => missingHost.StartAsync());
            Assert.Contains("email/EmailMockAgnostic", error.Message);
            await StopQuietlyAsync(missingHost);
        }
        Assert.Equal(0, missingProbe.Count("capture-enter"));
        Assert.Equal(0, missingProbe.Count("recovery"));
        Assert.Equal(Snapshot(beforeDelivery), Snapshot(await ReadDelivery(deliveryId)));
        Assert.Equal(beforeJournal, await Journal(deliveryId));

        var duplicateProbe = new ReadinessProbe();
        using (var duplicateHost = await BuildHostAsync(configuration, PackCallEnvironment.Test, null,
            afterOperators: services => services.AddKeyedSingleton<IMessageSender>(LocalKey, new FakeMessageSender()),
            configureServices: services => AddProbe(services, duplicateProbe)))
        {
            var error = await Assert.ThrowsAsync<PackCallConfigurationException>(() => duplicateHost.StartAsync());
            Assert.Contains("email/EmailMockAgnostic", error.Message);
            Assert.Contains("2", error.Message);
            await StopQuietlyAsync(duplicateHost);
        }
        Assert.Equal(0, duplicateProbe.Count("capture-enter"));
        Assert.Equal(0, duplicateProbe.Count("recovery"));
        Assert.Equal(Snapshot(beforeDelivery), Snapshot(await ReadDelivery(deliveryId)));
        Assert.Equal(beforeJournal, await Journal(deliveryId));

        var chosen = new FakeMessageSender();
        var fixedProbe = new ReadinessProbe();
        using var fixedHost = await BuildHostAsync(configuration, PackCallEnvironment.Test, null,
            afterOperators: services =>
            {
                services.RemoveAllKeyed<IMessageSender>(LocalKey);
                services.AddKeyedSingleton<IMessageSender>(LocalKey, chosen);
            },
            configureServices: services => AddProbe(services, fixedProbe));
        await fixedHost.StartAsync().WaitAsync(Timeout);
        await WaitUntilAsync(async () => await DeliveryStatusAsync(deliveryId) == DeliveryStatus.Sent, Timeout);

        var stored = await ReadDelivery(deliveryId);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Null(stored.WorkerId);
        var request = Assert.Single(chosen.Requests);
        Assert.Equal(deliveryId, request.DeliveryId);
        using var journal = JsonDocument.Parse(await Journal(deliveryId));
        Assert.Contains(journal.RootElement.EnumerateArray(), entry =>
            entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Sent);
        Assert.Equal(1, fixedProbe.Count("capture"));
        await fixedHost.StopAsync().WaitAsync(Timeout);
    }

    // E09-REQ-31: после смены конфигурации старую доставку обслуживает только исходный Email-модуль.
    [PostgresTheory]
    [InlineData("inprocess")]
    [InlineData("http")]
    public async Task LegacyEmailWaitsForOriginalOperatorAcrossWorkerRestarts(string originalMode)
    {
        const string restoredWorker = "legacy-restored-worker";
        var usesHttp = originalMode == "http";
        await PrepareSchemaGateAsync("test");
        var campaignId = await CreateStartedCampaignAsync();
        var deliveryId = await DeliveryIdAsync(campaignId);
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deliveries = db.Deliveries.Where(row => row.Id == deliveryId);
        var routes = db.CampaignChannels.Where(row => row.CampaignId == campaignId);
        Assert.Equal(1, await deliveries.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Operator, (string?)null)));
        Assert.Equal(1, await routes.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Operator, (string?)null)));

        var original = await ReadDelivery(deliveryId);
        Assert.Equal(DeliveryStatus.Waiting, original.DeliveryStatus);
        Assert.Null(original.WorkerId);
        Assert.Null(original.LockExpiresAt);
        Assert.Null(original.Operator);
        var originalJournal = await Journal(deliveryId);
        var localCalls = 0;
        var httpCalls = new ConcurrentQueue<(string Method, string? Path, JsonElement Body)>();
        await using var server = await OperatorServer.Start(async context =>
        {
            using var request = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
            httpCalls.Enqueue((context.Request.Method, context.Request.Path.Value, request.RootElement.Clone()));
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("""{"result":"accepted","code":"AcceptedByProvider"}""", context.RequestAborted);
        });

        await CheckIdleWorkerAsync(EmailConfig(mode: null, localEnabled: !usesHttp, httpEnabled: usesHttp),
            "legacy-unknown-worker", usesHttp ? HttpKey : LocalKey);
        await CheckIdleWorkerAsync(EmailConfig(originalMode, localEnabled: usesHttp, httpEnabled: !usesHttp),
            "legacy-alternative-worker", usesHttp ? LocalKey : HttpKey);

        var campaigns = GetCampaignService(scope);
        Assert.Equal(CampaignStatus.Paused, (await campaigns.PauseCampaignAsync(campaignId, default)).Status);
        var processGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var restoredProbe = new ReadinessProbe { ProcessGate = processGate };
        using (var host = await CreateWorkerAsync(EmailConfig(originalMode, localEnabled: true, httpEnabled: true),
            restoredProbe, restoredWorker))
        {
            try
            {
                await host.StartAsync().WaitAsync(Timeout);
                Assert.Equal([LocalKey, HttpKey], host.Services.GetRequiredService<ConfiguredOperators>().Keys);
                await AssertIdleAfterPollAsync(restoredProbe);

                Assert.Equal(CampaignStatus.InProgress, (await campaigns.ResumeCampaignAsync(campaignId, default)).Status);
                await WaitUntilAsync(() => Task.FromResult(restoredProbe.Count("capture") > 0), Timeout);
                var captured = await ReadDelivery(deliveryId);
                Assert.Equal(DeliveryStatus.InProgress, captured.DeliveryStatus);
                Assert.Equal(restoredWorker, captured.WorkerId);
                Assert.NotNull(captured.LockExpiresAt);
                Assert.Null(captured.Operator);

                processGate.SetResult();
                await WaitUntilAsync(() => Task.FromResult(restoredProbe.Count("process-complete") > 0), Timeout);
            }
            finally
            {
                await host.StopAsync().WaitAsync(Timeout);
            }
        }

        Assert.Equal(1, restoredProbe.Count("capture"));
        Assert.Equal(usesHttp ? 0 : 1, Volatile.Read(ref localCalls));
        if (usesHttp)
        {
            var request = Assert.Single(httpCalls);
            Assert.Equal(("POST", "/v1/email/send"), (request.Method, request.Path));
            Assert.Equal(deliveryId, request.Body.GetProperty("delivery_id").GetGuid());
            Assert.Equal(campaignId, request.Body.GetProperty("campaign_id").GetGuid());
            Assert.Equal(original.ContactId, request.Body.GetProperty("recipient_id").GetGuid());
            Assert.Equal(original.AddressSnapshot, request.Body.GetProperty("recipient_email").GetString());
        }
        else
        {
            Assert.Empty(httpCalls);
        }

        var stored = await ReadDelivery(deliveryId);
        Assert.Equal(deliveryId, await DeliveryIdAsync(campaignId));
        Assert.Equal((original.Id, original.CampaignId, original.ContactId, original.Channel, original.AddressSnapshot, original.CreatedAt),
            (stored.Id, stored.CampaignId, stored.ContactId, stored.Channel, stored.AddressSnapshot, stored.CreatedAt));
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.NotNull(stored.CompletedAt);
        Assert.Null(stored.WorkerId);
        Assert.Null(stored.LockExpiresAt);
        Assert.Null(stored.Operator);
        Assert.Null(await routes.Select(row => row.Operator).SingleAsync());

        using var journal = JsonDocument.Parse(await Journal(deliveryId));
        var terminal = Assert.Single(journal.RootElement.EnumerateArray(), entry =>
            entry.GetProperty("new_status").GetInt32() is (int)DeliveryStatus.Sent or (int)DeliveryStatus.Failed);
        Assert.Equal((int)DeliveryStatus.Sent, terminal.GetProperty("new_status").GetInt32());
        Assert.Equal((int)DeliveryStatus.InProgress, terminal.GetProperty("previous_status").GetInt32());
        Assert.Equal("AcceptedByProvider", terminal.GetProperty("operator_result").GetString());
        Assert.Equal(restoredWorker, terminal.GetProperty("worker_id").GetString());

        IConfiguration EmailConfig(string? mode, bool localEnabled, bool httpEnabled) => Config(PackCallEnvironment.Test,
            ("TEST_SENDER_MODE", mode),
            ("Operators:email:EmailMockAgnostic:Enabled", localEnabled ? "true" : "false"),
            ("Operators:email:EmailMockAgnostic:SimulateErrors", "true"),
            ("Operators:email:EmailMockAgnosticHttp:Enabled", httpEnabled ? "true" : "false"),
            ("Operators:email:EmailMockAgnosticHttp:Url", server.Url.ToString()));

        Task<IHost> CreateWorkerAsync(IConfiguration configuration, ReadinessProbe probe, string workerId) =>
            BuildHostAsync(configuration, PackCallEnvironment.Test, modules: null, configureServices: services =>
            {
                AddProbe(services, probe);
                services.AddKeyedSingleton<Func<double>>(LocalKey, ObserveLocalSend);
                services.AddKeyedSingleton<Func<double>>(ContactChannel.Email, ObserveLocalSend);
            }, workerId: workerId);

        double ObserveLocalSend()
        {
            Interlocked.Increment(ref localCalls);
            return 0.5;
        }

        async Task CheckIdleWorkerAsync(IConfiguration configuration, string workerId, OperatorKey enabledPair)
        {
            var probe = new ReadinessProbe();
            using var host = await CreateWorkerAsync(configuration, probe, workerId);
            try
            {
                await host.StartAsync().WaitAsync(Timeout);
                Assert.Equal(enabledPair, Assert.Single(host.Services.GetRequiredService<ConfiguredOperators>().Keys));
                await AssertIdleAfterPollAsync(probe);
            }
            finally
            {
                await host.StopAsync().WaitAsync(Timeout);
            }
        }

        async Task AssertIdleAfterPollAsync(ReadinessProbe probe)
        {
            await WaitUntilAsync(() => Task.FromResult(probe.Count("capture-complete") > 0), Timeout);
            Assert.Equal(0, probe.Count("capture"));
            Assert.Equal(Snapshot(original), Snapshot(await ReadDelivery(deliveryId)));
            Assert.Equal(originalJournal, await Journal(deliveryId));
            Assert.Null(await routes.Select(row => row.Operator).SingleAsync());
            Assert.Equal(0, Volatile.Read(ref localCalls));
            Assert.Empty(httpCalls);
        }
    }

    private async Task<IHost> BuildHostAsync(IConfiguration configuration, PackCallEnvironment environment,
        IReadOnlyList<IOperatorModule>? modules, Action<IServiceCollection>? afterOperators = null,
        Action<IServiceCollection>? beforeGate = null, Action<IServiceCollection>? configureServices = null,
        string workerId = "readiness-worker")
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { Args = [] });
        builder.ConfigureContainer(new DefaultServiceProviderFactory(new ServiceProviderOptions { ValidateScopes = true }));
        var services = builder.Services;
        services.AddLogging();
        services.AddSingleton<ILogger>(new LoggerConfiguration().MinimumLevel.Warning().CreateLogger());
        services.AddStorage(_connectionString);
        services.AddSingleton(new WorkerIdentity(workerId));
        services.AddDeliveryProcessing();
        configureServices?.Invoke(services);
        if (modules is null)
            await services.AddWorkerOperatorsAsync(configuration, environment);
        else
            await services.AddWorkerOperatorsAsync(configuration, environment, modules);
        afterOperators?.Invoke(services);
        services.AddSchemaGate(environment);
        beforeGate?.Invoke(services);
        services.AddHostedService<WorkerReadinessGate>();
        services.Configure<DeliveryWorkerOptions>(options =>
        {
            options.Parallelism = 1;
            options.BatchSize = 1;
            options.LockDuration = TimeSpan.FromSeconds(20);
            options.RecoveryInterval = TimeSpan.FromMilliseconds(100);
            options.IdleDelay = TimeSpan.FromMilliseconds(100);
            options.ErrorDelay = TimeSpan.FromMilliseconds(100);
        });
        services.AddHostedService<DeliveryWorker>();
        return builder.Build();
    }

    private async Task PrepareSchemaGateAsync(string marker)
    {
        await using var db = await _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TABLE \"__EFMigrationsHistory\" (\"MigrationId\" varchar(150) PRIMARY KEY, \"ProductVersion\" varchar(32) NOT NULL)");
        foreach (var id in db.Database.GetMigrations())
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO \"__EFMigrationsHistory\" VALUES ({id}, '10.0.4')");
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO packcall_environment (environment, bound_at) VALUES ({marker}, clock_timestamp())");
    }

    private async Task<Guid> DeliveryIdAsync(Guid campaignId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Deliveries.AsNoTracking()
            .Where(delivery => delivery.CampaignId == campaignId).Select(delivery => delivery.Id).SingleAsync();
    }

    private async Task<Guid> SeedTelegramDeliveryAsync(string address)
    {
        var campaignId = Guid.NewGuid();
        var contactId = Guid.NewGuid();
        var deliveryId = Guid.NewGuid();
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO campaigns (id, name, message_text, status, created_at, updated_at, started_at, expires_at)
            VALUES ({campaignId}, 'Readiness', 'text', {(int)CampaignStatus.InProgress},
                clock_timestamp(), clock_timestamp(), clock_timestamp(), clock_timestamp() + interval '2 hours')
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO contacts (id, created_at, updated_at)
            VALUES ({contactId}, clock_timestamp(), clock_timestamp())
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO contact_channels (id, contact_id, channel, address)
            VALUES ({Guid.NewGuid()}, {contactId}, 'telegram', {address})
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO campaign_channels (campaign_id, channel, operator)
            VALUES ({campaignId}, 'telegram', 'telegram-bot')
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO campaign_contacts (campaign_id, contact_id) VALUES ({campaignId}, {contactId})
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO deliveries (id, campaign_id, contact_id, channel, operator, address_snapshot,
                delivery_status, created_at, updated_at)
            VALUES ({deliveryId}, {campaignId}, {contactId}, 'telegram', 'telegram-bot', {address},
                {(int)DeliveryStatus.Waiting}, clock_timestamp(), clock_timestamp())
            """);
        return deliveryId;
    }

    private async Task<DeliveryStatus> DeliveryStatusAsync(Guid deliveryId) => (await ReadDelivery(deliveryId)).DeliveryStatus;

    private static async Task WaitUntilAsync(Func<Task<bool>> condition, TimeSpan timeout)
    {
        using var deadline = new CancellationTokenSource(timeout);
        while (!await condition())
            await Task.Delay(25, deadline.Token);
    }

    private static async Task StopQuietlyAsync(IHost host)
    {
        try
        {
            await host.StopAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (Exception error) when (error is OperationCanceledException or TimeoutException or ObjectDisposedException)
        {
        }
    }

    private static IConfiguration Config(PackCallEnvironment environment, params (string Key, string? Value)[] values)
    {
        var data = new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = environment == PackCallEnvironment.Prod ? "prod" : "test"
        };
        foreach (var (key, value) in values) data[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    private static IConfiguration ProdTelegramConfig() => Config(PackCallEnvironment.Prod,
        ("Operators:telegram-bot:Enabled", "true"),
        ("TELEGRAM_TEST_CHAT_ID", "12345"),
        ("TELEGRAM_BOT_TOKEN", "123:token-marker"));

    private static IConfiguration TestEmailConfig() => Config(PackCallEnvironment.Test,
        ("TEST_SENDER_MODE", null),
        ("Operators:EmailMockAgnostic:Enabled", "true"));

    private static void AddProbe(IServiceCollection services, ReadinessProbe probe)
    {
        services.RemoveAll<IDeliveryProcessingService>();
        services.AddScoped<IDeliveryProcessingService>(provider =>
            new ObservingProcessingService(provider.GetRequiredService<DeliveryProcessingService>(), probe));
    }

    private sealed class ReadinessProbe
    {
        private readonly object _gate = new();
        private readonly List<string> _events = [];
        private readonly Dictionary<string, int> _counts = [];

        public TaskCompletionSource? CaptureGate { get; set; }
        public TaskCompletionSource? ProcessGate { get; init; }

        public void Record(string name)
        {
            lock (_gate)
            {
                _events.Add(name);
                _counts[name] = _counts.GetValueOrDefault(name) + 1;
            }
        }

        public int Count(string name)
        {
            lock (_gate) return _counts.GetValueOrDefault(name);
        }

        public int IndexOf(string name)
        {
            lock (_gate) return _events.IndexOf(name);
        }
    }

    private sealed class ObservingProcessingService(IDeliveryProcessingService inner, ReadinessProbe probe)
        : IDeliveryProcessingService
    {
        public async Task<IReadOnlyList<Delivery>> CaptureBatchAsync(int batchSize, string workerId,
            TimeSpan lockDuration, CancellationToken ct, IReadOnlySet<OperatorKey>? allowed = null)
        {
            probe.Record("capture-enter");
            if (probe.CaptureGate is { } gate) await gate.Task.WaitAsync(ct);
            var captured = await inner.CaptureBatchAsync(batchSize, workerId, lockDuration, ct, allowed);
            // Пустые опросы очереди после обработки не являются захватом.
            if (captured.Count > 0) probe.Record("capture");
            probe.Record("capture-complete");
            return captured;
        }

        public async Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null)
        {
            if (probe.ProcessGate is { } gate) await gate.Task.WaitAsync(ct);
            await inner.ProcessAsync(delivery, ct, shutdownCt, canStart);
            probe.Record("process-complete");
        }

        public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct)
        {
            probe.Record("recovery");
            return inner.ReleaseExpiredLocksAsync(ct);
        }

        public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) =>
            inner.CompleteCampaignIfFinishedAsync(campaignId, ct);
    }

    private sealed class SchemaReadyObserver(ReadinessProbe probe) : IHostedLifecycleService
    {
        public Task StartingAsync(CancellationToken cancellationToken)
        {
            probe.Record("schema-ready");
            return Task.CompletedTask;
        }

        public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
        public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }

    private sealed class ReadyObserver(ReadinessProbe probe) : IWorkerOperatorInitializer
    {
        public Task PrepareAsync(CancellationToken ct)
        {
            probe.Record("pair-ready");
            return Task.CompletedTask;
        }
    }

    private sealed class StopAfterQuotaWait : Exception;

    private sealed class RecordingQuotaStore : ISendQuotaStore
    {
        private readonly object _gate = new();
        private readonly List<(long QuotaId, TimeSpan Interval)> _waits = [];
        private readonly List<(long QuotaId, TimeSpan RetryAfter)> _pauses = [];

        public IReadOnlyList<(long QuotaId, TimeSpan Interval)> Waits
        {
            get { lock (_gate) return _waits.ToArray(); }
        }

        public IReadOnlyList<(long QuotaId, TimeSpan RetryAfter)> Pauses
        {
            get { lock (_gate) return _pauses.ToArray(); }
        }

        public Task WaitForPermitAsync(long quotaId, TimeSpan interval, CancellationToken ct)
        {
            lock (_gate) _waits.Add((quotaId, interval));
            throw new StopAfterQuotaWait();
        }

        public Task PauseAsync(long quotaId, TimeSpan retryAfter, CancellationToken ct)
        {
            lock (_gate) _pauses.Add((quotaId, retryAfter));
            return Task.CompletedTask;
        }
    }
}
