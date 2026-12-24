using System;
using System.ComponentModel;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using FTX1Control.Services;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

internal sealed partial class EncoderOsdWindow : Window
{
    private string _spectrumStatus = "Brak urządzenia audio";
    private bool _isTuningLocked;
    private const double TuningFrameHeight = 262;
    private const double TransmitFrameHeight = 280;
    private const double RfSectionHeight = 166;
    private const double SsbDiagnosticsHeight = 55;
    private bool _ssbDiagnosticFrozen;
    private bool _ssbDiagnosticLegend;
    private bool _ssbDiagnosticsEnabled;
    private const double HorizontalChromeWidth = 116;
    private const double InitialValueReserve = 42;
    private const double LayoutRoundingReserve = 4;
    private const double FunctionWidthRatio = 0.6;
    private const double ValueStackSpacing = 7;
    private const double TuningModeFontSize = 22;
    private const double MinimumTuningModeFontSize = 8;
    private const double TuningModeTextSafetyMargin = 8;
    internal const double AdjacentOsdGap = 8;
    private const double DefaultTuningFrameWidth = 820;
    private const double MinimumAdjacentWidth = 80;
    private const int GwlExStyle = -20;
    internal const long WsExTransparentStyle = 0x20;
    private const long WsExTransparent = WsExTransparentStyle;
    private const long WsExToolWindow = 0x80;
    private const long WsExAppWindow = 0x40000;
    private const long WsExLayered = 0x80000;
    private const long WsExNoActivate = 0x08000000;
    private IntPtr _styledHandle;
    private bool _cursorUnavailable;
    private bool _interactionRegionHovered;
    private bool _interactiveControlHovered;
    private PixelRect? _adjacentWindowBounds;
    private PixelRect? _leftAdjacentWindowBounds;
    private PixelRect? _panoramaInteractionBounds;
    private double _adjacentWindowWidth;
    private double _tuningFrameWidth = DefaultTuningFrameWidth;
    private EncoderOsdWindow? _positionAnchor;
    private readonly DispatcherTimer _diagnosticPointerTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    internal event Action<bool>? InteractionRegionChanged;
    internal event Action? GeometryChanged;
    internal event Action? PinRequested;
    internal event Action<int>? WaterfallBrightnessStepRequested;
    internal double AdjacentWindowWidth => _adjacentWindowWidth;

    public EncoderOsdWindow()
    {
        // Avalonia recomputes extended styles when showing the native window.
        Win32Properties.AddWindowStylesCallback(this,
            (style, exStyle) => (style, (uint)GetOsdExtendedStyleForPin(exStyle, _interactiveControlHovered)));
        InitializeComponent();
        SetPinned(false);
        SsbDiagnostics.SetHoverEnabled(false);
        _diagnosticPointerTimer.Tick += (_, _) => UpdateDiagnosticPointer();
        PointerExited += (_, _) => SetInteractiveControlActive(false);
        PinButton.PointerExited += (_, _) => SetInteractiveControlActive(false);
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
                UpdateDiagnosticInteractivity();
            if (e.Property == WidthProperty || e.Property == HeightProperty)
                GeometryChanged?.Invoke();
        };
        TuningContent.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
                UpdateDiagnosticInteractivity();
        };
        SsbDiagnostics.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
                UpdateDiagnosticInteractivity();
        };
        Opened += (_, _) => UpdateDiagnosticInteractivity();
        Closed += (_, _) =>
        {
            _diagnosticPointerTimer.Stop();
            SsbDiagnostics.CloseTooltip();
            SetInteractionRegionHovered(false);
        };
        TuningHeader.SizeChanged += (_, _) => FitTuningModeText();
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

    internal static long GetOsdExtendedStyle(long style) =>
        GetOsdExtendedStyleForPin(style, pinInteractionActive: false);

    private static long GetOsdExtendedStyleForPin(long style, bool pinInteractionActive)
    {
        var result = style | WsExToolWindow | WsExLayered | WsExNoActivate;
        result &= ~WsExAppWindow;
        return pinInteractionActive ? result & ~WsExTransparent : result | WsExTransparent;
    }

    internal void SetPinned(bool pinned)
    {
        PinIcon.Stroke = new SolidColorBrush(Color.Parse(pinned ? "#39AFFF" : "#758391"));
        ToolTip.SetTip(PinButton, pinned ? "Unpin OSD" : "Pin OSD");
    }

    private void OnPinClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        PinRequested?.Invoke();

    private void OnWaterfallBrightnessDecreaseClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        WaterfallBrightnessStepRequested?.Invoke(-1);

    private void OnWaterfallBrightnessIncreaseClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        WaterfallBrightnessStepRequested?.Invoke(1);

    internal void SetWaterfallBrightness(double brightnessDb)
    {
        WaterfallBrightnessValue.Text = $"{brightnessDb.ToString("0.##", CultureInfo.CurrentCulture)} dB";
        WaterfallBrightnessDecreaseButton.IsEnabled = brightnessDb > -40;
        WaterfallBrightnessIncreaseButton.IsEnabled = brightnessDb < 40;
    }

    internal static bool ShouldEnableDiagnosticInteraction(bool visible, bool tuning, bool diagnostic,
        bool interactiveLayers) => visible && tuning && diagnostic && interactiveLayers;

    internal static PixelPoint CalculateAdjacentPosition(PixelPoint tuningPosition, double tuningWidth,
        double scale, double gapDip) =>
        new(tuningPosition.X + (int)Math.Round((tuningWidth + gapDip) * scale), tuningPosition.Y);

    internal static PixelPoint CalculateTuningGroupPosition(PixelRect workingArea, double scale,
        double tuningWidth, double height, double adjacentWidth, double gapDip)
    {
        var position = CalculatePosition(workingArea, scale, tuningWidth, height);
        if (adjacentWidth <= 0)
            return position;
        var totalWidth = (int)Math.Ceiling((tuningWidth + gapDip + adjacentWidth) * scale);
        var x = workingArea.X + (int)Math.Round((workingArea.Width - totalWidth) / 2d);
        x = Math.Clamp(x, workingArea.X, Math.Max(workingArea.X, workingArea.Right - totalWidth));
        return new PixelPoint(x, position.Y);
    }

    internal static (double TuningWidth, double AdjacentWidth) CalculateTuningGroupWidths(
        double availableWidth, double preferredAdjacentWidth, double gapDip, double preferredTuningWidth)
    {
        var adjacentWidth = Math.Min(preferredAdjacentWidth,
            Math.Max(MinimumAdjacentWidth, availableWidth - preferredTuningWidth - gapDip));
        var tuningWidth = Math.Max(1, Math.Min(preferredTuningWidth,
            availableWidth - adjacentWidth - gapDip));
        return (tuningWidth, adjacentWidth);
    }

    internal void SetAdjacentWindowBounds(PixelRect? bounds)
    {
        if (_adjacentWindowBounds == bounds)
            return;
        _adjacentWindowBounds = bounds;
        if (IsPointerMonitoringEnabled)
            UpdateDiagnosticPointer();
    }

    internal void SetLeftAdjacentWindowBounds(PixelRect? bounds)
    {
        if (_leftAdjacentWindowBounds == bounds)
            return;
        _leftAdjacentWindowBounds = bounds;
        if (IsPointerMonitoringEnabled)
            UpdateDiagnosticPointer();
    }

    internal void SetPanoramaInteractionBounds(PixelRect? bounds)
    {
        if (_panoramaInteractionBounds == bounds)
            return;
        _panoramaInteractionBounds = bounds;
        if (IsPointerMonitoringEnabled)
            UpdateDiagnosticPointer();
    }

    internal void SetAdjacentWindowWidth(double width)
    {
        var previousWidth = _adjacentWindowWidth;
        var previousFrameWidth = _tuningFrameWidth;
        if (width <= 0)
        {
            _adjacentWindowWidth = 0;
            _tuningFrameWidth = DefaultTuningFrameWidth;
        }
        else
        {
            var screen = Screens.Primary
                ?? throw new InvalidOperationException("No primary screen is available for the encoder OSD.");
            var availableWidth = screen.WorkingArea.Width / screen.Scaling;
            (_tuningFrameWidth, _adjacentWindowWidth) = CalculateTuningGroupWidths(
                availableWidth, width, AdjacentOsdGap, DefaultTuningFrameWidth);
        }

        if (previousWidth == _adjacentWindowWidth && previousFrameWidth == _tuningFrameWidth)
            return;
        if (TuningContent.IsVisible && Width != _tuningFrameWidth)
            Width = _tuningFrameWidth;
        PositionOnPrimaryScreen();
    }

    internal bool IsCursorWithinInteractionRegion()
    {
        if (!IsPointerMonitoringEnabled || !GetCursorPos(out var cursor))
            return false;
        return IsPointInInteractionRegion(new PixelPoint(cursor.X, cursor.Y));
    }

    internal bool IsPointInInteractionRegion(PixelPoint point)
    {
        var scale = Screens.Primary?.Scaling ?? 1;
        var mainBounds = new PixelRect(Position,
            new PixelSize((int)Math.Ceiling(Width * scale), (int)Math.Ceiling(Height * scale)));
        var left = _leftAdjacentWindowBounds is PixelRect leftBounds ? leftBounds.X : mainBounds.X;
        var right = _adjacentWindowBounds is PixelRect adjacent ? adjacent.Right : mainBounds.Right;
        var top = mainBounds.Y;
        var bottom = mainBounds.Bottom;
        if (_leftAdjacentWindowBounds is PixelRect leftAdjacent)
        {
            top = Math.Min(top, leftAdjacent.Y);
            bottom = Math.Max(bottom, leftAdjacent.Bottom);
        }
        if (_adjacentWindowBounds is PixelRect rightAdjacent)
        {
            top = Math.Min(top, rightAdjacent.Y);
            bottom = Math.Max(bottom, rightAdjacent.Bottom);
        }
        var groupBounds = new PixelRect(left, top, right - left, bottom - top);
        return groupBounds.Contains(point)
            || _panoramaInteractionBounds is PixelRect panoramaBounds && panoramaBounds.Contains(point);
    }

    private bool IsPointerMonitoringEnabled => IsVisible && TuningContent.IsVisible;

    private bool DiagnosticInteractionEnabled => TopLevel.GetTopLevel(SsbDiagnostics) == this
        && ShouldEnableDiagnosticInteraction(
        IsVisible, TuningContent.IsVisible, SsbDiagnostics.IsVisible,
        SsbDiagnostics.HasInteractiveLayers);

    private void UpdateDiagnosticInteractivity()
    {
        SsbDiagnostics.SetHoverEnabled(DiagnosticInteractionEnabled);
        if (IsPointerMonitoringEnabled)
        {
            _diagnosticPointerTimer.Start();
            UpdateDiagnosticPointer();
        }
        else
        {
            _diagnosticPointerTimer.Stop();
            SetInteractiveControlActive(false);
            SetDiagnosticPointer(null);
            SetInteractionRegionHovered(false);
        }
    }

    private void UpdateDiagnosticPointer()
    {
        if (!IsPointerMonitoringEnabled)
            return;
        if (TryGetPlatformHandle()?.Handle != _styledHandle)
            ApplyWindowStyles();
        if (!GetCursorPos(out var cursor))
        {
            if (!_cursorUnavailable)
            {
                _cursorUnavailable = true;
                var error = Marshal.GetLastPInvokeError();
                if (DiagnosticInteractionEnabled)
                    SsbDiagnostics.RecordTooltipEvent($"cursor unavailable: {error}");
                Trace.TraceWarning($"SSB diagnostic cursor unavailable: {new Win32Exception(error).Message}");
            }
            SetInteractiveControlActive(false);
            SetInteractionRegionHovered(false);
            SetDiagnosticPointer(null);
            return;
        }
        if (_cursorUnavailable)
        {
            _cursorUnavailable = false;
            if (DiagnosticInteractionEnabled)
                SsbDiagnostics.RecordTooltipEvent("cursor available");
        }
        var pixelPosition = new PixelPoint(cursor.X, cursor.Y);
        UpdateInteractiveControl(pixelPosition);
        SetInteractionRegionHovered(IsPointInInteractionRegion(pixelPosition));
        if (DiagnosticInteractionEnabled)
        {
            var position = SsbDiagnostics.PointToClient(pixelPosition);
            SetDiagnosticPointer(new Rect(SsbDiagnostics.Bounds.Size).Contains(position) ? position : null);
        }
        else
            SetDiagnosticPointer(null);
    }

    private void SetDiagnosticPointer(Point? position)
    {
        SsbDiagnostics.SetPointerPosition(DiagnosticInteractionEnabled ? position : null);
    }

    private void UpdateInteractiveControl(PixelPoint screenPosition)
    {
        var overPin = PinButton.IsVisible && TopLevel.GetTopLevel(PinButton) == this
            && new Rect(PinButton.Bounds.Size).Contains(PinButton.PointToClient(screenPosition));
        var overBrightness = WaterfallBrightnessControl.IsVisible
            && TopLevel.GetTopLevel(WaterfallBrightnessControl) == this
            && new Rect(WaterfallBrightnessControl.Bounds.Size)
                .Contains(WaterfallBrightnessControl.PointToClient(screenPosition));
        SetInteractiveControlActive(overPin || overBrightness);
    }

    private void SetInteractiveControlActive(bool active)
    {
        if (_interactiveControlHovered == active)
            return;
        _interactiveControlHovered = active;
        IsHitTestVisible = active;
        if (TryGetPlatformHandle()?.Handle == _styledHandle)
            _styledHandle = ApplyPassiveWindowStyles(this);
    }

    private void SetInteractionRegionHovered(bool hovered)
    {
        if (_interactionRegionHovered == hovered)
            return;
        _interactionRegionHovered = hovered;
        InteractionRegionChanged?.Invoke(hovered);
    }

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
        _styledHandle = ApplyPassiveWindowStyles(this);
    }

    internal static IntPtr ApplyPassiveWindowStyles(Window window)
    {
        var handle = window.TryGetPlatformHandle();
        if (handle is null || handle.HandleDescriptor != "HWND")
            throw new InvalidOperationException("The encoder OSD requires a Windows window handle.");

        Marshal.SetLastPInvokeError(0);
        var style = GetWindowLongPtr(handle.Handle, GwlExStyle);
        if (style == IntPtr.Zero && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var pinInteractionActive = window is EncoderOsdWindow osdWindow
            && osdWindow._interactiveControlHovered;
        var updated = GetOsdExtendedStyleForPin(style.ToInt64(), pinInteractionActive);
        if (updated != style.ToInt64())
        {
            Marshal.SetLastPInvokeError(0);
            if (SetWindowLongPtr(handle.Handle, GwlExStyle, new IntPtr(updated)) == IntPtr.Zero
                && Marshal.GetLastPInvokeError() != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
            Trace.WriteLine($"OSD styles applied: HWND={handle.Handle}; exStyle=0x{updated:X}", "Debug");
        }
        return handle.Handle;
    }

    internal void SetTunerOffAlert()
    {
        SetContent(new EncoderOsdContent("TUNER", new EncoderOsdValue("OFF", string.Empty,
            EncoderOsdValueKind.Level), 0), resizeToContent: true);
        FunctionName.Foreground = Brushes.OrangeRed;
        ValueText.Foreground = Brushes.OrangeRed;
    }

    internal void SetContent(EncoderOsdContent content, bool resizeToContent)
    {
        if (TransmitContent.IsVisible)
        {
            if (content.EncoderOverrideFunction is not null)
                SetTransmitOverride(content.FunctionName, content.Value.Text, content.Value.Unit);
            return;
        }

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

    internal void ShowTransmitFrame(MainViewModel model, double? peak)
    {
        SetSectionVisible(StandardContent, false);
        SetSectionVisible(TuningContent, false);
        SetSectionVisible(TransmitContent, true);
        var geometryChanged = Width != 820 || Height != TransmitFrameHeight;
        if (Width != 820)
            Width = 820;
        if (Height != TransmitFrameHeight)
            Height = TransmitFrameHeight;
        UpdateTransmitFrame(model, peak);
        if (geometryChanged && IsVisible)
            PositionOnPrimaryScreen();
        ShowPrepared();
    }

    internal void UpdateTransmitFrame(MainViewModel model, double? peak)
    {
        if (!TransmitContent.IsVisible)
            return;
        UpdateTransmitHeader(model);
        UpdateTransmitPower(model, peak);
        UpdateTransmitSwr(model);
        UpdateTransmitAlc(model);
    }

    internal void UpdateTransmitHeader(MainViewModel model)
    {
        var frequencyHz = model.TransmitVfo == 0 ? model.MainFrequencyHz
            : model.TransmitVfo == 1 ? model.SubFrequencyHz : null;
        TransmitFrequencyText.Text = frequencyHz is > 0
            ? (frequencyHz.Value / 1_000_000d).ToString("0.000 000", CultureInfo.InvariantCulture)
            : "—";
        var modeCode = model.TransmitVfo == 0 ? model.MainModeCode
            : model.TransmitVfo == 1 ? model.SubModeCode : null;
        TransmitModeText.Text = modeCode is char mode ? GetModeLabel(mode) : "—";
        TransmitTitleText.Text = LanguageService.IsEnglish ? "Transmit" : "Nadawanie";
    }

    internal void UpdateTransmitPower(MainViewModel model, double? peak)
    {
        TransmitPoText.Text = model.PowerOutputReading;
        SetTransmitPeak(peak);
        TransmitSetText.Text = model.RfPowerWatts is int set
            ? $"SET {set} W" : "SET —";
        TransmitPoMeter.Value = model.PowerOutputMeterValue;
        TransmitPoMeter.SetPowerValue = model.RfPowerWatts;
    }

    internal void UpdateTransmitSwr(MainViewModel model)
    {
        var swr = model.SwrMeterValue;
        if (swr is double swrValue)
        {
            TransmitSwrText.Text = model.SwrReading;
            if (swrValue > MainViewModel.SwrCriticalThreshold || model.IsSwrProgramAlarm)
            {
                TransmitSwrText.Foreground = new SolidColorBrush(Color.Parse("#E53935"));
                TransmitSwrStateText.Text = "HIGH SWR";
                TransmitSwrStateText.Foreground = new SolidColorBrush(Color.Parse("#E53935"));
            }
            else if (swrValue > MainViewModel.SwrWarningThreshold)
            {
                TransmitSwrText.Foreground = new SolidColorBrush(Color.Parse("#D59A42"));
                TransmitSwrStateText.Text = "WARNING";
                TransmitSwrStateText.Foreground = new SolidColorBrush(Color.Parse("#D59A42"));
            }
            else
            {
                TransmitSwrText.Foreground = new SolidColorBrush(Color.Parse("#78B855"));
                TransmitSwrStateText.Text = "NORMAL";
                TransmitSwrStateText.Foreground = new SolidColorBrush(Color.Parse("#78B855"));
            }
            if (!model.ShowSwrOsdAlert && (swrValue > MainViewModel.SwrWarningThreshold || model.IsSwrProgramAlarm))
                TransmitSwrStateText.Text = "—";
        }
        else
        {
            TransmitSwrText.Text = "—";
            TransmitSwrText.Foreground = new SolidColorBrush(Color.Parse("#A1B2C5"));
            TransmitSwrStateText.Text = "—";
            TransmitSwrStateText.Foreground = new SolidColorBrush(Color.Parse("#A1B2C5"));
        }
        TransmitSwrMeter.Value = swr;
        TransmitSwrMeter.IsSwrProgramAlarm = model.IsSwrProgramAlarm;
        var swrBorder = model.IsSwrProgramAlarm && model.ShowSwrOsdAlert && model.TransmitHiSwrBorderEnabled;
        OsdPanel.BorderBrush = new SolidColorBrush(Color.Parse(swrBorder ? "#E53935" : "#73879B"));
    }

    internal void UpdateTransmitAlc(MainViewModel model) => TransmitAlcMeter.Value = model.AlcMeterValue;

    internal void SetTransmitPeak(double? peak)
    {
        TransmitPeakText.Text = peak is double value ? $"PEAK {value:0} W" : "PEAK —";
        TransmitPoMeter.PeakValue = peak;
    }

    internal void SetTransmitTimerText(string text)
    {
        TransmitTimerText.Text = text;
    }

    internal void SetTransmitActive(bool active)
    {
        TxIndicator.IsVisible = active;
    }

    internal void SetTransmitOverride(string name, string value, string unit)
    {
        TransmitOverrideText.Text = string.IsNullOrWhiteSpace(unit)
            ? $"{name}: {value}"
            : $"{name}: {value} {unit}";
        TransmitOverrideText.IsVisible = true;
    }

    internal void ClearTransmitOverride()
    {
        TransmitOverrideText.IsVisible = false;
    }

    internal void HideTransmitFrame()
    {
        SetSectionVisible(TransmitContent, false);
        TransmitOverrideText.IsVisible = false;
        OsdPanel.BorderBrush = new SolidColorBrush(Color.Parse("#73879B"));
    }

    internal void SetFunctionName(string functionName)
    {
        FunctionName.Text = functionName;
        if (!_isTuningLocked)
            TuningFunctionName.Text = functionName;
    }

    internal void UpdateTuningSMeter(MainViewModel model)
    {
        var (raw, reading) = model.TransmitVfo switch
        {
            0 => (model.SMeterRaw, model.SMeterReading),
            1 => (model.SubSMeterRaw, model.SubSMeterReading),
            _ => (0, "--")
        };
        var valid = model.IsConnected && !model.IsTransmitting && reading != "--";
        TuningSMeterText.Text = valid ? MainViewModel.FormatSMeterValue(raw) : "—";
        TuningSMeterBar.Value = valid ? raw : null;
    }

    private void SetTuningContent(EncoderOsdContent content)
    {
        SetSectionVisible(StandardContent, false);
        SetSectionVisible(TuningContent, true);
        _isTuningLocked = content.IsTuningLocked;
        TuningFunctionName.FontSize = _isTuningLocked ? 14 : 22;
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
        FitTuningModeText();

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

    private void FitTuningModeText()
    {
        var modeColumnWidth = TuningHeader.ColumnDefinitions[4].ActualWidth;
        var availableTextWidth = modeColumnWidth
            - TuningMode.Padding.Left - TuningMode.Padding.Right
            - TuningMode.BorderThickness.Left - TuningMode.BorderThickness.Right
            - TuningModeTextSafetyMargin;
        if (availableTextWidth <= 0)
            return;

        TuningModeText.FontSize = TuningModeFontSize;
        TuningModeText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        while (TuningModeText.DesiredSize.Width > availableTextWidth
            && TuningModeText.FontSize > MinimumTuningModeFontSize)
        {
            TuningModeText.FontSize = Math.Max(MinimumTuningModeFontSize, TuningModeText.FontSize - 0.5);
            TuningModeText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }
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
        var diagnosticsHeight = RfSpectrumBorder.IsVisible && _ssbDiagnosticsEnabled
            ? SsbDiagnosticsHeight + (_ssbDiagnosticFrozen ? 65 : 0) + (_ssbDiagnosticLegend ? 30 : 0) : 0;
        SsbDiagnostics.IsVisible = diagnosticsHeight > 0;
        TuningContent.RowDefinitions[2].Height = new GridLength(diagnosticsHeight);
        var rowHeight = new GridLength(rfHeight);
        if (TuningContent.RowDefinitions[1].Height != rowHeight)
            TuningContent.RowDefinitions[1].Height = rowHeight;
        if (!TuningContent.IsVisible)
            return;

        var height = TuningFrameHeight + rfHeight + diagnosticsHeight;
        if (Width == _tuningFrameWidth && Height == height)
            return;
        if (Width != _tuningFrameWidth)
            Width = _tuningFrameWidth;
        if (Height != height)
            Height = height;
        PositionOnPrimaryScreen();
    }

    internal double RfWaterfallRenderMilliseconds => RfSpectrum.LastRenderMilliseconds;

    internal void UpdateRfSpectrum(IReadOnlyList<FtxSpectrumFrame> history, IReadOnlyList<OsdWaterfallLine> lines,
        long viewportCenterHz, int viewportWidthHz, bool absoluteScale, SdrWaterfallLevels levels)
    {
        RfSpectrum.UpdateWaterfall(history, lines, viewportCenterHz, viewportWidthHz, absoluteScale, levels);
    }

    internal void UpdateRfSpectrumWaiting(long viewportCenterHz, int viewportWidthHz) =>
        RfSpectrum.UpdateWaitingForData(viewportCenterHz, viewportWidthHz);

    internal void SetRfSsbDetections(IReadOnlyList<SsbDetection> detections, double carrierOffsetHz = 0,
        bool shadowsEnabled = true, AudioMarkers audio = default) =>
        RfSpectrum.SetSsbDetections(detections, carrierOffsetHz, shadowsEnabled, audio);

    internal void SetSsbDiagnosticsEnabled(bool enabled)
    {
        if (_ssbDiagnosticsEnabled == enabled)
            return;
        _ssbDiagnosticsEnabled = enabled;
        UpdateTuningGeometry();
    }

    internal void UpdateSsbDiagnostics(SsbDiagnosticProfile? profile, long centerHz, int widthHz) =>
        SsbDiagnostics.Update(RfSpectrum.HasRenderedViewport(centerHz, widthHz) ? profile : null, centerHz, widthHz);

    internal void SetSsbDiagnosticLayers(SsbDiagnosticLayers layers)
    {
        SsbDiagnostics.SetLayers(layers);
        UpdateDiagnosticInteractivity();
        _ssbDiagnosticLegend = layers.Legend;
        UpdateTuningGeometry();
    }

    internal bool FreezeSsbDiagnostics()
    {
        if (!SsbDiagnostics.Freeze())
            return false;
        _ssbDiagnosticFrozen = true;
        UpdateTuningGeometry();
        return true;
    }

    internal void ResumeSsbDiagnostics()
    {
        SsbDiagnostics.Resume();
        _ssbDiagnosticFrozen = false;
        UpdateTuningGeometry();
    }

    internal SsbDiagnosticSnapshot? GetSsbDiagnosticSnapshot() => SsbDiagnostics.ExportSnapshot;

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

    internal bool IsAudioSpectrumVisible => IsVisible && TuningContent.IsVisible && Spectrum.IsEffectivelyVisible;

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

    internal static string GetModeLabel(char modeCode) =>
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
            'H' => "C4FM-DN",
            'I' => "C4FM-VW",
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
        var position = _positionAnchor?.IsVisible == true
            ? CalculateAbovePosition(screen.WorkingArea, screen.Scaling, _positionAnchor.Position,
                _positionAnchor.Width, Width, Height, AdjacentOsdGap)
            : CalculateTuningGroupPosition(screen.WorkingArea, screen.Scaling,
                Width, Height, _adjacentWindowWidth, AdjacentOsdGap);
        if (IsVisible && TuningContent.IsVisible && _positionAnchor is null)
            position = new PixelPoint(Position.X, position.Y);
        if (Position == position)
            return;
        Position = position;
        GeometryChanged?.Invoke();
        Trace.WriteLine(
            $"OSD position updated: X={Position.X}; Y={Position.Y}; width={Width}; height={Height}; clientSize={ClientSize}", "Debug");
    }

    internal void SetPositionAnchor(EncoderOsdWindow? anchor)
    {
        _positionAnchor = anchor;
        if (IsVisible)
            PositionOnPrimaryScreen();
    }

    internal bool SetCompositionX(int x)
    {
        if (Position.X == x)
            return false;
        Position = new PixelPoint(x, Position.Y);
        GeometryChanged?.Invoke();
        return true;
    }

    internal static PixelPoint CalculateAbovePosition(PixelRect workingArea, double scale,
        PixelPoint anchor, double anchorWidth, double width, double height, double gapDip)
    {
        var pixelWidth = (int)Math.Ceiling(width * scale);
        var x = anchor.X + (int)Math.Round((anchorWidth - width) * scale / 2);
        var y = anchor.Y - (int)Math.Round((height + gapDip) * scale);
        return new PixelPoint(
            Math.Clamp(x, workingArea.X, Math.Max(workingArea.X, workingArea.Right - pixelWidth)),
            Math.Max(workingArea.Y, y));
    }

    internal static PixelPoint CalculatePosition(PixelRect workingArea, double scale, double width, double height) =>
        new(workingArea.X + (int)Math.Round((workingArea.Width - width * scale) / 2),
            workingArea.Bottom - (int)Math.Round((height + 12) * scale));

    internal static int CalculateCompositionX(PixelRect screenBounds, int tuningWidth, int leftWidth, int rightWidth) =>
        screenBounds.X + (int)Math.Round((screenBounds.Width - (double)leftWidth - tuningWidth - rightWidth) / 2)
        + leftWidth;

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint point);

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
