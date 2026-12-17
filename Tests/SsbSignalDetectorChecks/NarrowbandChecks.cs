using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using FTX1Control.Services;

internal static class NarrowbandChecks
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly SsbDetectorOptions Enabled = new() { ContinuousNarrowbandRejection = true };
    private const long Center = 14_200_000;

    internal static void Run()
    {
        IrregularTiming();
        MaskGeometryStability();
        IaruRanges();
        LiveWorkerIaruRanges();
        var single = RunScene(t => Frame(t, [Center + 5000]));
        Check(single.GetNarrowbandMasks().Count == 1, "continuous tone not detected");
        var mask = single.GetNarrowbandMasks()[0];
        Check(Math.Abs(mask.FrequencyHz - (Center + 5000)) < 60 && mask.WidthHz <= 150
            && mask.Presence >= .9 && mask.StartHz < mask.FrequencyHz && mask.EndHz > mask.FrequencyHz,
            "mask diagnostics incorrect");
        Check(single.GetSnapshot().Count == 0, "tone produced an SSB detection");

        var multiple = RunScene(t => Frame(t, [Center - 5000, Center + 5000]));
        Check(multiple.GetNarrowbandMasks().Count == 2, "multiple tones not detected");

        var signal = new Signal(Center, SsbMode.Usb);
        var ssb = RunScene(t => Frame(t, [], signal));
        Check(ssb.GetNarrowbandMasks().Count == 0, "SSB without tone masked");
        Check(Near(ssb, Center), "SSB without tone lost");
        var adjacent = RunScene(t => Frame(t, [Center + 4000], signal));
        Check(adjacent.GetNarrowbandMasks().Count == 1 && Near(adjacent, Center), "adjacent SSB lost");
        var inside = RunScene(t => Frame(t, [Center + 1600], signal));
        Check(inside.GetNarrowbandMasks().Count == 1 && Near(inside, Center), "SSB containing tone lost");

        var intermittent = RunScene(t => Frame(t, t % 4 < 2 ? [Center + 5000] : []));
        Check(intermittent.GetNarrowbandMasks().Count == 0, "intermittent CW masked");
        var insufficient = new SsbSignalDetector();
        for (var t = 0; t <= 12; t++)
            insufficient.Process(Frame(t, t is 5 or 9 ? [] : [Center + 5000]),
                SsbMode.Usb, 50, Start.AddMilliseconds(t * 250), Enabled);
        Check(insufficient.GetNarrowbandMasks().Count == 0, "presence below 90% activated a mask");
        var drifting = RunScene(t => Frame(t, [Center + 5000 + (t % 2) * 23]));
        Check(drifting.GetNarrowbandMasks().Count == 1, "one-bin frequency jitter lost the tone");
        var wide = RunScene(t => Frame(t, [Center + 5000], toneRadius: 120));
        Check(wide.GetNarrowbandMasks().Count == 0, "broad emission was masked");
        var drop = RunScene(t => Frame(t, [Center + 5000]));
        drop.Process(Frame(21, []), SsbMode.Usb, 50, Start.AddMilliseconds(21 * 250), Enabled);
        Check(drop.GetNarrowbandMasks().Count == 1, "short dropout released mask");
        for (var t = 22; t <= 34; t++)
            drop.Process(Frame(t, []), SsbMode.Usb, 50, Start.AddMilliseconds(t * 250), Enabled);
        Check(drop.GetNarrowbandMasks().Count == 0, "mask did not release");

        var retuned = Frame(21, [], center: Center + 1000);
        single.Process(retuned, SsbMode.Usb, 50, Start.AddMilliseconds(20 * 250 + 20), Enabled);
        Check(single.GetNarrowbandMasks().Count == 0, "retune retained mask");
        single.Process(Frame(22, [Center + 5000]), SsbMode.Usb, 50, Start.AddMilliseconds(21 * 250), Enabled);
        Check(single.GetNarrowbandMasks().Count == 0, "return to previous center reused pre-retune history");
        var resized = Frame(22, [], fft: 1024);
        multiple.Process(resized, SsbMode.Usb, 50, Start.AddMilliseconds(22 * 250), Enabled);
        Check(multiple.GetNarrowbandMasks().Count == 0, "geometry change retained mask");
        var coarse = RunScene(t => Frame(t, [Center + 5000], fft: 512));
        Check(coarse.GetNarrowbandMasks().Count == 0, "coarse FFT used unreliable width");

        var original = Frame(0, [Center + 5000]);
        var bytes = (byte[])original.SpectrumData.Clone();
        var filtered = SsbSignalDetector.ApplyNarrowbandMask(original, [mask]);
        Check(bytes.SequenceEqual(original.SpectrumData), "mask modified original FFT");
        var toneBin = (int)Math.Round((Center + 5000 - original.FirstBinCenterHz) / original.BinSpacingHz);
        Check(filtered.SpectrumData[toneBin] > 0
            && filtered.SpectrumData[toneBin] + 30 < original.SpectrumData[toneBin]
            && filtered.SpectrumData[toneBin - 20] == original.SpectrumData[toneBin - 20],
            "interpolation did not remove tone energy while preserving neighboring data");
        EffectiveMaskCoalescing(original, mask);

        var on = new SsbSignalDetector();
        var off = new SsbSignalDetector();
        SsbDiagnosticSnapshot? snapshot = null;
        for (var t = 0; t <= 20; t++)
        {
            var frame = Frame(t, [Center + 1600], signal);
            on.Process(frame, SsbMode.Usb, 50, Start.AddMilliseconds(t * 250), Enabled, true);
            off.Process(frame, SsbMode.Usb, 50, Start.AddMilliseconds(t * 250), new(), true);
            snapshot = on.GetProfile()?.Snapshot ?? snapshot;
        }
        Check(snapshot is not null && snapshot.NarrowbandMasks.Count == 1, "snapshot lacks mask");
        var replay = new SsbSignalDetector();
        replay.RestoreDiagnosticState(snapshot!.Before);
        replay.Process(snapshot.Frame, snapshot.Mode, snapshot.Sensitivity, snapshot.AnalysisUtc, snapshot.Options, true);
        Check(JsonSerializer.Serialize(replay.GetProfile()!.Snapshot!.After, SsbDiagnosticExport.JsonOptions)
            == JsonSerializer.Serialize(snapshot.After, SsbDiagnosticExport.JsonOptions), "snapshot replay differs");
        Check(replay.GetProfile()!.Snapshot!.AggregatedDbFs.SequenceEqual(snapshot.AggregatedDbFs)
            && replay.GetProfile()!.Snapshot!.LiveDbFs.SequenceEqual(snapshot.LiveDbFs),
            "snapshot replay produced different filtered spectrum");
        var next = Frame(21, [Center + 1600], signal);
        on.Process(next, SsbMode.Usb, 50, Start.AddMilliseconds(21 * 250), new(), true);
        off.Process(next, SsbMode.Usb, 50, Start.AddMilliseconds(21 * 250), new(), true);
        Check(on.GetNarrowbandMasks().Count == 0
            && on.GetProfile()!.Snapshot!.AggregatedDbFs.SequenceEqual(off.GetProfile()!.Snapshot!.AggregatedDbFs)
            && on.GetProfile()!.Snapshot!.LiveDbFs.SequenceEqual(off.GetProfile()!.Snapshot!.LiveDbFs),
            "disabling did not restore original spectrum processing");

        var frames = Enumerable.Range(0, 12).Select(t => new SsbTemporalFrame(
            Start.AddMilliseconds(t * 50), Frame(t, [Center + 1600], signal))).ToArray();
        var options = Enabled with { Temporal = new SsbTemporalOptions(SsbTemporalMode.DiagnosticsOnly)
            { Resolution = SsbTemporalResolution.Hz100 } };
        var masked = SsbSignalDetector.AnalyzeTemporalWindow(frames, SsbMode.Usb, 50, options,
            inside.GetNarrowbandMasks());
        var cleanFrames = frames.Select(item => item with
        {
            Frame = SsbSignalDetector.ApplyNarrowbandMask(item.Frame, inside.GetNarrowbandMasks())
        }).ToArray();
        var reference = SsbSignalDetector.AnalyzeTemporalWindow(cleanFrames, SsbMode.Usb, 50,
            options with { ContinuousNarrowbandRejection = false });
        Check(JsonSerializer.Serialize(masked, SsbDiagnosticExport.JsonOptions)
            == JsonSerializer.Serialize(reference, SsbDiagnosticExport.JsonOptions),
            "temporal analysis did not filter before resolution reduction");
        TemporalMaskChanges(inside.GetNarrowbandMasks());
    }

    private static void IaruRanges()
    {
        const long center = 7_060_000;
        const long outside = 7_040_000;
        const long boundary = 7_059_000;
        const long inside = 7_070_000;
        var limited = Enabled with { LimitToIaruRegion1SsbRanges = true };
        var detector = new SsbSignalDetector();
        for (var t = 0; t <= 20; t++)
            detector.Process(Frame(t, [outside, boundary, inside], center: center),
                SsbMode.Usb, 50, Start.AddMilliseconds(t * 250), Enabled);
        var unrestricted = detector.GetNarrowbandMasks().ToArray();
        Check(unrestricted.Length == 3, "unrestricted scene did not contain all three masks");

        detector.ConfigureOutput(limited);
        Check(detector.GetNarrowbandMasks().Count == 2
            && detector.GetNarrowbandMasks().All(mask => mask.FrequencyHz > 7_050_000),
            "enabling IARU limit retained an out-of-range held mask");
        detector.Process(Frame(21, [outside, boundary, inside], center: center),
            SsbMode.Usb, 50, Start.AddMilliseconds(21 * 250), limited);
        Check(detector.GetNarrowbandMasks().Count == 2
            && detector.GetNarrowbandMasks().All(mask =>
                unrestricted.Any(original => original.StartHz == mask.StartHz && original.EndHz == mask.EndHz)),
            "IARU limit changed in-range or boundary mask geometry");
        detector.Process(Frame(22, [outside, boundary, inside], center: center),
            SsbMode.Usb, 50, Start.AddMilliseconds(22 * 250), Enabled);
        Check(detector.GetNarrowbandMasks().Count == 3,
            "disabling IARU limit did not restore full-spectrum masks");

        var empty = new SsbSignalDetector();
        for (var t = 0; t <= 20; t++)
            empty.Process(Frame(t, [outside], center: outside),
                SsbMode.Usb, 50, Start.AddMilliseconds(t * 250), limited);
        Check(empty.GetNarrowbandMasks().Count == 0,
            "IARU limit searched a spectrum without relevant SSB ranges");
    }

    private static void LiveWorkerIaruRanges()
    {
        using var worker = new SsbDetectionWorker();
        var type = typeof(SsbDetectionWorker);
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
        var gate = type.GetField("_gate", flags)!.GetValue(worker)!;
        var running = type.GetField("_running", flags)!;
        var faulted = type.GetField("_faulted", flags)!;
        var pendingReceived = type.GetField("_pendingReceivedUtc", flags)!;
        var baseResult = type.GetField("_baseResult", flags)!;
        var epoch = DateTime.UtcNow;
        worker.ConfigureDetector(Enabled, false);
        worker.Configure(true, SsbMode.Usb, 50, false, 60_000);
        WaitIdle();
        for (var t = 0; t <= 20; t++)
        {
            lock (gate)
            {
                worker.Submit(Frame(t, [7_040_000, 7_070_000], center: 7_060_000));
                pendingReceived.SetValue(worker, epoch.AddMilliseconds(t * 250));
            }
            WaitIdle();
        }
        Check(Masks("Masks").Count == 2 && Masks("AnalysisMasks").Count == 2,
            "worker did not establish the unrestricted masks");
        worker.ConfigureDetector(Enabled with { LimitToIaruRegion1SsbRanges = true }, false);
        WaitIdle();
        Check(Masks("Masks").Count == 1 && Masks("AnalysisMasks").Count == 1
            && Masks("AnalysisMasks")[0].FrequencyHz > 7_060_000,
            "worker retained an out-of-range analysis mask after a live option change without a new frame");

        IReadOnlyList<SsbNarrowbandMask> Masks(string property)
        {
            lock (gate)
            {
                var result = baseResult.GetValue(worker)!;
                return (IReadOnlyList<SsbNarrowbandMask>)result.GetType().GetProperty(property)!.GetValue(result)!;
            }
        }

        void WaitIdle() => Check(SpinWait.SpinUntil(() =>
        {
            lock (gate)
                return (bool)faulted.GetValue(worker)! || !(bool)running.GetValue(worker)!;
        }, TimeSpan.FromSeconds(15)) && !(bool)faulted.GetValue(worker)!,
            "worker did not finish IARU mask update");
    }

    private static void MaskGeometryStability()
    {
        const double bin = 10;
        var release = TimeSpan.FromSeconds(1);
        SsbNarrowbandMask Mask(double start, double end, DateTime confirmed, double presence = 0.9) =>
            new((start + end) / 2, end - start, presence, start, end, confirmed);
        IReadOnlyList<SsbNarrowbandMask> Update(IReadOnlyList<SsbNarrowbandMask> old,
            IReadOnlyList<SsbNarrowbandMask> detected, DateTime now) =>
            SsbSignalDetector.StabilizeNarrowbandMasks(old, detected, bin, now, release);

        var initial = Update([], [Mask(1000, 1100, Start)], Start).Single();
        Check(initial.GeometrySinceUtc == Start, "new mask did not record geometry age");
        var almostThreeSeconds = Start.AddTicks(TimeSpan.FromSeconds(3).Ticks - 1);
        var held = Update([initial], [Mask(1020, 1120, almostThreeSeconds, 0.95)],
            almostThreeSeconds).Single();
        Check(held.StartHz == initial.StartHz && held.EndHz == initial.EndHz
            && held.FrequencyHz == initial.FrequencyHz && held.WidthHz == initial.WidthHz
            && held.GeometrySinceUtc == Start && held.LastConfirmedUtc == almostThreeSeconds
            && held.Presence == 0.95, "confirmation changed geometry or reset its age before three seconds");
        var atThreeSeconds = Start.AddSeconds(3);
        var changed = Update([held], [Mask(1020, 1120, atThreeSeconds, 0.96)],
            atThreeSeconds).Single();
        Check(changed.StartHz == 1020 && changed.EndHz == 1120
            && changed.GeometrySinceUtc == atThreeSeconds && changed.LastConfirmedUtc == atThreeSeconds,
            "significant geometry change was not applied at three seconds");
        var later = atThreeSeconds.AddSeconds(3);
        var oneBin = Update([changed], [Mask(1010, 1130, later, 0.97)], later).Single();
        Check(oneBin.StartHz == changed.StartHz && oneBin.EndHz == changed.EndHz
            && oneBin.GeometrySinceUtc == atThreeSeconds && oneBin.Presence == 0.97
            && oneBin.LastConfirmedUtc == later, "one-bin boundary changes were not ignored after three seconds");
        var moreThanOne = Update([oneBin], [Mask(1009, 1130, later.AddTicks(1))],
            later.AddTicks(1)).Single();
        Check(moreThanOne.StartHz == 1009 && moreThanOne.EndHz == 1130
            && moreThanOne.GeometrySinceUtc == later.AddTicks(1),
            "a boundary change greater than one bin was ignored");

        var legacy = initial with { GeometrySinceUtc = null, LastConfirmedUtc = Start.AddSeconds(1) };
        var legacyConfirmed = Update([legacy], [Mask(1020, 1120, Start.AddSeconds(2))],
            Start.AddSeconds(2)).Single();
        Check(legacyConfirmed.StartHz == initial.StartHz
            && legacyConfirmed.GeometrySinceUtc == legacy.LastConfirmedUtc,
            "legacy mask did not use its last confirmation as geometry age");
        var legacyChanged = Update([legacyConfirmed], [Mask(1020, 1120, Start.AddSeconds(4))],
            Start.AddSeconds(4)).Single();
        Check(legacyChanged.StartHz == 1020 && legacyChanged.GeometrySinceUtc == Start.AddSeconds(4),
            "legacy mask age was reset by confirmation");

        Check(Update([held], [], held.LastConfirmedUtc + release).Count == 1
            && Update([held], [], held.LastConfirmedUtc + release + TimeSpan.FromTicks(1)).Count == 0,
            "mask release boundary changed");
        var left = Mask(1000, 1100, Start) with { GeometrySinceUtc = Start };
        var right = Mask(1120, 1220, Start) with { GeometrySinceUtc = Start };
        var paired = Update([left, right],
            [Mask(1090, 1120, Start.AddSeconds(1)), Mask(990, 1000, Start.AddSeconds(1))],
            Start.AddSeconds(1));
        Check(paired.Count == 2 && paired[0].StartHz == right.StartHz
            && paired[1].StartHz == left.StartHz,
            "one-to-one matching failed to preserve both neighboring masks");
        var unrelated = Update([left], [Mask(1111, 1200, Start.AddSeconds(1))],
            Start.AddSeconds(1));
        Check(unrelated.Count == 2 && unrelated[0].StartHz == 1111 && unrelated[1].StartHz == 1000,
            "non-neighboring masks were incorrectly matched");

        var moving = Update([], [Mask(1000, 1020, Start)], Start);
        for (var i = 1; i <= 8; i++)
        {
            var now = Start.AddMilliseconds(i * 250);
            moving = Update(moving, [Mask(1000 + i * bin, 1020 + i * bin, now)], now);
            Check(moving.Count == 1 && moving[0].LastConfirmedUtc == now
                && moving[0].StartHz == 1000,
                "successive confirmations of a drifting tone duplicated or moved its stable mask");
        }
        var confirmed = Start.AddSeconds(2);
        Check(Update(moving, [], confirmed + release).Count == 1
            && Update(moving, [], confirmed + release + TimeSpan.FromTicks(1)).Count == 0,
            "drifting mask did not retain the last confirmation for release");
        moving = Update(moving, [Mask(1090, 1110, Start.AddSeconds(3))], Start.AddSeconds(3));
        Check(moving.Count == 1 && moving[0].StartHz == 1090
            && moving[0].GeometrySinceUtc == Start.AddSeconds(3),
            "drifting mask did not update its stable geometry after three seconds");
        var duplicates = Update([initial, initial], [Mask(1000, 1100, Start.AddSeconds(1))],
            Start.AddSeconds(1));
        Check(duplicates.Count == 1 && duplicates[0].LastConfirmedUtc == Start.AddSeconds(1),
            "duplicate previous masks survived confirmation");
        var displaced = initial with { LastObservedStartHz = 1400, LastObservedEndHz = 1500 };
        Check(Update([displaced], [Mask(1010, 1090, Start.AddSeconds(1))],
            Start.AddSeconds(1)).Count == 1,
            "obsolete stable geometry survived beside its new overlapping mask");
        var neighbors = Update([], [Mask(1000, 1020, Start), Mask(1030, 1050, Start)], Start);
        neighbors = Update(neighbors,
            [Mask(1000, 1020, Start.AddSeconds(1)), Mask(1030, 1050, Start.AddSeconds(1))],
            Start.AddSeconds(1));
        Check(neighbors.Count == 2 && neighbors[0].StartHz == 1000 && neighbors[1].StartHz == 1030,
            "neighboring distinct masks were combined");

        var detector = RunScene(t => Frame(t, [Center + 5000]));
        var snapshot = detector.CaptureState();
        var restored = new SsbSignalDetector();
        restored.RestoreDiagnosticState(snapshot);
        Check(snapshot.NarrowbandMasks.Single().GeometrySinceUtc.HasValue
            && restored.CaptureState().NarrowbandMasks.SequenceEqual(snapshot.NarrowbandMasks),
            "capture/restore lost mask geometry age");
        var nextFrame = Frame(21, [Center + 5000]);
        var nextTime = Start.AddMilliseconds(21 * 250);
        detector.Process(nextFrame, SsbMode.Usb, 50, nextTime, Enabled);
        restored.Process(nextFrame, SsbMode.Usb, 50, nextTime, Enabled);
        Check(detector.GetNarrowbandMasks().SequenceEqual(restored.GetNarrowbandMasks()),
            "restored detector did not reproduce mask confirmation");
        detector.RestoreDiagnosticState(snapshot);
        detector.Process(nextFrame, SsbMode.Usb, 50, nextTime, Enabled);
        Check(detector.GetNarrowbandMasks().SequenceEqual(restored.GetNarrowbandMasks()),
            "rollback did not restore mask geometry age");

        var observed = snapshot.NarrowbandMasks.Single();
        var heldGeometry = observed with
        {
            StartHz = observed.StartHz - 4 * nextFrame.BinSpacingHz,
            GeometrySinceUtc = Start.AddSeconds(2.5)
        };
        detector.RestoreDiagnosticState(snapshot with { NarrowbandMasks = [heldGeometry] });
        detector.Process(nextFrame, SsbMode.Usb, 50, nextTime, Enabled);
        Check(detector.GetNarrowbandMasks().Single().StartHz == heldGeometry.StartHz,
            "detector changed mask geometry before three seconds");
        var heldSnapshot = detector.CaptureState();
        restored.RestoreDiagnosticState(heldSnapshot);
        var boundaryTime = Start.AddSeconds(5.5);
        var boundaryFrame = Frame(22, [Center + 5000]);
        detector.Process(boundaryFrame, SsbMode.Usb, 50, boundaryTime, Enabled);
        restored.Process(boundaryFrame, SsbMode.Usb, 50, boundaryTime, Enabled);
        Check(detector.GetNarrowbandMasks().Single().StartHz != heldGeometry.StartHz
            && detector.GetNarrowbandMasks().Single().GeometrySinceUtc == boundaryTime
            && detector.GetNarrowbandMasks().SequenceEqual(restored.GetNarrowbandMasks()),
            "detector did not apply and restore a significant change at three seconds");

        foreach (var reset in new[] { "frequency", "geometry", "discontinuity" })
        {
            detector.RestoreDiagnosticState(snapshot);
            var center = reset == "frequency" ? Center + 1000 : Center;
            ushort fft = reset == "geometry" ? (ushort)1024 : (ushort)2048;
            var resetFrame = Frame(21, [center + 5000], center: center, fft: fft);
            if (reset == "discontinuity")
                resetFrame = resetFrame with { Flags = 2 };
            var resetTime = Start.AddMilliseconds(5020);
            detector.Process(resetFrame, SsbMode.Usb, 50, resetTime, Enabled);
            Check(detector.GetNarrowbandMasks().Count == 0,
                $"{reset}: mask was not reset immediately");
            for (var i = 1; i <= 14; i++)
                detector.Process(Frame(21 + i, [center + 5000], center: center, fft: fft),
                    SsbMode.Usb, 50, resetTime.AddMilliseconds(i * 250), Enabled);
            Check(detector.GetNarrowbandMasks().Count == 1
                && detector.GetNarrowbandMasks()[0].GeometrySinceUtc > resetTime,
                $"{reset}: reacquired mask retained its old geometry age");
        }
    }

    private static void EffectiveMaskCoalescing(FtxSpectrumFrame frame, SsbNarrowbandMask mask)
    {
        var method = typeof(SsbDetectionWorker).GetMethod("EffectiveMasks",
            BindingFlags.Static | BindingFlags.NonPublic)!;
        IReadOnlyList<SsbNarrowbandMask> Normalize(IReadOnlyList<SsbNarrowbandMask> masks) =>
            (IReadOnlyList<SsbNarrowbandMask>)method.Invoke(null,
                new object[] { masks, frame.FirstBinCenterHz, frame.BinSpacingHz, frame.SpectrumData.Length })!;
        var initial = Normalize(new[] { mask });
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var changed = new[] { mask with
            {
                StartHz = mask.StartHz - iteration * 0.1,
                EndHz = mask.EndHz + iteration * 0.1
            } };
            var effective = Normalize(changed);
            Check(effective.Select(item => (item.StartHz, item.EndHz))
                    .SequenceEqual(initial.Select(item => (item.StartHz, item.EndHz))),
                "sub-bin mask jitter changed the effective mask snapshot");
            Check(SsbSignalDetector.ApplyNarrowbandMask(frame, changed).SpectrumData.SequenceEqual(
                    SsbSignalDetector.ApplyNarrowbandMask(frame, effective).SpectrumData),
                "coalesced mask changed filtered spectrum data");
        }
        var shifted = Normalize(new[] { mask with
        {
            StartHz = mask.StartHz + frame.BinSpacingHz,
            EndHz = mask.EndHz + frame.BinSpacingHz
        } });
        Check(!shifted.Select(item => (item.StartHz, item.EndHz))
                .SequenceEqual(initial.Select(item => (item.StartHz, item.EndHz))),
        "a mask moving to different bins was incorrectly coalesced");
    }

    private static void TemporalMaskChanges(IReadOnlyList<SsbNarrowbandMask> masks)
    {
        foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
        foreach (var combination in new[] { SsbDetectionCombination.Or, SsbDetectionCombination.And })
        foreach (var withSpeech in new[] { false, true })
        {
            var appliedMasks = mode == SsbMode.Usb ? masks : masks.Select(mask => mask with
            {
                FrequencyHz = 2 * Center - mask.FrequencyHz,
                StartHz = 2 * Center - mask.EndHz,
                EndHz = 2 * Center - mask.StartHz
            }).ToArray();
            var temporal = new SsbTemporalOptions(SsbTemporalMode.AdditionalDetections,
                HistorySeconds: 3, MinimumIndependentConfirmations: 2, MinimumConfidence: 0.4)
                { Combination = combination };
            var options = Enabled with { Temporal = temporal };
            var analyzer = new SsbTemporalAnalyzer();
            analyzer.Configure(temporal, true, mode, options, 50, 2000);
            for (var i = 0; i <= 40; i++)
            {
                var received = Start.AddMilliseconds(i * 50);
                analyzer.Observe(Frame(i, [Center + (mode == SsbMode.Usb ? 1600 : -1600)],
                    withSpeech ? new Signal(Center, mode, Level: 22) : null), received, false);
                analyzer.ProcessReadyWindows();
            }

            var candidate = new SsbCandidateDiagnostics(Center, mode, 0.8,
                new Dictionary<string, double>
                {
                    ["SignalToNoiseDb"] = 12, ["WidthHz"] = 2600, ["OccupiedFraction"] = 0.9,
                    ["ShapeConfidence"] = 0.8, ["AsymmetryScore"] = 0.8, ["AsymmetryDb"] = 4,
                    ["BinSpacingHz"] = 100, ["EdgeContrastDb"] = 6, ["LeakagePenalty"] = 0.8
                }, [], []) { BeforeSelection = true };
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var add = typeof(SsbTemporalAnalyzer).GetMethod("AddObservations", flags)!;
            var refresh = typeof(SsbTemporalAnalyzer).GetMethod("RefreshCandidates", flags)!;
            for (var i = 0; i < 3; i++)
                add.Invoke(analyzer, new object[] { new[] { candidate }, Start.AddMilliseconds(i * 500),
                    Start.AddMilliseconds((i + 1) * 500) });
            refresh.Invoke(analyzer, new object[] { Start.AddSeconds(2) });
            var before = analyzer.GetDetections();
            Check(before.Count > 0, $"{combination}: pre-mask observations did not create a detection");
            analyzer.UpdateNarrowbandMasks(appliedMasks);
            var restored = analyzer.CaptureState();
            var groupsBefore = analyzer.GetDiagnosticsSnapshot().ActiveGroups;
            analyzer.ProcessReadyWindows();
            restored.ProcessReadyWindows();
            Check(analyzer.GetDiagnosticsSnapshot().ActiveGroups == groupsBefore,
                $"{combination}: changing mask snapshot cleared or changed existing observation groups");
            var after = analyzer.GetDetections();
            Check(after.SequenceEqual(restored.GetDetections()), "restored mask change produced different temporal results");
            Check(after.SequenceEqual(before),
                $"{combination}: changing mask snapshot altered previously analyzed observations");
            var refreshed = appliedMasks.Select(mask => mask with { LastConfirmedUtc = mask.LastConfirmedUtc.AddSeconds(1) }).ToArray();
            analyzer.UpdateNarrowbandMasks(refreshed);
            analyzer.ProcessReadyWindows();
            Check(analyzer.GetDetections().SequenceEqual(before),
                $"{combination}: refreshing mask metadata altered existing observations");

            for (var i = 41; i <= 100; i++)
            {
                var received = Start.AddMilliseconds(i * 50);
                analyzer.Observe(Frame(i, [Center + (mode == SsbMode.Usb ? 1600 : -1600)],
                    signal: null), received, false);
                analyzer.ProcessReadyWindows();
            }
            Check(analyzer.GetDetections().Count == 0,
                $"{combination}: old observations did not expire after the configured history");

            var prior = new SsbDetection(Center, mode, 0.8, 12, 2600, Start, Start.AddSeconds(1))
            {
                EstimatedFrequencyHz = Center,
                BandStartFrequencyHz = mode == SsbMode.Usb ? Center : Center - 2600,
                BandEndFrequencyHz = mode == SsbMode.Usb ? Center + 2600 : Center,
                CombinationMatch = new SsbDetectionMatch(SsbDetectionCombination.And, mode,
                    Center, Center, 0, true, Center)
            };
            if (withSpeech)
            {
                var radio = new SsbRecordingRadioState(mode == SsbMode.Usb ? "USB" : "LSB",
                    Center, true, 50, options, true, 2000);
                var frames = Enumerable.Range(0, 81).Select(i =>
                {
                    var frame = Frame(i, [Center + (mode == SsbMode.Usb ? 1600 : -1600)],
                        new Signal(Center, mode, Level: 22));
                    return new SsbRecordingFrame(Start.AddMilliseconds(i * 50), frame.TimestampUs,
                        frame.ProtocolVersion, frame.SequenceNumber, frame.StreamId, frame.Flags,
                        frame.FrequencyTrusted, false, frame.CenterFrequencyHz, frame.SampleRateHz,
                        frame.FftSize, frame.BinSpacingHz, frame.FirstBinCenterHz, frame.SpectrumData, radio);
                }).ToArray();
                var replay = SsbTemporalAnalyzer.Replay(new SsbRecording(1, "frequency", "dBFS",
                    Start, Start.AddSeconds(4), frames));
                Check(replay.Detections.Any(detection => Math.Abs(detection.FrequencyHz - Center) < 500),
                    $"{mode} {combination}: SSB containing a masked tone disappeared in replay");
            }
        }
    }

    private static void IrregularTiming()
    {
        foreach (var interval in new[] { 293, 300 })
        {
            var detector = new SsbSignalDetector();
            for (var t = 0; t <= 40; t++)
            {
                var milliseconds = t * interval + (t % 2 == 0 ? 0 : 20);
                detector.Process(Frame(t, [Center + 5000]), SsbMode.Usb, 50,
                    Start.AddMilliseconds(milliseconds), Enabled);
                if (milliseconds >= 3250)
                    Check(detector.GetNarrowbandMasks().Count == 1,
                        $"continuous tone mask dropped at {milliseconds} ms with {interval} ms cadence");
            }
        }

        var shortHistory = new SsbSignalDetector();
        for (var t = 0; t < 10; t++)
            shortHistory.Process(Frame(t, [Center + 5000]), SsbMode.Usb, 50,
                Start.AddSeconds(t * 2.720 / 9), Enabled);
        Check(shortHistory.GetNarrowbandMasks().Count == 0, "2.720 s history activated a mask");
        shortHistory.Process(Frame(10, [Center + 5000]), SsbMode.Usb, 50,
            Start.AddSeconds(3.02), Enabled);
        Check(shortHistory.GetNarrowbandMasks().Count == 1,
            "older boundary sample did not complete the required coverage");

        var sparse = RunScene(t => Frame(t, [Center + 5000]));
        sparse.Process(Frame(21, [Center + 5000]), SsbMode.Usb, 50, Start.AddSeconds(5.9), Enabled);
        var confirmed = sparse.GetNarrowbandMasks().Single().LastConfirmedUtc;
        sparse.Process(Frame(22, []), SsbMode.Usb, 50, Start.AddSeconds(6.8), Enabled);
        Check(sparse.GetNarrowbandMasks().Count == 1
            && sparse.GetNarrowbandMasks()[0].LastConfirmedUtc == confirmed,
            "short insufficient history discarded or renewed the mask");
        sparse.Process(Frame(23, []), SsbMode.Usb, 50, Start.AddSeconds(7.1), Enabled);
        Check(sparse.GetNarrowbandMasks().Count == 0, "insufficient history kept an expired mask");

        var longGap = RunScene(t => Frame(t, [Center + 5000]));
        longGap.Process(Frame(21, [Center + 5000]), SsbMode.Usb, 50, Start.AddSeconds(10), Enabled);
        Check(longGap.GetNarrowbandMasks().Count == 0, "long data gap retained a stale mask");

        var discontinuity = RunScene(t => Frame(t, [Center + 5000]));
        discontinuity.Process(Frame(21, [Center + 5000]) with { Flags = 2 },
            SsbMode.Usb, 50, Start.AddSeconds(5.3), Enabled);
        Check(discontinuity.GetNarrowbandMasks().Count == 0, "discontinuity retained a mask");
    }

    internal static void ReplaySession(string directory, SsbMode missingMode, bool recordedBaseFrames = false)
    {
        var reader = new SsbAcquisitionSessionReader(directory);
        var input = reader.ReadSpectrumFrames().Concat(reader.ReadSpectrumFrames(false)).ToArray();
        if (input.Length == 0)
            throw new InvalidOperationException("No recorded spectrum frames.");
        if (recordedBaseFrames)
        {
            var compressed = Path.Combine(directory, "analysis.jsonl.gz");
            var path = File.Exists(compressed) ? compressed : Path.Combine(directory, "analysis.jsonl");
            using var stream = File.OpenRead(path);
            using var journal = new StreamReader(path == compressed
                ? new GZipStream(stream, CompressionMode.Decompress) : stream);
            var ids = new HashSet<string>();
            while (journal.ReadLine() is { } line)
            {
                using var record = JsonDocument.Parse(line);
                if (record.RootElement.GetProperty("baseFrameId").GetString() is { } id)
                    ids.Add(id);
            }
            input = input.Where(frame => ids.Contains(frame.FrameId)).ToArray();
            if (input.Length == 0)
                throw new InvalidOperationException("No recorded base analysis frames could be resolved.");
            Console.WriteLine($"Resolved {input.Length} of {ids.Count} recorded base frame references.");
        }
        foreach (var enabled in new[] { false, true })
        {
            var detector = new SsbSignalDetector();
            var options = new SsbDetectorOptions { ContinuousNarrowbandRejection = enabled };
            var seen = new HashSet<long>();
            var elapsed = Stopwatch.StartNew();
            var analyzed = 0;
            var unmaskedAnalyses = 0;
            var detectionCount = 0;
            var maximumDetections = 0;
            foreach (var item in input)
            {
                if (item.IsTransmitting || !item.FrequencyTrusted)
                    continue;
                var mode = item.RadioMode switch
                {
                    "USB" => SsbMode.Usb,
                    "LSB" => SsbMode.Lsb,
                    null => missingMode,
                    _ => (SsbMode?)null
                };
                if (mode is null)
                    continue;
                var frame = new FtxSpectrumFrame(item.ProtocolVersion, item.Flags, item.SequenceNumber,
                    item.StreamId, item.SourceTimestampUs, item.CenterFrequencyHz, item.SampleRateHz,
                    item.FftSize, item.SpectrumData, item.FrequencyTrusted);
                if (detector.Process(frame, mode.Value, 50, item.ReceivedUtc, options))
                {
                    analyzed++;
                    var count = detector.GetSnapshot().Count;
                    detectionCount += count;
                    maximumDetections = Math.Max(maximumDetections, count);
                    if (item.ReceivedUtc - input[0].ReceivedUtc >= TimeSpan.FromSeconds(3.25)
                        && detector.GetNarrowbandMasks().Count == 0)
                        unmaskedAnalyses++;
                }
                foreach (var detection in detector.GetSnapshot())
                    seen.Add(detection.FrequencyHz);
            }
            elapsed.Stop();
            Console.WriteLine($"Rejection={enabled}; frames={input.Length}; analyses={analyzed}; "
                + $"unmaskedAfterWarmup={unmaskedAnalyses}; "
                + $"meanDetections={(analyzed == 0 ? 0 : detectionCount / (double)analyzed):F2}; "
                + $"maxDetections={maximumDetections}; "
                + $"seconds={elapsed.Elapsed.TotalSeconds:F2}; detections={string.Join(",", seen.OrderBy(x => x))}; "
                + $"masks={string.Join(", ", detector.GetNarrowbandMasks().Select(m => $"{m.FrequencyHz:F0}Hz/{m.WidthHz:F0}Hz/{m.Presence:P0}"))}");
        }
    }

    internal static void ReplayStationarySession(string directory, SsbMode mode)
    {
        var annotations = File.ReadLines(Path.Combine(directory, "annotations.jsonl"))
            .Select(line => JsonDocument.Parse(line)).ToArray();
        try
        {
            var targets = annotations.Select(document => document.RootElement)
                .Where(record => record.GetProperty("analysisId").ValueKind == JsonValueKind.String
                    && record.GetProperty("frequencyHz").ValueKind == JsonValueKind.Number)
                .GroupBy(record => record.GetProperty("analysisId").GetString()!)
                .ToDictionary(group => group.Key, group => group.Select(record =>
                    (Kind: record.GetProperty("kind").GetString(),
                     Frequency: record.GetProperty("frequencyHz").GetInt64())).ToArray());
            var compressed = Path.Combine(directory, "analysis.jsonl.gz");
            var path = File.Exists(compressed) ? compressed : Path.Combine(directory, "analysis.jsonl");
            using var stream = File.OpenRead(path);
            using var journal = new StreamReader(path == compressed
                ? new GZipStream(stream, CompressionMode.Decompress) : stream);
            var analyses = new Dictionary<string, string>();
            while (journal.ReadLine() is { } line)
            {
                using var record = JsonDocument.Parse(line);
                var root = record.RootElement;
                if (root.GetProperty("baseFrameId").GetString() is { } id)
                    analyses[id] = root.GetProperty("analysisId").GetString()!;
            }
            var reader = new SsbAcquisitionSessionReader(directory);
            var frames = reader.ReadSpectrumFrames().Where(frame => analyses.ContainsKey(frame.FrameId)).ToArray();
            if (frames.Length == 0)
                throw new InvalidOperationException("No recorded base analysis frames could be resolved.");
            Console.WriteLine($"Resolved {frames.Length} of {analyses.Count} recorded base frames and "
                + $"{targets.Sum(target => target.Value.Length)} of {annotations.Length} annotations; "
                + "replay uses approximate settings and empty history.");
            foreach (var enabled in new[] { false, true })
            {
                var detector = new SsbSignalDetector();
                var options = new SsbDetectorOptions(FrequencyRasterHz: 500,
                    ExperimentalSensitivityEnabled: true, LevelExponent: 0.4)
                {
                    ContinuousNarrowbandRejection = true,
                    StationaryEmissionRejection = enabled
                };
                foreach (var item in frames)
                {
                    if (item.IsTransmitting || !item.FrequencyTrusted)
                        continue;
                    var frame = new FtxSpectrumFrame(item.ProtocolVersion, item.Flags, item.SequenceNumber,
                        item.StreamId, item.SourceTimestampUs, item.CenterFrequencyHz, item.SampleRateHz,
                        item.FftSize, item.SpectrumData, item.FrequencyTrusted);
                    detector.Process(frame, mode, 100, item.ReceivedUtc, options);
                    if (!targets.TryGetValue(analyses[item.FrameId], out var markers))
                        continue;
                    foreach (var marker in markers)
                    {
                        var nearby = detector.GetSnapshot().Where(d =>
                            Math.Abs(d.FrequencyHz - marker.Frequency) <= 1000)
                            .Select(d => d.FrequencyHz);
                        Console.WriteLine($"stationary={enabled} {marker.Kind} {marker.Frequency}: {string.Join(",", nearby)}");
                    }
                }
            }
        }
        finally
        {
            foreach (var document in annotations)
                document.Dispose();
        }
    }

    private static SsbSignalDetector RunScene(Func<int, FtxSpectrumFrame> frames)
    {
        var detector = new SsbSignalDetector();
        for (var t = 0; t <= 20; t++)
            detector.Process(frames(t), SsbMode.Usb, 50, Start.AddMilliseconds(t * 250), Enabled);
        return detector;
    }

    private static bool Near(SsbSignalDetector detector, long frequency) =>
        detector.GetSnapshot().Any(detection => Math.Abs(detection.FrequencyHz - frequency) <= 500);

    private static FtxSpectrumFrame Frame(int tick, long[] tones, Signal? signal = null,
        long center = Center, ushort fft = 2048, int toneRadius = 30)
    {
        var frame = SsbTestFixtures.MakeFrame(tick, (ulong)center, 48_000, fft, fft, 1,
            signal.HasValue ? [signal.Value] : []);
        foreach (var tone in tones)
            for (var bin = 0; bin < frame.SpectrumData.Length; bin++)
                if (Math.Abs(frame.FirstBinCenterHz + bin * frame.BinSpacingHz - tone) <= toneRadius)
                    frame.SpectrumData[bin] = (byte)Math.Min(255, frame.SpectrumData[bin] + 70);
        return frame;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
