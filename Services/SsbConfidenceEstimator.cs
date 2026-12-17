using System;
using System.Collections.Generic;
using System.Linq;

namespace FTX1Control.Services;

internal sealed record SsbConfidenceDiagnostics(
    double Shape, double FrequencyStability, double? Temporal, double Repeatability,
    double ObservationTime, double Width, double Snr,
    double NarrowLinePenalty, double StationaryPenalty, double PeriodicPenalty,
    double ImpulsivePenalty, double CarrierPenalty, double EdgePenalty,
    double AdjacentEmissionPenalty, double ActivityDutyCycle,
    int IndependentConfirmations, int Reappearances, double SecondsSinceConfirmation,
    IReadOnlyList<string> Reasons);

internal sealed class SsbConfidenceEstimator
{
    private const double HoldGraceSeconds = 30;
    private const double MaximumTrackAgeSeconds = 120;
    private const double ConfidenceReorderThresholdPercent = 3;

    private static readonly (string Name, double Weight)[] PositiveWeights =
    [
        ("Shape", 25), ("FrequencyStability", 15), ("Temporal", 20),
        ("Repeatability", 15), ("ObservationTime", 10), ("Width", 10), ("Snr", 5)
    ];

    private sealed class Track
    {
        internal double Confidence = 35;
        internal DateTime FirstSeenUtc;
        internal DateTime LastSeenUtc;
        internal DateTime LastActivityUtc;
        internal DateTime LastConfirmationUtc;
        internal DateTime LastConfirmedObservationUtc;
        internal int Confirmations;
        internal int Reappearances;
        internal double ActiveSeconds;
        internal double TotalTrackedSeconds;
        internal readonly Queue<(DateTime Time, double Width, double Frequency)> Samples = new();
    }

    private readonly Dictionary<(long FrequencyHz, SsbMode Mode), Track> _tracks = new();

    internal SsbConfidenceEstimator Clone()
    {
        var copy = new SsbConfidenceEstimator();
        foreach (var (key, source) in _tracks)
        {
            var track = new Track
            {
                Confidence = source.Confidence,
                FirstSeenUtc = source.FirstSeenUtc,
                LastSeenUtc = source.LastSeenUtc,
                LastActivityUtc = source.LastActivityUtc,
                LastConfirmationUtc = source.LastConfirmationUtc,
                LastConfirmedObservationUtc = source.LastConfirmedObservationUtc,
                Confirmations = source.Confirmations,
                Reappearances = source.Reappearances,
                ActiveSeconds = source.ActiveSeconds,
                TotalTrackedSeconds = source.TotalTrackedSeconds
            };
            foreach (var sample in source.Samples)
                track.Samples.Enqueue(sample);
            copy._tracks.Add(key, track);
        }
        return copy;
    }

    internal IReadOnlyList<SsbDetection> Update(
        IReadOnlyList<SsbDetection> detections,
        SsbTemporalDiagnosticsSnapshot? temporalDiagnostics,
        DateTime now)
    {
        updated.Clear();
        var seen = new HashSet<(long FrequencyHz, SsbMode Mode)>();
        foreach (var detection in detections)
        {
            var key = (detection.FrequencyHz, detection.Mode);
            seen.Add(key);
            if (!_tracks.TryGetValue(key, out var track))
            {
                track = new Track
                {
                    FirstSeenUtc = now,
                    LastSeenUtc = now,
                    LastActivityUtc = detection.LastActivityUtc != default && detection.LastActivityUtc <= now
                        ? detection.LastActivityUtc : now,
                    LastConfirmationUtc = now,
                    LastConfirmedObservationUtc = now
                };
                _tracks.Add(key, track);
            }

            var realActivity = detection.LastActivityUtc != default
                && detection.LastActivityUtc <= now
                && now - detection.LastActivityUtc <= TimeSpan.FromSeconds(2);
            if (detection.LastActivityUtc <= now && detection.LastActivityUtc > track.LastActivityUtc)
                track.LastActivityUtc = detection.LastActivityUtc;
            if (now - track.LastSeenUtc > TimeSpan.FromSeconds(2))
            {
                if (now - track.LastSeenUtc > TimeSpan.FromSeconds(5) && track.LastSeenUtc != default)
                    track.Reappearances++;
            }

            var elapsed = Math.Max(0, (now - track.LastSeenUtc).TotalSeconds);
            if (elapsed > 0 && elapsed < 10)
                track.TotalTrackedSeconds += elapsed;
            if (realActivity)
                track.ActiveSeconds += Math.Clamp(elapsed, 0, 2);

            var confirmationChanged = detection.LastDetectedUtc != track.LastConfirmedObservationUtc
                && now - detection.LastDetectedUtc <= TimeSpan.FromSeconds(2);
            if (confirmationChanged)
            {
                track.Confirmations++;
                track.LastConfirmationUtc = now;
                track.LastConfirmedObservationUtc = detection.LastDetectedUtc;
            }

            track.LastSeenUtc = now;
            track.Samples.Enqueue((now,
                detection.BandwidthHz,
                detection.EstimatedFrequencyHz != 0 ? detection.EstimatedFrequencyHz : detection.FrequencyHz));
            while (track.Samples.Count > 60)
                track.Samples.Dequeue();

            var widthValues = track.Samples.Select(sample => sample.Width).Where(double.IsFinite).ToArray();
            var frequencyValues = track.Samples.Select(sample => sample.Frequency).Where(double.IsFinite).ToArray();
            var widthVariability = widthValues.Length > 3
                ? (Percentile(widthValues, 75) - Percentile(widthValues, 25)) / Math.Max(100, Percentile(widthValues, 50))
                : 0;
            var frequencySpread = frequencyValues.Length > 3
                ? Percentile(frequencyValues, 75) - Percentile(frequencyValues, 25)
                : 0;

            var shape = Clamp01(detection.MatchScore);
            var carrierHz = detection.EstimatedFrequencyHz != 0
                ? detection.EstimatedFrequencyHz : detection.FrequencyHz;
            var temporalCandidate = temporalDiagnostics?.Candidates
                .Where(candidate => candidate.Mode == detection.Mode
                    && double.IsFinite(candidate.EdgeHz)
                    && Math.Abs(candidate.EdgeHz - carrierHz) <= temporalDiagnostics.Options.FrequencyToleranceHz)
                .OrderBy(candidate => Math.Abs(candidate.EdgeHz - carrierHz))
                .FirstOrDefault();
            double? temporalConfidence = null;
            if (temporalCandidate is not null)
            {
                if (temporalCandidate.Components.TryGetValue("TemporalConfidence", out var tc) && double.IsFinite(tc))
                    temporalConfidence = Clamp01(tc);
                else if (temporalCandidate.Components.TryGetValue("TemporalMatchScore", out var tm) && double.IsFinite(tm))
                    temporalConfidence = Clamp01(tm);
            }
            var frequencyStability = Clamp01(1 - frequencySpread / 500);
            if (detection.EdgeConfirmation is { Count: > 0 } edge)
                frequencyStability = Math.Max(frequencyStability, Clamp01(edge.Count / 4d));

            var repeatability = Clamp01(track.Confirmations / 4d);
            var observationSeconds = Math.Max(0, (now - track.FirstSeenUtc).TotalSeconds);
            var observationTime = Clamp01(observationSeconds / 12d);
            var width = Clamp01(1 - Math.Abs(detection.BandwidthHz - 2700) / 2700);
            var snr = Clamp01((detection.SignalToNoiseDb + 3) / 18);

            var narrowPenalty = 0d;
            if (temporalCandidate?.Components.TryGetValue("NarrowbandMaskPresence", out var maskPresence) == true)
                narrowPenalty = Math.Max(narrowPenalty, Clamp01(maskPresence));
            narrowPenalty *= 40;

            if (temporalDiagnostics is not null)
            {
                foreach (var mask in temporalDiagnostics.NarrowbandMasks)
                {
                    var carrier = detection.EstimatedFrequencyHz != 0
                        ? detection.EstimatedFrequencyHz : detection.FrequencyHz;
                    if (Math.Abs(mask.FrequencyHz - carrier) <= mask.WidthHz + 500)
                        narrowPenalty = Math.Max(narrowPenalty, 40 * Clamp01(mask.Presence));
                }
            }

            var stationarySeconds = widthValues.Length > 8
                ? (now - track.FirstSeenUtc).TotalSeconds
                : 0;
            var stationaryPenalty = stationarySeconds >= 8 && widthVariability < 0.03
                ? 25 * Clamp01((stationarySeconds - 8) / 12) * Clamp01(1 - widthVariability / 0.03)
                : 0;

            var carrierPenalty = detection.BandwidthHz < 250 && stationarySeconds >= 5 ? 25 : 0;
            var edgePenalty = detection.BandStartFrequencyHz == 0 || detection.BandEndFrequencyHz == 0
                ? 12 : 0;
            var dutyCycle = track.TotalTrackedSeconds > 0
                ? Clamp01(track.ActiveSeconds / track.TotalTrackedSeconds)
                : realActivity ? 1 : 0;

            var positive = 25 * shape + 15 * frequencyStability + 20 * temporalConfidence.GetValueOrDefault()
                + 15 * repeatability + 10 * observationTime + 10 * width + 5 * snr;
            if (!temporalConfidence.HasValue)
                positive *= 100d / 80d;
            var penalties = narrowPenalty + stationaryPenalty + carrierPenalty + edgePenalty;
            var target = Clamp01((positive - penalties) / 100d) * 100;
            if (track.Samples.Count < 3)
                target = Math.Min(target, 55);

            var inactive = now - track.LastActivityUtc;
            if (inactive > TimeSpan.FromSeconds(5) || !realActivity)
                target = Math.Max(0, target - 1.5 * inactive.TotalSeconds);

            var smoothing = penalties >= 15 ? 0.45 : 0.22;
            track.Confidence = Clamp01((track.Confidence + (target - track.Confidence) * smoothing) / 100d) * 100;
            if (Math.Abs(target - track.Confidence) < ConfidenceReorderThresholdPercent)
                track.Confidence = target;

            var reasons = new List<string>();
            if (shape >= 0.8) reasons.Add("Strong SSB spectrum shape");
            if (temporalConfidence >= 0.7) reasons.Add("Temporal SSB characteristics");
            if (track.Reappearances > 0) reasons.Add("Emission reappeared at the same frequency");
            if (narrowPenalty >= 15) reasons.Add("Persistent narrow line");
            if (stationaryPenalty >= 8) reasons.Add("Long stationary spectrum");
            if (carrierPenalty > 0) reasons.Add("Continuous carrier suspicion");
            if (edgePenalty > 0) reasons.Add("Missing reliable band edge");

            var secondsSince = Math.Max(0, (now - track.LastConfirmationUtc).TotalSeconds);
            var confidence = (int)Math.Round(Math.Clamp(track.Confidence, 0, 100),
                MidpointRounding.AwayFromZero);
            var diagnostics = new SsbConfidenceDiagnostics(
                shape, frequencyStability, temporalConfidence, repeatability, observationTime, width, snr,
                narrowPenalty, stationaryPenalty, 0, 0, carrierPenalty, edgePenalty, 0,
                dutyCycle, track.Confirmations, track.Reappearances, secondsSince, reasons);
            updated.Add(detection with
            {
                DetectionConfidencePercent = confidence,
                ConfidenceDiagnostics = diagnostics
            });
        }

        foreach (var stale in _tracks.Where(pair =>
                     now - pair.Value.LastSeenUtc > TimeSpan.FromSeconds(MaximumTrackAgeSeconds)).Select(pair => pair.Key).ToArray())
            _tracks.Remove(stale);

        if (detections.Count == 0)
            return Array.Empty<SsbDetection>();
        return updated;
    }

    private readonly List<SsbDetection> updated = [];

    private static double Clamp01(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, 0, 1) : 0;

    private static double Percentile(double[] values, int percentile)
    {
        if (values.Length == 0)
            return 0;
        var ordered = values.OrderBy(value => value).ToArray();
        var position = (ordered.Length - 1) * percentile / 100d;
        var lower = (int)Math.Floor(position);
        var upper = (int)Math.Ceiling(position);
        return lower == upper ? ordered[lower]
            : ordered[lower] + (ordered[upper] - ordered[lower]) * (position - lower);
    }
}
