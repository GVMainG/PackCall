using System.Data.Common;
using System.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using PackCall.Core;
using PackCall.Core.Entities;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Repositories;
using PackCall.Operators.Telegram.TelegramBot;
using Xunit.Abstractions;

namespace PackCall.Core.Test;

public sealed class Epic179Probe(ITestOutputHelper output) : PostgresTestBase
{
    [PostgresFact]
    public async Task CampaignCard()
    {
        await using var scope = _provider!.CreateAsyncScope();
        var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<AppDbContext>>();
        var counter = new Reads();
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(new NpgsqlConnectionStringBuilder(_connectionString) { Pooling = true }.ConnectionString)
            .AddInterceptors(counter).Options;
        await using var db = new AppDbContext(options);
        var repository = new CampaignRepository(db, factory);
        var service = GetCampaignService(scope);
        var empty = (await service.CreateCampaignAsync("Empty", "Text", null, ["email"], default)).Id;
        await Compare("empty", empty, new(0, 0, 0, 0, 0, 0, 0), 0, 0);

        await db.Database.ExecuteSqlRawAsync("""
            INSERT INTO contacts(id, created_at) SELECT gen_random_uuid(), now() FROM generate_series(1, 2000);
            INSERT INTO contact_channels(id, contact_id, channel, address)
                SELECT gen_random_uuid(), id, 'email', id::text || '@example.test' FROM contacts;
            INSERT INTO contact_channels(id, contact_id, channel, address)
                SELECT gen_random_uuid(), id, 'telegram', (row_number() OVER (ORDER BY id))::text FROM contacts;
            """);
        var mixed = (await service.CreateCampaignAsync("Mixed", "Text", null, ["email", "telegram"], default)).Id;
        await Compare("waiting", mixed, new(4000, 4000, 0, 0, 0, 0, 0), 2000, 0);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE campaigns SET status = {(int)CampaignStatus.InProgress}, started_at = now(),
                expires_at = now() + interval '1 hour' WHERE id = {mixed};
            WITH ranked AS (
                SELECT id, dense_rank() OVER (ORDER BY contact_id) AS n
                FROM deliveries WHERE campaign_id = {mixed}
            )
            UPDATE deliveries SET delivery_status = CASE WHEN ranked.n <= 500 THEN 2
                WHEN ranked.n <= 800 THEN -1 WHEN ranked.n <= 1100 THEN 3 WHEN ranked.n <= 1400 THEN 4
                WHEN ranked.n <= 1600 THEN 1 ELSE 0 END
            FROM ranked WHERE deliveries.id = ranked.id
            """);
        await Compare("mixed", mixed, new(4000, 800, 400, 1000, 600, 600, 600), 2000, 500);

        async Task Compare(string label, Guid id, DeliveryStatusCounts status, long planned, long confirmed)
        {
            for (var i = 0; i < 10; i++) await Read();
            counter.Commands = 0;
            await Measure(label, 60, Read);
            output.WriteLine($"{label} SQL reads/call: {counter.Commands / 60.0:F1}");

            async Task Read()
            {
                var details = (await repository.GetDetailsAsync(id, default))!;
                Assert.Equal(status, details.Deliveries);
                Assert.Equal(planned, details.PlannedReachCount);
                Assert.Equal(confirmed, details.ConfirmedReachCount);
            }
        }
    }

    [PostgresFact]
    public async Task RegistrationPoll()
    {
        var connections = new HashSet<string>();
        await using var server = await OperatorServer.Start(async context =>
        {
            lock (connections) connections.Add(context.Connection.Id);
            const string response = """{"ok":true,"result":[]}""";
            context.Response.ContentLength = response.Length;
            await context.Response.WriteAsync(response);
        });
        var endpoint = new Uri(server.Url, "/bot123:test-marker/sendMessage");
        var transport = new TelegramRegistrationTransport();
        try
        {
            for (var i = 0; i < 10; i++) await Poll();
            lock (connections) connections.Clear();
            await Measure("empty-poll", 60, Poll);
            lock (connections) output.WriteLine($"poll TCP connections across 60 requests: {connections.Count}");
        }
        finally
        {
            if ((object)transport is IDisposable disposable) disposable.Dispose();
        }

        async Task Poll() => Assert.Empty(await transport.GetUpdatesAsync(endpoint, 1, default));
    }

    [PostgresTheory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ImportBatch(bool conflict)
    {
        const int contactCount = 100;
        const int occupiedIndex = 42;
        var plainFactory = _provider!.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using var db = await plainFactory.CreateDbContextAsync();
        var competitor = new ContactRepository(db, plainFactory);
        var contacts = Enumerable.Range(0, contactCount)
            .Select(index => Contact.Create([("email", $"contact-{index}@example.test")], DateTime.UtcNow))
            .ToArray();
        var interceptor = new ImportRace(conflict ? () => competitor.CreateAsync(Contact.Create(
            [("email", $"contact-{occupiedIndex}@example.test")], DateTime.UtcNow), default) : null);
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(_connectionString)
            .AddInterceptors(interceptor).Options;
        var repository = new ContactRepository(db, new ContextFactory(options));
        var start = Stopwatch.GetTimestamp();
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var result = await repository.ImportAsync(contacts, default);
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        Assert.Equal(Enumerable.Range(0, contactCount).Select(index => !conflict || index != occupiedIndex), result);
        Assert.Equal(contactCount, await db.Contacts.CountAsync());
        Assert.Equal(conflict ? contactCount + 1 : 1, interceptor.SaveAttempts);
        output.WriteLine($"import conflict={conflict} saves={interceptor.SaveAttempts} ms={elapsed:F3} B={bytes}");
    }

    private sealed class ContextFactory(DbContextOptions<AppDbContext> options) : IDbContextFactory<AppDbContext>
    {
        public AppDbContext CreateDbContext() => new(options);
    }

    private sealed class ImportRace(Func<Task>? occupyAddress) : SaveChangesInterceptor
    {
        public int SaveAttempts { get; private set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (++SaveAttempts == 1 && occupyAddress is not null)
                await occupyAddress();
            return result;
        }
    }
    private async Task Measure(string label, int repetitions, Func<Task> action)
    {
        var times = new double[repetitions];
        var bytes = GC.GetTotalAllocatedBytes(precise: true);
        for (var i = 0; i < repetitions; i++)
        {
            var start = Stopwatch.GetTimestamp();
            await action();
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        var perCall = (GC.GetTotalAllocatedBytes(precise: true) - bytes) / repetitions;
        Array.Sort(times);
        output.WriteLine($"{label} p50={times[repetitions / 2]:F3} ms p95={times[(int)(repetitions * 0.95) - 1]:F3} ms B/call={perCall}");
    }

    private sealed class Reads : DbCommandInterceptor
    {
        public int Commands { get; set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands++;
            return ValueTask.FromResult(result);
        }
    }
}
