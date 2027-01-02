using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PackCall.Core.Exceptions;
using PackCall.Core.Subscriptions;
using PackCall.Operators;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public sealed class TelegramRegistrationTransportTests
{
    [Fact]
    public async Task GetUpdatesParsesPrivateGroupAndUnsupportedMessages()
    {
        await using var server = await OperatorServer.Start(async context =>
        {
            Assert.Equal("/bot123:test-marker/getUpdates", context.Request.Path);
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            Assert.Equal(41L, body.RootElement.GetProperty("offset").GetInt64());
            Assert.Equal(20, body.RootElement.GetProperty("timeout").GetInt32());
            await context.Response.WriteAsync("""
                {"ok":true,"result":[
                {"update_id":41,"message":{"text":"hello","chat":{"id":12345,"type":"private"}}},
                {"update_id":42,"message":{"text":"group","chat":{"id":-50,"type":"group"}}},
                {"update_id":43,"edited_message":{"chat":{"id":999,"type":"private"}}}
                ]}
                """);
        });
        using var transport = new TelegramRegistrationTransport();
        var updates = await transport.GetUpdatesAsync(new Uri(server.Url, "/bot123:test-marker/sendMessage"), 41, default);

        Assert.Equal(3, updates.Count);
        Assert.Equal(new TelegramUpdate(41, 12345, "hello", true), updates[0]);
        Assert.Equal(new TelegramUpdate(42, -50, "group", false), updates[1]);
        Assert.Equal(new TelegramUpdate(43, 0, null, false), updates[2]);
    }

    [Fact]
    public async Task SendMessageChecksChatAndMessageId()
    {
        await using var server = await OperatorServer.Start(async context =>
        {
            Assert.Equal("/bot123:test-marker/sendMessage", context.Request.Path);
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            Assert.Equal(12345L, body.RootElement.GetProperty("chat_id").GetInt64());
            Assert.Equal("reply", body.RootElement.GetProperty("text").GetString());
            await context.Response.WriteAsync("""{"ok":true,"result":{"message_id":9,"chat":{"id":12345}}}""");
        });
        using var transport = new TelegramRegistrationTransport();
        await transport.SendMessageAsync(new Uri(server.Url, "/bot123:test-marker/sendMessage"), 12345, "reply", default);
    }

    [Fact]
    public async Task SendMessageRejectsAnotherChat()
    {
        await using var server = await OperatorServer.Start(context =>
            context.Response.WriteAsync("""{"ok":true,"result":{"message_id":9,"chat":{"id":999}}}"""));
        using var transport = new TelegramRegistrationTransport();
        await Assert.ThrowsAsync<TestOperatorProtocolException>(() =>
            transport.SendMessageAsync(new Uri(server.Url, "/bot123:test-marker/sendMessage"), 12345, "reply", default));
    }

    [Fact]
    public async Task ReusesConnectionForPollingAndReply()
    {
        var connections = new System.Collections.Concurrent.ConcurrentQueue<string>();
        await using var server = await OperatorServer.Start(async context =>
        {
            connections.Enqueue(context.Connection.Id);
            await context.Response.WriteAsync(context.Request.Path.Value!.EndsWith("/getUpdates", StringComparison.Ordinal)
                ? """{"ok":true,"result":[]}"""
                : """{"ok":true,"result":{"message_id":9,"chat":{"id":12345}}}""");
        });
        using var transport = new TelegramRegistrationTransport();
        var endpoint = new Uri(server.Url, "/bot123:test-marker/sendMessage");

        Assert.Empty(await transport.GetUpdatesAsync(endpoint, null, default));
        await transport.SendMessageAsync(endpoint, 12345, "reply", default);
        Assert.Empty(await transport.GetUpdatesAsync(endpoint, null, default));

        Assert.Equal(3, connections.Count);
        Assert.Single(connections.Distinct());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, true)]
    [InlineData(0, false)]
    [InlineData(1, false)]
    public async Task PollingChecksExactSizeLimitWithAndWithoutContentLength(int extraBytes, bool contentLength)
    {
        var body = """{"ok":true,"result":[]}""".PadRight(1_048_576 + extraBytes);
        await using var server = await OperatorServer.Start(async context =>
        {
            if (contentLength)
                context.Response.ContentLength = body.Length;
            await context.Response.WriteAsync(body);
        });
        using var transport = new TelegramRegistrationTransport();
        var endpoint = new Uri(server.Url, "/bot123:test-marker/sendMessage");

        if (extraBytes == 0)
            Assert.Empty(await transport.GetUpdatesAsync(endpoint, null, default));
        else
            await Assert.ThrowsAsync<TestOperatorProtocolException>(() => transport.GetUpdatesAsync(endpoint, null, default));
    }
}
