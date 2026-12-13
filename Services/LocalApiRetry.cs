using System;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed class LocalApiRetry
{
    private readonly object _gate = new();
    private CancellationTokenSource? _pending;

    public void Schedule(Action<CancellationToken> retry)
    {
        lock (_gate)
        {
            CancelCore();
            _pending = new CancellationTokenSource();
            _ = WaitAsync(_pending.Token, retry);
        }
    }

    public void Cancel()
    {
        lock (_gate) CancelCore();
    }

    private void CancelCore()
    {
        _pending?.Cancel();
        _pending?.Dispose();
        _pending = null;
    }

    private static async Task WaitAsync(CancellationToken cancellation, Action<CancellationToken> retry)
    {
        try { await Task.Delay(TimeSpan.FromSeconds(3), cancellation).ConfigureAwait(false); }
        catch (OperationCanceledException) { return; }
        if (!cancellation.IsCancellationRequested)
            retry(cancellation);
    }
}
