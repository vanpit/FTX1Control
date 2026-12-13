using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json;
using FTX1Control.Services;

internal static class NarrowbandChecks
{
    private static readonly DateTime Start = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly SsbDetectorOptions Enabled = new() { ContinuousNarrowbandRejection = true };
    private const long Center = 14_200_000;

    internal static void Run()
    {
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
    }

    internal static void ReplaySession(string directory, SsbMode missingMode)
    {
        var reader = new SsbAcquisitionSessionReader(directory);
        var input = reader.ReadSpectrumFrames().Concat(reader.ReadSpectrumFrames(false)).ToArray();
        if (input.Length == 0)
            throw new InvalidOperationException("No recorded spectrum frames.");
        foreach (var enabled in new[] { false, true })
        {
            var detector = new SsbSignalDetector();
            var options = new SsbDetectorOptions { ContinuousNarrowbandRejection = enabled };
            var seen = new HashSet<long>();
            var elapsed = Stopwatch.StartNew();
            var analyzed = 0;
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
                    analyzed++;
                foreach (var detection in detector.GetSnapshot())
                    seen.Add(detection.FrequencyHz);
            }
            elapsed.Stop();
            Console.WriteLine($"Rejection={enabled}; frames={input.Length}; analyses={analyzed}; "
                + $"seconds={elapsed.Elapsed.TotalSeconds:F2}; detections={string.Join(",", seen.OrderBy(x => x))}; "
                + $"masks={string.Join(", ", detector.GetNarrowbandMasks().Select(m => $"{m.FrequencyHz:F0}Hz/{m.WidthHz:F0}Hz/{m.Presence:P0}"))}");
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
