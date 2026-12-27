using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Operators;
using PackCall.Operators.Email.UnisenderGo;

namespace PackCall.Core.Test;

// E11-REQ-04–08, INV-3: HTTP-матрица адаптера Unisender Go на локальном OperatorServer.
[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public class UnisenderGoOperatorHttpTests
{
    private const string SendPath = "/ru/transactional/api/v1/email/send.json";
    private const string SuccessBody = """{"status":"success","job_id":"job-1","emails":["test+tag@example.test"],"failed_emails":{}}""";
    private static readonly SendRequest Request = TestOperatorTests.Request with { MessageText = "Исходный <текст>\n🚀" };

    private static UnisenderGoSender Sender(Uri endpoint, ILogger<UnisenderGoSender>? logger = null, string apiKey = "0") =>
        new(endpoint, apiKey, "Тема", "from@example.test", logger);

    private static Uri Endpoint(Uri baseUrl) => new(baseUrl, SendPath);

    [Fact]
    public async Task SendsExactRequestWithApiKeyHeaderAndDeliveryIdKey()
    {
        await using var server = await OperatorServer.Start(async context =>
        {
            Assert.Equal("POST", context.Request.Method);
            Assert.Equal(SendPath, context.Request.Path);
            Assert.False(context.Request.QueryString.HasValue);
            Assert.Equal("0", context.Request.Headers["X-API-KEY"]);
            Assert.Equal("application/json", context.Request.ContentType?.Split(';')[0]);
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            var message = body.RootElement.GetProperty("message");
            Assert.Single(body.RootElement.EnumerateObject());
            Assert.Equal(5, message.EnumerateObject().Count());
            var recipient = Assert.Single(message.GetProperty("recipients").EnumerateArray());
            Assert.Equal(Request.Address, recipient.GetProperty("email").GetString());
            Assert.Single(recipient.EnumerateObject());
            Assert.Equal(Request.MessageText, message.GetProperty("body").GetProperty("plaintext").GetString());
            Assert.Equal("Тема", message.GetProperty("subject").GetString());
            Assert.Equal("from@example.test", message.GetProperty("from_email").GetString());
            Assert.Equal(Request.DeliveryId.ToString(), message.GetProperty("idempotence_key").GetString());
            await context.Response.WriteAsync(SuccessBody);
        });
        using var sender = Sender(Endpoint(server.Url));
        Assert.Equal(SendResult.Success(), await sender.SendAsync(Request, default));
    }

    [Fact]
    public async Task TwoAttemptsOfSameDeliveryKeepSameIdempotenceKey()
    {
        var keys = new ConcurrentBag<string>();
        await using var server = await OperatorServer.Start(async context =>
        {
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            keys.Add(body.RootElement.GetProperty("message").GetProperty("idempotence_key").GetString()!);
            await context.Response.WriteAsync(SuccessBody);
        });
        using var sender = Sender(Endpoint(server.Url));
        Assert.Equal(SendResult.Success(), await sender.SendAsync(Request, default));
        Assert.Equal(SendResult.Success(), await sender.SendAsync(Request, default));
        Assert.Equal(2, keys.Count);
        Assert.All(keys, key => Assert.Equal(Request.DeliveryId.ToString(), key));
    }

    [Fact]
    public async Task SuccessLogsJobIdWithoutAddressOrApiKey()
    {
        await using var server = await OperatorServer.Start(context => context.Response.WriteAsync(SuccessBody));
        var logger = new RecordingLogger<UnisenderGoSender>();
        using var sender = Sender(Endpoint(server.Url), logger, apiKey: "key-marker-9");
        Assert.Equal(SendResult.Success(), await sender.SendAsync(Request, default));
        var entry = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Information);
        Assert.Contains(Request.DeliveryId.ToString(), entry.Message);
        Assert.Contains("job-1", entry.Message);
        Assert.DoesNotContain(Request.Address, entry.Message);
        Assert.DoesNotContain("key-marker-9", entry.Message);
        Assert.Null(entry.Exception);
    }

    [Fact]
    public async Task OurAddressInFailedEmailsIsTerminalRejection()
    {
        var body = JsonSerializer.Serialize(new
        {
            status = "success", job_id = "job-1", emails = Array.Empty<string>(),
            failed_emails = new Dictionary<string, string> { [Request.Address] = "invalid" }
        });
        await using var server = await OperatorServer.Start(context => context.Response.WriteAsync(body));
        using var sender = Sender(Endpoint(server.Url));
        Assert.Equal(SendResult.Failure("UnisenderGoRejected"), await sender.SendAsync(Request, default));
    }

    [Fact]
    public async Task RejectionOfAllRecipientsIsTerminalRejection()
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 400;
            return context.Response.WriteAsync("""{"status":"error","code":204,"message":"all recipients failed"}""");
        });
        using var sender = Sender(Endpoint(server.Url));
        Assert.Equal(SendResult.Failure("UnisenderGoRejected"), await sender.SendAsync(Request, default));
    }

    [Fact]
    public async Task DuplicateKeyGivesSafeProtocolExceptionWithoutTerminalResult()
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 400;
            return context.Response.WriteAsync("""{"status":"error","code":1573,"message":"duplicate idempotence_key"}""");
        });
        using var sender = Sender(Endpoint(server.Url));
        var error = await Assert.ThrowsAsync<UnisenderGoDuplicateException>(() => sender.SendAsync(Request, default));
        Assert.Equal("UnisenderGoDuplicate", error.Message);
        Assert.Equal(Outcome.Protocol, error.MeasurementOutcome);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task RateLimitWithDeltaSecondsCarriesProviderDelay()
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 429;
            context.Response.Headers.RetryAfter = "123";
            return context.Response.WriteAsync("""{"status":"error","code":429,"message":"too many requests"}""");
        });
        using var sender = Sender(Endpoint(server.Url));
        var result = await sender.SendAsync(Request, default);
        Assert.False(result.IsSuccess);
        Assert.Equal(TimeSpan.FromSeconds(123), result.RetryAfter);
    }

    [Fact]
    public async Task RateLimitWithHttpDateCarriesRemainingDelay()
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 429;
            context.Response.Headers.RetryAfter = DateTimeOffset.UtcNow.AddSeconds(120).ToString("R");
            return Task.CompletedTask;
        });
        using var sender = Sender(Endpoint(server.Url));
        var result = await sender.SendAsync(Request, default);
        Assert.False(result.IsSuccess);
        Assert.NotNull(result.RetryAfter);
        Assert.InRange(result.RetryAfter!.Value, TimeSpan.FromSeconds(110), TimeSpan.FromSeconds(121));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("0")]
    [InlineData("-3")]
    [InlineData("garbage")]
    public async Task RateLimitWithoutPositivePauseLeavesOutcomeUnknown(string? retryAfter)
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 429;
            if (retryAfter is not null) context.Response.Headers.RetryAfter = retryAfter;
            return Task.CompletedTask;
        });
        using var sender = Sender(Endpoint(server.Url));
        var error = await Assert.ThrowsAsync<TestOperatorProtocolException>(() => sender.SendAsync(Request, default));
        Assert.Equal("TestOperatorProtocol", error.Message);
    }

    [Fact]
    public async Task RateLimitWithPastDateLeavesOutcomeUnknown()
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 429;
            context.Response.Headers.RetryAfter = DateTimeOffset.UtcNow.AddSeconds(-30).ToString("R");
            return Task.CompletedTask;
        });
        using var sender = Sender(Endpoint(server.Url));
        await Assert.ThrowsAsync<TestOperatorProtocolException>(() => sender.SendAsync(Request, default));
    }

    [Theory]
    [InlineData(500, SuccessBody, "TestOperatorService")]
    [InlineData(503, SuccessBody, "TestOperatorService")]
    [InlineData(201, SuccessBody, "TestOperatorProtocol")]
    [InlineData(401, SuccessBody, "TestOperatorProtocol")]
    [InlineData(403, SuccessBody, "TestOperatorProtocol")]
    [InlineData(404, SuccessBody, "TestOperatorProtocol")]
    [InlineData(200, """{"status":"success","emails":[],"failed_emails":{}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"status":"success","job_id":"","failed_emails":{}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"status":"success","job_id":1,"failed_emails":{}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"status":"error","job_id":"job-1","failed_emails":{}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"status":"success","job_id":"job-1","failed_emails":[]}""", "TestOperatorProtocol")]
    [InlineData(200, """{"status":"success","status":"error","job_id":"job-1","failed_emails":{}}""", "TestOperatorProtocol")]
    [InlineData(200, "[]", "TestOperatorProtocol")]
    [InlineData(200, "body-marker", "TestOperatorProtocol")]
    [InlineData(400, """{"status":"error","code":999,"message":"other"}""", "TestOperatorProtocol")]
    [InlineData(400, """{"status":"error","code":"204","message":"other"}""", "TestOperatorProtocol")]
    [InlineData(400, """{"status":"success","code":204}""", "TestOperatorProtocol")]
    [InlineData(400, """{"status":"error"}""", "TestOperatorProtocol")]
    public async Task UnexpectedResponseLeavesOutcomeUnknownWithSafeCode(int status, string body, string code)
    {
        var calls = 0;
        await using var server = await OperatorServer.Start(context =>
        {
            Interlocked.Increment(ref calls);
            context.Response.StatusCode = status;
            return context.Response.WriteAsync(body);
        });
        using var sender = Sender(Endpoint(server.Url));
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
        using var sender = Sender(Endpoint(server.Url));
        await Assert.ThrowsAsync<TestOperatorProtocolException>(() => sender.SendAsync(Request, default));
        Assert.Equal(0, Volatile.Read(ref redirected));
    }

    [Fact]
    public async Task DisconnectLeavesOutcomeUnknown()
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Abort();
            return Task.CompletedTask;
        });
        using var sender = Sender(Endpoint(server.Url));
        var error = await Assert.ThrowsAsync<TestOperatorTransportException>(() => sender.SendAsync(Request, default));
        Assert.Equal("TestOperatorTransport", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task TimeoutCoversResponseBody()
    {
        using var partialBodyWritten = new SemaphoreSlim(0);
        await using var server = await OperatorServer.StartPartialResponse(partialBodyWritten);
        using var sender = Sender(Endpoint(server.Url));
        var error = await Assert.ThrowsAsync<TestOperatorTimeoutException>(() => sender.SendAsync(Request, default));
        Assert.True(partialBodyWritten.Wait(0));
        Assert.Equal("TestOperatorTimeout", error.Message);
        Assert.Null(error.InnerException);
    }

    [Fact]
    public async Task ConfiguredTimeoutShortensDeadline()
    {
        await using var server = await OperatorServer.Start(async context =>
        {
            await Task.Delay(TimeSpan.FromSeconds(10), context.RequestAborted);
            await context.Response.WriteAsync(SuccessBody);
        });
        using var sender = new UnisenderGoSender(Endpoint(server.Url), "0", "Тема", "from@example.test",
            timeout: TimeSpan.FromSeconds(1));
        var started = Stopwatch.GetTimestamp();
        await Assert.ThrowsAsync<TestOperatorTimeoutException>(() => sender.SendAsync(Request, default));
        Assert.True(Stopwatch.GetElapsedTime(started) < TimeSpan.FromSeconds(5));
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
        using var sender = Sender(Endpoint(server.Url));
        if (size == 4096)
            Assert.Equal(SendResult.Success(), await sender.SendAsync(Request, default));
        else
        {
            try { await Assert.ThrowsAsync<TestOperatorProtocolException>(() => sender.SendAsync(Request, default)); }
            finally { finishResponse.TrySetResult(); }
        }
    }

    [Fact]
    public async Task InvalidRequestSkipsHttpWithValidationException()
    {
        var calls = 0;
        await using var server = await OperatorServer.Start(context =>
        {
            Interlocked.Increment(ref calls);
            return context.Response.WriteAsync(SuccessBody);
        });
        using var sender = Sender(Endpoint(server.Url));
        foreach (var invalid in new[]
                 {
                     Request with { Channel = ContactChannel.Telegram },
                     Request with { Address = "" },
                     Request with { Address = "not-an-email" },
                     Request with { MessageText = " " },
                     Request with { DeliveryId = Guid.Empty }
                 })
        {
            await Assert.ThrowsAsync<TestOperatorValidationException>(() => sender.SendAsync(invalid, default));
        }
        Assert.Equal(0, Volatile.Read(ref calls));
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<(LogLevel Level, string Message, Exception? Exception)> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) =>
            Entries.Add((logLevel, formatter(state, exception), exception));
    }
}
