using System.Diagnostics;
using System.Text.Json;
using FakeItEasy;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using PackCall.Core.Entities;
using PackCall.Core.Exceptions;
using PackCall.Core.Sending;
using PackCall.Infrastructure;
using PackCall.Operators;
using PackCall.Operators.Telegram.TelegramBot;

namespace PackCall.Core.Test;

[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public class TelegramOperatorHttpTests
{
    private const string SuccessBody = """{"ok":true,"result":{"message_id":1,"chat":{"id":-9223372036854775808}}}""";
    private const string RateLimitBody = """{"ok":false,"error_code":429,"parameters":{"retry_after":123}}""";
    private static readonly SendRequest Request = TestOperatorTests.Request with
    {
        Channel = ContactChannel.Telegram, Address = "-9223372036854775808", MessageText = "Исходный <текст>\n🚀"
    };

    private static ITelegramQuota Quota()
    {
        var quota = A.Fake<ITelegramQuota>(o => o.Strict());
        A.CallTo(() => quota.WaitForPermitAsync(A<CancellationToken>._)).Returns(Task.CompletedTask);
        return quota;
    }

    private static TelegramSender Sender(Uri baseUrl, ITelegramQuota? quota = null, ILogger<TelegramSender>? logger = null) =>
        new(TelegramOperatorTests.Parse("test", baseUrl.AbsoluteUri).Endpoint!, quota ?? Quota(), logger: logger);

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
        Assert.Equal(SendResult.Success(new SendConfirmation(long.MinValue, 1)), await sender.SendAsync(Request, default));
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
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                ok = true,
                result = new { message_id = 1, chat = new { id = body.RootElement.GetProperty("chat_id").GetInt64() } }
            }));
        });

        var quota = Quota();
        using var sender = new TelegramSender(server.Url, quota, 12345L);
        Assert.Equal(SendResult.Failure("TelegramChatNotAllowed"), await sender.SendAsync(Request, default));
        Assert.Equal(0, Volatile.Read(ref requests));
        A.CallTo(quota).MustNotHaveHappened();
        Assert.Equal(SendResult.Success(new SendConfirmation(12345, 1)), await sender.SendAsync(Request with { Address = "12345" }, default));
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
    [InlineData(429, """{"ok":true,"error_code":429,"parameters":{"retry_after":2}}""", "TestOperatorProtocol")]
    [InlineData(429, """{"ok":false,"error_code":500}""", "TestOperatorProtocol")]
    [InlineData(429, """{"ok":false,"error_code":429,"result":{"message_id":1,"chat":{"id":-9223372036854775808}}}""", "TestOperatorProtocol")]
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
    [InlineData(200, """{"ok":true,"result":{"message_id":1,"chat":{"id":999}}}""", "TestOperatorProtocol")]
    [InlineData(200, """{"ok":true,"error_code":429,"result":{"message_id":1,"chat":{"id":-9223372036854775808}}}""", "TestOperatorProtocol")]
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
    public async Task RateLimitUsesHttpDateWhenBodyDelayIsMissing()
    {
        var date = DateTimeOffset.UtcNow.AddMinutes(2);
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 429;
            context.Response.Headers.RetryAfter = date.ToString("R");
            return context.Response.WriteAsync("""{"ok":false,"error_code":429}""");
        });
        var quota = Quota();
        A.CallTo(() => quota.PauseAsync(A<TimeSpan>._, A<CancellationToken>._)).Returns(Task.CompletedTask);
        using var sender = Sender(server.Url, quota);
        var result = await sender.SendAsync(Request, default);
        Assert.False(result.MissingRetryAfter);
        Assert.InRange(result.RetryAfter!.Value, TimeSpan.FromSeconds(110), TimeSpan.FromMinutes(2));
    }

    [Theory]
    [InlineData(null, 0, 60, true)]
    [InlineData("invalid", -1, 60, true)]
    [InlineData("0", -1, 60, true)]
    [InlineData("129600", -1, 129600, false)]
    [InlineData("2", 129600, 129600, false)]
    public async Task ConfirmedRateLimitPrefersBodyThenHeaderThenDefault(string? header, int bodySeconds,
        int expectedSeconds, bool missingRetryAfter)
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 429;
            if (header is not null)
                context.Response.Headers.RetryAfter = header;
            return context.Response.WriteAsJsonAsync(new { ok = false, error_code = 429, parameters = new { retry_after = bodySeconds } });
        });
        var quota = Quota();
        var expected = TimeSpan.FromSeconds(expectedSeconds);
        var pause = A.CallTo(() => quota.PauseAsync(expected, A<CancellationToken>._));
        pause.Returns(Task.CompletedTask);
        using var sender = Sender(server.Url, quota);

        var result = await sender.SendAsync(Request, default);
        Assert.Equal(expected, result.RetryAfter);
        Assert.Equal(missingRetryAfter, result.MissingRetryAfter);
        Assert.True(result.ReleaseCapture);
        pause.MustHaveHappenedOnceExactly();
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
            return context.Response.WriteAsync(RateLimitBody);
        });
        var quota = Quota();
        var pause = A.CallTo(() => quota.PauseAsync(TimeSpan.FromSeconds(123), A<CancellationToken>._));
        if (pauseFails) pause.Throws(new SendQuotaStoreException("pause", "DatabaseError",
            new InvalidOperationException("provider-secret-marker")));
        else pause.Returns(Task.CompletedTask);
        using var sender = Sender(server.Url, quota);

        var result = await sender.SendAsync(Request, default);

        Assert.False(result.IsSuccess);
        Assert.Equal(TimeSpan.FromSeconds(123), result.RetryAfter);
        A.CallTo(() => quota.WaitForPermitAsync(A<CancellationToken>._)).MustHaveHappenedOnceExactly();
        pause.MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task PermissionFailureSkipsHttpAndPropagatesStoreError()
    {
        var calls = 0;
        await using var server = await OperatorServer.Start(context =>
        {
            Interlocked.Increment(ref calls);
            return context.Response.WriteAsync(SuccessBody);
        });
        var quota = A.Fake<ITelegramQuota>(options => options.Strict());
        var failure = new SendQuotaStoreException("wait", "DatabaseError",
            new InvalidOperationException("provider-secret-marker"));
        A.CallTo(() => quota.WaitForPermitAsync(A<CancellationToken>._)).Throws(failure);
        using var sender = Sender(server.Url, quota);

        var error = await Assert.ThrowsAsync<SendQuotaStoreException>(() => sender.SendAsync(Request, default));

        Assert.Same(failure, error);
        Assert.Equal(0, Volatile.Read(ref calls));
        A.CallTo(() => quota.PauseAsync(A<TimeSpan>._, A<CancellationToken>._)).MustNotHaveHappened();
    }

    [Fact]
    public async Task PermissionCancellationKeepsCallerTokenAndSkipsHttp()
    {
        var calls = 0;
        await using var server = await OperatorServer.Start(context =>
        {
            Interlocked.Increment(ref calls);
            return context.Response.WriteAsync(SuccessBody);
        });
        var quota = A.Fake<ITelegramQuota>(options => options.Strict());
        A.CallTo(() => quota.WaitForPermitAsync(A<CancellationToken>._))
            .ReturnsLazily((CancellationToken token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        using var sender = Sender(server.Url, quota);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.SendAsync(Request, cts.Token));

        Assert.Equal(cts.Token, error.CancellationToken);
        Assert.Equal(0, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task SharedPauseStoreFailureLogsDeliveryIdAndSafeReasonWithoutProviderText()
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 429;
            return context.Response.WriteAsync(RateLimitBody);
        });
        const string secret = "provider-secret-marker";
        var quota = Quota();
        A.CallTo(() => quota.PauseAsync(TimeSpan.FromSeconds(123), A<CancellationToken>._))
            .Throws(new SendQuotaStoreException("pause", "DatabaseError", new InvalidOperationException(secret)));
        var logger = new RecordingLogger<TelegramSender>();
        using var sender = Sender(server.Url, quota, logger);

        var result = await sender.SendAsync(Request, default);

        Assert.False(result.IsSuccess);
        Assert.Equal(TimeSpan.FromSeconds(123), result.RetryAfter);
        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains(Request.DeliveryId.ToString(), warning.Message);
        Assert.Contains("DatabaseError", warning.Message);
        Assert.DoesNotContain(secret, warning.Message);
        Assert.DoesNotContain("Npgsql", warning.Message);
        Assert.Null(warning.Exception);
    }

    [Fact]
    public async Task SharedPauseTimeoutLogsTimeoutAndPreservesRetryAfter()
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 429;
            return context.Response.WriteAsync(RateLimitBody);
        });
        var quota = Quota();
        A.CallTo(() => quota.PauseAsync(TimeSpan.FromSeconds(123), A<CancellationToken>._))
            .ReturnsLazily((TimeSpan _, CancellationToken token) => Task.Delay(Timeout.InfiniteTimeSpan, token));
        var logger = new RecordingLogger<TelegramSender>();
        using var sender = Sender(server.Url, quota, logger);

        var started = Stopwatch.GetTimestamp();
        var result = await sender.SendAsync(Request, default);

        Assert.False(result.IsSuccess);
        Assert.Equal(TimeSpan.FromSeconds(123), result.RetryAfter);
        Assert.True(Stopwatch.GetElapsedTime(started) >= TimeSpan.FromSeconds(4));
        var warning = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Warning);
        Assert.Contains(Request.DeliveryId.ToString(), warning.Message);
        Assert.Contains("Timeout", warning.Message);
        Assert.Null(warning.Exception);
        A.CallTo(() => quota.PauseAsync(TimeSpan.FromSeconds(123), A<CancellationToken>._))
            .MustHaveHappenedOnceExactly();
    }

    [Fact]
    public async Task SharedPauseCancellationOutsideOwnDeadlineIsNotSwallowed()
    {
        await using var server = await OperatorServer.Start(context =>
        {
            context.Response.StatusCode = 429;
            return context.Response.WriteAsync(RateLimitBody);
        });
        var quota = Quota();
        using var external = new CancellationTokenSource();
        A.CallTo(() => quota.PauseAsync(TimeSpan.FromSeconds(123), A<CancellationToken>._))
            .Throws(new OperationCanceledException(external.Token));
        using var sender = Sender(server.Url, quota);

        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => sender.SendAsync(Request, default));

        Assert.Equal(external.Token, error.CancellationToken);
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
            Assert.Equal(SendResult.Success(new SendConfirmation(long.MinValue, 1)), await sender.SendAsync(Request, default));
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
        using var partialBodyWritten = new SemaphoreSlim(0);
        await using var server = await OperatorServer.StartPartialResponse(partialBodyWritten);
        using var sender = Sender(server.Url);
        using var ct = new CancellationTokenSource();
        var pending = sender.SendAsync(Request, ct.Token);
        Assert.True(await partialBodyWritten.WaitAsync(TimeSpan.FromSeconds(5)));
        ct.Cancel();
        var cancelled = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.Equal(ct.Token, cancelled.CancellationToken);
        var error = await Assert.ThrowsAsync<TestOperatorTimeoutException>(() => sender.SendAsync(Request, default));
        Assert.True(partialBodyWritten.Wait(0));
        Assert.Equal("TestOperatorTimeout", error.Message);
        Assert.Null(error.InnerException);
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

// F9: разрешённый чат должен доходить до отправителя через DI-фабрику под обоими ключами.
[Trait("Category", "Integration")]
[Trait("Module", "Operators")]
public class TelegramOperatorDiTests : PostgresTestBase
{
    [PostgresFact]
    public async Task DiFactoryKeepsAllowedChatOnBothKeysAndBlocksForeignChatBeforeHttp()
    {
        var requests = 0;
        await using var server = await OperatorServer.Start(async context =>
        {
            Interlocked.Increment(ref requests);
            using var body = await JsonDocument.ParseAsync(context.Request.Body);
            Assert.Equal(12345L, body.RootElement.GetProperty("chat_id").GetInt64());
            await context.Response.WriteAsync(JsonSerializer.Serialize(new
            {
                ok = true,
                result = new { message_id = 1, chat = new { id = body.RootElement.GetProperty("chat_id").GetInt64() } }
            }));
        });
        var settings = TelegramOperatorTests.Parse("prod", chatId: "12345");
        var liveBot = (Endpoint: new Uri(server.Url, "/bot123:token-marker/sendMessage"), BotId: 777L);
        var services = new ServiceCollection().AddStorage(_connectionString).AddLogging();
        services.AddTelegramOperator(settings, liveBot);
        await using var provider = services.BuildServiceProvider();
        var channelSender = provider.GetRequiredKeyedService<IMessageSender>(ContactChannel.Telegram);
        var pairSender = provider.GetRequiredKeyedService<IMessageSender>(new OperatorKey(ContactChannel.Telegram, "telegram-bot"));
        var foreign = TestOperatorTests.Request with { Channel = ContactChannel.Telegram, Address = "99999" };

        Assert.Equal(SendResult.Failure("TelegramChatNotAllowed"), await channelSender.SendAsync(foreign, default));
        Assert.Equal(SendResult.Failure("TelegramChatNotAllowed"), await pairSender.SendAsync(foreign, default));
        Assert.Equal(0, Volatile.Read(ref requests));
        await using var db = await provider.GetRequiredService<IDbContextFactory<AppDbContext>>().CreateDbContextAsync();
        Assert.Equal(0, await db.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM telegram_bot_quotas").SingleAsync());

        Assert.Equal(SendResult.Success(new SendConfirmation(12345, 1)), await pairSender.SendAsync(foreign with { Address = "12345" }, default));
        Assert.Equal(1, Volatile.Read(ref requests));
        Assert.Equal(777L, await db.Database.SqlQuery<long>(
            $"SELECT bot_id AS \"Value\" FROM telegram_bot_quotas").SingleAsync());
    }
}
