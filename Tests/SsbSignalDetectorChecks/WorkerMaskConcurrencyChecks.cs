using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using System.Threading;
using FTX1Control.Services;

internal static class WorkerMaskConcurrencyChecks
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private const long Center = 14_200_000;
    private static readonly long[] Tones =
        [Center - 8000, Center - 6000, Center + 5000, Center + 8000, Center + 10000, Center + 12000];
    private const long PersistentTone = Center + 5000;

    internal static void Run()
    {
        using var worker = new SsbDetectionWorker();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var type = typeof(SsbDetectionWorker);
        FieldInfo Field(string name) => type.GetField(name, PrivateInstance)
            ?? throw new InvalidOperationException($"Missing worker field {name}.");
        var gate = Field("_gate").GetValue(worker)!;
        var running = Field("_running");
        var temporalRunning = Field("_temporalRunning");
        var publishing = Field("_publishing");
        var faulted = Field("_faulted");
        var baseResult = Field("_baseResult");
        var maskRevision = Field("_maskRevision");
        var lastMaskBatchUtc = Field("_lastMaskBatchUtc");
        var baseAnalyses = Field("_baseAnalyses");
        var pendingReceived = Field("_pendingReceivedUtc");
        var queue = (Queue<(FtxSpectrumFrame Frame, DateTime ReceivedUtc, SsbFrameIdentity Identity)>)
            Field("_temporalQueue").GetValue(worker)!;
        var temporal = new SsbTemporalOptions(SsbTemporalMode.AdditionalDetections, 5, 500, 75, 20,
            MinimumIndependentConfirmations: 2, MinimumConfidence: 0.4)
        {
            Combination = SsbDetectionCombination.And,
            Resolution = SsbTemporalResolution.Native
        };
        var options = new SsbDetectorOptions(CarrierOffsetHz: 300, HoldSeconds: 15)
        {
            Temporal = temporal,
            ContinuousNarrowbandRejection = true,
            ContinuousNarrowbandReleaseSeconds = 0,
            StationaryEmissionRejection = true,
            StationaryEmissionMaximumSpreadDb = 0.5,
            StationaryEmissionMinimumDurationSeconds = 5
        };
        // Keep the synthetic input clock ahead of the worker's real-time expiry checks.
        var epoch = DateTime.UtcNow.AddMinutes(2);
        var tick = 0;
        long? observedMaskRevision = null;
        var observedMaskBatchUtc = DateTime.MinValue;
        worker.ConfigureDetector(options, false);
        worker.Configure(true, SsbMode.Usb, 50, false, 60_000);
        WaitIdle(true);

        try
        {
            for (; tick < 80; tick++)
                SubmitAndWait(tick, waitTemporal: true);

            var before = worker.GetTemporalStatistics()
                ?? throw new InvalidOperationException("Temporal worker published no statistics.");
            Require(before.ReceivedFrames == before.StoredFrames,
                "The temporal worker resampled already selected jittered frames.");
            Require(before.AnalyzedWindows >= 10 && before.AdmittedObservations > 0,
                "The real temporal worker did not accumulate multiple speech windows.");
            Require(worker.GetSnapshot().Any(d => d.CombinationMatch is { Matched: true }),
                "The workers did not produce an AND-confirmed speech detection.");

            Require(TrackedMaskCount() == Tones.Length, "The fixture did not establish all tone masks.");
            var maskChanges = 0;
            var lastCount = TrackedMaskCount();
            while (tick < 200 && TrackedMaskCount() > 1)
            {
                SubmitAndWait(tick++, waitTemporal: false);
                RequirePersistentMask();
                var count = TrackedMaskCount();
                if (count != lastCount)
                    maskChanges++;
                lastCount = count;
            }
            Require(maskChanges >= 3 && TrackedMaskCount() == 1,
                "The base worker did not process frequent significant mask changes.");
            WaitIdle(true);
            var after = worker.GetTemporalStatistics()
                ?? throw new InvalidOperationException("Temporal statistics disappeared after mask changes.");
            Require(after.AnalyzedWindows > before.AnalyzedWindows && after.ReceivedFrames > before.ReceivedFrames,
                "Temporal results did not progress after mask changes.");
            Require(after.NarrowbandMasks.Select(mask => (mask.StartHz, mask.EndHz))
                    .SequenceEqual(Masks().Select(mask => (mask.StartHz, mask.EndHz)))
                && after.NarrowbandMasks.Any(mask => Math.Abs(mask.FrequencyHz - PersistentTone) < 60),
                "The temporal worker did not apply the latest mask snapshot to subsequent analysis.");
            Require(worker.GetSnapshot().Any(d => d.CombinationMatch is { Matched: true }),
                "AND speech detection did not survive narrowband mask updates.");

            var held = false;
            var endOfSilence = tick + 160;
            while (tick < endOfSilence && !held)
            {
                SubmitAndWait(tick++, waitTemporal: true, withSpeech: false);
                RequirePersistentMask();
                held = worker.GetSnapshot().Any(d => d.CombinationMatch is { Held: true, Matched: false });
            }
            Require(held, "A previously AND-confirmed detection was not held after speech evidence expired.");

            entered.Reset();
            release.Reset();
            long beforePublication;
            lock (gate)
            {
                var result = baseResult.GetValue(worker)!;
                var property = result.GetType().GetProperty("StationaryFilter")!;
                var original = (Func<double, double, bool>)property.GetValue(result)!;
                var blocked = 0;
                property.SetValue(result, (Func<double, double, bool>)((start, end) =>
                {
                    if (!InTemporalAnalyzer() && Interlocked.CompareExchange(ref blocked, 1, 0) == 0)
                    {
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(60)))
                            throw new TimeoutException("Timed out waiting to resume publication.");
                    }
                    return original(start, end);
                }));
                beforePublication = (long)baseAnalyses.GetValue(worker)!;
                type.GetMethod("Publish", PrivateInstance)!.Invoke(worker,
                    new object?[] { false, null, 0, epoch.AddMilliseconds(tick * 50) });
            }
            Require(entered.Wait(TimeSpan.FromSeconds(60)), "Publication did not enter the stationary filter.");
            for (var i = 0; i < 20; i++)
                SubmitAndWait(tick++, waitTemporal: false, withSpeech: false);
            lock (gate)
                Require((long)baseAnalyses.GetValue(worker)! >= beforePublication + 3,
                    "A blocked publication stopped base analyses.");
            lock (gate)
            {
                var publish = type.GetMethod("Publish", PrivateInstance)!;
                for (var i = 0; i < 130; i++)
                    publish.Invoke(worker, new object?[] { false, null, 0, epoch.AddMilliseconds(tick * 50) });
                Require(worker.GetTemporalStatistics()!.PublicationOverloadResults > 0,
                    "Publication overload was not reported.");
            }
            release.Set();
            WaitIdle(true);
        }
        finally
        {
            release.Set();
        }

        HoldAfterMaskUpdate();

        bool GetBool(FieldInfo field) => (bool)field.GetValue(worker)!;

        IReadOnlyList<SsbNarrowbandMask> Masks()
        {
            lock (gate)
            {
                var result = baseResult.GetValue(worker)
                    ?? throw new InvalidOperationException("No base worker result.");
                return (IReadOnlyList<SsbNarrowbandMask>)result.GetType().GetProperty("Masks")!.GetValue(result)!;
            }
        }

        void RequirePersistentMask() => Require(
            Masks().Any(mask => Math.Abs(mask.FrequencyHz - PersistentTone) < 60),
            "The continuously present tone's actual base-worker mask expired.");

        int TrackedMaskCount()
        {
            var masks = Masks();
            return Tones.Count(tone => masks.Any(mask => Math.Abs(mask.FrequencyHz - tone) < 60));
        }

        void SubmitAndWait(int index, bool waitTemporal, bool withSpeech = true)
        {
            var frame = Frame(index, withSpeech);
            lock (gate)
            {
                Field("_nextTemporalEnqueueTimestamp").SetValue(worker, 0L);
                worker.Submit(frame);
                var received = epoch.AddMilliseconds(index * 50
                    + (index == 0 ? 0 : index % 2 == 0 ? -1 : 1));
                pendingReceived.SetValue(worker, received);
                var queued = queue.ToArray();
                Require(queued.Length > 0, "Temporal input was not queued.");
                queue.Clear();
                for (var i = 0; i < queued.Length; i++)
                {
                    var item = queued[i];
                    queue.Enqueue((item.Frame, i == queued.Length - 1 ? received : item.ReceivedUtc, item.Identity));
                }
            }
            WaitIdle(waitTemporal);
            lock (gate)
            {
                var revision = (long)maskRevision.GetValue(worker)!;
                var batchUtc = (DateTime)lastMaskBatchUtc.GetValue(worker)!;
                if (observedMaskRevision.HasValue && revision != observedMaskRevision.Value)
                    Require(batchUtc - observedMaskBatchUtc >= TimeSpan.FromSeconds(3),
                        "Mask snapshots were published less than three seconds apart.");
                if (revision != observedMaskRevision)
                {
                    observedMaskRevision = revision;
                    observedMaskBatchUtc = batchUtc;
                }
            }
        }

        void WaitIdle(bool includeTemporal) => Require(SpinWait.SpinUntil(() =>
        {
            lock (gate)
                return GetBool(faulted) || !GetBool(running)
                    && (!includeTemporal || !GetBool(temporalRunning) && !GetBool(publishing));
        }, TimeSpan.FromSeconds(60)) && !GetBool(faulted), "Workers did not finish or faulted.");

    }

    private static void HoldAfterMaskUpdate()
    {
        using var worker = new SsbDetectionWorker();
        var type = typeof(SsbDetectionWorker);
        FieldInfo Field(string name) => type.GetField(name, PrivateInstance)!;
        var gate = Field("_gate").GetValue(worker)!;
        var queue = (Queue<(FtxSpectrumFrame Frame, DateTime ReceivedUtc, SsbFrameIdentity Identity)>)
            Field("_temporalQueue").GetValue(worker)!;
        var temporal = new SsbTemporalOptions(SsbTemporalMode.AdditionalDetections, 5, 500, 75, 20,
            MinimumIndependentConfirmations: 2, MinimumConfidence: 0.4)
        {
            Combination = SsbDetectionCombination.And,
            Resolution = SsbTemporalResolution.Native
        };
        var options = new SsbDetectorOptions(CarrierOffsetHz: 300, HoldSeconds: 5)
        {
            Temporal = temporal,
            ContinuousNarrowbandRejection = true
        };
        var epoch = DateTime.UtcNow.AddMinutes(2);
        worker.ConfigureDetector(options, false);
        worker.Configure(true, SsbMode.Usb, 50, false, 60_000);
        for (var tick = 0; tick < 80; tick++)
        {
            lock (gate)
            {
                Field("_nextTemporalEnqueueTimestamp").SetValue(worker, 0L);
                worker.Submit(Frame(tick, true));
                var received = epoch.AddMilliseconds(tick * 50);
                Field("_pendingReceivedUtc").SetValue(worker, received);
                var queued = queue.ToArray();
                queue.Clear();
                foreach (var item in queued)
                    queue.Enqueue((item.Frame, received, item.Identity));
            }
            WaitIdle();
        }
        var initial = worker.GetSnapshot().FirstOrDefault(d => d.CombinationMatch is { Matched: true })
            ?? throw new InvalidOperationException("No AND confirmation before mask snapshot update.");
        var confirmation = initial.LastDetectedUtc;
        lock (gate)
        {
            var result = Field("_baseResult").GetValue(worker)!;
            var revision = (long)Field("_maskRevision").GetValue(worker)! + 1;
            var mask = new SsbNarrowbandMask(Center, 48_000, 1, Center - 24_000,
                Center + 24_000, epoch.AddSeconds(4));
            result.GetType().GetProperty("AnalysisMasks")!.SetValue(result, new[] { mask });
            result.GetType().GetProperty("MaskRevision")!.SetValue(result, revision);
            Field("_maskRevision").SetValue(worker, revision);
            Field("_publishing").SetValue(worker, true);
            var publications = (System.Collections.ICollection)Field("_publications").GetValue(worker)!;
            type.GetMethod("Publish", PrivateInstance)!.Invoke(worker,
                new object?[] { false, null, 0, confirmation.AddSeconds(1) });
            var queued = ((System.Collections.IEnumerable)publications).Cast<object>().Last();
            Require(queued.GetType().GetProperty("Temporal")!.GetValue(queued) is not null,
                "A mask revision change discarded otherwise current temporal results.");
            var temporalResult = Field("_temporalResult").GetValue(worker)!;
            foreach (var name in new[] { "Generation", "TemporalGeneration", "SettingsRevision" })
            {
                var property = temporalResult.GetType().GetProperty(name)!;
                var original = (long)property.GetValue(temporalResult)!;
                property.SetValue(temporalResult, original + 1);
                type.GetMethod("Publish", PrivateInstance)!.Invoke(worker,
                    new object?[] { false, null, 0, confirmation.AddSeconds(1) });
                queued = ((System.Collections.IEnumerable)publications).Cast<object>().Last();
                Require(queued.GetType().GetProperty("Temporal")!.GetValue(queued) is null,
                    $"A stale temporal result passed the {name} guard.");
                property.SetValue(temporalResult, original);
            }
            publications.GetType().GetMethod("Clear")!.Invoke(publications, null);
            Field("_publishing").SetValue(worker, false);
            type.GetMethod("StartWorker", PrivateInstance)!.Invoke(worker, null);
        }
        WaitIdle();
        PublishAt(confirmation.AddSeconds(1));
        var afterMaskUpdate = worker.GetSnapshot().SingleOrDefault(d =>
            d.CombinationMatch is { Matched: true, Held: false }
            && d.CombinationMatch.EdgeShapeHz == initial.CombinationMatch!.EdgeShapeHz);
        Require(afterMaskUpdate is not null && afterMaskUpdate.LastDetectedUtc == confirmation,
            $"A mask snapshot update cleared or refreshed the existing AND confirmation. "
            + $"initial={initial.CombinationMatch}, snapshot={string.Join("; ", worker.GetSnapshot().Select(d => d.CombinationMatch))}");

        PublishAt(confirmation.AddSeconds(5));
        Require(worker.GetSnapshot().Any(d => d.LastDetectedUtc == confirmation),
            "The AND track did not survive its inclusive Hold boundary after a mask update.");
        PublishAt(confirmation.AddSeconds(5).AddTicks(1));
        Require(worker.GetSnapshot().Count == 0, "AND hold extended without a new confirmation.");

        lock (gate)
        {
            Field("_combinedTracks").SetValue(worker, new[] { initial });
            var result = Field("_baseResult").GetValue(worker)!;
            result.GetType().GetProperty("StationaryFilter")!.SetValue(result,
                (Func<double, double, bool>)((_, _) => true));
        }
        PublishAt(confirmation.AddSeconds(1));
        Require(worker.GetSnapshot().Count == 0, "Explicit stationary rejection did not remove the held track.");

        void PublishAt(DateTime now)
        {
            lock (gate)
                type.GetMethod("Publish", PrivateInstance)!.Invoke(worker, new object?[] { true, null, 0, now });
            WaitIdle();
        }

        void WaitIdle() => Require(SpinWait.SpinUntil(() =>
        {
            lock (gate)
                return (bool)Field("_faulted").GetValue(worker)!
                    || !(bool)Field("_running").GetValue(worker)!
                        && !(bool)Field("_temporalRunning").GetValue(worker)!
                        && !(bool)Field("_publishing").GetValue(worker)!;
        }, TimeSpan.FromSeconds(60)) && !(bool)Field("_faulted").GetValue(worker)!,
            "Worker did not complete the hold test.");
    }

    private static bool InTemporalAnalyzer() => new StackTrace().GetFrames().Any(frame =>
    {
        var type = frame.GetMethod()?.DeclaringType;
        while (type is not null)
        {
            if (type == typeof(SsbTemporalAnalyzer))
                return true;
            type = type.DeclaringType;
        }
        return false;
    });

    private static FtxSpectrumFrame Frame(int tick, bool withSpeech)
    {
        var speech = new Signal(Center, SsbMode.Usb, Level: 19 + 5 * Math.Sin(tick * 0.31),
            BandwidthHz: 2900);
        var frame = SsbTestFixtures.MakeFrame(tick, (ulong)Center, 48_000, 2048, 2048, 1,
            withSpeech ? [speech] : []);
        var removed = tick < 120 ? 0 : 1 + (tick - 120) / 5;
        var transientIndex = 0;
        foreach (var tone in Tones)
        {
            if (tone != PersistentTone && transientIndex++ < removed)
                continue;
            for (var bin = 0; bin < frame.SpectrumData.Length; bin++)
                if (Math.Abs(frame.FirstBinCenterHz + bin * frame.BinSpacingHz - tone) <= 30)
                    frame.SpectrumData[bin] = (byte)Math.Min(255, frame.SpectrumData[bin] + 70);
        }
        return frame;
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
