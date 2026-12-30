using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using PackCall.Core.Diagnostics;
using PackCall.Core.Entities;
using PackCall.Core.Sending;
using PackCall.Core.Services;

// Only the acceptance host registers these controls. All database work is delegated to the production service.
sealed class Sm6Controls
{
    private int _attempts;
    private bool _firstRecoveryPassRecorded;

    private Sm6Controls(string scenario)
    {
        Scenario = scenario;
        DirectoryPath = Path.Combine("/control", scenario);
        Directory.CreateDirectory(DirectoryPath);
    }

    public string Scenario { get; }
    private string DirectoryPath { get; }

    public static void Register(IServiceCollection services, string scenario, Func<IMessageSender> createSender)
    {
        if (scenario is not ("timeout" or "exception" or "cancellation" or "mismatch" or "rejection"
            or "worker-loss" or "recovery" or "stale-result" or "limit" or "late-success" or "stale-rejection"
            or "journal-failure" or "toxi-timeout" or "toxi-down"))
            throw new InvalidOperationException("Unknown SM-6 scenario");

        services.RemoveAllKeyed<IMessageSender>(ContactChannel.Email);
        services.RemoveAllKeyed<IMessageSender>(new OperatorKey(ContactChannel.Email, "EmailMockAgnostic"));
        services.RemoveAllKeyed<IMessageSender>(new OperatorKey(ContactChannel.Email, "EmailMockAgnosticHttp"));
        services.AddSingleton(new Sm6Controls(scenario));
        services.AddKeyedSingleton<IMessageSender>(ContactChannel.Email,
            (sp, _) => new Sm6Sender(sp.GetRequiredService<Sm6Controls>(), createSender()));
        // Закреплённый маршрут резолвится по паре: сценарный отправитель доступен под обоими ключами Email-модулей.
        services.AddKeyedSingleton<IMessageSender>(new OperatorKey(ContactChannel.Email, "EmailMockAgnostic"),
            (sp, _) => new Sm6Sender(sp.GetRequiredService<Sm6Controls>(), createSender()));
        services.AddKeyedSingleton<IMessageSender>(new OperatorKey(ContactChannel.Email, "EmailMockAgnosticHttp"),
            (sp, _) => new Sm6Sender(sp.GetRequiredService<Sm6Controls>(), createSender()));
        services.RemoveAll<IDeliveryProcessingService>();
        services.AddScoped<IDeliveryProcessingService, CaptureBarrier>();
    }

    // Recovery keeps running while capture waits, exposing the released row in Waiting.
    public bool CanCapture => (Scenario != "recovery" && Volatile.Read(ref _attempts) == 0) || Exists("allow-recapture");
    public int LastAttempt => Scenario switch
    {
        "rejection" or "worker-loss" or "recovery" or "stale-result" or "late-success" or "stale-rejection"
            or "journal-failure" => 1,
        "limit" => 3,
        _ => 2
    };

    public int StartAttempt() => Interlocked.Increment(ref _attempts);

    public async Task WaitForAsync(string file, CancellationToken ct)
    {
        while (!Exists(file))
            await Task.Delay(25, ct);
        ct.ThrowIfCancellationRequested();
    }

    public void Record(int attempt, Guid deliveryId, string phase, string? outcome = null, bool leaseCancelled = false)
        => Write($"attempt-{attempt}-{phase}.json", new { attempt, deliveryId, phase, outcome, leaseCancelled });

    public void RecordCapture(IReadOnlyList<Delivery> captured)
    {
        if (Scenario == "worker-loss" && captured.Count > 0)
            Write("captured-delivery.json", captured.Single());
    }

    public void RecordFirstRecoveryPass(int released)
    {
        if (Scenario != "recovery" || _firstRecoveryPassRecorded)
            return;

        Write("first-recovery-pass.json", new { released });
        _firstRecoveryPassRecorded = true;
    }

    public void RecordStaleResult(Guid deliveryId, Outcome outcome, IReadOnlyList<int> affectedRows)
        => Write("processing.json", new { deliveryId, outcome = outcome.ToString(), affectedRows });

    private void Write(string file, object data)
    {
        var path = Path.Combine(DirectoryPath, file);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(data, JsonOptions.Value));
        File.Move(path + ".tmp", path);
    }

    private bool Exists(string file) => File.Exists(Path.Combine(DirectoryPath, file));
}

sealed class CaptureBarrier(DeliveryProcessingService inner, Sm6Controls controls) : IDeliveryProcessingService
{
    public async Task<IReadOnlyList<Delivery>> CaptureBatchAsync(int batchSize, string workerId, TimeSpan lockDuration,
        CancellationToken ct, IReadOnlySet<OperatorKey>? allowed = null)
    {
        if (!controls.CanCapture)
            return [];

        var captured = await inner.CaptureBatchAsync(batchSize, workerId, lockDuration, ct, allowed);
        controls.RecordCapture(captured);
        return captured;
    }

    public Task ProcessAsync(Delivery delivery, CancellationToken ct, CancellationToken shutdownCt = default, Func<bool>? canStart = null) => inner.ProcessAsync(delivery, ct, shutdownCt, canStart);

    public async Task<int> ReleaseExpiredLocksAsync(CancellationToken ct)
    {
        var released = await inner.ReleaseExpiredLocksAsync(ct);
        controls.RecordFirstRecoveryPass(released);
        return released;
    }

    public Task<bool> CompleteCampaignIfFinishedAsync(Guid campaignId, CancellationToken ct) =>
        inner.CompleteCampaignIfFinishedAsync(campaignId, ct);
}

sealed class Sm6Sender(Sm6Controls controls, IMessageSender inner) : IMessageSender, IDisposable
{
    public async Task<SendResult> SendAsync(SendRequest request, CancellationToken ct)
    {
        var attempt = controls.StartAttempt();
        controls.Record(attempt, request.DeliveryId, "entered");
        if (attempt > controls.LastAttempt)
            throw new InvalidOperationException("Unexpected extra SM-6 operator attempt");

        try
        {
            await controls.WaitForAsync($"allow-attempt-{attempt}", ct);
        }
        catch (OperationCanceledException)
        {
            controls.Record(attempt, request.DeliveryId, "finished", "barrier-cancelled");
            throw;
        }

        SendResult result;
        try
        {
            result = await SendScriptedAsync(attempt, request, ct);
        }
        catch (Exception error)
        {
            var leaseCancelled = ct.IsCancellationRequested
                && error is OperationCanceledException cancellation
                && cancellation.CancellationToken == ct;
            controls.Record(attempt, request.DeliveryId, "finished", error.GetType().Name, leaseCancelled);
            throw;
        }
        controls.Record(attempt, request.DeliveryId, "finished", result.IsSuccess ? "accepted" : result.Error);
        // Only SIGKILL ends the first Worker's held result, even after its lease token cancels.
        if (controls.Scenario == "worker-loss")
            await Task.Delay(Timeout.InfiniteTimeSpan, CancellationToken.None);
        else if (controls.Scenario == "late-success")
            await controls.WaitForAsync("allow-late-result", CancellationToken.None);
        else if (controls.Scenario == "recovery")
            await controls.WaitForAsync("allow-result", ct);
        else if (controls.Scenario == "stale-rejection")
            await controls.WaitForAsync("allow-result", ct);
        return result;
    }

    private async Task<SendResult> SendScriptedAsync(int attempt, SendRequest request, CancellationToken ct)
    {
        if (attempt == 1)
        {
            switch (controls.Scenario)
            {
                case "exception":
                    throw new InvalidOperationException("SM-6 scripted operator exception");
                case "cancellation":
                    await Task.Delay(Timeout.InfiniteTimeSpan, ct);
                    throw new InvalidOperationException("Expected lease cancellation");
                case "rejection":
                    return SendResult.Failure("SimulatedOperatorRejected");
                case "stale-rejection":
                    return SendResult.Failure("SimulatedOperatorRejected");
            }
        }
        if (controls.Scenario == "limit" && attempt <= 3)
            throw new InvalidOperationException("SM-6 scripted operator exception");
        return await inner.SendAsync(request, ct);
    }

    public void Dispose() => (inner as IDisposable)?.Dispose();
}
