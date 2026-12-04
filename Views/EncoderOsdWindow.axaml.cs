using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace FTX1Control.Views;

internal sealed partial class EncoderOsdWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExTransparent = 0x20;
    private const long WsExToolWindow = 0x80;
    private const long WsExAppWindow = 0x40000;
    private const long WsExLayered = 0x80000;
    private const long WsExNoActivate = 0x08000000;

    public EncoderOsdWindow()
    {
        InitializeComponent();
        try
        {
            ApplyWindowStyles();
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            Close();
            throw;
        }
    }

    internal void ApplyWindowStyles()
    {
        var handle = TryGetPlatformHandle();
        if (handle is null || handle.HandleDescriptor != "HWND")
            throw new InvalidOperationException("The encoder OSD requires a Windows window handle.");

        Marshal.SetLastPInvokeError(0);
        var style = GetWindowLongPtr(handle.Handle, GwlExStyle);
        if (style == IntPtr.Zero && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var updated = (style.ToInt64() | WsExTransparent | WsExToolWindow | WsExLayered | WsExNoActivate)
            & ~WsExAppWindow;
        Marshal.SetLastPInvokeError(0);
        if (SetWindowLongPtr(handle.Handle, GwlExStyle, new IntPtr(updated)) == IntPtr.Zero
            && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
    }

    internal void SetFunction(string name) => FunctionName.Text = name;

    internal void SetPanelVisible(bool visible) => OsdPanel.Opacity = visible ? 1 : 0;

    internal void PositionOnPrimaryScreen()
    {
        var screen = Screens.Primary ?? throw new InvalidOperationException("No primary screen is available for the encoder OSD.");
        Position = CalculatePosition(screen.WorkingArea, screen.Scaling, Width, Height);
    }

    internal static PixelPoint CalculatePosition(PixelRect workingArea, double scale, double width, double height) =>
        new(workingArea.X + (int)Math.Round((workingArea.Width - width * scale) / 2),
            workingArea.Bottom - (int)Math.Round((height + 12) * scale));

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern IntPtr GetWindowLong32(IntPtr window, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr window, int index, IntPtr value);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern IntPtr SetWindowLong32(IntPtr window, int index, IntPtr value);

    private static IntPtr GetWindowLongPtr(IntPtr window, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(window, index) : GetWindowLong32(window, index);

    private static IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(window, index, value) : SetWindowLong32(window, index, value);
}
