using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed class RfSpectrumControl : Control
{
    private IReadOnlyList<FtxSpectrumFrame> _history = [];
    private double _viewportCenterHz;
    private double _viewportWidthHz = 10_000;
    private bool _absoluteScale;
    private SdrWaterfallLevels? _levels;

    internal void Update(IReadOnlyList<FtxSpectrumFrame> history, double viewportCenterHz,
        double viewportWidthHz, bool absoluteScale, SdrWaterfallLevels levels)
    {
        _history = history;
        _viewportCenterHz = viewportCenterHz;
        _viewportWidthHz = Math.Max(1, viewportWidthHz);
        _absoluteScale = absoluteScale;
        _levels = levels;
        InvalidateVisual();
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
        var viewportMin = _viewportCenterHz - _viewportWidthHz / 2;
        var viewportMax = _viewportCenterHz + _viewportWidthHz / 2;

        context.DrawRectangle(new SolidColorBrush(Color.Parse("#FF10253A")), null,
            new Rect(0, 0, bounds.Width, bounds.Height));

        if (_history.Count > 0)
        {
            var rows = (int)Math.Min(_history.Count, Math.Max(1, Math.Ceiling(height)));
            var start = Math.Max(0, _history.Count - rows);
            for (var row = 0; row < rows; row++)
            {
                var frame = _history[start + row];
                var binCount = frame.SpectrumData.Length;
                if (binCount == 0)
                    continue;
                var binWidth = frame.SampleRateHz / (double)frame.FftSize;
                var packetMin = frame.CenterFrequencyHz - (binCount / 2d) * binWidth;
                var packetMax = packetMin + binCount * binWidth;
                if (packetMax < viewportMin || packetMin > viewportMax)
                    continue;

                var y = top + height * row / Math.Max(1, rows - 1);
                var rowHeight = Math.Max(1, height / rows);
                for (var i = 0; i < binCount; i++)
                {
                    var binFrequency = packetMin + i * binWidth;
                    if (binFrequency < viewportMin || binFrequency > viewportMax)
                        continue;
                    var x = left + width * (binFrequency - viewportMin) / _viewportWidthHz;
                    var nextX = left + width * (binFrequency + binWidth - viewportMin) / _viewportWidthHz;
                    var packed = _levels?.ColorFor(frame.SpectrumData[i]) ?? 0xff000000u;
                    var color = Color.FromRgb(
                        (byte)((packed >> 16) & 0xff),
                        (byte)((packed >> 8) & 0xff),
                        (byte)(packed & 0xff));
                    context.DrawRectangle(new SolidColorBrush(color), null,
                        new Rect(x, y, Math.Max(1, nextX - x), rowHeight));
                }
            }
        }

        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(32, 85, 106, 127)), 1);
        for (var i = 0; i <= 4; i++)
        {
            var x = left + width * i / 4;
            context.DrawLine(gridPen, new Point(x, top), new Point(x, bottom));
        }

        var tuningX = left + width * 0.5;
        context.DrawLine(new Pen(new SolidColorBrush(Color.Parse("#FF9A45")), 1.25),
            new Point(tuningX, top), new Point(tuningX, bottom));

        var textBrush = Brushes.White;
        for (var i = 0; i <= 4; i++)
        {
            var ratio = i / 4d;
            var x = left + width * ratio;
            var text = _absoluteScale
                ? ((_viewportCenterHz - _viewportWidthHz / 2 + _viewportWidthHz * ratio) / 1_000_000d).ToString("0.000")
                : ((-0.5d + ratio) * _viewportWidthHz / 1000d).ToString("+0.##;-0.##;0") + " kHz";
            var formatted = new FormattedText(text,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, Typeface.Default, 10, textBrush);
            var textX = i == 0 ? left : i == 4 ? right - formatted.Width : x - formatted.Width / 2;
            context.DrawText(formatted, new Point(textX, bottom + 4));
        }
    }

    private static Color GetPaletteColor(double intensity)
    {
        intensity = Math.Clamp(intensity, 0, 1);
        var stops = new[]
        {
            (0.00, Color.FromRgb(0, 0, 0)),
            (0.18, Color.FromRgb(7, 19, 55)),
            (0.36, Color.FromRgb(23, 75, 187)),
            (0.53, Color.FromRgb(0, 200, 221)),
            (0.68, Color.FromRgb(77, 217, 91)),
            (0.82, Color.FromRgb(255, 228, 49)),
            (0.94, Color.FromRgb(255, 70, 28)),
            (1.00, Color.FromRgb(255, 255, 255))
        };
        for (var i = 1; i < stops.Length; i++)
        {
            if (intensity <= stops[i].Item1)
            {
                var (startValue, startColor) = stops[i - 1];
                var (endValue, endColor) = stops[i];
                var t = (intensity - startValue) / (endValue - startValue);
                return Color.FromRgb(
                    (byte)Math.Round(startColor.R + (endColor.R - startColor.R) * t),
                    (byte)Math.Round(startColor.G + (endColor.G - startColor.G) * t),
                    (byte)Math.Round(startColor.B + (endColor.B - startColor.B) * t));
            }
        }
        return stops[^1].Item2;
    }
}
