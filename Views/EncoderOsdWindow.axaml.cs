using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed partial class EncoderOsdWindow : Window
{
    private string _spectrumStatus = "Brak urządzenia audio";
    private bool _isTuningLocked;
    private const double TuningFrameHeight = 244;
    private const double RfSectionHeight = 140;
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
    private IntPtr _styledHandle;

    public EncoderOsdWindow()
    {
        // Avalonia recomputes extended styles when showing the native window.
        Win32Properties.AddWindowStylesCallback(this,
            (style, exStyle) => (style, (uint)GetOsdExtendedStyle(exStyle)));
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

    private static long GetOsdExtendedStyle(long style) =>
        (style | WsExTransparent | WsExToolWindow | WsExLayered | WsExNoActivate) & ~WsExAppWindow;

    internal void ShowPrepared()
    {
        if (IsVisible)
            return;
        if (TryGetPlatformHandle()?.Handle != _styledHandle)
            ApplyWindowStyles();
        PositionOnPrimaryScreen();
        UpdateLayout();
        Trace.WriteLine($"OSD Show: size={Width}x{Height}; position={Position}", "Debug");
        Show();
    }

    private void ApplyWindowStyles()
    {
        var handle = TryGetPlatformHandle();
        if (handle is null || handle.HandleDescriptor != "HWND")
            throw new InvalidOperationException("The encoder OSD requires a Windows window handle.");

        Marshal.SetLastPInvokeError(0);
        var style = GetWindowLongPtr(handle.Handle, GwlExStyle);
        if (style == IntPtr.Zero && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var updated = GetOsdExtendedStyle(style.ToInt64());
        if (updated != style.ToInt64())
        {
            Marshal.SetLastPInvokeError(0);
            if (SetWindowLongPtr(handle.Handle, GwlExStyle, new IntPtr(updated)) == IntPtr.Zero
                && Marshal.GetLastPInvokeError() != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            Trace.WriteLine($"OSD styles applied: HWND={handle.Handle}; exStyle=0x{updated:X}", "Debug");
        }
        _styledHandle = handle.Handle;
    }

    internal void SetContent(EncoderOsdContent content, bool resizeToContent)
    {
        if (content.IsTuning)
        {
            SetTuningContent(content);
            return;
        }
        var previousSize = new Size(Width, Height);
        resizeToContent |= TuningContent.IsVisible;
        SetSectionVisible(StandardContent, true);
        SetSectionVisible(TuningContent, false);
        if (Height != 116)
            Height = 116;
        resizeToContent |= !string.Equals(FunctionName.Text, content.FunctionName, StringComparison.Ordinal);
        resizeToContent |= content.Value.Kind == EncoderOsdValueKind.PinnedFrequency
            && (!string.Equals(ValueText.Text, content.Value.Text, StringComparison.Ordinal)
                || !string.Equals(UnitText.Text, content.Value.Unit, StringComparison.Ordinal));
        FunctionName.Text = content.FunctionName;
        ValueText.Text = content.Value.Text;
        UnitText.Text = content.Value.Unit;
        var primaryScreen = Screens.Primary;
        var maximumWidth = primaryScreen is null
            ? 650
            : Math.Max(280, content.Value.Kind == EncoderOsdValueKind.PinnedFrequency
                ? primaryScreen.WorkingArea.Width / primaryScreen.Scaling - 32
                : Math.Min(650, primaryScreen.WorkingArea.Width / primaryScreen.Scaling - 32));
        if (resizeToContent)
        {
            ConfigureContentWidths(maximumWidth);
            OsdPanel.Measure(new Size(double.PositiveInfinity, Height));
            var width = Math.Clamp(OsdPanel.DesiredSize.Width + InitialValueReserve + LayoutRoundingReserve, 280, maximumWidth);
            if (Width != width)
                Width = width;
        }

        ConfigureContentWidths(Width);
        OsdPanel.Measure(new Size(Width, Height));
        if (previousSize != new Size(Width, Height))
            PositionOnPrimaryScreen();
    }

    internal void SetFunctionName(string functionName)
    {
        FunctionName.Text = functionName;
        if (!_isTuningLocked)
            TuningFunctionName.Text = functionName;
    }

    private void SetTuningContent(EncoderOsdContent content)
    {
        SetSectionVisible(StandardContent, false);
        SetSectionVisible(TuningContent, true);
        _isTuningLocked = content.IsTuningLocked;
        TuningFunctionName.Text = _isTuningLocked
            ? LanguageService.IsEnglish ? "Tuning locked (DATA-U)" : "Strojenie zablokowane (DATA-U)"
            : content.FunctionName;
        TuningFunctionName.Foreground = new SolidColorBrush(Color.Parse(
            _isTuningLocked ? "#E53935" : "#C5D0DC"));
        TuningFrequencyText.Text = content.Value.Text;
        TuningFrequencyUnitText.Text = content.Value.Unit;
        TuningModeText.Text = content.ModeCode is char mode
            ? GetModeLabel(mode)
            : "—";

        var filters = content.Filters;
        WidthText.Text = filters?.WidthHz is int width
            ? FormatWidth(width)
            : "—";
        ShiftText.Text = filters?.ShiftHz is int shift
            ? $"{shift:+0;-0;0} Hz"
            : "—";
        NotchText.Text = filters?.NotchEnabled == true && filters.NotchHz is int notch
            ? FormatNotch(notch)
            : filters?.NotchEnabled == true ? "ON"
            : filters?.NotchEnabled == false ? "OFF"
            : "—";
        ContourText.Text = filters?.ContourEnabled == true
            ? (filters.ContourHz is int contour ? FormatContour(contour) : "ON")
                + (filters.ContourLevelDb is decimal level ? $" {level:+0;-0;0} dB" : string.Empty)
            : filters is null ? "—" : "OFF";
        WidthText.Foreground = GetFilterValueBrush(content.ActiveFilterParameter == "filter.width");
        ShiftText.Foreground = GetFilterValueBrush(content.ActiveFilterParameter == "filter.shift");
        NotchText.Foreground = GetFilterValueBrush(content.ActiveFilterParameter == "filter.notch");
        ContourText.Foreground = GetFilterValueBrush(content.ActiveFilterParameter == "filter.contour");
        Spectrum.UpdateOverlay(content.ModeCode, filters);
        RfSpectrum.UpdateOverlay(content.ModeCode, filters);
        Spectrum.SetAudioStatus(_spectrumStatus);
        UpdateTuningGeometry();
    }

    private static void SetSectionVisible(Control section, bool visible)
    {
        if (section.IsVisible != visible)
            section.IsVisible = visible;
    }

    internal void SetRfSpectrumVisible(bool visible) => SetRfSpectrumVisibility(visible, updateGeometry: true);

    internal void PrepareRfSpectrumVisible(bool visible) => SetRfSpectrumVisibility(visible, updateGeometry: false);

    private void SetRfSpectrumVisibility(bool visible, bool updateGeometry)
    {
        var visibilityChanged = RfSpectrumBorder.IsVisible != visible;
        var beforeHeight = Height;
        if (visibilityChanged)
        {
            RfSpectrumBorder.IsVisible = visible;
            AudioSpectrumBorder.CornerRadius = visible ? new CornerRadius(0, 0, 8, 8) : new CornerRadius(8);
        }
        if (updateGeometry)
            UpdateTuningGeometry();
        if (visibilityChanged)
            Trace.WriteLine(
                $"OSD RF visibility changed: visible={visible}; height={beforeHeight}->{Height}; "
                + $"X={Position.X}; Y={Position.Y}; RfBounds={RfSpectrum.Bounds.Width}x{RfSpectrum.Bounds.Height}", "Debug");
    }

    private void UpdateTuningGeometry()
    {
        var rfHeight = RfSpectrumBorder.IsVisible ? RfSectionHeight : 0;
        var rowHeight = new GridLength(rfHeight);
        if (TuningContent.RowDefinitions[1].Height != rowHeight)
            TuningContent.RowDefinitions[1].Height = rowHeight;
        if (!TuningContent.IsVisible)
            return;

        var height = TuningFrameHeight + rfHeight;
        if (Width == 820 && Height == height)
            return;
        if (Width != 820)
            Width = 820;
        if (Height != height)
            Height = height;
        PositionOnPrimaryScreen();
    }

    internal void UpdateRfSpectrum(IReadOnlyList<FtxSpectrumFrame> history,
        long viewportCenterHz, int viewportWidthHz, bool absoluteScale, SdrWaterfallLevels levels)
    {
        RfSpectrum.Update(history, viewportCenterHz, viewportWidthHz, absoluteScale, levels);
    }

    internal void SetRfPassbandHighlightIntensity(int intensity) =>
        RfSpectrum.SetPassbandHighlightIntensity(intensity);

    internal void SetRfPassbandBoundaryLinesEnabled(bool enabled) =>
        RfSpectrum.SetPassbandBoundaryLinesEnabled(enabled);

    internal void SetRfPassbandColorScheme(RfPassbandColorScheme scheme) =>
        RfSpectrum.SetPassbandColorScheme(scheme);

    internal void SetRfDiagnosticContext(SdrOsdDiagnosticContext context, long snapshot, double dispatchDelayMs) =>
        RfSpectrum.SetDiagnosticContext(context, snapshot, dispatchDelayMs);

    private static IBrush GetFilterValueBrush(bool active) =>
        new SolidColorBrush(Color.Parse(active ? "#8ECFF5" : "#F5F8FC"));

    internal void SetSpectrum(float[] samples, int sampleRate)
    {
        if (TuningContent.IsVisible)
            Spectrum.UpdateSpectrum(samples, sampleRate);
    }

    internal void SetAudioStatus(string status)
    {
        _spectrumStatus = status;
        if (TuningContent.IsVisible)
            Spectrum.SetAudioStatus(status);
    }

    internal void SetSpectrumOpacity(double opacity)
    {
        if (TuningContent.IsVisible)
            Spectrum.SetSpectrumOpacity(opacity);
    }

    private static string FormatWidth(int hz) =>
        hz >= 1000
            ? $"{hz / 1000d:0.#} kHz"
            : $"{hz} Hz";

    private static string FormatNotch(int hz) =>
        hz >= 1000
            ? $"{hz / 1000d:0.000} kHz"
            : $"{hz} Hz";

    private static string FormatContour(int hz) =>
        hz >= 1000
            ? $"{hz / 1000d:0.###} kHz"
            : $"{hz} Hz";

    private static string GetModeLabel(char modeCode) =>
        char.ToUpperInvariant(modeCode) switch
        {
            '1' => "LSB",
            '2' => "USB",
            '3' => "CW-U",
            '4' => "FM",
            '5' => "AM",
            '6' => "RTTY-L",
            '7' => "CW-L",
            '8' => "DATA-L",
            '9' => "RTTY-U",
            'A' => "DATA-FM",
            'B' => "FM-N",
            'C' => "DATA-U",
            'D' => "AM-N",
            'E' => "PSK",
            'F' => "DATA-FM-N",
            _ => "—"
        };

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

    internal void PositionOnPrimaryScreen()
    {
        var screen = Screens.Primary ?? throw new InvalidOperationException("No primary screen is available for the encoder OSD.");
        var position = CalculatePosition(screen.WorkingArea, screen.Scaling, Width, Height);
        if (Position == position)
            return;
        Position = position;
        Trace.WriteLine(
            $"OSD position updated: X={Position.X}; Y={Position.Y}; width={Width}; height={Height}; clientSize={ClientSize}", "Debug");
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
