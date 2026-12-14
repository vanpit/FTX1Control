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
    private readonly LowLevelMouseProc _mouseHookProc;
    private IntPtr _mouseHook;
    private bool _rx2Enabled;
    private bool _swallowRightButton;
    private bool _swallowCloseButton;
    private double _screenScaling = 1;
    internal double LastRenderMilliseconds => _panorama.LastRenderMilliseconds;
    internal PixelRect PixelBounds => new(Position,
        new PixelSize((int)Math.Ceiling(Width * _screenScaling),
            (int)Math.Ceiling(Height * _screenScaling)));
    internal event Action<long>? Rx2TuneRequested;
    internal event Action? Rx2StopRequested;

    internal HamBandPanoramaWindow()
    {
        _mouseHookProc = OnMouseHook;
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
        _panorama.Rx2TuneRequested += frequency => Rx2TuneRequested?.Invoke(frequency);
        _panorama.Rx2StopRequested += () => Rx2StopRequested?.Invoke();
        PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty)
                RefreshMouseHook();
        };
        Closed += (_, _) => RemoveMouseHook();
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
        IReadOnlyList<OsdWaterfallLine> history, SdrWaterfallLevels levels,
        bool rx2Enabled = false, SdrConnectRx2Snapshot rx2 = default)
    {
        var screen = tuning.Screens.ScreenFromPoint(tuning.Position)
            ?? tuning.Screens.ScreenFromWindow(tuning)
            ?? tuning.Screens.Primary
            ?? throw new InvalidOperationException("No screen is available for the panorama OSD.");
        _screenScaling = screen.Scaling;
        Width = screen.WorkingArea.Width / (2d * screen.Scaling);
        Position = new PixelPoint(screen.WorkingArea.X + (int)Math.Round(screen.WorkingArea.Width / 4d),
            screen.WorkingArea.Y + (int)Math.Round(12 * screen.Scaling));
        _rx2Enabled = rx2Enabled;
        _panorama.Update(frequency, frame, history, levels, rx2Enabled, rx2);
        if (!IsVisible)
            Show();
        RefreshMouseHook();
    }

    private void RefreshMouseHook()
    {
        if (!_rx2Enabled || !IsVisible)
        {
            RemoveMouseHook();
            return;
        }
        if (_mouseHook != IntPtr.Zero)
            return;
        _mouseHook = SetWindowsHookEx(WhMouseLl, _mouseHookProc, IntPtr.Zero, 0);
        if (_mouseHook == IntPtr.Zero)
        {
            var error = Marshal.GetLastWin32Error();
            throw new Win32Exception(error, "Unable to enable RX2 panorama mouse interaction.");
        }
    }

    private IntPtr OnMouseHook(int code, IntPtr message, IntPtr data)
    {
        if (code >= 0 && _rx2Enabled && IsVisible)
        {
            var mouse = Marshal.PtrToStructure<MouseHookData>(data);
            var screenWidth = Width * _screenScaling;
            var screenHeight = Height * _screenScaling;
            if (mouse.X < Position.X || mouse.X >= Position.X + screenWidth
                || mouse.Y < Position.Y || mouse.Y >= Position.Y + screenHeight)
                return CallNextHookEx(_mouseHook, code, message, data);
            var point = new Point((mouse.X - Position.X) / _screenScaling - 13,
                (mouse.Y - Position.Y) / _screenScaling - 9);
            var eventType = message.ToInt32();
            if (eventType == WmMouseMove)
                _panorama.UpdateTooltip(point);
            else if (eventType == WmRightButtonDown)
            {
                _swallowRightButton = _panorama.CanHandleRx2Tune(point);
                if (_swallowRightButton)
                    return new IntPtr(1);
            }
            else if (eventType == WmRightButtonUp && _swallowRightButton)
            {
                _swallowRightButton = false;
                _panorama.TryHandleRx2Tune(point);
                return new IntPtr(1);
            }
            else if (eventType == WmLeftButtonDown)
            {
                _swallowCloseButton = _panorama.CanHandleRx2Stop(point);
                if (_swallowCloseButton)
                    return new IntPtr(1);
            }
            else if (eventType == WmLeftButtonUp && _swallowCloseButton)
            {
                _swallowCloseButton = false;
                _panorama.TryHandleRx2Stop(point);
                return new IntPtr(1);
            }
        }
        return CallNextHookEx(_mouseHook, code, message, data);
    }

    private void RemoveMouseHook()
    {
        if (_mouseHook == IntPtr.Zero)
            return;
        if (!UnhookWindowsHookEx(_mouseHook))
            Trace.TraceError($"Unable to remove RX2 panorama mouse hook: Win32 error {Marshal.GetLastWin32Error()}.");
        _mouseHook = IntPtr.Zero;
    }

    private const int WhMouseLl = 14;
    private const int WmMouseMove = 0x0200;
    private const int WmLeftButtonDown = 0x0201;
    private const int WmLeftButtonUp = 0x0202;
    private const int WmRightButtonDown = 0x0204;
    private const int WmRightButtonUp = 0x0205;
    private delegate IntPtr LowLevelMouseProc(int code, IntPtr message, IntPtr data);
    [StructLayout(LayoutKind.Sequential)]
    private struct MouseHookData
    {
        internal int X;
        internal int Y;
        internal uint MouseData;
        internal uint Flags;
        internal uint Time;
        internal IntPtr ExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookEx(int hookId, LowLevelMouseProc callback,
        IntPtr module, uint threadId);
    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr message, IntPtr data);
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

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
    private WriteableBitmap? _bitmap;
    private readonly SdrConnectWaterfallRasterCache _sdrConnectRaster = new();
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

    internal event Action<long>? Rx2TuneRequested;
    internal event Action? Rx2StopRequested;

    internal void ReleaseBitmap()
    {
        _bitmap?.Dispose();
        _bitmap = null;
    }

    internal void Update(long? frequency, PanoramaSpectrumFrame? frame,
        IReadOnlyList<OsdWaterfallLine> history, SdrWaterfallLevels levels,
        bool rx2Enabled, SdrConnectRx2Snapshot rx2)
    {
        _frequency = frequency;
        _frame = frame;
        _history = history;
        _levels = levels;
        _rx2Enabled = rx2Enabled;
        _rx2 = rx2;
        if (rx2Enabled && rx2.Active)
            ToolTip.SetTip(this, $"{rx2.FrequencyHz.ToString("N0", CultureInfo.InvariantCulture)} Hz • "
                + $"{ModeLabel(rx2.Mode)} • {MuteReasonLabel(rx2.MuteReason)}");
        else
        {
            ToolTip.SetTip(this, null);
            SetTooltipOpen(false);
        }
        InvalidateVisual();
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
        if (_rx2Enabled && e.GetCurrentPoint(this).Properties.IsRightButtonPressed
            && TryMapClickToFrequency(e.GetPosition(this), Bounds.Width, Bounds.Height,
                _frame, _frequency, out var frequency))
        {
            Rx2TuneRequested?.Invoke(frequency);
            e.Handled = true;
            return;
        }
        base.OnPointerPressed(e);
    }

    internal static bool TryMapClickToFrequency(Point position, double width, double height,
        PanoramaSpectrumFrame? frame, long? centerFrequencyHz, out long frequencyHz)
    {
        frequencyHz = 0;
        if (frame is not { } currentFrame || centerFrequencyHz is not long center
            || width <= 0 || position.X < 0 || position.X > width
            || position.Y < SpectrumTop || position.Y > height - 15)
            return false;
        var range = HamBandPanorama.GetRange(center, currentFrame.LowerEdgeHz, currentFrame.UpperEdgeHz);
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

    internal void UpdateTooltip(Point position)
    {
        if (!_rx2Enabled || !_rx2.Active || _frame is not { } currentFrame
            || _frequency is not long center || Bounds.Width <= 0)
        {
            SetTooltipOpen(false);
            return;
        }
        var range = HamBandPanorama.GetRange(center, currentFrame.LowerEdgeHz, currentFrame.UpperEdgeHz);
        var markerX = range is { } visible
            ? (double)(_rx2.FrequencyHz - visible.StartHz) / (visible.EndHz - visible.StartHz) * Bounds.Width
            : double.NaN;
        var overMarker = double.IsFinite(markerX) && Math.Abs(position.X - markerX) <= 8
            && position.Y >= SpectrumTop && position.Y <= Bounds.Height - 15;
        SetTooltipOpen(overMarker);
    }

    private void SetTooltipOpen(bool open)
    {
        if (_tooltipOpen == open)
            return;
        _tooltipOpen = open;
        ToolTip.SetIsOpen(this, open);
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
        var outOfHamBand = _frequency is long currentFrequency
            && !IaruRegion1BandPlan.IsAmateurFrequency(currentFrequency);
        var range = _frequency is long hz && _frame is { } frame
            ? HamBandPanorama.GetRange(hz, frame.LowerEdgeHz, frame.UpperEdgeHz)
            : null;
        var heading = outOfHamBand
            ? $"OUT OF HAM BAND   {frequencyText}"
            : range is { } r ? $"{r.Band}   {frequencyText}" : frequencyText;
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
        DrawSpectrum(context, currentFrame, current, pixels, width, top, spectrumHeight, _levels);
        DrawWaterfall(context, current, pixels, width, waterfallTop, waterfallHeight, _history, _levels);
        foreach (var boundary in IaruRegion1BandPlan.GetVisibleAmateurBandBoundaries(current.StartHz, current.EndHz))
        {
            var x = (boundary - current.StartHz) / (current.EndHz - current.StartHz) * width;
            context.DrawLine(HamBandBoundaryPen, new Point(x, top), new Point(x, waterfallTop + waterfallHeight));
        }
        if (HamBandPanorama.CursorPosition(current, _frequency!.Value) is double cursor)
        {
            var x = cursor * width;
            context.DrawLine(CursorPen, new Point(x, top), new Point(x, waterfallTop + waterfallHeight));
        }
        DrawRx2Marker(context, current, width, top, waterfallTop + waterfallHeight);
        for (var i = 0; i <= 4; i++)
        {
            var text = ((current.StartHz + (current.EndHz - current.StartHz) * i / 4) / 1_000_000d)
                .ToString(current.EndHz - current.StartHz < 10_000 ? "0.000000" : "0.000", CultureInfo.InvariantCulture);
            var formatted = Format(text);
            var x = Math.Clamp(width * i / 4 - formatted.Width / 2, 0, Math.Max(0, width - formatted.Width));
            context.DrawText(formatted, new Point(x, height - 15));
        }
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

    private static FormattedText Format(string text, IBrush? brush = null) => new(text, CultureInfo.CurrentCulture,
        FlowDirection.LeftToRight, Typeface.Default, 11, brush ?? TextBrush);

    private static void DrawText(DrawingContext context, string text, double x, double y, IBrush? brush = null) =>
        context.DrawText(Format(text, brush), new Point(x, y));
}
