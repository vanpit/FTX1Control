using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed class SsbDiagnosticControl : Control
{
    private static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.Parse("#10253A"));
    private static readonly IBrush AcceptedBrush = new SolidColorBrush(Color.Parse("#52E08A"));
    private static readonly IBrush RejectedBrush = new SolidColorBrush(Color.Parse("#FF6D69"));
    private static readonly IBrush SuppressedBrush = new SolidColorBrush(Color.Parse("#FFB000"));
    private static readonly Pen ScorePen = new(new SolidColorBrush(Color.Parse("#6DCAFF")), 1);
    private static readonly Pen ThresholdPen = new(new SolidColorBrush(Color.Parse("#FFB000")), 1, dashStyle: DashStyle.Dash);
    private SsbDiagnosticProfile? _profile;
    private double _center;
    private double _width = 1;

    internal void Update(SsbDiagnosticProfile? profile, double center, double width)
    {
        _profile = profile;
        _center = center;
        _width = Math.Max(1, width);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var left = 8d;
        var width = Math.Max(0, Bounds.Width - 16);
        var height = Bounds.Height;
        if (width <= 0 || height <= 0)
            return;
        context.DrawRectangle(BackgroundBrush, null, new Rect(0, 0, Bounds.Width, height));
        if (_profile is null)
            return;
        using (context.PushClip(new Rect(left, 0, width, height)))
        {
            var score = new StreamGeometry();
            var threshold = new StreamGeometry();
            using (var scorePath = score.Open())
            using (var thresholdPath = threshold.Open())
            {
                var started = false;
                foreach (var point in _profile.Points)
                {
                    var x = left + width * (0.5 + (point.FrequencyHz - _center) / _width);
                    var value = double.IsFinite(point.Value) ? point.Value : point.Shape;
                    var y = (1 - Math.Clamp(value, 0, 1)) * (height - 1);
                    var thresholdY = (1 - Math.Clamp(point.Threshold, 0, 1)) * (height - 1);
                    if (!started)
                    {
                        scorePath.BeginFigure(new Point(x, y), false);
                        thresholdPath.BeginFigure(new Point(x, thresholdY), false);
                        started = true;
                    }
                    else
                    {
                        scorePath.LineTo(new Point(x, y));
                        thresholdPath.LineTo(new Point(x, thresholdY));
                    }
                }
                if (started)
                {
                    scorePath.EndFigure(false);
                    thresholdPath.EndFigure(false);
                }
            }
            if (_profile.View == SsbDiagnosticView.MatchScore)
                context.DrawGeometry(null, ThresholdPen, threshold);
            context.DrawGeometry(null, ScorePen, score);
            if (_profile.Edges is { } edges)
            {
                var acceptedBoundaryPen = new Pen(AcceptedBrush, 1, dashStyle: DashStyle.Dash);
                var rejectedBoundaryPen = new Pen(RejectedBrush, 1, dashStyle: DashStyle.Dot);
                var suppressedBoundaryPen = new Pen(SuppressedBrush, 1, dashStyle: DashStyle.Dot);
                foreach (var edge in edges)
                {
                    var pen = edge.Accepted ? acceptedBoundaryPen
                        : edge.SuppressedBySeparation ? suppressedBoundaryPen : rejectedBoundaryPen;
                    foreach (var frequency in new[] { edge.BandStartFrequencyHz, edge.BandEndFrequencyHz })
                    {
                        var x = left + width * (0.5 + (frequency - _center) / _width);
                        if (x >= left && x <= left + width)
                            context.DrawLine(pen, new Point(x, 0), new Point(x, height));
                    }
                }
            }
            foreach (var point in _profile.Points)
            {
                if (!point.LocalMaximum)
                    continue;
                var x = left + width * (0.5 + (point.FrequencyHz - _center) / _width);
                if (x < left || x > left + width)
                    continue;
                var value = double.IsFinite(point.Value) ? point.Value : point.Shape;
                var y = (1 - Math.Clamp(value, 0, 1)) * (height - 1);
                var brush = point.Accepted ? AcceptedBrush : point.SuppressedBySeparation ? SuppressedBrush : RejectedBrush;
                context.DrawEllipse(brush, null, new Point(x, y), 2.5, 2.5);
            }
        }
    }
}
