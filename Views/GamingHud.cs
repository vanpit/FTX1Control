using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using static FTX1Control.Views.GamingArt;

namespace FTX1Control.Views;

internal sealed class GamingHud : IDisposable
{
    internal readonly GamingPanel Top = new(true);
    internal readonly GamingPanel Bottom = new(false);
    internal readonly GamingVisibilityPin VisibilityPin = new();
    internal readonly GamingBands Bands = new();
    internal readonly GamingPinPad PinPad = new();
    internal readonly GamingRadio Radio = new();
    internal readonly GamingDsp Dsp = new();
    internal readonly SpectrumControl Audio = new() { Palette = GamingTheme.Classic };
    internal readonly GamingPlot Full = new(false), Zoom = new(true);
    private readonly DispatcherTimer _animation = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private long _last, _flash;
    private bool _full, _bottom, _compact;
    private double _expansion;
    internal event Action<bool>? Hover;
    internal event Action? Pin;
    internal event Action<int>? Brightness;
    internal bool Inside => Top.IsPointerOver || Bottom.IsPointerOver;
    internal bool Animating => _animation.IsEnabled;

    internal int GlowIntensity
    {
        set => Top.GlowIntensity = Bottom.GlowIntensity = value;
    }

    private GamingGlassOpacity? _glass;
    private bool _adjusting;

    internal void SetTheme(GamingTheme theme, int idle, int active)
    {
        if (!ReferenceEquals(Audio.Palette, theme))
        {
            Top.Shell.Palette = Bottom.Shell.Palette = theme;
            VisibilityPin.Palette = Bands.Palette = theme;
            Audio.Palette = theme;
            Top.Glass.IsVisible = Bottom.Glass.IsVisible = theme.Glass != null;
            Radio.Shadow = Dsp.Shadow = theme.Glass != null;
            Radio.InvalidateVisual();
            Dsp.InvalidateVisual();
            Full.SetPalette(theme);
            Zoom.SetPalette(theme);
            PinPad.SetBackplate(theme.Backplate);
            Top.Shell.InvalidateVisual();
            Bottom.Shell.InvalidateVisual();
            VisibilityPin.InvalidateVisual();
            Bands.InvalidateVisual();
            Audio.InvalidateVisual();
            _glass?.Stop();
            _glass = theme.Glass == null ? null : new(Top, Bottom);
            UpdateGlass(_bottom ? Radio.Data : null);
        }
        _glass?.Configure(idle, active);
    }

    internal void Activity() => _glass?.Activity();

    private void UpdateGlass(GamingReadout? data)
    {
        bool showRadio = _glass == null || !PinPad.IsVisible;
        if (Radio.IsVisible != showRadio) Radio.IsVisible = showRadio;
        if (_glass == null) return;
        bool tx = data is { Tx: true, PostTx: false };
        bool alarm = data is { Alert: true } or { Tx: true, Meters.Critical: true } or { Tx: true, Meters.AlarmHeld: true };
        bool hold = _adjusting || PinPad.IsVisible || tx || alarm || data is { Tune: true };
        _glass.Hold(hold, alarm ? 95 : tx ? 85 : 0);
    }

    internal GamingHud()
    {
        Top.Body.Children.Add(Bands);
        Top.Body.Children.Add(VisibilityPin);
        VisibilityPin.Click += () => Pin?.Invoke();
        Top.Body.Children.Add(Full);
        Bottom.Body.Children.Add(Radio);
        Bottom.Body.Children.Add(Zoom);
        Bottom.Body.Children.Add(Audio);
        Bottom.Body.Children.Add(Dsp);
        Bottom.Body.Children.Add(PinPad);
        PinPad.EditRequested += BeginEditing;
        Bottom.Deactivated += (_, _) =>
        {
            if (PinPad.Editing) PinPad.SetEditing(false);
            Bottom.EndInput(restore: false);
        };
        PinPad.Finished += EndEditing;
        Top.Layout = (w, h) =>
        {
            double b = Math.Min(w * .29, Math.Max(166, h * 2.7));
            Place(Bands, 0, 0, b, h);
            double pin = Math.Min(w * .09, h * .88);
            Place(Full, b + 16, 0, w - b - pin - 32, h);
            Place(VisibilityPin, w - pin, 0, pin, h);
        };
        Bottom.Layout = (w, h) =>
        {
            Place(PinPad, 0, 0, _compact ? w : w * .283, h);
            Place(Radio, 0, 0, _compact ? w : w * .283, h);
            Place(Zoom, w * .295, 0, w * .41, h);
            Place(Audio, w * .717, 0, w * .283, h * .74);
            Place(Dsp, w * .717, h * .755, w * .283, h * .245);
        };
        foreach (var panel in new[] { Top, Bottom })
        {
            panel.AddHandler(Control.PointerPressedEvent, (_, _) => Activity(), Avalonia.Interactivity.RoutingStrategies.Tunnel);
            panel.AddHandler(Control.KeyDownEvent, (_, _) => Activity(), Avalonia.Interactivity.RoutingStrategies.Tunnel);
            panel.PointerEntered += (_, _) => Hover?.Invoke(true);
            panel.PointerExited += (_, _) => Hover?.Invoke(Inside);
            panel.PointerWheelChanged += (_, e) =>
            {
                Activity();
                Brightness?.Invoke(Math.Sign(e.Delta.Y));
            };
        }
        Radio.PointerPressed += (_, e) =>
        {
            if (_full && e.GetCurrentPoint(Radio).Properties.IsLeftButtonPressed) Pin?.Invoke();
        };
        Top.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.IsVisibleProperty && !Top.IsVisible) Full.Plot.ReleaseBitmap();
        };
        Bottom.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.IsVisibleProperty && !Bottom.IsVisible) Zoom.Plot.ReleaseBitmap();
        };
        _animation.Tick += (_, _) => Tick();
    }

    private static void Place(Control view, double x, double y, double w, double h)
    {
        Canvas.SetLeft(view, x);
        Canvas.SetTop(view, y);
        view.Width = Math.Max(1, w);
        view.Height = Math.Max(1, h);
    }

    internal void BeginEditing()
    {
        if (PinPad.IsVisible && PinPad.Draft != null && Bottom.BeginInput()) PinPad.SetEditing(true);
    }

    private void EndEditing()
    {
        if (PinPad.Editing) PinPad.SetEditing(false);
        Bottom.EndInput();
    }

    internal void UpdateMeters(GamingTxMeters meters)
    {
        if (Radio.Data is not { Tx: true, PostTx: false } current || current.Meters == meters) return;
        Radio.Data = current with { Meters = meters };
        if (current.Meters.Critical != meters.Critical || current.Meters.AlarmHeld != meters.AlarmHeld)
            UpdateGlass(Radio.Data);
        Radio.InvalidateVisual();
    }

    internal void Present(bool full, GamingReadout? data, bool adjusting = false)
    {
        if (data is not null && Radio.Data != data)
        {
            if (Radio.Data?.Value != data.Value || Radio.Data?.Name != data.Name)
                _flash = Stopwatch.GetTimestamp();
            if (VisibilityPin.Pinned != data.Pinned)
            {
                VisibilityPin.Pinned = data.Pinned;
                VisibilityPin.InvalidateVisual();
            }
            Radio.Data = data;
            Radio.InvalidateVisual();
            Bottom.Shell.Accent = data.Accent;
        }
        bool bottom = data != null;
        if (PinPad.Editing && data is not { Tx: false, Tune: false, Alert: false }) EndEditing();
        PinPad.IsVisible = PinPad.Draft != null && data is { Tx: false, Tune: false, Alert: false };
        Bottom.PassThrough(!PinPad.IsVisible);
        _adjusting = adjusting || !full && data != null;
        if (bottom) UpdateGlass(data);
        bool critical = data is { Tx: true } or { Tune: true } or { Alert: true };
        if (bottom && (!Bottom.IsVisible || full || _compact))
        {
            if (!Bottom.IsVisible) _expansion = full ? 1 : 0;
            Configure(!full, critical || PinPad.IsVisible);
            Bottom.Open();
        }
        if (full) Top.Open();
        _full = full;
        _bottom = bottom;
        if (critical && Bottom.Progress != 1) Bottom.Move(1);
        if (!_animation.IsEnabled && (Top.Progress != (full ? 1 : 0) || Bottom.Progress != (bottom ? 1 : 0)
            || bottom && (_flash != 0 || _expansion != (full ? 1 : 0))))
        {
            _last = Stopwatch.GetTimestamp();
            _animation.Start();
        }
    }

    private void Configure(bool compact, bool critical)
    {
        if (compact && !_compact) Zoom.Plot.ReleaseBitmap();
        _compact = compact;
        Radio.AdjustmentOnly = compact && !critical;
        Zoom.IsVisible = Audio.IsVisible = Dsp.IsVisible = !compact;
        Bottom.SetKind(compact ? critical ? 2 : 1 : 0, _expansion);
    }

    private void Tick()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = Stopwatch.GetElapsedTime(_last, now).TotalMilliseconds;
        _last = now;
        Top.Advance(_full, dt);
        Bottom.Advance(_bottom, dt);
        if (_bottom)
        {
            _expansion = Math.Clamp(_expansion + (_full ? dt / 220 : -dt / 165), 0, 1);
            if (!_full && _expansion == 0 && !_compact)
                Configure(true, PinPad.IsVisible || Radio.Data is { Tx: true } or { Tune: true } or { Alert: true });
            if (!_compact)
            {
                double k = 1 - Math.Pow(1 - _expansion, 3);
                Bottom.Reveal(k);
                Zoom.Opacity = Audio.Opacity = Dsp.Opacity = k;
            }
        }
        if (_flash != 0)
        {
            Radio.Flash = Math.Max(0, 1 - Stopwatch.GetElapsedTime(_flash, now).TotalMilliseconds / 220);
            if (Radio.Flash == 0) _flash = 0;
            Radio.InvalidateVisual();
        }
        if (Top.Progress == (_full ? 1 : 0) && Bottom.Progress == (_bottom ? 1 : 0)
            && (!_bottom || _expansion == (_full ? 1 : 0)) && _flash == 0)
        {
            _animation.Stop();
            if (!_bottom && !_full) _glass?.Stop();
        }
    }

    public void Dispose()
    {
        _animation.Stop();
        _glass?.Stop();
        EndEditing();
        Top.Close();
        Bottom.Close();
        Full.Plot.ReleaseBitmap();
        Zoom.Plot.ReleaseBitmap();
    }
}

internal sealed class GamingPanel : Window
{
    private readonly bool _top;
    private readonly TranslateTransform _slide = new();
    private readonly Grid _root = new();
    private readonly RectangleGeometry _clip = new();
    internal readonly Canvas Body = new();
    internal readonly GamingShell Shell;
    internal readonly GamingGlass Glass;
    internal Action<double, double>? Layout;
    internal double Progress { get; private set; }
    private int _kind;
    private double _offset;
    private readonly TranslateTransform _expand = new();
    private readonly int[] _outline = new int[16];
    internal GamingGlow? Glow { get; private set; }
    private int _intensity = 35;
    private bool _clipSlide;
    private int _glowRadius;
    internal int GlowIntensity
    {
        set
        {
            _intensity = Math.Clamp(value, 0, 100);
            if (_intensity == 0) ReleaseGlow();
            else UpdateGlow();
        }
    }

    private void ReleaseGlow()
    {
        Glow?.Dispose();
        Glow = null;
    }

    private void UpdateGlow()
    {
        if (_intensity == 0 || !IsVisible || Progress <= 0 || _region.Height <= Math.Abs(_region.Slide))
        {
            Glow?.Hide();
            return;
        }
        if (TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle) return;
        Glow ??= new GamingGlow(_top);
        Glow.Update(handle.Handle, Position, _region.Width, _region.Height, _region.Slide,
            _region.Crop, _glowRadius, _clipSlide, _outline, ((ISolidColorBrush)Shell.Accent).Color, _intensity);
    }

    private bool _passThrough = true;
    private const int NoActivate = 0x08000000;
    private nint _previousForeground;
    private bool _inputActive;
    private (int Width, int Height, int Slide, int Crop) _region;
    private bool _opening;
    private double _start, _elapsed;

    internal GamingPanel(bool top)
    {
        _top = top;
        Shell = new(top);
        Shell.AccentChanged += UpdateGlow;
        Win32Properties.AddWindowStylesCallback(this, (style, ex) =>
        {
            long extended = SsbAcquisitionOsdWindow.GetInteractiveExtendedStyle(ex);
            if (_passThrough) extended |= EncoderOsdWindow.WsExTransparentStyle;
            return (style, (uint)extended);
        });
        Win32Properties.AddWndProcHookCallback(this,
            (nint hwnd, uint msg, nint wp, nint lp, ref bool handled) =>
            {
                if (msg == 0x21 && !_inputActive) { handled = true; return 3; }
                return 0;
            });
        WindowDecorations = WindowDecorations.None;
        CanResize = ShowInTaskbar = ShowActivated = Focusable = false;
        Topmost = true;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        WindowStartupLocation = WindowStartupLocation.Manual;
        Glass = new(Shell) { IsVisible = false, IsHitTestVisible = false };
        _root.Children.Add(Glass);
        _root.Children.Add(Shell);
        Body.RenderTransform = _expand;
        _root.Children.Add(Body);
        _root.RenderTransform = _slide;
        _root.Clip = _clip;
        Content = _root;
        ScalingChanged += (_, _) => Dock();
        Screens.Changed += ScreenChanged;
        Closed += (_, _) =>
        {
            Screens.Changed -= ScreenChanged;
            ReleaseGlow();
        };
    }

    private void ScreenChanged(object? sender, EventArgs e) => Dock();
    internal static Size Dimensions(bool top, int kind, PixelRect screen, double scale)
    {
        double w = screen.Width / scale, h = screen.Height / scale;
        double height = Math.Max(top ? 110 : 132, h * (top ? .10 : .118));
        double width = Math.Min(w * .96, Math.Max(top ? 960 : 1100, h * (top ? 2.22 : 1.63)));
        if (kind != 0) width = Math.Min(w * .93, Math.Max(375, height * (kind == 1 ? 2.85 : 3.8)));
        return new Size(Math.Round(width), Math.Round(kind == 1 ? height * .49 : height));
    }

    internal void SetKind(int kind, double expansion)
    {
        if (_kind == kind) return;
        _kind = kind;
        if (IsVisible) Dock(kind == 0 ? 1 - Math.Pow(1 - expansion, 3) : 1);
    }

    internal void Open()
    {
        if (IsVisible) return;
        Dock();
        Show();
        Dock();
    }

    private void Dock(double reveal = 1)
    {
        if (Screens.Primary is not { } screen) return;
        var bounds = screen.Bounds;
        _glowRadius = Math.Clamp((int)Math.Round(bounds.Height * .014), 14, 36);
        _clipSlide = false;
        foreach (var other in Screens.All)
            if (other.Bounds.Right > bounds.X && other.Bounds.X < bounds.Right
                && (_top ? other.Bounds.Y < bounds.Y : other.Bounds.Bottom > bounds.Bottom))
                _clipSlide = true;
        double scale = screen.Scaling;
        var size = Dimensions(_top, _kind, bounds, scale);
        Width = size.Width;
        Height = size.Height;
        Position = new PixelPoint(bounds.X + (bounds.Width - (int)Math.Round(Width * scale)) / 2,
            _top ? bounds.Y : bounds.Bottom - (int)Math.Round(Height * scale));
        double pad = GamingShell.Inset(Width, Height) + 6;
        Body.Margin = new Thickness(pad, 6, pad, 6);
        Layout?.Invoke(Width - 2 * pad, Height - 12);
        _region = default;
        _slide.Y = (_top ? -1 : 1) * Height * (1 - Progress);
        Reveal(reveal);
        Move(Progress);
    }

    internal void Reveal(double k)
    {
        double width = Math.Min(Width, Height * 3.8);
        _offset = (Width - width) * (1 - k) * .5;
        _clip.Rect = new Rect(_offset, 0, Width - 2 * _offset, Height);
        UpdateRegion();
        if (!_top) _expand.X = _offset;
    }

    internal void Advance(bool open, double dt)
    {
        if (!IsVisible) return;
        if (_opening != open)
        {
            _opening = open;
            _start = Progress;
            _elapsed = 0;
        }
        _elapsed += dt;
        double t = Math.Min(1, _elapsed / (open ? 220 : 165));
        Move(open ? 1 - (1 - _start) * Math.Pow(1 - t, 3) : _start * (1 - t * t * t));
        if (!open && Progress == 0) Hide();
    }

    internal void Move(double value)
    {
        Progress = value;
        _slide.Y = (_top ? -1 : 1) * Height * (1 - value);
        Body.Opacity = .55 + .45 * value;
        if (value == 1 && !_opening) { _opening = true; _start = 1; }
        UpdateRegion();
    }

    internal bool BeginInput()
    {
        if (_top || !IsVisible || _inputActive) return false;
        var hwnd = TryGetPlatformHandle() is { HandleDescriptor: "HWND" } handle ? handle.Handle : 0;
        _previousForeground = hwnd != 0 ? GetForegroundWindow() : 0;
        _inputActive = true;
        Focusable = true;
        if (hwnd != 0) SetWindowLongW(hwnd, -20, GetWindowLongW(hwnd, -20) & ~NoActivate);
        Activate();
        if (hwnd != 0 && GetForegroundWindow() != hwnd)
        {
            if (GetForegroundWindow() == _previousForeground && !SetForegroundWindow(hwnd))
                TryActivateInput(hwnd, _previousForeground);
            if (GetForegroundWindow() != hwnd) { EndInput(); return false; }
        }
        EncoderKeyboardStateTracker.SetGamingEditorActive(true);
        return true;
    }

    // Same foreground fallback as the classic callsign editor, scoped to this click.
    private static void TryActivateInput(nint hwnd, nint previous)
    {
        if (previous == 0 || previous != GetForegroundWindow() || IsHungAppWindow(previous) || IsHungAppWindow(hwnd)) return;
        var source = GetWindowThreadProcessId(previous, out _);
        var target = GetWindowThreadProcessId(hwnd, out _);
        if (source == 0 || target == 0 || source == target || !AttachThreadInput(target, source, true)) return;
        try
        {
            if (GetForegroundWindow() == previous && IsWindow(hwnd)) SetForegroundWindow(hwnd);
        }
        finally { AttachThreadInput(target, source, false); }
    }

    [DllImport("user32")] private static extern bool IsHungAppWindow(nint hwnd);
    [DllImport("user32")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32")] private static extern bool AttachThreadInput(uint target, uint source, bool attach);

    internal void EndInput(bool restore = true)
    {
        if (!_inputActive) return;
        _inputActive = false;
        EncoderKeyboardStateTracker.SetGamingEditorActive(false);
        var previous = _previousForeground;
        _previousForeground = 0;
        if (TryGetPlatformHandle() is { HandleDescriptor: "HWND" } handle)
        {
            var hwnd = handle.Handle;
            // Hand foreground back before changing activation styles. Never override Alt+Tab.
            if (restore && previous != 0 && previous != hwnd && IsWindow(previous)
                && GetForegroundWindow() == hwnd && !SetForegroundWindow(previous))
                TryActivateInput(previous, hwnd);
            SetWindowLongW(hwnd, -20, GetWindowLongW(hwnd, -20) | NoActivate);
        }
        Focusable = false;
    }

    [DllImport("user32")] private static extern nint GetForegroundWindow();
    [DllImport("user32")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32")] private static extern bool IsWindow(nint hwnd);

    internal void PassThrough(bool enabled)
    {
        if (_passThrough == enabled || TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle) return;
        int style = GetWindowLongW(handle.Handle, -20);
        const int transparent = (int)EncoderOsdWindow.WsExTransparentStyle;
        SetWindowLongW(handle.Handle, -20, enabled ? style | transparent : style & ~transparent);
        _passThrough = enabled;
    }

    // HTTRANSPARENT alone does not forward clicks across process boundaries.
    // Match the native window region to the animated shell, including the cut corners.
    private void UpdateRegion()
    {
        if (TryGetPlatformHandle() is not { HandleDescriptor: "HWND" } handle) return;
        int Px(double dip) => (int)Math.Round(dip * RenderScaling);
        int w = Px(Width), h = Px(Height), y = Px(_slide.Y), crop = Px(_offset);
        if (_region == (w, h, y, crop)) return;
        _region = (w, h, y, crop);
        int d = Px(GamingShell.Inset(Width, Height));
        void PointAt(int i, double x, double v)
        {
            _outline[2 * i] = Math.Clamp((int)Math.Round(x), crop, w - crop);
            _outline[2 * i + 1] = y + (int)Math.Round(_top ? v : h - v);
        }
        PointAt(0, 0, 0); PointAt(1, w, 0);
        PointAt(2, w - d * .22, h * .37); PointAt(3, w - d * .42, h * .37);
        PointAt(4, w - d * .9, h); PointAt(5, d * .9, h);
        PointAt(6, d * .42, h * .37); PointAt(7, d * .22, h * .37);
        var region = CreatePolygonRgn(_outline, 8, 1);
        if (region != 0 && SetWindowRgn(handle.Handle, region, true) == 0) DeleteObject(region);
        UpdateGlow();
    }

    [DllImport("gdi32")] private static extern nint CreatePolygonRgn(int[] points, int count, int mode);
    [DllImport("gdi32")] private static extern bool DeleteObject(nint handle);
    [DllImport("user32")] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("user32")] private static extern int GetWindowLongW(nint hwnd, int index);
    [DllImport("user32")] private static extern int SetWindowLongW(nint hwnd, int index, int style);

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _region = default;
        UpdateRegion();
    }
}

internal sealed class GamingPlot : Grid
{
    internal readonly HamBandPanoramaControl Plot;
    internal readonly GamingOverlay Overlay = new();
    internal void SetPalette(GamingTheme palette)
    {
        Background = Overlay.Backplate = palette.Plot;
        Plot.PlotStyle!.TransparentHint = palette.Glass != null;
        Overlay.InvalidateVisual();
        Plot.InvalidateVisual();
    }

    internal GamingPlot(bool local)
    {
        Background = Surface;
        ClipToBounds = true;
        Plot = new() { PlotStyle = new(local) };
        Plot.PlotStyle.Hint = Overlay.SetHint;
        Overlay.Plot = Plot;
        Plot.PlotStyle.RangePresented = Overlay.InvalidateVisual;
        var markers = new HamBandPanoramaMarkerControl(Plot);
        Plot.AttachMarkerLayer(markers);
        Children.Add(Plot);
        Children.Add(Overlay);
        Children.Add(markers);
        PointerMoved += (_, e) => Plot.UpdateTooltip(e.GetPosition(Plot));
        PointerExited += (_, _) => Plot.ClearHover();
        PointerPressed += (_, e) =>
        {
            if (e.Handled) return;
            var p = e.GetPosition(Plot);
            if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            {
                if (Overlay.Select(p) || Plot.TryHandleRx2Stop(p)) return;
                Plot.TryHandleSsbTune(p);
            }
            else if (e.GetCurrentPoint(this).Properties.IsRightButtonPressed && !Overlay.Select(p, true) && !local)
                Plot.TryHandleRx2Tune(p);
        };
    }
}

internal sealed class GamingOverlay : Control
{
    private static readonly IBrush Glass = Brush.Parse("#1938FFE3"), Filter = Brush.Parse("#40C2FF00");
    private static readonly Pen Outline = new(Cyan, 1.3);
    private PanoramaRange? _range, _zoom;
    private (double Left, double Right)? _pass;
    private IReadOnlyList<PinnedFrequencyViewModel>? _pins;
    internal IBrush Backplate = Surface;
    private string? _hint;
    internal void SetHint(string? text)
    {
        _hint = text?.Replace("\n", "   ");
        InvalidateVisual();
    }

    private long _center;
    internal GamingOverlay() => IsHitTestVisible = false;

    internal void Update(PanoramaRange? range, PanoramaRange? zoom, long center, EncoderOsdContent item,
        IReadOnlyList<PinnedFrequencyViewModel> pins)
    {
        var pass = SpectrumFilterMapping.GetRfPassbandOffsets(item.Filters, item.ModeCode);
        (double, double)? edges = pass is { } p ? (p.LeftHz, p.RightHz) : null;
        if (_range == range && _zoom == zoom && _pass == edges && _center == center && _pins == pins) return;
        (_range, _zoom, _center, _pass, _pins) = (range, zoom, center, edges, pins);
        InvalidateVisual();
    }

    internal HamBandPanoramaControl? Plot;
    private double X(double hz) => X(hz, Plot?.DisplayRange ?? _range);

    private double X(double hz, PanoramaRange? range) => range is { } r
        ? (hz - r.StartHz) / (r.EndHz - r.StartHz) * Bounds.Width : -100;
    internal bool Select(Point point, bool remove = false)
    {
        if (_pins is null || point.Y > 22) return false;
        foreach (var pin in _pins)
            if (Math.Abs(X(pin.FrequencyHz) - point.X) < 14)
            {
                var command = remove ? pin.RemoveCommand : pin.SelectCommand;
                if (command.CanExecute(null)) command.Execute(null);
                return true;
            }
        return false;
    }

    public override void Render(DrawingContext c)
    {
        if (_range == null) return;
        double h = Bounds.Height - 41;
        if (h <= 0) return;
        if (_zoom is { } z) c.DrawRectangle(Glass, Outline, new Rect(X(z.StartHz), 23, X(z.EndHz) - X(z.StartHz), h));
        if (_pass is { } p)
        {
            // Anchor the filter to the tuning controls, independent of raster completion.
            var left = X(_center + p.Left, _range);
            var right = X(_center + p.Right, _range);
            c.DrawRectangle(Filter, null, new Rect(left, 23, Math.Max(1, right - left), h));
        }
        if (_hint != null)
        {
            c.DrawRectangle(Backplate, null, new Rect(0, 0, Bounds.Width, 22));
            Label(c, _hint, 4, 11, Bounds.Width - 8, 13, Ice);
            return;
        }
        if (_pins is null) return;
        foreach (var pin in _pins)
        {
            double x = X(pin.FrequencyHz);
            if (x < 0 || x > Bounds.Width) continue;
            c.DrawLine(new Pen(Lime, 1), new(x, 18), new(x, 23 + h));
            Label(c, "◆ " + (string.IsNullOrEmpty(pin.CallSign) ? pin.Label : pin.CallSign), x - 5, 10, 90, 12, Lime);
        }
    }
}
