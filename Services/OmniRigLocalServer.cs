using System;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

[SupportedOSPlatform("windows")]
internal sealed class OmniRigLocalServer : IDisposable
{
    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr reserved, uint flags);
    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    private readonly ManualResetEventSlim _stop = new();
    private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _stopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _thread;
    private int _disposed;

    internal OmniRigLocalServer(Guid classId, Func<object> createInstance)
    {
        ArgumentNullException.ThrowIfNull(createInstance);
        _thread = new Thread(() => Run(classId, createInstance))
        {
            IsBackground = true,
            Name = "OmniRig COM class registration"
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        try { _started.Task.GetAwaiter().GetResult(); }
        catch
        {
            _thread.Join();
            _stop.Dispose();
            throw;
        }
    }

    private void Run(Guid classId, Func<object> createInstance)
    {
        try
        {
            Marshal.ThrowExceptionForHR(CoInitializeEx(IntPtr.Zero, 0));
            try
            {
                var factory = new OmniRigClassFactory(createInstance);
                using (var registration = new OmniRigClassObjectRegistration(classId, factory))
                {
                    _started.TrySetResult();
                    _stop.Wait();
                }
            }
            finally { CoUninitialize(); }
            _stopped.TrySetResult();
        }
        catch (Exception exception)
        {
            if (_started.TrySetException(exception)) _stopped.TrySetResult();
            else _stopped.TrySetException(exception);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _stop.Set();
        try { _stopped.Task.GetAwaiter().GetResult(); }
        finally { _stop.Dispose(); }
    }
}
