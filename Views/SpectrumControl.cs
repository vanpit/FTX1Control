using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed class SpectrumControl : Control
{
    private const double SpectrumFillOpacity = 0.25;
    private static readonly Color SpectrumColor = Color.FromRgb(74, 174, 255);
    private static readonly IBrush SpectrumFillBrush = new SolidColorBrush(SpectrumColor, SpectrumFillOpacity);
    private float[]? _samples;
    private int _sampleRate;
    private int _modeRangeHz = 4000;
    private char? _modeCode;
    private ReceiverFilterOsdState? _filters;
    private bool _hasAudio;
    private string _status = "Brak urządzenia audio";
    private double _spectrumOpacity = 1;

    internal bool HasSpectrum => _hasAudio;
    internal string AudioStatus => _status;

    internal void UpdateOverlay(char? modeCode, ReceiverFilterOsdState? filters)
    {
        _modeCode = modeCode;
        _modeRangeHz = SpectrumFilterMapping.GetFrequencyRangeHz(modeCode);
        _filters = filters;
        InvalidateVisual();
    }

    internal void UpdateSpectrum(float[] samples, int sampleRate)
    {
        _samples = samples;
        _sampleRate = sampleRate > 0 ? sampleRate : 48000;
        _hasAudio = samples.Length > 0;
        _spectrumOpacity = 1;
        _status = string.Empty;
        InvalidateVisual();
    }

    internal void SetAudioStatus(string status)
    {
        _status = status;
        InvalidateVisual();
    }

    internal void SetSpectrumOpacity(double opacity)
    {
        _spectrumOpacity = Math.Clamp(opacity, 0, 1);
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        var bounds = Bounds;
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        var left = 8d;
        var right = bounds.Width - 8;
        var top = 8d;
        var bottom = bounds.Height - 24;
        var width = Math.Max(1, right - left);
        var height = Math.Max(1, bottom - top);

        context.DrawRectangle(new SolidColorBrush(Color.Parse("#FF10253A")), null,
            new Rect(0, 0, bounds.Width, bounds.Height));

        double? passbandLeft = null;
        double? passbandRight = null;
        if (SpectrumFilterMapping.GetVisiblePassband(_filters, _modeCode) is { } passband)
        {
            passbandLeft = left + width * passband.LeftHz / _modeRangeHz;
            passbandRight = left + width * passband.RightHz / _modeRangeHz;
            if (passbandRight > passbandLeft)
            {
                context.DrawRectangle(new SolidColorBrush(Color.FromArgb(38, 72, 220, 126)), null,
                    new Rect(passbandLeft.Value, top, passbandRight.Value - passbandLeft.Value, height));
            }
        }

        StreamGeometry? contourGeometry = null;
        var contourCenterX = 0d;
        var contourPeakY = 0d;
        if (_filters?.ContourEnabled == true)
        {
            contourCenterX = _filters.ContourHz is int contourHz
                ? left + width * contourHz / _modeRangeHz
                : left + width * 0.72;
            contourPeakY = top + height * 0.12;
            contourGeometry = CreateContourGeometry(
                contourCenterX, width, top, bottom, _filters.ContourWidthCode);
            var contourFill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb(105, 162, 138, 232), 0),
                    new GradientStop(Color.FromArgb(10, 162, 138, 232), 1)
                }
            };
            context.DrawGeometry(contourFill, null, contourGeometry);
        }

        StreamGeometry? spectrumLine = null;
        if (_hasAudio && _samples is not null && _spectrumOpacity > 0)
        {
            var (fill, line) = CreateSpectrumGeometries(_samples, _sampleRate, _modeRangeHz,
                left, width, bottom, height);
            spectrumLine = line;
            if (right > left && bottom > top)
            {
                using (context.PushClip(new Rect(left, top, right - left, bottom - top)))
                using (context.PushOpacity(_spectrumOpacity))
                    context.DrawGeometry(SpectrumFillBrush, null, fill);
            }
        }

        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(32, 85, 106, 127)), 1);
        for (var i = 0; i <= 8; i++)
        {
            var x = left + width * i / 8;
            context.DrawLine(gridPen, new Point(x, top), new Point(x, bottom));
        }
        for (var i = 0; i <= 3; i++)
        {
            var y = top + height * i / 3;
            context.DrawLine(gridPen, new Point(left, y), new Point(right, y));
        }

        if (contourGeometry is not null)
        {
            context.DrawGeometry(null,
                new Pen(new SolidColorBrush(Color.Parse("#B09AEE")), 2),
                contourGeometry);
            var centerPen = new Pen(new SolidColorBrush(Color.Parse("#C3B0FF")), 1);
            for (var y = contourPeakY + 6; y < bottom; y += 7)
                context.DrawLine(centerPen, new Point(contourCenterX, y),
                    new Point(contourCenterX, Math.Min(y + 4, bottom)));
            context.DrawEllipse(new SolidColorBrush(Color.Parse("#C3B0FF")), null,
                new Point(contourCenterX, contourPeakY), 3, 3);
        }

        if (passbandLeft is double leftEdge && passbandRight is double rightEdge)
        {
            var passPen = new Pen(new SolidColorBrush(Color.FromArgb(220, 72, 220, 126)), 1);
            context.DrawLine(passPen, new Point(leftEdge, top), new Point(leftEdge, bottom));
            context.DrawLine(passPen, new Point(rightEdge, top), new Point(rightEdge, bottom));
        }

        if (_filters?.NotchEnabled == true && _filters.NotchHz is int notchHz)
        {
            var x = left + width * notchHz / _modeRangeHz;
            if (x >= left && x <= right)
            {
                context.DrawRectangle(new SolidColorBrush(Color.FromArgb(120, 220, 70, 70)), null,
                    new Rect(x - 3, top, 6, height));
            }
        }

        if (spectrumLine is not null)
        {
            context.DrawGeometry(null,
                new Pen(new SolidColorBrush(Color.FromArgb((byte)(255 * _spectrumOpacity),
                    SpectrumColor.R, SpectrumColor.G, SpectrumColor.B)), 1.5),
                spectrumLine);
        }

        if (!string.IsNullOrWhiteSpace(_status))
        {
            var statusText = new FormattedText(_status,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, Typeface.Default, 12,
                new SolidColorBrush(Color.Parse("#A1B2C5")));
            context.DrawText(statusText,
                new Point((bounds.Width - 220) / 2, (bounds.Height - 14) / 2));
        }

        var textPen = Brushes.White;
        for (var i = 0; i <= 8; i++)
        {
            var khz = _modeRangeHz / 1000d * i / 8;
            var x = left + width * i / 8;
            var suffix = i == 8 ? " kHz" : string.Empty;
            var text = new FormattedText(khz.ToString("0.0") + suffix,
                System.Globalization.CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight, Typeface.Default, 10, textPen);
            context.DrawText(text, new Point(x - 8, bottom + 5));
        }
    }

    internal static (StreamGeometry Fill, StreamGeometry Line) CreateSpectrumGeometries(
        float[] samples, int sampleRate, int modeRangeHz, double left, double width, double bottom, double height)
    {
        var fill = new StreamGeometry();
        var line = new StreamGeometry();
        using (var fillContext = fill.Open())
        using (var lineContext = line.Open())
        {
            var first = true;
            var lastX = left;
            var binCount = samples.Length;
            var binWidth = (double)sampleRate / (2 * binCount);
            for (var i = 0; i < binCount; i++)
            {
                var hz = i * binWidth;
                if (hz < 0 || hz > modeRangeHz)
                    continue;
                var x = left + width * hz / modeRangeHz;
                var normalized = (samples[i] + 100f) / 100f;
                var y = bottom - height * Math.Clamp(normalized, 0, 1);
                var point = new Point(x, y);
                if (first)
                {
                    fillContext.BeginFigure(new Point(x, bottom), true);
                    fillContext.LineTo(point);
                    lineContext.BeginFigure(point, false);
                    first = false;
                }
                else
                {
                    fillContext.LineTo(point);
                    lineContext.LineTo(point);
                }
                lastX = x;
            }

            if (!first)
            {
                fillContext.LineTo(new Point(lastX, bottom));
                fillContext.EndFigure(true);
                lineContext.EndFigure(false);
            }
        }
        return (fill, line);
    }

    internal static StreamGeometry CreateContourGeometry(
        double contourX, double width, double top, double bottom, int? contourWidthCode = null)
    {
        var height = Math.Max(1, bottom - top);
        var halfWidthRatio = contourWidthCode is >= 1 and <= 11
            ? 0.07 + (contourWidthCode.Value - 1) * 0.0048
            : 0.10;
        var halfWidth = width * halfWidthRatio;
        var peakY = top + height * 0.12;
        var contour = new StreamGeometry();
        using (var geometry = contour.Open())
        {
            geometry.BeginFigure(new Point(contourX - halfWidth, bottom), true);
            geometry.CubicBezierTo(
                new Point(contourX - halfWidth * 0.72, bottom),
                new Point(contourX - halfWidth * 0.45, peakY),
                new Point(contourX, peakY));
            geometry.CubicBezierTo(
                new Point(contourX + halfWidth * 0.45, peakY),
                new Point(contourX + halfWidth * 0.72, bottom),
                new Point(contourX + halfWidth, bottom));
            geometry.EndFigure(false);
        }
        return contour;
    }
}
