using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using PackCall.Api.OpenApi;
using PackCall.Api.Controllers;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Core.Services;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators.Email;
using Serilog;
using System.Text.Json;

namespace PackCall.Core.Test;

public abstract class PostgresTestBase : IAsyncLifetime
{
    private protected readonly string _schema = "packcall_pause_test_" + Guid.NewGuid().ToString("N");
    private protected readonly FakeMessageSender _sender = new();
    private protected ServiceProvider? _provider;
    private protected string _connectionString = "";
    private protected bool _schemaCreated;

    public async Task InitializeAsync()
    {
        var connectionString = Environment.GetEnvironmentVariable("PACKCALL_TEST_POSTGRES")!;
        await using var connection = new NpgsqlConnection(connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand($"CREATE SCHEMA \"{_schema}\"", connection);
        await command.ExecuteNonQueryAsync();
        _schemaCreated = true;
        _connectionString = new NpgsqlConnectionStringBuilder(connectionString) { SearchPath = _schema }.ConnectionString;

        var services = new ServiceCollection();
        AddServices(services);
        _provider = services.BuildServiceProvider();
        await using var context = await _provider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        await context.GetService<IRelationalDatabaseCreator>().CreateTablesAsync();
    }

    public async Task DisposeAsync()
    {
        if (_provider is not null)
            await _provider.DisposeAsync();
        if (_schemaCreated)
        {
            await using var connection = new NpgsqlConnection(Environment.GetEnvironmentVariable("PACKCALL_TEST_POSTGRES"));
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand($"DROP SCHEMA \"{_schema}\" CASCADE", connection);
            await command.ExecuteNonQueryAsync();
        }
    }

    private protected void AddServices(IServiceCollection services)
    {
        services.AddStorage(_connectionString)
            .AddDeliveryProcessing(new TestOperatorSettings(TestSenderMode.Inprocess, false));
        services.RemoveAllKeyed<IMessageSender>(ContactChannel.Email);
        services.AddKeyedSingleton<IMessageSender>(ContactChannel.Email, _sender);
        // Закреплённый маршрут резолвится по паре без fallback: тот же отправитель под ключом модуля.
        services.AddKeyedSingleton<IMessageSender>(new OperatorKey(ContactChannel.Email, "EmailMockAgnostic"), _sender);
        services.AddScoped<ICampaignService, CampaignService>();
    }

    private protected async Task<WebApplication> StartApiAsync(TestSenderMode mode = TestSenderMode.Inprocess,
        bool recordEmailRequests = false, bool mapOpenApi = false, Action<IServiceCollection>? configureServices = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Services.AddStorage(_connectionString).AddCampaignManagement()
            .AddChannelOperators(new TestOperatorSettings(mode, false,
                new Uri("http://localhost:12345"), TimeSpan.FromSeconds(5)));
        if (mapOpenApi)
            builder.Services.AddOpenApi(options => options.AddPackCallTransformers());
        if (recordEmailRequests)
        {
            builder.Services.RemoveAllKeyed<IMessageSender>(ContactChannel.Email);
            builder.Services.AddKeyedSingleton<IMessageSender>(ContactChannel.Email, _sender);
        }
        builder.Services.AddSingleton<ILogger>(Log.Logger);
        configureServices?.Invoke(builder.Services);
        builder.Services.AddControllers().AddApplicationPart(typeof(ContactsController).Assembly)
            .AddJsonOptions(options => options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddProblemDetails();
        var handler = typeof(ContactsController).Assembly.GetType(
            "PackCall.Api.Middleware.ApiExceptionHandler", throwOnError: true)!;
        builder.Services.AddSingleton(typeof(IExceptionHandler), handler);
        var app = builder.Build();
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        if (mapOpenApi)
            app.MapOpenApi();
        app.MapControllers();
        await app.StartAsync();
        return app;
    }

    private protected static HttpClient CreateClient(WebApplication app)
    {
        var server = app.Services.GetRequiredService<IServer>();
        return new HttpClient { BaseAddress = new Uri(server.Features.Get<IServerAddressesFeature>()!.Addresses.Single()) };
    }

    private protected static CampaignService GetCampaignService(AsyncServiceScope scope) =>
        (CampaignService)scope.ServiceProvider.GetRequiredService<ICampaignService>();

    private protected async Task<Guid> CreateStartedCampaignAsync(int recipients = 1)
    {
        await using var scope = _provider!.CreateAsyncScope();
        var service = scope.ServiceProvider.GetRequiredService<ICampaignService>();
        for (var i = 0; i < recipients; i++)
            await service.CreateRecipientAsync($"user{i}@example.com", CancellationToken.None);
        var id = (await service.CreateCampaignAsync(
            "Рассылка", "Сообщение", null, [ContactChannel.Email], CancellationToken.None)).Id;
        await service.StartCampaignAsync(id, CancellationToken.None);
        return id;
    }

    private protected static async Task AssertEmptyCampaigns(AppDbContext db)
    {
        Assert.False(await db.Campaigns.AnyAsync());
        Assert.False(await db.CampaignContacts.AnyAsync());
        Assert.False(await db.CampaignChannels.AnyAsync());
        Assert.False(await db.Deliveries.AnyAsync());
    }

    private protected static readonly TimeSpan Timeout = TimeSpan.FromSeconds(15);
    private protected static SendResult Result(bool success) => success ? SendResult.Success() : SendResult.Failure("declined");
    private protected async Task<Delivery> ReadDelivery(Guid id)
    {
        await using var scope = _provider!.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Deliveries.AsNoTracking().SingleAsync(d => d.Id == id);
    }
    private protected static string Snapshot(Delivery d) => JsonSerializer.Serialize(new { d.Id, d.CampaignId, d.ContactId, d.Channel, d.Operator, d.AddressSnapshot, d.CreatedAt, d.DeliveryStatus, d.UpdatedAt, d.CompletedAt, d.WorkerId, d.LockExpiresAt });
    /// <summary>Снимок без UpdatedAt: регистрация попытки законно обновляет дату до вызова оператора.</summary>
    private protected static string SnapshotExceptUpdatedAt(Delivery d) => JsonSerializer.Serialize(new { d.Id, d.CampaignId, d.ContactId, d.Channel, d.Operator, d.AddressSnapshot, d.CreatedAt, d.DeliveryStatus, d.CompletedAt, d.WorkerId, d.LockExpiresAt });
    private protected async Task<string> Journal(Guid id, NpgsqlConnection? observer = null)
    {
        await using var owned = observer is null ? new NpgsqlConnection(_connectionString) : null;
        var connection = observer ?? owned!;
        if (owned is not null) await connection.OpenAsync();
        await using var command = new NpgsqlCommand("SELECT coalesce(json_agg(j ORDER BY id)::text, '[]') FROM delivery_status_journal j WHERE delivery_id = @id", connection);
        command.Parameters.AddWithValue("id", id);
        return (string)(await command.ExecuteScalarAsync())!;
    }
    private protected async Task AssertTerminal(Delivery original, bool success)
    {
        var stored = await ReadDelivery(original.Id);
        Assert.Equal(success ? DeliveryStatus.Sent : DeliveryStatus.Failed, stored.DeliveryStatus);
        Assert.NotNull(stored.CompletedAt);
        Assert.Equal(stored.CompletedAt, stored.UpdatedAt);
        Assert.Null(stored.WorkerId);
        Assert.Null(stored.LockExpiresAt);
        using var journal = JsonDocument.Parse(await Journal(original.Id));
        var entry = Assert.Single(journal.RootElement.EnumerateArray(), e => e.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Sent || e.GetProperty("new_status").GetInt32() == (int)DeliveryStatus.Failed);
        Assert.Equal((int)DeliveryStatus.InProgress, entry.GetProperty("previous_status").GetInt32());
        Assert.Equal((int)stored.DeliveryStatus, entry.GetProperty("new_status").GetInt32());
        Assert.Equal("worker-A", entry.GetProperty("worker_id").GetString());
        Assert.Equal(stored.CompletedAt, entry.GetProperty("occurred_at").GetDateTimeOffset().UtcDateTime);
        Assert.Equal(original.CreatedAt, stored.CreatedAt);
        Assert.Equal(original.AddressSnapshot, stored.AddressSnapshot);
        Assert.Equal(success ? "AcceptedByProvider" : "declined", entry.GetProperty("operator_result").GetString());
    }

    private protected async Task<DateTime> DatabaseNow(NpgsqlConnection? observer = null)
    {
        await using var owned = observer is null ? new NpgsqlConnection(_connectionString) : null;
        var connection = observer ?? owned!;
        if (owned is not null) await connection.OpenAsync();
        await using var query = new NpgsqlCommand("SELECT clock_timestamp()", connection);
        return (DateTime)(await query.ExecuteScalarAsync())!;
    }

    private protected async Task WaitBlocked(int pid, NpgsqlConnection? observer = null)
    {
        using var deadline = new CancellationTokenSource(Timeout);
        await using var owned = observer is null ? new NpgsqlConnection(_connectionString) : null;
        var connection = observer ?? owned!;
        if (owned is not null) await connection.OpenAsync(deadline.Token);
        while (true)
        {
            await using var query = new NpgsqlCommand("SELECT cardinality(pg_blocking_pids(@pid)) > 0", connection);
            query.Parameters.AddWithValue("pid", pid);
            if ((bool)(await query.ExecuteScalarAsync(deadline.Token))!) return;
            await Task.Delay(10, deadline.Token);
        }
    }

}
