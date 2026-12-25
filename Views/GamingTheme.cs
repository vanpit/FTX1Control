using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace FTX1Control.Views;

// Instrument colours, markers and the native glow are independent of the surface.
internal sealed record GamingTheme(IBrush? Glass, IBrush Backplate, IBrush Plot,
    Color AudioLine, IBrush AudioFill, Pen? Grid = null, Pen? Filter = null, IBrush? Passband = null)
{
    internal static readonly GamingTheme Classic = new(null, GamingArt.Dark, GamingArt.Surface,
        Color.FromRgb(0, 239, 175), GamingArt.AudioFill);

    // Bake the broad reflections into one opaque gradient: only the layer supplies alpha.
    internal static readonly GamingTheme NeonGlass = new(new LinearGradientBrush
    {
        StartPoint = RelativePoint.TopLeft,
        EndPoint = new RelativePoint(.23, 1, RelativeUnit.Relative),
        SpreadMethod = GradientSpreadMethod.Reflect,
        GradientStops =
        [
            new(Color.Parse("#070D20"), 0),
            new(Color.Parse("#0B1538"), .28),
            new(Color.Parse("#111D50"), .48),
            new(Color.Parse("#192962"), .56),
            new(Color.Parse("#141E50"), .57),
            new(Color.Parse("#101942"), .69),
            new(Color.Parse("#0B1130"), 1)
        ]
    }, Brushes.Transparent, Brushes.Transparent, Color.Parse("#28EFFF"), Brush.Parse("#30008EEA"),
        new(Brush.Parse("#30829FFF")), new(Brush.Parse("#00DFFF")), Brush.Parse("#30146DFF"));
}

internal sealed class GamingGlass(GamingShell shell) : Control
{
    public override void Render(DrawingContext context) => shell.PaintGlass(context, Bounds.Size);
}

// One clock for both retained backgrounds. Between transitions it wakes only at
// the activity deadline; repeated input moves that deadline without restarting a fade.
internal sealed class GamingGlassOpacity
{
    private readonly GamingPanel _top, _bottom;
    private readonly DispatcherTimer _timer = new();
    private long _until, _start;
    private double _idle, _active, _from, _target;
    private bool _held, _returning;
    private int _minimum;

    internal GamingGlassOpacity(GamingPanel top, GamingPanel bottom)
    {
        (_top, _bottom) = (top, bottom);
        _timer.Tick += (_, _) => Advance();
    }

    internal void Configure(int idle, int active)
    {
        (_idle, _active) = (idle / 100d, active / 100d);
        Update(true);
    }

    internal void Activity()
    {
        var now = Stopwatch.GetTimestamp();
        bool extending = _until > now;
        _until = now + 2 * Stopwatch.Frequency;
        if (extending) return;
        Update();
    }

    internal void Hold(bool held, int minimum)
    {
        if (_held == held && _minimum == minimum) return;
        (_held, _minimum) = (held, minimum);
        Update();
    }

    internal void Stop()
    {
        _timer.Stop();
        _until = 0;
        _held = false;
        _minimum = 0;
    }

    private void Update(bool immediate = false)
    {
        var now = Stopwatch.GetTimestamp();
        bool active = _held || now < _until;
        double target = active ? Math.Max(_active, _minimum / 100d) : _idle;
        if (immediate || !_top.IsVisible && !_bottom.IsVisible)
        {
            _target = target;
            Set(target);
            ScheduleIdle(now);
        }
        else if (_target != target)
        {
            _from = _bottom.Glass.Opacity;
            _target = target;
            _start = now;
            _returning = !active;
            _timer.Interval = TimeSpan.FromMilliseconds(16);
            _timer.Start();
        }
        else if (_bottom.Glass.Opacity == target) ScheduleIdle(now);
    }

    private void Advance()
    {
        var now = Stopwatch.GetTimestamp();
        if (_bottom.Glass.Opacity == _target) { Update(); return; }
        var t = Stopwatch.GetElapsedTime(_start, now).TotalMilliseconds / (_returning ? 600 : 150);
        if (t >= 1)
        {
            Set(_target);
            Update();
            return;
        }
        double k = !_returning ? 1 - Math.Pow(1 - t, 3)
            : t < .5 ? 4 * t * t * t : 1 - 4 * Math.Pow(1 - t, 3);
        Set(_from + (_target - _from) * k);
    }

    private void Set(double opacity) => _top.Glass.Opacity = _bottom.Glass.Opacity = opacity;

    private void ScheduleIdle(long now)
    {
        _timer.Stop();
        if (_held || _idle == _active || _until <= now) return;
        _timer.Interval = Stopwatch.GetElapsedTime(now, _until);
        _timer.Start();
    }
}
