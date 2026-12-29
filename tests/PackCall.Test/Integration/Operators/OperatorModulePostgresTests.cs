using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PackCall.Core.Entities;
using PackCall.Core.Hosting;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Infrastructure.Hosting;
using PackCall.Operators;
using PackCall.Operators.Email;
using PackCall.Operators.Email.EmailMockAgnostic;
using PackCall.Operators.Email.EmailMockAgnosticHttp;
using PackCall.Operators.Telegram.TelegramBot;
using System.Text.Json;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public class OperatorModulePostgresTests : PostgresTestBase
{
    private static readonly OperatorKey LocalKey = new(ContactChannel.Email, "EmailMockAgnostic");
    private static readonly OperatorKey HttpKey = new(ContactChannel.Email, "EmailMockAgnosticHttp");
    private static readonly OperatorKey TelegramKey = new(ContactChannel.Telegram, "telegram-bot");

    private static SendRequest Request(string channel, string address) =>
        new(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), channel, address, "text");

    private static IConfiguration Config(params (string Key, string? Value)[] values)
    {
        var data = new Dictionary<string, string?>
        {
            ["PACKCALL_ENVIRONMENT"] = "test",
            ["TEST_SENDER_MODE"] = "inprocess",
            ["TEST_OPERATOR_URL"] = "http://localhost:8000"
        };
        foreach (var (key, value) in values) data[key] = value;
        return new ConfigurationBuilder().AddInMemoryCollection(data).Build();
    }

    private async Task<ServiceProvider> BuildProvider(IConfiguration configuration, Action<IServiceCollection>? configure = null)
    {
        var services = new ServiceCollection().AddStorage(_connectionString).AddDeliveryProcessing();
        await services.AddWorkerOperatorsAsync(configuration, PackCallConfiguration.ParseEnvironment(configuration));
        configure?.Invoke(services);
        return services.BuildServiceProvider();
    }

    [PostgresFact]
    public async Task LocalModuleSendsInProcessWithoutHttpAndReadsSeamByKey()
    {
        var httpRequests = 0;
        await using var server = await OperatorServer.Start(context =>
        {
            Interlocked.Increment(ref httpRequests);
            context.Response.StatusCode = 200;
            return Task.CompletedTask;
        });
        var configuration = Config(("TEST_OPERATOR_URL", server.Url.ToString()),
            ("Operators:EmailMockAgnostic:SimulateErrors", "true"));
        await using var provider = await BuildProvider(configuration, services =>
        {
            services.AddKeyedSingleton<Func<double>>(LocalKey, () => 0);
            services.AddKeyedSingleton<Func<double>>(ContactChannel.Email, () => 0);
        });

        var local = provider.GetRequiredKeyedService<IMessageSender>(LocalKey);
        Assert.IsType<MockEmailSender>(local);
        var rejected = await local.SendAsync(Request(ContactChannel.Email, "test@example.test"), default);
        Assert.False(rejected.IsSuccess);
        Assert.Equal("SimulatedOperatorRejected", rejected.Error);

        var channel = provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email);
        Assert.IsType<MockEmailSender>(channel);
        Assert.False((await channel.SendAsync(Request(ContactChannel.Email, "test@example.test"), default)).IsSuccess);

        Assert.Null(provider.GetKeyedService<IMessageSender>(HttpKey));
        Assert.Equal(0, httpRequests);
        Assert.Equal(new[] { LocalKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
    }

    [PostgresFact]
    public async Task HttpModuleCallsOnlyTestServiceWithOwnSettings()
    {
        var flags = new List<bool>();
        await using var server = await OperatorServer.Start(async context =>
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            flags.Add(body.RootElement.GetProperty("simulate_errors").GetBoolean());
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"result\":\"accepted\",\"code\":\"AcceptedByProvider\"}");
        });
        var configuration = Config(("TEST_SENDER_MODE", "http"), ("TEST_OPERATOR_URL", server.Url.ToString()),
            ("TEST_SIMULATE_ERRORS", "false"), ("Operators:EmailMockAgnosticHttp:TimeoutSeconds", "7"));
        await using var provider = await BuildProvider(configuration);

        var http = provider.GetRequiredKeyedService<IMessageSender>(HttpKey);
        Assert.IsType<HttpTestEmailSender>(http);
        Assert.True((await http.SendAsync(Request(ContactChannel.Email, "test@example.test"), default)).IsSuccess);
        Assert.Equal(new[] { false }, flags);

        Assert.Null(provider.GetKeyedService<IMessageSender>(LocalKey));
        Assert.IsType<HttpTestEmailSender>(provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email));
        Assert.Equal(TimeSpan.FromSeconds(7), provider.GetRequiredKeyedService<TestOperatorSettings>(HttpKey).Timeout);
        Assert.Equal(new[] { HttpKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
    }

    [PostgresFact]
    public async Task BothEmailModulesAndTelegramFakeRouteCallsByKey()
    {
        var emailRequests = 0;
        await using var emailServer = await OperatorServer.Start(async context =>
        {
            Interlocked.Increment(ref emailRequests);
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            Assert.False(body.RootElement.GetProperty("simulate_errors").GetBoolean());
            context.Response.ContentType = "application/json";
            await context.Response.WriteAsync("{\"result\":\"accepted\",\"code\":\"AcceptedByProvider\"}");
        });
        var telegramRequests = 0;
        await using var telegramServer = await OperatorServer.Start(async context =>
        {
            Interlocked.Increment(ref telegramRequests);
            context.Response.ContentType = "application/json";
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                ok = true,
                result = new { message_id = 1, chat = new { id = body.RootElement.GetProperty("chat_id").GetInt64() } }
            }));
        });
        var configuration = Config(
            ("Operators:EmailMockAgnostic:Enabled", "true"),
            ("Operators:EmailMockAgnostic:SimulateErrors", "true"),
            ("Operators:EmailMockAgnosticHttp:Enabled", "true"),
            ("Operators:EmailMockAgnosticHttp:SimulateErrors", "false"),
            ("Operators:EmailMockAgnosticHttp:Url", emailServer.Url.ToString()),
            ("Operators:telegram-bot:Enabled", "true"),
            ("TELEGRAM_API_BASE_URL", telegramServer.Url.ToString()));
        await using var provider = await BuildProvider(configuration, services =>
        {
            services.AddKeyedSingleton<Func<double>>(LocalKey, () => 0);
            // Seam под HTTP-ключом не читается: симуляция HTTP-модуля живёт в его настройках.
            services.AddKeyedSingleton<Func<double>>(HttpKey, () => 0);
            services.AddKeyedSingleton<Func<double>>(ContactChannel.Email, () => 0);
        });

        var local = provider.GetRequiredKeyedService<IMessageSender>(LocalKey);
        Assert.IsType<MockEmailSender>(local);
        var rejected = await local.SendAsync(Request(ContactChannel.Email, "test@example.test"), default);
        Assert.Equal("SimulatedOperatorRejected", rejected.Error);

        var http = provider.GetRequiredKeyedService<IMessageSender>(HttpKey);
        Assert.IsType<HttpTestEmailSender>(http);
        Assert.True((await http.SendAsync(Request(ContactChannel.Email, "test@example.test"), default)).IsSuccess);

        // INV-2: канальный ключ остаётся за модулем, выбранным legacy-режимом inprocess.
        var channel = provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Email);
        Assert.IsType<MockEmailSender>(channel);
        Assert.False((await channel.SendAsync(Request(ContactChannel.Email, "test@example.test"), default)).IsSuccess);

        var telegram = provider.GetRequiredKeyedService<IMessageSender>(TelegramKey);
        Assert.IsType<TelegramSender>(telegram);
        Assert.True((await telegram.SendAsync(Request(ContactChannel.Telegram, "12345"), default)).IsSuccess);
        Assert.IsType<TelegramSender>(provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram));

        Assert.Equal(1, emailRequests);
        Assert.Equal(1, telegramRequests);
        Assert.Equal(new[] { LocalKey, HttpKey, TelegramKey }, provider.GetRequiredService<ConfiguredOperators>().Keys);
    }
}
