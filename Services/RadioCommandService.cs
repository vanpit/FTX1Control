using System;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed class RadioCommandService(CatOperationScheduler scheduler)
{
    private CancellationTokenSource? _connection;

    internal CancellationTokenSource? Connection
    {
        get => Volatile.Read(ref _connection);
        set => Volatile.Write(ref _connection, value);
    }

    internal CancellationTokenSource BeginConnection()
    {
        var connection = new CancellationTokenSource();
        if (Interlocked.CompareExchange(ref _connection, connection, null) is not null)
        {
            connection.Dispose();
            throw new InvalidOperationException("A radio command connection is already active.");
        }
        return connection;
    }

    internal void CancelConnection() => Connection?.Cancel();

    internal void EndConnection() => Interlocked.Exchange(ref _connection, null)?.Dispose();

    internal Task<T> RunAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken,
        Func<bool>? canExecute, string source)
    {
        var connection = Connection
            ?? throw new InvalidOperationException("Connect to the radio before sending CAT commands.");
        return scheduler.RunAsync(action, connection, cancellationToken, canExecute, source);
    }

    internal Task<bool> TryRunAsync(Action action, CancellationToken cancellationToken, string source)
    {
        var connection = Connection
            ?? throw new InvalidOperationException("Connect to the radio before sending CAT commands.");
        return scheduler.TryRunAsync(action, connection, cancellationToken, source);
    }
}
