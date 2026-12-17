using System;
using System.Collections.Generic;
using FTX1Control.Services;

internal static class SsbConfidenceChecks
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    internal static void Run()
    {
        InactivityUsesSignalActivity();
        TemporalMatchingUsesNearestCarrierAndTolerance();
        MissingTemporalEvidenceIsNormalized();
        CloneKeepsIndependentHistory();
    }

    private static void CloneKeepsIndependentHistory()
    {
        var estimator = new SsbConfidenceEstimator();
        var reference = new SsbConfidenceEstimator();
        for (var second = 0; second < 15; second++)
        {
            var now = Start.AddSeconds(second);
            estimator.Update([Detection(now, second)], null, now);
            reference.Update([Detection(now, second)], null, now);
        }

        var clone = estimator.Clone();
        for (var second = 15; second < 20; second++)
        {
            var now = Start.AddSeconds(second);
            estimator.Update([Detection(now, second) with { MatchScore = 0.1 }], null, now);
        }
        var at = Start.AddSeconds(20);
        var cloned = clone.Update([Detection(at, 20)], null, at)[0];
        var expected = reference.Update([Detection(at, 20)], null, at)[0];
        Require(cloned.DetectionConfidencePercent == expected.DetectionConfidencePercent
            && cloned.ConfidenceDiagnostics!.Repeatability == expected.ConfidenceDiagnostics!.Repeatability
            && cloned.ConfidenceDiagnostics.FrequencyStability == expected.ConfidenceDiagnostics.FrequencyStability,
            "Cloned confidence state did not preserve an independent tracking history.");
    }

    private static void InactivityUsesSignalActivity()
    {
        var active = new SsbConfidenceEstimator();
        var held = new SsbConfidenceEstimator();
        SsbDetection? activeResult = null;
        SsbDetection? heldResult = null;
        for (var second = 0; second <= 30; second++)
        {
            var now = Start.AddSeconds(second);
            var detection = Detection(now, second);
            activeResult = active.Update([detection], null, now)[0];
            var heldDetection = second <= 15 ? detection : detection with
            {
                LastActivityUtc = Start.AddSeconds(15),
                LastDetectedUtc = Start.AddSeconds(15)
            };
            heldResult = held.Update([heldDetection], null, now)[0];
        }
        Require(heldResult!.DetectionConfidencePercent < activeResult!.DetectionConfidencePercent - 10,
            "A held detection did not lose confidence as signal inactivity increased.");

        var resumedAt = Start.AddSeconds(31);
        var resumed = held.Update([Detection(resumedAt, 31)], null, resumedAt)[0];
        Require(resumed.DetectionConfidencePercent > heldResult.DetectionConfidencePercent,
            "Fresh signal activity did not restore confidence.");
    }

    private static void TemporalMatchingUsesNearestCarrierAndTolerance()
    {
        var now = Start;
        var detection = Detection(now, 0);
        var candidates = new[]
        {
            Candidate(14_200_180, SsbMode.Usb, 0.1),
            Candidate(14_200_010, SsbMode.Lsb, 0.2),
            Candidate(14_200_020, SsbMode.Usb, 0.9)
        };
        var result = new SsbConfidenceEstimator().Update([detection], Statistics(candidates), now)[0];
        Require(result.ConfidenceDiagnostics!.Temporal == 0.9,
            "Temporal matching did not select the nearest candidate in the correct sideband.");

        var boundary = new SsbConfidenceEstimator().Update([detection],
            Statistics([Candidate(14_200_200, SsbMode.Usb, 0.4)]), now)[0];
        Require(boundary.ConfidenceDiagnostics!.Temporal == 0.4,
            "A candidate on the frequency-tolerance boundary was not matched.");

        var outside = new SsbConfidenceEstimator().Update([detection],
            Statistics([Candidate(14_200_201, SsbMode.Usb, 0.9),
                Candidate(14_200_010, SsbMode.Lsb, 0.8)]), now)[0];
        Require(outside.ConfidenceDiagnostics!.Temporal is null,
            "An out-of-tolerance or wrong-sideband candidate was matched.");
    }

    private static void MissingTemporalEvidenceIsNormalized()
    {
        var missing = new SsbConfidenceEstimator();
        var zero = new SsbConfidenceEstimator();
        var penalized = new SsbConfidenceEstimator();
        SsbDetection? missingResult = null;
        SsbDetection? zeroResult = null;
        SsbDetection? penalizedResult = null;
        var zeroStats = Statistics([Candidate(14_200_000, SsbMode.Usb, 0)]);
        for (var second = 0; second <= 20; second++)
        {
            var now = Start.AddSeconds(second);
            var detection = Detection(now, second);
            missingResult = missing.Update([detection], null, now)[0];
            zeroResult = zero.Update([detection], zeroStats, now)[0];
            penalizedResult = penalized.Update([detection with { BandStartFrequencyHz = 0 }], null, now)[0];
        }
        Require(missingResult!.ConfidenceDiagnostics!.Temporal is null
            && zeroResult!.ConfidenceDiagnostics!.Temporal == 0,
            "Missing temporal evidence was not distinguished from a zero score.");
        Require(missingResult.DetectionConfidencePercent > 80
            && zeroResult!.DetectionConfidencePercent <= 80,
            "Missing temporal evidence was not normalized or zero evidence was incorrectly normalized.");
        Require(missingResult.DetectionConfidencePercent - penalizedResult!.DetectionConfidencePercent == 12,
            "Missing temporal evidence changed the existing edge penalty.");

        var noValue = new SsbCandidateDiagnostics(14_200_000, SsbMode.Usb, 0,
            new Dictionary<string, double>(), [], []);
        var result = new SsbConfidenceEstimator().Update([Detection(Start, 0)],
            Statistics([noValue]), Start)[0];
        Require(result.ConfidenceDiagnostics!.Temporal is null,
            "A candidate without temporal measurements was treated as a zero score.");
    }

    private static SsbDetection Detection(DateTime now, int second) =>
        new(14_200_000, SsbMode.Usb, 1, 15, second % 2 == 0 ? 2600 : 2800, Start, now)
        {
            EstimatedFrequencyHz = 14_200_000,
            BandStartFrequencyHz = 14_200_000,
            BandEndFrequencyHz = 14_203_000,
            LastActivityUtc = now
        };

    private static SsbCandidateDiagnostics Candidate(double frequency, SsbMode mode, double confidence) =>
        new(frequency, mode, confidence, new Dictionary<string, double>
        {
            ["TemporalConfidence"] = confidence
        }, [], []) { IsTemporal = true };

    private static SsbTemporalDiagnosticsSnapshot Statistics(IReadOnlyList<SsbCandidateDiagnostics> candidates) =>
        new(new SsbTemporalOptions(FrequencyToleranceHz: 200), [], candidates, 0, 0, 0, 0);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
