using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed partial class EncoderOsdWindow : Window
{
    private const double HorizontalChromeWidth = 116;
    private const double InitialValueReserve = 42;
    private const double LayoutRoundingReserve = 4;
    private const double FunctionWidthRatio = 0.6;
    private const double ValueStackSpacing = 7;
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

    internal void SetContent(EncoderOsdContent content, bool resizeToContent)
    {
        resizeToContent |= !string.Equals(FunctionName.Text, content.FunctionName, StringComparison.Ordinal);
        FunctionName.Text = content.FunctionName;
        ValueText.Text = content.Value.Text;
        UnitText.Text = content.Value.Unit;
        var primaryScreen = Screens.Primary;
        var maximumWidth = primaryScreen is null
            ? 650
            : Math.Max(280, Math.Min(650, primaryScreen.WorkingArea.Width / primaryScreen.Scaling - 32));
        if (resizeToContent)
        {
            ConfigureContentWidths(maximumWidth);
            OsdPanel.Measure(new Size(double.PositiveInfinity, Height));
            Width = Math.Clamp(OsdPanel.DesiredSize.Width + InitialValueReserve + LayoutRoundingReserve, 280, maximumWidth);
        }

        ConfigureContentWidths(Width);
        OsdPanel.Measure(new Size(Width, Height));
        PositionOnPrimaryScreen();
    }

    private void ConfigureContentWidths(double panelWidth)
    {
        var flexibleWidth = Math.Max(1, panelWidth - HorizontalChromeWidth - LayoutRoundingReserve);
        FunctionName.MaxWidth = flexibleWidth;
        ValueContent.MaxWidth = flexibleWidth;
        FunctionName.Measure(new Size(double.PositiveInfinity, Height));
        EncoderLabel.Measure(new Size(double.PositiveInfinity, Height));
        UnitText.Measure(new Size(double.PositiveInfinity, Height));
        ValueText.MaxWidth = Math.Max(1, flexibleWidth - UnitText.DesiredSize.Width - ValueStackSpacing);
        ValueText.Measure(new Size(double.PositiveInfinity, Height));

        var functionWidth = Math.Max(FunctionName.DesiredSize.Width, EncoderLabel.DesiredSize.Width);
        var valueWidth = ValueText.DesiredSize.Width + UnitText.DesiredSize.Width + ValueStackSpacing;
        if (functionWidth + valueWidth > flexibleWidth)
        {
            var valueReserve = Math.Min(valueWidth, flexibleWidth * (1 - FunctionWidthRatio));
            var maxFunctionWidth = Math.Max(1, flexibleWidth - valueReserve);
            FunctionName.MaxWidth = maxFunctionWidth;
            ValueContent.MaxWidth = Math.Max(1, flexibleWidth - maxFunctionWidth);
            ValueText.MaxWidth = Math.Max(1,
                ValueContent.MaxWidth - UnitText.DesiredSize.Width - ValueStackSpacing);
        }
    }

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
