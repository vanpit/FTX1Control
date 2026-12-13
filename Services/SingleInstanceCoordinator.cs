using System;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

[SupportedOSPlatform("windows")]
internal sealed class SingleInstanceCoordinator : IDisposable
{
    private readonly Mutex _mutex;
    private readonly EventWaitHandle _activate;
    private readonly ManualResetEvent _stop = new(false);
    private Task? _listener;
    private bool _disposed;

    internal SingleInstanceCoordinator(string name)
    {
        try { _mutex = new Mutex(false, $@"Local\{name}.owner"); }
        catch
        {
            _stop.Dispose();
            throw;
        }
        try
        {
            _activate = new EventWaitHandle(false, EventResetMode.AutoReset, $@"Local\{name}.activate");
        }
        catch
        {
            _mutex.Dispose();
            _stop.Dispose();
            throw;
        }

        try
        {
            try { IsPrimary = _mutex.WaitOne(0); }
            catch (AbandonedMutexException) { IsPrimary = true; }
        }
        catch
        {
            _activate.Dispose();
            _mutex.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    internal bool IsPrimary { get; }

    internal void SignalPrimary()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsPrimary) throw new InvalidOperationException("The primary instance cannot signal itself.");
        _activate.Set();
    }

    internal void StartListening(Action activate)
    {
        ArgumentNullException.ThrowIfNull(activate);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsPrimary || _listener is not null) throw new InvalidOperationException("The instance listener cannot be started.");
        _listener = Task.Run(() =>
        {
            var handles = new WaitHandle[] { _stop, _activate };
            while (WaitHandle.WaitAny(handles) == 1)
            {
                try { activate(); }
                catch (Exception exception) { Trace.TraceError($"Unable to activate the existing application: {exception}"); }
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stop.Set();
        try { _listener?.GetAwaiter().GetResult(); }
        finally
        {
            try { if (IsPrimary) _mutex.ReleaseMutex(); }
            finally
            {
                _activate.Dispose();
                _mutex.Dispose();
                _stop.Dispose();
            }
        }
    }
}
