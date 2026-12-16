using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia;
using Avalonia.Threading;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed record PanoramaMouseSnapshot(PixelRect Bounds, double Scaling, double Width,
    double Height, PanoramaSsbMarker[] Markers, PanoramaRange? Range, bool Rx2Enabled, SdrConnectRx2Snapshot Rx2)
{
    internal Point Local(int x, int y) => new(
        (x - Bounds.X) / Scaling - 13, (y - Bounds.Y) / Scaling - 9);
    internal PanoramaSsbMarker? Hit(Point point) =>
        PanoramaSsbMarkers.HitTest(Markers, point, 23, 23 + (Height - 43) * 0.45);
    internal bool CanTune(Point point) => Rx2Enabled && Range is not null && Width > 0
        && point.X >= 0 && point.X <= Width && point.Y >= 23 && point.Y <= Height - 15;
    internal bool CanStop(Point point) => Rx2Enabled && Rx2.Active
        && HamBandPanoramaControl.IsInsideRx2CloseButton(point, Width);
    internal bool OverRx2(Point point) => Rx2Enabled && Rx2.Active && Range is { } range
        && Math.Abs(point.X - (Rx2.FrequencyHz - range.StartHz) / (range.EndHz - range.StartHz) * Width) <= 8
        && point.Y >= 23 && point.Y <= Height - 15;
}

internal enum PanoramaMouseAction { TuneRx2, StopRx2, TuneSsb }
internal readonly record struct PanoramaMouseMove(Point Point, bool Inside, bool MarkerCursor, long Timestamp);

internal sealed class PanoramaMouseHook : IDisposable
{
    private readonly Thread _thread;
    private readonly HookProc _callback;
    private readonly Action<PanoramaMouseMove> _move;
    private readonly Action<PanoramaMouseAction, long, SsbMode> _click;
    private readonly object _moveGate = new();
    private PanoramaMouseSnapshot _snapshot;
    private PanoramaMouseMove _latestMove;
    private bool _moveQueued;
    private int _disposed;
    private uint _threadId;
    private IntPtr _hook;
    private bool _right;
    private bool _close;
    private (long, SsbMode)? _pressed;
    private int _passThrough;
    private int _refreshQueued;
    private (bool Inside, long? Marker, SsbMode? Mode, bool Rx2, bool Cursor,
        SdrConnectRx2Snapshot Receiver)? _hover;
    private const uint RefreshMessage = 0x8001;

    internal PanoramaMouseHook(PanoramaMouseSnapshot snapshot, Action<PanoramaMouseMove> move,
        Action<PanoramaMouseAction, long, SsbMode> click)
    {
        _snapshot = snapshot;
        _move = move;
        _click = click;
        _callback = Callback;
        using var started = new ManualResetEventSlim();
        Exception? startupError = null;
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            PeekMessage(out _, IntPtr.Zero, 0, 0, 0);
            _hook = SetWindowsHookEx(14, _callback, IntPtr.Zero, 0);
            if (_hook == IntPtr.Zero)
                startupError = new Win32Exception(Marshal.GetLastWin32Error(), "Unable to install panorama mouse hook.");
            started.Set();
            if (startupError is not null)
                return;
            try
            {
                int result;
                while ((result = GetMessage(out var message, IntPtr.Zero, 0, 0)) > 0)
                {
                    if (message.Id == RefreshMessage)
                    {
                        Interlocked.Exchange(ref _refreshQueued, 0);
                        if (GetCursorPos(out var cursor))
                            PublishMove(cursor.X, cursor.Y);
                        else
                            Trace.TraceWarning($"Unable to read panorama cursor: {Marshal.GetLastWin32Error()}.");
                        continue;
                    }
                    TranslateMessage(ref message);
                    DispatchMessage(ref message);
                }
                if (result < 0)
                    Trace.TraceError($"Panorama mouse message loop failed: {Marshal.GetLastWin32Error()}.");
            }
            finally
            {
                if (!UnhookWindowsHookEx(_hook))
                    Trace.TraceError($"Unable to remove panorama mouse hook: {Marshal.GetLastWin32Error()}.");
                _hook = IntPtr.Zero;
            }
        }) { IsBackground = true, Name = "Panorama mouse hook" };
        _thread.Start();
        started.Wait();
        if (startupError is not null)
        {
            _thread.Join();
            throw startupError;
        }
    }

    internal void Update(PanoramaMouseSnapshot snapshot)
    {
        Volatile.Write(ref _snapshot, snapshot);
        if (Interlocked.Exchange(ref _refreshQueued, 1) == 0
            && !PostThreadMessage(_threadId, RefreshMessage, UIntPtr.Zero, IntPtr.Zero))
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to refresh panorama mouse snapshot.");
    }

    private void PublishMove(int x, int y)
    {
        var snapshot = Volatile.Read(ref _snapshot);
        var inside = snapshot.Bounds.Contains(new PixelPoint(x, y));
        var point = snapshot.Local(x, y);
        var marker = inside ? snapshot.Hit(point) : null;
        var overRx2 = inside && snapshot.OverRx2(point);
        var cursor = marker is not null && _passThrough == 0;
        var hover = (inside, marker?.Detection.FrequencyHz, marker?.Detection.Mode,
            overRx2, cursor, overRx2 ? snapshot.Rx2 : default);
        if (_hover == hover)
            return;
        _hover = hover;
        QueueMove(new PanoramaMouseMove(point, inside, cursor, Stopwatch.GetTimestamp()));
    }

    private IntPtr Callback(int code, IntPtr message, IntPtr data)
    {
        var started = SdrTimingDiagnostics.Enabled ? Stopwatch.GetTimestamp() : 0;
        try
        {
            return ProcessMouse(code, message, data);
        }
        finally
        {
            if (started != 0)
                SdrTimingDiagnostics.MouseHookCompleted(started);
        }
    }

    private IntPtr ProcessMouse(int code, IntPtr message, IntPtr data)
    {
        if (code < 0 || Volatile.Read(ref _disposed) != 0)
            return CallNextHookEx(_hook, code, message, data);
        var mouse = Marshal.PtrToStructure<MouseData>(data);
        var snapshot = Volatile.Read(ref _snapshot);
        var inside = snapshot.Bounds.Contains(new PixelPoint(mouse.X, mouse.Y));
        var point = snapshot.Local(mouse.X, mouse.Y);
        var type = message.ToInt32();
        if (type == 0x200)
        {
            PublishMove(mouse.X, mouse.Y);
            return CallNextHookEx(_hook, code, message, data);
        }
        var mask = type switch
        {
            0x201 or 0x202 => 1,
            0x204 or 0x205 => 2,
            0x207 or 0x208 => 4,
            0x20B or 0x20C => (mouse.Data >> 16) == 1 ? 8 : 16,
            _ => 0
        };
        if (type is 0x202 or 0x205 or 0x208 or 0x20C)
            _passThrough &= ~mask;
        var marker = inside ? snapshot.Hit(point) : null;
        if (type == 0x204)
        {
            _right = inside && snapshot.CanTune(point);
            if (_right)
                return new IntPtr(1);
        }
        else if (type == 0x205 && _right)
        {
            _right = false;
            if (inside && snapshot.CanTune(point) && snapshot.Range is { } range)
                QueueClick(PanoramaMouseAction.TuneRx2,
                    (long)Math.Round(range.StartHz + point.X / snapshot.Width * (range.EndHz - range.StartHz)));
            return new IntPtr(1);
        }
        else if (type == 0x201)
        {
            _close = inside && snapshot.CanStop(point);
            if (_close)
                return new IntPtr(1);
            if (marker is { } hit)
            {
                _pressed = (hit.Detection.FrequencyHz, hit.Detection.Mode);
                return new IntPtr(1);
            }
        }
        else if (type == 0x202 && _close)
        {
            _close = false;
            if (inside && snapshot.CanStop(point))
                QueueClick(PanoramaMouseAction.StopRx2);
            return new IntPtr(1);
        }
        else if (type == 0x202 && _pressed is { } pressed)
        {
            _pressed = null;
            if (marker is { } released && (released.Detection.FrequencyHz, released.Detection.Mode) == pressed)
                QueueClick(PanoramaMouseAction.TuneSsb, pressed.Item1, pressed.Item2);
            return new IntPtr(1);
        }
        if (type is 0x201 or 0x204 or 0x207 or 0x20B)
        {
            _passThrough |= mask;
            PublishMove(mouse.X, mouse.Y);
        }
        else if (type is 0x202 or 0x205 or 0x208 or 0x20C)
            PublishMove(mouse.X, mouse.Y);
        return CallNextHookEx(_hook, code, message, data);
    }

    private void QueueMove(PanoramaMouseMove move)
    {
        lock (_moveGate)
        {
            _latestMove = move;
            if (_moveQueued)
                return;
            _moveQueued = true;
        }
        Dispatcher.UIThread.Post(() =>
        {
            PanoramaMouseMove latest;
            lock (_moveGate)
            {
                latest = _latestMove;
                _moveQueued = false;
            }
            if (Volatile.Read(ref _disposed) == 0)
                _move(latest);
        }, DispatcherPriority.Input);
    }

    private void QueueClick(PanoramaMouseAction action, long frequency = 0, SsbMode mode = default) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (Volatile.Read(ref _disposed) == 0)
                _click(action, frequency, mode);
        }, DispatcherPriority.Input);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;
        if (_thread.IsAlive && !PostThreadMessage(_threadId, 0x12, UIntPtr.Zero, IntPtr.Zero)
            && _thread.IsAlive)
            throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to stop panorama mouse thread.");
        _thread.Join();
    }

    private delegate IntPtr HookProc(int code, IntPtr message, IntPtr data);
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseData
    {
        internal int X, Y;
        internal uint Data, Flags, Time;
        internal IntPtr Extra;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct Message
    {
        internal IntPtr Window;
        internal uint Id;
        internal UIntPtr WParam;
        internal IntPtr LParam;
        internal uint Time;
        internal NativePoint Point;
        internal uint Private;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { internal int X, Y; }
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int id, HookProc callback, IntPtr module, uint thread);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern int GetMessage(out Message message, IntPtr window, uint first, uint last);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PeekMessage(out Message message, IntPtr window, uint first, uint last, uint remove);
    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool TranslateMessage(ref Message message);
    [DllImport("user32.dll")] private static extern IntPtr DispatchMessage(ref Message message);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)] private static extern bool PostThreadMessage(uint thread, uint message, UIntPtr wParam, IntPtr lParam);
}
