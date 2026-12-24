using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed class RfSpectrumControl : Control
{
    private readonly DispatcherTimer _renderTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(40)
    };
    private IReadOnlyList<FtxSpectrumFrame> _history = [];
    private IReadOnlyList<OsdWaterfallLine> _waterfall = [];
    private double _viewportCenterHz;
    private double _viewportWidthHz = 10_000;
    private bool _absoluteScale;
    private double _renderedCenterHz;
    private double _renderedWidthHz = 10_000;
    private bool _renderedAbsoluteScale;
    private bool _hasRenderedBitmap;
    private bool _waitingForData;
    private char? _modeCode;
    private ReceiverFilterOsdState? _filters;
    private int _passbandHighlightIntensity = 15;
    private bool _passbandBoundaryLinesEnabled = true;
    private RfPassbandColorScheme _passbandColorScheme = RfPassbandColorScheme.Default;
    private IBrush _passbandFillBrush = Brushes.Transparent;
    private Pen _passbandBoundaryPen = null!;
    private Pen _tuningPen = null!;
    private static readonly IBrush SsbDetectionBrush = new SolidColorBrush(Color.Parse("#FFB000"));
    private static readonly Pen SsbDetectionPen = new(SsbDetectionBrush, 2, dashStyle: DashStyle.Dash);
    private static readonly IBrush ContextualSsbDetectionBrush = new SolidColorBrush(Color.Parse("#40E0D0"));
    private static readonly Pen ContextualSsbDetectionPen = new(ContextualSsbDetectionBrush, 2, dashStyle: DashStyle.Dash);
    private static readonly IBrush SsbShadowBrush = new SolidColorBrush(Color.Parse("#FFD5D5D5"));
    private static readonly Pen SsbShadowPen = new(new SolidColorBrush(Color.Parse("#BFC0C0C0")), 1.2,
        dashStyle: DashStyle.Dash);
    private static readonly Pen SsbShadowMarkerPen = new(SsbShadowBrush, 1);
    private sealed class MarkerStyle
    {
        internal readonly IBrush Brush;
        internal readonly Pen Line, Tip;
        internal MarkerStyle(string hex)
        {
            Brush = new SolidColorBrush(Color.Parse(hex));
            Line = new(Brush, 1.2, dashStyle: DashStyle.Dash);
            Tip = new(Brush, 1);
        }
    }
    private static readonly MarkerStyle RfInk = new("#C084FC");
    private static readonly MarkerStyle AudioInk = new("#38BDF8");
    private static readonly MarkerStyle AgreedInk = new("#4ADE80");
    private static MarkerStyle? Style(CarrierInk ink) => ink switch
    {
        CarrierInk.Rf => RfInk, CarrierInk.Audio => AudioInk, CarrierInk.Agreement => AgreedInk, _ => null
    };
    private CarrierMarker[] _markers = [];
    private (double Delta, CarrierInk Ink, FormattedText? Text)[] _markerLabels = [];
    private static readonly IBrush SsbShadowLabelBackground = new SolidColorBrush(Color.Parse("#D9162938"));
    private static readonly Pen SsbShadowLabelBorder = new(new SolidColorBrush(Color.Parse("#BFC0C0C0")), 1);
    private IReadOnlyList<SsbDetection> _ssbDetections = [];
    private bool _ssbShadowsEnabled = true;
    private SdrWaterfallLevels? _levels;
    private WriteableBitmap? _bitmap;
    private WaterfallRenderer? _renderer;
    private long _viewportVersion;
    private SdrWaterfallLevels.RenderSnapshot? _updatedLevels;
    private int _pixelWidth;
    private int _pixelHeight;
    private bool _dirty;
    private SdrOsdDiagnosticContext? _diagnosticContext;
    private SdrRasterDiagnostic? _diagnosticRaster;
    private long _diagnosticSnapshot;
    private long _diagnosticUpdated;
    private long _lastRasterStarted;
    private double _diagnosticDispatchDelayMs;
    internal double LastRenderMilliseconds { get; private set; }

    internal void SetDiagnosticContext(SdrOsdDiagnosticContext context, long snapshot, double dispatchDelayMs)
    {
        _diagnosticContext = context;
        _diagnosticSnapshot = snapshot;
        _diagnosticDispatchDelayMs = dispatchDelayMs;
    }

    public RfSpectrumControl()
    {
        _renderTimer.Tick += OnRenderTimerTick;
        RefreshPassbandPalette();
    }

    internal void UpdateOverlay(char? modeCode, ReceiverFilterOsdState? filters)
    {
        if (_modeCode == modeCode && Equals(_filters, filters))
            return;
        _modeCode = modeCode;
        _filters = filters;
        OsdPerformanceDiagnostics.Count(OsdStream.Rf, OsdEvent.Invalidate);
        InvalidateVisual();
    }

    internal void SetSsbDetections(IReadOnlyList<SsbDetection> detections, double carrierOffsetHz = 0,
        bool shadowsEnabled = true, AudioMarkers audio = default)
    {
        var sameMarkers = _ssbShadowsEnabled == shadowsEnabled && _ssbDetections.Count == detections.Count;
        if (_markers.Length < detections.Count)
        {
            Array.Resize(ref _markers, Math.Max(8, detections.Count * 2));
            Array.Resize(ref _markerLabels, _markers.Length);
        }
        long now = HarmonicCarrierEstimator.TimeTicks();
        for (var i = 0; i < detections.Count; i++)
        {
            var current = detections[i];
            var standard = current.StandardCarrierBeforeRasterHz ??
                SsbMarkerFrequency.BeforeRaster(current.EstimatedFrequencyHz, current.Mode, carrierOffsetHz);
            var marker = shadowsEnabled ? audio.Select(current, standard, now, out _) : default;
            if (sameMarkers)
            {
                var previous = _ssbDetections[i];
                sameMarkers = previous.FrequencyHz == current.FrequencyHz && previous.Mode == current.Mode
                    && previous.ContextualCandidate == current.ContextualCandidate && _markers[i] == marker;
            }
            _markers[i] = marker;
        }
        _ssbDetections = detections;
        _ssbShadowsEnabled = shadowsEnabled;
        if (sameMarkers)
            return;
        OsdPerformanceDiagnostics.Count(OsdStream.Rf, OsdEvent.Invalidate);
        InvalidateVisual();
    }

    internal static double SsbMarkerPosition(long frequencyHz, double centerHz, double widthHz) =>
        0.5 + (frequencyHz - centerHz) / widthHz;

    internal bool HasRenderedViewport(double centerHz, double widthHz) =>
        _hasRenderedBitmap && _renderedCenterHz == centerHz && _renderedWidthHz == widthHz;

    internal void SetPassbandHighlightIntensity(int intensity)
    {
        if (_passbandHighlightIntensity == intensity)
            return;
        _passbandHighlightIntensity = intensity;
        RefreshPassbandPalette();
        OsdPerformanceDiagnostics.Count(OsdStream.Rf, OsdEvent.Invalidate);
        InvalidateVisual();
    }

    internal void SetPassbandBoundaryLinesEnabled(bool enabled)
    {
        if (_passbandBoundaryLinesEnabled == enabled)
            return;
        _passbandBoundaryLinesEnabled = enabled;
        OsdPerformanceDiagnostics.Count(OsdStream.Rf, OsdEvent.Invalidate);
        InvalidateVisual();
    }

    internal void SetPassbandColorScheme(RfPassbandColorScheme scheme)
    {
        if (_passbandColorScheme == scheme)
            return;
        _passbandColorScheme = scheme;
        RefreshPassbandPalette();
        OsdPerformanceDiagnostics.Count(OsdStream.Rf, OsdEvent.Invalidate);
        InvalidateVisual();
    }

    private void RefreshPassbandPalette()
    {
        var palette = RfPassbandColorSchemes.Get(_passbandColorScheme);
        var fillAlpha = (byte)Math.Round(_passbandHighlightIntensity * 255d / 100);
        _passbandFillBrush = new SolidColorBrush(Color.FromArgb(
            fillAlpha, palette.Fill.R, palette.Fill.G, palette.Fill.B));
        _passbandBoundaryPen = new Pen(new SolidColorBrush(Color.FromArgb(
            palette.BoundaryAlpha, palette.BoundaryLine.R,
            palette.BoundaryLine.G, palette.BoundaryLine.B)), 1);
        _tuningPen = new Pen(new SolidColorBrush(palette.CentralLine), 1.25);
    }

    internal void Update(IReadOnlyList<FtxSpectrumFrame> history, double viewportCenterHz,
        double viewportWidthHz, bool absoluteScale, SdrWaterfallLevels levels)
    {
        var lines = new OsdWaterfallLine[history.Count];
        for (var i = 0; i < history.Count; i++)
        {
            var frame = history[i];
            lines[i] = new OsdWaterfallLine([new PanoramaSpectrumFrame(
                frame.LowerEdgeHz, frame.BinSpacingHz, frame.SpectrumData)]);
        }
        UpdateWaterfall(history, lines, viewportCenterHz, viewportWidthHz, absoluteScale, levels);
    }

    internal void UpdateWaterfall(IReadOnlyList<FtxSpectrumFrame> history, IReadOnlyList<OsdWaterfallLine> lines,
        double viewportCenterHz, double viewportWidthHz, bool absoluteScale, SdrWaterfallLevels levels)
    {
        var snapshot = levels.CaptureRenderSnapshot();
        if (!_waitingForData && ReferenceEquals(_waterfall, lines) && _viewportCenterHz == viewportCenterHz
            && _viewportWidthHz == Math.Max(1, viewportWidthHz) && _absoluteScale == absoluteScale
            && ReferenceEquals(_levels, levels) && _updatedLevels == snapshot)
            return;
        _updatedLevels = snapshot;
        if (!ReferenceEquals(_levels, levels))
        {
            _viewportVersion++;
            if (!OsdPresentationFreeze.IsFrozen(OsdFreezeMode.Rf))
                _hasRenderedBitmap = false;
        }
        _waitingForData = false;
        _history = history;
        _waterfall = lines;
        if (SdrTimingDiagnostics.Enabled)
            _diagnosticUpdated = Stopwatch.GetTimestamp();
        _viewportCenterHz = viewportCenterHz;
        _viewportWidthHz = Math.Max(1, viewportWidthHz);
        _absoluteScale = absoluteScale;
        _levels = levels;
        _dirty = true;
        if (levels.IsSdrConnect)
        {
            _renderTimer.Stop();
            OnRenderTimerTick(null, EventArgs.Empty);
        }
        else
            _renderTimer.Start();
        OsdPerformanceDiagnostics.Count(OsdStream.Rf, OsdEvent.Invalidate);
        InvalidateVisual();
    }

    internal void UpdateWaitingForData(double viewportCenterHz, double viewportWidthHz)
    {
        _viewportVersion++;
        _waitingForData = true;
        _history = [];
        _waterfall = [];
        _ssbDetections = [];
        _viewportCenterHz = viewportCenterHz;
        _viewportWidthHz = Math.Max(1, viewportWidthHz);
        _hasRenderedBitmap = false;
        _dirty = false;
        OsdPerformanceDiagnostics.Count(OsdStream.Rf, OsdEvent.Invalidate);
        InvalidateVisual();
    }

    private static byte[] GeneratePixels(IReadOnlyList<FtxSpectrumFrame> history, double centerHz,
        double widthHz, int width, int height, uint[] palette)
    {
        var pixels = new byte[width * height * 4];
        GeneratePixelsInPlace(history, centerHz, widthHz, width, height, palette, pixels);
        return pixels;
    }

    private static void GeneratePixelsInPlace(IReadOnlyList<FtxSpectrumFrame> history, double centerHz,
        double widthHz, int width, int height, uint[] palette, byte[] pixels)
    {
        var lines = new OsdWaterfallLine[history.Count];
        for (var i = 0; i < history.Count; i++)
        {
            var frame = history[i];
            lines[i] = new OsdWaterfallLine([new PanoramaSpectrumFrame(
                frame.LowerEdgeHz, frame.BinSpacingHz, frame.SpectrumData)]);
        }
        var range = new PanoramaRange(centerHz - widthHz / 2, centerHz + widthHz / 2, string.Empty);
        var result = HamBandPanorama.WaterfallPixels(lines, range, width, height, palette);
        Buffer.BlockCopy(result, 0, pixels, 0, result.Length);
    }

    public override void Render(DrawingContext context)
    {
        using var measurement = new SdrTimingDiagnostics.UiRenderScope("Tuning");
        using var osdMeasurement = new OsdPerformanceDiagnostics.RenderScope(OsdStream.Rf);
        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var left = 8d;
        var right = bounds.Width - 8;
        var scaleHeight = 24d;
        var top = 0d;
        var bottom = bounds.Height - scaleHeight;
        var width = Math.Max(1, right - left);
        var height = Math.Max(1, bottom - top);

        context.DrawRectangle(new SolidColorBrush(Color.Parse("#FF10253A")), null,
            new Rect(0, 0, bounds.Width, bounds.Height));

        EnsureBitmap();
        if (_dirty && !_waitingForData && (!_hasRenderedBitmap || _levels?.IsSdrConnect == true))
            OnRenderTimerTick(null, EventArgs.Empty);
        if (!_waitingForData && _bitmap is not null && _hasRenderedBitmap)
        {
            context.DrawImage(_bitmap,
                new Rect(0, 0, _bitmap.PixelSize.Width, _bitmap.PixelSize.Height),
                new Rect(left, top, width, height));
            if (SdrTimingDiagnostics.Enabled && _diagnosticRaster is { } raster)
                SdrTimingDiagnostics.Draw(raster, left, top, width, height, left + width * 0.5);
        }

        if (!_waitingForData && _hasRenderedBitmap && _renderedCenterHz == _viewportCenterHz
            && _renderedWidthHz == _viewportWidthHz)
        {
            using var clip = context.PushClip(new Rect(left, top, width, height));
            if (_ssbShadowsEnabled)
            {
                for (int i = 0; i < _ssbDetections.Count; i++)
                {
                    var detection = _ssbDetections[i];
                    var marker = _markers[i];
                    var ratio = SsbMarkerPosition(detection.FrequencyHz, _renderedCenterHz, _renderedWidthHz);
                    if (ratio is < 0 or > 1)
                        continue;
                    var raw = marker.Hz;
                    var style = Style(marker.Ink);
                    var shadow = SsbMarkerFrequency.ShadowPosition(raw, detection.FrequencyHz,
                        _renderedCenterHz - _renderedWidthHz / 2, _renderedCenterHz + _renderedWidthHz / 2, width, showCoincident: true);
                    if (marker.HasLine(detection.FrequencyHz) && shadow is { } shadowX)
                        context.DrawLine(style?.Line ?? SsbShadowPen, new Point(left + shadowX, top), new Point(left + shadowX, bottom));
                }
            }
            foreach (var detection in _ssbDetections)
            {
                var ratio = SsbMarkerPosition(detection.FrequencyHz, _renderedCenterHz, _renderedWidthHz);
                if (ratio is < 0 or > 1)
                    continue;
                var x = left + width * ratio;
                context.DrawLine(detection.ContextualCandidate ? ContextualSsbDetectionPen : SsbDetectionPen,
                    new Point(x, top), new Point(x, bottom));
                var triangle = new StreamGeometry();
                using (var shape = triangle.Open())
                {
                    shape.BeginFigure(new Point(x - 4, top), true);
                    shape.LineTo(new Point(x + 4, top));
                    shape.LineTo(new Point(x, top + 6));
                    shape.EndFigure(true);
                }
                context.DrawGeometry(detection.ContextualCandidate ? null : SsbDetectionBrush,
                    detection.ContextualCandidate ? new Pen(ContextualSsbDetectionBrush, 1) : null,
                    triangle);
            }
            if (_ssbShadowsEnabled)
            {
                for (int i = 0; i < _ssbDetections.Count; i++)
                {
                    var detection = _ssbDetections[i];
                    var marker = _markers[i];
                    var ratio = SsbMarkerPosition(detection.FrequencyHz, _renderedCenterHz, _renderedWidthHz);
                    if (ratio is < 0 or > 1)
                        continue;
                    var raw = marker.Hz;
                    var style = Style(marker.Ink);
                    var shadow = SsbMarkerFrequency.ShadowPosition(raw, detection.FrequencyHz,
                        _renderedCenterHz - _renderedWidthHz / 2, _renderedCenterHz + _renderedWidthHz / 2, width, showCoincident: true);
                    if (raw is null)
                        continue;
                    // Keep the label on a visible raster marker even if the raw carrier is just outside the viewport.
                    var x = left + (shadow ?? width * ratio);
                    var markerPen = style?.Tip ?? SsbShadowMarkerPen;
                    if (shadow.HasValue && marker.HasLine(detection.FrequencyHz))
                    {
                        context.DrawLine(markerPen, new Point(x - 4, top + 8), new Point(x, top + 12));
                        context.DrawLine(markerPen, new Point(x + 4, top + 8), new Point(x, top + 12));
                    }
                    var difference = marker.Difference(detection.FrequencyHz);
                    ref var cached = ref _markerLabels[i];
                    if (cached.Text == null || cached.Delta != difference || cached.Ink != marker.Ink)
                    {
                        var culture = System.Globalization.CultureInfo.InvariantCulture;
                        cached = (difference, marker.Ink, new FormattedText(
                            difference.ToString("+0;-0;0", culture) + " Hz", culture,
                            FlowDirection.LeftToRight, Typeface.Default, 9, style?.Brush ?? SsbShadowBrush));
                    }
                    var text = cached.Text;
                    var labelWidth = text.Width + 6;
                    var carrierX = left + width * ratio;
                    var preferredX = detection.Mode == SsbMode.Usb
                        ? Math.Min(x, carrierX) - 5 - labelWidth
                        : Math.Max(x, carrierX) + 5;
                    var labelX = Math.Clamp(preferredX, left, Math.Max(left, right - labelWidth));
                    var label = new Rect(labelX, top + 15, labelWidth, text.Height + 2);
                    context.DrawRectangle(SsbShadowLabelBackground, style?.Tip ?? SsbShadowLabelBorder, label, 2, 2);
                    context.DrawText(text, new Point(label.X + 3, label.Y + 1));
                }
            }
        }

        if (!_waitingForData && SpectrumFilterMapping.GetRfPassbandOffsets(_filters, _modeCode) is { } passband)
        {
            var widthHz = _hasRenderedBitmap ? _renderedWidthHz : _viewportWidthHz;
            var lowHz = passband.LeftHz;
            var highHz = passband.RightHz;
            var x0 = left + width * Math.Clamp(0.5 + lowHz / widthHz, 0, 1);
            var x1 = left + width * Math.Clamp(0.5 + highHz / widthHz, 0, 1);
            if (_passbandHighlightIntensity > 0 && x1 > x0)
            {
                context.DrawRectangle(_passbandFillBrush, null,
                    new Rect(x0, top, x1 - x0, height));
            }

            if (_passbandBoundaryLinesEnabled)
            {
                var boundaryTuningX = left + width * 0.5;
                DrawBoundaryLine(context, _passbandBoundaryPen, lowHz, x0, boundaryTuningX,
                    widthHz, left, right, top, bottom);
                DrawBoundaryLine(context, _passbandBoundaryPen, highHz, x1, boundaryTuningX,
                    widthHz, left, right, top, bottom);
            }
        }

        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(32, 85, 106, 127)), 1);
        for (var i = 0; i <= 4; i++)
        {
            var x = left + width * i / 4;
            context.DrawLine(gridPen, new Point(x, top), new Point(x, bottom));
        }

        var tuningX = left + width * 0.5;
        context.DrawLine(_tuningPen, new Point(tuningX, top), new Point(tuningX, bottom));

        var textBrush = Brushes.White;
        if (_waitingForData)
        {
            var waiting = new FormattedText(
                LanguageService.IsEnglish ? "Waiting for SDR data" : "Oczekiwanie na dane SDR",
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, Typeface.Default, 12, textBrush);
            context.DrawText(waiting, new Point(
                left + (width - waiting.Width) / 2,
                top + (height - waiting.Height) / 2));
        }
        for (var i = 0; i <= 4; i++)
        {
            var ratio = i / 4d;
            var x = left + width * ratio;
            var centerHz = _hasRenderedBitmap ? _renderedCenterHz : _viewportCenterHz;
            var widthHz = _hasRenderedBitmap ? _renderedWidthHz : _viewportWidthHz;
            var absoluteScale = _hasRenderedBitmap ? _renderedAbsoluteScale : _absoluteScale;
            var text = absoluteScale
                ? ((centerHz - widthHz / 2 + widthHz * ratio) / 1_000_000d).ToString("0.000")
                : ((-0.5d + ratio) * widthHz / 1000d).ToString("+0.##;-0.##;0") + " kHz";
            var formatted = new FormattedText(text,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, Typeface.Default, 10, textBrush);
            var textX = i == 0 ? left : i == 4 ? right - formatted.Width : x - formatted.Width / 2;
            context.DrawText(formatted, new Point(textX, bottom + 4));
        }
    }

    private static void DrawBoundaryLine(DrawingContext context, Pen pen, double boundaryHz,
        double boundaryX, double tuningX, double widthHz, double left, double right,
        double top, double bottom)
    {
        if (boundaryHz < -widthHz / 2 || boundaryHz > widthHz / 2)
            return;
        if (boundaryX < left || boundaryX > right)
            return;
        if (Math.Abs(boundaryX - tuningX) <= 1.5)
            return;

        context.DrawLine(pen, new Point(boundaryX, top), new Point(boundaryX, bottom));
    }

    private void EnsureBitmap()
    {
        var scaling = Math.Max(1, TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);
        var pixelWidth = Math.Max(1, (int)Math.Ceiling((Bounds.Width - 16) * scaling));
        var pixelHeight = Math.Max(1, (int)Math.Ceiling((Bounds.Height - 24) * scaling));
        if (_pixelWidth == pixelWidth && _pixelHeight == pixelHeight)
            return;
        _hasRenderedBitmap = false;
        _pixelWidth = pixelWidth;
        _pixelHeight = pixelHeight;
        _viewportVersion++;
        _dirty = true;
    }

    private void OnRenderTimerTick(object? sender, EventArgs e)
    {
        if (!IsEffectivelyVisible)
        {
            _renderTimer.Stop();
            return;
        }
        if (!_dirty)
            return;

        EnsureBitmap();
        if (_levels is null)
            return;
        var range = new PanoramaRange(_viewportCenterHz - _viewportWidthHz / 2,
            _viewportCenterHz + _viewportWidthHz / 2, string.Empty);
        var snapshot = _levels.CaptureRenderSnapshot();
        SdrRasterDiagnostic? diagnostic = SdrTimingDiagnostics.Enabled && _history.Count > 0
            && _history[^1].DiagnosticTiming is not null
            ? new SdrRasterDiagnostic(_history[^1], _diagnosticContext,
                _viewportCenterHz, _viewportCenterHz, _viewportWidthHz, _pixelWidth, _pixelHeight,
                _history.Count, Math.Max(0, _history.Count - _pixelHeight),
                _diagnosticSnapshot, _diagnosticUpdated, 0, 0, 0, _diagnosticDispatchDelayMs, 0)
            : null;
        _renderer ??= new WaterfallRenderer("Tuning waterfall raster", PresentFrame, OsdStream.Rf);
        _renderer.Submit(new WaterfallRenderRequest(_waterfall, range, _pixelWidth, _pixelHeight,
            snapshot, snapshot.Settings?.TuningLinesPerSecond ?? 40, _viewportVersion,
            AbsoluteScale: _absoluteScale, Diagnostic: diagnostic));
        _dirty = false;
    }

    private void PresentFrame(WaterfallRenderedFrame frame)
    {
        var request = frame.Request;
        if (_waitingForData || request.Version != _viewportVersion
            || request.Range.StartHz != _viewportCenterHz - _viewportWidthHz / 2
            || request.Range.EndHz != _viewportCenterHz + _viewportWidthHz / 2)
        {
            OsdPerformanceDiagnostics.Count(OsdStream.Rf, OsdEvent.Skipped);
            _renderer?.Recycle(frame.Bitmap);
            return;
        }
        var old = _bitmap;
        _bitmap = frame.Bitmap;
        if (old is not null)
            _renderer?.Recycle(old);
        _renderedCenterHz = (request.Range.StartHz + request.Range.EndHz) / 2;
        _renderedWidthHz = request.Range.EndHz - request.Range.StartHz;
        _renderedAbsoluteScale = request.AbsoluteScale;
        _hasRenderedBitmap = true;
        LastRenderMilliseconds = Stopwatch.GetElapsedTime(frame.Started, frame.Copied).TotalMilliseconds;
        _diagnosticRaster = request.Diagnostic is { } diagnostic ? diagnostic with
        {
            Started = frame.Started, Finished = frame.Finished, Copied = frame.Copied,
            RenderIntervalMs = _lastRasterStarted == 0 ? double.NaN
                : Stopwatch.GetElapsedTime(_lastRasterStarted, frame.Started).TotalMilliseconds
        } : null;
        if (_diagnosticRaster is { } raster)
            SdrTimingDiagnostics.Rasterized(raster);
        _lastRasterStarted = frame.Started;
        OsdPerformanceDiagnostics.Published(OsdStream.Rf);
        OsdPerformanceDiagnostics.Count(OsdStream.Rf, OsdEvent.Invalidate);
        InvalidateVisual();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _renderTimer.Stop();
        _renderer?.Dispose();
        _renderer = null;
        _bitmap?.Dispose();
        _bitmap = null;
        _pixelWidth = _pixelHeight = 0;
        _hasRenderedBitmap = false;
        base.OnDetachedFromVisualTree(e);
    }
}
