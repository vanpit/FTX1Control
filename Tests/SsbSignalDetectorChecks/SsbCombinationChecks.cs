using System;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;
using System.Text.Json;
using FTX1Control.Services;

internal static class SsbCombinationChecks
{
    internal static void Run()
    {
        var now = new DateTime(2026, 1, 1, 0, 0, 10, DateTimeKind.Utc);
        SsbDetection Detection(double hz, SsbMode mode = SsbMode.Usb, int age = 0) =>
            new((long)hz, mode, 0.8, 10, 2500, now.AddSeconds(-10), now.AddSeconds(-age))
            { EstimatedFrequencyHz = hz, EdgeFrequencyHz = hz, LastActivityUtc = now.AddSeconds(-age) };
        var options = new SsbDetectorOptions(CarrierOffsetHz: 120, FrequencyRasterHz: 100, HoldSeconds: 5)
        {
            Temporal = new SsbTemporalOptions(SsbTemporalMode.AdditionalDetections)
                { Combination = SsbDetectionCombination.And, MatchToleranceHz = 500 }
        };
        var edges = new[] { Detection(14_200_049), Detection(14_201_000), Detection(14_210_000, SsbMode.Lsb) };
        var times = new[] { Detection(14_200_499), Detection(14_201_050), Detection(14_210_000) };
        var result = SsbDetectionCombiner.Combine(edges, times, [], options, now);
        Check(result.Detections.Count == 2, "same-sideband matching or tolerance");
        Check(result.Matches.Count(m => m.Matched) == 2 && result.Matches.Count(m => !m.Matched) == 2,
            "matching diagnostics");
        Check(result.Detections[0].FrequencyHz == 14_200_900
            && result.Detections[1].FrequencyHz == 14_199_900, "edge carrier correction or raster");
        Check(result.Matches.First().DifferenceHz == 50, "nearest pair was not selected first");

        var collision = SsbDetectionCombiner.Combine(
            [Detection(1000), Detection(1100)], [Detection(1090)], [], options, now);
        Check(collision.Detections.Count == 1 && collision.Detections[0].EstimatedFrequencyHz == 1100,
            "temporal detection reused or nearest ignored");
        var boundary = SsbDetectionCombiner.Combine([Detection(1000)], [Detection(1500)], [], options, now);
        Check(boundary.Detections.Count == 1, "inclusive tolerance boundary");
        Check(SsbDetectionCombiner.Combine([Detection(1000)], [Detection(1500.01)], [], options, now).Detections.Count == 0,
            "pre-raster tolerance boundary");
        var exact = options with { Temporal = options.Temporal with { MatchToleranceHz = 0 } };
        Check(SsbDetectionCombiner.Combine([Detection(1000)], [Detection(1000.01)], [], exact, now).Detections.Count == 0,
            "zero tolerance");
        foreach (var (carrier, expected) in new[]
        {
            (SsbCombinedCarrier.EdgeShape, 14_199_900L),
            (SsbCombinedCarrier.Temporal, 14_200_400L),
            (SsbCombinedCarrier.Average, 14_200_200L)
        })
        {
            var selected = options with { Temporal = options.Temporal with { CombinedCarrier = carrier } };
            var combined = SsbDetectionCombiner.Combine([edges[0]], [times[0]], [], selected, now);
            Check(combined.Detections.Single().FrequencyHz == expected, "carrier selection and single correction");
            Check(combined.Detections.Single().CombinationMatch?.OutputFrequencyHz == expected, "carrier diagnostic");
        }
        var lsb = SsbDetectionCombiner.Combine([Detection(14_200_049, SsbMode.Lsb)],
            [Detection(14_200_499, SsbMode.Lsb)], [], options, now);
        Check(lsb.Detections.Single().FrequencyHz == 14_200_200, "LSB correction direction");
        var closer = options with
        {
            Temporal = options.Temporal with { CombinedCarrier = SsbCombinedCarrier.CloserToSideband }
        };
        foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
        foreach (var reverse in new[] { false, true })
        {
            const double lower = 14_200_049.25;
            const double higher = 14_200_499.75;
            var edge = Detection(reverse ? higher : lower, mode);
            var time = Detection(reverse ? lower : higher, mode);
            var expectedCarrier = mode == SsbMode.Usb ? higher : lower;
            var expectedFrequency = mode == SsbMode.Usb ? 14_200_400 : 14_200_200;
            var selected = SsbDetectionCombiner.Combine([edge], [time], [], closer, now);
            var detection = selected.Detections.Single();
            Check(detection.EstimatedFrequencyHz == expectedCarrier
                && detection.FrequencyHz == expectedFrequency
                && detection.CombinationMatch is { Matched: true, Held: false }
                && detection.CombinationMatch.EdgeShapeHz == edge.EstimatedFrequencyHz
                && detection.CombinationMatch.TemporalHz == time.EstimatedFrequencyHz
                && detection.CombinationMatch.OutputFrequencyHz == expectedFrequency,
                $"{mode}/{reverse}: closest-sideband selection or diagnostics");

            var initiallyEdge = SsbDetectionCombiner.Combine([edge], [time], [], options, now);
            var heldCloser = SsbDetectionCombiner.Combine([], [], initiallyEdge.Detections, closer, now.AddSeconds(1));
            var heldDetection = heldCloser.Detections.Single();
            Check(heldDetection.EstimatedFrequencyHz == expectedCarrier
                && heldDetection.FrequencyHz == expectedFrequency
                && heldDetection.CombinationMatch is { Held: true, Matched: false }
                && heldDetection.CombinationMatch.OutputFrequencyHz == expectedFrequency,
                $"{mode}/{reverse}: closest-sideband held carrier or diagnostics");
        }
        foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
        {
            var equal = SsbDetectionCombiner.Combine([Detection(14_200_049.25, mode)],
                [Detection(14_200_049.25, mode)], [], closer, now);
            Check(equal.Detections.Single().EstimatedFrequencyHz == 14_200_049.25,
                $"{mode}: equal carrier estimates changed");
        }
        var held = SsbDetectionCombiner.Combine([], [], result.Detections, options, now.AddSeconds(5));
        Check(held.Detections.Count == 2, "track not held");
        Check(held.Detections.All(d => d.CombinationMatch is { Held: true, Matched: false }),
            "held tracks misreported as confirmed");
        var temporalCarrier = options with { Temporal = options.Temporal with { CombinedCarrier = SsbCombinedCarrier.Temporal } };
        var changedWhileHeld = SsbDetectionCombiner.Combine([], [], result.Detections, temporalCarrier, now.AddSeconds(1));
        Check(changedWhileHeld.Detections.Single(d => d.CombinationMatch!.EdgeShapeHz == edges[0].EstimatedFrequencyHz).FrequencyHz
            == 14_200_400, "carrier setting did not update a held track");
        Check(SsbDetectionCombiner.Combine([], [], held.Detections, options, now.AddSeconds(6)).Detections.Count == 0,
            "unconfirmed track never expired");
        var stale = SsbDetectionCombiner.Combine([Detection(1000)], [Detection(1000, age: 6)], [], options, now);
        Check(stale.Detections.Count == 0, "stale evidence created a track");
        var orOptions = options with { Temporal = options.Temporal with { Combination = SsbDetectionCombination.Or } };
        Check(SsbDetectionCombiner.Combine(edges, times, [], orOptions, now).Detections.Count == 6, "OR union changed");
        var orCloser = orOptions with { Temporal = orOptions.Temporal with { CombinedCarrier = SsbCombinedCarrier.CloserToSideband } };
        Check(SsbDetectionCombiner.Combine(edges, times, [], orOptions, now)
                .Detections.SequenceEqual(SsbDetectionCombiner.Combine(edges, times, [], orCloser, now).Detections),
            "closest-sideband selection changed OR detections");
        var json = JsonSerializer.Serialize(options.Temporal, SsbDiagnosticExport.JsonOptions);
        Check(JsonSerializer.Deserialize<SsbTemporalOptions>(json, SsbDiagnosticExport.JsonOptions) == options.Temporal,
            "settings round-trip");
        Check(JsonSerializer.Deserialize<SsbTemporalOptions>("{}", SsbDiagnosticExport.JsonOptions)!.Combination
            == SsbDetectionCombination.Or, "legacy settings default");
        foreach (var (value, carrier) in new[]
        {
            (0, SsbCombinedCarrier.EdgeShape), (1, SsbCombinedCarrier.Temporal),
            (2, SsbCombinedCarrier.Average), (3, SsbCombinedCarrier.CloserToSideband)
        })
        {
            var loaded = JsonSerializer.Deserialize<SsbTemporalOptions>($"{{\"CombinedCarrier\":{value}}}")!;
            Check(loaded.CombinedCarrier == carrier && SsbSignalDetector.IsValidTemporalOptions(loaded),
                $"stored combined carrier value {value} changed or was rejected");
        }
        var closerJson = JsonSerializer.Serialize(closer.Temporal);
        Check(JsonSerializer.Deserialize<SsbTemporalOptions>(closerJson) == closer.Temporal,
            "closest-sideband settings round-trip");
        Check(!SsbSignalDetector.IsValidTemporalOptions(options.Temporal with { MatchToleranceHz = 51 }),
            "invalid tolerance accepted");
        TemporalConflict(options);
    }

    private static void TemporalConflict(SsbDetectorOptions options)
    {
        var start = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var settings = options.Temporal with
        {
            Combination = SsbDetectionCombination.Or,
            MinimumIndependentConfirmations = 2,
            MinimumConfidence = 0.4
        };
        var analyzer = new SsbTemporalAnalyzer();
        analyzer.Configure(settings, true, SsbMode.Usb, options with { Temporal = settings }, 50, 2000);
        var edge = new SsbDetection(14_200_000, SsbMode.Usb, 0.8, 12, 2600, start, start)
        {
            EstimatedFrequencyHz = 14_200_000,
            BandStartFrequencyHz = 14_200_000,
            BandEndFrequencyHz = 14_202_600
        };
        analyzer.UpdateBaseDetections([edge]);
        var candidate = new SsbCandidateDiagnostics(14_200_000, SsbMode.Usb, 0.8,
            new Dictionary<string, double>
            {
                ["SignalToNoiseDb"] = 12, ["WidthHz"] = 2600, ["OccupiedFraction"] = 0.9,
                ["ShapeConfidence"] = 0.8, ["AsymmetryScore"] = 0.8, ["AsymmetryDb"] = 4,
                ["BinSpacingHz"] = 100, ["EdgeContrastDb"] = 6, ["LeakagePenalty"] = 0.8
            }, [], []) { BeforeSelection = true };
        var add = typeof(SsbTemporalAnalyzer).GetMethod("AddObservations", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var refresh = typeof(SsbTemporalAnalyzer).GetMethod("RefreshCandidates", BindingFlags.Instance | BindingFlags.NonPublic)!;
        var rejected = candidate with { Status = SsbCandidateStatus.ClassificationRejected, Reason = "StationaryEmission" };
        add.Invoke(analyzer, new object[] { new[] { rejected }, start, start.AddMilliseconds(500) });
        Check(analyzer.GetDiagnosticsSnapshot().ObservationRejections.ContainsKey("StationaryEmission")
            && analyzer.GetDiagnosticsSnapshot().AdmittedObservations == 0,
            "stationary candidate was admitted as temporal evidence");
        for (var i = 0; i < 3; i++)
            add.Invoke(analyzer, new object[] { new[] { candidate }, start.AddMilliseconds(i * 500), start.AddMilliseconds((i + 1) * 500) });
        refresh.Invoke(analyzer, new object[] { start.AddMilliseconds(1500) });
        Check(analyzer.GetDetections().Count == 0 && analyzer.GetMatchingDetections().Count == 1,
            "OR overlap suppression or matching diagnostics changed");
        settings = settings with { Combination = SsbDetectionCombination.And };
        analyzer.Configure(settings, true, SsbMode.Usb, options with { Temporal = settings }, 50, 2000);
        refresh.Invoke(analyzer, new object[] { start.AddMilliseconds(1500) });
        Check(analyzer.GetDetections().Count == 1, "AND did not expose temporal detection overlapping the base");
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new Exception(message);
    }
}
