using System;
using System.Collections.Generic;
using System.Globalization;
using Avalonia;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal readonly record struct PanoramaSsbMarker(
    SsbDetection Detection, double X, Rect? Label, int Level, bool Active, int SourceOrdinal = 0);

internal static class SsbMarkerFrequency
{
    internal static double? BeforeRaster(SsbDetection detection, double carrierOffsetHz) =>
        detection.SelectedCarrierBeforeRasterHz
        ?? BeforeRaster(detection.EstimatedFrequencyHz, detection.Mode, carrierOffsetHz);

    internal static double Difference(SsbDetection detection, double rawHz) => detection.FrequencyHz - rawHz;

    internal static bool UsesHarmonic(SsbDetection detection) => detection.CarrierSource == SsbCarrierSource.Harmonic;

    internal static double? BeforeRaster(double estimatedHz, SsbMode mode, double carrierOffsetHz)
    {
        if (!double.IsFinite(estimatedHz) || estimatedHz <= 0 || !double.IsFinite(carrierOffsetHz))
            return null;
        var frequency = estimatedHz + (mode == SsbMode.Usb ? -carrierOffsetHz : carrierOffsetHz);
        return double.IsFinite(frequency) && frequency > 0 ? frequency : null;
    }

    internal static double? ShadowPosition(double? rawHz, double finalHz, double startHz, double endHz, double width,
        bool showCoincident = false)
    {
        if (rawHz is not double raw || !double.IsFinite(raw) || width <= 0 || endHz <= startHz
            || raw < startHz || raw > endHz || (!showCoincident && Math.Abs(raw - finalHz) < 0.5))
            return null;
        return (raw - startHz) / (endHz - startHz) * width;
    }
}

internal sealed class PanoramaSsbMarkers
{
    internal const double LabelHeight = 14;
    internal const double LevelHeight = 14.5;
    private readonly Dictionary<(long, SsbMode), int> _previousLevels = new();

    internal static double Position(long frequencyHz, PanoramaRange range, double width) =>
        (frequencyHz - range.StartHz) / (range.EndHz - range.StartHz) * width;

    internal static string Label(long frequencyHz) =>
        (frequencyHz / 1_000_000d).ToString("0.0000", CultureInfo.InvariantCulture);

    internal PanoramaSsbMarker[] Layout(IReadOnlyList<SsbDetection> detections, PanoramaRange range,
        double width, double top, long? frequency, (long, SsbMode)? hovered)
    {
        if (width <= 0 || range.EndHz <= range.StartHz)
            return [];
        var candidates = new List<PanoramaSsbMarker>(detections.Count);
        var ordinals = new Dictionary<(long, SsbMode), int>();
        foreach (var detection in detections)
        {
            if (detection.FrequencyHz < range.StartHz || detection.FrequencyHz > range.EndHz)
                continue;
            var key = (detection.FrequencyHz, detection.Mode);
            ordinals.TryGetValue(key, out var ordinal);
            ordinals[key] = ordinal + 1;
            candidates.Add(new PanoramaSsbMarker(detection, Position(detection.FrequencyHz, range, width),
                null, -1, detection.FrequencyHz == frequency, ordinal));
        }
        candidates.Sort((a, b) =>
        {
            var ap = (a.Active ? 2 : 0) + (hovered == (a.Detection.FrequencyHz, a.Detection.Mode) ? 4 : 0);
            var bp = (b.Active ? 2 : 0) + (hovered == (b.Detection.FrequencyHz, b.Detection.Mode) ? 4 : 0);
            var priority = bp.CompareTo(ap);
            return priority != 0 ? priority : a.X.CompareTo(b.X);
        });
        var occupied = new List<Rect>[3] { new(), new(), new() };
        var nextLevels = new Dictionary<(long, SsbMode), int>();
        for (var i = 0; i < candidates.Count; i++)
        {
            var marker = candidates[i];
            var key = (marker.Detection.FrequencyHz, marker.Detection.Mode);
            // Width covers the bold 11-DIP label, including horizontal padding.
            var labelWidth = Math.Min(width, Label(marker.Detection.FrequencyHz).Length * 7.5 + 10);
            var left = Math.Clamp(marker.X - labelWidth / 2, 0, width - labelWidth);
            var preferred = _previousLevels.TryGetValue(key, out var previous) ? previous : 0;
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var level = attempt == 0 ? preferred : attempt <= preferred ? attempt - 1 : attempt;
                var rect = new Rect(left, top + level * LevelHeight, labelWidth, LabelHeight);
                var overlaps = false;
                foreach (var used in occupied[level])
                    if (rect.Left < used.Right + 2 && rect.Right + 2 > used.Left)
                    {
                        overlaps = true;
                        break;
                    }
                if (overlaps)
                    continue;
                occupied[level].Add(rect);
                nextLevels[key] = level;
                candidates[i] = marker with { Label = rect, Level = level };
                break;
            }
        }
        _previousLevels.Clear();
        foreach (var item in nextLevels)
            _previousLevels[item.Key] = item.Value;
        return candidates.ToArray();
    }

    internal static PanoramaSsbMarker? HitTest(
        IReadOnlyList<PanoramaSsbMarker> markers, Point point, double top, double bottom)
    {
        foreach (var marker in markers)
            if (marker.Label is { } label && label.Inflate(2).Contains(point))
                return marker;
        PanoramaSsbMarker? closest = null;
        var distance = 7d;
        foreach (var marker in markers)
        {
            if (point.Y < top || point.Y > bottom)
                continue;
            var delta = Math.Abs(point.X - marker.X);
            if (delta <= distance)
            {
                distance = delta;
                closest = marker;
            }
        }
        return closest;
    }
}
