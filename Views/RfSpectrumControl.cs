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
    private IReadOnlyList<SsbDetection> _ssbDetections = [];
    private SdrWaterfallLevels? _levels;
    private WriteableBitmap? _bitmap;
    private byte[] _frontPixels = [];
    private readonly SdrConnectWaterfallRasterCache _sdrConnectRaster = new();
    private byte[] _rgbaRow = [];
    private int _pixelWidth;
    private int _pixelHeight;
    private bool _dirty;
    private uint[] _palette = [];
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
        _modeCode = modeCode;
        _filters = filters;
        InvalidateVisual();
    }

    internal void SetSsbDetections(IReadOnlyList<SsbDetection> detections)
    {
        _ssbDetections = detections;
        InvalidateVisual();
    }

    internal static double SsbMarkerPosition(long frequencyHz, double centerHz, double widthHz) =>
        0.5 + (frequencyHz - centerHz) / widthHz;

    internal bool HasRenderedViewport(double centerHz, double widthHz) =>
        _hasRenderedBitmap && _renderedCenterHz == centerHz && _renderedWidthHz == widthHz;

    internal void SetPassbandHighlightIntensity(int intensity)
    {
        _passbandHighlightIntensity = intensity;
        RefreshPassbandPalette();
        InvalidateVisual();
    }

    internal void SetPassbandBoundaryLinesEnabled(bool enabled)
    {
        _passbandBoundaryLinesEnabled = enabled;
        InvalidateVisual();
    }

    internal void SetPassbandColorScheme(RfPassbandColorScheme scheme)
    {
        _passbandColorScheme = scheme;
        RefreshPassbandPalette();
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
        _waitingForData = false;
        _history = history;
        _waterfall = lines;
        if (SdrTimingDiagnostics.Enabled)
            _diagnosticUpdated = Stopwatch.GetTimestamp();
        _viewportCenterHz = viewportCenterHz;
        _viewportWidthHz = Math.Max(1, viewportWidthHz);
        _absoluteScale = absoluteScale;
        _levels = levels;
        _palette = levels.GetWaterfallPalette();
        _dirty = true;
        if (levels.IsSdrConnect)
        {
            _renderTimer.Stop();
            OnRenderTimerTick(null, EventArgs.Empty);
        }
        else
            _renderTimer.Start();
        InvalidateVisual();
    }

    internal void UpdateWaitingForData(double viewportCenterHz, double viewportWidthHz)
    {
        _waitingForData = true;
        _history = [];
        _waterfall = [];
        _ssbDetections = [];
        _viewportCenterHz = viewportCenterHz;
        _viewportWidthHz = Math.Max(1, viewportWidthHz);
        _hasRenderedBitmap = false;
        _dirty = false;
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
        if (_bitmap is not null && _pixelWidth == pixelWidth && _pixelHeight == pixelHeight)
            return;
        _bitmap?.Dispose();
        _hasRenderedBitmap = false;
        _pixelWidth = pixelWidth;
        _pixelHeight = pixelHeight;
        _frontPixels = new byte[pixelWidth * pixelHeight * 4];
        _bitmap = new WriteableBitmap(
            new PixelSize(pixelWidth, pixelHeight),
            new Vector(96 * scaling, 96 * scaling),
            PixelFormat.Bgra8888,
            AlphaFormat.Opaque);
        _dirty = true;
    }

    private void OnRenderTimerTick(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            _renderTimer.Stop();
            return;
        }
        if (!_dirty)
            return;

        EnsureBitmap();
        if (_levels is not null)
            _palette = _levels.GetWaterfallPalette();
        var rasterStarted = SdrTimingDiagnostics.Enabled || _levels?.IsSdrConnect == true
            ? Stopwatch.GetTimestamp() : 0;
        var range = new PanoramaRange(_viewportCenterHz - _viewportWidthHz / 2,
            _viewportCenterHz + _viewportWidthHz / 2, string.Empty);
        _frontPixels = _levels?.IsSdrConnect == true
            ? _sdrConnectRaster.Render(_waterfall, range, _pixelWidth, _pixelHeight, _palette,
                _levels, _levels.SdrConnectSettings.TuningLinesPerSecond)
            : HamBandPanorama.WaterfallPixels(_waterfall, range, _pixelWidth, _pixelHeight, _palette);
        var rasterFinished = rasterStarted != 0 ? Stopwatch.GetTimestamp() : 0;
        if (CopyPixelsToBitmap())
        {
            if (SdrTimingDiagnostics.Enabled && _history.Count > 0
                && _history[^1].DiagnosticTiming is not null)
            {
                var copied = Stopwatch.GetTimestamp();
                var interval = _lastRasterStarted == 0 ? double.NaN
                    : Stopwatch.GetElapsedTime(_lastRasterStarted, rasterStarted).TotalMilliseconds;
                _diagnosticRaster = new SdrRasterDiagnostic(_history[^1], _diagnosticContext,
                    _viewportCenterHz, _viewportCenterHz, _viewportWidthHz, _pixelWidth, _pixelHeight,
                    _history.Count, Math.Max(0, _history.Count - _pixelHeight),
                    _diagnosticSnapshot, _diagnosticUpdated, rasterStarted, rasterFinished, copied,
                    _diagnosticDispatchDelayMs, interval);
                SdrTimingDiagnostics.Rasterized(_diagnosticRaster);
                _lastRasterStarted = rasterStarted;
            }
            else
                _diagnosticRaster = null;
            _renderedCenterHz = _viewportCenterHz;
            _renderedWidthHz = _viewportWidthHz;
            _renderedAbsoluteScale = _absoluteScale;
            _hasRenderedBitmap = true;
            _dirty = false;
            if (rasterStarted != 0)
                LastRenderMilliseconds = Stopwatch.GetElapsedTime(rasterStarted).TotalMilliseconds;
        }
        InvalidateVisual();
    }

    private bool CopyPixelsToBitmap()
    {
        if (_bitmap is null || _frontPixels.Length == 0)
            return false;
        using var framebuffer = _bitmap.Lock();

        var bytesPerPixel = _pixelWidth * 4;
        if (framebuffer.Size != new PixelSize(_pixelWidth, _pixelHeight)
            || framebuffer.RowBytes < bytesPerPixel
            || (framebuffer.AlphaFormat != AlphaFormat.Opaque
                && framebuffer.AlphaFormat != AlphaFormat.Premul)
            || (framebuffer.Format != PixelFormat.Bgra8888
                && framebuffer.Format != PixelFormat.Rgba8888))
        {
            Trace.TraceWarning(
                $"RF raster framebuffer mismatch: requested={_pixelWidth}x{_pixelHeight}, "
                + $"size={framebuffer.Size}, rowBytes={framebuffer.RowBytes}, "
                + $"expectedRowBytes={bytesPerPixel}, format={framebuffer.Format}, "
                + $"alpha={framebuffer.AlphaFormat}");
            return false;
        }

        var rgbaSource = framebuffer.Format == PixelFormat.Rgba8888;
        if (rgbaSource && _rgbaRow.Length != bytesPerPixel)
            _rgbaRow = new byte[bytesPerPixel];
        for (var y = 0; y < _pixelHeight; y++)
        {
            var source = y * _pixelWidth * 4;
            var destination = framebuffer.Address + y * framebuffer.RowBytes;
            if (!rgbaSource)
            {
                Marshal.Copy(_frontPixels, source, destination, bytesPerPixel);
            }
            else
            {
                for (var i = 0; i < bytesPerPixel; i += 4)
                {
                    var sourceOffset = source + i;
                    _rgbaRow[i] = _frontPixels[sourceOffset + 2];
                    _rgbaRow[i + 1] = _frontPixels[sourceOffset + 1];
                    _rgbaRow[i + 2] = _frontPixels[sourceOffset];
                    _rgbaRow[i + 3] = _frontPixels[sourceOffset + 3];
                }
                Marshal.Copy(_rgbaRow, 0, destination, bytesPerPixel);
            }
        }
        return true;
    }

}
