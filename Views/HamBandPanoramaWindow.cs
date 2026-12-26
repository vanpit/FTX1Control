using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Input;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed class HamBandPanoramaWindow : Window
{
    private readonly HamBandPanoramaControl _panorama = new();
    private readonly HamBandPanoramaMarkerControl _markerLayer;
    private PanoramaMouseHook? _mouseHook;
    private bool _rx2Enabled;
    private bool _markerCursor;
    private double _screenScaling = 1;
    private Window? _trackedTuning;
    private Screens? _trackedScreens;
    private Screen? _cachedScreen;
    private PixelPoint _cachedTuningPosition;
    private double _cachedTuningScaling;
    private bool _screenDirty = true;
    internal double LastRenderMilliseconds => _panorama.LastRenderMilliseconds;
    internal PixelRect PixelBounds => new(Position,
        new PixelSize((int)Math.Ceiling(Width * _screenScaling),
            (int)Math.Ceiling(Height * _screenScaling)));
    internal event Action<long>? Rx2TuneRequested;
    internal event Action? Rx2StopRequested;
    internal event Action<long, SsbMode>? SsbTuneRequested;

    internal HamBandPanoramaWindow()
    {
        _markerLayer = new HamBandPanoramaMarkerControl(_panorama);
        _panorama.AttachMarkerLayer(_markerLayer);
        Win32Properties.AddWindowStylesCallback(this,
            (style, exStyle) => (style, (uint)GetPanoramaExtendedStyle(exStyle, _markerCursor)));
        Win32Properties.AddWndProcHookCallback(this, OnWindowMessage);
        CanResize = false;
        WindowDecorations = Avalonia.Controls.WindowDecorations.None;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        IsHitTestVisible = false;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        WindowStartupLocation = WindowStartupLocation.Manual;
        _panorama.Rx2TuneRequested += frequency => Rx2TuneRequested?.Invoke(frequency);
        _panorama.Rx2StopRequested += () => Rx2StopRequested?.Invoke();
        _panorama.SsbTuneRequested += (frequency, mode) => SsbTuneRequested?.Invoke(frequency, mode);
        _panorama.InteractionChanged += RefreshMouseHook;
        ScalingChanged += (_, _) => _panorama.InvalidateMarkerLayer();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
                RefreshMouseHook();
        };
        Closed += (_, _) =>
        {
            RemoveMouseHook();
            UntrackScreen();
        };
        Height = 172;
        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F2161D25")),
            BorderBrush = new SolidColorBrush(Color.Parse("#73879B")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12, 8),
            Child = new Grid
            {
                Children =
                {
                    _panorama,
                    _markerLayer
                }
            }
        };
    }

    internal void Update(EncoderOsdWindow tuning, long? frequency, PanoramaSpectrumFrame? frame,
        IReadOnlyList<OsdWaterfallLine> history, SdrWaterfallLevels levels,
        bool rx2Enabled = false, SdrConnectRx2Snapshot rx2 = default)
    {
        var oldBounds = PixelBounds;
        var oldScaling = _screenScaling;
        var oldRx2Enabled = _rx2Enabled;
        var screen = GetTuningScreen(tuning);
        _screenScaling = screen.Scaling;
        var width = screen.WorkingArea.Width / (2d * screen.Scaling);
        if (Width != width)
            Width = width;
        var position = new PixelPoint(screen.WorkingArea.X + (int)Math.Round(screen.WorkingArea.Width / 4d),
            screen.WorkingArea.Y + (int)Math.Round(12 * screen.Scaling));
        if (Position != position)
            Position = position;
        _rx2Enabled = rx2Enabled;
        _panorama.Update(frequency, frame, history, levels, rx2Enabled, rx2);
        if (!IsVisible)
            Show();
        if (oldBounds != PixelBounds || oldScaling != _screenScaling || oldRx2Enabled != rx2Enabled)
            RefreshMouseHook();
    }

    private Screen GetTuningScreen(Window tuning)
    {
        if (!ReferenceEquals(_trackedTuning, tuning))
        {
            UntrackScreen();
            _trackedTuning = tuning;
            _trackedScreens = tuning.Screens;
            _trackedScreens.Changed += OnScreenChanged;
            tuning.ScalingChanged += OnScreenChanged;
            _screenDirty = true;
        }
        if (_screenDirty || _cachedTuningPosition != tuning.Position
            || _cachedTuningScaling != tuning.RenderScaling)
        {
            _cachedScreen = tuning.Screens.ScreenFromPoint(tuning.Position)
                ?? tuning.Screens.ScreenFromWindow(tuning)
                ?? tuning.Screens.Primary
                ?? throw new InvalidOperationException("No screen is available for the panorama OSD.");
            _cachedTuningPosition = tuning.Position;
            _cachedTuningScaling = tuning.RenderScaling;
            _screenDirty = false;
        }
        return _cachedScreen!;
    }

    private void OnScreenChanged(object? sender, EventArgs e) => _screenDirty = true;

    private void UntrackScreen()
    {
        if (_trackedScreens is not null)
            _trackedScreens.Changed -= OnScreenChanged;
        if (_trackedTuning is not null)
            _trackedTuning.ScalingChanged -= OnScreenChanged;
        _trackedScreens = null;
        _trackedTuning = null;
        _cachedScreen = null;
    }

    internal void SetSsbDetections(IReadOnlyList<SsbDetection> detections, double carrierOffsetHz = 0)
    {
        if (_panorama.SetSsbDetections(detections, carrierOffsetHz))
            RefreshMouseHook();
    }

    internal void SetSsbActiveFrequency(long? frequency) => _panorama.SetSsbActiveFrequency(frequency);

    internal static long GetPanoramaExtendedStyle(long style, bool markerCursor)
    {
        var result = EncoderOsdWindow.GetOsdExtendedStyle(style);
        return markerCursor ? result & ~EncoderOsdWindow.WsExTransparentStyle : result;
    }

    private void RefreshMouseHook()
    {
        if (!IsVisible)
        {
            _panorama.ClearHover();
            SetMarkerCursor(false);
            RemoveMouseHook();
            return;
        }
        var snapshot = _panorama.GetMouseSnapshot(PixelBounds, _screenScaling);
        if (_mouseHook is null && (_rx2Enabled || snapshot.Markers.Length > 0))
            _mouseHook = new PanoramaMouseHook(snapshot, OnMouseMove, OnMouseClick);
        else
            _mouseHook?.Update(snapshot);
    }

    internal double LastMouseDispatchMilliseconds { get; private set; }

    private void OnMouseMove(PanoramaMouseMove move)
    {
        LastMouseDispatchMilliseconds = Stopwatch.GetElapsedTime(move.Timestamp).TotalMilliseconds;
        SdrTimingDiagnostics.MouseUiDispatched(LastMouseDispatchMilliseconds);
        if (!IsVisible)
            return;
        if (move.Inside)
        {
            _panorama.UpdateTooltip(move.Point);
            SetMarkerCursor(move.MarkerCursor && _panorama.HitTestSsb(move.Point) is not null);
        }
        else
        {
            _panorama.ClearHover();
            SetMarkerCursor(false);
        }
    }

    private void OnMouseClick(PanoramaMouseAction action, long frequency, SsbMode mode)
    {
        if (!IsVisible)
            return;
        switch (action)
        {
            case PanoramaMouseAction.TuneRx2 when _rx2Enabled:
                Rx2TuneRequested?.Invoke(frequency);
                break;
            case PanoramaMouseAction.StopRx2 when _rx2Enabled:
                Rx2StopRequested?.Invoke();
                break;
            case PanoramaMouseAction.TuneSsb:
                SsbTuneRequested?.Invoke(frequency, mode);
                break;
        }
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message == WmSetCursor && _markerCursor)
        {
            var hand = LoadCursor(IntPtr.Zero, new IntPtr(IdcHand));
            if (hand == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to load the marker hand cursor.");
            SetCursor(hand);
            handled = true;
            return new IntPtr(1);
        }
        return IntPtr.Zero;
    }

    private void SetMarkerCursor(bool enabled)
    {
        if (_markerCursor == enabled)
            return;
        var handle = TryGetPlatformHandle();
        if (handle is null || handle.HandleDescriptor != "HWND")
        {
            _markerCursor = false;
            return;
        }
        Marshal.SetLastPInvokeError(0);
        var current = GetWindowLongPtr(handle.Handle, GwlExStyle);
        if (current == IntPtr.Zero && Marshal.GetLastPInvokeError() != 0)
            throw new Win32Exception(Marshal.GetLastPInvokeError());
        var updated = GetPanoramaExtendedStyle(current.ToInt64(), enabled);
        if (updated != current.ToInt64())
        {
            Marshal.SetLastPInvokeError(0);
            if (SetWindowLongPtr(handle.Handle, GwlExStyle, new IntPtr(updated)) == IntPtr.Zero
                && Marshal.GetLastPInvokeError() != 0)
                throw new Win32Exception(Marshal.GetLastPInvokeError());
        }
        _markerCursor = enabled;
        if (enabled)
        {
            var hand = LoadCursor(IntPtr.Zero, new IntPtr(IdcHand));
            if (hand == IntPtr.Zero)
                throw new Win32Exception(Marshal.GetLastWin32Error(), "Unable to load the marker hand cursor.");
            SetCursor(hand);
        }
    }

    private void RemoveMouseHook()
    {
        _mouseHook?.Dispose();
        _mouseHook = null;
    }

    private const int GwlExStyle = -20;
    private const int IdcHand = 32649;
    private const uint WmSetCursor = 0x0020;
    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr LoadCursor(IntPtr instance, IntPtr cursorName);
    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr cursor);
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

    protected override void OnClosed(EventArgs e)
    {
        _panorama.ReleaseBitmap();
        base.OnClosed(e);
    }
}

internal sealed class HamBandPanoramaControl : Control
{
    private const double SpectrumTop = 23;
    private long? _frequency;
    private PanoramaSpectrumFrame? _frame;
    private IReadOnlyList<OsdWaterfallLine> _history = [];
    private SdrWaterfallLevels? _levels;
    private SdrWaterfallLevels.RenderSnapshot? _updatedLevels;
    private WriteableBitmap? _bitmap;
    private WaterfallRenderer? _renderer;
    private WaterfallRenderRequest? _lastRequest;
    private StreamGeometry? _spectrumGeometry;
    private PanoramaRange? _bitmapRange;
    private long _rasterVersion;
    private HamBandPanoramaMarkerControl? _markerLayer;
    internal double LastRenderMilliseconds { get; private set; }
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.Parse("#C5D0DC"));
    private static readonly IBrush OutOfHamBandTextBrush = new SolidColorBrush(Color.Parse("#FFA500"));
    private static readonly Pen SpectrumPen = new(new SolidColorBrush(Color.Parse("#8ECFF5")), 1);
    private static readonly Pen CursorPen = new(new SolidColorBrush(Color.Parse("#FFDB60")), 1.5);
    private static readonly Pen HamBandBoundaryPen = new(new SolidColorBrush(Color.Parse("#80B5C9D8")), 1);
    private static readonly Pen Rx2Pen = new(new SolidColorBrush(Color.Parse("#35E4D1")), 2);
    private static readonly IBrush Rx2FilterBrush = new SolidColorBrush(Color.Parse("#5035E4D1"));
    private static readonly IBrush Rx2BadgeBrush = new SolidColorBrush(Color.Parse("#D9162930"));
    private static readonly IBrush Rx2CloseBrush = new SolidColorBrush(Color.Parse("#D930565A"));
    private static readonly IBrush Rx2CloseTextBrush = new SolidColorBrush(Color.Parse("#A8FFF3"));
    private bool _rx2Enabled;
    private SdrConnectRx2Snapshot _rx2;
    private bool _tooltipOpen;
    private readonly PanoramaSsbMarkers _markerLayout = new();
    private IReadOnlyList<SsbDetection> _detections = [];
    private readonly List<(long Frequency, SsbMode Mode)> _visibleDetectionKeys = [];
    private PanoramaRange? _visibleDetectionRange;
    private bool _visibleDetectionKeysInitialized;
    private double _ssbCarrierOffsetHz;
    private long? _ssbActiveFrequency;
    private PanoramaSsbMarker[] _markers = [];
    private FormattedText?[] _markerTexts = [];
    private (long, SsbMode)? _hoveredMarker;
    private int _hoveredOrdinal;
    private double? _tooltipBeforeRasterHz;
    private SsbCarrierSource _tooltipCarrierSource;
    private bool _markersDirty = true;
    private double _markerWidth;
    private PanoramaRange? _markerRange;
    private static readonly IBrush MarkerBrush = new SolidColorBrush(Color.Parse("#F5A442"));
    private static readonly IBrush HighlightedMarkerBrush = new SolidColorBrush(Color.Parse("#90EE90"));
    private static readonly IBrush MarkerBackground = new SolidColorBrush(Color.Parse("#DC151C24"));
    private static readonly Pen MarkerLine = new(MarkerBrush, 1, dashStyle: DashStyle.Dash);
    private static readonly Pen HighlightedMarkerLine = new(HighlightedMarkerBrush, 1.3, dashStyle: DashStyle.Dash);
    private static readonly Pen MarkerBorder = new(MarkerBrush, 1);
    private static readonly Pen HighlightedMarkerBorder = new(HighlightedMarkerBrush, 1.5);
    private static readonly StreamGeometry MarkerTriangle = CreateMarkerTriangle();

    internal event Action<long>? Rx2TuneRequested;
    internal event Action? Rx2StopRequested;
    internal event Action<long, SsbMode>? SsbTuneRequested;
    internal event Action? InteractionChanged;
    internal GamingPlotStyle? PlotStyle { get; init; }
    internal PanoramaRange? DisplayRange =>
        PlotStyle?.Local == true && _frame is not null && _bitmapRange is { } rendered
            && PlotStyle.Range is { } target && CanFollow(rendered, target)
            ? rendered : PlotStyle?.Range;

    private bool CanFollow(PanoramaRange previous, PanoramaRange next) =>
        PlotStyle?.Local == true && previous.Band == next.Band
        && previous.EndHz - previous.StartHz == next.EndHz - next.StartHz
        && previous.StartHz < next.EndHz && next.StartHz < previous.EndHz;

    private PanoramaRange? VisibleRange(long frequency, double low, double high) =>
        PlotStyle is null ? HamBandPanorama.GetRange(frequency, low, high) : DisplayRange;

    internal void ChangeRange(PanoramaRange? range)
    {
        if (PlotStyle is null || PlotStyle.Range == range) return;
        PlotStyle.Range = range;
        _markersDirty = true;
        InvalidateVisual();
        InvalidateMarkerLayer();
    }

    internal bool HasSsbMarkers
    {
        get { EnsureMarkers(); return _markers.Length > 0; }
    }

    internal void AttachMarkerLayer(HamBandPanoramaMarkerControl markerLayer) =>
        _markerLayer = markerLayer;

    internal void ReleaseBitmap()
    {
        _renderer?.Dispose();
        _renderer = null;
        _lastRequest = null;
        _bitmap?.Dispose();
        _bitmap = null;
        _bitmapRange = null;
        _spectrumGeometry = null;
    }

    internal void Update(long? frequency, PanoramaSpectrumFrame? frame,
        IReadOnlyList<OsdWaterfallLine> history, SdrWaterfallLevels levels,
        bool rx2Enabled, SdrConnectRx2Snapshot rx2)
    {
        var snapshot = levels.CaptureRenderSnapshot();
        if (_frequency == frequency && _frame == frame && ReferenceEquals(_history, history)
            && ReferenceEquals(_levels, levels) && _updatedLevels == snapshot
            && _rx2Enabled == rx2Enabled && _rx2 == rx2)
            return;
        var oldRange = _frequency is long oldFrequency && _frame is { } oldFrame
            ? VisibleRange(oldFrequency, oldFrame.LowerEdgeHz, oldFrame.UpperEdgeHz) : null;
        var interactionChanged = _rx2Enabled != rx2Enabled || _rx2 != rx2;
        _updatedLevels = snapshot;
        _frequency = frequency;
        _frame = frame;
        if (frame is null)
            SetSsbDetections([]);
        _history = history;
        _levels = levels;
        _rx2Enabled = rx2Enabled;
        _rx2 = rx2;
        if (_detections.Count == 0 && !_rx2Enabled)
            ClearHover();
        OsdPerformanceDiagnostics.Count(OsdStream.Panorama, OsdEvent.Invalidate);
        InvalidateVisual();
        var newRange = _frequency is long newFrequency && _frame is { } newFrame
            ? VisibleRange(newFrequency, newFrame.LowerEdgeHz, newFrame.UpperEdgeHz) : null;
        if (oldRange != newRange)
        {
            _markersDirty = true;
            InvalidateMarkerLayer();
        }
        if (interactionChanged || oldRange != newRange)
            InteractionChanged?.Invoke();
    }

    internal void InvalidateMarkerLayer()
    {
        if (_markerLayer is null)
            return;
        OsdPerformanceDiagnostics.Count(OsdStream.PanoramaMarkers, OsdEvent.Invalidate);
        _markerLayer.InvalidateVisual();
    }

    internal bool SetSsbDetections(IReadOnlyList<SsbDetection> detections, double carrierOffsetHz = 0)
    {
        var range = _frequency is long frequency && _frame is { } frame
            ? VisibleRange(frequency, frame.LowerEdgeHz, frame.UpperEdgeHz) : null;
        if (!_visibleDetectionKeysInitialized || _visibleDetectionRange != range)
            RememberVisibleDetections(_detections, range);
        var unchanged = SameVisibleDetections(detections, range);
        _detections = detections;
        _ssbCarrierOffsetHz = carrierOffsetHz;
        if (unchanged)
        {
            RefreshSsbTooltip();
            return false;
        }
        RememberVisibleDetections(detections, range);
        _markersDirty = true;
        if (detections.Count == 0)
            ClearHover();
        else
            RefreshSsbTooltip();
        InvalidateMarkerLayer();
        return true;
    }

    private void RememberVisibleDetections(IReadOnlyList<SsbDetection> detections, PanoramaRange? range)
    {
        _visibleDetectionKeys.Clear();
        if (range is { } visible)
            foreach (var detection in detections)
                if (detection.FrequencyHz >= visible.StartHz && detection.FrequencyHz <= visible.EndHz)
                    _visibleDetectionKeys.Add((detection.FrequencyHz, detection.Mode));
        _visibleDetectionRange = range;
        _visibleDetectionKeysInitialized = true;
    }

    private bool SameVisibleDetections(IReadOnlyList<SsbDetection> detections, PanoramaRange? range)
    {
        if (range is not { } visible)
            return _visibleDetectionKeys.Count == 0;
        var index = 0;
        foreach (var detection in detections)
        {
            if (detection.FrequencyHz < visible.StartHz || detection.FrequencyHz > visible.EndHz)
                continue;
            if (index >= _visibleDetectionKeys.Count
                || _visibleDetectionKeys[index] != (detection.FrequencyHz, detection.Mode))
            {
                if (PlotStyle != null && !_visibleDetectionKeys.Contains((detection.FrequencyHz,detection.Mode)))
                    return false;
                return SameReorderedDetections(detections, visible);
            }
            index++;
        }
        return index == _visibleDetectionKeys.Count;
    }

    private bool SameReorderedDetections(IReadOnlyList<SsbDetection> detections, PanoramaRange range)
    {
        var modesByFrequency = new Dictionary<long, List<SsbMode>>();
        foreach (var (frequency, mode) in _visibleDetectionKeys)
        {
            if (!modesByFrequency.TryGetValue(frequency, out var modes))
                modesByFrequency.Add(frequency, modes = []);
            modes.Add(mode);
        }
        var indices = new Dictionary<long, int>();
        var count = 0;
        foreach (var detection in detections)
        {
            if (detection.FrequencyHz < range.StartHz || detection.FrequencyHz > range.EndHz)
                continue;
            if (!modesByFrequency.TryGetValue(detection.FrequencyHz, out var modes))
                return false;
            indices.TryGetValue(detection.FrequencyHz, out var index);
            if (index >= modes.Count || modes[index] != detection.Mode)
                return false;
            indices[detection.FrequencyHz] = index + 1;
            count++;
        }
        if (count != _visibleDetectionKeys.Count)
            return false;
        RememberVisibleDetections(detections, range);
        return true;
    }

    internal void SetSsbActiveFrequency(long? frequency)
    {
        if (_ssbActiveFrequency == frequency)
            return;
        var previous = _ssbActiveFrequency;
        _ssbActiveFrequency = frequency;
        var range = _frequency is long center && _frame is { } frame
            ? VisibleRange(center, frame.LowerEdgeHz, frame.UpperEdgeHz) : null;
        var affectsVisibleMarker = false;
        if (range is { } visible)
            foreach (var detection in _detections)
                if (detection.FrequencyHz >= visible.StartHz && detection.FrequencyHz <= visible.EndHz
                    && (detection.FrequencyHz == previous || detection.FrequencyHz == frequency))
                {
                    affectsVisibleMarker = true;
                    break;
                }
        if (!affectsVisibleMarker)
            return;
        _markersDirty = true;
        InvalidateMarkerLayer();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        if (_rx2Enabled && _rx2.Active && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed
            && IsInsideRx2CloseButton(e.GetPosition(this), Bounds.Width))
        {
            Rx2StopRequested?.Invoke();
            e.Handled = true;
            return;
        }
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed && TryHandleSsbTune(e.GetPosition(this)))
        {
            e.Handled = true;
            return;
        }
        if (_rx2Enabled && e.GetCurrentPoint(this).Properties.IsRightButtonPressed
            && TryMapClickToFrequency(e.GetPosition(this), Bounds.Width, Bounds.Height,
                _frame, _frequency, out var frequency, DisplayRange))
        {
            Rx2TuneRequested?.Invoke(frequency);
            e.Handled = true;
            return;
        }
        base.OnPointerPressed(e);
    }

    internal static bool TryMapClickToFrequency(Point position, double width, double height,
        PanoramaSpectrumFrame? frame, long? centerFrequencyHz, out long frequencyHz, PanoramaRange? viewport = null)
    {
        frequencyHz = 0;
        if (frame is not { } currentFrame || centerFrequencyHz is not long center
            || width <= 0 || position.X < 0 || position.X > width
            || position.Y < SpectrumTop || position.Y > height - 15)
            return false;
        var range = viewport ?? HamBandPanorama.GetRange(center, currentFrame.LowerEdgeHz, currentFrame.UpperEdgeHz);
        if (range is not { } visibleRange)
            return false;
        frequencyHz = (long)Math.Round(visibleRange.StartHz
            + position.X / width * (visibleRange.EndHz - visibleRange.StartHz));
        return frequencyHz > 0;
    }

    internal static bool IsInsideRx2CloseButton(Point position, double width) =>
        position.X >= width - 68 && position.X <= width - 8 && position.Y >= 0 && position.Y <= 22;

    internal bool TryHandleRx2Tune(Point position)
    {
        if (!_rx2Enabled || !TryMapClickToFrequency(position, Bounds.Width, Bounds.Height,
            _frame, _frequency, out var frequency))
            return false;
        Rx2TuneRequested?.Invoke(frequency);
        return true;
    }

    internal bool CanHandleRx2Tune(Point position) => _rx2Enabled
        && TryMapClickToFrequency(position, Bounds.Width, Bounds.Height, _frame, _frequency, out _);

    internal bool TryHandleRx2Stop(Point position)
    {
        if (!CanHandleRx2Stop(position))
            return false;
        Rx2StopRequested?.Invoke();
        return true;
    }

    internal bool CanHandleRx2Stop(Point position) => _rx2Enabled && _rx2.Active
        && IsInsideRx2CloseButton(position, Bounds.Width);

    private void EnsureMarkers()
    {
        var range = _frequency is long frequency && _frame is { } frame
            ? VisibleRange(frequency, frame.LowerEdgeHz, frame.UpperEdgeHz) : null;
        if (!_markersDirty && _markerWidth == Bounds.Width && _markerRange == range)
            return;
        _markerWidth = Bounds.Width;
        _markerRange = range;
        _markers = range is { } visible
            ? _markerLayout.Layout(_detections, visible, Bounds.Width, SpectrumTop, _ssbActiveFrequency, _hoveredMarker)
            : [];
        _markerTexts = new FormattedText?[_markers.Length];
        for (var i = 0; i < _markers.Length; i++)
        {
            var marker = _markers[i];
            if (marker.Label is null)
                continue;
            var highlighted = marker.Active || _hoveredMarker == (marker.Detection.FrequencyHz, marker.Detection.Mode);
            _markerTexts[i] = new FormattedText(PanoramaSsbMarkers.Label(marker.Detection.FrequencyHz),
                CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                new Typeface(FontFamily.Default, weight: marker.Active ? FontWeight.Bold : FontWeight.Normal),
                11, highlighted ? HighlightedMarkerBrush : PlotStyle?.Marker ?? MarkerBrush);
        }
        _markersDirty = false;
        InteractionChanged?.Invoke();
    }

    internal PanoramaMouseSnapshot GetMouseSnapshot(PixelRect bounds, double scaling)
    {
        EnsureMarkers();
        return new PanoramaMouseSnapshot(bounds, scaling, Bounds.Width, Bounds.Height,
            _markers, _markerRange, _rx2Enabled, _rx2);
    }

    internal PanoramaSsbMarker? HitTestSsb(Point point)
    {
        EnsureMarkers();
        if (PanoramaSsbMarkers.HitTest(_markers, point, SpectrumTop,
            SpectrumTop + (Bounds.Height - 43) * 0.45) is not { } marker)
            return null;
        var current = FindDetection(marker.Detection.FrequencyHz, marker.Detection.Mode, marker.SourceOrdinal);
        return current is null ? marker : marker with { Detection = current };
    }

    private SsbDetection? FindDetection(long frequency, SsbMode mode, int ordinal)
    {
        foreach (var detection in _detections)
            if (detection.FrequencyHz == frequency && detection.Mode == mode && ordinal-- == 0)
                return detection;
        return null;
    }

    internal bool TryHandleSsbTune(Point point)
    {
        if (HitTestSsb(point) is not { } marker)
            return false;
        SsbTuneRequested?.Invoke(marker.Detection.FrequencyHz, marker.Detection.Mode);
        return true;
    }

    internal void ClearHover()
    {
        if (_hoveredMarker is not null)
        {
            _hoveredMarker = null;
            _markersDirty = true;
            InvalidateMarkerLayer();
        }
        SetTooltipOpen(false);
    }

    internal void UpdateTooltip(Point position)
    {
        if (HitTestSsb(position) is { } marker)
        {
            var key = (marker.Detection.FrequencyHz, marker.Detection.Mode);
            if (_hoveredMarker != key)
            {
                _hoveredMarker = key;
                _markersDirty = true;
                InvalidateMarkerLayer();
            }
            _hoveredOrdinal = marker.SourceOrdinal;
            SetSsbTooltip(marker.Detection);
            SetTooltipOpen(true);
            return;
        }
        if (_hoveredMarker is not null)
        {
            _hoveredMarker = null;
            _markersDirty = true;
            InvalidateMarkerLayer();
        }
        if (!_rx2Enabled || !_rx2.Active || _frame is not { } currentFrame
            || _frequency is not long center || Bounds.Width <= 0)
        {
            SetTooltipOpen(false);
            return;
        }
        var range = VisibleRange(center, currentFrame.LowerEdgeHz, currentFrame.UpperEdgeHz);
        var markerX = range is { } visible
            ? (double)(_rx2.FrequencyHz - visible.StartHz) / (visible.EndHz - visible.StartHz) * Bounds.Width
            : double.NaN;
        var overMarker = double.IsFinite(markerX) && Math.Abs(position.X - markerX) <= 8
            && position.Y >= SpectrumTop && position.Y <= Bounds.Height - 15;
        if (overMarker)
            SetTooltipText($"{_rx2.FrequencyHz.ToString("N0", CultureInfo.InvariantCulture)} Hz • "
                + $"{ModeLabel(_rx2.Mode)} • {MuteReasonLabel(_rx2.MuteReason)}");
        SetTooltipOpen(overMarker);
    }

    private void RefreshSsbTooltip()
    {
        if (!_tooltipOpen || _hoveredMarker is not { } key)
            return;
        var detection = FindDetection(key.Item1, key.Item2, _hoveredOrdinal);
        if (detection is null)
            ClearHover();
        else if (SsbMarkerFrequency.BeforeRaster(detection, _ssbCarrierOffsetHz) != _tooltipBeforeRasterHz
            || detection.CarrierSource != _tooltipCarrierSource)
            SetSsbTooltip(detection);
    }

    private void SetSsbTooltip(SsbDetection detection)
    {
        var raw = SsbMarkerFrequency.BeforeRaster(detection, _ssbCarrierOffsetHz);
        _tooltipBeforeRasterHz = raw;
        _tooltipCarrierSource = detection.CarrierSource;
        var source = SsbMarkerFrequency.UsesHarmonic(detection) ? "HCE"
            : LanguageService.IsEnglish ? "standard" : "standardowa";
        var detail = raw is { } rawHz
            ? $"\n{(LanguageService.IsEnglish ? "Before raster" : "Przed rastrem")}: {rawHz:F1} Hz ({source})"
                + $"\n{(LanguageService.IsEnglish ? "After raster" : "Po rastrze")}: {detection.FrequencyHz} Hz"
                + $"\nΔ: {SsbMarkerFrequency.Difference(detection, rawHz):+0.0;-0.0;0.0} Hz"
            : "";
        SetTooltipText($"{detection.FrequencyHz.ToString("N0", CultureInfo.InvariantCulture)} Hz • "
            + $"{detection.Mode.ToString().ToUpperInvariant()} • "
            + (LanguageService.IsEnglish ? "Click to tune" : "Kliknij, aby dostroić") + detail);
    }

    private void SetTooltipOpen(bool open)
    {
        if (_tooltipOpen == open)
            return;
        _tooltipOpen = open;
        if (PlotStyle?.TransparentHint == true) InvalidateVisual();
        if (PlotStyle != null) PlotStyle.Hint?.Invoke(open ? _tooltipText : null);
        else ToolTip.SetIsOpen(this, open);
    }

    private string? _tooltipText;
    private void SetTooltipText(string text)
    {
        if (_tooltipText == text)
            return;
        _tooltipText = text;
        if (PlotStyle == null) ToolTip.SetTip(this, text);
        else if (_tooltipOpen) PlotStyle.Hint?.Invoke(text);
    }

    public override void Render(DrawingContext context)
    {
        using var measurement = new SdrTimingDiagnostics.UiRenderScope("Panorama");
        using var osdMeasurement = new OsdPerformanceDiagnostics.RenderScope(OsdStream.Panorama);
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width < 2 || height < 80)
            return;
        var frequencyText = _frequency is long frequency
            ? (frequency / 1_000_000d).ToString("0.000000", CultureInfo.InvariantCulture) + " MHz"
            : "—";
        var outOfHamBand = _frequency is long currentFrequency
            && !IaruRegion1BandPlan.IsAmateurFrequency(currentFrequency);
        var range = _frequency is long hz && _frame is { } frame
            ? VisibleRange(hz, frame.LowerEdgeHz, frame.UpperEdgeHz)
            : null;
        var heading = outOfHamBand
            ? $"OUT OF HAM BAND   {frequencyText}"
            : range is { } r ? $"{r.Band}   {frequencyText}" : frequencyText;
        if (!_tooltipOpen || PlotStyle?.TransparentHint != true)
            DrawText(context, heading, 0, 0, outOfHamBand ? OutOfHamBandTextBrush : TextBrush);
        if (_rx2Enabled && _rx2.Active)
            DrawRx2CloseButton(context, width);
        if (_frame is not { } currentFrame || _levels is null)
        {
            DrawText(context, LanguageService.IsEnglish ? "No current SDR data" : "Brak aktualnych danych SDR", 0, 42);
            return;
        }
        if (range is not { } current)
        {
            DrawText(context,
                LanguageService.IsEnglish ? "HAM band is outside current SDR coverage" : "Pasmo HAM poza aktualnym zakresem SDR",
                0, 42);
            return;
        }

        var top = SpectrumTop;
        var spectrumHeight = (height - 43) * 0.45;
        var waterfallTop = top + spectrumHeight;
        var waterfallHeight = height - waterfallTop - 18;
        var pixels = Math.Max(1, (int)Math.Ceiling(width * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1)));
        // The carrier and filter follow tuning immediately while the raster catches up.
        var tuningRange = PlotStyle?.Range ?? current;
        QueueRaster(tuningRange, pixels, width, spectrumHeight, waterfallHeight);
        current = DisplayRange ?? current;
        if (_bitmap is not null && (_bitmapRange == current
            || OsdPresentationFreeze.IsFrozen(OsdFreezeMode.Panorama)))
        {
            context.DrawImage(_bitmap, new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height),
                new Rect(0, waterfallTop, width, waterfallHeight));
            if (_spectrumGeometry is not null)
            {
                using var transform = context.PushTransform(Matrix.CreateTranslation(0, top));
                context.DrawGeometry(null, PlotStyle?.Trace ?? SpectrumPen, _spectrumGeometry);
            }
        }
        foreach (var boundary in IaruRegion1BandPlan.GetVisibleAmateurBandBoundaries(current.StartHz, current.EndHz))
        {
            var x = (boundary - current.StartHz) / (current.EndHz - current.StartHz) * width;
            context.DrawLine(HamBandBoundaryPen, new Point(x, top), new Point(x, waterfallTop + waterfallHeight));
        }
        if (HamBandPanorama.CursorPosition(tuningRange, _frequency!.Value) is double cursor)
        {
            var x = cursor * width;
            var cursorTop = top;
            EnsureMarkers();
            foreach (var marker in _markers)
            {
                if (marker.Detection.FrequencyHz == _frequency && marker.Label is { } label)
                {
                    cursorTop = label.Y;
                    break;
                }
            }
            context.DrawLine(PlotStyle?.Carrier ?? CursorPen, new Point(x, cursorTop), new Point(x, waterfallTop + waterfallHeight));
        }
        DrawRx2Marker(context, current, width, top, waterfallTop + waterfallHeight);
        for (var i = 0; i <= 4; i++)
        {
            var text = ((current.StartHz + (current.EndHz - current.StartHz) * i / 4) / 1_000_000d)
                .ToString(current.EndHz - current.StartHz < 10_000 ? "0.000000" : "0.000", CultureInfo.InvariantCulture);
            if (PlotStyle?.Local == true)
                text = PlotStyle.Absolute
                    ? ((current.StartHz + (current.EndHz - current.StartHz) * i / 4) / 1e6).ToString("0.000000", CultureInfo.InvariantCulture)
                    : ((current.StartHz + (current.EndHz - current.StartHz) * i / 4 - _frequency!.Value) / 1000).ToString("+0.##;-0.##;0", CultureInfo.InvariantCulture);
            var formatted = Format(text);
            var x = Math.Clamp(width * i / 4 - formatted.Width / 2, 0, Math.Max(0, width - formatted.Width));
            context.DrawText(formatted, new Point(x, height - 15));
        }
    }

    internal void DrawSsbMarkers(DrawingContext context, double width, double top, double bottom)
    {
        EnsureMarkers();
        using var clip = context.PushClip(new Rect(0, top, width, bottom - top));
        for (var i = 0; i < _markers.Length; i++)
        {
            var marker = _markers[i];
            var highlighted = marker.Active || _hoveredMarker == (marker.Detection.FrequencyHz, marker.Detection.Mode);
            var brush = highlighted ? HighlightedMarkerBrush : PlotStyle?.Marker ?? MarkerBrush;
            context.DrawLine(highlighted ? HighlightedMarkerLine : PlotStyle?.MarkerPen ?? MarkerLine,
                new Point(marker.X, marker.Label?.Y ?? top), new Point(marker.X, bottom));
            var triangleTop = marker.Label?.Bottom ?? top;
            if (marker.Label is { } label)
            {
                context.DrawRectangle(MarkerBackground, highlighted ? HighlightedMarkerBorder : PlotStyle?.MarkerPen ?? MarkerBorder,
                    label, 3, 3);
                var text = _markerTexts[i]!;
                context.DrawText(text, new Point(label.X + (label.Width - text.Width) / 2, label.Y));
            }
            using (context.PushTransform(Matrix.CreateTranslation(marker.X, triangleTop)))
                context.DrawGeometry(brush, null, MarkerTriangle);
        }
    }

    private static StreamGeometry CreateMarkerTriangle()
    {
        var triangle = new StreamGeometry();
        using var shape = triangle.Open();
        shape.BeginFigure(new Point(-4, 0), true);
        shape.LineTo(new Point(4, 0));
        shape.LineTo(new Point(0, 6));
        shape.EndFigure(true);
        return triangle;
    }

    private void DrawRx2Marker(DrawingContext context, PanoramaRange range, double width,
        double top, double bottom)
    {
        if (!_rx2Enabled || !_rx2.Active || _rx2.FrequencyHz <= 0)
            return;
        var span = range.EndHz - range.StartHz;
        var x = (double)(_rx2.FrequencyHz - range.StartHz) / span * width;
        if (GetRx2FilterBounds(range, width, _rx2.FrequencyHz, _rx2.Mode) is { } filter)
        {
            context.FillRectangle(Rx2FilterBrush, new Rect(filter.Left, top, filter.Right - filter.Left, bottom - top));
        }
        if (x < 0 || x > width)
            return;
        context.DrawLine(Rx2Pen, new Point(x, top), new Point(x, bottom));
        var label = Format("RX2", Rx2Pen.Brush);
        var labelX = Math.Clamp(x + 4, 0, Math.Max(0, width - label.Width - 6));
        context.FillRectangle(Rx2BadgeBrush,
            new Rect(labelX - 3, top + 1, label.Width + 6, label.Height + 2), 2);
        context.DrawText(label, new Point(labelX, top + 2));
    }

    internal static (double Left, double Right)? GetRx2FilterBounds(
        PanoramaRange range, double width, long frequencyHz, SdrConnectMode mode)
    {
        var low = SdrConnectRx2Dsp.FilterLowCutoffHz;
        var high = low + SdrConnectRx2Dsp.FilterBandwidthHz;
        var filterStart = frequencyHz + (mode == SdrConnectMode.Usb ? low : -high);
        var filterEnd = frequencyHz + (mode == SdrConnectMode.Usb ? high : -low);
        var start = Math.Max(range.StartHz, filterStart);
        var end = Math.Min(range.EndHz, filterEnd);
        if (end <= start || range.EndHz <= range.StartHz || width <= 0)
            return null;
        var span = range.EndHz - range.StartHz;
        return ((start - range.StartHz) / span * width, (end - range.StartHz) / span * width);
    }

    private static void DrawRx2CloseButton(DrawingContext context, double width)
    {
        var bounds = new Rect(width - 68, 0, 60, 22);
        context.FillRectangle(Rx2CloseBrush, bounds, 4);
        DrawText(context, "RX2 ×", bounds.X + 8, 3, Rx2CloseTextBrush);
    }

    private static string ModeLabel(SdrConnectMode mode) => mode == SdrConnectMode.Lsb ? "LSB" : "USB";

    private static string MuteReasonLabel(SdrConnectRx2MuteReason reason) => reason switch
    {
        SdrConnectRx2MuteReason.None => LanguageService.IsEnglish ? "active" : "aktywny",
        SdrConnectRx2MuteReason.OutsideIqRange => LanguageService.IsEnglish ? "outside IQ range" : "poza zakresem IQ",
        SdrConnectRx2MuteReason.Transmitting => LanguageService.IsEnglish ? "muted while transmitting" : "wyciszony podczas nadawania",
        SdrConnectRx2MuteReason.Disconnected => LanguageService.IsEnglish ? "SDRconnect disconnected" : "brak połączenia SDRconnect",
        SdrConnectRx2MuteReason.AudioDeviceUnavailable => LanguageService.IsEnglish ? "audio device unavailable" : "urządzenie audio niedostępne",
        _ => LanguageService.IsEnglish ? "waiting for IQ" : "oczekiwanie na IQ"
    };

    private void QueueRaster(PanoramaRange range, int pixels, double width,
        double spectrumHeight, double waterfallHeight)
    {
        if (_levels is null || !IsEffectivelyVisible)
            return;
        var levels = _levels.CaptureRenderSnapshot();
        if (PlotStyle != null) levels = PlotStyle.Colorize(levels);
        var rows = Math.Max(1, (int)Math.Ceiling(waterfallHeight));
        var previous = _lastRequest;
        if (previous is not null && (previous.Levels.Settings is null) != (levels.Settings is null))
            _bitmapRange = null;
        if (previous is not null && previous.Range == range && previous.Width == pixels
            && previous.Height == rows && previous.Levels == levels
            && previous.Spectrum == _frame && previous.SpectrumWidth == width
            && previous.SpectrumHeight == spectrumHeight && SameHistory(previous.History, _history))
            return;
        // A moving zoom can present completed intermediate frames during continuous tuning.
        if (previous is null || (previous.Range != range && !CanFollow(previous.Range, range))
            || previous.Width != pixels
            || previous.Height != rows || previous.SpectrumWidth != width
            || previous.SpectrumHeight != spectrumHeight
            || (previous.Levels.Settings is null) != (levels.Settings is null))
            _rasterVersion++;
        _lastRequest = new WaterfallRenderRequest(_history, range, pixels, rows, levels,
            PlotStyle?.Local == true ? levels.Settings?.TuningLinesPerSecond ?? 40 : levels.Settings?.PanoramaLinesPerSecond ?? 20, _rasterVersion,
            _frame, width, spectrumHeight);
        _renderer ??= new WaterfallRenderer("Panorama waterfall raster", PresentFrame, OsdStream.Panorama);
        _renderer.Submit(_lastRequest);
    }

    private static bool SameHistory(IReadOnlyList<OsdWaterfallLine> first, IReadOnlyList<OsdWaterfallLine> second)
    {
        if (ReferenceEquals(first, second))
            return true;
        if (first.Count != second.Count)
            return false;
        for (var i = 0; i < first.Count; i++)
            if (!ReferenceEquals(first[i], second[i]))
                return false;
        return true;
    }

    private void PresentFrame(WaterfallRenderedFrame frame)
    {
        if (_lastRequest is null || frame.Request.Version != _rasterVersion || !IsVisible)
        {
            OsdPerformanceDiagnostics.Count(OsdStream.Panorama, OsdEvent.Skipped);
            _renderer?.Recycle(frame.Bitmap);
            return;
        }
        var old = _bitmap;
        _bitmap = frame.Bitmap;
        if (PlotStyle?.Local == true && _bitmapRange != frame.Request.Range)
        {
            _markersDirty = true;
            InvalidateMarkerLayer();
            PlotStyle.RangePresented?.Invoke();
        }
        _bitmapRange = frame.Request.Range;
        _spectrumGeometry = null;
        var geometryStarted = SdrTimingDiagnostics.Enabled ? Stopwatch.GetTimestamp() : 0;
        if (frame.Spectrum is { Length: > 0 } points)
        {
            // Avalonia geometry wrappers are UI-affine; resampling and normalization run on the worker.
            _spectrumGeometry = new StreamGeometry();
            using var path = _spectrumGeometry.Open();
            path.BeginFigure(points[0], false);
            for (var i = 1; i < frame.Request.Width; i++)
                path.LineTo(points[i]);
            path.EndFigure(false);
        }
        if (geometryStarted != 0)
            OsdPerformanceDiagnostics.Duration(OsdStream.Panorama, OsdDuration.Geometry,
                geometryStarted, Stopwatch.GetTimestamp());
        if (old is not null)
            _renderer?.Recycle(old);
        LastRenderMilliseconds = Stopwatch.GetElapsedTime(frame.Started, frame.Copied).TotalMilliseconds;
        OsdPerformanceDiagnostics.Published(OsdStream.Panorama);
        OsdPerformanceDiagnostics.Count(OsdStream.Panorama, OsdEvent.Invalidate);
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        ReleaseBitmap();
        base.OnDetachedFromVisualTree(e);
    }

    private static FormattedText Format(string text, IBrush? brush = null) => new(text, CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight, Typeface.Default, 11, brush ?? TextBrush);

    private static void DrawText(DrawingContext context, string text, double x, double y, IBrush? brush = null) =>
        context.DrawText(Format(text, brush), new Point(x, y));
}

internal sealed class HamBandPanoramaMarkerControl : Control
{
    private readonly HamBandPanoramaControl _panorama;

#if FTX1_REGRESSION_TEST
    internal int RenderCount { get; private set; }
#endif

    internal HamBandPanoramaMarkerControl(HamBandPanoramaControl panorama)
    {
        _panorama = panorama;
        IsHitTestVisible = false;
    }

    public override void Render(DrawingContext context)
    {
#if FTX1_REGRESSION_TEST
        RenderCount++;
#endif
        using var measurement = new OsdPerformanceDiagnostics.RenderScope(OsdStream.PanoramaMarkers);
        base.Render(context);
        _panorama.DrawSsbMarkers(context, Bounds.Width, 23,
            23 + (Bounds.Height - 43) * 0.45);
    }
}
