using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Api.Controllers;
using PackCall.Core.Channels;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Operators;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;
using PackCall.Operators.Telegram.TelegramBot;
using Serilog;

namespace PackCall.Core.Test;

// E09-REQ-15: реальный набор контроллеров API на каталоге не создаёт отправителей при HTTP-запросах.
[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public sealed class CatalogOnlyApiPostgresTests : PostgresTestBase
{
    private static readonly OperatorKey CountingKey = new(ContactChannel.Email, "CatalogOnlyProbe");

    [PostgresFact]
    public async Task CatalogOnlyApiServesContactsAndCampaignsWithoutCreatingSenders()
    {
        var counting = new CountingCatalogModule(CountingKey);
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TEST_SENDER_MODE"] = "inprocess",
            ["Operators:EmailMockAgnosticHttp:Enabled"] = "true",
            ["Operators:EmailMockAgnosticHttp:Url"] = "http://127.0.0.1:9",
            ["Operators:telegram-bot:Enabled"] = "true",
            ["TELEGRAM_API_BASE_URL"] = "http://127.0.0.1:8081"
        });
        builder.Services.AddStorage(_connectionString).AddCampaignManagement();
        builder.Services.AddOperatorCatalog(builder.Configuration, PackCallEnvironment.Test,
        [
            new EmailMockAgnosticModule(), new EmailMockAgnosticHttpModule(), new TelegramBotModule(), counting
        ]);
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

        using (var channels = await client.GetAsync("/api/channels"))
        {
            Assert.Equal(HttpStatusCode.OK, channels.StatusCode);
            var names = await channels.Content.ReadFromJsonAsync<string[]>();
            Assert.NotNull(names);
            Assert.Equal(ChannelRegistry.Names, names);
            Assert.Contains("email", names);
            Assert.Contains("telegram", names);
        }

        using (var createdContact = await client.PostAsJsonAsync("/api/contacts", new
        {
            channels = new[]
            {
                new { channel = "email", address = "catalog-only@example.test" },
                new { channel = "telegram", address = "42" }
            }
        }))
        {
            Assert.Equal(HttpStatusCode.Created, createdContact.StatusCode);
        }

        Guid campaignId;
        using (var createdCampaign = await client.PostAsJsonAsync("/api/campaigns", new
        {
            name = "Catalog only",
            messageText = "text",
            selection = "all",
            channels = new[] { "email", "telegram" },
            operators = new[]
            {
                new { channel = "email", name = "CatalogOnlyProbe" },
                new { channel = "telegram", name = "telegram-bot" }
            }
        }))
        {
            Assert.Equal(HttpStatusCode.Created, createdCampaign.StatusCode);
            campaignId = (await createdCampaign.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        using (var started = await client.PostAsync($"/api/campaigns/{campaignId}/start", null))
        {
            Assert.Equal(HttpStatusCode.OK, started.StatusCode);
        }

        var routes = app.Services.GetRequiredService<IOperatorCatalog>().Routes;
        OperatorRoute[] expectedRoutes =
        [
            new("email", "CatalogOnlyProbe", true),
            new("email", "EmailMockAgnostic", true),
            new("email", "EmailMockAgnosticHttp", true),
            new("telegram", "telegram-bot", true, true) { Broadcast = new("free", 30) }
        ];
        Assert.Equal(expectedRoutes, routes);
        Assert.Equal(new[]
            {
                CountingKey, new OperatorKey(ContactChannel.Email, "EmailMockAgnostic"),
                new OperatorKey(ContactChannel.Email, "EmailMockAgnosticHttp"), TelegramKey
            },
            app.Services.GetRequiredService<ConfiguredOperators>().Keys);
        Assert.Equal("http", app.Services.GetRequiredService<OperatorMeasurementProfile>().Mode);

        Assert.Empty(app.Services.GetServices<IMessageSender>());
        foreach (var key in new object[]
                 {
                     ContactChannel.Email, ContactChannel.Telegram, CountingKey,
                     new OperatorKey(ContactChannel.Email, "EmailMockAgnostic"),
                     new OperatorKey(ContactChannel.Email, "EmailMockAgnosticHttp"),
                     new OperatorKey(ContactChannel.Telegram, "telegram-bot")
                 })
        {
            Assert.Null(app.Services.GetKeyedService<IMessageSender>(key));
        }
        var availability = app.Services.GetRequiredService<IChannelOperatorAvailability>();
        Assert.False(availability.HasOperator(ContactChannel.Email));
        Assert.False(availability.HasOperator(ContactChannel.Telegram));
        Assert.Equal(1, counting.DescribeCalls);
        Assert.Equal(0, counting.RegisterCalls);
        Assert.Equal(0, counting.FactoryCalls);
        Assert.Equal(0, counting.ClientCreations);

        await using var scope = _provider!.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var deliveries = await db.Deliveries.AsNoTracking().Where(d => d.CampaignId == campaignId).ToListAsync();
        Assert.Equal(2, deliveries.Count);
        Assert.All(deliveries, delivery => Assert.Equal(DeliveryStatus.Waiting, delivery.DeliveryStatus));
    }

    private static readonly OperatorKey TelegramKey = new(ContactChannel.Telegram, "telegram-bot");

    private sealed class CountingCatalogModule(OperatorKey key) : IOperatorModule
    {
        public int DescribeCalls;
        public int RegisterCalls;
        public int FactoryCalls;
        public int ClientCreations;

        public OperatorKey Key { get; } = key;
        public IReadOnlyList<PackCallEnvironment> SupportedEnvironments { get; } = [PackCallEnvironment.Test];

        public OperatorRouteDescription DescribeRoute(IConfiguration configuration, PackCallEnvironment environment)
        {
            Interlocked.Increment(ref DescribeCalls);
            return new OperatorRouteDescription(true, null);
        }

        public Task RegisterWorkerAsync(IServiceCollection services, IConfiguration configuration, CancellationToken ct)
        {
            Interlocked.Increment(ref RegisterCalls);
            services.AddKeyedSingleton<IMessageSender>(Key, (_, _) => CreateSender());
            services.AddKeyedSingleton<IMessageSender>(Key.Channel, (_, _) => CreateSender());
            return Task.CompletedTask;
        }

        private IMessageSender CreateSender()
        {
            Interlocked.Increment(ref FactoryCalls);
            Interlocked.Increment(ref ClientCreations);
            return new NoopSender();
        }
    }

    private sealed class NoopSender : IMessageSender
    {
        public Task<SendResult> SendAsync(SendRequest request, CancellationToken ct) =>
            Task.FromResult(SendResult.Success());
    }
}
