using System;
using System.Collections.Generic;
using System.Linq;

namespace FTX1Control.Services;

internal enum SsbDetectionBandPlanFilter
{
    None,
    ExcludeNarrowDigital,
    ExcludeNarrowAndPreferredDigital
}

[Flags]
internal enum IaruBandPlanCategory
{
    None = 0,
    NarrowBandDigital = 1,
    DigitalPreferred = 2,
    SsbProhibited = 4,
    SsbPreferred = 8,
    AutomaticallyControlledData = 16
}

internal readonly record struct IaruBandPlanSegment(
    long StartHz, long EndHz, IaruBandPlanCategory Categories);

internal static class IaruRegion1BandPlan
{
    internal const double MinimumDominantOverlap = 0.5;
    internal const double FallbackBandwidthHz = 2700;

    private static readonly IaruBandPlanSegment[] Segments =
    [
        new(135_700, 137_800, IaruBandPlanCategory.NarrowBandDigital),
        new(472_000, 475_000, IaruBandPlanCategory.SsbProhibited),
        new(475_000, 479_000, IaruBandPlanCategory.NarrowBandDigital),

        new(1_810_000, 1_838_000, IaruBandPlanCategory.SsbProhibited),
        new(1_838_000, 1_840_000, IaruBandPlanCategory.NarrowBandDigital),
        new(1_840_000, 1_843_000, IaruBandPlanCategory.DigitalPreferred),
        new(1_843_000, 2_000_000, IaruBandPlanCategory.None),

        new(3_500_000, 3_570_000, IaruBandPlanCategory.SsbProhibited),
        new(3_570_000, 3_590_000, IaruBandPlanCategory.NarrowBandDigital),
        new(3_590_000, 3_600_000,
            IaruBandPlanCategory.NarrowBandDigital | IaruBandPlanCategory.AutomaticallyControlledData),
        new(3_600_000, 3_620_000,
            IaruBandPlanCategory.DigitalPreferred | IaruBandPlanCategory.AutomaticallyControlledData),
        new(3_600_000, 3_650_000, IaruBandPlanCategory.SsbPreferred),
        new(3_650_000, 3_700_000, IaruBandPlanCategory.None),
        new(3_700_000, 3_800_000, IaruBandPlanCategory.SsbPreferred),

        new(5_351_500, 5_354_000,
            IaruBandPlanCategory.NarrowBandDigital | IaruBandPlanCategory.SsbProhibited),
        new(5_354_000, 5_366_000, IaruBandPlanCategory.SsbPreferred),
        new(5_366_000, 5_366_500, IaruBandPlanCategory.NarrowBandDigital),

        new(7_000_000, 7_040_000, IaruBandPlanCategory.SsbProhibited),
        new(7_040_000, 7_047_000, IaruBandPlanCategory.NarrowBandDigital),
        new(7_047_000, 7_050_000,
            IaruBandPlanCategory.NarrowBandDigital | IaruBandPlanCategory.AutomaticallyControlledData),
        new(7_050_000, 7_053_000,
            IaruBandPlanCategory.DigitalPreferred | IaruBandPlanCategory.AutomaticallyControlledData),
        new(7_053_000, 7_060_000, IaruBandPlanCategory.DigitalPreferred),
        new(7_060_000, 7_100_000, IaruBandPlanCategory.SsbPreferred),
        new(7_100_000, 7_130_000, IaruBandPlanCategory.None),
        new(7_130_000, 7_200_000, IaruBandPlanCategory.SsbPreferred),

        new(10_100_000, 10_130_000, IaruBandPlanCategory.SsbProhibited),
        new(10_130_000, 10_150_000, IaruBandPlanCategory.NarrowBandDigital),

        new(14_000_000, 14_070_000, IaruBandPlanCategory.SsbProhibited),
        new(14_070_000, 14_089_000, IaruBandPlanCategory.NarrowBandDigital),
        new(14_089_000, 14_099_000,
            IaruBandPlanCategory.NarrowBandDigital | IaruBandPlanCategory.AutomaticallyControlledData),
        new(14_099_000, 14_101_000, IaruBandPlanCategory.SsbProhibited),
        new(14_101_000, 14_112_000,
            IaruBandPlanCategory.DigitalPreferred | IaruBandPlanCategory.AutomaticallyControlledData),
        new(14_112_000, 14_125_000, IaruBandPlanCategory.None),
        new(14_125_000, 14_300_000, IaruBandPlanCategory.SsbPreferred),
        new(14_300_000, 14_350_000, IaruBandPlanCategory.None),

        new(18_068_000, 18_095_000, IaruBandPlanCategory.SsbProhibited),
        new(18_095_000, 18_105_000, IaruBandPlanCategory.NarrowBandDigital),
        new(18_105_000, 18_109_000,
            IaruBandPlanCategory.NarrowBandDigital | IaruBandPlanCategory.AutomaticallyControlledData),
        new(18_109_000, 18_111_000, IaruBandPlanCategory.SsbProhibited),
        new(18_111_000, 18_120_000,
            IaruBandPlanCategory.DigitalPreferred | IaruBandPlanCategory.AutomaticallyControlledData),
        new(18_120_000, 18_168_000, IaruBandPlanCategory.None),

        new(21_000_000, 21_070_000, IaruBandPlanCategory.SsbProhibited),
        new(21_070_000, 21_090_000, IaruBandPlanCategory.NarrowBandDigital),
        new(21_090_000, 21_110_000,
            IaruBandPlanCategory.NarrowBandDigital | IaruBandPlanCategory.AutomaticallyControlledData),
        new(21_110_000, 21_120_000,
            IaruBandPlanCategory.DigitalPreferred | IaruBandPlanCategory.SsbProhibited
                | IaruBandPlanCategory.AutomaticallyControlledData),
        new(21_120_000, 21_149_000, IaruBandPlanCategory.NarrowBandDigital),
        new(21_149_000, 21_151_000, IaruBandPlanCategory.SsbProhibited),
        new(21_151_000, 21_450_000, IaruBandPlanCategory.None),

        new(24_890_000, 24_915_000, IaruBandPlanCategory.SsbProhibited),
        new(24_915_000, 24_925_000, IaruBandPlanCategory.NarrowBandDigital),
        new(24_925_000, 24_929_000,
            IaruBandPlanCategory.NarrowBandDigital | IaruBandPlanCategory.AutomaticallyControlledData),
        new(24_929_000, 24_931_000, IaruBandPlanCategory.SsbProhibited),
        new(24_931_000, 24_940_000,
            IaruBandPlanCategory.DigitalPreferred | IaruBandPlanCategory.AutomaticallyControlledData),
        new(24_940_000, 24_990_000, IaruBandPlanCategory.None),

        new(28_000_000, 28_070_000, IaruBandPlanCategory.SsbProhibited),
        new(28_070_000, 28_120_000, IaruBandPlanCategory.NarrowBandDigital),
        new(28_120_000, 28_150_000,
            IaruBandPlanCategory.NarrowBandDigital | IaruBandPlanCategory.AutomaticallyControlledData),
        new(28_150_000, 28_190_000, IaruBandPlanCategory.NarrowBandDigital),
        new(28_190_000, 28_225_000, IaruBandPlanCategory.SsbProhibited),
        new(28_225_000, 28_300_000, IaruBandPlanCategory.None),
        new(28_300_000, 28_320_000,
            IaruBandPlanCategory.DigitalPreferred | IaruBandPlanCategory.AutomaticallyControlledData),
        new(28_320_000, 29_100_000, IaruBandPlanCategory.None),

        new(29_100_000, 29_200_000, IaruBandPlanCategory.SsbProhibited),
        new(29_200_000, 29_300_000,
            IaruBandPlanCategory.DigitalPreferred | IaruBandPlanCategory.AutomaticallyControlledData),
        new(29_300_000, 29_510_000, IaruBandPlanCategory.SsbProhibited),
        new(29_510_000, 29_520_000, IaruBandPlanCategory.SsbProhibited),
        new(29_520_000, 29_700_000, IaruBandPlanCategory.SsbProhibited)
    ];

    // Region 1 envelopes include bands whose actual allocations vary by country.
    private static readonly (long StartHz, long EndHz)[] AmateurBands =
    [
        (135_700, 137_800),
        (472_000, 479_000),
        (1_810_000, 2_000_000),
        (3_500_000, 3_800_000),
        (5_351_500, 5_366_500),
        (7_000_000, 7_200_000),
        (10_100_000, 10_150_000),
        (14_000_000, 14_350_000),
        (18_068_000, 18_168_000),
        (21_000_000, 21_450_000),
        (24_890_000, 24_990_000),
        (28_000_000, 29_700_000),
        (50_000_000, 54_000_000),
        (70_000_000, 70_500_000),
        (144_000_000, 146_000_000),
        (430_000_000, 440_000_000)
    ];

    private static readonly (long StartHz, long EndHz)[] SsbRanges = BuildSsbRanges();

    private static (long StartHz, long EndHz)[] BuildSsbRanges()
    {
        var boundaries = Segments.SelectMany(segment => new[] { segment.StartHz, segment.EndHz })
            .Distinct().OrderBy(frequency => frequency).ToArray();
        var ranges = new List<(long StartHz, long EndHz)>();
        for (var i = 0; i + 1 < boundaries.Length; i++)
        {
            var start = boundaries[i];
            var end = boundaries[i + 1];
            if (!IsSsbEmissionFrequency(start))
                continue;
            if (ranges.Count > 0 && ranges[^1].EndHz == start)
                ranges[^1] = (ranges[^1].StartHz, end);
            else
                ranges.Add((start, end));
        }
        return ranges.ToArray();
    }

    internal static IReadOnlyList<(long StartHz, long EndHz)> GetSsbRanges() => SsbRanges;

    internal static bool IsAmateurFrequency(long frequencyHz) =>
        AmateurBands.Any(band => frequencyHz >= band.StartHz && frequencyHz < band.EndHz);

    internal static bool IsSsbEmissionFrequency(long frequencyHz)
    {
        var excludedAtFrequency = Segments.Any(segment =>
            frequencyHz >= segment.StartHz && frequencyHz < segment.EndHz
            && (segment.Categories & (IaruBandPlanCategory.SsbProhibited
                | IaruBandPlanCategory.NarrowBandDigital
                | IaruBandPlanCategory.DigitalPreferred)) != 0);
        if (excludedAtFrequency)
            return false;

        var allowedSegments = Segments
            .Where(segment =>
                (segment.Categories & IaruBandPlanCategory.SsbPreferred) != 0
                || segment.Categories == IaruBandPlanCategory.None
                )
            .ToArray();
        return allowedSegments.Any(segment => frequencyHz >= segment.StartHz && frequencyHz < segment.EndHz);
    }

    internal static bool IsOutsideSsbEmissionRanges(SsbDetection detection)
    {
        if (!TryGetEmissionBand(detection, out var startHz, out var endHz))
            return false;
        return IsOutsideSsbEmissionRanges(startHz, endHz);
    }

    internal static bool IsOutsideSsbEmissionRanges(double startHz, double endHz)
    {
        if (!double.IsFinite(startHz) || !double.IsFinite(endHz) || startHz <= 0 || endHz <= startHz)
            return false;
        var allowedSegments = Segments
            .Where(segment =>
                (segment.Categories & IaruBandPlanCategory.SsbPreferred) != 0
                || segment.Categories == IaruBandPlanCategory.None)
            .Select(segment => (Start: Math.Max(startHz, (double)segment.StartHz),
                End: Math.Min(endHz, (double)segment.EndHz)))
            .Where(segment => segment.End > segment.Start)
            .OrderBy(segment => segment.Start)
            .ThenBy(segment => segment.End)
            .ToArray();
        var excludedSegments = Segments
            .Where(segment => (segment.Categories & (IaruBandPlanCategory.SsbProhibited
                | IaruBandPlanCategory.NarrowBandDigital
                | IaruBandPlanCategory.DigitalPreferred)) != 0)
            .Select(segment => (Start: Math.Max(startHz, (double)segment.StartHz),
                End: Math.Min(endHz, (double)segment.EndHz)))
            .Where(segment => segment.End > segment.Start)
            .OrderBy(segment => segment.Start)
            .ThenBy(segment => segment.End)
            .ToArray();
        if (allowedSegments.Length == 0)
            return true;

        var coveredHz = 0d;
        var coveredStart = allowedSegments[0].Start;
        var coveredEnd = allowedSegments[0].End;
        foreach (var segment in allowedSegments.Skip(1))
        {
            if (segment.Start <= coveredEnd)
            {
                coveredEnd = Math.Max(coveredEnd, segment.End);
                continue;
            }
            coveredHz += coveredEnd - coveredStart;
            coveredStart = segment.Start;
            coveredEnd = segment.End;
        }
        coveredHz += coveredEnd - coveredStart;

        if (excludedSegments.Length != 0)
        {
            var excludedFromAllowedHz = 0d;
            foreach (var excluded in excludedSegments)
            {
                foreach (var allowed in allowedSegments)
                {
                    var overlapStart = Math.Max(excluded.Start, allowed.Start);
                    var overlapEnd = Math.Min(excluded.End, allowed.End);
                    if (overlapEnd > overlapStart)
                        excludedFromAllowedHz += overlapEnd - overlapStart;
                }
            }
            coveredHz = Math.Max(0, coveredHz - excludedFromAllowedHz);
        }
        return coveredHz / (endHz - startHz) < MinimumDominantOverlap;
    }

    internal static (long StartHz, long EndHz)? FindAmateurBand(long frequencyHz)
    {
        foreach (var band in AmateurBands)
            if (frequencyHz >= band.StartHz && frequencyHz < band.EndHz)
                return band;
        return null;
    }

    internal static IEnumerable<double> GetVisibleAmateurBandBoundaries(double startHz, double endHz)
    {
        if (!double.IsFinite(startHz) || !double.IsFinite(endHz) || endHz < startHz)
            yield break;
        foreach (var band in AmateurBands)
        {
            if (band.StartHz >= startHz && band.StartHz <= endHz)
                yield return band.StartHz;
            if (band.EndHz >= startHz && band.EndHz <= endHz)
                yield return band.EndHz;
        }
    }

    internal static bool IsFiltered(SsbDetection detection, SsbDetectionBandPlanFilter filter)
    {
        if (filter == SsbDetectionBandPlanFilter.None
            || !TryGetEmissionBand(detection, out var startHz, out var endHz))
            return false;

        var excludedSegments = Segments
            .Where(segment => (segment.Categories & IaruBandPlanCategory.SsbProhibited) != 0
                || filter == SsbDetectionBandPlanFilter.ExcludeNarrowDigital
                    && (segment.Categories & IaruBandPlanCategory.NarrowBandDigital) != 0
                || filter == SsbDetectionBandPlanFilter.ExcludeNarrowAndPreferredDigital
                    && (segment.Categories & (IaruBandPlanCategory.NarrowBandDigital
                        | IaruBandPlanCategory.DigitalPreferred)) != 0)
            .Select(segment => (Start: Math.Max(startHz, segment.StartHz),
                End: Math.Min(endHz, segment.EndHz)))
            .Where(segment => segment.End > segment.Start)
            .OrderBy(segment => segment.Start)
            .ThenBy(segment => segment.End)
            .ToArray();
        if (excludedSegments.Length == 0)
            return false;

        var coveredHz = 0d;
        var coveredStart = excludedSegments[0].Start;
        var coveredEnd = excludedSegments[0].End;
        foreach (var segment in excludedSegments.Skip(1))
        {
            if (segment.Start <= coveredEnd)
            {
                coveredEnd = Math.Max(coveredEnd, segment.End);
                continue;
            }
            coveredHz += coveredEnd - coveredStart;
            coveredStart = segment.Start;
            coveredEnd = segment.End;
        }
        coveredHz += coveredEnd - coveredStart;
        return coveredHz / (endHz - startHz) >= MinimumDominantOverlap;
    }

    internal static bool TryGetEmissionBand(SsbDetection detection, out double startHz, out double endHz)
    {
        startHz = detection.BandStartFrequencyHz;
        endHz = detection.BandEndFrequencyHz;
        if (double.IsFinite(startHz) && double.IsFinite(endHz) && startHz > 0 && endHz > startHz)
            return true;

        var carrierHz = double.IsFinite(detection.EstimatedFrequencyHz) && detection.EstimatedFrequencyHz > 0
            ? detection.EstimatedFrequencyHz
            : double.IsFinite(detection.EdgeFrequencyHz) && detection.EdgeFrequencyHz > 0
                ? detection.EdgeFrequencyHz
                : detection.FrequencyHz;
        var bandwidthHz = double.IsFinite(detection.BandwidthHz) && detection.BandwidthHz > 0
            ? detection.BandwidthHz
            : FallbackBandwidthHz;
        if (carrierHz <= 0 || !double.IsFinite(bandwidthHz))
            return false;

        if (detection.Mode == SsbMode.Usb)
        {
            startHz = carrierHz;
            endHz = carrierHz + bandwidthHz;
        }
        else
        {
            startHz = carrierHz - bandwidthHz;
            endHz = carrierHz;
        }
        return startHz > 0 && endHz > startHz;
    }
}
