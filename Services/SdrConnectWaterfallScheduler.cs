using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Threading;
using Microsoft.Win32.SafeHandles;

namespace FTX1Control.Services;

internal sealed class SdrConnectWaterfallScheduler : IDisposable
{
    private const uint HighResolution = 0x00000002;
    private const uint TimerAccess = 0x00100002;
    private readonly object _gate = new();
    private readonly AutoResetEvent _changed = new(false);
    private readonly TimerWaitHandle _timer;
    private readonly Func<long> _nextDeadline;
    private readonly Action _advance;
    private readonly Thread _thread;
    private int _posted;
    private int _stopped;

    internal SdrConnectWaterfallScheduler(Func<long> nextDeadline, Action advance)
    {
        _nextDeadline = nextDeadline;
        _advance = advance;
        var handle = CreateWaitableTimerEx(IntPtr.Zero, null, HighResolution, TimerAccess);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            handle.Dispose();
            _changed.Dispose();
            throw new Win32Exception(error, "Unable to create the SDRconnect waterfall timer.");
        }
        _timer = new TimerWaitHandle(handle);
        _thread = new Thread(Run) { IsBackground = true, Name = "SDRconnect waterfall clock" };
        _thread.Start();
    }

    internal void Notify()
    {
        lock (_gate)
            if (_stopped == 0)
                _changed.Set();
    }

    private void Run()
    {
        try
        {
            var waits = new WaitHandle[] { _changed, _timer };
            var armed = false;
            while (Volatile.Read(ref _stopped) == 0)
            {
                if (Volatile.Read(ref _posted) != 0)
                {
                    _changed.WaitOne();
                    continue;
                }
                var deadline = _nextDeadline();
                if (deadline == 0)
                {
                    if (armed)
                    {
                        if (!CancelWaitableTimer(_timer.SafeWaitHandle))
                            throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to cancel the SDRconnect waterfall timer.");
                        armed = false;
                    }
                    _changed.WaitOne();
                    continue;
                }
                var remaining = deadline - Stopwatch.GetTimestamp();
                var units = remaining <= 0 ? 1 :
                    Math.Max(1, (long)(((Int128)remaining * 10_000_000 + Stopwatch.Frequency - 1) / Stopwatch.Frequency));
                var due = -units;
                if (!SetWaitableTimer(_timer.SafeWaitHandle, ref due, 0, IntPtr.Zero, IntPtr.Zero, false))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to arm the SDRconnect waterfall timer.");
                armed = true;
                if (WaitHandle.WaitAny(waits) != 1 || Volatile.Read(ref _stopped) != 0)
                    continue;
                armed = false;
                if (Interlocked.Exchange(ref _posted, 1) == 0)
                    Dispatcher.UIThread.Post(Advance, DispatcherPriority.Render);
            }
        }
        catch (Exception exception)
        {
            Trace.TraceError($"SDRconnect waterfall clock failed: {exception}");
            Dispatcher.UIThread.Post(() => throw new InvalidOperationException(
                "The SDRconnect waterfall clock failed.", exception));
        }
        finally
        {
            lock (_gate)
            {
                Volatile.Write(ref _stopped, 1);
                _timer.Dispose();
                _changed.Dispose();
            }
        }
    }

    private void Advance()
    {
        try
        {
            if (Volatile.Read(ref _stopped) == 0)
                _advance();
        }
        finally
        {
            Interlocked.Exchange(ref _posted, 0);
            Notify();
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_stopped == 0)
            {
                Volatile.Write(ref _stopped, 1);
                _changed.Set();
            }
        }
    }

    private sealed class TimerWaitHandle : WaitHandle
    {
        internal TimerWaitHandle(SafeWaitHandle handle) => SafeWaitHandle = handle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true, EntryPoint = "CreateWaitableTimerExW")]
    private static extern SafeWaitHandle CreateWaitableTimerEx(IntPtr attributes, string? name, uint flags, uint access);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWaitableTimer(SafeWaitHandle timer, ref long due, int period,
        IntPtr completionRoutine, IntPtr argument, [MarshalAs(UnmanagedType.Bool)] bool resume);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CancelWaitableTimer(SafeWaitHandle timer);
}
