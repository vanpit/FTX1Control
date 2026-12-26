using System;
using System.Collections.Generic;
using System.Linq;

namespace FTX1Control.Services;

internal sealed record SsbDetectionMatch(
    SsbDetectionCombination Method, SsbMode Mode, double? EdgeShapeHz, double? TemporalHz,
    double? DifferenceHz, bool Matched, long? OutputFrequencyHz)
{
    public bool Held { get; init; }
    public bool Recovered { get; init; }
}

internal sealed record SsbCombinationResult(
    IReadOnlyList<SsbDetection> Detections, IReadOnlyList<SsbDetectionMatch> Matches);

internal static class SsbDetectionCombiner
{
    internal static SsbCombinationResult Combine(
        IReadOnlyList<SsbDetection> edges, IReadOnlyList<SsbDetection> temporal,
        IReadOnlyList<SsbDetection> previous, SsbDetectorOptions options, DateTime now,
        IReadOnlyList<SsbDetection>? recoveryEdges = null,
        IReadOnlyList<SsbCandidateDiagnostics>? evidence = null,
        Func<double, double, bool>? stationaryFilter = null)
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
            var carrier = Carrier(edge.EstimatedFrequencyHz, time.EstimatedFrequencyHz, edge.Mode, settings.CombinedCarrier);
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
                if (!usedPrevious.Contains(i) && previous[i].CombinationMatch?.Recovered != true
                    && now - previous[i].LastDetectedUtc <= hold)
                {
                    var oldMatch = previous[i].CombinationMatch!;
                    var carrier = Carrier(oldMatch.EdgeShapeHz!.Value, oldMatch.TemporalHz!.Value,
                        oldMatch.Mode, settings.CombinedCarrier);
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
        if (and && recoveryEdges is { Count: > 0 } && evidence is not null)
            Recover(recoveryEdges, evidence, options, now, stationaryFilter, output, matches);
        return new SsbCombinationResult(output.ToArray(), matches.ToArray());
    }

    // A recovered edge needs fresh evidence on every publication. It cannot
    // displace a normal match or extend a track through the ordinary hold.
    private static void Recover(IReadOnlyList<SsbDetection> edges, IReadOnlyList<SsbCandidateDiagnostics> evidence,
        SsbDetectorOptions options, DateTime now, Func<double, double, bool>? stationaryFilter,
        List<SsbDetection> output, List<SsbDetectionMatch> matches)
    {
        var tolerance = Math.Min(200, options.Temporal.MatchToleranceHz);
        var freshness = TimeSpan.FromSeconds(1);
        var pairs = new List<(SsbDetection Edge, SsbDetection Time, double Distance)>();
        foreach (var edge in edges)
        {
            if (now - edge.LastDetectedUtc > freshness
                || (options.LimitToIaruRegion1SsbRanges && IaruRegion1BandPlan.IsOutsideSsbEmissionRanges(edge))
                || stationaryFilter?.Invoke(edge.BandStartFrequencyHz, edge.BandEndFrequencyHz) == true)
                continue;
            foreach (var candidate in evidence)
            {
                if (candidate.Mode != edge.Mode || Math.Abs(candidate.EdgeHz - edge.EstimatedFrequencyHz) > 300
                    || candidate.Status is not (SsbCandidateStatus.TemporalAccepted or SsbCandidateStatus.TemporalNmsRejected)
                    || candidate.TrackAfter is not { } track || now - track.LastDetectedUtc > freshness)
                    continue;
                var distance = Math.Abs(track.EstimatedFrequencyHz - edge.EstimatedFrequencyHz);
                if (distance > tolerance)
                    continue;
                var values = candidate.Components;
                if (values["IndependentConfirmations"] < 10 || values["TemporalConfidence"] < 0.85
                    || values["EdgeContrastDb"] < 10 || values["SignalToNoiseDb"] < 6
                    || stationaryFilter?.Invoke(track.BandStartFrequencyHz, track.BandEndFrequencyHz) == true)
                    continue;
                pairs.Add((edge, track, distance));
            }
        }
        foreach (var (edge, time, distance) in pairs.OrderBy(pair => pair.Distance))
        {
            var carrier = Carrier(edge.EstimatedFrequencyHz, time.EstimatedFrequencyHz,
                edge.Mode, options.Temporal.CombinedCarrier);
            var frequency = SsbSignalDetector.RoundAbsoluteFrequency(carrier
                + (edge.Mode == SsbMode.Usb ? -options.CarrierOffsetHz : options.CarrierOffsetHz),
                options.FrequencyRasterHz);
            if (output.Any(d => d.Mode == edge.Mode && (Math.Abs(d.FrequencyHz - frequency) <= 1000
                || (d.CombinationMatch?.Recovered == true && Math.Abs(d.EdgeFrequencyHz - edge.EdgeFrequencyHz) < 2500))))
                continue;
            var match = new SsbDetectionMatch(SsbDetectionCombination.And, edge.Mode,
                edge.EstimatedFrequencyHz, time.EstimatedFrequencyHz, distance, true, frequency) { Recovered = true };
            matches.Add(match);
            output.Add(edge with { FrequencyHz = frequency, EstimatedFrequencyHz = carrier, CombinationMatch = match });
        }
    }

    internal static double Carrier(double edge, double temporal, SsbMode mode, SsbCombinedCarrier selection) => selection switch
    {
        SsbCombinedCarrier.Temporal => temporal,
        SsbCombinedCarrier.Average => (edge + temporal) / 2,
        SsbCombinedCarrier.CloserToSideband => mode == SsbMode.Usb ? Math.Max(edge, temporal) : Math.Min(edge, temporal),
        _ => edge
    };
}
