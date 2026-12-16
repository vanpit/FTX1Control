using System;
using System.Collections.Generic;
using System.Linq;

namespace FTX1Control.Services;

internal readonly record struct SsbDetectionOsdItem(
    long FrequencyHz, SsbMode Mode, double SignalToNoiseDb, int ConfidencePercent,
    bool IsInWaterfallRange = true);

internal enum SsbDetectionOsdSortOrder
{
    Frequency,
    SignalStrength,
    Confidence
}

internal readonly record struct SsbDetectionOsdSelection(
    IReadOnlyList<SsbDetectionOsdItem> Items,
    int TotalDetectionCount,
    int BandPlanFilteredCount,
    int LimitFilteredCount);

internal static class SsbDetectionOsdLogic
{
    internal const double SignalStrengthReorderThresholdDb = 1.5;

    internal static SsbDetectionOsdSelection SelectItems(
        IReadOnlyList<SsbDetection> detections, double spectrumMinimumHz, double spectrumMaximumHz,
        double viewportMinimumHz, double viewportMaximumHz, SsbMode mode,
        SsbDetectionBandPlanFilter bandPlanFilter, bool limitEnabled, int maximumItems,
        SsbDetectionOsdSortOrder sortOrder, bool restrictToAmateurBands,
        bool confidenceFilterEnabled = false, int minimumConfidencePercent = 70)
    {
        var current = detections
            .Where(detection => detection.Mode == mode
                && detection.FrequencyHz >= spectrumMinimumHz && detection.FrequencyHz <= spectrumMaximumHz)
            .GroupBy(detection => (detection.FrequencyHz, detection.Mode))
            .Select(group => group.First())
            .ToArray();
        var totalDetectionCount = current.Length;
        var hamFiltered = restrictToAmateurBands
            ? current.Where(detection => IaruRegion1BandPlan.IsAmateurFrequency(detection.FrequencyHz)).ToArray()
            : current;
        var filteredByBandPlan = hamFiltered
            .Where(detection => !IaruRegion1BandPlan.IsFiltered(detection, bandPlanFilter))
            .Select(detection => new SsbDetectionOsdItem(
                detection.FrequencyHz, detection.Mode, detection.SignalToNoiseDb,
                detection.DetectionConfidencePercent,
                detection.FrequencyHz >= viewportMinimumHz && detection.FrequencyHz <= viewportMaximumHz))
            .ToArray();
        var bandPlanFilteredCount = current.Length - filteredByBandPlan.Length;
        if (confidenceFilterEnabled)
        {
            filteredByBandPlan = filteredByBandPlan
                .Where(item => item.ConfidencePercent >= Math.Clamp(minimumConfidencePercent, 0, 100))
                .ToArray();
        }
        var maximum = Math.Clamp(maximumItems, 1, 100);
        var selected = limitEnabled
            ? filteredByBandPlan
                .OrderByDescending(item => NormalizeSignalToNoiseDb(item.SignalToNoiseDb))
                .ThenBy(item => item.FrequencyHz)
                .Take(maximum)
                .ToArray()
            : filteredByBandPlan;
        var limitFilteredCount = filteredByBandPlan.Length - selected.Length;
        var ordered = sortOrder switch
        {
            SsbDetectionOsdSortOrder.SignalStrength => selected
                .OrderByDescending(item => NormalizeSignalToNoiseDb(item.SignalToNoiseDb))
                .ThenBy(item => item.FrequencyHz)
                .ToArray(),
            SsbDetectionOsdSortOrder.Confidence => selected
                .OrderByDescending(item => item.ConfidencePercent)
                .ThenBy(item => item.FrequencyHz)
                .ToArray(),
            _ => selected.OrderBy(item => item.FrequencyHz).ToArray()
        };
        return new SsbDetectionOsdSelection(
            ordered, totalDetectionCount, bandPlanFilteredCount, limitFilteredCount);
    }

    internal static IReadOnlyList<SsbDetectionOsdItem> StabilizeSignalStrengthOrder(
        IReadOnlyList<SsbDetectionOsdItem> items,
        IReadOnlyList<(long FrequencyHz, SsbMode Mode)> previousOrder)
    {
        if (previousOrder.Count == 0 || items.Count < 2)
            return items
                .OrderByDescending(item => NormalizeSignalToNoiseDb(item.SignalToNoiseDb))
                .ThenBy(item => item.FrequencyHz)
                .ToArray();

        var previousRanks = previousOrder
            .Select((key, rank) => (key, rank))
            .ToDictionary(item => item.key, item => item.rank);
        var ordered = items
            .OrderBy(item => previousRanks.TryGetValue((item.FrequencyHz, item.Mode), out var rank)
                ? rank : int.MaxValue)
            .ThenBy(item => item.FrequencyHz)
            .ToArray();
        var result = ordered.ToList();
        for (var pass = 0; pass < result.Count; pass++)
        {
            var changed = false;
            for (var index = result.Count - 1; index > 0; index--)
            {
                var left = result[index - 1];
                var right = result[index];
                var leftSnr = NormalizeSignalToNoiseDb(left.SignalToNoiseDb);
                var rightSnr = NormalizeSignalToNoiseDb(right.SignalToNoiseDb);
                if (rightSnr > leftSnr + SignalStrengthReorderThresholdDb
                    || rightSnr == leftSnr && right.FrequencyHz < left.FrequencyHz)
                {
                    result[index - 1] = right;
                    result[index] = left;
                    changed = true;
                }
            }
            if (!changed)
                break;
        }
        return result;
    }

    internal static IReadOnlyList<SsbDetectionOsdItem> StabilizeConfidenceOrder(
        IReadOnlyList<SsbDetectionOsdItem> items,
        IReadOnlyList<(long FrequencyHz, SsbMode Mode)> previousOrder)
    {
        if (previousOrder.Count == 0 || items.Count < 2)
            return items
                .OrderByDescending(item => item.ConfidencePercent)
                .ThenBy(item => item.FrequencyHz)
                .ToArray();
        var previousRanks = previousOrder
            .Select((key, rank) => (key, rank))
            .ToDictionary(item => item.key, item => item.rank);
        var result = items
            .OrderBy(item => previousRanks.TryGetValue((item.FrequencyHz, item.Mode), out var rank)
                ? rank : int.MaxValue)
            .ThenBy(item => item.FrequencyHz)
            .ToList();
        for (var pass = 0; pass < result.Count; pass++)
        {
            var changed = false;
            for (var index = result.Count - 1; index > 0; index--)
            {
                var left = result[index - 1];
                var right = result[index];
                if (right.ConfidencePercent > left.ConfidencePercent + 3
                    || right.ConfidencePercent == left.ConfidencePercent && right.FrequencyHz < left.FrequencyHz)
                {
                    result[index - 1] = right;
                    result[index] = left;
                    changed = true;
                }
            }
            if (!changed)
                break;
        }
        return result;
    }

    internal static double NormalizeSignalToNoiseDb(double signalToNoiseDb) =>
        double.IsFinite(signalToNoiseDb) ? signalToNoiseDb : double.NegativeInfinity;

    internal static int GetSignalStrengthLevel(double signalToNoiseDb)
    {
        if (!double.IsFinite(signalToNoiseDb))
            return 0;
        if (signalToNoiseDb >= 18)
            return 5;
        if (signalToNoiseDb >= 12)
            return 4;
        if (signalToNoiseDb >= 8)
            return 3;
        if (signalToNoiseDb >= 4)
            return 2;
        return 1;
    }

    internal static bool ShouldShow(bool tuningFrameVisible, bool sdrEnabled, bool detectorEnabled,
        bool listEnabled, bool currentDataAvailable, SsbMode? mode, bool transmitting) =>
        tuningFrameVisible && sdrEnabled && detectorEnabled && listEnabled && currentDataAvailable
        && mode is SsbMode.Usb or SsbMode.Lsb && !transmitting;
}
