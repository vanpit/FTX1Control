using System;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using static FTX1Control.Views.GamingArt;

namespace FTX1Control.Views;

internal static class GamingArt
{
    internal static readonly IBrush Lime = Brush.Parse("#C2FF00"), Pink = Brush.Parse("#FF208D"),
        Ice = Brush.Parse("#F2FFFF"), Muted = Brush.Parse("#9AB8B6"), Surface = Brush.Parse("#091416"),
        Dark = Brush.Parse("#050B0C"), Red = Brush.Parse("#FF2038"), Amber = Brush.Parse("#FFB000"),
        Cyan = Brush.Parse("#38FFE3"), AudioFill = Brush.Parse("#4000EFAF"), Rail = Brush.Parse("#203336");
    private static readonly IBrush TextShadow = Brush.Parse("#C0070D20");
    private static readonly Typeface Face = new("Consolas", FontStyle.Normal, FontWeight.Bold);

    internal static void Label(DrawingContext c, string text, double x, double y, double width, double size,
        IBrush brush, bool center = false, bool shadow = false)
    {
        if (width <= 0 || text.Length == 0) return;
        var t = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Face, size, shadow ? TextShadow : brush);
        if (t.Width > width) t.SetFontSize(size * width / t.Width);
        var origin = new Point(x + (center ? (width - t.Width) / 2 : 0), y - t.Height / 2);
        if (shadow)
        {
            c.DrawText(t, origin + new Vector(1, 1));
            t.SetForegroundBrush(brush);
        }
        c.DrawText(t, origin);
    }

    internal static StreamGeometry Shape(params Point[] points)
    {
        var path = new StreamGeometry();
        using var g = path.Open();
        g.BeginFigure(points[0], true);
        for (var i = 1; i < points.Length; i++) g.LineTo(points[i]);
        g.EndFigure(true);
        return path;
    }

    internal static void Tag(DrawingContext c, Rect r, IBrush color)
    {
        var d = r.Height * .23;
        c.DrawGeometry(color, null, Shape(new(r.Left + d, r.Top), new(r.Right, r.Top),
            new(r.Right - d, r.Bottom), new(r.Left, r.Bottom)));
    }

    internal static void Meter(DrawingContext c, double x, double y, double w, double h, double ratio, IBrush color)
    {
        int count = Math.Clamp((int)(w / 6), 12, 56);
        double step = w / count;
        for (var i = 0; i < count; i++)
            c.DrawRectangle(i + .5 <= ratio * count ? color : Rail, null,
                new Rect(x + i * step, y - h / 2, step * .78, h));
    }
}

internal sealed class GamingPlotStyle(bool local)
{
    private static readonly uint[] WaterfallPalette = CreateWaterfallPalette();
    private SdrWaterfallLevels.RenderSnapshot? _original, _colored;

    internal SdrWaterfallLevels.RenderSnapshot Colorize(SdrWaterfallLevels.RenderSnapshot source)
    {
        if (ReferenceEquals(_original, source)) return _colored!;
        var colors = WaterfallPalette;
        if (source.Settings is null)
        {
            colors = new uint[WaterfallPalette.Length];
            for (int i = 0; i < colors.Length; i++)
                colors[i] = WaterfallPalette[source.Intensities[i]];
        }

        _original = source;
        return _colored = source with { Palette = colors };
    }

    private static uint[] CreateWaterfallPalette()
    {
        // Neon Overdrive stops use normalized intensity after the existing level mapping.
        ReadOnlySpan<(double Level, int R, int G, int B)> stops =
        [
            (0.00, 0x02, 0x04, 0x10),
            (0.10, 0x05, 0x08, 0x18),
            (0.20, 0x08, 0x0D, 0x24),
            (0.30, 0x10, 0x1B, 0x48),
            (0.40, 0x28, 0x55, 0xFF),
            (0.48, 0x00, 0xCC, 0xFF),
            (0.55, 0xA0, 0x20, 0xFF),
            (0.65, 0xFF, 0x00, 0xB8),
            (0.80, 0xFF, 0x65, 0xDB),
            (1.00, 0xFF, 0xFF, 0xFF),
        ];

        var colors = new uint[256];
        int segment = 0;
        for (int i = 0; i < colors.Length; i++)
        {
            double level = i / (double)(colors.Length - 1);
            if (level > stops[segment + 1].Level) segment++;
            var from = stops[segment];
            var to = stops[segment + 1];
            double t = (level - from.Level) / (to.Level - from.Level);
            uint r = (uint)Math.Round(from.R + (to.R - from.R) * t);
            uint g = (uint)Math.Round(from.G + (to.G - from.G) * t);
            uint b = (uint)Math.Round(from.B + (to.B - from.B) * t);
            colors[i] = 0xff000000u | r << 16 | g << 8 | b;
        }
        return colors;
    }

    internal bool TransparentHint { get; set; }
    internal Action<string?>? Hint { get; set; }
    internal Action? RangePresented { get; set; }
    internal bool Local => local;
    internal bool Absolute { get; set; }
    internal PanoramaRange? Range { get; set; }
    internal Pen Trace { get; } = new(Cyan, 1.2);
    internal Pen Carrier { get; } = new(Amber, 1.6);
    internal IBrush Marker => Pink;
    internal Pen MarkerPen { get; } = new(Pink, 1);
}

internal sealed class GamingShell(bool top) : Control
{
    internal event Action? AccentChanged;
    internal IBrush Accent
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            InvalidateVisual();
            AccentChanged?.Invoke();
        }
    } = Lime;
    internal GamingTheme Palette = GamingTheme.Classic;
    private Size _size;
    private StreamGeometry? _shell;
    private static readonly IBrush Rain = Brush.Parse("#2038FFE3");
    internal static double Inset(double w, double h) => Math.Min(w * .065, h * .54);
    private StreamGeometry Outline(Size size)
    {
        if (_size != size || _shell is null)
        {
            _size = size;
            double w = size.Width, h = size.Height, d = Inset(w, h);
            _shell = Shape(new(0, 0), new(w, 0), new(w - d * .22, h * .37), new(w - d * .42, h * .37),
                new(w - d * .9, h - 2), new(d * .9, h - 2), new(d * .42, h * .37), new(d * .22, h * .37));
        }
        return _shell;
    }

    private Matrix Orientation(double height) => top ? Matrix.Identity : new Matrix(1, 0, 0, -1, 0, height);

    internal void PaintGlass(DrawingContext c, Size size)
    {
        using var flip = c.PushTransform(Orientation(size.Height));
        c.DrawGeometry(Palette.Glass, null, Outline(size));
    }

    public override void Render(DrawingContext c)
    {
        double w = Bounds.Width, h = Bounds.Height, d = Inset(w, h);
        using var flip = c.PushTransform(Orientation(h));
        c.DrawGeometry(Palette.Backplate, new Pen(Rail, 2), Outline(Bounds.Size));
        var scan = new Pen(Brush.Parse("#0C9AB8B6"));
        var glow = new Pen(Brush.Parse(Accent == Red ? "#30FF2038" : Accent == Amber ? "#30FFB000" : "#30C2FF00"), 6);
        for (int side = 0; side < 2; side++)
        {
            using var mirror = c.PushTransform(side == 0 ? Matrix.Identity : new Matrix(-1, 0, 0, 1, w, 0));
            c.DrawLine(glow, new(d * .9, h - 3), new(w * .16, h - 3));
            for (double y = 2; y < h * .34; y += 4)
                c.DrawLine(scan, new(d * .22, y), new(d * .95, y));
            c.DrawLine(new Pen(Accent, 2.5), new(d * .56, h * .56), new(d * .9, h - 2));
            c.DrawLine(new Pen(Accent, 2.5), new(d * .9, h - 2), new(w * .16, h - 2));
            for (int i = 0; i < 4; i++)
                Tag(c, new Rect(d * (.28 + i * .15), h * .12, d * .14, h * .17), i == 0 ? Accent : Rail);
            for (int i = 0; i < 5; i++)
                for (int j = 0; j < 5 - i; j++)
                    Label(c, ((i * 13 + j * 7) % 10).ToString(), d * (.85 - i * .08), h * (.42 + j * .075), d * .08, h * .07, Rain);
        }
    }
}

internal sealed class GamingVisibilityPin : Control
{
    internal GamingTheme Palette = GamingTheme.Classic;
    private static readonly Geometry Icon = Geometry.Parse(
        "M 10,2 L 22,14 L 19,15 L 17,13 L 12,18 L 11,22 L 6,17 L 1,23 L 5,16 L 1,12 L 6,11 L 11,6 L 9,4 Z");
    private static readonly IBrush Idle = Brush.Parse("#64BDBB");
    private static readonly Pen Glow = new(Brush.Parse("#38C2FF00"), 3.5);
    internal bool Pinned;
    internal event Action? Click;

    internal GamingVisibilityPin()
    {
        PointerEntered += (_, _) => InvalidateVisual();
        PointerExited += (_, _) => InvalidateVisual();
        PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            Click?.Invoke();
        };
    }

    public override void Render(DrawingContext c)
    {
        var w = Bounds.Width;
        var h = Bounds.Height;
        var ink = Pinned ? Lime : IsPointerOver ? Cyan : Idle;
        c.DrawRectangle(Palette.Backplate, null, new Rect(Bounds.Size));
        Tag(c, new Rect(0, h * .12, w, h * .76), IsPointerOver ? Rail : Palette.Plot);
        var size = Math.Min(w * .54, h * .46);
        using (c.PushTransform(Matrix.CreateScale(size / 24, size / 24)
            * Matrix.CreateTranslation((w - size) / 2, h * .43 - size / 2)))
        {
            if (Pinned) c.DrawGeometry(null, Glow, Icon);
            c.DrawGeometry(Pinned ? Lime : null, new Pen(ink, 1.25), Icon);
        }
        Label(c, Pinned ? "PINNED" : "PIN", 0, h * .755, w, h * .14, ink, true);
        c.DrawLine(new Pen(ink, 2), new(w * .22, h * .87), new(w, h * .87));
    }
}

internal sealed class GamingBands : Control
{
    internal GamingTheme Palette = GamingTheme.Classic;
    private static System.Collections.Generic.IReadOnlyList<SdrConnectBand> Bands => SdrConnectBandPlan.Bands;
    internal bool Selecting;
    internal string Active = "";
    internal event Action<string>? Selected;
    private int _hover = -1;
    internal GamingBands()
    {
        PointerMoved += (_, e) => Hover(Index(e.GetPosition(this)));
        PointerExited += (_, _) => Hover(-1);
        PointerPressed += (_, e) =>
        {
            var i = Index(e.GetPosition(this));
            if (i >= 0 && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) Selected?.Invoke(Bands[i].Name);
        };
    }
    private int Index(Point p) => p.Y < Bounds.Height * .28 || p.Y > Bounds.Height * .79 ? -1 :
        Math.Clamp((int)(p.X / Bounds.Width * Bands.Count), 0, Bands.Count - 1);
    private void Hover(int i) { if (_hover != i) { _hover = i; InvalidateVisual(); } }
    public override void Render(DrawingContext c)
    {
        var h = Bounds.Height;
        var w = Bounds.Width / Bands.Count;
        c.DrawRectangle(Palette.Backplate, null, new Rect(Bounds.Size));
        if (Selecting) Tag(c, new Rect(0, 0, Bounds.Width, h * .26), Rail);
        Label(c, Selecting ? "BAND SELECT" : "HAM  //  BAND", 0, h * .14, Bounds.Width, h * .14, Selecting ? Lime : Muted);
        for (int i = 0; i < Bands.Count; i++)
        {
            var active = Active == Bands[i].Name;
            if (active || i == _hover) Tag(c, new Rect(w * i, h * .31, w, h * .4), active ? Lime : Rail);
            Label(c, Bands[i].Name.Split(' ')[0], w * i + w * .1, h * .51, w * .8, h * .24, active ? Dark : Ice, true, !active && Palette.Glass != null);
        }
        c.DrawLine(new Pen(Rail), new(0, h * .87), new(Bounds.Width, h * .87));
        c.DrawLine(new Pen(Lime, 2), new(0, h * .87), new(w, h * .87));
    }
}

internal readonly record struct GamingTxMeters(string Power, string Swr, string Alc,
    double? PoRatio, double? SwrRatio, double? AlcRatio, bool Warning, bool Critical, bool AlarmHeld)
{
    internal static GamingTxMeters Read(MainViewModel model)
    {
        var po = model.PowerOutputMeterValue;
        var swr = model.SwrMeterValue;
        var alc = model.AlcMeterValue;
        return new(po.HasValue ? model.PowerOutputReading : "—",
            swr.HasValue ? model.SwrReading : "—", alc.HasValue ? model.AlcReading : "—",
            po / Math.Max(1, model.PowerOutputMeterMaximum),
            swr is double value ? Math.Clamp((value - 1) / 2, 0, 1) : null, alc / 100,
            model.ShowSwrOsdAlert && swr > MainViewModel.SwrWarningThreshold,
            model.ShowSwrOsdAlert && swr > MainViewModel.SwrCriticalThreshold,
            model.ShowSwrOsdAlert && model.IsSwrAlarmHeld);
    }

    internal string SwrLabel => (Critical ? "HIGH SWR " : Warning ? "! SWR " : "SWR ") + Swr;
}

internal sealed record GamingReadout(string Frequency, string Mode, string Signal, double SignalRatio,
    string Name, string Value, double? Ratio, bool Tx, bool Tune, bool Alert,
    GamingTxMeters Meters, string Details, bool Pinned, bool PostTx = false)
{
    internal IBrush Accent => Tune ? Amber : Tx && !PostTx ? Red : Lime;
    internal static (string Name, string Value, double? Ratio) Parameter(EncoderOsdContent? item, int max)
    {
        if (item is null) return ("", "", null);
        var key = item.EncoderOverrideFunction ?? item.EncoderAction;
        var f = item.Filters;
        var name = key switch
        {
            "main.volume" or "MainVolume" => "AF MAIN",
            "sub.volume" or "SubVolume" => "AF SUB",
            "main.rfGain" => "RF GAIN MAIN",
            "sub.rfGain" => "RF GAIN SUB",
            "main.squelch" => "SQL MAIN",
            "sub.squelch" => "SQL SUB",
            "tx.power" => "TX POWER",
            "filter.width" => "WIDTH",
            "filter.shift" => "SHIFT",
            "filter.notch" => "NOTCH",
            "filter.contour" => "CONTOUR",
            "nb.level" => "NB",
            "dnr.level" => "DNR",
            "proc.level" => "PROC",
            "dLevel" => "D-LEVEL",
            _ => item.FunctionName.ToUpperInvariant()
        };
        var v = item.Value;
        if (item.IsFilterOverride)
        {
            int? hz = key switch
            {
                "filter.width" => f?.WidthHz,
                "filter.shift" => f?.ShiftHz,
                "filter.notch" => f?.NotchHz,
                _ => f?.ContourHz
            };
            if (key == "filter.notch" && f?.NotchEnabled == false || key == "filter.contour" && f?.ContourEnabled == false)
                return (name, "OFF", null);
            return (name, hz is null ? "—" : $"{hz} Hz", hz is null ? null : key switch
            {
                "filter.width" when item.ModeCode is char mode && MainViewModel.GetWidthHz(1, mode) is int min
                    && min < 4000 => Math.Clamp((hz.Value - min) / (4000d - min), 0, 1),
                "filter.shift" => Math.Clamp((hz.Value + 1200) / 2400d, 0, 1),
                "filter.notch" or "filter.contour" => Math.Clamp(hz.Value / 3200d, 0, 1),
                _ => null
            });
        }
        double? ratio = null;
        if (double.TryParse(v.Text, NumberStyles.Float, CultureInfo.InvariantCulture, out var value))
        {
            var (min, high) = key switch
            {
                "nb.level" or "dnr.level" => (0, 10),
                "dLevel" => (-30, 30),
                "amc.level" => (1, 100),
                "tx.power" => (5, max),
                "clar.offset" => (-9990, 9990),
                _ when v.Kind == EncoderOsdValueKind.Percentage || key == "proc.level" => (0, 100),
                _ => (0, 0)
            };
            if (high > min) ratio = Math.Clamp((value - min) / (high - min), 0, 1);
        }
        return (name, (v.Text + " " + v.Unit).TrimEnd(), ratio);
    }
}

internal sealed class GamingRadio : Control
{
    internal bool Shadow;
    internal GamingReadout? Data;
    internal bool AdjustmentOnly;
    internal double Flash;
    public override void Render(DrawingContext c)
    {
        if (Data is not { } r) return;
        double w = Bounds.Width, h = Bounds.Height;
        var accent = r.Accent;
        if (!AdjustmentOnly)
        {
            var tx = r.Tx || r.Tune;
            double y = tx ? .145 : .21;
            Tag(c, new Rect(0, h * (y - .12), w * .15, h * .24), accent);
            Label(c, r.Tune ? "TUNE" : r.Tx && !r.PostTx ? "TX" : "RX", w * .02, h * y, w * .11, h * .16, Dark, true);
            Label(c, r.Frequency, w * .17, h * (y + .023), w * .64, Math.Min(w * .098, h * (tx ? .29 : .36)), Ice, true, Shadow);
            Label(c, r.Mode, w * .82, h * y, w * .18, h * .16, accent, true, Shadow);
            if (tx)
            {
                var m = r.Meters;
                void Field(int i, string text, double? ratio, IBrush color)
                {
                    Label(c, text, i * w / 3, h * .39, w * .31, h * .13, !ratio.HasValue ? Muted : i == 1 ? color : Ice);
                    if (ratio is double level)
                        Meter(c, i * w / 3, h * .51, w * .3, h * .065, level, color);
                }
                Field(0, "PO " + m.Power, m.PoRatio, accent);
                Field(1, m.SwrLabel, m.SwrRatio, m.Critical ? Red : m.Warning ? Amber : Lime);
                Field(2, "ALC " + m.Alc, m.AlcRatio, accent);
                Label(c, r.Details, 0, h * .67, m.AlarmHeld ? w * .66 : w, h * .13, Muted);
                if (m.AlarmHeld) Label(c, "HI-SWR (PREV)", w * .68, h * .67, w * .32, h * .13, Amber);
            }
            else
            {
                Label(c, r.Signal, 0, h * .56, w * .21, h * .17, Lime, shadow: Shadow);
                Meter(c, w * .23, h * .56, w * .77, h * .13, r.SignalRatio, Lime);
            }
        }
        double row = h * (AdjustmentOnly ? .5 : .875);
        double size = h * (AdjustmentOnly ? .42 : .155);
        var title = r.Alert ? "TUNER OFF  " + r.Name : r.Name;
        if (title == "") title = r.Pinned ? "◆  HUD PINNED" : "◇  PIN HUD";
        var textWidth = r.Ratio.HasValue ? .61 : 1;
        using var fade = c.PushOpacity(.82 + Flash * .18);
        Label(c, (title + "  " + r.Value).Trim(), 0, row, w * textWidth, size, r.Alert ? Amber : r.Value == "" ? Muted : Ice, shadow: Shadow);
        if (r.Ratio is double level) Meter(c, w * .64, row, w * .36, size * .64, level, accent);
    }
}

internal sealed class GamingDsp : Control
{
    internal bool Shadow;
    internal ReceiverFilterOsdState? Filters;
    internal string? Active;
    public override void Render(DrawingContext c)
    {
        var f = Filters;
        var w = Bounds.Width / 4;
        var h = Bounds.Height;
        string[] labels = ["WIDTH", "SHIFT", "NOTCH", "CONTOUR"];
        int?[] values = [f?.WidthHz,f?.ShiftHz,f?.NotchEnabled == true ? f.NotchHz : null,
            f?.ContourEnabled == true ? f.ContourHz : null];
        for (int i = 0; i < 4; i++)
        {
            var active = Active == "filter." + labels[i].ToLowerInvariant();
            Label(c, labels[i], i * w, h * .24, w, h * .43, active ? Lime : Muted, true, Shadow);
            string value = values[i] is int hz ? $"{hz} Hz" : i switch
            {
                2 when f?.NotchEnabled is bool on => on ? "ON" : "OFF",
                3 when f?.ContourEnabled is bool on => on ? "ON" : "OFF",
                _ => "—"
            };
            if (i == 3 && f?.ContourEnabled == true && f.ContourLevelDb is decimal db)
                value += $" {db:+0;-0;0}dB";
            var valueBrush = active ? Lime : i switch
            {
                2 when f?.NotchEnabled == true => Pink,
                3 when f?.ContourEnabled == true => SpectrumControl.ContourCenterBrush,
                _ => Ice
            };
            Label(c, value, i * w, h * .76, w, h * .48, valueBrush, true, Shadow);
        }
    }
}
