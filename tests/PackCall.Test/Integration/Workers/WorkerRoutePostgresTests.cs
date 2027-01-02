using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using PackCall.Api.Controllers;
using PackCall.Core.Channels;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Hosting;
using PackCall.Core.Repositorys;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Infrastructure.Sending;
using PackCall.Operators;
using PackCall.Operators.Telegram.TelegramBot;
using PackCall.Worker.Background;
using Serilog;

namespace PackCall.Core.Test;

// E08-REQ-20..24: захват по закреплённым парам, legacy NULL, третий канал, recovery/fence/429 на исходном маршруте.
[Collection("ChannelRegistry")]
[Trait("Category", "Integration")]
[Trait("Module", "Workers")]
public class WorkerRoutePostgresTests : PostgresTestBase
{
    private const string LocalName = "EmailMockAgnostic";
    private const string HttpName = "EmailMockAgnosticHttp";
    private static readonly OperatorKey LocalKey = new(ContactChannel.Email, LocalName);
    private static readonly OperatorKey HttpKey = new(ContactChannel.Email, HttpName);
    private static readonly OperatorKey TelegramKey = new(ContactChannel.Telegram, "telegram-bot");
    private static readonly OperatorKey ProbeKey = new("probe", "probe-fake");
    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(2);

    [PostgresFact]
    public async Task PinnedPairsCaptureOnlyTheirDeliveriesAndUnavailablePairWaits()
    {
        var localSender = new FakeMessageSender();
        var httpSender = new FakeMessageSender();
        await using var local = BuildRouteProvider((LocalKey, localSender));
        await using var http = BuildRouteProvider((HttpKey, httpSender));
        await using var creator = BuildRouteProvider((LocalKey, localSender), (HttpKey, httpSender));

        Guid localCampaignId, httpCampaignId;
        await using (var scope = creator.CreateAsyncScope())
        {
            var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
            var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
            var contact = await contacts.CreateAsync(
                Contact.Create([(ContactChannel.Email, "pair@example.test")], DateTime.UtcNow), default);
            localCampaignId = (await campaigns.CreateCampaignAsync("Local", "text", [contact.Id],
                [ContactChannel.Email], default, [(ContactChannel.Email, LocalName)])).Id;
            httpCampaignId = (await campaigns.CreateCampaignAsync("Http", "text", [contact.Id],
                [ContactChannel.Email], default, [(ContactChannel.Email, HttpName)])).Id;
        }
        await using (var scope = local.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ICampaignService>().StartCampaignAsync(localCampaignId, default);
        await using (var scope = http.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<ICampaignService>().StartCampaignAsync(httpCampaignId, default);

        await using var localScope = local.CreateAsyncScope();
        var localProcessor = localScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var localDelivery = Assert.Single(await localProcessor.CaptureBatchAsync(10, "worker-local", Lease, default));
        Assert.Equal(localCampaignId, localDelivery.CampaignId);
        Assert.Equal(LocalName, localDelivery.Operator);
        Assert.Equal("pair@example.test", localDelivery.AddressSnapshot);
        // Недоступная пара остаётся в очереди: второй захват того же воркера пуст.
        Assert.Empty(await localProcessor.CaptureBatchAsync(10, "worker-local", Lease, default));
        Assert.Equal(DeliveryStatus.Waiting, (await ReadDelivery(httpCampaignId, ContactChannel.Email)).DeliveryStatus);

        await using var httpScope = http.CreateAsyncScope();
        var httpProcessor = httpScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var httpDelivery = Assert.Single(await httpProcessor.CaptureBatchAsync(10, "worker-http", Lease, default));
        Assert.Equal(httpCampaignId, httpDelivery.CampaignId);
        Assert.Equal(HttpName, httpDelivery.Operator);
        Assert.Empty(await httpProcessor.CaptureBatchAsync(10, "worker-http", Lease, default));

        await localProcessor.ProcessAsync(localDelivery, default);
        await httpProcessor.ProcessAsync(httpDelivery, default);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(localDelivery.Id)).DeliveryStatus);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(httpDelivery.Id)).DeliveryStatus);
        Assert.Single(localSender.Requests);
        Assert.Single(httpSender.Requests);
        Assert.Equal(localDelivery.Id, localSender.Requests[0].DeliveryId);
        Assert.Equal(httpDelivery.Id, httpSender.Requests[0].DeliveryId);
    }

    [PostgresFact]
    public async Task LegacyNullRouteIsCapturedByBothWorkersWithoutOverlap()
    {
        var localSender = new FakeMessageSender();
        var httpSender = new FakeMessageSender();
        await using var local = BuildRouteProvider((LocalKey, localSender));
        await using var http = BuildRouteProvider((HttpKey, httpSender));

        Guid campaignId;
        await using (var scope = local.CreateAsyncScope())
        {
            var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
            var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
            for (var i = 0; i < 4; i++)
                await contacts.CreateAsync(Contact.Create([(ContactChannel.Email, $"legacy{i}@example.test")], DateTime.UtcNow), default);
            campaignId = (await campaigns.CreateCampaignAsync("Legacy", "text", null, [ContactChannel.Email], default)).Id;
            await campaigns.StartCampaignAsync(campaignId, default);
        }
        // Кампания, стартовавшая до закрепления маршрутов: ключи сняты, доставки обслужены по каналу.
        await using (var scope = _provider!.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE campaign_channels SET operator = NULL WHERE campaign_id = {campaignId}");
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE deliveries SET operator = NULL WHERE campaign_id = {campaignId}");
        }

        await using var localScope = local.CreateAsyncScope();
        var localBatch = await localScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>()
            .CaptureBatchAsync(2, "worker-local", Lease, default);
        await using var httpScope = http.CreateAsyncScope();
        var httpBatch = await httpScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>()
            .CaptureBatchAsync(2, "worker-http", Lease, default);
        Assert.Equal(2, localBatch.Count);
        Assert.Equal(2, httpBatch.Count);
        Assert.All(localBatch.Concat(httpBatch), delivery => Assert.Null(delivery.Operator));
        var ids = localBatch.Select(delivery => delivery.Id).Concat(httpBatch.Select(delivery => delivery.Id)).ToArray();
        Assert.Equal(4, ids.Distinct().Count());
        await using var verify = _provider!.CreateAsyncScope();
        var stored = await verify.ServiceProvider.GetRequiredService<AppDbContext>().Deliveries.AsNoTracking()
            .Where(delivery => delivery.CampaignId == campaignId).ToListAsync();
        Assert.Equal(ids.Order(), stored.Select(delivery => delivery.Id).Order());
        Assert.All(stored, delivery => Assert.Equal(DeliveryStatus.InProgress, delivery.DeliveryStatus));
    }

    [PostgresFact]
    public async Task LegacyNullWithoutChannelKeyStaysWaitingWhilePinnedPairIsSent()
    {
        // Модуль включён через Operators:...:Enabled без TEST_SENDER_MODE: канальный ключ не регистрируется.
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["Operators:EmailMockAgnostic:Enabled"] = "true"
        }).Build();
        var sender = new FakeMessageSender();
        var services = new ServiceCollection();
        services.AddStorage(_connectionString).AddDeliveryProcessing();
        await services.AddWorkerOperatorsAsync(configuration, PackCallConfiguration.ParseEnvironment(configuration));
        services.AddKeyedSingleton<IMessageSender>(LocalKey, sender);
        services.AddScoped<ICampaignService, CampaignService>();
        await using var provider = services.BuildServiceProvider();
        Assert.Null(provider.GetRequiredService<IOperatorCatalog>().LegacyOwner(ContactChannel.Email));

        Guid pinnedCampaignId, legacyCampaignId;
        await using (var scope = provider.CreateAsyncScope())
        {
            var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
            var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
            var contact = await contacts.CreateAsync(
                Contact.Create([(ContactChannel.Email, "nullkey@example.test")], DateTime.UtcNow), default);
            pinnedCampaignId = (await campaigns.CreateCampaignAsync("Pinned", "text", [contact.Id],
                [ContactChannel.Email], default, [(ContactChannel.Email, LocalName)])).Id;
            legacyCampaignId = (await campaigns.CreateCampaignAsync("Legacy", "text", [contact.Id],
                [ContactChannel.Email], default)).Id;
            await campaigns.StartCampaignAsync(pinnedCampaignId, default);
            await campaigns.StartCampaignAsync(legacyCampaignId, default);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE campaign_channels SET operator = NULL WHERE campaign_id = {legacyCampaignId}");
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE deliveries SET operator = NULL WHERE campaign_id = {legacyCampaignId}");
        }

        await using var captureScope = provider.CreateAsyncScope();
        var processor = captureScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var captured = Assert.Single(await processor.CaptureBatchAsync(10, "worker-nullkey", Lease, default));
        Assert.Equal(pinnedCampaignId, captured.CampaignId);
        Assert.Equal(LocalName, captured.Operator);
        await processor.ProcessAsync(captured, default);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(captured.Id)).DeliveryStatus);
        Assert.Single(sender.Requests);

        // E08-REQ-20: NULL без канального ключа остаётся Waiting без владельца, автоподмены пары нет (INV-2).
        var legacy = await ReadDelivery(legacyCampaignId, ContactChannel.Email);
        Assert.Equal(DeliveryStatus.Waiting, legacy.DeliveryStatus);
        Assert.Null(legacy.WorkerId);
        Assert.Null(legacy.LockExpiresAt);
        Assert.Empty(await processor.CaptureBatchAsync(10, "worker-nullkey", Lease, default));
    }

    [PostgresFact]
    public async Task SlashNamesDoNotCollideAndCrossPairsAreNotCaptured()
    {
        using var channelA = ChannelRegistry.Register(new NamedChannel("a"));
        using var channelB = ChannelRegistry.Register(new NamedChannel("b"));
        using var channelSlash = ChannelRegistry.Register(new NamedChannel("a/b"));
        var slashSender = new FakeMessageSender();
        var nameSender = new FakeMessageSender();
        var otherSender = new FakeMessageSender();
        var slashKey = new OperatorKey("a/b", "c");
        var nameKey = new OperatorKey("a", "b/c");
        await using var creator = BuildRouteProvider(
            (slashKey, slashSender), (nameKey, nameSender),
            (new OperatorKey("a", "x"), otherSender), (new OperatorKey("a", "y"), otherSender),
            (new OperatorKey("b", "x"), otherSender), (new OperatorKey("b", "y"), otherSender));
        await using var slashWorker = BuildRouteProvider((slashKey, slashSender));
        await using var nameWorker = BuildRouteProvider((nameKey, nameSender));

        Guid slashCampaignId, nameCampaignId, crossAyId, crossBxId;
        await using (var scope = creator.CreateAsyncScope())
        {
            var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
            var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
            var contact = await contacts.CreateAsync(
                Contact.Create([("a", "1"), ("b", "2"), ("a/b", "3")], DateTime.UtcNow), default);
            slashCampaignId = (await campaigns.CreateCampaignAsync("Slash channel", "text", [contact.Id],
                ["a/b"], default, [("a/b", "c")])).Id;
            nameCampaignId = (await campaigns.CreateCampaignAsync("Slash name", "text", [contact.Id],
                ["a"], default, [("a", "b/c")])).Id;
            crossAyId = (await campaigns.CreateCampaignAsync("Cross ay", "text", [contact.Id],
                ["a"], default, [("a", "y")])).Id;
            crossBxId = (await campaigns.CreateCampaignAsync("Cross bx", "text", [contact.Id],
                ["b"], default, [("b", "x")])).Id;
            foreach (var id in new[] { slashCampaignId, nameCampaignId, crossAyId, crossBxId })
                await campaigns.StartCampaignAsync(id, default);
        }

        // Склеивание channel||'/'||operator дало бы обеим парам один ключ a/b/c: воркер забрал бы чужую доставку.
        await using var slashScope = slashWorker.CreateAsyncScope();
        var slashProcessor = slashScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var slashDelivery = Assert.Single(await slashProcessor.CaptureBatchAsync(10, "worker-slash", Lease, default));
        Assert.Equal(slashCampaignId, slashDelivery.CampaignId);
        Assert.Equal("a/b", slashDelivery.Channel);
        Assert.Equal("c", slashDelivery.Operator);
        Assert.Empty(await slashProcessor.CaptureBatchAsync(10, "worker-slash", Lease, default));

        await using var nameScope = nameWorker.CreateAsyncScope();
        var nameProcessor = nameScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var nameDelivery = Assert.Single(await nameProcessor.CaptureBatchAsync(10, "worker-name", Lease, default));
        Assert.Equal(nameCampaignId, nameDelivery.CampaignId);
        Assert.Equal("a", nameDelivery.Channel);
        Assert.Equal("b/c", nameDelivery.Operator);
        Assert.Empty(await nameProcessor.CaptureBatchAsync(10, "worker-name", Lease, default));

        foreach (var (crossId, crossChannel) in new[] { (crossAyId, "a"), (crossBxId, "b") })
        {
            var cross = await ReadDelivery(crossId, crossChannel);
            Assert.Equal(DeliveryStatus.Waiting, cross.DeliveryStatus);
            Assert.Null(cross.WorkerId);
        }

        await slashProcessor.ProcessAsync(slashDelivery, default);
        await nameProcessor.ProcessAsync(nameDelivery, default);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(slashDelivery.Id)).DeliveryStatus);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(nameDelivery.Id)).DeliveryStatus);
        Assert.Single(slashSender.Requests);
        Assert.Single(nameSender.Requests);
        Assert.Empty(otherSender.Requests);
    }

    [PostgresFact]
    public async Task ThreeChannelsAtParallelism2_ServiceAllChannelsAndRecoveryWhileTelegramHeld()
    {
        using var registration = ChannelRegistry.Register(new ProbeChannel());
        var emailSender = new FakeMessageSender();
        var probeSender = new FakeMessageSender();
        var telegramHold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var telegramSender = new FakeMessageSender
        {
            AsyncHandler = async (_, ct) => { await telegramHold.Task.WaitAsync(ct); return SendResult.Success(); }
        };
        await using var provider = await BuildThreeChannelProvider(emailSender, telegramSender, probeSender);
        var campaignIds = await CreateThreeChannelCampaignsAsync(provider);

        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DeliveryWorkerOptions
            {
                Parallelism = 2,
                BatchSize = 10,
                LockDuration = TimeSpan.FromSeconds(30),
                IdleDelay = TimeSpan.FromMilliseconds(20),
                RecoveryInterval = TimeSpan.FromMilliseconds(50),
                ErrorDelay = TimeSpan.FromMilliseconds(20)
            }), logger, operators: new TestOperators(ContactChannel.Email, ContactChannel.Telegram, "probe"),
            catalog: provider.GetRequiredService<IOperatorCatalog>());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var emailId = await DeliveryId(campaignIds[ContactChannel.Email]);
            var probeId = await DeliveryId(campaignIds["probe"]);
            var telegramId = await DeliveryId(campaignIds[ContactChannel.Telegram]);
            await WaitUntilAsync(async () =>
                (await ReadDelivery(emailId)).DeliveryStatus == DeliveryStatus.Sent &&
                (await ReadDelivery(probeId)).DeliveryStatus == DeliveryStatus.Sent &&
                (await ReadDelivery(telegramId)).DeliveryStatus == DeliveryStatus.InProgress);
            Assert.Single(emailSender.Requests);
            Assert.Single(probeSender.Requests);
            Assert.Equal("probe", probeSender.Requests[0].Channel);

            // Пока полоса Telegram держится отправкой, отдельное восстановление возвращает просроченную доставку.
            var extraTelegramId = await CreateExtraTelegramCampaignAsync(provider);
            await using (var scope = provider.CreateAsyncScope())
            {
                var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
                var expired = Assert.Single(await repository.CaptureBatchAsync(1, "expired-owner",
                    TimeSpan.FromSeconds(30), default, new HashSet<OperatorKey> { TelegramKey }));
                Assert.Equal(extraTelegramId, expired.Id);
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {expired.Id}");
            }
            await WaitUntilAsync(async () => (await ReadDelivery(extraTelegramId)).DeliveryStatus == DeliveryStatus.Waiting);
            Assert.Equal(DeliveryStatus.InProgress, (await ReadDelivery(telegramId)).DeliveryStatus);
            Assert.False(telegramHold.Task.IsCompleted);
            telegramHold.TrySetResult();
            await WaitUntilAsync(async () =>
                (await ReadDelivery(telegramId)).DeliveryStatus == DeliveryStatus.Sent &&
                (await ReadDelivery(extraTelegramId)).DeliveryStatus == DeliveryStatus.Sent);
            Assert.NotEmpty(telegramSender.Requests);
        }
        finally
        {
            telegramHold.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [PostgresFact]
    public async Task ThreeChannelsAtParallelism1_AreAllServicedWithSeparateRecovery()
    {
        using var registration = ChannelRegistry.Register(new ProbeChannel());
        var emailSender = new FakeMessageSender();
        var probeSender = new FakeMessageSender();
        var telegramSender = new FakeMessageSender
        {
            AsyncHandler = async (_, ct) => { await Task.Delay(300, ct); return SendResult.Success(); }
        };
        await using var provider = await BuildThreeChannelProvider(emailSender, telegramSender, probeSender);
        var campaignIds = await CreateThreeChannelCampaignsAsync(provider);
        var extraTelegramId = await CreateExtraTelegramCampaignAsync(provider);
        // Просроченное закрепление дополнительной доставки: восстановление идёт отдельной полосой.
        await using (var scope = provider.CreateAsyncScope())
        {
            var repository = scope.ServiceProvider.GetRequiredService<IDeliveryRepository>();
            var batch = await repository.CaptureBatchAsync(10, "expired-owner", TimeSpan.FromSeconds(30), default,
                new HashSet<OperatorKey> { TelegramKey });
            var extra = Assert.Single(batch, delivery => delivery.Id == extraTelegramId);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // Просрочиваем весь захваченный пакет, чтобы воркер не ждал чужого закрепления.
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE worker_id = {"expired-owner"}");
        }

        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DeliveryWorkerOptions
            {
                Parallelism = 1,
                BatchSize = 10,
                LockDuration = TimeSpan.FromSeconds(30),
                IdleDelay = TimeSpan.FromMilliseconds(20),
                RecoveryInterval = TimeSpan.FromMilliseconds(50),
                ErrorDelay = TimeSpan.FromMilliseconds(20)
            }), logger, operators: new TestOperators(ContactChannel.Email, ContactChannel.Telegram, "probe"),
            catalog: provider.GetRequiredService<IOperatorCatalog>());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            var emailId = await DeliveryId(campaignIds[ContactChannel.Email]);
            var probeId = await DeliveryId(campaignIds["probe"]);
            var telegramId = await DeliveryId(campaignIds[ContactChannel.Telegram]);
            await WaitUntilAsync(async () =>
                (await ReadDelivery(emailId)).DeliveryStatus == DeliveryStatus.Sent &&
                (await ReadDelivery(probeId)).DeliveryStatus == DeliveryStatus.Sent &&
                (await ReadDelivery(telegramId)).DeliveryStatus == DeliveryStatus.Sent &&
                (await ReadDelivery(extraTelegramId)).DeliveryStatus == DeliveryStatus.Sent);
            Assert.Single(emailSender.Requests);
            Assert.Single(probeSender.Requests);
            Assert.Equal("probe", probeSender.Requests[0].Channel);
            Assert.NotEmpty(telegramSender.Requests);
            // Восстановление вернуло просроченную доставку в очередь до повторного захвата.
            using var journal = JsonDocument.Parse(await Journal(extraTelegramId));
            Assert.Contains(journal.RootElement.EnumerateArray(), entry =>
                entry.GetProperty("previous_status").GetInt32() == (int)DeliveryStatus.InProgress &&
                entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Waiting);
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }
    }

    [PostgresTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(64)]
    public async Task WorkerSchedulesSharedAndIsolatedGroupsAtParallelism(int parallelism)
    {
        using var registration = ChannelRegistry.Register(new ProbeChannel());
        var sharedEmailSender = new FakeMessageSender();
        var sharedProbeSender = new FakeMessageSender();
        var isolatedSender = new FakeMessageSender();
        var telegramEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var telegramRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var telegramSender = new FakeMessageSender
        {
            AsyncHandler = async (_, ct) =>
            {
                telegramEntered.TrySetResult();
                await telegramRelease.Task.WaitAsync(ct);
                return SendResult.Success();
            }
        };
        var captures = new CaptureLog();
        await using var provider = await BuildSchedulingProvider(sharedEmailSender, sharedProbeSender,
            isolatedSender, telegramSender, captures);
        Guid contactId;
        await using (var scope = provider.CreateAsyncScope())
        {
            var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
            contactId = (await contacts.CreateAsync(Contact.Create([
                (ContactChannel.Email, "scheduling@example.test"),
                (ContactChannel.Telegram, "42"),
                ("probe", "42")
            ], DateTime.UtcNow), default)).Id;
        }
        var localCampaign = await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email,
            LocalName, "Shared email");
        var probeCampaign = await CreateStartedCampaignAsync(provider, contactId, "probe",
            ProbeKey.Name, "Shared probe");
        var httpCampaign1 = await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email,
            HttpName, "Isolated HTTP 1");
        var httpCampaign2 = await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email,
            HttpName, "Isolated HTTP 2");
        var telegramCampaign = await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Telegram,
            "telegram-bot", "Isolated Telegram");
        var localId = await DeliveryId(localCampaign);
        var probeId = await DeliveryId(probeCampaign);
        var httpId1 = await DeliveryId(httpCampaign1);
        var httpId2 = await DeliveryId(httpCampaign2);
        var telegramId = await DeliveryId(telegramCampaign);
        var expectedShared = AllowedKey(new HashSet<OperatorKey> { LocalKey, ProbeKey });
        var expectedHttp = AllowedKey(new HashSet<OperatorKey> { HttpKey });
        var expectedTelegram = AllowedKey(new HashSet<OperatorKey> { TelegramKey });
        async Task<bool> HttpSplitAsync()
        {
            var first = (await ReadDelivery(httpId1)).DeliveryStatus;
            var second = (await ReadDelivery(httpId2)).DeliveryStatus;
            return first == DeliveryStatus.Sent && second == DeliveryStatus.Waiting
                || first == DeliveryStatus.Waiting && second == DeliveryStatus.Sent;
        }

        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = new DeliveryWorker(provider.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new DeliveryWorkerOptions
            {
                Parallelism = parallelism,
                BatchSize = 1,
                LockDuration = TimeSpan.FromSeconds(30),
                IdleDelay = TimeSpan.FromMilliseconds(20),
                RecoveryInterval = TimeSpan.FromMilliseconds(50),
                ErrorDelay = TimeSpan.FromMilliseconds(20)
            }), logger, operators: provider.GetRequiredService<IChannelOperatorAvailability>(),
            catalog: provider.GetRequiredService<IOperatorCatalog>());
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await telegramEntered.Task.WaitAsync(Timeout);
            if (parallelism == 1)
                telegramRelease.TrySetResult();
            else if (parallelism == 2)
            {
                // Медленная Telegram-группа занимает общий для изолированных цикл; общий поток идёт отдельно.
                await WaitUntilAsync(async () =>
                    (await ReadDelivery(localId)).DeliveryStatus == DeliveryStatus.Sent &&
                    (await ReadDelivery(probeId)).DeliveryStatus == DeliveryStatus.Sent &&
                    await HttpSplitAsync());
                Assert.Equal(DeliveryStatus.InProgress, (await ReadDelivery(telegramId)).DeliveryStatus);
                telegramRelease.TrySetResult();
            }
            else
            {
                // При 64 циклах обе изолированные группы получают собственные циклы и не ждут Telegram.
                await WaitUntilAsync(async () =>
                    (await ReadDelivery(localId)).DeliveryStatus == DeliveryStatus.Sent &&
                    (await ReadDelivery(probeId)).DeliveryStatus == DeliveryStatus.Sent &&
                    (await ReadDelivery(httpId1)).DeliveryStatus == DeliveryStatus.Sent &&
                    (await ReadDelivery(httpId2)).DeliveryStatus == DeliveryStatus.Sent);
                Assert.Equal(DeliveryStatus.InProgress, (await ReadDelivery(telegramId)).DeliveryStatus);
                telegramRelease.TrySetResult();
            }

            await WaitUntilAsync(async () =>
                (await ReadDelivery(localId)).DeliveryStatus == DeliveryStatus.Sent &&
                (await ReadDelivery(probeId)).DeliveryStatus == DeliveryStatus.Sent &&
                (await ReadDelivery(httpId1)).DeliveryStatus == DeliveryStatus.Sent &&
                (await ReadDelivery(httpId2)).DeliveryStatus == DeliveryStatus.Sent &&
                (await ReadDelivery(telegramId)).DeliveryStatus == DeliveryStatus.Sent);
        }
        finally
        {
            telegramRelease.TrySetResult();
            await worker.StopAsync(CancellationToken.None);
        }

        Assert.Single(sharedEmailSender.Requests);
        Assert.Single(sharedProbeSender.Requests);
        Assert.Equal(2, isolatedSender.Requests.Count);
        Assert.Single(telegramSender.Requests);
        foreach (var id in new[] { localId, probeId, httpId1, httpId2, telegramId })
        {
            using var journal = JsonDocument.Parse(await Journal(id));
            var entries = journal.RootElement.EnumerateArray().ToArray();
            Assert.Equal(2, entries.Length);
            Assert.Single(entries, entry =>
                entry.GetProperty("previous_status").GetInt32() == (int)DeliveryStatus.Waiting &&
                entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.InProgress);
            Assert.Single(entries, entry =>
                entry.GetProperty("previous_status").GetInt32() == (int)DeliveryStatus.InProgress &&
                entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Sent);
        }

        var observedGroups = captures.Snapshot().Select(AllowedKey).Distinct().Order().ToArray();
        if (parallelism == 1)
            Assert.Equal(new[] { AllowedKey(new HashSet<OperatorKey> { LocalKey, ProbeKey, HttpKey, TelegramKey }) },
                observedGroups);
        else
            Assert.Equal(new[] { expectedShared, expectedHttp, expectedTelegram }.Order(), observedGroups);
    }

    [PostgresTheory]
    [InlineData(1, true)]
    [InlineData(1, false)]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(64, true)]
    [InlineData(64, false)]
    public async Task RealWorkerLateResultAfterRecoveryDoesNotApplyTerminalEffects(int parallelism, bool lateSuccess)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateProcessed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var lateSender = new FakeMessageSender
        {
            AsyncHandler = (_, _) =>
            {
                entered.TrySetResult();
                return release.Task;
            }
        };
        await using var lateProvider = BuildLateProvider(lateSender, () => lateProcessed.TrySetResult());
        var contactId = await CreateContactAsync(lateProvider, ContactChannel.Email, "late@example.test");
        var campaignId = await CreateStartedCampaignAsync(lateProvider, contactId, ContactChannel.Email,
            LocalName, "Late result");
        var deliveryId = await DeliveryId(campaignId);
        using var logger = new LoggerConfiguration().CreateLogger();
        using var lateWorker = CreateRouteWorker(lateProvider, parallelism, "late-A", logger);
        await lateWorker.StartAsync(CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(Timeout);
            await using (var scope = _provider!.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
            }
            // Recovery возвращает просроченное закрепление в очередь, не меняя закреплённую пару.
            await WaitUntilAsync(async () =>
            {
                var waiting = await ReadDelivery(deliveryId);
                return waiting.DeliveryStatus == DeliveryStatus.Waiting && waiting.WorkerId is null &&
                    waiting.Operator == LocalName;
            });
            // Политика повторов назначает задержку 30–36 секунд; сдвигаем её, чтобы не ждать в тесте.
            await using (var scope = _provider!.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE deliveries SET next_attempt_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
            }

            var successSender = new FakeMessageSender();
            await using var successProvider = BuildLateProvider(successSender, () => { });
            using var successWorker = CreateRouteWorker(successProvider, parallelism, "late-B", logger);
            await successWorker.StartAsync(CancellationToken.None);
            try
            {
                await WaitUntilAsync(async () =>
                    (await ReadDelivery(deliveryId)).DeliveryStatus == DeliveryStatus.Sent &&
                    successSender.Requests.Count == 1);
                await WaitForSentJournalAsync(deliveryId);
            }
            finally
            {
                await successWorker.StopAsync(CancellationToken.None);
            }

            var stored = await ReadDelivery(deliveryId);
            Assert.Equal(LocalName, stored.Operator);
            var beforeLate = Snapshot(stored);
            var journalBeforeLate = await Journal(deliveryId);
            using (var completedJournal = JsonDocument.Parse(journalBeforeLate))
            {
                var terminal = Assert.Single(completedJournal.RootElement.EnumerateArray(), entry =>
                    entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Sent);
                Assert.Equal("late-B", terminal.GetProperty("worker_id").GetString());
            }
            using var measurements = new MeasurementCollector(new()
            {
                Enabled = true, SessionId = Guid.NewGuid(), OutputDirectory = "unused"
            });
            release.SetResult(lateSuccess ? SendResult.Success() : SendResult.Failure("LateRejected"));
            await lateProcessed.Task.WaitAsync(Timeout);
            var window = measurements.Close()!;

            Assert.Equal(beforeLate, Snapshot(await ReadDelivery(deliveryId)));
            Assert.Equal(journalBeforeLate, await Journal(deliveryId));
            Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(deliveryId)).DeliveryStatus);
            Assert.Equal(0, window.Counters[new((int)Event.TerminalApplied, Outcome.Sent, Purpose.None)].Delta);
            Assert.Equal(0, window.Counters[new((int)Event.TerminalApplied, Outcome.Failed, Purpose.None)].Delta);
        }
        finally
        {
            release.TrySetResult(SendResult.Failure("Cleanup"));
            await lateWorker.StopAsync(CancellationToken.None);
        }
    }

    [PostgresTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(64)]
    public async Task RealWorkerRetryAfterKeepsPinnedPairAndRecovers(int parallelism)
    {
        var delay = TimeSpan.FromMilliseconds(800);
        var calls = 0;
        var sender = new FakeMessageSender
        {
            Handler = _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    return SendResult.RateLimited(delay);
                return SendResult.Success();
            }
        };
        await using var provider = BuildRouteProvider((LocalKey, sender));
        var contactId = await CreateContactAsync(provider, ContactChannel.Email, "retry@example.test");
        var campaignId = await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email,
            LocalName, "RetryAfter");
        var deliveryId = await DeliveryId(campaignId);
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateRouteWorker(provider, parallelism, "retry", logger);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await WaitUntilAsync(async () =>
            {
                var current = await ReadDelivery(deliveryId);
                return current.DeliveryStatus == DeliveryStatus.InProgress &&
                    current.Operator == LocalName &&
                    current.LockExpiresAt is { } expires &&
                    expires - current.UpdatedAt >= delay - TimeSpan.FromMilliseconds(100) &&
                    expires - current.UpdatedAt <= delay + TimeSpan.FromMilliseconds(100);
            });
            var deferred = await ReadDelivery(deliveryId);
            Assert.Equal(DeliveryStatus.InProgress, deferred.DeliveryStatus);
            Assert.Equal(LocalName, deferred.Operator);
            Assert.InRange(deferred.LockExpiresAt!.Value - deferred.UpdatedAt,
                delay - TimeSpan.FromMilliseconds(100), delay + TimeSpan.FromMilliseconds(100));
            Assert.Equal(1, Volatile.Read(ref calls));
            await Task.Delay(200);
            Assert.Equal(DeliveryStatus.InProgress, (await ReadDelivery(deliveryId)).DeliveryStatus);
            Assert.Equal(1, Volatile.Read(ref calls));
            await WaitUntilAsync(async () => (await ReadDelivery(deliveryId)).DeliveryStatus == DeliveryStatus.Sent);
            await WaitForSentJournalAsync(deliveryId);
            Assert.Equal(2, Volatile.Read(ref calls));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var stored = await ReadDelivery(deliveryId);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(LocalName, stored.Operator);
        Assert.Equal(new[] { deliveryId, deliveryId }, sender.Requests.Select(request => request.DeliveryId));
        using var journal = JsonDocument.Parse(await Journal(deliveryId));
        var entries = journal.RootElement.EnumerateArray().ToArray();
        Assert.Equal(2, entries.Count(entry =>
            entry.GetProperty("previous_status").GetInt32() == (int)DeliveryStatus.Waiting &&
            entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.InProgress));
        Assert.Single(entries, entry =>
            entry.GetProperty("previous_status").GetInt32() == (int)DeliveryStatus.InProgress &&
            entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Waiting);
        Assert.Single(entries, entry =>
            entry.GetProperty("previous_status").GetInt32() == (int)DeliveryStatus.InProgress &&
            entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Sent);
        Assert.DoesNotContain(entries, entry => entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Failed);
    }

    [PostgresTheory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(64)]
    public async Task RealWorkerUnknownTimeoutKeepsPinnedPairRecoverable(int parallelism)
    {
        var calls = 0;
        var firstFailed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sender = new FakeMessageSender
        {
            Handler = _ =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                {
                    firstFailed.TrySetResult();
                    throw new TestOperatorTimeoutException();
                }
                return SendResult.Success();
            }
        };
        await using var provider = BuildRouteProvider((LocalKey, sender));
        var contactId = await CreateContactAsync(provider, ContactChannel.Email, "unknown@example.test");
        var campaignId = await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email,
            LocalName, "Unknown result");
        var deliveryId = await DeliveryId(campaignId);
        using var logger = new LoggerConfiguration().CreateLogger();
        using var worker = CreateRouteWorker(provider, parallelism, "unknown", logger);
        await worker.StartAsync(CancellationToken.None);
        try
        {
            await firstFailed.Task.WaitAsync(Timeout);
            await using (var scope = _provider!.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
            }
            // Политика повторов назначает задержку 30–36 секунд; сдвигаем её, чтобы не ждать в тесте.
            await WaitUntilAsync(async () =>
            {
                var row = await ReadDelivery(deliveryId);
                return row.DeliveryStatus == DeliveryStatus.Waiting && row.NextAttemptAt is not null;
            });
            await using (var scope = _provider!.CreateAsyncScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
                await db.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE deliveries SET next_attempt_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
            }
            await WaitUntilAsync(async () => (await ReadDelivery(deliveryId)).DeliveryStatus == DeliveryStatus.Sent);
            await WaitForSentJournalAsync(deliveryId);
            Assert.Equal(2, Volatile.Read(ref calls));
        }
        finally
        {
            await worker.StopAsync(CancellationToken.None);
        }

        var stored = await ReadDelivery(deliveryId);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(LocalName, stored.Operator);
        Assert.Equal(new[] { deliveryId, deliveryId }, sender.Requests.Select(request => request.DeliveryId));
        using var journal = JsonDocument.Parse(await Journal(deliveryId));
        var entries = journal.RootElement.EnumerateArray().ToArray();
        Assert.Equal(2, entries.Count(entry =>
            entry.GetProperty("previous_status").GetInt32() == (int)DeliveryStatus.Waiting &&
            entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.InProgress));
        Assert.Single(entries, entry =>
            entry.GetProperty("previous_status").GetInt32() == (int)DeliveryStatus.InProgress &&
            entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Waiting);
        Assert.Single(entries, entry =>
            entry.GetProperty("previous_status").GetInt32() == (int)DeliveryStatus.InProgress &&
            entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Sent);
        Assert.DoesNotContain(entries, entry => entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Failed);
    }

    [PostgresFact]
    public async Task ProdEmailCampaignStartReturns409AndWorkerCapturesNothing()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "prod"
        }).Build();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddStorage(_connectionString).AddCampaignManagement();
        builder.Services.AddOperatorCatalog(configuration, PackCallConfiguration.ParseEnvironment(configuration));
        builder.Services.AddSingleton<ILogger>(Log.Logger);
        builder.Services.AddControllers().AddApplicationPart(typeof(ContactsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddProblemDetails();
        var handler = typeof(ContactsController).Assembly.GetType(
            "PackCall.Api.Middleware.ApiExceptionHandler", throwOnError: true)!;
        builder.Services.AddSingleton(typeof(IExceptionHandler), handler);
        await using var app = builder.Build();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        app.MapControllers();
        await app.StartAsync();
        using var client = CreateClient(app);

        using var createdContact = await client.PostAsJsonAsync("/api/contacts", new
        {
            channels = new[] { new { channel = "email", address = "prod@example.test" } }
        });
        Assert.Equal(HttpStatusCode.Created, createdContact.StatusCode);
        using var created = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Prod email", messageText = "text", selection = "all", channels = new[] { "email" }
        });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var campaignId = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        using var started = await client.PostAsync($"/api/campaigns/{campaignId}/start", null);
        Assert.Equal(HttpStatusCode.Conflict, started.StatusCode);
        var problem = await started.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("email", problem.GetProperty("detail").GetString());

        var services = new ServiceCollection();
        services.AddStorage(_connectionString).AddDeliveryProcessing();
        await services.AddWorkerOperatorsAsync(configuration, PackCallConfiguration.ParseEnvironment(configuration));
        await using var workerProvider = services.BuildServiceProvider();
        await using var scope = workerProvider.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        Assert.Empty(await processor.CaptureBatchAsync(10, "prod-worker", Lease, default));
        var delivery = await DeliveryId(campaignId);
        var stored = await ReadDelivery(delivery);
        Assert.Equal(DeliveryStatus.Waiting, stored.DeliveryStatus);
        Assert.Null(stored.WorkerId);
        Assert.Equal(CampaignStatus.Draft, (await scope.ServiceProvider.GetRequiredService<ICampaignRepository>()
            .GetAsync(campaignId, default))!.Status);
    }

    [PostgresFact]
    public async Task RecoveryPreservesPinnedOperatorAndRoute()
    {
        await CreateStartedCampaignAsync();
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var delivery = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, default));
        Assert.Equal(LocalName, delivery.Operator);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {delivery.Id}");
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(default));
        var recovered = await ReadDelivery(delivery.Id);
        Assert.Equal(DeliveryStatus.Waiting, recovered.DeliveryStatus);
        Assert.Equal(LocalName, recovered.Operator);
        Assert.Null(recovered.WorkerId);
        Assert.Null(recovered.LockExpiresAt);

        var recaptured = Assert.Single(await processor.CaptureBatchAsync(1, "worker-B", Lease, default));
        Assert.Equal(delivery.Id, recaptured.Id);
        Assert.Equal(LocalName, recaptured.Operator);
        await processor.ProcessAsync(recaptured, default);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(delivery.Id)).DeliveryStatus);
        Assert.Single(_sender.Requests);
    }

    [PostgresFact]
    public async Task RecoveryWithDifferentSendersKeepsPinnedHttpRoute()
    {
        var channelSender = new FakeMessageSender();
        var pairSender = new FakeMessageSender();
        // Канальный ключ указывает на другой отправитель, чем закреплённая пара HTTP.
        ServiceProvider BuildProvider()
        {
            var services = new ServiceCollection();
            services.AddStorage(_connectionString).AddDeliveryProcessing();
            services.AddOperatorRoute(HttpKey, enabled: true);
            services.AddKeyedSingleton<IMessageSender>(HttpKey, pairSender);
            services.AddKeyedSingleton<IMessageSender>(ContactChannel.Email, channelSender);
            services.AddScoped<ICampaignService, CampaignService>();
            return services.BuildServiceProvider();
        }

        await using var before = BuildProvider();
        Guid campaignId;
        await using (var scope = before.CreateAsyncScope())
        {
            var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
            var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
            var contact = await contacts.CreateAsync(
                Contact.Create([(ContactChannel.Email, "recovery@example.test")], DateTime.UtcNow), default);
            campaignId = (await campaigns.CreateCampaignAsync("Recovery", "text", [contact.Id],
                [ContactChannel.Email], default, [(ContactChannel.Email, HttpName)])).Id;
            await campaigns.StartCampaignAsync(campaignId, default);
        }
        Guid deliveryId;
        await using (var scope = before.CreateAsyncScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
            var delivery = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, default));
            deliveryId = delivery.Id;
            Assert.Equal(HttpName, delivery.Operator);
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {deliveryId}");
            Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(default));
        }

        // Перезапуск: новый провайдер с теми же отправителями; восстановление не подменяет пару канальным ключом.
        await using var after = BuildProvider();
        await using var restartScope = after.CreateAsyncScope();
        var restarted = restartScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var recaptured = Assert.Single(await restarted.CaptureBatchAsync(1, "worker-B", Lease, default));
        Assert.Equal(deliveryId, recaptured.Id);
        Assert.Equal(HttpName, recaptured.Operator);
        Assert.Equal("recovery@example.test", recaptured.AddressSnapshot);
        await restarted.ProcessAsync(recaptured, default);
        var stored = await ReadDelivery(deliveryId);
        Assert.Equal(DeliveryStatus.Sent, stored.DeliveryStatus);
        Assert.Equal(HttpName, stored.Operator);
        Assert.Equal("recovery@example.test", stored.AddressSnapshot);
        Assert.Single(pairSender.Requests);
        Assert.Equal(deliveryId, pairSender.Requests[0].DeliveryId);
        Assert.Empty(channelSender.Requests);
    }

    [PostgresTheory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LateResultAfterRecaptureOnPinnedRouteIsNotApplied(bool lateSuccess)
    {
        await CreateStartedCampaignAsync();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<SendResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var measurements = new MeasurementCollector(new()
        {
            Enabled = true, SessionId = Guid.NewGuid(), OutputDirectory = "unused"
        });
        _sender.AsyncHandler = (_, _) => { entered.TrySetResult(); return release.Task; };
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var old = Assert.Single(await processor.CaptureBatchAsync(1, "old", Lease, default));
        Assert.Equal(LocalName, old.Operator);
        using var observation = new ProcessingObservation();
        var late = processor.ProcessAsync(old, default);
        await entered.Task.WaitAsync(Timeout);

        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE deliveries SET lock_expires_at = clock_timestamp() - interval '1 second' WHERE id = {old.Id}");
        Assert.Equal(1, await processor.ReleaseExpiredLocksAsync(default));
        // Политика повторов назначает задержку; сдвигаем её для немедленного повторного захвата.
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE deliveries SET next_attempt_at = clock_timestamp() - interval '1 second' WHERE id = {old.Id}");
        var next = Assert.Single(await processor.CaptureBatchAsync(1, "new", Lease, default));
        Assert.Equal(old.Id, next.Id);
        Assert.Equal(LocalName, next.Operator);
        _sender.AsyncHandler = null;
        _sender.Handler = _ => SendResult.Success();
        await processor.ProcessAsync(next, default);
        _ = measurements.Close();

        var before = Snapshot(await ReadDelivery(old.Id));
        var journal = await Journal(old.Id);
        release.SetResult(lateSuccess ? SendResult.Success() : SendResult.Failure("LateRejected"));
        await late.WaitAsync(Timeout);
        Assert.Equal(Outcome.StaleResult, observation.Outcome);
        Assert.Equal(before, Snapshot(await ReadDelivery(old.Id)));
        Assert.Equal(journal, await Journal(old.Id));
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(old.Id)).DeliveryStatus);
        var window = measurements.Close()!;
        Assert.Equal(0, window.Counters[new((int)Event.TerminalApplied, Outcome.Sent, Purpose.None)].Delta);
        Assert.Equal(0, window.Counters[new((int)Event.TerminalApplied, Outcome.Failed, Purpose.None)].Delta);
    }

    [PostgresFact]
    public async Task RateLimitDefersLeaseAndPinnedRouteSurvivesRetry()
    {
        await CreateStartedCampaignAsync();
        var delay = TimeSpan.FromSeconds(2);
        _sender.Handler = _ => SendResult.RateLimited(delay);
        await using var first = _provider!.CreateAsyncScope();
        var service = first.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var original = Assert.Single(await service.CaptureBatchAsync(1, "first", Lease, default));
        Assert.Equal(LocalName, original.Operator);
        await service.ProcessAsync(original, default);
        var deferred = await ReadDelivery(original.Id);
        Assert.Equal(DeliveryStatus.InProgress, deferred.DeliveryStatus);
        Assert.Equal(LocalName, deferred.Operator);

        // Второй воркер той же пары не обгоняет отложенное закрепление: захват и восстановление пусты до конца паузы.
        await using var second = _provider!.CreateAsyncScope();
        var other = second.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        Assert.Empty(await other.CaptureBatchAsync(1, "second", Lease, default));
        Assert.Equal(0, await other.ReleaseExpiredLocksAsync(default));
        await Task.Delay(delay + TimeSpan.FromMilliseconds(300));
        Assert.Equal(1, await other.ReleaseExpiredLocksAsync(default));
        var recovered = await ReadDelivery(original.Id);
        Assert.Equal(DeliveryStatus.Waiting, recovered.DeliveryStatus);
        Assert.Equal(LocalName, recovered.Operator);

        var captured = Assert.Single(await other.CaptureBatchAsync(1, "second", Lease, default));
        Assert.Equal(original.Id, captured.Id);
        Assert.Equal(LocalName, captured.Operator);
        _sender.Handler = _ => SendResult.Success();
        await other.ProcessAsync(captured, default);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(original.Id)).DeliveryStatus);
        Assert.Equal(new[] { original.Id, original.Id }, _sender.Requests.Select(request => request.DeliveryId));
    }

    [PostgresFact]
    public async Task StartBackfillsExplicitlyPinnedDraftWithDeliveriesFormedBeforeOperatorColumn()
    {
        var sender = new FakeMessageSender();
        await using var worker = BuildRouteProvider((LocalKey, sender));
        Guid campaignId;
        await using (var scope = worker.CreateAsyncScope())
        {
            var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
            var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
            var contact = await contacts.CreateAsync(
                Contact.Create([(ContactChannel.Email, "pre85@example.test")], DateTime.UtcNow), default);
            // Маршрут закреплён при создании (8.4); доставки искусственно обнулены — формирование до 8.5.
            campaignId = (await campaigns.CreateCampaignAsync("Pre-8.5", "text", [contact.Id],
                [ContactChannel.Email], default, [(ContactChannel.Email, LocalName)])).Id;
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE deliveries SET operator = NULL WHERE campaign_id = {campaignId}");
            await campaigns.StartCampaignAsync(campaignId, default);
        }

        await using var captureScope = worker.CreateAsyncScope();
        var processor = captureScope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var delivery = Assert.Single(await processor.CaptureBatchAsync(10, "worker-A", Lease, default));
        Assert.Equal(campaignId, delivery.CampaignId);
        Assert.Equal(LocalName, delivery.Operator);
        await processor.ProcessAsync(delivery, default);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(delivery.Id)).DeliveryStatus);
        Assert.Equal(LocalName, (await ReadDelivery(delivery.Id)).Operator);
        Assert.Single(sender.Requests);
    }

    [PostgresFact]
    public async Task TelegramPaidBudget_TwoWorkersShareLastStarReservationAndKeepCampaignsIndependent()
    {
        var requests = new ConcurrentQueue<(long Chat, bool Paid)>();
        await using var server = await OperatorServer.Start(async context =>
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            var chat = body.RootElement.GetProperty("chat_id").GetInt64();
            requests.Enqueue((chat, body.RootElement.GetProperty("allow_paid_broadcast").GetBoolean()));
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                ok = true,
                result = new { message_id = 1, chat = new { id = chat } }
            }));
        });

        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        using var senderA = new TelegramSender(server.Url,
            new TelegramQuota(new PostgresSendQuotaStore(factory), 123, TimeSpan.FromMilliseconds(1)), paid: true);
        using var senderB = new TelegramSender(server.Url,
            new TelegramQuota(new PostgresSendQuotaStore(factory), 123, TimeSpan.FromMilliseconds(1)), paid: true);
        await using var workerA = BuildRouteProvider((TelegramKey, senderA));
        await using var workerB = BuildRouteProvider((TelegramKey, senderB));
        await using var scopeA = workerA.CreateAsyncScope();
        await using var scopeB = workerB.CreateAsyncScope();
        var contacts = scopeA.ServiceProvider.GetRequiredService<IContactRepository>();
        var campaigns = scopeA.ServiceProvider.GetRequiredService<ICampaignService>();
        var firstContact = await contacts.CreateAsync(Contact.Create([(ContactChannel.Telegram, "42")], DateTime.UtcNow), default);
        var secondContact = await contacts.CreateAsync(Contact.Create([(ContactChannel.Telegram, "43")], DateTime.UtcNow), default);
        var first = await campaigns.CreateCampaignAsync("First", "text", [firstContact.Id, secondContact.Id],
            [ContactChannel.Telegram], default, telegramBudgetStars: 0.1m);
        var other = await campaigns.CreateCampaignAsync("Other", "text", [firstContact.Id],
            [ContactChannel.Telegram], default, telegramBudgetStars: 0.1m);
        await campaigns.StartCampaignAsync(first.Id, default);

        var processorA = scopeA.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var processorB = scopeB.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var left = Assert.Single(await processorA.CaptureBatchAsync(1, "worker-A", Lease, default));
        var right = Assert.Single(await processorB.CaptureBatchAsync(1, "worker-B", Lease, default));
        await Task.WhenAll(processorA.ProcessAsync(left, default), processorB.ProcessAsync(right, default)).WaitAsync(Timeout);

        var request = Assert.Single(requests);
        Assert.True(request.Paid);
        var outcomes = new[] { await ReadDelivery(left.Id), await ReadDelivery(right.Id) };
        var sent = Assert.Single(outcomes, outcome => outcome.DeliveryStatus == DeliveryStatus.Sent);
        var declined = Assert.Single(outcomes, outcome => outcome.DeliveryStatus == DeliveryStatus.Failed);
        Assert.Equal(long.Parse(sent.AddressSnapshot!, System.Globalization.CultureInfo.InvariantCulture), request.Chat);
        Assert.DoesNotContain(requests, call =>
            call.Chat == long.Parse(declined.AddressSnapshot!, System.Globalization.CultureInfo.InvariantCulture));
        Assert.Contains("TelegramBudgetUnavailable", await Journal(declined.Id));
        Assert.Equal(0.1m, (await campaigns.GetCampaignAsync(first.Id, default))!.TelegramReservedStars);
        Assert.Equal(0m, (await campaigns.GetCampaignAsync(other.Id, default))!.TelegramReservedStars);

        await campaigns.StartCampaignAsync(other.Id, default);
        var independent = Assert.Single(await processorB.CaptureBatchAsync(1, "worker-B", Lease, default));
        await processorB.ProcessAsync(independent, default);
        Assert.Equal(2, requests.Count);
        Assert.Equal(0.1m, (await campaigns.GetCampaignAsync(other.Id, default))!.TelegramReservedStars);
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TelegramRateLimit_SharedBotPauseHoldsSecondWorkerAndRetryKeepsRoute(bool campaignExpires)
    {
        var retryAfter = TimeSpan.FromHours(36);
        var calls = 0;
        await using var server = await OperatorServer.Start(async context =>
        {
            var attempt = Interlocked.Increment(ref calls);
            context.Response.ContentType = "application/json";
            if (attempt == 1)
            {
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                await context.Response.WriteAsync("""{"ok":false,"error_code":429,"parameters":{"retry_after":129600}}""");
                return;
            }
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                ok = true,
                result = new { message_id = 1, chat = new { id = body.RootElement.GetProperty("chat_id").GetInt64() } }
            }));
        });

        // Два Worker одного бота: отдельные отправители и адаптеры, общий store и строка telegram_bot_quotas.
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var store = new PostgresSendQuotaStore(factory);
        var interval = TimeSpan.FromMilliseconds(33.5);
        var senderA = new TelegramSender(server.Url, new TelegramQuota(store, 123, interval));
        var senderB = new TelegramSender(server.Url, new TelegramQuota(store, 123, interval));
        await using var workerA = BuildRouteProvider((TelegramKey, senderA));
        await using var workerB = BuildRouteProvider((TelegramKey, senderB));

        Guid campaignId;
        await using (var scope = workerA.CreateAsyncScope())
        {
            var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
            var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
            var firstContact = await contacts.CreateAsync(Contact.Create([(ContactChannel.Telegram, "42")], DateTime.UtcNow), default);
            var secondContact = await contacts.CreateAsync(Contact.Create([(ContactChannel.Telegram, "43")], DateTime.UtcNow), default);
            campaignId = (await campaigns.CreateCampaignAsync("Quota", "text", [firstContact.Id, secondContact.Id],
                [ContactChannel.Telegram], default, [(ContactChannel.Telegram, "telegram-bot")])).Id;
            await campaigns.StartCampaignAsync(campaignId, default);
        }

        await using var scopeA = workerA.CreateAsyncScope();
        var processorA = scopeA.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var first = Assert.Single(await processorA.CaptureBatchAsync(1, "worker-A", Lease, default));
        await using var scopeB = workerB.CreateAsyncScope();
        var processorB = scopeB.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var second = Assert.Single(await processorB.CaptureBatchAsync(1, "worker-B", Lease, default));
        Assert.Equal("telegram-bot", first.Operator);
        await processorA.ProcessAsync(first, default);
        var deferred = await ReadDelivery(first.Id);
        Assert.Equal(DeliveryStatus.Waiting, deferred.DeliveryStatus);
        Assert.Equal("telegram-bot", deferred.Operator);
        Assert.Null(deferred.LockExpiresAt);
        Assert.InRange(deferred.NextAttemptAt!.Value - deferred.UpdatedAt,
            retryAfter - TimeSpan.FromMilliseconds(100), retryAfter + TimeSpan.FromMilliseconds(100));
        Assert.Equal(1, Volatile.Read(ref calls));

        await processorB.ProcessAsync(second, default).WaitAsync(Timeout);
        Assert.Equal(1, Volatile.Read(ref calls));
        var secondDeferred = await ReadDelivery(second.Id);
        Assert.Equal(DeliveryStatus.Waiting, secondDeferred.DeliveryStatus);
        Assert.Equal(0, secondDeferred.AttemptCount);
        Assert.Empty(await processorB.CaptureBatchAsync(2, "worker-B", Lease, default));
        Assert.Equal(0, await processorA.ReleaseExpiredLocksAsync(default));

        await using var db = await factory.CreateDbContextAsync();
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE telegram_bot_quotas
            SET limited_until = clock_timestamp() - interval '1 second', next_request_at = clock_timestamp() - interval '1 second'
            WHERE bot_id = 123;
            UPDATE deliveries SET next_attempt_at = clock_timestamp() - interval '1 second' WHERE campaign_id = {campaignId}
            """);
        if (campaignExpires)
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE campaigns SET expires_at = clock_timestamp() - interval '1 second' WHERE id = {campaignId}
                """);
            Assert.Empty(await processorA.CaptureBatchAsync(2, "worker-A", Lease, default));
            Assert.Equal(1, Volatile.Read(ref calls));
            return;
        }

        var retries = await processorA.CaptureBatchAsync(2, "worker-A", Lease, default);
        Assert.Equal(2, retries.Count);
        foreach (var retry in retries)
        {
            Assert.Equal("telegram-bot", retry.Operator);
            await processorA.ProcessAsync(retry, default);
            Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(retry.Id)).DeliveryStatus);
        }
        Assert.Equal(3, Volatile.Read(ref calls));
        Assert.Equal(CampaignStatus.Completed, (await scopeA.ServiceProvider.GetRequiredService<ICampaignRepository>()
            .GetAsync(campaignId, default))!.Status);
    }

    [PostgresFact]
    public async Task TelegramCircuitProbesOnlyForReadyWorkAndFailedGetMeDoesNotStartAttempt()
    {
        var sends = 0;
        var probes = 0;
        var probeAllowed = false;
        await using var server = await OperatorServer.Start(async context =>
        {
            context.Response.ContentType = "application/json";
            if (context.Request.Path == "/getMe")
            {
                Interlocked.Increment(ref probes);
                if (!Volatile.Read(ref probeAllowed))
                {
                    context.Response.StatusCode = 503;
                    return;
                }
                await context.Response.WriteAsync("""{"ok":true,"result":{"id":123,"is_bot":true}}""");
                return;
            }
            if (Interlocked.Increment(ref sends) <= 3)
            {
                context.Response.StatusCode = 503;
                return;
            }
            await context.Response.WriteAsync("""{"ok":true,"result":{"message_id":1,"chat":{"id":42}}}""");
        });
        var factory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        using var sender = new TelegramSender(server.Url, new TelegramQuota(new PostgresSendQuotaStore(factory),
            123, TimeSpan.FromMilliseconds(1)));
        await using var worker = BuildRouteProvider((TelegramKey, sender));
        await using var scope = worker.CreateAsyncScope();
        await using var db = await factory.CreateDbContextAsync();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        var recipient = await contacts.CreateAsync(Contact.Create([(ContactChannel.Telegram, "42")], DateTime.UtcNow), default);

        async Task<Delivery> StartAndCaptureAsync()
        {
            var campaign = await campaigns.CreateCampaignAsync("Circuit", "text", [recipient.Id], [ContactChannel.Telegram], default);
            await campaigns.StartCampaignAsync(campaign.Id, default);
            return Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, default));
        }

        for (var index = 0; index < 3; index++)
        {
            var delivery = await StartAndCaptureAsync();
            await Assert.ThrowsAsync<TestOperatorServiceException>(() => processor.ProcessAsync(delivery, default));
        }
        Assert.Equal(0, Volatile.Read(ref probes));
        Assert.Empty(await processor.CaptureBatchAsync(1, "worker-A", Lease, default));

        async Task ExpirePauseAsync() => await db.Database.ExecuteSqlRawAsync("""
            UPDATE telegram_bot_quotas SET circuit_open_until = clock_timestamp() - interval '1 second'
            WHERE bot_id = 123;
            UPDATE deliveries SET next_attempt_at = clock_timestamp() - interval '1 second'
            WHERE next_attempt_at IS NOT NULL
            """);

        await ExpirePauseAsync();
        Assert.Empty(await processor.CaptureBatchAsync(1, "worker-A", Lease, default));
        Assert.Equal(0, Volatile.Read(ref probes));

        var probeDelivery = await StartAndCaptureAsync();
        await processor.ProcessAsync(probeDelivery, default);
        var deferred = await ReadDelivery(probeDelivery.Id);
        Assert.Equal(DeliveryStatus.Waiting, deferred.DeliveryStatus);
        Assert.Equal(0, deferred.AttemptCount);
        Assert.Equal(1, Volatile.Read(ref probes));
        Assert.Equal(3, Volatile.Read(ref sends));

        await ExpirePauseAsync();
        Volatile.Write(ref probeAllowed, true);
        var trial = Assert.Single(await processor.CaptureBatchAsync(1, "worker-A", Lease, default));
        await processor.ProcessAsync(trial, default);
        Assert.Equal(probeDelivery.Id, trial.Id);
        Assert.Equal(DeliveryStatus.Sent, (await ReadDelivery(trial.Id)).DeliveryStatus);
        Assert.Equal(2, Volatile.Read(ref probes));
        Assert.Equal(4, Volatile.Read(ref sends));
    }

    [PostgresFact]
    public async Task CampaignExpiry_DuringTelegramQuotaWaitDoesNotRegisterOrSend()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var permitted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var quota = FakeItEasy.A.Fake<ITelegramQuota>();
        FakeItEasy.A.CallTo(() => quota.WaitForPermitAsync(FakeItEasy.A<CancellationToken>._))
            .ReturnsLazily(_ => { entered.TrySetResult(); return permitted.Task; });
        var calls = 0;
        await using var server = await OperatorServer.Start(context =>
        {
            Interlocked.Increment(ref calls);
            context.Response.StatusCode = 500;
            return Task.CompletedTask;
        });
        using var sender = new TelegramSender(server.Url, quota);
        await using var worker = BuildRouteProvider((TelegramKey, sender));
        await using var scope = worker.CreateAsyncScope();
        await using var control = worker.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var contact = await services.GetRequiredService<IContactRepository>()
            .CreateAsync(Contact.Create([(ContactChannel.Telegram, "42")], DateTime.UtcNow), default);
        var campaigns = services.GetRequiredService<ICampaignService>();
        var campaign = await campaigns.CreateCampaignAsync("Quota", "text", [contact.Id], [ContactChannel.Telegram], default);
        await campaigns.StartCampaignAsync(campaign.Id, default);
        var processor = services.GetRequiredService<IDeliveryProcessingService>();
        var delivery = Assert.Single(await processor.CaptureBatchAsync(1, "quota-worker", Lease, default));
        var processing = processor.ProcessAsync(delivery, default);
        await entered.Task.WaitAsync(Timeout);
        try
        {
            Assert.Equal(0, (await ReadDelivery(delivery.Id)).AttemptCount);
            await control.ServiceProvider.GetRequiredService<AppDbContext>().Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE campaigns SET expires_at = statement_timestamp() WHERE id = {campaign.Id}");
        }
        finally
        {
            permitted.TrySetResult();
            await processing.WaitAsync(Timeout);
        }
        Assert.Equal(0, Volatile.Read(ref calls));
        Assert.Equal(0, (await ReadDelivery(delivery.Id)).AttemptCount);
    }

    [PostgresFact]
    public async Task AllowedPairsFilterBeforeLimitAndLeaveForbiddenRowsUntouched()
    {
        using var channelA = ChannelRegistry.Register(new NamedChannel("filter-a"));
        using var channelB = ChannelRegistry.Register(new NamedChannel("filter-b"));
        OperatorKey ax = new("filter-a", "x");
        OperatorKey ay = new("filter-a", "y");
        OperatorKey bx = new("filter-b", "x");
        OperatorKey by = new("filter-b", "y");
        await using var provider = BuildProvider(services =>
        {
            foreach (var key in new[] { ax, ay, bx, by })
                services.AddOperatorRoute(key, enabled: true);
        });
        var contactA = await CreateContactAsync(provider, ax.Channel, "1");
        var contactB = await CreateContactAsync(provider, bx.Channel, "2");
        // Порядок по Id: перекрёстные (a,y), (b,x) впереди, затем разрешённые (a,x), (b,y), затем ещё запрещённые.
        OperatorKey[] pairs = [ay, bx, ax, by, ay, bx];
        Guid[] contactIds = [contactA, contactB, contactA, contactB, contactA, contactB];
        var campaignIds = new List<Guid>();
        for (var i = 0; i < pairs.Length; i++)
            campaignIds.Add(await CreateStartedCampaignAsync(provider, contactIds[i], pairs[i].Channel, pairs[i].Name, $"Filter {i}"));
        var oldIds = new Guid[pairs.Length];
        var newIds = new Guid[pairs.Length];
        for (var i = 0; i < pairs.Length; i++)
        {
            oldIds[i] = await DeliveryId(campaignIds[i]);
            newIds[i] = Guid.Parse($"00000000-0000-0000-0000-{i + 1:D12}");
        }
        await RenameDeliveriesAsync(oldIds, newIds);
        var before = new Dictionary<Guid, Delivery>();
        foreach (var id in newIds)
            before[id] = await ReadDelivery(id);

        await using (var scope = provider.CreateAsyncScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
            // BatchSize=2: две запрещённые строки впереди заняли бы LIMIT, поэтому фильтр обязан работать до него.
            var allowed = await processor.CaptureBatchAsync(2, "worker-local", Lease, default,
                new HashSet<OperatorKey> { ax, by });
            Assert.Equal(new[] { newIds[2], newIds[3] }, allowed.Select(delivery => delivery.Id));
            Assert.Equal(new[] { ax, by }, allowed.Select(delivery => new OperatorKey(delivery.Channel, delivery.Operator!)));
            Assert.All(allowed, delivery =>
            {
                Assert.Equal("worker-local", delivery.WorkerId);
                Assert.NotNull(delivery.LockExpiresAt);
            });
            Assert.Empty(await processor.CaptureBatchAsync(2, "worker-local", Lease, default,
                new HashSet<OperatorKey> { ax, by }));
        }

        foreach (var index in new[] { 0, 1, 4, 5 })
        {
            var stored = await ReadDelivery(newIds[index]);
            Assert.Equal(DeliveryStatus.Waiting, stored.DeliveryStatus);
            Assert.Null(stored.WorkerId);
            Assert.Null(stored.LockExpiresAt);
            Assert.Equal(Snapshot(before[newIds[index]]), Snapshot(stored));
        }
        foreach (var index in new[] { 2, 3 })
        {
            var stored = await ReadDelivery(newIds[index]);
            Assert.Equal(DeliveryStatus.InProgress, stored.DeliveryStatus);
            Assert.Equal(pairs[index], new OperatorKey(stored.Channel, stored.Operator!));
            Assert.Equal("worker-local", stored.WorkerId);
            Assert.NotNull(stored.LockExpiresAt);
        }
    }

    [PostgresFact]
    public async Task EmptyAllowedSetCapturesNothingAndLeavesQueueAndJournalUnchanged()
    {
        var campaignId = await CreateStartedCampaignAsync();
        var deliveryId = await DeliveryId(campaignId);
        var before = await ReadDelivery(deliveryId);
        var journalBefore = await Journal(deliveryId);
        await using var scope = _provider!.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();

        Assert.Empty(await processor.CaptureBatchAsync(10, "worker-empty", Lease, default, new HashSet<OperatorKey>()));

        Assert.Equal(Snapshot(before), Snapshot(await ReadDelivery(deliveryId)));
        Assert.Equal(journalBefore, await Journal(deliveryId));
        var stored = await ReadDelivery(deliveryId);
        Assert.Equal(DeliveryStatus.Waiting, stored.DeliveryStatus);
        Assert.Null(stored.WorkerId);
        Assert.Null(stored.LockExpiresAt);
    }

    [PostgresFact]
    public async Task LegacyNullIsCapturedOnlyByAllowedSetWithChannelKeyOwner()
    {
        using var registration = ChannelRegistry.Register(new NamedChannel("owner-a"));
        var ownerSender = new FakeMessageSender();
        var otherSender = new FakeMessageSender();
        var ownerKey = new OperatorKey("owner-a", "x/owner");
        var otherKey = new OperatorKey("owner-a", "y");
        await using var provider = BuildProvider(services =>
        {
            services.AddOperatorRoute(ownerKey, enabled: true, legacyChannelKey: true);
            services.AddOperatorRoute(otherKey, enabled: true);
            services.AddKeyedSingleton<IMessageSender>(ownerKey, ownerSender);
            services.AddKeyedSingleton<IMessageSender>(otherKey, otherSender);
            services.AddKeyedSingleton<IMessageSender>(ownerKey.Channel, ownerSender);
        });
        Assert.Equal(ownerKey, provider.GetRequiredService<IOperatorCatalog>().LegacyOwner("owner-a"));

        var contactId = await CreateContactAsync(provider, "owner-a", "1");
        var ownerCampaignId = await CreateStartedCampaignAsync(provider, contactId, "owner-a", ownerKey.Name, "Owner");
        var otherCampaignId = await CreateStartedCampaignAsync(provider, contactId, "owner-a", otherKey.Name, "Other");
        var legacyCampaignId = await CreateStartedCampaignAsync(provider, contactId, "owner-a", ownerKey.Name, "Legacy");
        await using (var scope = provider.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE campaign_channels SET operator = NULL WHERE campaign_id = {legacyCampaignId}");
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE deliveries SET operator = NULL WHERE campaign_id = {legacyCampaignId}");
        }

        await using (var scope = provider.CreateAsyncScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
            var otherBatch = await processor.CaptureBatchAsync(10, "worker-other", Lease, default,
                new HashSet<OperatorKey> { otherKey });
            Assert.Equal(otherCampaignId, Assert.Single(otherBatch).CampaignId);
            Assert.Equal(otherKey.Name, otherBatch[0].Operator);
        }

        var ownerDelivery = await ReadDelivery(ownerCampaignId, "owner-a");
        Assert.Equal(DeliveryStatus.Waiting, ownerDelivery.DeliveryStatus);
        Assert.Null(ownerDelivery.WorkerId);
        var waitingLegacy = await ReadDelivery(legacyCampaignId, "owner-a");
        Assert.Equal(DeliveryStatus.Waiting, waitingLegacy.DeliveryStatus);
        Assert.Null(waitingLegacy.WorkerId);
        Assert.Null(waitingLegacy.LockExpiresAt);

        await using (var scope = provider.CreateAsyncScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
            var ownerBatch = await processor.CaptureBatchAsync(10, "worker-owner", Lease, default,
                new HashSet<OperatorKey> { ownerKey });
            Assert.Equal(2, ownerBatch.Count);
            Assert.Contains(ownerBatch, delivery => delivery.Id == ownerDelivery.Id && delivery.Operator == ownerKey.Name);
            var capturedLegacy = Assert.Single(ownerBatch, delivery => delivery.CampaignId == legacyCampaignId);
            Assert.Null(capturedLegacy.Operator);
            Assert.Equal("owner-a", capturedLegacy.Channel);
            Assert.Equal("worker-owner", capturedLegacy.WorkerId);
            Assert.NotNull(capturedLegacy.LockExpiresAt);
        }
        Assert.Equal(DeliveryStatus.InProgress, (await ReadDelivery(legacyCampaignId, "owner-a")).DeliveryStatus);
        Assert.Null((await ReadDelivery(legacyCampaignId, "owner-a")).Operator);
        Assert.Equal("worker-owner", (await ReadDelivery(legacyCampaignId, "owner-a")).WorkerId);
    }

    [PostgresFact]
    public async Task ParallelCapturesWithDisjointAllowedSetsBatchSize1HaveSingleOwnerAndValidLease()
    {
        var otherKey = new OperatorKey(ContactChannel.Email, "Other");
        var localSender = new FakeMessageSender();
        var httpSender = new FakeMessageSender();
        var otherSender = new FakeMessageSender();
        await using var provider = BuildRouteProvider((LocalKey, localSender), (HttpKey, httpSender), (otherKey, otherSender));
        var contactId = await CreateContactAsync(provider, ContactChannel.Email, "parallel@example.test");
        var localIds = new List<Guid>
        {
            await DeliveryId(await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email, LocalName, "A1")),
            await DeliveryId(await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email, LocalName, "A2"))
        };
        var httpIds = new List<Guid>
        {
            await DeliveryId(await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email, HttpName, "B1")),
            await DeliveryId(await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email, HttpName, "B2"))
        };
        var otherId = await DeliveryId(await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email, otherKey.Name, "Other"));
        var otherBefore = await ReadDelivery(otherId);
        var allowedA = new HashSet<OperatorKey> { LocalKey };
        var allowedB = new HashSet<OperatorKey> { HttpKey };
        var before = await DatabaseNow();
        var capturedIds = new List<Guid>();
        for (var round = 0; round < 2; round++)
        {
            var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var taskA = CaptureOnceAsync(provider, "worker-A", allowedA, barrier.Task);
            var taskB = CaptureOnceAsync(provider, "worker-B", allowedB, barrier.Task);
            barrier.SetResult();
            var results = await Task.WhenAll(taskA, taskB).WaitAsync(Timeout);
            Assert.Equal("worker-A", results[0].Worker);
            Assert.Equal("worker-B", results[1].Worker);
            var batchA = Assert.Single(results[0].Batch);
            var batchB = Assert.Single(results[1].Batch);
            Assert.Equal(LocalName, batchA.Operator);
            Assert.Equal(HttpName, batchB.Operator);
            Assert.Equal("worker-A", batchA.WorkerId);
            Assert.Equal("worker-B", batchB.WorkerId);
            capturedIds.Add(batchA.Id);
            capturedIds.Add(batchB.Id);
        }
        var after = await DatabaseNow();
        Assert.Equal(4, capturedIds.Distinct().Count());
        Assert.Equal(localIds.Concat(httpIds).Order(), capturedIds.Order());

        var dbNow = await DatabaseNow();
        foreach (var id in localIds)
        {
            var stored = await ReadDelivery(id);
            Assert.Equal(DeliveryStatus.InProgress, stored.DeliveryStatus);
            Assert.Equal("worker-A", stored.WorkerId);
            Assert.NotNull(stored.LockExpiresAt);
            Assert.InRange(stored.UpdatedAt, before, after);
            Assert.Equal(stored.UpdatedAt.Add(Lease), stored.LockExpiresAt);
            Assert.True(stored.LockExpiresAt > dbNow);
        }
        foreach (var id in httpIds)
        {
            var stored = await ReadDelivery(id);
            Assert.Equal(DeliveryStatus.InProgress, stored.DeliveryStatus);
            Assert.Equal("worker-B", stored.WorkerId);
            Assert.NotNull(stored.LockExpiresAt);
            Assert.InRange(stored.UpdatedAt, before, after);
            Assert.Equal(stored.UpdatedAt.Add(Lease), stored.LockExpiresAt);
            Assert.True(stored.LockExpiresAt > dbNow);
        }
        Assert.Equal(Snapshot(otherBefore), Snapshot(await ReadDelivery(otherId)));
        Assert.Equal(DeliveryStatus.Waiting, (await ReadDelivery(otherId)).DeliveryStatus);
    }

    [PostgresFact]
    public async Task CaptureSkipsRowLockedByAnotherTransactionAndTakesNextAllowed()
    {
        var sender = new FakeMessageSender();
        await using var provider = BuildRouteProvider((LocalKey, sender), (HttpKey, new FakeMessageSender()));
        var contactId = await CreateContactAsync(provider, ContactChannel.Email, "locked@example.test");
        var firstCampaign = await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email, LocalName, "First");
        var secondCampaign = await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email, LocalName, "Second");
        var firstId = await DeliveryId(firstCampaign);
        var secondId = await DeliveryId(secondCampaign);
        var firstNewId = Guid.Parse("00000000-0000-0000-0000-000000000101");
        var secondNewId = Guid.Parse("00000000-0000-0000-0000-000000000102");
        await RenameDeliveriesAsync([firstId, secondId], [firstNewId, secondNewId]);
        firstId = firstNewId;
        secondId = secondNewId;
        var allowed = new HashSet<OperatorKey> { LocalKey };

        await using var blockerScope = provider.CreateAsyncScope();
        var blockerDb = blockerScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await blockerDb.Database.BeginTransactionAsync();
        await blockerDb.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT id FROM deliveries WHERE id = {firstId} FOR UPDATE");

        Guid capturedId;
        await using (var scope = provider.CreateAsyncScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var captured = Assert.Single(await processor.CaptureBatchAsync(1, "worker-B", Lease, deadline.Token, allowed)
                .WaitAsync(Timeout));
            Assert.False(deadline.IsCancellationRequested);
            capturedId = captured.Id;
            Assert.Equal(secondId, captured.Id);
            Assert.Equal("worker-B", captured.WorkerId);
            Assert.Equal(LocalName, captured.Operator);
        }
        Assert.Equal(DeliveryStatus.Waiting, (await ReadDelivery(firstId)).DeliveryStatus);
        Assert.Null((await ReadDelivery(firstId)).WorkerId);
        Assert.Equal(DeliveryStatus.InProgress, (await ReadDelivery(secondId)).DeliveryStatus);
        Assert.Equal("worker-B", (await ReadDelivery(secondId)).WorkerId);

        await transaction.CommitAsync();
        await using (var scope = provider.CreateAsyncScope())
        {
            var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
            var next = Assert.Single(await processor.CaptureBatchAsync(1, "worker-C", Lease, default, allowed));
            Assert.Equal(firstId, next.Id);
            Assert.Equal("worker-C", next.WorkerId);
            Assert.NotNull(next.LockExpiresAt);
        }
        Assert.Equal(DeliveryStatus.InProgress, (await ReadDelivery(firstId)).DeliveryStatus);
        Assert.Equal("worker-C", (await ReadDelivery(firstId)).WorkerId);
        Assert.Equal("worker-B", (await ReadDelivery(secondId)).WorkerId);
        Assert.Equal(secondId, capturedId);
    }

    [PostgresFact]
    public async Task CancelledAllowedCaptureLeavesDeliveryAndJournalUnchanged()
    {
        var sender = new FakeMessageSender();
        await using var provider = BuildRouteProvider((LocalKey, sender));
        var contactId = await CreateContactAsync(provider, ContactChannel.Email, "cancelled@example.test");
        var campaignId = await CreateStartedCampaignAsync(provider, contactId, ContactChannel.Email, LocalName, "Cancelled");
        var deliveryId = await DeliveryId(campaignId);
        var before = await ReadDelivery(deliveryId);
        var journalBefore = await Journal(deliveryId);
        var allowed = new HashSet<OperatorKey> { LocalKey };

        await using var blockerScope = provider.CreateAsyncScope();
        var blockerDb = blockerScope.ServiceProvider.GetRequiredService<AppDbContext>();
        await using var transaction = await blockerDb.Database.BeginTransactionAsync();
        await blockerDb.Database.ExecuteSqlRawAsync("LOCK TABLE deliveries IN ACCESS EXCLUSIVE MODE");

        await using var scope = provider.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.Database.OpenConnectionAsync();
        var pid = await db.Database.SqlQuery<int>($"SELECT pg_backend_pid() AS \"Value\"").SingleAsync();
        using var cancellation = new CancellationTokenSource();
        var capture = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>()
            .CaptureBatchAsync(1, "worker-cancelled", Lease, cancellation.Token, allowed);
        await WaitBlocked(pid);
        cancellation.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture.WaitAsync(Timeout));
        await transaction.RollbackAsync();

        Assert.Equal(Snapshot(before), Snapshot(await ReadDelivery(deliveryId)));
        Assert.Equal(journalBefore, await Journal(deliveryId));
        var stored = await ReadDelivery(deliveryId);
        Assert.Equal(DeliveryStatus.Waiting, stored.DeliveryStatus);
        Assert.Null(stored.WorkerId);
        Assert.Null(stored.LockExpiresAt);
        Assert.Empty(sender.Requests);
    }

    private async Task<(string Worker, IReadOnlyList<Delivery> Batch)> CaptureOnceAsync(ServiceProvider provider,
        string worker, IReadOnlySet<OperatorKey> allowed, Task barrier)
    {
        await using var scope = provider.CreateAsyncScope();
        var processor = scope.ServiceProvider.GetRequiredService<IDeliveryProcessingService>();
        await barrier;
        return (worker, await processor.CaptureBatchAsync(1, worker, Lease, default, allowed));
    }

    private ServiceProvider BuildProvider(Action<IServiceCollection> configureRoutes)
    {
        var services = new ServiceCollection();
        services.AddStorage(_connectionString).AddDeliveryProcessing();
        configureRoutes(services);
        services.AddScoped<ICampaignService, CampaignService>();
        return services.BuildServiceProvider();
    }

    private static async Task<Guid> CreateContactAsync(ServiceProvider provider, string channel, string address)
    {
        await using var scope = provider.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        return (await contacts.CreateAsync(Contact.Create([(channel, address)], DateTime.UtcNow), default)).Id;
    }

    private static async Task<Guid> CreateStartedCampaignAsync(ServiceProvider provider, Guid contactId,
        string channel, string operatorName, string name)
    {
        await using var scope = provider.CreateAsyncScope();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var campaign = await campaigns.CreateCampaignAsync(name, "text", [contactId], [channel], default,
            [(channel, operatorName)]);
        await campaigns.StartCampaignAsync(campaign.Id, default);
        return campaign.Id;
    }

    private async Task RenameDeliveriesAsync(Guid[] oldIds, Guid[] newIds)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        for (var i = 0; i < oldIds.Length; i++)
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE deliveries SET id = {newIds[i]} WHERE id = {oldIds[i]}");
    }

    private ServiceProvider BuildRouteProvider(params (OperatorKey Key, IMessageSender Sender)[] pairs)
    {
        var services = new ServiceCollection();
        services.AddStorage(_connectionString).AddDeliveryProcessing();
        var legacyChannels = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, sender) in pairs)
        {
            // Один согласованный владелец канального ключа на канал: только он объявляет и регистрирует ключ.
            var legacy = legacyChannels.Add(key.Channel);
            services.AddOperatorRoute(key, enabled: true, legacyChannelKey: legacy);
            services.AddKeyedSingleton<IMessageSender>(key, sender);
            if (legacy)
                services.AddKeyedSingleton<IMessageSender>(key.Channel, sender);
        }
        services.AddScoped<ICampaignService, CampaignService>();
        return services.BuildServiceProvider();
    }

    private ServiceProvider BuildLateProvider(IMessageSender sender, Action onProcessed)
    {
        var services = new ServiceCollection();
        services.AddStorage(_connectionString).AddDeliveryProcessing();
        services.AddOperatorRoute(LocalKey, enabled: true, legacyChannelKey: true, requiresIsolation: true);
        services.AddKeyedSingleton<IMessageSender>(LocalKey, sender);
        services.AddKeyedSingleton<IMessageSender>(LocalKey.Channel, sender);
        var captures = new CaptureLog();
        services.AddScoped<IDeliveryProcessingService>(provider =>
            new RecordingDeliveryProcessingService(provider.GetRequiredService<DeliveryProcessingService>(), captures, onProcessed));
        services.AddScoped<ICampaignService, CampaignService>();
        return services.BuildServiceProvider();
    }

    private static DeliveryWorker CreateRouteWorker(ServiceProvider provider, int parallelism, string workerId,
        Serilog.ILogger logger) => new(provider.GetRequiredService<IServiceScopeFactory>(),
        Options.Create(new DeliveryWorkerOptions
        {
            Parallelism = parallelism,
            BatchSize = 1,
            LockDuration = TimeSpan.FromSeconds(30),
            IdleDelay = TimeSpan.FromMilliseconds(20),
            RecoveryInterval = TimeSpan.FromMilliseconds(50),
            ErrorDelay = TimeSpan.FromMilliseconds(20)
        }), logger, identity: new WorkerIdentity(workerId),
        operators: provider.GetRequiredService<IChannelOperatorAvailability>(),
        catalog: provider.GetRequiredService<IOperatorCatalog>());

    private async Task<ServiceProvider> BuildSchedulingProvider(
        FakeMessageSender sharedEmailSender, FakeMessageSender sharedProbeSender,
        FakeMessageSender isolatedSender, FakeMessageSender telegramSender, CaptureLog captures)
    {
        var services = new ServiceCollection();
        services.AddStorage(_connectionString).AddDeliveryProcessing();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test"
        }).Build();
        await services.AddWorkerOperatorsAsync(configuration, PackCallConfiguration.ParseEnvironment(configuration),
            [new ProbeOperatorModule(ProbeKey, sharedProbeSender)]);
        services.AddOperatorRoute(LocalKey, enabled: true);
        services.AddKeyedSingleton<IMessageSender>(LocalKey, sharedEmailSender);
        services.AddOperatorRoute(HttpKey, enabled: true, requiresIsolation: true);
        services.AddKeyedSingleton<IMessageSender>(HttpKey, isolatedSender);
        services.AddOperatorRoute(TelegramKey, enabled: true, requiresIsolation: true);
        services.AddKeyedSingleton<IMessageSender>(TelegramKey, telegramSender);
        services.AddScoped<IDeliveryProcessingService>(provider =>
            new RecordingDeliveryProcessingService(provider.GetRequiredService<DeliveryProcessingService>(), captures));
        services.AddScoped<ICampaignService, CampaignService>();
        return services.BuildServiceProvider();
    }

    private async Task<ServiceProvider> BuildThreeChannelProvider(
        FakeMessageSender emailSender, FakeMessageSender telegramSender, FakeMessageSender probeSender)
    {
        var services = new ServiceCollection();
        services.AddStorage(_connectionString).AddDeliveryProcessing();
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test"
        }).Build();
        // Пробный оператор подключается модулем через явный список, без правок общей регистрации.
        await services.AddWorkerOperatorsAsync(configuration, PackCallConfiguration.ParseEnvironment(configuration),
            [new ProbeOperatorModule(ProbeKey, probeSender)]);
        services.AddOperatorRoute(LocalKey, enabled: true);
        services.AddKeyedSingleton<IMessageSender>(LocalKey, emailSender);
        services.AddOperatorRoute(TelegramKey, enabled: true, requiresIsolation: true);
        services.AddKeyedSingleton<IMessageSender>(TelegramKey, telegramSender);
        services.AddScoped<ICampaignService, CampaignService>();
        return services.BuildServiceProvider();
    }

    private async Task<Dictionary<string, Guid>> CreateThreeChannelCampaignsAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var contact = await contacts.CreateAsync(Contact.Create([
            (ContactChannel.Email, "route@example.test"), (ContactChannel.Telegram, "42"), ("probe", "42")
        ], DateTime.UtcNow), default);
        var ids = new Dictionary<string, Guid>();
        foreach (var (channel, operatorName) in new[]
        {
            (ContactChannel.Email, LocalName), (ContactChannel.Telegram, "telegram-bot"), ("probe", "probe-fake")
        })
        {
            var campaign = await campaigns.CreateCampaignAsync($"Route {channel}", "text", [contact.Id],
                [channel], default, [(channel, operatorName)]);
            await campaigns.StartCampaignAsync(campaign.Id, default);
            ids[channel] = campaign.Id;
        }
        return ids;
    }

    private async Task<Guid> CreateExtraTelegramCampaignAsync(ServiceProvider provider)
    {
        await using var scope = provider.CreateAsyncScope();
        var contacts = scope.ServiceProvider.GetRequiredService<IContactRepository>();
        var campaigns = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        var extraContact = await contacts.CreateAsync(
            Contact.Create([(ContactChannel.Telegram, "43")], DateTime.UtcNow), default);
        var extra = await campaigns.CreateCampaignAsync("Extra telegram", "text", [extraContact.Id],
            [ContactChannel.Telegram], default, [(ContactChannel.Telegram, "telegram-bot")]);
        await campaigns.StartCampaignAsync(extra.Id, default);
        return await DeliveryId(extra.Id);
    }

    private async Task<Guid> DeliveryId(Guid campaignId)
    {
        await using var scope = _provider!.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Deliveries.AsNoTracking()
            .Where(delivery => delivery.CampaignId == campaignId).Select(delivery => delivery.Id).SingleAsync();
    }

    private async Task<Delivery> ReadDelivery(Guid campaignId, string channel)
    {
        await using var scope = _provider!.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Deliveries.AsNoTracking()
            .SingleAsync(delivery => delivery.CampaignId == campaignId && delivery.Channel == channel);
    }

    private static async Task WaitUntilAsync(Func<Task<bool>> probe)
    {
        using var deadline = new CancellationTokenSource(Timeout);
        while (!await probe())
            await Task.Delay(25, deadline.Token);
    }

    private async Task WaitForSentJournalAsync(Guid deliveryId)
    {
        await WaitUntilAsync(async () =>
        {
            using var journal = JsonDocument.Parse(await Journal(deliveryId));
            return journal.RootElement.EnumerateArray().Any(entry =>
                entry.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Sent);
        });
    }

    private static string AllowedKey(IReadOnlySet<OperatorKey>? allowed) => allowed is null
        ? "null"
        : string.Join(",", allowed.OrderBy(key => key.Channel, StringComparer.Ordinal)
            .ThenBy(key => key.Name, StringComparer.Ordinal).Select(key => $"{key.Channel}/{key.Name}"));

    private sealed class CaptureLog
    {
        private readonly object _gate = new();
        private readonly List<IReadOnlySet<OperatorKey>?> _allowed = [];

        public void Add(IReadOnlySet<OperatorKey>? allowed)
        {
            lock (_gate) _allowed.Add(allowed is null ? null : new HashSet<OperatorKey>(allowed));
        }

        public IReadOnlyList<IReadOnlySet<OperatorKey>?> Snapshot()
        {
            lock (_gate) return _allowed.ToArray();
        }
    }

    private sealed class RecordingDeliveryProcessingService(IDeliveryProcessingService inner, CaptureLog captures,
        Action? onProcessed = null)
        : IDeliveryProcessingService
    {
        public Task<IReadOnlyList<Delivery>> CaptureBatchAsync(
            int batchSize, string workerId, TimeSpan lockDuration, CancellationToken ct,
            IReadOnlySet<OperatorKey>? allowed = null)
        {
            captures.Add(allowed);
            return inner.CaptureBatchAsync(batchSize, workerId, lockDuration, ct, allowed);
        }

        public async Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null)
        {
            try { await inner.ProcessAsync(delivery, ct, shutdownCt, canStart); }
            finally { onProcessed?.Invoke(); }
        }
        public Task<int> ReleaseExpiredLocksAsync(CancellationToken ct) => inner.ReleaseExpiredLocksAsync(ct);
        public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) =>
            inner.CompleteCampaignIfFinishedAsync(campaignId, ct);
    }

    private sealed class ProbeOperatorModule(OperatorKey key, FakeMessageSender sender) : IOperatorModule
    {
        public OperatorKey Key => key;
        public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];
        public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment) =>
            new(true, null);

        public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
        {
            services.AddKeyedSingleton<IMessageSender>(Key, sender);
            return Task.CompletedTask;
        }
    }

    // Канал с произвольным именем для фактов коллизии имён с '/'.
    private sealed class NamedChannel(string name) : IChannel
    {
        public string Name => name;
        public string? ValidateMessage(string text) => null;

        public string NormalizeAddress(string? address)
        {
            var value = address?.Trim() ?? "";
            if (value.Length == 0)
                throw new ContactValidationException("Укажите адрес пробного канала.");
            return value;
        }
    }
}
