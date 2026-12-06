using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed class SpectrumControl : Control
{
    private float[]? _samples;
    private int _sampleRate;
    private int _modeRangeHz = 4000;
    private ReceiverFilterOsdState? _filters;
    private bool _hasAudio;
    private string _status = "Brak urządzenia audio";
    private double _spectrumOpacity = 1;

    internal bool HasSpectrum => _hasAudio;
    internal string AudioStatus => _status;

    internal void UpdateOverlay(char? modeCode, ReceiverFilterOsdState? filters)
    {
        _modeRangeHz = modeCode switch
        {
            '1' or '2' or '8' or '9' or 'C' or 'E' => 4000,
            '3' or '7' or '6' or 'A' or 'B' or 'D' or 'F' => 6000,
            '4' or '5' or 'D' => 8000,
            _ => 4000
        };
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

        if (_filters?.WidthHz is int widthHz)
        {
            var shift = _filters.ShiftHz ?? 0;
            double filterLeftHz;
            double filterRightHz;
            if (_modeRangeHz == 4000)
            {
                filterLeftHz = Math.Max(0d, 300d + shift);
                filterRightHz = Math.Min(_modeRangeHz, widthHz + shift);
            }
            else
            {
                filterLeftHz = Math.Max(0d, _modeRangeHz / 2d - widthHz / 2d + shift);
                filterRightHz = Math.Min(_modeRangeHz, _modeRangeHz / 2d + widthHz / 2d + shift);
            }
            var passLeft = left + width * filterLeftHz / _modeRangeHz;
            var passRight = left + width * filterRightHz / _modeRangeHz;
            if (passRight > passLeft)
            {
                context.DrawRectangle(new SolidColorBrush(Color.FromArgb(38, 72, 220, 126)), null,
                    new Rect(passLeft, top, passRight - passLeft, height));
                var passPen = new Pen(new SolidColorBrush(Color.FromArgb(220, 72, 220, 126)), 1);
                context.DrawLine(passPen, new Point(passLeft, top), new Point(passLeft, bottom));
                context.DrawLine(passPen, new Point(passRight, top), new Point(passRight, bottom));
            }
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

        if (_filters?.ContourEnabled == true)
        {
            var contourPen = new Pen(new SolidColorBrush(Color.FromArgb(150, 160, 145, 255)), 1.5);
            var contourX = left + width * 0.72;
            var contour = new StreamGeometry();
            using (var geometry = contour.Open())
            {
                geometry.BeginFigure(new Point(contourX - width * 0.18, bottom), false);
                geometry.CubicBezierTo(
                    new Point(contourX - width * 0.08, top + height * 0.55),
                    new Point(contourX + width * 0.08, top + height * 0.55),
                    new Point(contourX + width * 0.18, bottom));
                geometry.EndFigure(false);
            }
            context.DrawGeometry(null, contourPen, contour);
        }

        if (_hasAudio && _samples is not null && _spectrumOpacity > 0)
        {
            var points = new StreamGeometry();
            using (var geometry = points.Open())
            {
                var first = true;
                var binCount = _samples.Length;
                var binWidth = (double)_sampleRate / (2 * binCount);
                for (var i = 0; i < binCount; i++)
                {
                    var hz = i * binWidth;
                    if (hz < 0 || hz > _modeRangeHz)
                        continue;
                    var x = left + width * hz / _modeRangeHz;
                    var normalized = (_samples[i] + 100f) / 100f;
                    var y = bottom - height * Math.Clamp(normalized, 0, 1);
                    if (first)
                    {
                        geometry.BeginFigure(new Point(x, y), false);
                        first = false;
                    }
                    else
                    {
                        geometry.LineTo(new Point(x, y));
                    }
                }
                geometry.EndFigure(false);
            }
            context.DrawGeometry(new SolidColorBrush(Color.FromArgb((byte)(35 * _spectrumOpacity), 74, 174, 255)), null, points);
            context.DrawGeometry(null,
                new Pen(new SolidColorBrush(Color.FromArgb((byte)(255 * _spectrumOpacity), 74, 174, 255)), 1.5),
                points);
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
}
