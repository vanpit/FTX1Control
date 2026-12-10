using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace FTX1Control.Views;

public sealed class AlcMeterBar : Control
{
    public static readonly StyledProperty<double?> ValueProperty =
        AvaloniaProperty.Register<AlcMeterBar, double?>(nameof(Value));

    static AlcMeterBar() => AffectsRender<AlcMeterBar>(ValueProperty);

    public double? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
            return;

        const int segmentCount = 60;
        var gap = 2.0;
        var segmentWidth = (Bounds.Width - gap * (segmentCount - 1)) / segmentCount;
        var activeCount = Value is double value && double.IsFinite(value)
            ? (int)Math.Round(Math.Clamp(value, 0, 100) / 100 * segmentCount)
            : 0;

        var inactive = new SolidColorBrush(Color.Parse("#263B56"));
        var active = new SolidColorBrush(Color.Parse("#56C9E8"));
        for (var i = 0; i < segmentCount; i++)
        {
            var brush = i < activeCount ? active : inactive;
            context.DrawRectangle(brush, null,
                new Rect(i * (segmentWidth + gap), 0, segmentWidth, Bounds.Height),
                1, 1);
        }
    }
}
