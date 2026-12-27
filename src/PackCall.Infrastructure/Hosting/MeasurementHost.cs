using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PackCall.Core.Diagnostics;
using System.Text.Json;

namespace PackCall.Infrastructure.Hosting;

/// <summary>Регистрирует хост измерений в DI по секции конфигурации PerformanceMeasurement.</summary>
public static class MeasurementHosting
{
    /// <summary>Регистрирует хост измерений, если сбор включён в конфигурации.</summary>
    public static IServiceCollection AddPerformanceMeasurement(this IServiceCollection services, IConfiguration configuration,
        string role, string? workerId = null)
    {
        var section = configuration.GetSection("PerformanceMeasurement");
        var options = new MeasurementOptions
        {
            Enabled = section.GetValue<bool>("Enabled"),
            SessionId = section.GetValue<Guid>("SessionId"),
            OutputDirectory = section["OutputDirectory"] ?? "",
            Interval = section.GetValue("Interval", TimeSpan.FromSeconds(10))
        };
        options.Validate();
        if (options.Enabled)
        {
            var worker = new DeliveryWorkerOptions();
            configuration.GetSection(DeliveryWorkerOptions.SectionName).Bind(worker);
            services.AddSingleton<IHostedService>(provider =>
            {
                var profile = provider.GetService<OperatorMeasurementProfile>() ?? OperatorMeasurementProfile.Default;
                var effective = new EffectiveMeasurementSettings(worker.Parallelism, worker.BatchSize,
                    worker.LockDuration.TotalSeconds, worker.RecoveryInterval.TotalSeconds,
                    worker.IdleDelay.TotalSeconds, worker.ErrorDelay.TotalSeconds,
                    profile.Timeout.TotalSeconds, profile.SimulateErrors, profile.Mode);
                return new MeasurementHost(options, role, workerId, effective);
            });
        }
        return services;
    }
}

/// <summary>
/// Периодически пишет интервалы измерений и снимки среды выполнения в файлы с маркерами готовности и остановки.
/// </summary>
public sealed class MeasurementHost : IHostedService, IDisposable
{
    private readonly MeasurementOptions _options;
    private readonly string _role;
    private readonly string? _workerId;
    private readonly MeasurementCollector _collector;
    private readonly MeasurementFileWriter _writer;
    private readonly MeasurementFileWriter _runtimeWriter;
    private readonly RuntimeSampler _runtime;
    private readonly CancellationTokenSource _sampling = new();
    private readonly CancellationTokenSource _writing = new();
    private Task _sampler = Task.CompletedTask, _consumer = Task.CompletedTask, _runtimeTask = Task.CompletedTask, _runtimeConsumer = Task.CompletedTask;
    private bool _started;
    private bool _samplingFailed;
    private readonly EffectiveMeasurementSettings? _effective;

    public MeasurementHost(MeasurementOptions options, string role, string? workerId, EffectiveMeasurementSettings? effective = null)
    {
        if (role is not ("worker" or "api")) throw new ArgumentException("Invalid measurement role.");
        _options = options;
        _role = role;
        _workerId = workerId;
        _effective = effective;
        _collector = new(options);
        _writer = new(options.OutputDirectory, _collector.InstanceId);
        _runtimeWriter = new(options.OutputDirectory, _collector.InstanceId, prefix: "runtime", maximumRecordBytes: 65536);
        _runtime = new(options.SessionId, _collector.InstanceId);
    }

    /// <summary>Запускает запись метрик и снимков среды и создаёт файл готовности process.json.</summary>
    public Task StartAsync(CancellationToken ct)
    {
        try
        {
            Directory.CreateDirectory(_writer.DirectoryPath);
            MeasurementFileWriter.AtomicWrite(Path.Combine(_writer.DirectoryPath, "process.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema_version = 1, session_id = _options.SessionId, instance_id = _collector.InstanceId,
                source = _role, worker_id = _workerId, boot_utc = DateTimeOffset.UtcNow,
                interval_s = _options.Interval.TotalSeconds, runtime_instance_id = _runtime.InstanceId, state = "ready",
                effective_settings = _effective
            }));
            _consumer = Task.Run(() => _writer.RunAsync(_writing.Token), CancellationToken.None);
            _runtimeConsumer = Task.Run(() => _runtimeWriter.RunAsync(_writing.Token), CancellationToken.None);
            _sampler = SampleAsync();
            _runtimeTask = SampleRuntimeAsync();
            _started = true;
        }
        catch { /* Сценарий замера обнаружит отсутствие файла готовности, а приложение продолжит работу. */ }
        return Task.CompletedTask;
    }

    /// <summary>Периодически ставит интервалы измерений в очередь до отмены.</summary>
    private async Task SampleAsync()
    {
        using var timer = new PeriodicTimer(_options.Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(_sampling.Token)) Enqueue(false);
        }
        catch (OperationCanceledException) when (_sampling.IsCancellationRequested) { }
        catch { _samplingFailed = true; }
    }

    /// <summary>Периодически собирает снимки среды выполнения и ставит их в очередь.</summary>
    private async Task SampleRuntimeAsync()
    {
        try
        {
            while (!_sampling.IsCancellationRequested)
            {
                _runtimeWriter.TryEnqueue(_runtime.Collect());
                // Отсчитываем паузу после завершения замера, чтобы медленный замер не вызвал серию запусков подряд.
                await Task.Delay(TimeSpan.FromSeconds(5), _sampling.Token);
            }
        }
        catch (OperationCanceledException) when (_sampling.IsCancellationRequested) { }
        catch { _samplingFailed = true; }
    }

    /// <summary>Закрывает интервал измерений и ставит его JSON в очередь записи.</summary>
    private void Enqueue(bool partial)
    {
        if (_collector.Close(partial) is { } window)
            _writer.TryEnqueue(MeasurementJson.Interval(window, _role, _writer.Dropped));
    }

    /// <summary>Останавливает сбор, дописывает метрики и создаёт файл остановки stopped.json.</summary>
    public async Task StopAsync(CancellationToken ct)
    {
        if (!_started) return;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(5));
        _sampling.Cancel();
        try
        {
            await Task.WhenAll(_sampler, _runtimeTask).WaitAsync(budget.Token);
            Enqueue(true);
            _writer.Complete();
            _runtimeWriter.Complete();
            await Task.WhenAll(_consumer, _runtimeConsumer).WaitAsync(budget.Token);
            MeasurementFileWriter.AtomicWrite(Path.Combine(_writer.DirectoryPath, "stopped.json"), JsonSerializer.SerializeToUtf8Bytes(new
            {
                schema_version = 1, session_id = _options.SessionId, instance_id = _collector.InstanceId,
                end_utc = DateTimeOffset.UtcNow, state = "process_stopped",
                telemetry_status = _samplingFailed || _writer.Failed || _writer.Dropped > 0 || _runtimeWriter.Failed || _runtimeWriter.Dropped > 0 ? "partial" : "complete",
                dropped_intervals = _writer.Dropped
            }));
        }
        catch { _writing.Cancel(); /* При превышении срока завершения файл-маркер не создаётся. */ }
    }

    /// <summary>Отменяет сбор и запись и освобождает коллектор метрик.</summary>
    public void Dispose()
    {
        _sampling.Cancel();
        _writing.Cancel();
        _collector.Dispose();
    }
}
