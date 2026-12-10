using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace FTX1Control.Views;

public sealed class SMeterBar : Control
{
    public static readonly StyledProperty<int?> ValueProperty =
        AvaloniaProperty.Register<SMeterBar, int?>(nameof(Value));

    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.Parse("#2A3D47"));
    private static readonly IBrush SignalBrush = new SolidColorBrush(Color.Parse("#67B7E4"));
    private static readonly IBrush OverBrush = new SolidColorBrush(Color.Parse("#D7A765"));

    static SMeterBar() => AffectsRender<SMeterBar>(ValueProperty);

    public int? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        var height = Bounds.Height;
        if (width <= 0 || height <= 0)
            return;

        context.DrawRectangle(TrackBrush, null, new Rect(0, 0, width, height));
        if (Value is not int raw)
            return;

        var s9 = width * 125 / 255;
        var fill = width * Math.Clamp(raw, 0, 255) / 255;
        if (fill > 0)
            context.DrawRectangle(SignalBrush, null, new Rect(0, 0, Math.Min(fill, s9), height));
        if (fill > s9)
            context.DrawRectangle(OverBrush, null, new Rect(s9, 0, fill - s9, height));
    }
}
