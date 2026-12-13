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
    private readonly EventWaitHandle _hostReady;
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
            _hostReady = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\{name}.host-ready");
        }
        catch
        {
            _activate.Dispose();
            _mutex.Dispose();
            _stop.Dispose();
            throw;
        }

        try
        {
            using var election = new Mutex(false, $@"Local\{name}.election");
            try { election.WaitOne(); }
            catch (AbandonedMutexException) { }
            try
            {
                try { IsPrimary = _mutex.WaitOne(0); }
                catch (AbandonedMutexException) { IsPrimary = true; }
                if (IsPrimary) _hostReady.Reset();
            }
            finally { election.ReleaseMutex(); }
        }
        catch
        {
            try { if (IsPrimary) _mutex.ReleaseMutex(); }
            finally
            {
                _hostReady.Dispose();
                _activate.Dispose();
                _mutex.Dispose();
                _stop.Dispose();
            }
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

    internal void SetHostReady(bool ready)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!IsPrimary) throw new InvalidOperationException("Only the primary instance controls host readiness.");
        if (ready) _hostReady.Set();
        else _hostReady.Reset();
    }

    internal bool WaitForHostReady(TimeSpan timeout)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (IsPrimary) throw new InvalidOperationException("The primary instance cannot wait for itself.");
        int result;
        try { result = WaitHandle.WaitAny(new WaitHandle[] { _mutex, _hostReady }, timeout); }
        catch (AbandonedMutexException) { result = 0; }
        if (result != 0) return result == 1;
        _mutex.ReleaseMutex();
        return false;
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
            try
            {
                if (IsPrimary)
                {
                    try { _hostReady.Reset(); }
                    finally { _mutex.ReleaseMutex(); }
                }
            }
            finally
            {
                _hostReady.Dispose();
                _activate.Dispose();
                _mutex.Dispose();
                _stop.Dispose();
            }
        }
    }
}
