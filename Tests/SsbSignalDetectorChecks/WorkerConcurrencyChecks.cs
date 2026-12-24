using System;
using System.Diagnostics;
using System.Reflection;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Services;

internal static class WorkerConcurrencyChecks
{
    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;

    internal static void Run()
    {
        var workerType = typeof(SsbDetectionWorker);
        var detectorField = workerType.GetField("_detector", PrivateInstance)!;
        var gateField = workerType.GetField("_gate", PrivateInstance)!;
        var runningField = workerType.GetField("_running", PrivateInstance)!;
        var pendingField = workerType.GetField("_pending", PrivateInstance)!;
        var staleField = workerType.GetField("_staleResults", PrivateInstance)!;
        var temporalWriteSequence = workerType.GetField("_temporalWriteSequence", PrivateInstance)!;
        var temporalReadSequence = workerType.GetField("_temporalReadSequence", PrivateInstance)!;
        using var worker = new SsbDetectionWorker();
        var gate = gateField.GetValue(worker)!;
        var detector = detectorField.GetValue(worker)!;
        var detectorGate = typeof(SsbSignalDetector).GetField("_gate", PrivateInstance)!.GetValue(detector)!;
        var temporal = new SsbTemporalOptions(SsbTemporalMode.DiagnosticsOnly);
        worker.ConfigureDetector(new SsbDetectorOptions { Temporal = temporal }, false);
        worker.Configure(true, SsbMode.Usb, 50, false, 5000);
        WaitIdle();

        Monitor.Enter(detectorGate);
        try
        {
            var data = new byte[512];
            Array.Fill(data, (byte)70);
            lock (gate)
            {
                worker.Submit(Frame(data, 0));
                data[0] = 123;
                var pending = (FtxSpectrumFrame)pendingField.GetValue(worker)!;
                Require(pending.SpectrumData[0] == 70, "worker retained the caller's mutable FFT buffer");
            }
            Require(SpinWait.SpinUntil(() =>
            {
                lock (gate) return pendingField.GetValue(worker) is null && (bool)runningField.GetValue(worker)!;
            }, TimeSpan.FromSeconds(5)), "worker did not start processing");

            var responsive = Task.Run(() =>
            {
                lock (gate)
                {
                    for (uint i = 1; i <= 160; i++)
                        worker.Submit(Frame(new byte[512], i));
                    Require(PendingTemporalCount() <= 1,
                        "sampled temporal history grew beyond one pending frame");
                }
                _ = worker.GetSnapshot();
                _ = worker.GetProfile();
                _ = worker.GetTemporalStatistics();
                worker.Configure(true, SsbMode.Usb, 50, true, 5000);
            });
            Require(responsive.Wait(TimeSpan.FromSeconds(5)),
                "frame submission, snapshot reads or TX configuration blocked on analysis");
            lock (gate)
            {
                Require(PendingTemporalCount() <= 1,
                    "temporal input was not reduced to its configured sample rate");
                Require(worker.GetSnapshot().Count == 0, "TX exposed a stale snapshot");
            }
        }
        finally
        {
            Monitor.Exit(detectorGate);
        }
        WaitIdle();
        lock (gate)
            Require((long)staleField.GetValue(worker)! > 0, "in-flight pre-TX result was not discarded");

        worker.Configure(true, SsbMode.Lsb, 50, false, 5000);
        Require(worker.GetSnapshot().Count == 0, "mode change exposed an old snapshot");
        worker.Configure(false, null, 50, false, 5000);
        Require(worker.GetSnapshot().Count == 0, "disabled detector exposed a snapshot");
        CallbackDoesNotBlockBase();

        void WaitIdle() => Require(SpinWait.SpinUntil(() =>
        {
            lock (gate) return !(bool)runningField.GetValue(worker)!;
        }, TimeSpan.FromSeconds(5)), "worker did not stop");

        long PendingTemporalCount() =>
            (long)temporalWriteSequence.GetValue(worker)!
            - (long)temporalReadSequence.GetValue(worker)!;
    }

    private static void CallbackDoesNotBlockBase()
    {
        using var worker = new SsbDetectionWorker();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var exited = new ManualResetEventSlim();
        var type = typeof(SsbDetectionWorker);
        var gate = type.GetField("_gate", PrivateInstance)!.GetValue(worker)!;
        var calls = type.GetField("_baseProcessCalls", PrivateInstance)!;
        Action<SsbDetectionAnalysisSnapshot> callback = _ =>
        {
            entered.Set();
            release.Wait();
            exited.Set();
        };
        worker.AnalysisCompleted += callback;
        try
        {
            worker.Configure(true, SsbMode.Usb, 50, false, 5000);
            for (uint i = 0; i < 20 && !entered.IsSet; i++)
            {
                worker.Submit(Frame(new byte[512], i));
                Thread.Sleep(125);
            }
            Require(entered.Wait(TimeSpan.FromSeconds(5)), "analysis callback was not invoked");
            long before;
            lock (gate) before = (long)calls.GetValue(worker)!;
            worker.Submit(Frame(new byte[512], 21));
            Require(SpinWait.SpinUntil(() =>
            {
                lock (gate) return (long)calls.GetValue(worker)! > before;
            }, TimeSpan.FromSeconds(5)), "a blocked acquisition callback stopped base processing");
        }
        finally
        {
            worker.AnalysisCompleted -= callback;
            release.Set();
            if (entered.IsSet)
                Require(exited.Wait(TimeSpan.FromSeconds(5)), "blocked callback did not exit");
        }
    }

    internal static void StartupResultsDelay()
    {
        using var worker = new SsbDetectionWorker();
        var type = typeof(SsbDetectionWorker);
        var gate = type.GetField("_gate", PrivateInstance)!.GetValue(worker)!;
        var running = type.GetField("_running", PrivateInstance)!;
        var temporalRunning = type.GetField("_temporalRunning", PrivateInstance)!;
        var publishing = type.GetField("_publishing", PrivateInstance)!;
        var workerSnapshot = type.GetField("_snapshot", PrivateInstance)!;
        var hasFreshAnalysis = type.GetField("_hasFreshAnalysis", PrivateInstance)!;
        var lastFrameTimestamp = type.GetField("_lastFrameTimestamp", PrivateInstance)!;
        worker.Configure(true, SsbMode.Usb, 50, false, 5000, resultsDelaySeconds: 1);
        worker.Submit(Frame(new byte[512], 0));
        Require(SpinWait.SpinUntil(() =>
        {
            lock (gate) return !(bool)running.GetValue(worker)!
                && !(bool)temporalRunning.GetValue(worker)! && !(bool)publishing.GetValue(worker)!;
        }, TimeSpan.FromSeconds(5)), "worker did not process its startup frame");
        lock (gate)
        {
            hasFreshAnalysis.SetValue(worker, true);
            lastFrameTimestamp.SetValue(worker, Stopwatch.GetTimestamp());
            workerSnapshot.SetValue(worker, new[]
            {
                new SsbDetection(14_200_000, SsbMode.Usb, 0.9, 20, 3000, DateTime.UtcNow, DateTime.UtcNow)
            });
        }

        Require(!worker.TryGetCurrentSnapshot(out var early) && early.Count == 0
            && worker.GetSnapshot().Count == 0,
            "worker exposed detections before the configured startup delay elapsed");
        Thread.Sleep(1100);
        Require(worker.TryGetCurrentSnapshot(out var ready) && ready.Count == 1
            && worker.GetSnapshot().Count == 1,
            "worker did not expose detections after the startup delay elapsed");

        worker.Configure(true, SsbMode.Usb, 50, false, 5000, resultsDelaySeconds: 2);
        Require(!worker.TryGetCurrentSnapshot(out var reconfigured) && reconfigured.Count == 0,
            "changing the startup delay exposed a stale snapshot");
        worker.Submit(Frame(new byte[512], 1));
        Require(!worker.TryGetCurrentSnapshot(out var restarted) && restarted.Count == 0,
            "changing the startup delay did not restart the warm-up interval");
    }

    internal static void Sequence(Func<int, FtxSpectrumFrame> frames)
    {
        using var worker = new SsbDetectionWorker();
        var detector = new SsbSignalDetector();
        var options = new SsbDetectorOptions();
        var type = typeof(SsbDetectionWorker);
        var gate = type.GetField("_gate", PrivateInstance)!.GetValue(worker)!;
        var running = type.GetField("_running", PrivateInstance)!;
        var publishing = type.GetField("_publishing", PrivateInstance)!;
        var received = type.GetField("_pendingReceivedUtc", PrivateInstance)!;
        worker.ConfigureDetector(options, false);
        worker.Configure(true, SsbMode.Usb, 50, false, 5000);
        for (var i = 0; i < 20; i++)
        {
            var frame = frames(i);
            DateTime timestamp;
            lock (gate)
            {
                worker.Submit(frame);
                timestamp = (DateTime)received.GetValue(worker)!;
            }
            Require(SpinWait.SpinUntil(() =>
            {
                lock (gate) return !(bool)running.GetValue(worker)! && !(bool)publishing.GetValue(worker)!;
            }, TimeSpan.FromSeconds(5)), "worker did not finish a controlled frame");
            detector.Process(frame, SsbMode.Usb, 50, timestamp, options);
            var actual = worker.GetSnapshot();
            var expected = detector.GetSnapshot();
            Require(actual.All(detection => detection.ConfidenceDiagnostics is not null
                && detection.DetectionConfidencePercent is >= 0 and <= 100),
                $"worker returned invalid confidence at frame {i}");
            Require(actual.All(detection => detection.StandardCarrierBeforeRasterHz == detection.EstimatedFrequencyHz
                && detection.CarrierSource == SsbCarrierSource.Standard && detection.HarmonicEstimate is null),
                $"disabled HCE did not publish the standard carrier at frame {i}");
            Require(actual.Select(detection => detection with
                {
                    DetectionConfidencePercent = 0,
                    StandardCarrierBeforeRasterHz = null,
                    ConfidenceDiagnostics = null
                }).SequenceEqual(expected.Select(detection => detection with
                {
                    DetectionConfidencePercent = 0,
                    ConfidenceDiagnostics = null
                })),
                $"worker results differ from direct processing at frame {i}");
            Thread.Sleep(125);
        }
        var final = worker.GetSnapshot();
        Require(final.Count > 0, "controlled signal produced no detections");
        Require(final.Any(detection => detection.DetectionConfidencePercent > 0),
            "worker did not produce confidence for the controlled signal");
    }

    internal static void RangeFilterConfiguration()
    {
        using var worker = new SsbDetectionWorker();
        var type = typeof(SsbDetectionWorker);
        var gate = type.GetField("_gate", PrivateInstance)!.GetValue(worker)!;
        var now = DateTime.UtcNow;
        var outside = new SsbDetection(3_525_000, SsbMode.Lsb, 1, 10, 2700, now, now)
        {
            EstimatedFrequencyHz = 3_525_000,
            BandStartFrequencyHz = 3_522_300,
            BandEndFrequencyHz = 3_525_000
        };
        var inside = outside with
        {
            FrequencyHz = 3_700_000,
            EstimatedFrequencyHz = 3_700_000,
            BandStartFrequencyHz = 3_697_300,
            BandEndFrequencyHz = 3_700_000
        };
        lock (gate)
        {
            type.GetField("_snapshot", PrivateInstance)!.SetValue(worker, new[] { outside, inside });
            type.GetField("_hasFreshAnalysis", PrivateInstance)!.SetValue(worker, true);
            type.GetField("_lastFrameTimestamp", PrivateInstance)!.SetValue(worker, Stopwatch.GetTimestamp());
        }
        Require(worker.GetSnapshot().Count == 2, "Unrestricted snapshot omitted a detection.");
        worker.ConfigureDetector(new SsbDetectorOptions { LimitToIaruRegion1SsbRanges = true }, false);
        var filtered = worker.GetSnapshot();
        Require(filtered.Count == 1 && filtered[0].FrequencyHz == inside.FrequencyHz,
            "Enabling the IARU SSB range did not immediately remove the out-of-range detection.");
        Require(worker.FindNearest(outside.FrequencyHz)?.FrequencyHz == inside.FrequencyHz,
            "SEEK still exposed an out-of-range detection.");
    }

    internal static void TemporalConfiguration()
    {
        var temporal = new SsbTemporalOptions(SsbTemporalMode.DiagnosticsOnly);
        var options = new SsbDetectorOptions { Temporal = temporal };
        var analyzer = new SsbTemporalAnalyzer();
        analyzer.Configure(temporal, true, SsbMode.Usb, options, 50, 2000);
        var time = DateTime.UtcNow;
        for (uint i = 0; i < 20; i++)
            analyzer.Observe(Frame(new byte[512], i), time.AddMilliseconds(i * 50), false);
        var saved = analyzer.CaptureState();
        var before = analyzer.GetDiagnosticsSnapshot();
        var history = before.History.Count;
        Require(history > 0, "temporal history was not populated");
        for (uint i = 20; i < 30; i++)
        {
            analyzer.Observe(Frame(new byte[512], i), time.AddMilliseconds(i * 50), false);
            analyzer.ProcessReadyWindows();
        }
        analyzer.RestoreState(saved);
        var restored = analyzer.GetDiagnosticsSnapshot();
        Require(restored.ReceivedFrames == before.ReceivedFrames
            && restored.StoredFrames == before.StoredFrames
            && restored.AnalyzedWindows == before.AnalyzedWindows
            && restored.History.Select(item => item.ReceivedUtc)
                .SequenceEqual(before.History.Select(item => item.ReceivedUtc)),
            "rollback retained temporal data from discarded work");

        var outputOptions = options with
        {
            CarrierOffsetHz = 500, FrequencyRasterHz = 50,
            DiagnosticView = SsbDiagnosticView.Spectrum,
            LevelExponent = 0.5, MinimumMatchScore = 0.05
        };
        analyzer.Configure(temporal, true, SsbMode.Usb, outputOptions, 50, 2000);
        Require(analyzer.GetDiagnosticsSnapshot().History.Count == history,
            "output, presentation or inactive sensitivity settings reset temporal history");

        var changed = temporal with { Mode = SsbTemporalMode.AdditionalDetections, MinimumConfidence = 0.8 };
        analyzer.Configure(changed, true, SsbMode.Usb, outputOptions with { Temporal = changed }, 50, 2000);
        Require(analyzer.GetDiagnosticsSnapshot().History.Count == history,
            "temporal output mode or confidence reset evidence");

        changed = changed with { Resolution = SsbTemporalResolution.Native };
        analyzer.Configure(changed, true, SsbMode.Usb, outputOptions with { Temporal = changed }, 50, 2000);
        Require(analyzer.GetDiagnosticsSnapshot().History.Count == 0,
            "temporal resolution change retained incompatible evidence");
    }

    internal static void DisposeAndConfigurationStress()
    {
        var type = typeof(SsbDetectionWorker);
        var worker = new SsbDetectionWorker();
        var gate = type.GetField("_gate", PrivateInstance)!.GetValue(worker)!;
        var detector = type.GetField("_detector", PrivateInstance)!.GetValue(worker)!;
        var detectorGate = typeof(SsbSignalDetector).GetField("_gate", PrivateInstance)!.GetValue(detector)!;
        var running = type.GetField("_running", PrivateInstance)!;
        var pending = type.GetField("_pending", PrivateInstance)!;
        worker.Configure(true, SsbMode.Usb, 50, false, 5000);
        Require(SpinWait.SpinUntil(() =>
        {
            lock (gate) return !(bool)running.GetValue(worker)!;
        }, TimeSpan.FromSeconds(5)), "worker initialization did not finish");
        Monitor.Enter(detectorGate);
        try
        {
            worker.Submit(Frame(new byte[512], 0));
            Require(SpinWait.SpinUntil(() =>
            {
                lock (gate) return pending.GetValue(worker) is null && (bool)running.GetValue(worker)!;
            }, TimeSpan.FromSeconds(5)), "worker did not start before disposal");
            Require(Task.Run(worker.Dispose).Wait(TimeSpan.FromSeconds(5)),
                "Dispose blocked on an in-flight detector operation");
        }
        finally
        {
            Monitor.Exit(detectorGate);
        }
        Require(SpinWait.SpinUntil(() =>
        {
            lock (gate) return !(bool)running.GetValue(worker)!;
        }, TimeSpan.FromSeconds(5)), "worker did not stop after disposal");
        Require(worker.GetSnapshot().Count == 0, "disposed worker published an in-flight result");

        using var stressed = new SsbDetectionWorker();
        stressed.Configure(true, SsbMode.Usb, 50, false, 5000);
        var sender = Task.Run(() =>
        {
            for (uint i = 0; i < 500; i++)
                stressed.Submit(Frame(new byte[512], i));
        });
        var control = Task.Run(() =>
        {
            for (var i = 0; i < 500; i++)
            {
                stressed.Configure(true, i % 2 == 0 ? SsbMode.Usb : SsbMode.Lsb, 50, i % 3 == 0, 5000);
                _ = stressed.GetSnapshot();
                _ = stressed.GetProfile();
            }
        });
        Require(Task.WaitAll([sender, control], TimeSpan.FromSeconds(10)),
            "concurrent configuration and submission deadlocked");
        stressed.Configure(false, null, 50, false, 5000);
        Require(stressed.GetSnapshot().Count == 0, "disabled worker published a stale detection");
    }

    internal static void CenterChangeDiscardsInFlight()
    {
        using var worker = new SsbDetectionWorker();
        var type = typeof(SsbDetectionWorker);
        var gate = type.GetField("_gate", PrivateInstance)!.GetValue(worker)!;
        var detector = type.GetField("_detector", PrivateInstance)!.GetValue(worker)!;
        var detectorGate = typeof(SsbSignalDetector).GetField("_gate", PrivateInstance)!.GetValue(detector)!;
        var running = type.GetField("_running", PrivateInstance)!;
        var pending = type.GetField("_pending", PrivateInstance)!;
        var history = typeof(SsbSignalDetector).GetField("_history", PrivateInstance)!;
        worker.Configure(true, SsbMode.Usb, 50, false, 5000);
        Require(SpinWait.SpinUntil(() =>
        {
            lock (gate) return !(bool)running.GetValue(worker)!;
        }, TimeSpan.FromSeconds(5)), "worker initialization did not finish");
        Monitor.Enter(detectorGate);
        try
        {
            worker.Submit(Frame(new byte[512], 0));
            Require(SpinWait.SpinUntil(() =>
            {
                lock (gate) return pending.GetValue(worker) is null && (bool)running.GetValue(worker)!;
            }, TimeSpan.FromSeconds(5)), "old center frame did not enter processing");
            worker.Submit(Frame(new byte[512], 1) with { CenterFrequencyHz = 14_201_000 });
        }
        finally
        {
            Monitor.Exit(detectorGate);
        }
        Require(SpinWait.SpinUntil(() =>
        {
            lock (gate) return !(bool)running.GetValue(worker)!;
        }, TimeSpan.FromSeconds(5)), "worker did not finish center transition");
        var samples = (System.Collections.IList)history.GetValue(detector)!;
        Require(samples.Count == 1
            && (ulong)samples[0]!.GetType().GetProperty("Center")!.GetValue(samples[0])! == 14_201_000,
            "an in-flight frame from the old center changed detector history");
    }

    internal static void FaultRecovery()
    {
        using var worker = new SsbDetectionWorker();
        var type = typeof(SsbDetectionWorker);
        var gate = type.GetField("_gate", PrivateInstance)!.GetValue(worker)!;
        var detector = type.GetField("_detector", PrivateInstance)!.GetValue(worker)!;
        var running = type.GetField("_running", PrivateInstance)!;
        var faulted = type.GetField("_faulted", PrivateInstance)!;
        var lastTime = typeof(SsbSignalDetector).GetField("_lastTime", PrivateInstance)!;
        var options = new SsbDetectorOptions();
        worker.Configure(true, SsbMode.Usb, 50, false, 5000);
        worker.Submit(Frame(new byte[512], 0));
        WaitIdle();
        var before = lastTime.GetValue(detector);
        Require(before is not null, "failed to initialize detector state");

        lock (gate)
        {
            worker.ConfigureDetector(options with { MinimumBandwidthHz = 1 }, false);
            worker.Submit(Frame(new byte[512], 1));
        }
        WaitIdle();
        Require((bool)faulted.GetValue(worker)! && Equals(lastTime.GetValue(detector), before),
            "failed analysis did not restore its previous state");

        lock (gate)
        {
            worker.ConfigureDetector(options, false);
            worker.Submit(Frame(new byte[512], 2));
        }
        WaitIdle();
        Require(!(bool)faulted.GetValue(worker)! && !Equals(lastTime.GetValue(detector), before),
            "correcting detector options did not restart processing");

        void WaitIdle() => Require(SpinWait.SpinUntil(() =>
        {
            lock (gate) return !(bool)running.GetValue(worker)!;
        }, TimeSpan.FromSeconds(5)), "worker did not finish fault recovery");
    }

    private static FtxSpectrumFrame Frame(byte[] data, uint sequence) =>
        new(1, 0, sequence, 1, sequence, 14_200_000, 48_000, 512, data, true);

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
