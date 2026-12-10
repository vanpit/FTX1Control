using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

public sealed class TransmitMeterBar : Control
{
    public static readonly StyledProperty<double?> ValueProperty =
        AvaloniaProperty.Register<TransmitMeterBar, double?>(nameof(Value));
    public static readonly StyledProperty<double> MaximumProperty =
        AvaloniaProperty.Register<TransmitMeterBar, double>(nameof(Maximum), 100);
    public static readonly StyledProperty<bool> IsSwrProperty =
        AvaloniaProperty.Register<TransmitMeterBar, bool>(nameof(IsSwr));
    public static readonly StyledProperty<IBrush> FillProperty =
        AvaloniaProperty.Register<TransmitMeterBar, IBrush>(nameof(Fill), Brushes.DeepSkyBlue);
    public static readonly StyledProperty<double?> PeakValueProperty =
        AvaloniaProperty.Register<TransmitMeterBar, double?>(nameof(PeakValue));
    public static readonly StyledProperty<double?> SetPowerValueProperty =
        AvaloniaProperty.Register<TransmitMeterBar, double?>(nameof(SetPowerValue));
    public static readonly StyledProperty<bool> IsTransmitOsdProperty =
        AvaloniaProperty.Register<TransmitMeterBar, bool>(nameof(IsTransmitOsd));
    public static readonly StyledProperty<bool> IsSwrProgramAlarmProperty =
        AvaloniaProperty.Register<TransmitMeterBar, bool>(nameof(IsSwrProgramAlarm));

    private static readonly IBrush TrackBrush = new SolidColorBrush(Color.Parse("#2A3D47"));
    private static readonly IBrush SwrNormalBrush = new SolidColorBrush(Color.Parse("#78B855"));
    private static readonly IBrush SwrWarningBrush = new SolidColorBrush(Color.Parse("#D59A42"));
    private static readonly IBrush SwrCriticalBrush = new SolidColorBrush(Color.Parse("#E53935"));
    private static readonly IBrush MarkerBrush = new SolidColorBrush(Color.Parse("#E9F8FF"));
    private static readonly IBrush SwrNormalTrack = new SolidColorBrush(Color.Parse("#25483C"));
    private static readonly IBrush SwrWarningTrack = new SolidColorBrush(Color.Parse("#4A4229"));
    private static readonly IBrush SwrCriticalTrack = new SolidColorBrush(Color.Parse("#502C36"));
    private static readonly IBrush SetMarkerBrush = new SolidColorBrush(Color.Parse("#FFB74D"));

    static TransmitMeterBar() => AffectsRender<TransmitMeterBar>(
        ValueProperty, MaximumProperty, IsSwrProperty, FillProperty, PeakValueProperty, SetPowerValueProperty,
        IsTransmitOsdProperty, IsSwrProgramAlarmProperty);

    public double? Value
    {
        get => GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public double Maximum
    {
        get => GetValue(MaximumProperty);
        set => SetValue(MaximumProperty, value);
    }

    public bool IsSwr
    {
        get => GetValue(IsSwrProperty);
        set => SetValue(IsSwrProperty, value);
    }

    public IBrush Fill
    {
        get => GetValue(FillProperty);
        set => SetValue(FillProperty, value);
    }

    public double? PeakValue
    {
        get => GetValue(PeakValueProperty);
        set => SetValue(PeakValueProperty, value);
    }

    public double? SetPowerValue
    {
        get => GetValue(SetPowerValueProperty);
        set => SetValue(SetPowerValueProperty, value);
    }

    public bool IsTransmitOsd
    {
        get => GetValue(IsTransmitOsdProperty);
        set => SetValue(IsTransmitOsdProperty, value);
    }

    public bool IsSwrProgramAlarm
    {
        get => GetValue(IsSwrProgramAlarmProperty);
        set => SetValue(IsSwrProgramAlarmProperty, value);
    }

    internal static double ScalePosition(double value, double minimum, double maximum, double width) =>
        Math.Clamp((value - minimum) / (maximum - minimum), 0, 1) * width;

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        var width = Bounds.Width;
        if (width <= 0 || Bounds.Height <= 0)
        {
            return;
        }

        if (IsTransmitOsd)
        {
            RenderTransmitOsd(context, width);
            return;
        }

        var trackHeight = 6.0;
        var trackTop = (Bounds.Height - trackHeight) / 2;
        if (IsSwr)
        {
            var warningX = width * (MainViewModel.SwrWarningThreshold - 1) / 2;
            var criticalX = width * (MainViewModel.SwrCriticalThreshold - 1) / 2;
            context.DrawRectangle(SwrNormalBrush, null, new Rect(0, trackTop, warningX, trackHeight), 2, 2);
            context.DrawRectangle(SwrWarningBrush, null, new Rect(warningX, trackTop, criticalX - warningX, trackHeight), 2, 2);
            context.DrawRectangle(SwrCriticalBrush, null, new Rect(criticalX, trackTop, width - criticalX, trackHeight), 2, 2);
        }
        else
        {
            context.DrawRectangle(TrackBrush, null, new Rect(0, trackTop, width, trackHeight), 3, 3);
        }

        if (Value is not double value || !double.IsFinite(value) || Maximum <= 0)
        {
            return;
        }

        var ratio = IsSwr ? Math.Clamp((value - 1) / 2, 0, 1) : Math.Clamp(value / Maximum, 0, 1);
        var markerX = Math.Clamp(ratio * width, Math.Min(4, width / 2), Math.Max(width - 4, width / 2));
        if (IsSwr)
        {
            context.DrawRectangle(MarkerBrush, null, new Rect(markerX - 1.5, 0, 3, Bounds.Height), 1.5, 1.5);
        }
        else
        {
            if (ratio > 0)
            {
                context.DrawRectangle(Fill, null, new Rect(0, trackTop, ratio * width, trackHeight), 3, 3);
            }
            context.DrawEllipse(MarkerBrush, null, new Point(markerX, Bounds.Height / 2), 4, 4);
        }
    }

    private void RenderTransmitOsd(DrawingContext context, double width)
    {
        var height = Math.Min(8, Bounds.Height);
        var top = (Bounds.Height - height) / 2;
        if (IsSwr)
        {
            var warning = ScalePosition(MainViewModel.SwrWarningThreshold, 1, 3, width);
            var critical = ScalePosition(MainViewModel.SwrCriticalThreshold, 1, 3, width);
            context.DrawRectangle(SwrNormalTrack, null, new Rect(0, top, warning, height));
            context.DrawRectangle(SwrWarningTrack, null, new Rect(warning, top, critical - warning, height));
            context.DrawRectangle(SwrCriticalTrack, null, new Rect(critical, top, width - critical, height));
            if (Value is double swr && double.IsFinite(swr))
            {
                var brush = IsSwrProgramAlarm || swr > MainViewModel.SwrCriticalThreshold ? SwrCriticalBrush
                    : swr > MainViewModel.SwrWarningThreshold ? SwrWarningBrush : SwrNormalBrush;
                var x = ScalePosition(swr, 1, 3, width);
                if (x > 0)
                    context.DrawRectangle(brush, null, new Rect(0, top, x, height));
                DrawMarker(context, brush, x, width);
            }
            return;
        }

        context.DrawRectangle(TrackBrush, null, new Rect(0, top, width, height), 2, 2);
        if (Maximum <= 0 || !double.IsFinite(Maximum))
            return;
        if (Value is double value && double.IsFinite(value))
        {
            var x = ScalePosition(value, 0, Maximum, width);
            if (x > 0)
                context.DrawRectangle(Fill, null, new Rect(0, top, x, height), 2, 2);
        }
        var peakX = PeakValue is double peak && double.IsFinite(peak)
            ? ScalePosition(peak, 0, Maximum, width) : (double?)null;
        var setX = SetPowerValue is double set && double.IsFinite(set)
            ? ScalePosition(set, 0, Maximum, width) : (double?)null;
        var overlap = peakX.HasValue && setX.HasValue && Math.Abs(peakX.Value - setX.Value) < 2;
        if (peakX is double peakPosition)
            DrawMarker(context, MarkerBrush, peakPosition, width, 0, overlap ? Bounds.Height / 2 : Bounds.Height);
        if (setX is double setPosition)
            DrawMarker(context, SetMarkerBrush, setPosition, width, overlap ? Bounds.Height / 2 : 0, Bounds.Height);
    }

    private void DrawMarker(DrawingContext context, IBrush brush, double position, double width,
        double top = 0, double? bottom = null)
    {
        var x = Math.Clamp(position, Math.Min(1, width / 2), Math.Max(width - 1, width / 2));
        context.DrawLine(new Pen(brush, 2), new Point(x, top), new Point(x, bottom ?? Bounds.Height));
    }
}
