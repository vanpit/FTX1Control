using System;
using System.Collections.Generic;
using System.Linq;

namespace FTX1Control.Services;

internal sealed record SsbDetectionMatch(
    SsbDetectionCombination Method, SsbMode Mode, double? EdgeShapeHz, double? TemporalHz,
    double? DifferenceHz, bool Matched, long? OutputFrequencyHz)
{
    public bool Held { get; init; }
}

internal sealed record SsbCombinationResult(
    IReadOnlyList<SsbDetection> Detections, IReadOnlyList<SsbDetectionMatch> Matches);

internal static class SsbDetectionCombiner
{
    internal static IReadOnlyList<SsbDetection> RevalidateHeldAfterMaskChange(
        IReadOnlyList<SsbDetection> previous, IReadOnlyList<SsbDetection> before,
        IReadOnlyList<SsbDetection> after, SsbDetectorOptions options)
    {
        var tolerance = Math.Max(600, options.SmoothingHz * 3);
        return previous.Where(track =>
        {
            if (track.CombinationMatch?.TemporalHz is not double frequency)
                return true;
            bool Matches(SsbDetection detection) => detection.Mode == track.Mode
                && Math.Abs(detection.EstimatedFrequencyHz - frequency) <= tolerance;
            if (after.Any(Matches))
                return true;
            return !before.Any(Matches);
        }).ToArray();
    }

    internal static SsbCombinationResult Combine(
        IReadOnlyList<SsbDetection> edges, IReadOnlyList<SsbDetection> temporal,
        IReadOnlyList<SsbDetection> previous, SsbDetectorOptions options, DateTime now)
    {
        var settings = options.Temporal;
        var and = settings.Mode == SsbTemporalMode.AdditionalDetections
            && settings.Combination == SsbDetectionCombination.And;
        var pairs = (from edge in edges.Select((value, index) => (value, index))
                     from time in temporal.Select((value, index) => (value, index))
                     where edge.value.Mode == time.value.Mode
                     let distance = Math.Abs(edge.value.EstimatedFrequencyHz - time.value.EstimatedFrequencyHz)
                     where distance <= settings.MatchToleranceHz
                     orderby distance, edge.index, time.index
                     select (Edge: edge.index, Temporal: time.index, Distance: distance)).ToArray();
        var usedEdges = new HashSet<int>();
        var usedTemporal = new HashSet<int>();
        var usedPrevious = new HashSet<int>();
        var matches = new List<SsbDetectionMatch>();
        var output = new List<SsbDetection>();
        var hold = TimeSpan.FromSeconds(options.HoldSeconds);

        foreach (var pair in pairs)
        {
            if (usedEdges.Contains(pair.Edge) || usedTemporal.Contains(pair.Temporal))
                continue;
            usedEdges.Add(pair.Edge);
            usedTemporal.Add(pair.Temporal);
            var edge = edges[pair.Edge];
            var time = temporal[pair.Temporal];
            var carrier = Carrier(edge.EstimatedFrequencyHz, time.EstimatedFrequencyHz, settings.CombinedCarrier);
            var frequency = and
                ? SsbSignalDetector.RoundAbsoluteFrequency(carrier + (edge.Mode == SsbMode.Usb
                    ? -options.CarrierOffsetHz : options.CarrierOffsetHz), options.FrequencyRasterHz)
                : edge.FrequencyHz;
            var match = new SsbDetectionMatch(settings.Combination, edge.Mode,
                edge.EstimatedFrequencyHz, time.EstimatedFrequencyHz, pair.Distance, true, frequency);
            matches.Add(match);
            if (!and)
                continue;
            var confirmed = edge.LastDetectedUtc < time.LastDetectedUtc ? edge.LastDetectedUtc : time.LastDetectedUtc;
            if (now - confirmed > hold)
                continue;
            var prior = Enumerable.Range(0, previous.Count)
                .Where(i => !usedPrevious.Contains(i) && previous[i].Mode == edge.Mode
                    && previous[i].CombinationMatch?.EdgeShapeHz is double oldEdge
                    && Math.Abs(oldEdge - edge.EstimatedFrequencyHz) <= Math.Max(600, options.SmoothingHz * 3))
                .OrderBy(i => Math.Abs(previous[i].CombinationMatch!.EdgeShapeHz!.Value - edge.EstimatedFrequencyHz))
                .Cast<int?>().FirstOrDefault();
            if (prior.HasValue)
                usedPrevious.Add(prior.Value);
            output.Add(edge with
            {
                EstimatedFrequencyHz = carrier,
                FrequencyHz = frequency,
                FirstDetectedUtc = prior.HasValue ? previous[prior.Value].FirstDetectedUtc : edge.FirstDetectedUtc,
                LastDetectedUtc = confirmed,
                LastActivityUtc = confirmed,
                CombinationMatch = match
            });
        }

        for (var i = 0; i < edges.Count; i++)
            if (!usedEdges.Contains(i))
                matches.Add(new SsbDetectionMatch(settings.Combination, edges[i].Mode,
                    edges[i].EstimatedFrequencyHz, null, null, false, and ? null : edges[i].FrequencyHz));
        for (var i = 0; i < temporal.Count; i++)
            if (!usedTemporal.Contains(i))
                matches.Add(new SsbDetectionMatch(settings.Combination, temporal[i].Mode,
                    null, temporal[i].EstimatedFrequencyHz, null, false, and ? null : temporal[i].FrequencyHz));
        if (and)
        {
            for (var i = 0; i < previous.Count; i++)
                if (!usedPrevious.Contains(i) && now - previous[i].LastDetectedUtc <= hold)
                {
                    var oldMatch = previous[i].CombinationMatch!;
                    var carrier = Carrier(oldMatch.EdgeShapeHz!.Value, oldMatch.TemporalHz!.Value,
                        settings.CombinedCarrier);
                    var frequency = SsbSignalDetector.RoundAbsoluteFrequency(carrier
                        + (previous[i].Mode == SsbMode.Usb ? -options.CarrierOffsetHz : options.CarrierOffsetHz),
                        options.FrequencyRasterHz);
                    var heldMatch = oldMatch with { Matched = false, Held = true, OutputFrequencyHz = frequency };
                    output.Add(previous[i] with
                    {
                        EstimatedFrequencyHz = carrier,
                        FrequencyHz = frequency,
                        CombinationMatch = heldMatch
                    });
                    matches.Add(heldMatch);
                }
        }
        else
            output.AddRange(edges.Concat(temporal));
        return new SsbCombinationResult(output.ToArray(), matches.ToArray());
    }

    private static double Carrier(double edge, double temporal, SsbCombinedCarrier selection) => selection switch
    {
        SsbCombinedCarrier.Temporal => temporal,
        SsbCombinedCarrier.Average => (edge + temporal) / 2,
        _ => edge
    };
}
