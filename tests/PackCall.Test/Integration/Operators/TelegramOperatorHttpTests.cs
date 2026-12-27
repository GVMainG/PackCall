using System.Text.Json;
using Microsoft.AspNetCore.Http;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Infrastructure.Sending;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public class TelegramOperatorHttpTests
{
    private const string SuccessBody = """{"ok":true,"result":{"message_id":1}}""";
    private static readonly SendRequest Request = TestOperatorTests.Request with
    {
        Channel = ContactChannel.Telegram, Address = "-9223372036854775808", MessageText = "Исходный <текст>\n🚀"
    };

    private static TelegramSender Sender(Uri baseUrl, TestQuota? quota = null) =>
        new(TelegramOperatorTests.Parse("fake", baseUrl.AbsoluteUri).Endpoint!, quota ?? new TestQuota());

    private sealed class TestQuota : ITelegramQuota
    {
        public int Permits { get; private set; }
        public TimeSpan? RetryAfter { get; private set; }
        public bool PauseFails { get; init; }

        public Task WaitForPermitAsync(CancellationToken ct)
        {
            Permits++;
            return Task.CompletedTask;
        }

        public Task PauseAsync(TimeSpan retryAfter, CancellationToken ct)
        {
            RetryAfter = retryAfter;
            if (PauseFails) throw new Npgsql.NpgsqlException("test-quota-write");
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task SendsNumericChatIdAndOriginalTextToFixedEndpoint()
    {
        await using var server = await OperatorServer.Start(async context =>
        {
            Assert.Equal("POST", context.Request.Method);
            Assert.Equal("/stand/botpackcall-fake/sendMessage", context.Request.Path);
            Assert.False(context.Request.QueryString.HasValue);
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            Assert.Equal(2, body.RootElement.EnumerateObject().Count());
            Assert.Equal(long.MinValue, body.RootElement.GetProperty("chat_id").GetInt64());
            Assert.Equal(Request.MessageText, body.RootElement.GetProperty("text").GetString());
            await context.Response.WriteAsync(SuccessBody);
        });

        using var sender = Sender(new Uri(server.Url, "/stand/"));
        Assert.Equal(SendResult.Success(), await sender.SendAsync(Request, default));
    }

    [Fact]
    public async Task LiveChatGuardOnlySendsToConfiguredChat()
    {
        var requests = 0;
        await using var server = await OperatorServer.Start(async context =>
        {
            Interlocked.Increment(ref requests);
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            Assert.Equal(12345L, body.RootElement.GetProperty("chat_id").GetInt64());
            Assert.False(body.RootElement.TryGetProperty("allow_paid_broadcast", out _));
            await context.Response.WriteAsync(SuccessBody);
        });

        var quota = new TestQuota();
        using var sender = new TelegramSender(server.Url, quota, 12345L);
        Assert.Equal(SendResult.Failure("TelegramChatNotAllowed"), await sender.SendAsync(Request, default));
        Assert.Equal(0, Volatile.Read(ref requests));
        Assert.Equal(0, quota.Permits);
        Assert.Equal(SendResult.Success(), await sender.SendAsync(Request with { Address = "12345" }, default));
        Assert.Equal(1, Volatile.Read(ref requests));
    }

    [Theory]
    [InlineData(400, "TelegramValidation")]
    [InlineData(403, "TelegramRejected")]
    public async Task MatchingTelegramRejectionIsTerminalWithSafeCode(int status, string code)
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = status;
            return context.Response.WriteAsJsonAsync(new { ok = false, error_code = status, description = "body-marker" });
        });
        using var sender = Sender(server.Url);
        Assert.Equal(SendResult.Failure(code), await sender.SendAsync(Request, default));
    }

    [Theory]
    [InlineData(429, """{"ok":false,"error_code":429}""", "TestOperatorProtocol")]
    [InlineData(429, """{"ok":false,"error_code":429,"parameters":{"retry_after":-1}}""", "TestOperatorProtocol")]
    [InlineData(429, """{"ok":true,"error_code":429,"parameters":{"retry_after":2}}""", "TestOperatorProtocol")]
    [InlineData(500, SuccessBody, "TestOperatorService")]
    [InlineData(201, SuccessBody, "TestOperatorProtocol")]
    [InlineData(400, """{"ok":false,"error_code":403}""", "TestOperatorProtocol")]
    [InlineData(403, """{"ok":false,"error_code":"403"}""", "TestOperatorProtocol")]
    [InlineData(403, SuccessBody, "TestOperatorProtocol")]
    [InlineData(200, """{"ok":false,"error_code":400}""", "TestOperatorProtocol")]
    [InlineData(200, """{"ok":true}""", "TestOperatorProtocol")]
    [InlineData(200, """{"ok":true,"result":{"message_id":0}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"ok":true,"result":{"message_id":-1}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"ok":true,"result":{"message_id":1.5}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"ok":true,"result":{"message_id":"1"}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"ok":"true","result":{"message_id":1}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"ok":false,"ok":true,"result":{"message_id":1}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"ok":true,"result":{"message_id":0,"message_id":1}}""", "TestOperatorProtocol")]
    [InlineData(403, """{"ok":false,"error_code":400,"error_code":403}""", "TestOperatorProtocol")]
    [InlineData(200, "body-marker", "TestOperatorProtocol")]
    public async Task UnexpectedResponseLeavesOutcomeUnknownWithSafeCode(int status, string body, string code)
    {
        var calls = 0;
        await using var server = await OperatorServer.Start(context =>
        {
            Interlocked.Increment(ref calls);
            context.Response.StatusCode = status;
            return context.Response.WriteAsync(body);
        });
        using var sender = Sender(new Uri(server.Url, "/url-marker/"));
        var error = await Record.ExceptionAsync(() => sender.SendAsync(Request, default));
        Assert.NotNull(error);
        Assert.Equal(code, error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(1, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task DoesNotFollowRedirect()
    {
        var redirected = 0;
        await using var target = await OperatorServer.Start(context =>
        {
            Interlocked.Increment(ref redirected);
            return context.Response.WriteAsync(SuccessBody);
        });
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.Redirect(target.Url.AbsoluteUri, permanent: false, preserveMethod: true);
            return Task.CompletedTask;
        });
        using var sender = Sender(server.Url);
        await Assert.ThrowsAsync<TestOperatorProtocolException>(() => sender.SendAsync(Request, default));
        Assert.Equal(0, Volatile.Read(ref redirected));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RateLimitResponseCarriesProviderDelayEvenIfRecordingSharedPauseFails(bool pauseFails)
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 429;
            return context.Response.WriteAsync("""{"ok":false,"error_code":429,"parameters":{"retry_after":123}}""");
        });
        var quota = new TestQuota { PauseFails = pauseFails };
        using var sender = Sender(server.Url, quota);

        var result = await sender.SendAsync(Request, default);

        Assert.False(result.IsSuccess);
        Assert.Equal(TimeSpan.FromSeconds(123), result.RetryAfter);
        Assert.Equal(1, quota.Permits);
        Assert.Equal(result.RetryAfter, quota.RetryAfter);
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(4097)]
    public async Task ReadsAtMostTheResponseLimit(int size)
    {
        var finishResponse = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await OperatorServer.Start(async context =>
        {
            await context.Response.WriteAsync(SuccessBody.PadRight(size));
            if (size == 4097)
            {
                await context.Response.Body.FlushAsync();
                await finishResponse.Task;
            }
        });
        using var sender = Sender(server.Url);
        if (size == 4096)
            Assert.Equal(SendResult.Success(), await sender.SendAsync(Request, default));
        else
        {
            try { await Assert.ThrowsAsync<TestOperatorProtocolException>(() => sender.SendAsync(Request, default)); }
            finally { finishResponse.TrySetResult(); }
        }
    }

    [Fact]
    public async Task DisconnectLeavesOutcomeUnknown()
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Abort();
            return Task.CompletedTask;
        });
        using var sender = Sender(server.Url);
        var error = await Assert.ThrowsAsync<TestOperatorTransportException>(() => sender.SendAsync(Request, default));
        Assert.Equal("TestOperatorTransport", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task TimeoutCoversResponseBodyAndPreservesCallerCancellation()
    {
        var headersSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var server = await OperatorServer.Start(async context =>
        {
            await context.Response.WriteAsync("{");
            headersSent.TrySetResult();
            try { await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted); }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
        });
        using var sender = Sender(server.Url);
        using var ct = new CancellationTokenSource();
        var pending = sender.SendAsync(Request, ct.Token);
        await headersSent.Task.WaitAsync(TimeSpan.FromSeconds(5));
        ct.Cancel();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(ct.Token, cancelled.CancellationToken);
        var error = await Assert.ThrowsAsync<TestOperatorTimeoutException>(() => sender.SendAsync(Request, default));
        Assert.Equal("TestOperatorTimeout", error.Message);
        Assert.Null(error.InnerException);
    }
}
