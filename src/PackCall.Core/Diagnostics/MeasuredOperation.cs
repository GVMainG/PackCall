namespace PackCall.Core.Diagnostics;

/// <summary>Определяет исключение, которое само задаёт свой исход измерения.</summary>
public interface IMeasuredFailure { Outcome MeasurementOutcome { get; } }

/// <summary>Выполняет операцию с замером длительности и записью исхода в PerformanceMetrics.</summary>
public static class MeasuredOperation
{
    /// <summary>Определяет исход измерения по исключению: отмена, исход из IMeasuredFailure или ошибка.</summary>
    public static Outcome Failure(Exception exception) => exception switch
    {
        OperationCanceledException => Outcome.Cancelled,
        IMeasuredFailure failure => failure.MeasurementOutcome,
        _ => Outcome.Error
    };

    /// <summary>Выполняет операцию с замером длительности и записью исхода в метрики, возвращая результат.</summary>
    public static async Task<T> Run<T>(Operation operation, Func<Task<T>> action,
        Func<T, Outcome>? outcome = null, Event? finished = null,
        Purpose purpose = Purpose.None, TimeProvider? time = null)
    {
        time ??= TimeProvider.System;
        var start = time.GetTimestamp();
        var result = Outcome.Error;
        try
        {
            var value = await action();
            result = outcome?.Invoke(value) ?? Outcome.Success;
            return value;
        }
        catch (Exception exception)
        {
            result = Failure(exception);
            throw;
        }
        finally
        {
            if (finished is { } metric) PerformanceMetrics.Count(metric, result, purpose: purpose);
            PerformanceMetrics.Duration(operation, result, time.GetElapsedTime(start).TotalMilliseconds, purpose);
        }
    }

    /// <summary>Выполняет операцию без результата с замером длительности и записью исхода в метрики.</summary>
    public static Task Run(Operation operation, Func<Task> action, Event? finished = null,
        Purpose purpose = Purpose.None, TimeProvider? time = null) =>
        Run(operation, async () => { await action(); return true; }, finished: finished, purpose: purpose, time: time);
}
