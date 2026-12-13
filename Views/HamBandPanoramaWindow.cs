using System;
using System.Collections.Generic;
using System.Globalization;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed class HamBandPanoramaWindow : Window
{
    private readonly HamBandPanoramaControl _panorama = new();
    internal double LastRenderMilliseconds => _panorama.LastRenderMilliseconds;

    internal HamBandPanoramaWindow()
    {
        Win32Properties.AddWindowStylesCallback(this,
            (style, exStyle) => (style, (uint)EncoderOsdWindow.GetOsdExtendedStyle(exStyle)));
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
        Height = 172;
        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F2161D25")),
            BorderBrush = new SolidColorBrush(Color.Parse("#73879B")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(12, 8),
            Child = _panorama
        };
    }

    internal void Update(EncoderOsdWindow tuning, long? frequency, PanoramaSpectrumFrame? frame,
        IReadOnlyList<OsdWaterfallLine> history, SdrWaterfallLevels levels)
    {
        var screen = tuning.Screens.ScreenFromPoint(tuning.Position)
            ?? tuning.Screens.ScreenFromWindow(tuning)
            ?? tuning.Screens.Primary
            ?? throw new InvalidOperationException("No screen is available for the panorama OSD.");
        Width = screen.WorkingArea.Width / (2d * screen.Scaling);
        Position = new PixelPoint(screen.WorkingArea.X + (int)Math.Round(screen.WorkingArea.Width / 4d),
            screen.WorkingArea.Y + (int)Math.Round(12 * screen.Scaling));
        _panorama.Update(frequency, frame, history, levels);
        if (!IsVisible)
            Show();
    }

    protected override void OnClosed(EventArgs e)
    {
        _panorama.ReleaseBitmap();
        base.OnClosed(e);
    }
}

internal sealed class HamBandPanoramaControl : Control
{
    private long? _frequency;
    private PanoramaSpectrumFrame? _frame;
    private IReadOnlyList<OsdWaterfallLine> _history = [];
    private SdrWaterfallLevels? _levels;
    private WriteableBitmap? _bitmap;
    private readonly SdrConnectWaterfallRasterCache _sdrConnectRaster = new();
    internal double LastRenderMilliseconds { get; private set; }
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.Parse("#C5D0DC"));
    private static readonly Pen SpectrumPen = new(new SolidColorBrush(Color.Parse("#8ECFF5")), 1);
    private static readonly Pen CursorPen = new(new SolidColorBrush(Color.Parse("#FFDB60")), 1.5);

    internal void ReleaseBitmap()
    {
        _bitmap?.Dispose();
        _bitmap = null;
    }

    internal void Update(long? frequency, PanoramaSpectrumFrame? frame,
        IReadOnlyList<OsdWaterfallLine> history, SdrWaterfallLevels levels)
    {
        _frequency = frequency;
        _frame = frame;
        _history = history;
        _levels = levels;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width < 2 || height < 80)
            return;
        var frequencyText = _frequency is long frequency
            ? (frequency / 1_000_000d).ToString("0.000000", CultureInfo.InvariantCulture) + " MHz"
            : "—";
        var range = _frequency is long hz && _frame is { } frame
            ? HamBandPanorama.GetRange(hz, frame.LowerEdgeHz, frame.UpperEdgeHz)
            : null;
        DrawText(context, range is { } r ? $"{r.Band}   {frequencyText}" : frequencyText, 0, 0);
        if (range is not { } current || _frame is not { } currentFrame || _levels is null)
        {
            DrawText(context, LanguageService.IsEnglish ? "No current SDR data or HAM band" : "Brak aktualnych danych SDR lub pasma HAM", 0, 42);
            return;
        }

        var top = 23d;
        var spectrumHeight = (height - 43) * 0.45;
        var waterfallTop = top + spectrumHeight;
        var waterfallHeight = height - waterfallTop - 18;
        var pixels = Math.Max(1, (int)Math.Ceiling(width * (TopLevel.GetTopLevel(this)?.RenderScaling ?? 1)));
        DrawSpectrum(context, currentFrame, current, pixels, width, top, spectrumHeight, _levels);
        DrawWaterfall(context, current, pixels, width, waterfallTop, waterfallHeight, _history, _levels);
        if (HamBandPanorama.CursorPosition(current, _frequency!.Value) is double cursor)
        {
            var x = cursor * width;
            context.DrawLine(CursorPen, new Point(x, top), new Point(x, waterfallTop + waterfallHeight));
        }
        for (var i = 0; i <= 4; i++)
        {
            var text = ((current.StartHz + (current.EndHz - current.StartHz) * i / 4) / 1_000_000d)
                .ToString(current.EndHz - current.StartHz < 10_000 ? "0.000000" : "0.000", CultureInfo.InvariantCulture);
            var formatted = Format(text);
            var x = Math.Clamp(width * i / 4 - formatted.Width / 2, 0, Math.Max(0, width - formatted.Width));
            context.DrawText(formatted, new Point(x, height - 15));
        }
    }

    private static void DrawSpectrum(DrawingContext context, PanoramaSpectrumFrame frame, PanoramaRange range,
        int pixels, double width, double top, double height, SdrWaterfallLevels levels)
    {
        var samples = HamBandPanorama.MaxResample(frame, range, pixels);
        var previous = new Point(0, top + height * (1 - levels.NormalizeIntensity(samples[0]) / 255d));
        for (var i = 1; i < samples.Length; i++)
        {
            var next = new Point(width * i / (samples.Length - 1d),
                top + height * (1 - levels.NormalizeIntensity(samples[i]) / 255d));
            context.DrawLine(SpectrumPen, previous, next);
            previous = next;
        }
    }

    private void DrawWaterfall(DrawingContext context, PanoramaRange range, int pixels,
        double width, double top, double height, IReadOnlyList<OsdWaterfallLine> history, SdrWaterfallLevels levels)
    {
        var started = levels.IsSdrConnect ? Stopwatch.GetTimestamp() : 0;
        var rows = Math.Max(1, (int)Math.Ceiling(height));
        var data = levels.IsSdrConnect
            ? _sdrConnectRaster.Render(history, range, pixels, rows, levels.GetWaterfallPalette())
            : HamBandPanorama.WaterfallPixels(history, range, pixels, rows, levels.GetWaterfallPalette());
        if (_bitmap is null || _bitmap.PixelSize.Width != pixels || _bitmap.PixelSize.Height != rows)
        {
            _bitmap?.Dispose();
            _bitmap = new WriteableBitmap(new PixelSize(pixels, rows), new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
        }
        using (var buffer = _bitmap.Lock())
            for (var y = 0; y < rows; y++)
                Marshal.Copy(data, y * pixels * 4, IntPtr.Add(buffer.Address, y * buffer.RowBytes), pixels * 4);
        context.DrawImage(_bitmap, new Rect(0, 0, pixels, rows), new Rect(0, top, width, height));
        if (started != 0)
            LastRenderMilliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
    }

    private static FormattedText Format(string text) => new(text, CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight, Typeface.Default, 11, TextBrush);

    private static void DrawText(DrawingContext context, string text, double x, double y) =>
        context.DrawText(Format(text), new Point(x, y));
}
