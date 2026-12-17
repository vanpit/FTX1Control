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
        var analyzer = (SsbTemporalAnalyzer)Field("_temporalAnalyzer").GetValue(worker)!;
        var masksChanged = typeof(SsbTemporalAnalyzer).GetField("_narrowbandMasksChanged", PrivateInstance)!;
        var startWorker = type.GetMethod("StartWorker", PrivateInstance)!;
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
        var temporalStarted = false;
        worker.ConfigureDetector(options, false);
        worker.Configure(true, SsbMode.Usb, 50, false, 60_000);
        WaitIdle(true);

        try
        {
            for (; tick < 80; tick++)
                SubmitAndWait(tick, waitTemporal: true);

            var before = worker.GetTemporalStatistics()
                ?? throw new InvalidOperationException("Temporal worker published no statistics.");
            Require(before.AnalyzedWindows >= 10 && before.AdmittedObservations > 0,
                "The real temporal worker did not accumulate multiple speech windows.");
            Require(worker.GetSnapshot().Any(d => d.CombinationMatch is { Matched: true }),
                "The workers did not produce an AND-confirmed speech detection.");

            lock (gate)
            {
                Require(!GetBool(running) && !GetBool(temporalRunning), "Workers were not idle before scheduling.");
                Require(TrackedMaskCount() == Tones.Length, "The fixture did not establish all tone masks.");
                temporalRunning.SetValue(worker, true);
            }

            var initialCount = Tones.Length;
            while (tick < 180 && TrackedMaskCount() == initialCount)
            {
                SubmitAndWait(tick++, waitTemporal: false);
                RequirePersistentMask();
            }
            Require(TrackedMaskCount() == initialCount - 1,
                "The first withdrawn tone did not change the actual base masks.");
            long analysesBefore;
            lock (gate)
            {
                var result = baseResult.GetValue(worker)!;
                var filterProperty = result.GetType().GetProperty("StationaryFilter")!;
                var original = (Func<double, double, bool>?)filterProperty.GetValue(result)
                    ?? throw new InvalidOperationException("The base worker did not create its stationary filter.");
                var blocked = 0;
                Func<double, double, bool> wrapper = (start, end) =>
                {
                    // Publications can also invoke this filter, outside the worker gate.
                    if (InTemporalAnalyzer() && (bool)masksChanged.GetValue(analyzer)!
                        && Interlocked.CompareExchange(ref blocked, 1, 0) == 0)
                    {
                        entered.Set();
                        if (!release.Wait(TimeSpan.FromSeconds(60)))
                            throw new TimeoutException("Timed out waiting to resume temporal reanalysis.");
                    }
                    return original(start, end);
                };
                filterProperty.SetValue(result, wrapper);
                analysesBefore = (long)baseAnalyses.GetValue(worker)!;
                temporalRunning.SetValue(worker, false);
                startWorker.Invoke(worker, null);
                temporalStarted = true;
            }

            Require(entered.Wait(TimeSpan.FromSeconds(60)),
                "The temporal worker did not enter a real masked subwindow reanalysis.");
            for (var i = 0; i < 10
                && !worker.GetSnapshot().Any(d => d.CombinationMatch is { Held: true, Matched: false }); i++)
            {
                SubmitAndWait(tick++, waitTemporal: false);
                WaitPublication();
            }
            Require(worker.GetSnapshot().Any(d => d.CombinationMatch is { Held: true, Matched: false }),
                $"AND hold disappeared while the temporal result was being revalidated: "
                + $"{string.Join(", ", worker.GetSnapshot().Select(d => d.CombinationMatch))}.");
            long lastRevision;
            lock (gate) lastRevision = (long)maskRevision.GetValue(worker)!;
            var maskChanges = 0;
            var lastCount = TrackedMaskCount();
            while (tick < 200 && TrackedMaskCount() > 1)
            {
                SubmitAndWait(tick++, waitTemporal: false);
                RequirePersistentMask();
                lock (gate)
                {
                    var current = (long)maskRevision.GetValue(worker)!;
                    Require(current == lastRevision,
                        "A new mask snapshot replaced one during temporal reanalysis.");
                    lastRevision = current;
                }
                var count = TrackedMaskCount();
                if (count != lastCount)
                    maskChanges++;
                lastCount = count;
            }
            lock (gate)
            {
                Require((long)baseAnalyses.GetValue(worker)! >= analysesBefore + 3,
                    "Base analyses did not progress while temporal reanalysis was in flight.");
                Require(maskChanges >= 3 && TrackedMaskCount() == 1,
                    "The base worker did not process frequent significant mask changes.");
                Require(!GetBool(faulted), "A worker faulted during concurrent processing.");
            }

            release.Set();
            WaitIdle(true);
            var nextBatchTick = tick + 65;
            while (tick < nextBatchTick)
                SubmitAndWait(tick++, waitTemporal: true);
            var after = worker.GetTemporalStatistics()
                ?? throw new InvalidOperationException("Temporal statistics disappeared after reanalysis.");
            Require(after.ReanalyzedWindows >= before.ReanalyzedWindows + 3,
                "The temporal worker did not reanalyze multiple actual subwindows.");
            Require(after.AnalyzedWindows > before.AnalyzedWindows && after.ReceivedFrames > before.ReceivedFrames,
                "Temporal results did not progress after concurrent mask changes.");
            Require(after.NarrowbandMasks.Select(mask => (mask.StartHz, mask.EndHz))
                    .SequenceEqual(Masks().Select(mask => (mask.StartHz, mask.EndHz)))
                && after.NarrowbandMasks.Any(mask => Math.Abs(mask.FrequencyHz - PersistentTone) < 60),
                "The published temporal result did not converge to the actual persistent base mask.");
            Require(worker.GetSnapshot().Any(d => d.CombinationMatch is { Matched: true }),
                "AND speech detection did not survive reanalysis around the persistent tone.");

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
            if (temporalStarted)
                SpinWait.SpinUntil(() =>
                {
                    lock (gate) return !GetBool(temporalRunning);
                }, TimeSpan.FromSeconds(60));
        }

        ContinuousMaskChanges();
        HoldAfterMaskReanalysis();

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
                worker.Submit(frame);
                var received = epoch.AddMilliseconds(index * 50);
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

        void WaitPublication() => Require(SpinWait.SpinUntil(() =>
        {
            lock (gate) return !GetBool(publishing);
        }, TimeSpan.FromSeconds(60)), "Publication did not finish.");
    }

    private static void HoldAfterMaskReanalysis()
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
            ?? throw new InvalidOperationException("No AND confirmation before mask reanalysis.");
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
            type.GetMethod("StartWorker", PrivateInstance)!.Invoke(worker, null);
        }
        WaitIdle();
        var held = worker.GetSnapshot().SingleOrDefault(d =>
            d.CombinationMatch is { Held: true, Matched: false }
            && d.CombinationMatch.EdgeShapeHz == initial.CombinationMatch!.EdgeShapeHz);
        Require(held is not null && held.LastDetectedUtc == confirmation,
            "A missing temporal detection after reanalysis discarded or refreshed the AND hold.");

        PublishAt(confirmation.AddSeconds(5));
        Require(worker.GetSnapshot().Any(d => d.CombinationMatch is { Held: true }
            && d.LastDetectedUtc == confirmation), "AND hold did not survive its inclusive boundary.");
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

    private static void ContinuousMaskChanges()
    {
        using var worker = new SsbDetectionWorker();
        using var entered = new SemaphoreSlim(0);
        using var resume = new SemaphoreSlim(0);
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
        var baseAnalyses = Field("_baseAnalyses");
        var temporalSequence = Field("_temporalAnalysisSequence");
        var pendingReceived = Field("_pendingReceivedUtc");
        var queue = (Queue<(FtxSpectrumFrame Frame, DateTime ReceivedUtc, SsbFrameIdentity Identity)>)
            Field("_temporalQueue").GetValue(worker)!;
        var analyzer = (SsbTemporalAnalyzer)Field("_temporalAnalyzer").GetValue(worker)!;
        var masksChanged = typeof(SsbTemporalAnalyzer).GetField("_narrowbandMasksChanged", PrivateInstance)!;
        var startWorker = type.GetMethod("StartWorker", PrivateInstance)!;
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
        var epoch = DateTime.UtcNow.AddMinutes(2);
        var tick = 0;
        var artificialPause = false;
        worker.ConfigureDetector(options, false);
        worker.Configure(true, SsbMode.Usb, 50, false, 60_000);

        try
        {
            WaitIdle(true);
            for (; tick < 80; tick++)
                SubmitAndWait(tick, true);

            var baseline = worker.GetTemporalStatistics()
                ?? throw new InvalidOperationException("No initial temporal publication.");
            Require(baseline.AnalyzedWindows >= 10 && baseline.AdmittedObservations > 0,
                "The temporal worker did not build a reanalyzable speech history.");
            long initialSequence;
            long initialAnalyses;
            lock (gate)
            {
                Require(TrackedMaskCount() == Tones.Length, "The fixture did not establish all tone masks.");
                initialSequence = (long)temporalSequence.GetValue(worker)!;
                initialAnalyses = (long)baseAnalyses.GetValue(worker)!;
                temporalRunning.SetValue(worker, true);
                artificialPause = true;
            }

            ChangeOneMask(Tones.Length);
            lock (gate)
            {
                InstallBarrier();
                temporalRunning.SetValue(worker, false);
                artificialPause = false;
                startWorker.Invoke(worker, null);
            }
            Require(entered.Wait(TimeSpan.FromSeconds(120)),
                "The first masked subwindow reanalysis did not start.");

            var previousCount = Tones.Length - 1;
            long firstRevision;
            lock (gate) firstRevision = (long)maskRevision.GetValue(worker)!;
            ChangeOneMask(previousCount--);
            lock (gate)
                Require((long)maskRevision.GetValue(worker)! == firstRevision,
                    "A mask update interrupted the current temporal snapshot.");
            resume.Release();
            Require(SpinWait.SpinUntil(() =>
            {
                lock (gate)
                {
                    var stats = worker.GetTemporalStatistics();
                    return stats is not null
                        && stats.AnalyzedWindows > baseline.AnalyzedWindows
                        && stats.ReanalyzedWindows > baseline.ReanalyzedWindows
                        && stats.ReceivedFrames > baseline.ReceivedFrames
                        && (long)temporalSequence.GetValue(worker)! > initialSequence;
                }
            }, TimeSpan.FromSeconds(120)),
                "Temporal publications and counters made no progress during repeated mask changes.");
            while (previousCount > 1)
                ChangeOneMask(previousCount--);

            lock (gate)
            {
                Require(previousCount == 1 && TrackedMaskCount() == 1,
                    "The series did not remove all transient tone masks.");
                Require((long)baseAnalyses.GetValue(worker)! >= initialAnalyses + 3,
                    "Base analyses did not progress throughout the reanalysis series.");
                Require(!(bool)faulted.GetValue(worker)!, "A worker faulted during mask changes.");
            }
        }
        finally
        {
            resume.Release();
            lock (gate)
            {
                if (artificialPause)
                    temporalRunning.SetValue(worker, false);
            }
            worker.Dispose();
            Require(SpinWait.SpinUntil(() =>
            {
                lock (gate) return !(bool)temporalRunning.GetValue(worker)!;
            }, TimeSpan.FromSeconds(120)), "Temporal worker did not stop after the barrier was released.");
        }

        void InstallBarrier()
        {
            var result = baseResult.GetValue(worker)
                ?? throw new InvalidOperationException("No base result for the temporal worker.");
            var property = result.GetType().GetProperty("StationaryFilter")!;
            var original = (Func<double, double, bool>?)property.GetValue(result)
                ?? throw new InvalidOperationException("No real stationary filter.");
            var blocked = 0;
            property.SetValue(result, (Func<double, double, bool>)((start, end) =>
            {
                if (InTemporalAnalyzer() && (bool)masksChanged.GetValue(analyzer)!
                    && Interlocked.CompareExchange(ref blocked, 1, 0) == 0)
                {
                    entered.Release();
                    if (!resume.Wait(TimeSpan.FromSeconds(120)))
                        throw new TimeoutException("Timed out waiting to resume a temporal reanalysis.");
                }
                return original(start, end);
            }));
        }

        int TrackedMaskCount()
        {
            lock (gate)
            {
                var result = baseResult.GetValue(worker)
                    ?? throw new InvalidOperationException("No base result.");
                var masks = (IReadOnlyList<SsbNarrowbandMask>)result.GetType().GetProperty("Masks")!.GetValue(result)!;
                Require(masks.Any(mask => Math.Abs(mask.FrequencyHz - PersistentTone) < 60),
                    "The continuously present tone's base mask expired.");
                return Tones.Count(tone => masks.Any(mask => Math.Abs(mask.FrequencyHz - tone) < 60));
            }
        }

        void ChangeOneMask(int previousCount)
        {
            while (tick < 200 && TrackedMaskCount() == previousCount)
                SubmitAndWait(tick++, false);
            lock (gate)
            {
                Require(TrackedMaskCount() == previousCount - 1,
                    "The base worker did not detect the next real tone-mask change.");
            }
        }

        void SubmitAndWait(int index, bool waitTemporal)
        {
            var frame = Frame(index, true);
            lock (gate)
            {
                worker.Submit(frame);
                var received = epoch.AddMilliseconds(index * 50);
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
        }

        void WaitIdle(bool includeTemporal) => Require(SpinWait.SpinUntil(() =>
        {
            lock (gate)
                return (bool)faulted.GetValue(worker)! || !(bool)running.GetValue(worker)!
                    && (!includeTemporal || !(bool)temporalRunning.GetValue(worker)!
                        && !(bool)publishing.GetValue(worker)!);
        }, TimeSpan.FromSeconds(120)) && !(bool)faulted.GetValue(worker)!,
            "Workers did not finish or faulted.");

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
