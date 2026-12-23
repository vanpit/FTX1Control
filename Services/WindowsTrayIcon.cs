using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace FTX1Control.Services;

// Avalonia exposes left-click only; its Win32 right-click always constructs a menu presenter.
internal sealed class WindowsTrayIcon : IDisposable
{
    private const uint CallbackMessage = 0x8001; // WM_APP + 1
    private const uint IconId = 1;
    private const uint Add = 0, Modify = 1, Delete = 2, SetVersion = 4;
    private const uint MessageFlag = 1, IconFlag = 2, TipFlag = 4, ShowTipFlag = 0x80;
    private const uint DisplayChanged = 0x007E;
    private const int Select = 0x400, KeySelect = 0x401, ContextMenu = 0x007B;

    private readonly Window _receiver = new();
    private readonly nint _handle;
    private readonly uint _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly Action _select;
    private readonly Action<PixelRect> _contextMenu;
    private NotifyIconData _data;
    private byte[]? _iconBytes;
    private bool _added;
    private bool _version4;
    private bool _disposed;

    internal WindowsTrayIcon(Action select, Action<PixelRect> contextMenu)
    {
        _select = select;
        _contextMenu = contextMenu;
        _handle = _receiver.TryGetPlatformHandle()?.Handle
            ?? throw new InvalidOperationException("The tray message window could not be created.");
        _data = new NotifyIconData
        {
            Size = (uint)Marshal.SizeOf<NotifyIconData>(),
            Window = _handle,
            Id = IconId,
            Flags = MessageFlag | IconFlag | TipFlag | ShowTipFlag,
            Callback = CallbackMessage,
            Tip = "FTX1Control",
            Info = string.Empty,
            InfoTitle = string.Empty
        };
        Win32Properties.AddWndProcHookCallback(_receiver, OnWindowMessage);
        ChangeWindowMessageFilterEx(_handle, _taskbarCreated, 1, 0);
    }

    internal void Update(byte[]? icon, string tooltip)
    {
        if (icon is not null)
        {
            SetIcon(icon);
            _iconBytes = icon;
        }
        _data.Tip = tooltip.Length > 127 ? tooltip[..127] : tooltip;
        Publish();
    }

    private void Publish()
    {
        if (_added && Shell_NotifyIcon(Modify, ref _data))
            return;

        _added = Shell_NotifyIcon(Add, ref _data);
        if (_added)
        {
            _data.Version = 4;
            _version4 = Shell_NotifyIcon(SetVersion, ref _data);
        }
    }

    private nint OnWindowMessage(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        if ((message == _taskbarCreated || message == DisplayChanged) && _iconBytes is { } icon)
        {
            if (message == _taskbarCreated) _added = false;
            SetIcon(icon);
            Publish();
        }
        if (message != CallbackMessage)
            return 0;

        handled = true;
        var notification = (int)lParam & 0xFFFF;
        if (notification is Select or KeySelect || (!_version4 && notification == 0x0202))
            Dispatcher.UIThread.Post(() => { if (!_disposed) _select(); });
        else if (notification == ContextMenu || (!_version4 && notification == 0x0205))
        {
            var identifier = new NotifyIconIdentifier
            {
                Size = (uint)Marshal.SizeOf<NotifyIconIdentifier>(), Window = hwnd, Id = IconId
            };
            PixelRect anchor;
            if (Shell_NotifyIconGetRect(ref identifier, out var rect) == 0)
                anchor = new PixelRect(rect.Left, rect.Top, rect.Right - rect.Left, rect.Bottom - rect.Top);
            else
            {
                var point = _version4
                    ? new NativePoint { X = (short)(long)wParam, Y = (short)((long)wParam >> 16) }
                    : default;
                if (!_version4 || (point.X == -1 && point.Y == -1))
                    GetCursorPos(out point);
                anchor = new PixelRect(point.X, point.Y, 1, 1);
            }
            Dispatcher.UIThread.Post(() => { if (!_disposed) _contextMenu(anchor); });
        }
        return 0;
    }

    private void SetIcon(byte[] ico)
    {
        var taskbar = FindWindow("Shell_TrayWnd", null);
        var dpi = taskbar == 0 ? 96u : GetDpiForWindow(taskbar);
        var pixels = GetSystemMetricsForDpi(49, dpi == 0 ? 96u : dpi); // SM_CXSMICON
        var frame = SystemTrayController.GetIconFrame(ico, pixels).ToArray();
        var handle = CreateIconFromResourceEx(frame, (uint)frame.Length, true, 0x30000, pixels, pixels, 0);
        if (handle == 0) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (_data.Icon != 0) DestroyIcon(_data.Icon);
        _data.Icon = handle;
    }
    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_added)
            Shell_NotifyIcon(Delete, ref _data);
        if (_data.Icon != 0)
            DestroyIcon(_data.Icon);
        _receiver.Close();
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint Size;
        public nint Window;
        public uint Id, Flags, Callback;
        public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public uint State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public uint Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public uint InfoFlags;
        public Guid Guid;
        public nint BalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NotifyIconIdentifier
    {
        public uint Size;
        public nint Window;
        public uint Id;
        public Guid Guid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint { public int X, Y; }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIcon(uint message, ref NotifyIconData data);
    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int Shell_NotifyIconGetRect(ref NotifyIconIdentifier identifier, out NativeRect rect);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string message);
    [DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(nint window, uint message, uint action, nint change);
    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out NativePoint point);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string className, string? windowName);
    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint window);
    [DllImport("user32.dll")]
    private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint CreateIconFromResourceEx(byte[] data, uint size, bool icon,
        uint version, int width, int height, uint flags);
    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(nint icon);
}
