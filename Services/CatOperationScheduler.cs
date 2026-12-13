using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed class CatOperationScheduler(
    SemaphoreSlim gate,
    CatDiagnosticsService diagnostics,
    Action<TimeoutException, CancellationTokenSource> handleTimeout)
{
    private const int MaxQueuedOperations = 64;
    private int _waiterCount;
    private int _priorityWaiterCount;
    private int _maximumQueueLength;
    private long _skippedPollCount;

    internal int WaiterCount => Volatile.Read(ref _waiterCount);

    internal async Task<T> RunAsync<T>(Func<Task<T>> action, CancellationTokenSource cancellation,
        CancellationToken cancellationToken, Func<bool>? canExecute, string source, bool priority = false)
    {
        var connectionToken = cancellation.Token;
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(connectionToken, cancellationToken);
        var token = linkedCancellation.Token;
        var queuedAt = Stopwatch.GetTimestamp();
        var enqueuedUtc = DateTimeOffset.UtcNow;
        diagnostics.Record("operation.queued", source: source, queueLength: Volatile.Read(ref _waiterCount),
            enqueuedUtc: enqueuedUtc, reason: "Waiting for the serialized CAT operation gate.");
        var acquiredAt = Stopwatch.GetTimestamp();
        bool acquiredImmediately;
        try
        {
            if (priority) Interlocked.Increment(ref _priorityWaiterCount);
            while (true)
            {
                acquiredImmediately = await gate.WaitAsync(0, token);
                var currentQueueLength = 0;
                if (!acquiredImmediately)
                {
                    currentQueueLength = Interlocked.Increment(ref _waiterCount);
                    if (currentQueueLength > MaxQueuedOperations)
                    {
                        Interlocked.Decrement(ref _waiterCount);
                        diagnostics.Record("operation.queue_overflow", source: source, queueLength: currentQueueLength,
                            enqueuedUtc: enqueuedUtc, reason: $"CAT operation wait queue capacity is {MaxQueuedOperations}.",
                            critical: true);
                        throw new InvalidOperationException("CAT operation queue is full; retry the operation after current radio activity settles.");
                    }
                    UpdateMaximum(ref _maximumQueueLength, currentQueueLength);
                    try
                    {
                        await gate.WaitAsync(token);
                    }
                    finally
                    {
                        Interlocked.Decrement(ref _waiterCount);
                    }
                }

                if (priority || Volatile.Read(ref _priorityWaiterCount) == 0)
                    break;

                gate.Release();
                await Task.Delay(1, token);
            }
        }
        catch (OperationCanceledException exception)
        {
            diagnostics.Record("operation.cancelled", source: source, enqueuedUtc: enqueuedUtc,
                reason: GetCancellationReason(cancellationToken, connectionToken,
                    exception.Message, "Cancelled before acquiring the CAT operation gate."),
                critical: true);
            throw;
        }
        finally
        {
            if (priority) Interlocked.Decrement(ref _priorityWaiterCount);
        }
        var queueWaitMilliseconds = Stopwatch.GetElapsedTime(acquiredAt).TotalMilliseconds;
        var queueLength = Volatile.Read(ref _waiterCount);
        using var diagnosticOperation = diagnostics.BeginOperation(source, queueLength, enqueuedUtc, queueWaitMilliseconds);
        try
        {
            if (canExecute is not null && !canExecute())
                throw new OperationCanceledException("CAT operation became inapplicable before execution.");
            return await Task.Run(async () =>
            {
                token.ThrowIfCancellationRequested();
                return await action();
            }, token);
        }
        catch (TimeoutException exception)
        {
            handleTimeout(exception, cancellation);
            throw;
        }
        catch (OperationCanceledException exception)
        {
            diagnostics.Record("operation.cancelled", source: source, queueLength: queueLength,
                enqueuedUtc: enqueuedUtc, queueWaitMilliseconds: queueWaitMilliseconds,
                reason: GetCancellationReason(cancellationToken, connectionToken, exception.Message),
                critical: true);
            throw;
        }
        catch (Exception exception)
        {
            diagnostics.Record("operation.failed", source: source, queueLength: queueLength,
                enqueuedUtc: enqueuedUtc, queueWaitMilliseconds: queueWaitMilliseconds,
                reason: exception.Message, critical: true);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<bool> TryRunAsync(Action action, CancellationTokenSource cancellation,
        CancellationToken cancellationToken, string source)
    {
        var connectionToken = cancellation.Token;
        using var linkedCancellation = CancellationTokenSource.CreateLinkedTokenSource(connectionToken, cancellationToken);
        var token = linkedCancellation.Token;
        if (Volatile.Read(ref _priorityWaiterCount) != 0)
        {
            Interlocked.Increment(ref _skippedPollCount);
            diagnostics.Record("poll.skipped", source: source,
                reason: "A priority CAT operation is waiting for the serialized operation gate.");
            return false;
        }
        bool acquired;
        try
        {
            acquired = await gate.WaitAsync(0, token);
        }
        catch (OperationCanceledException exception)
        {
            diagnostics.Record("operation.cancelled", source: source,
                reason: GetCancellationReason(cancellationToken, connectionToken, exception.Message),
                critical: true);
            throw;
        }
        if (acquired && Volatile.Read(ref _priorityWaiterCount) != 0)
        {
            gate.Release();
            acquired = false;
        }
        if (!acquired)
        {
            var skipped = Interlocked.Increment(ref _skippedPollCount);
            diagnostics.Record("poll.skipped", source: source,
                reason: $"Active CAT operation owns the gate; cumulative skipped polls={skipped}.");
            return false;
        }

        using var diagnosticOperation = diagnostics.BeginOperation(source, 0, DateTimeOffset.UtcNow, 0);
        try
        {
            token.ThrowIfCancellationRequested();
            await Task.Run(() =>
            {
                token.ThrowIfCancellationRequested();
                action();
            }, token);
            return true;
        }
        catch (TimeoutException exception)
        {
            handleTimeout(exception, cancellation);
            throw;
        }
        catch (OperationCanceledException exception)
        {
            diagnostics.Record("operation.cancelled", source: source,
                reason: GetCancellationReason(cancellationToken, connectionToken, exception.Message),
                critical: true);
            throw;
        }
        catch (Exception exception)
        {
            diagnostics.Record("operation.failed", reason: exception.Message, critical: true);
            throw;
        }
        finally
        {
            gate.Release();
        }
    }

    private static string GetCancellationReason(CancellationToken callerToken,
        CancellationToken connectionToken, string fallback, string? defaultReason = null)
    {
        if (callerToken.IsCancellationRequested)
            return "Caller-provided cancellation token was cancelled.";
        if (connectionToken.IsCancellationRequested)
            return "CAT connection cancellation token was cancelled (disconnect or shutdown).";
        return string.IsNullOrWhiteSpace(fallback) ? defaultReason ?? "CAT operation was cancelled." : fallback;
    }

    private static void UpdateMaximum(ref int maximum, int value)
    {
        var current = Volatile.Read(ref maximum);
        while (value > current)
        {
            var observed = Interlocked.CompareExchange(ref maximum, value, current);
            if (observed == current)
                return;
            current = observed;
        }
    }
}
