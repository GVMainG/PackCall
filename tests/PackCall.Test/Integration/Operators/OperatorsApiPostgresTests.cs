using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Api.Controllers;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Operators;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;
using PackCall.Operators.Telegram.TelegramBot;
using Serilog;

namespace PackCall.Core.Test;

// Правки панели 116: GET /api/operators отдаёт только включённые пары каталога (источник листбокса панели, INV-1/INV-2).
[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public sealed class OperatorsApiPostgresTests : PostgresTestBase
{
    [PostgresFact]
    public async Task OperatorsApiReturnsOnlyEnabledCatalogRoutes()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["Operators:email:EmailMockAgnostic:Enabled"] = "false",
            ["Operators:EmailMockAgnosticHttp:Enabled"] = "true",
            ["Operators:EmailMockAgnosticHttp:Url"] = "http://127.0.0.1:9",
            ["Operators:telegram-bot:Enabled"] = "true",
            ["TELEGRAM_API_BASE_URL"] = "http://127.0.0.1:8081"
        });
        builder.Services.AddOperatorCatalog(builder.Configuration, PackCallEnvironment.Test,
        [
            new EmailMockAgnosticModule(), new EmailMockAgnosticHttpModule(), new TelegramBotModule()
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

        using var response = await client.GetAsync("/api/operators");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var pairs = await response.Content.ReadFromJsonAsync<JsonElement[]>();
        Assert.NotNull(pairs);
        (string Channel, string Name)[] actual =
        [
            .. pairs.Select(pair => (pair.GetProperty("channel").GetString()!, pair.GetProperty("name").GetString()!))
        ];
        Assert.Equal([("email", "EmailMockAgnosticHttp"), ("telegram", "telegram-bot")], actual);
        Assert.Equal(2, pairs[0].EnumerateObject().Count());
        var broadcast = pairs[1].GetProperty("broadcast");
        Assert.Equal("free", broadcast.GetProperty("mode").GetString());
        Assert.Equal(30, broadcast.GetProperty("messagesPerSecond").GetInt32());
        var routes = app.Services.GetRequiredService<IOperatorCatalog>().Routes;
        Assert.Equal(routes.Where(route => route.Enabled).Select(route => (route.Channel, route.Name)), actual);
        Assert.Contains(routes, route => route is { Channel: "email", Name: "EmailMockAgnostic", Enabled: false });
    }
}
