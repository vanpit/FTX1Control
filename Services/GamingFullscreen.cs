using System;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Threading;

namespace FTX1Control.Services;

// The classic OSD targets the primary screen. Compare physical DWM bounds, not the work area.
internal sealed class GamingFullscreen : IDisposable
{
    private readonly DispatcherTimer _poll = new() { Interval = TimeSpan.FromMilliseconds(350) };
    private readonly DispatcherTimer _settle = new() { Interval = TimeSpan.FromMilliseconds(280) };
    private readonly Action<bool> _changed;
    private readonly Func<bool> _detect;
    private readonly WinEvent _callback;
    private readonly nint _hook;
    private bool _active, _disposed, _paused;

    internal void Pause(bool paused)
    {
        _paused = paused;
        if (paused) _settle.Stop();
        else Check();
    }

    internal GamingFullscreen(Action<bool> changed, bool active, Func<bool>? detect = null)
    {
        _detect = detect ?? Detect;
        _active = active;
        _changed = changed;
        _callback = (_, _, _, _, _, _, _) => Check();
        if (detect == null) _hook = SetWinEventHook(3, 3, 0, _callback, 0, 0, 0);
        _poll.Tick += (_, _) => Check();
        _settle.Tick += (_, _) =>
        {
            _settle.Stop();
            if (!_disposed && !_paused && _detect() != _active)
                _changed(_active = !_active);
        };
        _poll.Start();
        Check();
    }

    internal void Check()
    {
        if (_disposed || _paused) return;
        if (_active == _detect()) _settle.Stop();
        else if (!_settle.IsEnabled) _settle.Start();
    }

    internal static bool Covers(PixelRect window, PixelRect monitor, int tolerance) =>
        Math.Abs(window.X - monitor.X) <= tolerance && Math.Abs(window.Y - monitor.Y) <= tolerance
        && Math.Abs(window.Right - monitor.Right) <= tolerance && Math.Abs(window.Bottom - monitor.Bottom) <= tolerance;

    private static bool Detect()
    {
        var hwnd = GetForegroundWindow();
        if (hwnd == 0 || !IsWindowVisible(hwnd) || IsIconic(hwnd) || hwnd == GetShellWindow()) return false;
        GetWindowThreadProcessId(hwnd, out var pid);
        if (pid == Environment.ProcessId || (GetWindowLongW(hwnd, -20) & 0x080000A0) != 0) return false;
        var name = new StringBuilder(128);
        GetClassNameW(hwnd, name, 128);
        if (name.ToString() is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "#32768") return false;
        if (DwmGetWindowAttribute(hwnd, 14, out var cloak, 4) == 0 && cloak.Left != 0) return false;
        if (DwmGetWindowAttribute(hwnd, 9, out var rect, 16) != 0 && !GetWindowRect(hwnd, out rect)) return false;
        return Covers(new(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top),
            new(0, 0, GetSystemMetrics(0), GetSystemMetrics(1)), Math.Max(2, (int)GetDpiForWindow(hwnd) / 32));
    }

    public void Dispose()
    {
        _disposed = true;
        _poll.Stop();
        _settle.Stop();
        if (_hook != 0) UnhookWinEvent(_hook);
    }

    [StructLayout(LayoutKind.Sequential)] private struct Rect32 { public int Left, Top, Right, Bottom; }
    private delegate void WinEvent(nint hook, uint type, nint hwnd, int obj, int child, uint thread, uint time);
    [DllImport("user32")] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEvent callback, uint process, uint thread, uint flags);
    [DllImport("user32")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern nint GetShellWindow();
    [DllImport("user32")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(nint hwnd, StringBuilder name, int count);
    [DllImport("user32")] private static extern bool GetWindowRect(nint hwnd, out Rect32 rect);
    [DllImport("user32")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("dwmapi")] private static extern int DwmGetWindowAttribute(nint hwnd, int attribute, out Rect32 value, int size);
}
