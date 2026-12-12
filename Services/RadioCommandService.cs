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
