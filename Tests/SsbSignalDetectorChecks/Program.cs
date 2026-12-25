using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Services;

if (args.Length == 1 && args[0] == "--hce-v2")
{
    HarmonicAnalysisChecks.RunV2();
    return 0;
}

if (args.Length >= 1 && args[0] == "--hce-audio")
{
    LiveAudioChecks.Run(args.Length > 1 ? args[1] : null);
    return 0;
}

if (args.Length == 2 && args[0] == "--hce-pcm")
{
    HarmonicPcmReplay.Run(args[1]);
    return 0;
}

if (args.Length == 6 && args[0] == "--hce-iq-live")
{
    HarmonicIqReplay.Run(args[1], Enum.Parse<SsbMode>(args[2], ignoreCase: true),
        ulong.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture),
        uint.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture), null,
        int.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture));
    return 0;
}
if (args.Length is 5 or 6 && args[0] == "--hce-iq")
{
    HarmonicIqReplay.Run(args[1], Enum.Parse<SsbMode>(args[2], ignoreCase: true),
        ulong.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture),
        uint.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture),
        args.Length == 6 ? double.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture) : null);
    return 0;
}
if (args.Length is 6 or 7 && args[0] == "--hce-modulate")
{
    HarmonicIqReplay.ModulateSpeech(args[1], args[2], Enum.Parse<SsbMode>(args[3], ignoreCase: true),
        uint.Parse(args[4], System.Globalization.CultureInfo.InvariantCulture),
        double.Parse(args[5], System.Globalization.CultureInfo.InvariantCulture), args.Length == 7 ? args[6] : null);
    return 0;
}

if (args.Length > 2 && args[0] == "--hce-worker-wav")
{
    foreach (var path in args.Skip(2))
        HarmonicAnalysisChecks.ReplayWorkerSpeech(path, args[1]);
    return 0;
}

if (args.Length > 1 && args[0] == "--hce-wav")
{
    HarmonicAnalysisChecks.ReplaySpeech(args[1..]);
    return 0;
}

if (args.Length == 1 && args[0] is "--hce-only" or "--hce-benchmark" or "--hce-soak")
{
    if (args[0] == "--hce-only")
    {
        LiveAudioChecks.Run(null);
        HarmonicAnalysisChecks.Run();
    }
    else if (args[0] == "--hce-soak")
        HarmonicAnalysisChecks.Soak();
    else
        HarmonicAnalysisChecks.Benchmark();
    return 0;
}

if (args.Length == 1 && args[0] == "--mask-matching-only")
{
    MaskMatchingChecks.Run();
    MaskMatchingChecks.Benchmark();
    return 0;
}

if (args.Length > 0 && args[0] == "--stationary-replay")
{
    if (args.Length != 3 || args[2] is not ("USB" or "LSB"))
        return 2;
    NarrowbandChecks.ReplayStationarySession(args[1], args[2] == "USB" ? SsbMode.Usb : SsbMode.Lsb);
    return 0;
}

if (args.Length > 0 && args[0] == "--narrowband-replay")
{
    if (args.Length is not (3 or 4) || args[2] is not ("USB" or "LSB")
        || (args.Length == 4 && args[3] != "--recorded-base-frames"))
        return 2;
    NarrowbandChecks.ReplaySession(args[1], args[2] == "USB" ? SsbMode.Usb : SsbMode.Lsb,
        args.Length == 4);
    return 0;
}

if (args.Length > 0 && args[0] == "--replay-snapshot")
{
    if (args.Length != 2)
        return 2;
    var snapshot = JsonSerializer.Deserialize<SsbDiagnosticSnapshot>(File.ReadAllText(args[1]), SsbDiagnosticExport.JsonOptions)
        ?? throw new InvalidDataException("Empty diagnostic snapshot.");
    VerifyDiagnosticReplay(snapshot);
    Console.WriteLine($"PASS diagnostic snapshot replay at {snapshot.AnalysisUtc:O}");
    return 0;
}

if (args.Length > 0 && args[0] == "--replay")
{
    if (args.Length != 2)
    {
        Console.Error.WriteLine("Usage: --replay <recording.json>");
        return 2;
    }
    try
    {
        var recording = JsonSerializer.Deserialize<SsbRecording>(File.ReadAllText(args[1]))
            ?? throw new InvalidDataException("Empty recording.");
        if (recording.FormatVersion != 1)
            throw new InvalidDataException("Unsupported recording version.");
        var replay = Replay(recording);
        Console.WriteLine($"Replayed {recording.Frames.Count} frames; detected RF carriers: {string.Join(", ", replay)} Hz");
        return 0;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
        or JsonException or InvalidDataException or ArgumentException)
    {
        Console.Error.WriteLine($"Replay failed: {exception.Message}");
        return 1;
    }
}

if (args.Length > 0 && args[0] == "--temporal-replay")
{
    if (args.Length != 3)
    {
        Console.Error.WriteLine("Usage: --temporal-replay <recording.json> <temporal-options.json>");
        return 2;
    }
    try
    {
        var recording = JsonSerializer.Deserialize<SsbRecording>(File.ReadAllText(args[1]), SsbDiagnosticExport.JsonOptions)
            ?? throw new InvalidDataException("Empty recording.");
        var options = JsonSerializer.Deserialize<SsbTemporalOptions>(File.ReadAllText(args[2]), SsbDiagnosticExport.JsonOptions)
            ?? throw new InvalidDataException("Empty temporal options.");
        if (recording.FormatVersion != 1 || !SsbSignalDetector.IsValidTemporalOptions(options))
            throw new InvalidDataException("Unsupported recording or invalid temporal options.");
        var replay = SsbTemporalAnalyzer.Replay(recording, options);
        Console.WriteLine(JsonSerializer.Serialize(replay.TemporalDiagnostics, SsbDiagnosticExport.JsonOptions));
        return 0;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
        or JsonException or InvalidDataException or ArgumentException)
    {
        Console.Error.WriteLine($"Temporal replay failed: {exception.Message}");
        return 1;
    }
}

if (args.Length > 0 && args[0] == "--acquisition-session-replay")
{
    if (args.Length is not (3 or 4 or 5) || args[2] is not ("USB" or "LSB")
        || (args.Length >= 4 && !int.TryParse(args[3], out _)))
    {
        Console.Error.WriteLine("Usage: --acquisition-session-replay <session-directory> <USB|LSB> [sensitivity] [verification-path]");
        return 2;
    }

    try
    {
        var sensitivity = args.Length >= 4 ? int.Parse(args[3]) : 100;
        SsbAcquisitionSessionReplay.Run(args[1],
            args[2] == "USB" ? SsbMode.Usb : SsbMode.Lsb, sensitivity,
            args.Length == 5 ? args[4] : null);
        return 0;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
        or JsonException or InvalidDataException or ArgumentException)
    {
        Console.Error.WriteLine($"Acquisition replay failed: {exception.Message}");
        return 1;
    }
}

if (args.Length > 0 && (args.Length != 1 || args[0] is not
    ("--stabilization-only" or "--edge-only" or "--leakage-only" or "--symmetry-only" or "--diagnostics-only"
        or "--temporal-only" or "--temporal-corrections-only" or "--temporal-resolution-only"
        or "--temporal-worker-benchmark" or "--temporal-scenarios-only" or "--thresholds-only"
        or "--temporal-ring-recovery" or "--presets-only" or "--worker-concurrency-only"
        or "--worker-mask-concurrency-only" or "--acquisition-integration-only"
        or "--narrowband-only" or "--stationary-only" or "--worker-startup-delay-only"
        or "--confidence-only" or "--combination-only" or "--energy-adaptation-only"
        or "--temporal-validation-only" or "--iaru-filters-only" or "--performance-only"
        or "--directional-modes-only" or "--directional-perf-only")))
{
    Console.Error.WriteLine("Usage: --replay <recording.json>");
    return 2;
}

static SsbDetectorOptions EdgeOptions(double offset = 300, SsbDiagnosticView view = SsbDiagnosticView.MatchScore) =>
    new(CarrierOffsetHz: offset, DiagnosticView: view);

static void NoisePercentileSelection()
{
    var random = new Random(8217);
    foreach (var length in new[] { 1, 2, 23, 24, 25, 130, 1024 })
    {
        var source = Enumerable.Range(0, length).Select(_ => random.Next(-160, 1) / 2d).ToArray();
        foreach (var input in new[]
        {
            source, source.Order().ToArray(), source.OrderDescending().ToArray(),
            Enumerable.Repeat(-105d, length).ToArray(),
            source.Select((value, index) => index % 7 == 0 ? double.NaN
                : index % 11 == 0 ? double.PositiveInfinity : value).ToArray()
        })
        {
            var sorted = input.ToArray();
            Array.Sort(sorted);
            var actual = SsbSignalDetector.SelectNoisePercentile(input.ToArray());
            Require(actual.Equals(sorted[(length - 1) / 4]),
                $"noise percentile selection differed from sorting for length {length}");
        }
    }
}

static void IaruRegion1SsbRangeFilter()
{
    Require(IaruRegion1BandPlan.IsSsbEmissionFrequency(7_100_000),
        "40 m SSB range was not accepted.");
    Require(IaruRegion1BandPlan.IsSsbEmissionFrequency(14_200_000),
        "20 m SSB range was not accepted.");
    Require(IaruRegion1BandPlan.IsSsbEmissionFrequency(28_500_000),
        "10 m SSB range was not accepted.");
    Require(!IaruRegion1BandPlan.IsSsbEmissionFrequency(7_050_000),
        "40 m narrow/DIGI range was accepted as SSB.");
    Require(!IaruRegion1BandPlan.IsSsbEmissionFrequency(10_140_000),
        "30 m non-SSB range was accepted.");
    Require(!IaruRegion1BandPlan.IsSsbEmissionFrequency(50_000_000),
        "Unlisted 6 m frequency was accepted.");
}

static void LiveIaruRangeFiltering()
{
    using var worker = new SsbDetectionWorker();
    var type = typeof(SsbDetectionWorker);
    const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    var gate = type.GetField("_gate", privateInstance)!.GetValue(worker)!;
    var running = type.GetField("_running", privateInstance)!;
    var options = new SsbDetectorOptions();
    worker.ConfigureDetector(options, false);
    worker.Configure(true, SsbMode.Lsb, 50, false, 5000);
    var signals = new[] { new Signal(3_598_000, SsbMode.Lsb), new Signal(3_623_000, SsbMode.Lsb) };
    void SubmitFrames(int start, int count)
    {
        for (var tick = start; tick < start + count; tick++)
        {
            worker.Submit(MakeFrame(tick, 3_610_500, 48_000, 512, 512, 1, signals));
            Require(SpinWait.SpinUntil(() =>
            {
                lock (gate) return !(bool)running.GetValue(worker)!;
            }, TimeSpan.FromSeconds(5)), "Range-filter worker did not finish processing.");
            Thread.Sleep(125);
        }
    }

    SubmitFrames(0, 24);
    Require(worker.GetSnapshot().Any(d => Math.Abs(d.FrequencyHz - 3_598_000) < 500)
        && worker.GetSnapshot().Any(d => Math.Abs(d.FrequencyHz - 3_623_000) < 500),
        $"Unrestricted worker did not detect both test signals: {string.Join(", ", worker.GetSnapshot().Select(d => d.FrequencyHz))}; faulted={type.GetField("_faulted", privateInstance)!.GetValue(worker)}, analyses={type.GetField("_baseAnalyses", privateInstance)!.GetValue(worker)}.");
    worker.ConfigureDetector(options with { LimitToIaruRegion1SsbRanges = true }, false);
    Require(worker.GetSnapshot().All(d => d.FrequencyHz >= 3_620_000),
        "Enabling the limit left out-of-range detections visible.");
    SubmitFrames(24, 5);
    Require(worker.GetSnapshot().Any(d => Math.Abs(d.FrequencyHz - 3_623_000) < 500)
        && worker.GetSnapshot().All(d => d.FrequencyHz >= 3_620_000),
        "Fresh worker results ignored the enabled range limit.");
    worker.ConfigureDetector(options, false);
    SubmitFrames(29, 5);
    Require(worker.GetSnapshot().Any(d => Math.Abs(d.FrequencyHz - 3_598_000) < 500),
        "Disabling the limit did not restore unrestricted detections.");
}

static void StationaryEmissionRejection()
{
    IaruStationaryEmissionRejection();
    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var signal = new Signal(14_200_000, mode, Level: 22);
        var enabled = new SsbDetectorOptions(HistorySeconds: 0.5) { StationaryEmissionRejection = true };
        var disabled = enabled with { StationaryEmissionRejection = false };
        var detector = new SsbSignalDetector();
        Feed(detector, mode, 0, 13, t => Frame(t, signal), options: enabled);
        Require(detector.GetSnapshot().Count > 0, $"{mode}: insufficient history rejected a signal");
        Feed(detector, mode, 14, 28, t => Frame(t, signal), options: enabled, diagnostics: true);
        Require(detector.GetSnapshot().Count == 0, $"{mode}: continuous emission was retained");
        var snapshot = detector.GetProfile()?.Snapshot;
        Require(snapshot is not null && snapshot.Candidates.Any(candidate => candidate.Reason == "StationaryEmission"),
            $"{mode}: stationary rejection was not recorded in diagnostics");
        VerifyDiagnosticReplay(snapshot!);
        Feed(detector, mode, 29, 36, t => Frame(t, signal with { Level = t % 4 < 2 ? 14 : 25 }),
            options: enabled);
        Require(detector.GetSnapshot().Count > 0, $"{mode}: varying emission did not recover");

        var reference = new SsbSignalDetector();
        Feed(reference, mode, 0, 28, t => Frame(t, signal), options: disabled);
        Require(reference.GetSnapshot().Count > 0, $"{mode}: disabled rejection altered detection");

        var speech = new SsbSignalDetector();
        Feed(speech, mode, 0, 28, t => Frame(t, signal with { Level = t % 4 < 2 ? 14 : 25 }),
            options: enabled);
        Require(speech.GetSnapshot().Count > 0, $"{mode}: varying speech-like emission was rejected");

        var gap = new SsbSignalDetector();
        gap.Process(Frame(0, signal), mode, 50, Epoch(), enabled);
        for (var t = 1; t <= 14; t++)
            gap.Process(Frame(t, signal), mode, 50, Epoch().AddMilliseconds(1000 + t * 250), enabled);
        Require(gap.GetSnapshot().Count > 0, $"{mode}: sparse history rejected a signal");
    }
}

static void IaruStationaryEmissionRejection()
{
    var detector = new SsbSignalDetector();
    var options = new SsbDetectorOptions(HistorySeconds: 0.5)
    { StationaryEmissionRejection = true, StationaryEmissionMinimumDurationSeconds = 2 };
    for (var t = 0; t <= 24; t++)
    {
        var frame = MakeFrame(t, 7_060_000, 48_000, 512, 512, 1);
        Array.Fill(frame.SpectrumData, (byte)80);
        detector.Process(frame, SsbMode.Usb, 50, Epoch().AddMilliseconds(t * 250), options);
    }
    foreach (var algorithm in Enum.GetValues<SsbStationaryEmissionAlgorithm>())
    {
        var unrestricted = detector.CreateStationaryEmissionFilter(options with
        { StationaryEmissionAlgorithm = algorithm })!;
        var limited = detector.CreateStationaryEmissionFilter(options with
        { StationaryEmissionAlgorithm = algorithm, LimitToIaruRegion1SsbRanges = true })!;
        Require(unrestricted(7_040_000, 7_042_000) && !limited(7_040_000, 7_042_000),
            $"{algorithm}: IARU limit did not skip out-of-range stationary analysis");
        Require(limited(7_059_000, 7_061_000),
            $"{algorithm}: exactly 50% SSB overlap was not analyzed");
        Require(!limited(7_058_999, 7_061_000),
            $"{algorithm}: less than 50% SSB overlap was analyzed");
        Require(limited(7_070_000, 7_072_000),
            $"{algorithm}: in-range stationary emission was not analyzed");
        Require(unrestricted(7_040_000, 7_042_000),
            $"{algorithm}: disabling IARU limit did not restore stationary analysis");
    }

    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    foreach (var carrier in new[] { 7_042_000L, 7_070_000L })
    {
        var limited = options with { LimitToIaruRegion1SsbRanges = true };
        var signal = new Signal(carrier, mode, Level: 22);
        var analyzed = new SsbSignalDetector();
        for (var t = 0; t <= 28; t++)
            analyzed.Process(MakeFrame(t, 7_060_000, 48_000, 512, 512, 1, signal),
                mode, 50, Epoch().AddMilliseconds(t * 250), limited, true);
        var stationary = analyzed.GetProfile()!.Snapshot!.Candidates
            .Any(candidate => candidate.Reason == "StationaryEmission"
                && Math.Abs(candidate.EdgeHz - carrier) < 500);
        Require(stationary == (carrier == 7_070_000),
            $"{mode} {carrier}: base stationary analysis ignored the IARU limit");
    }
}

static void TemporalStationaryEmissionRejection()
{
    var start = Epoch();
    var alignedDetector = new SsbSignalDetector();
    var alignedOptions = new SsbDetectorOptions(HistorySeconds: 0.5)
    { StationaryEmissionRejection = true, StationaryEmissionMinimumDurationSeconds = 2 };
    for (var i = 0; i <= 30; i++)
    {
        var center = i % 20 < 10 ? 14_200_000UL : 14_200_375UL;
        alignedDetector.Process(MakeFrame(i, center, 48_000, 512, 512, 1,
            new Signal(14_200_000, SsbMode.Usb, Level: 25)),
            SsbMode.Usb, 50, start.AddMilliseconds(i * 100), alignedOptions);
    }
    var alignedFilter = alignedDetector.CreateStationaryEmissionFilter(alignedOptions);
    Require(alignedFilter is not null && alignedFilter(14_200_300, 14_202_800),
        "stationary filter did not use frequency-aligned base history after center changes");
    Require(!alignedFilter!(14_175_000, 14_177_000),
        "stationary filter rejected a band without full historical coverage");

    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    foreach (var combination in new[] { SsbDetectionCombination.Or, SsbDetectionCombination.And })
    foreach (var algorithm in Enum.GetValues<SsbStationaryEmissionAlgorithm>())
    {
        var temporal = new SsbTemporalOptions(SsbTemporalMode.AdditionalDetections,
            MinimumIndependentConfirmations: 2, MinimumConfidence: 0.4)
        { Combination = combination };
        var options = new SsbDetectorOptions(HistorySeconds: 0.5, HoldSeconds: 15)
        {
            Temporal = temporal,
            StationaryEmissionRejection = true,
            StationaryEmissionAlgorithm = algorithm,
            StationaryEmissionMinimumDurationSeconds = 2
        };
        var radio = new SsbRecordingRadioState(mode == SsbMode.Usb ? "USB" : "LSB",
            14_200_000, true, 50, options, true, 2000);
        SsbRecording Recording(int lastTick, bool varying)
        {
            var frames = Enumerable.Range(0, lastTick + 1).Select(i =>
            {
                var signal = new Signal(14_200_000, mode,
                    Level: varying ? 20 + 7 * Math.Sin(i * Math.PI / 10) : 25);
                var frame = Frame(i, signal);
                return new SsbRecordingFrame(start.AddMilliseconds(i * 50), frame.TimestampUs,
                    frame.ProtocolVersion, frame.SequenceNumber, frame.StreamId, frame.Flags,
                    frame.FrequencyTrusted, false, frame.CenterFrequencyHz, frame.SampleRateHz,
                    frame.FftSize, frame.BinSpacingHz, frame.FirstBinCenterHz, frame.SpectrumData, radio);
            }).ToArray();
            return new SsbRecording(1, "frequency", "dBFS", start,
                start.AddMilliseconds(lastTick * 50), frames);
        }

        var insufficient = SsbTemporalAnalyzer.Replay(Recording(35, false));
        Require(insufficient.Detections.Count > 0,
            $"{mode} {combination} {algorithm}: insufficient history rejected detection");
        var stationary = SsbTemporalAnalyzer.Replay(Recording(70, false));
        Require(stationary.Detections.Count == 0,
            $"{mode} {combination} {algorithm}: stationary detection or held track survived");
        Require(stationary.TemporalDiagnostics.ObservationRejections.ContainsKey("StationaryEmission"),
            $"{mode} {combination} {algorithm}: temporal stationary rejection missing from diagnostics");
        var varying = SsbTemporalAnalyzer.Replay(Recording(70, true));
        Require(varying.Detections.Count > 0,
            $"{mode} {combination} {algorithm}: varying SSB was rejected");
        if (algorithm == SsbStationaryEmissionAlgorithm.MinimumMaximum)
        {
            CheckWorker(Recording(70, false), false);
            CheckWorker(Recording(70, true), true);
        }

        void CheckWorker(SsbRecording recording, bool varyingSignal)
        {
            using var worker = new SsbDetectionWorker();
            var type = typeof(SsbDetectionWorker);
            const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var gate = type.GetField("_gate", flags)!.GetValue(worker)!;
            var running = type.GetField("_running", flags)!;
            var temporalRunning = type.GetField("_temporalRunning", flags)!;
            var publishing = type.GetField("_publishing", flags)!;
            var snapshot = type.GetField("_snapshot", flags)!;
            worker.ConfigureDetector(options, true);
            worker.Configure(true, mode, 50, false, 2000);
            Require(SpinWait.SpinUntil(() =>
            {
                lock (gate) return !(bool)running.GetValue(worker)! && !(bool)temporalRunning.GetValue(worker)!;
            }, TimeSpan.FromSeconds(5)), "worker did not finish configuration");
            for (var i = 0; i < recording.Frames.Count; i++)
            {
                var item = recording.Frames[i];
                var frame = new FtxSpectrumFrame(item.ProtocolVersion, item.Flags, item.SequenceNumber,
                    item.StreamId, item.SourceTimestampUs, item.CenterFrequencyHz, item.SampleRateHz,
                    item.FftSize, item.SpectrumData, item.FrequencyTrusted);
                var identity = new SsbFrameIdentity(i.ToString(), i, 0, (ulong)i, 0);
                worker.SubmitIdentified(frame, identity, item.ReceivedUtc, forceTemporalSample: true);
                Require(SpinWait.SpinUntil(() =>
                {
                    lock (gate) return !(bool)running.GetValue(worker)!
                        && !(bool)temporalRunning.GetValue(worker)!
                        && !(bool)publishing.GetValue(worker)!;
                }, TimeSpan.FromSeconds(5)), "worker did not finish the simulated frame");
                if (!varyingSignal && i == 35)
                    Require(((IReadOnlyList<SsbDetection>)snapshot.GetValue(worker)!).Count > 0,
                        $"{mode} {combination}: worker lost detection before enough history");
            }
            var actual = (IReadOnlyList<SsbDetection>)snapshot.GetValue(worker)!;
            Require((actual.Count > 0) == varyingSignal,
                $"{mode} {combination}: worker {(varyingSignal ? "lost varying SSB" : "retained stationary SSB")}");
        }
    }
}

static void SsbPresetCatalogChecks()
{
    var sensitivity = FTX1Control.Services.SsbPresetCatalog.Sensitivity;
    Require(sensitivity.Count == 4, "sensitivity preset count changed");
    Require(sensitivity[0].DetectionSensitivity == 25
        && sensitivity[0].MinimumEdgeProminenceDb == 4
        && sensitivity[0].RequiredAsymmetryDb == 3
        && sensitivity[0].LeakageTolerancePercent == 45
        && !sensitivity[0].ExperimentalSensitivityEnabled
        && sensitivity[0].LevelExponent == 1
        && sensitivity[0].MinimumMatchScore == 0.18,
        "selective sensitivity preset values changed");
    Require(sensitivity[1].DetectionSensitivity == 50
        && sensitivity[1].MinimumEdgeProminenceDb == 3
        && sensitivity[1].RequiredAsymmetryDb == 2
        && sensitivity[1].LeakageTolerancePercent == 60
        && !sensitivity[1].ExperimentalSensitivityEnabled
        && sensitivity[1].LevelExponent == 1
        && sensitivity[1].MinimumMatchScore == 0.18,
        "balanced sensitivity preset differs from project defaults");
    Require(sensitivity[2].DetectionSensitivity == 80
        && sensitivity[2].MinimumEdgeProminenceDb == 2.5
        && sensitivity[2].RequiredAsymmetryDb == 1.5
        && sensitivity[2].LeakageTolerancePercent == 70
        && sensitivity[2].MinimumMatchScore == 0.18,
        "high-sensitivity preset values changed");
    Require(sensitivity[3].DetectionSensitivity == 100
        && sensitivity[3].MinimumEdgeProminenceDb == 2
        && sensitivity[3].RequiredAsymmetryDb == 1.5
        && sensitivity[3].LeakageTolerancePercent == 75
        && sensitivity[3].ExperimentalSensitivityEnabled
        && sensitivity[3].LevelExponent == 0.75
        && sensitivity[3].MinimumMatchScore == 0.15,
        "weak-DX preset values changed");

    for (var i = 0; i < sensitivity.Count; i++)
    {
        var preset = sensitivity[i];
        Require(FTX1Control.Services.SsbPresetCatalog.RecognizeSensitivity(
            preset.DetectionSensitivity,
            preset.MinimumEdgeProminenceDb,
            preset.RequiredAsymmetryDb,
            preset.LeakageTolerancePercent,
            preset.ExperimentalSensitivityEnabled,
            preset.LevelExponent,
            preset.MinimumMatchScore) == i,
            $"sensitivity preset {i} was not recognized");
    }
    Require(FTX1Control.Services.SsbPresetCatalog.RecognizeSensitivity(51, 3, 2, 60, false, 1, 0.18) == 4,
        "custom sensitivity values were not recognized");

    var temporal = FTX1Control.Services.SsbPresetCatalog.Temporal;
    Require(temporal.Count == 4, "temporal preset count changed");
    Require(temporal[0].HistorySeconds == 6 && temporal[0].WindowMilliseconds == 750
        && temporal[0].OverlapPercent == 50 && temporal[0].SampleRateHz == 20
        && temporal[0].Aggregation == SsbAggregationMethod.Percentile75
        && temporal[0].ResolutionIndex == 2
        && temporal[0].FrequencyToleranceHz == 150
        && temporal[0].MinimumIndependentConfirmations == 4
        && temporal[0].MinimumConfidence == 0.80,
        "selective temporal preset values changed");
    Require(temporal[1].HistorySeconds == 5 && temporal[1].WindowMilliseconds == 500
        && temporal[1].OverlapPercent == 50 && temporal[1].SampleRateHz == 20
        && temporal[1].Aggregation == SsbAggregationMethod.Percentile75
        && temporal[1].ResolutionIndex == 2
        && temporal[1].FrequencyToleranceHz == 200
        && temporal[1].MinimumIndependentConfirmations == 3
        && temporal[1].MinimumConfidence == 0.65,
        "balanced temporal preset differs from project defaults");
    Require(temporal[2].HistorySeconds == 8 && temporal[2].MinimumIndependentConfirmations == 3
        && temporal[2].MinimumConfidence == 0.55,
        "weak/ intermittent temporal preset values changed");
    Require(temporal[3].HistorySeconds == 8 && temporal[3].MinimumIndependentConfirmations == 2
        && temporal[3].MinimumConfidence == 0.45,
        "experimental temporal preset values changed");

    for (var i = 0; i < temporal.Count; i++)
    {
        var preset = temporal[i];
        Require(FTX1Control.Services.SsbPresetCatalog.RecognizeTemporal(
            preset.HistorySeconds,
            preset.WindowMilliseconds,
            preset.OverlapPercent,
            preset.SampleRateHz,
            (int)preset.Aggregation,
            preset.ResolutionIndex,
            preset.FrequencyToleranceHz,
            preset.MinimumIndependentConfirmations,
            preset.MinimumConfidence) == i,
            $"temporal preset {i} was not recognized");
    }
    Require(FTX1Control.Services.SsbPresetCatalog.RecognizeTemporal(7, 500, 50, 20,
        (int)SsbAggregationMethod.Percentile75, 2,
        200, 3, 0.65) == 4,
        "custom temporal values were not recognized");
}

static void ThresholdRegulation()
{
    var floors = new[] { 0.05, 0.10, 0.12, 0.17, 0.18, 0.19, 0.22 };
    foreach (var floor in floors)
    {
        var options = EdgeOptions() with { ExperimentalSensitivityEnabled = true, MinimumMatchScore = floor };
        var disabled = options with { ExperimentalSensitivityEnabled = false, LevelExponent = 0.25 };
        double previous = double.PositiveInfinity;
        for (int sensitivity = 0; sensitivity <= 100; sensitivity++)
        {
            double baseline = Math.Max(0.18, 0.22 - sensitivity * 0.001);
            double basic = SsbSignalDetector.EffectiveMatchScoreThreshold(options, sensitivity, false);
            double contextual = SsbSignalDetector.EffectiveMatchScoreThreshold(options, sensitivity, true);
            Require(SsbSignalDetector.EffectiveMatchScoreThreshold(disabled, sensitivity, false) == baseline
                && SsbSignalDetector.EffectiveMatchScoreThreshold(disabled, sensitivity, true) == 0.22,
                "disabled sensitivity changed a legacy threshold");
            Require(basic <= previous + 1e-12 && Math.Abs(contextual - (0.22 + basic - baseline)) < 1e-12,
                $"threshold is nonmonotonic or context delta is wrong for {floor}/{sensitivity}");
            Require(floor != 0.18 || (basic == baseline && contextual == 0.22),
                "default experimental threshold differs from legacy");
            if (sensitivity <= 40 && floor < 0.18)
                Require(basic == baseline, "threshold below 40 differs from baseline");
            previous = basic;
        }
        Require(Math.Abs(SsbSignalDetector.EffectiveMatchScoreThreshold(options, 100, false) - floor) < 1e-12,
            "maximum sensitivity did not reach the configured floor");
        Require(SsbSignalDetector.EffectiveMatchScoreThreshold(options, -10, false)
                == SsbSignalDetector.EffectiveMatchScoreThreshold(options, 0, false)
            && SsbSignalDetector.EffectiveMatchScoreThreshold(options, 110, false)
                == SsbSignalDetector.EffectiveMatchScoreThreshold(options, 100, false),
            "sensitivity was not clamped");
        Require(Math.Abs(SsbSignalDetector.EffectiveMatchScoreThreshold(options, 41, false)
            - SsbSignalDetector.EffectiveMatchScoreThreshold(options, 40, false)) <= 0.13 / 60 + 1e-12,
            "threshold is discontinuous at sensitivity 40");
    }
    for (int sensitivity = 0; sensitivity <= 100; sensitivity++)
        for (int i = 1; i < floors.Length; i++)
        {
            var lower = EdgeOptions() with { ExperimentalSensitivityEnabled = true, MinimumMatchScore = floors[i - 1] };
            var higher = lower with { MinimumMatchScore = floors[i] };
            foreach (var contextual in new[] { false, true })
                Require(SsbSignalDetector.EffectiveMatchScoreThreshold(lower, sensitivity, contextual)
                    <= SsbSignalDetector.EffectiveMatchScoreThreshold(higher, sensitivity, contextual) + 1e-12,
                    "threshold is nonmonotonic with configured floor");
        }

    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var options = EdgeOptions() with
        {
            AdjacentEmissionDetectionEnabled = true, ExperimentalSensitivityEnabled = true,
            MinimumMatchScore = 0.05
        };
        var detector = new SsbSignalDetector();
        Signal[] neighbors =
        [
            new(14_200_000, mode, Level: 28, BandwidthHz: 3000),
            new(14_200_000 + (mode == SsbMode.Usb ? 1800 : -1800), mode, Level: 12, BandwidthHz: 2700)
        ];
        Feed(detector, mode, 0, 24, t => Frame(t, neighbors), sensitivity: 100,
            options: options, diagnostics: true);
        var snapshot = detector.GetProfile()!.Snapshot!;
        var threshold = SsbSignalDetector.EffectiveMatchScoreThreshold(options, 100, true);
        var direction = mode == SsbMode.Usb ? 1 : -1;
        const double firstCenter = 14_190_000, spacing = 50;
        var firstEdge = mode == SsbMode.Usb ? 14_198_000 : 14_202_000;
        var secondEdge = firstEdge + direction * 2500;
        var spectrum = Enumerable.Range(0, 400).Select(i =>
        {
            var frequency = firstCenter + i * spacing;
            var firstOffset = direction * (frequency - firstEdge);
            var secondOffset = direction * (frequency - secondEdge);
            return secondOffset is >= 0 and <= 3000 ? -80d
                : firstOffset is >= 0 and <= 3000 ? -95d : -110d;
        }).ToArray();
        var basic = new SsbSignalDetector.EdgeCandidate(firstEdge, firstEdge,
            Math.Min(firstEdge, firstEdge + direction * 3000), Math.Max(firstEdge, firstEdge + direction * 3000),
            0.5, 15, 3000, -110, 0.18, 15, 15, -95, 10, 1, 0, true);
        var build = typeof(SsbSignalDetector).GetMethod("BuildContextualCandidates",
            BindingFlags.Instance | BindingFlags.NonPublic)!;
        var contextual = (IReadOnlyList<SsbSignalDetector.EdgeCandidate>)build.Invoke(detector,
            new object?[] { spectrum, firstCenter, spacing, Enumerable.Repeat(true, spectrum.Length).ToArray(),
                mode, 100, options, Epoch(), new List<SsbSignalDetector.EdgeCandidate> { basic },
                new List<int> { 0 }, true, null })!;
        Require(contextual.Count > 0, $"no contextual candidates in controlled {mode} spectrum");
        Require(contextual.All(c => c.Eligible && c.Shape >= threshold && c.Threshold == threshold
            && c.Diagnostics!.Components["EffectiveMatchScoreThreshold"] == threshold
            && c.Diagnostics.Measurements.Single(m => m.Name == "ContextMatchScore") is var measurement
            && measurement.Threshold == threshold && measurement.Passed == (c.Shape >= threshold)),
            $"contextual classification, candidate threshold and diagnostics disagree for {mode}");
        var exported = JsonSerializer.Serialize(snapshot, SsbDiagnosticExport.JsonOptions);
        var restored = JsonSerializer.Deserialize<SsbDiagnosticSnapshot>(exported, SsbDiagnosticExport.JsonOptions)!;
        VerifyDiagnosticReplay(restored);
    }
}

static void ClassificationOptionIndependence()
{
    var detector = new SsbSignalDetector();
    var options = EdgeOptions();
    var signal = new Signal(14_200_000, SsbMode.Usb, Level: 18, Irregular: true);
    int tick = 0;
    while (detector.CaptureState().Pending.Count == 0 && tick < 20)
    {
        detector.Process(Frame(tick, signal), SsbMode.Usb, 50, Epoch().AddMilliseconds(250 * tick), options);
        tick++;
    }
    var before = detector.CaptureState();
    Require(before.Pending.Count > 0, "test could not create pending basic confirmation");
    var now = before.LastTime!.Value;
    var variants = new[]
    {
        options with { Temporal = options.Temporal with { Mode = SsbTemporalMode.DiagnosticsOnly } },
        options with { Temporal = options.Temporal with { Resolution = SsbTemporalResolution.Native, WindowMilliseconds = 750 } },
        options with { Temporal = options.Temporal with { MinimumConfidence = 0.4 } },
        options with { LevelExponent = 0.25, MinimumMatchScore = 0.05 },
        options with { DiagnosticView = SsbDiagnosticView.Gradient }
    };
    foreach (var variant in variants)
    {
        now = now.AddMilliseconds(1);
        detector.Process(Frame(tick, signal), SsbMode.Usb, 50, now, variant);
        var after = detector.CaptureState();
        Require(!after.NeedsReclassification && after.Pending.SequenceEqual(before.Pending)
            && after.History.SequenceEqual(before.History) && after.Tracks.SequenceEqual(before.Tracks),
            "unrelated or inactive settings reset basic confirmation, history or classification");
    }
    detector.Process(Frame(tick, signal), SsbMode.Usb, 50, now.AddMilliseconds(1),
        options with { ExperimentalSensitivityEnabled = true, MinimumMatchScore = 0.05 });
    var changed = detector.CaptureState();
    Require(changed.NeedsReclassification && changed.Pending.Count == 0,
        "active classification change failed to clear obsolete basic confirmation");
    foreach (var variant in new[]
    {
        options with { ExperimentalSensitivityEnabled = true, MinimumMatchScore = 0.12 },
        options with { ExperimentalSensitivityEnabled = true, MinimumMatchScore = 0.05, LevelExponent = 0.5 }
    })
    {
        detector.RestoreDiagnosticState(changed with { NeedsReclassification = false, Pending = before.Pending });
        detector.Process(Frame(tick, signal), SsbMode.Usb, 50, now.AddMilliseconds(2), variant);
        var active = detector.CaptureState();
        Require(active.NeedsReclassification && active.Pending.Count == 0,
            "active experimental parameter change failed to reclassify");
    }
}

static void LowThresholdInterference()
{
    var scenarios = new (string Name, Func<int, FtxSpectrumFrame> Frame)[]
    {
        ("noise", t => Frame(t)),
        ("CW", t => Frame(t, new Signal(14_200_000, SsbMode.Usb, Cw: true))),
        ("broadband", t =>
        {
            var frame = Frame(t);
            var data = (byte[])frame.SpectrumData.Clone();
            for (int i = 0; i < data.Length; i++)
                data[i] = (byte)Math.Clamp((int)Math.Round((-105 + 7 * Math.Sin(i * 0.17 + t * 0.3) + 160) * 255 / 128), 0, 255);
            return frame with { SpectrumData = data };
        })
    };
    foreach (var scene in scenarios)
    {
        var counts = new List<int>();
        foreach (var floor in new[] { 0.18, 0.05 })
        {
            var detector = new SsbSignalDetector();
            var options = EdgeOptions() with
            {
                AdjacentEmissionDetectionEnabled = true, ExperimentalSensitivityEnabled = true,
                MinimumMatchScore = floor
            };
            Feed(detector, SsbMode.Usb, 0, 20, scene.Frame, sensitivity: 100, options: options);
            counts.Add(detector.GetSnapshot().Count);
        }
        Console.WriteLine($"Interference {scene.Name}, floor 0.18/0.05: {counts[0]}/{counts[1]} detections");
        if (scene.Name is "noise" or "CW")
            Require(counts[1] == 0, $"minimum threshold generated {scene.Name} false detections");
    }
}

static void AdjacentEmissionAlgorithm()
{
    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var signal = new Signal(14_200_000, mode, Level: 20, Irregular: true, BandwidthHz: 2900);
        var disabled = new SsbSignalDetector();
        Feed(disabled, mode, 0, 24, t => Frame(t, signal),
            options: EdgeOptions() with { AdjacentEmissionDetectionEnabled = false });
        var enabled = new SsbSignalDetector();
        Feed(enabled, mode, 0, 24, t => Frame(t, signal),
            options: EdgeOptions() with { AdjacentEmissionDetectionEnabled = true });
        Require(enabled.GetSnapshot().SequenceEqual(disabled.GetSnapshot()),
            $"experimental pass changed isolated {mode} results");

        var neighboring = new SsbSignalDetector();
        Signal[] signals =
        [
            new(14_197_500, mode, Level: 28, BandwidthHz: 3000),
            new(14_202_500, mode, Level: 12, BandwidthHz: 2700)
        ];
        Feed(neighboring, mode, 0, 24, t => Frame(t, signals),
            options: EdgeOptions() with { AdjacentEmissionDetectionEnabled = true }, diagnostics: true);
        foreach (var adjacent in signals)
            Near(neighboring, adjacent.Carrier, 400);
        Require(neighboring.GetSnapshot().All(d => d.ContextualCandidate || d.MatchScore >= 0),
            $"contextual source metadata was not retained for {mode}");
    }

    var wide = new SsbSignalDetector();
    Feed(wide, SsbMode.Usb, 0, 24, t => Frame(t,
        new Signal(14_200_000, SsbMode.Usb, Level: 24, BandwidthHz: 7000)),
        options: EdgeOptions() with { AdjacentEmissionDetectionEnabled = true });
    Require(wide.GetSnapshot().Count <= 1,
        "contextual pass split a single wide SSB emission");

    var noise = new SsbSignalDetector();
    Feed(noise, SsbMode.Usb, 0, 24, t => Frame(t),
        options: EdgeOptions() with { AdjacentEmissionDetectionEnabled = true });
    Require(noise.GetSnapshot().Count == 0,
        "contextual pass accepted noise");

    var strongLeak = new SsbSignalDetector();
    Feed(strongLeak, SsbMode.Usb, 0, 24, t => Frame(t,
        new Signal(14_200_000, SsbMode.Usb, Level: 28, BandwidthHz: 3500, LeakageDb: -3)),
        options: EdgeOptions() with { AdjacentEmissionDetectionEnabled = true });
    Require(strongLeak.GetSnapshot().Count == 1,
        "contextual pass created a duplicate from strong leakage: "
        + string.Join(",", strongLeak.GetSnapshot().Select(d =>
            $"{d.FrequencyHz}/{d.EdgeFrequencyHz}/{d.ContextualCandidate}/{d.MatchScore:F2}")));
}

static void EdgeShapeAlgorithm(bool temporalOnly = false)
{
    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var detector = new SsbSignalDetector();
        var signal = new Signal(14_200_000, mode, Level: 18, Irregular: true, BandwidthHz: 2900);
        for (int t = 0; t <= 20; t++)
            detector.Process(Frame(t, signal), mode, 50, Epoch().AddMilliseconds(250 * t),
                EdgeOptions(), diagnostics: true);
        var found = Near(detector, signal.Carrier, 200);
        Require(detector.GetSnapshot().Count == 1 && found.Mode == mode
            && found.FrequencyHz % 100 == 0 && Math.Abs(found.FrequencyHz - signal.Carrier) <= 200,
            $"edge algorithm failed {mode}, frequency={found.FrequencyHz}, count={detector.GetSnapshot().Count}, "
            + $"mode={found.Mode}, score={found.MatchScore:F2}, detections={string.Join(",", detector.GetSnapshot().Select(x => x.FrequencyHz))}, "
            + $"peaks={string.Join(";", detector.GetProfile()!.Edges!.Select(e => $"{e.EdgeFrequencyHz:F0}:{e.Score:F2}/{e.EdgeContrastDb:F1}/{e.GradientDb:F1}:{e.Accepted}"))}");
    }

    static void TemporalEvidence()
    {
        var config = new SsbTemporalOptions(SsbTemporalMode.DiagnosticsOnly, 5, 500, 50, 20,
            SsbAggregationMethod.Percentile75, 200, 3, 0.4);
        var signal = new Signal(14_200_000, SsbMode.Usb, Level: 18, Irregular: true, BandwidthHz: 2900);
        var detectorOptions = EdgeOptions() with { Temporal = config };
        var analyzer = new SsbTemporalAnalyzer();
        analyzer.Configure(config, true, SsbMode.Usb, detectorOptions, 50, 2000);
        var start = Epoch();
        for (int i = 0; i <= 120; i++)
        {
            var frame = Frame(i, signal);
            analyzer.Observe(frame, start.AddMilliseconds(i * 50), transmitting: false);
            analyzer.UpdateBaseDetections(Array.Empty<SsbDetection>());
            analyzer.ProcessReadyWindows();
        }

        var diagnostic = analyzer.GetDiagnosticsSnapshot();
        Require(diagnostic.History.Count == 101 && diagnostic.AnalyzedWindows >= 10,
            $"bounded temporal sampling/windowing was incorrect: samples={diagnostic.History.Count}, windows={diagnostic.AnalyzedWindows}");
        Require(diagnostic.ObservedInputRateHz is > 19 and < 21,
            $"actual input FFT rate was not measured from incoming frames: {diagnostic.ObservedInputRateHz:F2} Hz");
        Require(diagnostic.AverageAnalysisMilliseconds > 0 && diagnostic.AverageAllocatedBytes > 0,
            "temporal CPU/allocation instrumentation was not recorded");
        Require(diagnostic.Candidates.Count > 0,
            "repeated SSB evidence did not produce any temporal candidates");
        Require(diagnostic.Candidates.All(candidate => candidate.IsTemporal
            && candidate.Components.ContainsKey("IndependentConfirmations")
            && candidate.Components.ContainsKey("TemporalFrequencyStability")),
            "temporal candidate metrics were incomplete");
        Console.WriteLine($"Temporal 512-bin: {diagnostic.AverageAnalysisMilliseconds:F2} ms/window, "
            + $"{diagnostic.AverageAllocatedBytes} bytes/window, input {diagnostic.ObservedInputRateHz:F1} FFT/s.");
        Require(analyzer.GetDetections().Count == 0,
            "diagnostics-only mode generated additional detections");

        SsbTemporalDiagnosticsSnapshot AnalyzeScenario(SsbMode mode, Func<int, FtxSpectrumFrame> frameFactory)
        {
            var scenario = new SsbTemporalAnalyzer();
            scenario.Configure(config, true, mode, detectorOptions, 50, 2000);
            for (int i = 0; i <= 60; i++)
            {
                scenario.Observe(frameFactory(i), start.AddMilliseconds(i * 50), transmitting: false);
                scenario.UpdateBaseDetections(Array.Empty<SsbDetection>());
                scenario.ProcessReadyWindows();
            }
            return scenario.GetDiagnosticsSnapshot();
        }

        foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
        {
            var persistent = AnalyzeScenario(mode, i => Frame(i,
                new Signal(14_200_000, mode, Level: 14, Irregular: true, BandwidthHz: 2900)));
            Require(persistent.Candidates.Any(candidate => candidate.Status == SsbCandidateStatus.TemporalAccepted),
                $"persistent weak {mode} did not accumulate temporal evidence");
        }
        var intermittent = AnalyzeScenario(SsbMode.Usb, i => i % 20 < 15
            ? Frame(i, new Signal(14_200_000, SsbMode.Usb, Level: 18, Irregular: true, BandwidthHz: 2900))
            : Frame(i));
        Require(intermittent.Candidates.Any(candidate => candidate.Status is
                SsbCandidateStatus.TemporalAccepted or SsbCandidateStatus.TemporalPotential),
            "intermittent SSB activity produced no temporal evidence");

        var unequalAdjacent = AnalyzeScenario(SsbMode.Usb, i => Frame(i,
            new Signal(14_196_000, SsbMode.Usb, Level: 25, BandwidthHz: 2700),
            new Signal(14_204_000, SsbMode.Usb, Level: 13, Irregular: true, BandwidthHz: 2700)));
        Require(unequalAdjacent.Candidates.Count(candidate => candidate.Status == SsbCandidateStatus.TemporalAccepted) >= 2,
            "adjacent emissions with unequal levels were merged or rejected");
        var separationConfig = config with { Mode = SsbTemporalMode.AdditionalDetections };
        var separationOptions = detectorOptions with
        {
            MinimumSeparationHz = 12000,
            Temporal = separationConfig
        };
        var separated = new SsbTemporalAnalyzer();
        separated.Configure(separationConfig, true, SsbMode.Usb, separationOptions, 50, 2000);
        for (int i = 0; i <= 60; i++)
        {
            separated.Observe(Frame(i,
                new Signal(14_196_000, SsbMode.Usb, Level: 25, BandwidthHz: 2700),
                new Signal(14_204_000, SsbMode.Usb, Level: 13, Irregular: true, BandwidthHz: 2700)),
                start.AddMilliseconds(i * 50), transmitting: false);
            separated.UpdateBaseDetections(Array.Empty<SsbDetection>());
            separated.ProcessReadyWindows();
        }
        Require(separated.GetDetections().Count == 1
            && separated.GetDiagnosticsSnapshot().Candidates.Count(candidate =>
                candidate.Status == SsbCandidateStatus.TemporalAccepted) == 1
            && separated.GetDiagnosticsSnapshot().Candidates.Any(candidate =>
                candidate.Status == SsbCandidateStatus.TemporalNmsRejected
                && candidate.Reason == "ConflictWithTemporalDetection"),
            "temporal candidates did not apply minimum-separation NMS between groups: detections="
            + separated.GetDetections().Count + "; candidates="
            + string.Join("; ", separated.GetDiagnosticsSnapshot().Candidates.Select(candidate =>
                $"{candidate.EdgeHz:F0} {candidate.Status} {candidate.Reason} conflict={candidate.ConflictHz} "
                + $"confirmations={candidate.Components.GetValueOrDefault("IndependentConfirmations")}")));

        var leaked = AnalyzeScenario(SsbMode.Usb, i => Frame(i,
            new Signal(14_200_000, SsbMode.Usb, Level: 23, BandwidthHz: 3000, LeakageDb: -5)));
        Require(leaked.Candidates.Any(candidate => candidate.Status == SsbCandidateStatus.TemporalAccepted),
            "a persistent emission with leakage did not accumulate evidence");

        var partiallyOverlapping = new SsbTemporalAnalyzer();
        var overlapOptions = detectorOptions with { Temporal = separationConfig };
        partiallyOverlapping.Configure(separationConfig, true, SsbMode.Usb, overlapOptions, 50, 2000);
        for (int i = 0; i <= 60; i++)
        {
            partiallyOverlapping.Observe(Frame(i,
                new Signal(14_199_000, SsbMode.Usb, Level: 22, BandwidthHz: 2700),
                new Signal(14_201_000, SsbMode.Usb, Level: 14, Irregular: true, BandwidthHz: 2700)),
                start.AddMilliseconds(i * 50), transmitting: false);
            partiallyOverlapping.UpdateBaseDetections(Array.Empty<SsbDetection>());
            partiallyOverlapping.ProcessReadyWindows();
        }
        var overlappingDetections = partiallyOverlapping.GetDetections();
        var firstOverlapDetected = overlappingDetections.Any(detection =>
            Math.Abs(detection.EstimatedFrequencyHz - 14_199_000) <= 500);
        var secondOverlapDetected = overlappingDetections.Any(detection =>
            Math.Abs(detection.EstimatedFrequencyHz - 14_201_000) <= 500);
        Require(partiallyOverlapping.GetDiagnosticsSnapshot().Candidates.Count > 0
            && !(firstOverlapDetected && secondOverlapDetected),
            "partially overlapping adjacent emissions bypassed temporal minimum-separation NMS: "
            + string.Join(", ", overlappingDetections.Select(detection =>
                $"{detection.EstimatedFrequencyHz:F0} Hz")));

        var wide = AnalyzeScenario(SsbMode.Usb, i => Frame(i,
            new Signal(14_200_000, SsbMode.Usb, Level: 24, BandwidthHz: 7000)));
        Require(wide.Candidates.Count(candidate => candidate.Status == SsbCandidateStatus.TemporalAccepted) <= 1,
            "a single wide emission produced multiple temporal candidates");

        var noise = AnalyzeScenario(SsbMode.Usb, _ => Frame(0));
        var cw = AnalyzeScenario(SsbMode.Usb, i => Frame(i,
            new Signal(14_200_000, SsbMode.Usb, Cw: true)));
        var broadband = AnalyzeScenario(SsbMode.Usb, BroadbandInterferenceFrame);
        var impulse = AnalyzeScenario(SsbMode.Usb, i =>
        {
            var frame = Frame(i);
            if (i != 20)
                return frame;
            var data = (byte[])frame.SpectrumData.Clone();
            for (int bin = 180; bin < 190; bin++)
                data[bin] = 220;
            return frame with { SpectrumData = data };
        });
        foreach (var (name, scenario) in new[]
        {
            ("noise", noise), ("CW", cw), ("single impulse", impulse)
        })
            Require(scenario.Candidates.All(candidate => candidate.Status != SsbCandidateStatus.TemporalAccepted),
                $"{name} generated a temporally accepted candidate: "
                + string.Join("; ", scenario.Candidates.Where(candidate =>
                    candidate.Status == SsbCandidateStatus.TemporalAccepted)
                    .Select(candidate => $"{candidate.EdgeHz:F0} score={candidate.Score:F2} "
                        + $"snr={candidate.Components.GetValueOrDefault("SignalToNoiseDb"):F1} "
                        + $"width={candidate.Components.GetValueOrDefault("WidthHz"):F0} "
                        + $"occupied={candidate.Components.GetValueOrDefault("OccupiedFraction"):F2} "
                        + $"contrast={candidate.Components.GetValueOrDefault("EdgeContrastDb"):F1} "
                        + $"leakage={candidate.Components.GetValueOrDefault("LeakagePenalty"):F2} "
                        + $"asymmetry={candidate.Components.GetValueOrDefault("AsymmetryScore"):F2} "
                        + $"shape={candidate.Components.GetValueOrDefault("AggregatedShapeConfidence"):F2} "
                        + $"stability={candidate.Components.GetValueOrDefault("TemporalFrequencyStability"):F2}")));

        var highResolutionFrame = MakeFrame(0, 14_200_000, 192_000, 16_384, 16_384, 1, signal);
        var reducedFrame = SsbSignalDetector.ReduceTemporalResolution(highResolutionFrame);
        Require(reducedFrame.SpectrumData.Length == 1920
            && reducedFrame.BinSpacingHz is >= 99 and <= 101,
            $"high-resolution FFT was not reduced to approximately 100-Hz bins: "
            + $"{reducedFrame.SpectrumData.Length} bins at {reducedFrame.BinSpacingHz:F2} Hz");
        var highResolution = new SsbTemporalAnalyzer();
        highResolution.Configure(config with { WindowMilliseconds = 250 }, true, SsbMode.Usb,
            detectorOptions with { Temporal = config with { WindowMilliseconds = 250 } }, 50, 2000);
        for (int i = 0; i <= 20; i++)
        {
            highResolution.Observe(MakeFrame(i, 14_200_000, 192_000, 16_384, 16_384, 1, signal),
                start.AddMilliseconds(i * 50), transmitting: false);
            highResolution.UpdateBaseDetections(Array.Empty<SsbDetection>());
            highResolution.ProcessReadyWindows();
        }
        var highResolutionStats = highResolution.GetDiagnosticsSnapshot();
        Require(highResolutionStats.AnalyzedWindows > 0
            && highResolutionStats.AverageAnalysisMilliseconds > 0
            && highResolutionStats.AverageAllocatedBytes > 0,
            "high-resolution temporal CPU/allocation measurements were not collected");
        Console.WriteLine($"Temporal 16,384-bin input: {highResolutionStats.AverageAnalysisMilliseconds:F2} ms/window, "
            + $"{highResolutionStats.AverageAllocatedBytes} bytes/window; analyzed at 100-Hz resolution.");

        var discontinuity = new SsbTemporalAnalyzer();
        discontinuity.Configure(config, true, SsbMode.Usb, detectorOptions, 50, 2000);
        for (int i = 0; i < 10; i++)
            discontinuity.Observe(Frame(i, signal), start.AddMilliseconds(i * 50), transmitting: false);
        Require(discontinuity.GetDiagnosticsSnapshot().History.Count == 10,
            "temporal history did not retain the expected pre-discontinuity samples");
        discontinuity.Observe(Frame(10, signal) with { StreamId = 2 },
            start.AddMilliseconds(500), transmitting: false);
        Require(discontinuity.GetDiagnosticsSnapshot().History.Count == 1,
            "a stream geometry change retained incompatible temporal samples");
        discontinuity.Observe(Frame(11, signal) with { Flags = 2 },
            start.AddMilliseconds(550), transmitting: false);
        Require(discontinuity.GetDiagnosticsSnapshot().History.Count == 0,
            "a discontinuous FFT frame did not reset temporal evidence");
        discontinuity.Observe(Frame(12, signal), start.AddMilliseconds(600), transmitting: true);
        Require(discontinuity.GetDiagnosticsSnapshot().History.Count == 0,
            "TX frames were added to temporal RX evidence");

        using (var worker = new SsbDetectionWorker())
        {
            var workerTemporalConfig = config with { Mode = SsbTemporalMode.AdditionalDetections };
            var enabledOptions = detectorOptions with { Temporal = workerTemporalConfig };
            worker.Configure(true, SsbMode.Usb, 50, transmitting: false, timeoutMilliseconds: 2000);
            worker.ConfigureDetector(enabledOptions, diagnostics: true);
            worker.Submit(Frame(0, signal));
            Require(SpinWait.SpinUntil(() => worker.GetTemporalStatistics()?.History.Count == 1,
                    TimeSpan.FromSeconds(5)),
                "enabling temporal mode did not collect worker FFT data");

            var disabledOptions = enabledOptions with
            {
                Temporal = workerTemporalConfig with { Mode = SsbTemporalMode.Disabled }
            };
            worker.ConfigureDetector(disabledOptions, diagnostics: true);
            var disabledSnapshot = worker.GetTemporalStatistics();
            Require(disabledSnapshot is null
                || (disabledSnapshot.Options.Mode == SsbTemporalMode.Disabled && disabledSnapshot.History.Count == 0),
                "disabling temporal mode did not immediately hide the prior history");
            Require(SpinWait.SpinUntil(() =>
                    worker.GetTemporalStatistics() is { Options.Mode: SsbTemporalMode.Disabled, History.Count: 0 },
                    TimeSpan.FromSeconds(5)),
                "disabling temporal mode did not clear worker history");

            worker.ConfigureDetector(enabledOptions, diagnostics: true);
            worker.Submit(Frame(1, signal));
            Require(SpinWait.SpinUntil(() =>
                    worker.GetTemporalStatistics() is { Options.Mode: SsbTemporalMode.AdditionalDetections, History.Count: 1 },
                    TimeSpan.FromSeconds(5)),
                "re-enabling temporal mode did not resume worker FFT collection");
        }

        var noSamples = new SsbTemporalAnalyzer();
        noSamples.Configure(config, true, SsbMode.Usb, detectorOptions, 50, 2000);
        noSamples.Observe(Frame(0, signal), start, transmitting: false);
        noSamples.Observe(Frame(1, signal), start.AddSeconds(1), transmitting: false);
        noSamples.ProcessReadyWindows();
        Require(noSamples.GetDiagnosticsSnapshot().AnalyzedWindows == 0,
            "sparse input was padded with synthetic FFT samples");

        var disabled = new SsbTemporalAnalyzer();
        disabled.Configure(config with { Mode = SsbTemporalMode.Disabled }, true, SsbMode.Usb,
            detectorOptions with { Temporal = config with { Mode = SsbTemporalMode.Disabled } }, 50, 2000);
        for (int i = 0; i < 20; i++)
            disabled.Observe(Frame(i, signal), start.AddMilliseconds(i * 50), transmitting: false);
        disabled.ProcessReadyWindows();
        Require(disabled.GetDiagnosticsSnapshot().History.Count == 0
            && disabled.GetDiagnosticsSnapshot().AnalyzedWindows == 0,
            "disabled mode retained temporal history or performed analysis");

        var additionalConfig = config with { Mode = SsbTemporalMode.AdditionalDetections, MinimumConfidence = 0.4 };
        var additional = new SsbTemporalAnalyzer();
        additional.Configure(additionalConfig, true, SsbMode.Usb,
            detectorOptions with { Temporal = additionalConfig }, 50, 2000);
        for (int i = 0; i <= 120; i++)
        {
            additional.Observe(Frame(i, signal), start.AddMilliseconds(i * 50), transmitting: false);
            additional.UpdateBaseDetections(Array.Empty<SsbDetection>());
            additional.ProcessReadyWindows();
        }
        Require(additional.GetDetections().Count > 0,
            "additional-detection mode did not emit a temporally confirmed signal");

        var beforeBase = new SsbSignalDetector();
        var afterBase = new SsbSignalDetector();
        var plainOptions = EdgeOptions();
        var diagnosticOptions = plainOptions with { Temporal = config };
        Feed(beforeBase, SsbMode.Usb, 0, 20, t => Frame(t, signal), options: plainOptions);
        Feed(afterBase, SsbMode.Usb, 0, 20, t => Frame(t, signal), options: diagnosticOptions);
        Require(beforeBase.GetSnapshot().SequenceEqual(afterBase.GetSnapshot()),
            "diagnostic temporal configuration altered the base detector result");

        var changed = config with { HistorySeconds = 4 };
        additional.Configure(changed, true, SsbMode.Usb, detectorOptions with { Temporal = changed }, 50, 2000);
        Require(additional.GetDiagnosticsSnapshot().History.Count == 0
            && additional.GetDetections().Count == 0,
            "live temporal settings did not immediately reset stale history");
        additional.Observe(Frame(0, signal), start, transmitting: false);
        additional.Configure(changed, false, SsbMode.Usb, detectorOptions with { Temporal = changed }, 50, 2000);
        Require(additional.GetDiagnosticsSnapshot().History.Count == 0,
            "disabling temporal analysis did not release its history");

        var recordingFrames = new List<SsbRecordingFrame>();
        var recordOptions = detectorOptions with { Temporal = additionalConfig };
        var radio = new SsbRecordingRadioState("USB", signal.Carrier, true, 50, recordOptions, true, 2000);
        for (int i = 0; i <= 120; i++)
        {
            var frame = Frame(i, signal);
            recordingFrames.Add(new SsbRecordingFrame(start.AddMilliseconds(i * 50), frame.TimestampUs,
                frame.ProtocolVersion, frame.SequenceNumber, frame.StreamId, frame.Flags, frame.FrequencyTrusted,
                false, frame.CenterFrequencyHz, frame.SampleRateHz, frame.FftSize, frame.BinSpacingHz,
                frame.FirstBinCenterHz, frame.SpectrumData, radio));
        }
        var replay = SsbTemporalAnalyzer.Replay(new SsbRecording(1, "frequency", "dBFS", start,
            start.AddSeconds(6), recordingFrames));
        Require(replay.TemporalDiagnostics.Options.Mode == SsbTemporalMode.AdditionalDetections
            && replay.TemporalDiagnostics.AnalyzedWindows > 0
            && replay.TemporalDiagnostics.History.Count > 0,
            "recorded temporal configuration/history was not applied during replay");
        Require(broadband.Candidates.All(candidate => candidate.Status != SsbCandidateStatus.TemporalAccepted),
            "broadband interference generated temporally accepted candidates: "
            + string.Join("; ", broadband.Candidates.Where(candidate =>
                candidate.Status == SsbCandidateStatus.TemporalAccepted)
                .Select(candidate => $"{candidate.EdgeHz:F0} score={candidate.Score:F2}")));
    }

    static void ExperimentalSensitivityMatrix()
    {
        var exponents = new[] { 1d, 0.75, 0.5, 0.25 };
        var floors = new[] { 0.18, 0.15, 0.12, 0.10 };
        foreach (var exponent in exponents)
        foreach (var floor in floors)
        {
            var options = EdgeOptions() with
            {
                ExperimentalSensitivityEnabled = true, LevelExponent = exponent, MinimumMatchScore = floor
            };
            Require(Math.Abs(SsbSignalDetector.EffectiveMatchScoreThreshold(options, 100, false) - floor) < 1e-12
                && Math.Abs(SsbSignalDetector.EffectiveMatchScoreThreshold(options, 100, true) - (0.22 + floor - 0.18)) < 1e-12,
                $"effective score threshold was wrong for exponent={exponent}, floor={floor}");
        }
        var defaults = new SsbDetectorOptions();
        Require(!defaults.ExperimentalSensitivityEnabled && defaults.LevelExponent == 1
            && defaults.MinimumMatchScore == 0.18, "experimental sensitivity defaults changed");
        Require(SsbSignalDetector.EffectiveMatchScoreThreshold(defaults, 100, false) == 0.18
            && SsbSignalDetector.EffectiveMatchScoreThreshold(defaults, 100, true) == 0.22,
            "default-off thresholds differ from the original basic and contextual paths");

        foreach (var exponent in exponents)
        foreach (var floor in floors)
        {
            var options = EdgeOptions() with
            {
                ExperimentalSensitivityEnabled = true, LevelExponent = exponent, MinimumMatchScore = floor
            };
            var detector = new SsbSignalDetector();
            Feed(detector, SsbMode.Usb, 0, 10,
                t => Frame(t, new Signal(14_200_000, SsbMode.Usb, Level: 9, Irregular: true)),
                options: options, diagnostics: true);
            var candidate = detector.GetProfile()!.Snapshot!.Candidates
                .OrderByDescending(c => c.Components.TryGetValue("LevelScore", out var value) ? value : -1)
                .First();
            var components = candidate.Components;
            var level = components["LevelScore"];
            var effective = components["EffectiveLevelScore"];
            var baseline = components["BaselineMatchScore"];
            var actual = components["MatchScore"];
            Require(effective == (exponent == 1 ? level : Math.Pow(level, exponent))
                && candidate.Score == actual && double.IsFinite(components["ShapeConfidence"]),
                $"score components were inconsistent for exponent={exponent}, floor={floor}");
            Require(components["EffectiveMatchScoreThreshold"] ==
                SsbSignalDetector.EffectiveMatchScoreThreshold(options, 50, contextual: false),
                "snapshot did not record its effective MatchScore threshold");
            Require(exponent != 1 || actual == baseline,
                "exponent 1 did not preserve the exact baseline MatchScore");
            Require(actual == baseline || Math.Abs(actual
                - effective * components["ShapeConfidence"] * components["OnsetScore"]) < 1e-12,
                "experimental level influence was applied more than once or altered another component");
            if (exponent == 0.5 && floor == 0.12)
                VerifyDiagnosticReplay(detector.GetProfile()!.Snapshot!);
        }
        var contextualBaselineOptions = EdgeOptions() with { AdjacentEmissionDetectionEnabled = true };
        var contextualAdjustedOptions = contextualBaselineOptions with
        {
            ExperimentalSensitivityEnabled = true, LevelExponent = 0.5
        };
        var contextualBaseline = SsbSignalDetector.CalculateMatchScore(
            0.4, 0.8, 0.6, 0.5, 0.7, 0.9, 0.8, 0.75, true, contextualBaselineOptions);
        var contextualAdjusted = SsbSignalDetector.CalculateMatchScore(
            0.4, 0.8, 0.6, 0.5, 0.7, 0.9, 0.8, 0.75, true, contextualAdjustedOptions);
        Require(contextualBaseline.MatchScore == contextualBaseline.BaselineMatchScore
            && contextualAdjusted.EffectiveLevelScore == Math.Pow(0.4, 0.5)
            && Math.Abs(contextualAdjusted.MatchScore - contextualAdjusted.EffectiveLevelScore
                * contextualAdjusted.ShapeConfidence * 0.75) < 1e-12
            && SsbSignalDetector.EffectiveMatchScoreThreshold(contextualAdjustedOptions, 50, contextual: true) == 0.22,
            "contextual candidate score components or the shared effective threshold are inconsistent");

        foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
        {
            var baseline = new SsbSignalDetector();
            var configuredWhileDisabled = new SsbSignalDetector();
            for (int t = 0; t <= 12; t++)
            {
                var frame = Frame(t, new Signal(14_200_000, mode, Level: 8, Irregular: true));
                baseline.Process(frame, mode, 80, Epoch().AddMilliseconds(250 * t), EdgeOptions(), diagnostics: true);
                configuredWhileDisabled.Process(frame, mode, 80, Epoch().AddMilliseconds(250 * t),
                    EdgeOptions() with { ExperimentalSensitivityEnabled = false, LevelExponent = 0.25, MinimumMatchScore = 0.05 },
                    diagnostics: true);
                var baselinePoints = baseline.GetProfile()?.Points;
                var configuredPoints = configuredWhileDisabled.GetProfile()?.Points;
                Require(baseline.GetSnapshot().SequenceEqual(configuredWhileDisabled.GetSnapshot())
                    && (baselinePoints is null && configuredPoints is null
                        || baselinePoints is not null && baselinePoints.SequenceEqual(configuredPoints ?? Array.Empty<SsbDiagnosticPoint>())),
                    $"disabled experimental settings changed {mode} detector behavior");
            }
        }

        var scenes = new (string Name, SsbMode Mode, long[] Carriers, Func<int, FtxSpectrumFrame> Frame, bool Interference)[]
        {
            ("strong USB", SsbMode.Usb, [14_200_000], t => Frame(t, new Signal(14_200_000, SsbMode.Usb, Level: 28, Irregular: true)), false),
            ("weak USB", SsbMode.Usb, [14_200_000], t => Frame(t, new Signal(14_200_000, SsbMode.Usb, Level: 1, Irregular: true)), false),
            ("strong LSB", SsbMode.Lsb, [14_200_000], t => Frame(t, new Signal(14_200_000, SsbMode.Lsb, Level: 28, Irregular: true)), false),
            ("weak LSB", SsbMode.Lsb, [14_200_000], t => Frame(t, new Signal(14_200_000, SsbMode.Lsb, Level: 1, Irregular: true)), false),
            ("adjacent unequal levels", SsbMode.Usb, [14_197_500, 14_202_500],
                t => Frame(t, new Signal(14_197_500, SsbMode.Usb, Level: 28, BandwidthHz: 3000),
                    new Signal(14_202_500, SsbMode.Usb, Level: 12, BandwidthHz: 2700)), false),
            ("leakage", SsbMode.Usb, [14_200_000],
                t => Frame(t, new Signal(14_200_000, SsbMode.Usb, Level: 12, BandwidthHz: 3000, LeakageDb: -7)), false),
            ("wide emission", SsbMode.Usb, [14_200_000],
                t => Frame(t, new Signal(14_200_000, SsbMode.Usb, Level: 24, BandwidthHz: 7000)), false),
            ("noise", SsbMode.Usb, [], t => Frame(t), true),
            ("CW", SsbMode.Usb, [], t => Frame(t, new Signal(14_200_000, SsbMode.Usb, Cw: true)), true),
            ("impulse", SsbMode.Usb, [], t => t == 5 ? Frame(t, new Signal(14_200_000, SsbMode.Usb)) : Frame(t), true),
            ("synthetic digital group", SsbMode.Usb, [],
                t => Frame(t, new Signal(14_194_000, SsbMode.Usb, Level: 16, BandwidthHz: 1700),
                    new Signal(14_200_000, SsbMode.Usb, Level: 16, BandwidthHz: 1700),
                    new Signal(14_206_000, SsbMode.Usb, Level: 16, BandwidthHz: 1700)), true),
            ("broadband interference", SsbMode.Usb, [], BroadbandInterferenceFrame, true)
        };
        Console.WriteLine("Sensitivity sweep (exponent, floor): expected scenes found; interference scenes with detections; mean first-detection time; mean hold; mean frequency error; ms/frame");
        int baselineWeakFound = 0, baselineFalseScenes = 0;
        var sensitivityResults = new List<(double Exponent, double Floor, int WeakFound, int StrongFound, int FalseScenes)>();
        foreach (var exponent in exponents)
        foreach (var floor in floors)
        {
            int expectedFound = 0, expectedCount = 0, falseScenes = 0, interferenceCount = 0;
            int weakFound = 0, strongFound = 0;
            double firstTime = 0, hold = 0, error = 0, elapsedMs = 0;
            var falseNames = new List<string>();
            foreach (var scene in scenes)
            {
                var detector = new SsbSignalDetector();
                var options = EdgeOptions() with
                {
                    ExperimentalSensitivityEnabled = true, LevelExponent = exponent, MinimumMatchScore = floor,
                    AdjacentEmissionDetectionEnabled = scene.Name == "adjacent unequal levels"
                };
                int first = -1, held = 0, errorFrames = 0;
                long totalError = 0;
                var timer = Stopwatch.StartNew();
                for (int t = 0; t < 10; t++)
                {
                    detector.Process(scene.Frame(t), scene.Mode, 100, Epoch().AddMilliseconds(t * 250), options);
                    var hits = detector.GetSnapshot();
                    var complete = scene.Carriers.Length > 0
                        && scene.Carriers.All(carrier => hits.Any(d => Math.Abs(d.FrequencyHz - carrier) <= 500));
                    if (complete && first < 0) first = t;
                    if (t >= 2 && complete) held++;
                    if (complete)
                    {
                        totalError += scene.Carriers.Sum(carrier =>
                            hits.Min(d => Math.Abs(d.FrequencyHz - carrier)));
                        errorFrames++;
                    }
                }
                timer.Stop();
                elapsedMs += timer.Elapsed.TotalMilliseconds / 10;
                if (scene.Carriers.Length > 0)
                {
                    expectedCount++;
                    if (first >= 0) expectedFound++;
                    if (scene.Name.StartsWith("weak", StringComparison.Ordinal) && first >= 0) weakFound++;
                    if (scene.Name.StartsWith("strong", StringComparison.Ordinal) && first >= 0) strongFound++;
                    firstTime += first < 0 ? 2.25 : first * 0.25;
                    hold += held / 8d;
                    error += errorFrames == 0 ? 0 : totalError / (double)(errorFrames * scene.Carriers.Length);
                }
                else if (scene.Interference)
                {
                    interferenceCount++;
                    if (detector.GetSnapshot().Count > 0)
                    {
                        falseScenes++;
                        falseNames.Add(scene.Name);
                    }
                }
            }
            if (exponent == 1 && floor == 0.18)
            {
                baselineWeakFound = weakFound;
                baselineFalseScenes = falseScenes;
            }
            sensitivityResults.Add((exponent, floor, weakFound, strongFound, falseScenes));
            Console.WriteLine($"{exponent:F2}, {floor:F2}: {expectedFound}/{expectedCount}; {falseScenes}/{interferenceCount}; "
                + $"{firstTime / expectedCount:F2}s; {hold / expectedCount:P0}; {error / expectedCount:F0}Hz; "
                + $"{elapsedMs / scenes.Length:F2}ms/frame"
                + (exponent == 1 && floor == 0.18 ? $"; false scenes: {string.Join(", ", falseNames)}" : ""));
        }
        Require(sensitivityResults.All(result => result.StrongFound == 2 && result.FalseScenes <= baselineFalseScenes),
            "The experimental sweep regressed strong stations or increased synthetic interference detections.");
        Require(sensitivityResults.Single(result => result.Exponent == 0.25 && result.Floor == 0.18).WeakFound
            >= baselineWeakFound,
            "The lowest LevelScore exponent reduced weak-emission detection compared with baseline.");
    }

    static FtxSpectrumFrame BroadbandInterferenceFrame(int tick)
        => SsbTestFixtures.BroadbandInterferenceFrame(tick);

    if (temporalOnly)
    {
        TemporalEvidence();
        return;
    }
    ExperimentalSensitivityMatrix();
    foreach (var width in new[] { 2500, 3000, 3500 })
    {
        var detector = new SsbSignalDetector();
        var signal = new Signal(14_201_000, SsbMode.Usb, Level: 20, BandwidthHz: width);
        Feed(detector, SsbMode.Usb, 0, 20, t => Frame(t, signal), options: EdgeOptions(350));
        Require(Math.Abs(Near(detector, signal.Carrier, 250).FrequencyHz - signal.Carrier) <= 250,
            $"carrier offset failed for {width} Hz bandwidth");
        Require(detector.GetSnapshot().Count == 1, "multiple edge maxima created duplicate tracks");
    }

    var leaking = new SsbSignalDetector();
    var strong = new Signal(14_200_000, SsbMode.Usb, Level: 28, BandwidthHz: 3500, LeakageDb: -7);
    Feed(leaking, SsbMode.Usb, 0, 20, t => Frame(t, strong), options: EdgeOptions(), diagnostics: true);
    Near(leaking, strong.Carrier, 250);
    Require(leaking.GetSnapshot().Count == 1, "strong leakage produced duplicate carriers: "
        + string.Join(",", leaking.GetSnapshot().Select(x =>
            $"{x.FrequencyHz}({x.MatchScore:F2},edge{x.EdgeFrequencyHz:F0},band{x.BandStartFrequencyHz:F0}-{x.BandEndFrequencyHz:F0})"))
        + "; " + string.Join(";", leaking.GetProfile()!.Edges!.Select(e =>
            $"{e.EdgeFrequencyHz:F0} score={e.Score:F2} asym={e.AsymmetryDb:F1} edge={e.EdgeContrastDb:F1} trend={e.TrendDb:F1} eligible={e.Eligible}")));

    var close = new SsbSignalDetector();
    Signal[] closeSignals =
    [
        new(14_198_000, SsbMode.Usb, Level: 21, BandwidthHz: 2700),
        new(14_202_500, SsbMode.Usb, Level: 16, BandwidthHz: 2800)
    ];
    Feed(close, SsbMode.Usb, 0, 24, t => Frame(t, closeSignals), options: EdgeOptions(), diagnostics: true);
    Require(close.GetSnapshot().Count == 2, "two distinct neighboring edge bands were merged: "
        + string.Join(";", close.GetProfile()!.Edges!.Select(e =>
            $"{e.EdgeFrequencyHz:F0} score={e.Score:F2} edge={e.EdgeContrastDb:F1} grad={e.GradientDb:F1} "
            + $"snr={e.SignalToNoiseDb:F1} asym={e.AsymmetryDb:F1} occ={e.OccupiedFraction:F2} eligible={e.Eligible} accepted={e.Accepted}"))
        + "; points=" + string.Join(";", close.GetProfile()!.Points.Where(p => p.LocalMaximum)
            .Select(p => $"{p.FrequencyHz} score={p.Shape:F2} eligible={p.Eligible}")));
    foreach (var signal in closeSignals) Near(close, signal.Carrier, 350);
    Require(close.GetSnapshot().Count == 2, "two distinct neighboring edge bands were merged");

    var weakBesideStrong = new SsbSignalDetector();
    Signal[] unequal =
    [
        new(14_196_000, SsbMode.Usb, Level: 28, BandwidthHz: 3000),
        new(14_203_000, SsbMode.Usb, Level: 12, BandwidthHz: 2800)
    ];
    Feed(weakBesideStrong, SsbMode.Usb, 0, 24, t => Frame(t, unequal), options: EdgeOptions());
    Near(weakBesideStrong, unequal[0].Carrier, 300);
    Near(weakBesideStrong, unequal[1].Carrier, 400);
    Require(weakBesideStrong.GetSnapshot().Count == 2, "strong neighbor suppressed a weak transmission");

    var stable = new SsbSignalDetector();
    for (int t = 0; t <= 36; t++)
    {
        var movingSpeech = new Signal(14_200_000 + (t % 3 - 1) * 100, SsbMode.Usb,
            Level: 18, Irregular: true, BandwidthHz: 3000);
        stable.Process(Frame(t, movingSpeech), SsbMode.Usb, 50, Epoch().AddMilliseconds(250 * t), EdgeOptions());
    }
    Require(stable.GetSnapshot().Count == 1
        && Math.Abs(stable.GetSnapshot()[0].FrequencyHz - 14_200_000) <= 200,
        "frequency tracking drifted or created duplicate tracks");

    var cw = new SsbSignalDetector();
    Feed(cw, SsbMode.Usb, 0, 24, t => Frame(t, new Signal(14_200_000, SsbMode.Usb, Cw: true)),
        options: EdgeOptions(), diagnostics: true);
    Require(cw.GetSnapshot().Count == 0, "edge algorithm accepted CW: "
        + string.Join(";", cw.GetSnapshot().Select(x => $"{x.FrequencyHz} {x.MatchScore:F2}"))
        + "; " + string.Join(";", cw.GetProfile()!.Edges!.Select(e =>
            $"{e.EdgeFrequencyHz:F0} score={e.Score:F2} snr={e.SignalToNoiseDb:F1} occ={e.OccupiedFraction:F2} trend={e.TrendDb:F1}")));

    var noise = new SsbSignalDetector();
    Feed(noise, SsbMode.Usb, 0, 24, t => Frame(t), options: EdgeOptions());
    Require(noise.GetSnapshot().Count == 0, "noise was accepted as an edge");

    var displayVariants = new List<IReadOnlyList<SsbDetection>>();
    foreach (var view in Enum.GetValues<SsbDiagnosticView>())
    {
        var detector = new SsbSignalDetector();
        for (int t = 0; t <= 20; t++)
            detector.Process(Frame(t, strong), SsbMode.Usb, 50, Epoch().AddMilliseconds(t * 250),
                EdgeOptions(view: view), diagnostics: true);
        var profile = detector.GetProfile();
        Require(profile?.View == view && profile.Edges?.Any(e => e.Accepted) == true
            && profile.Edges.Any(e => e.BandEndFrequencyHz != e.BandStartFrequencyHz),
            $"diagnostic view {view} omitted accepted edge or estimated band");
        displayVariants.Add(detector.GetSnapshot());
    }
    Require(displayVariants.Skip(1).All(result => result.SequenceEqual(displayVariants[0])),
        "changing diagnostic graph metric altered detections");
}

static void SymmetricUsb()
{
    var symmetric = new SsbSignalDetector();
    Feed(symmetric, SsbMode.Usb, 0, 24, t => Frame(t,
        new Signal(14_200_000, SsbMode.Usb, Level: 22, Symmetric: true)), options: EdgeOptions(), diagnostics: true);
    RequireSymmetricRejection(symmetric.GetSnapshot().Count == 0, "symmetric spectrum was accepted as SSB: "
        + string.Join(";", symmetric.GetSnapshot().Select(x => $"{x.FrequencyHz} {x.MatchScore:F2} edge={x.EdgeFrequencyHz:F0}"))
        + "; " + string.Join(";", symmetric.GetProfile()!.Edges!.Select(e =>
            $"{e.EdgeFrequencyHz:F0} score={e.Score:F2} asym={e.AsymmetryDb:F1} contrast={e.EdgeContrastDb:F1} trend={e.TrendDb:F1} eligible={e.Eligible} accepted={e.Accepted}")));
}

static void SymmetricLsb()
{
    var detector = new SsbSignalDetector();
    Feed(detector, SsbMode.Lsb, 0, 24, t => Frame(t,
        new Signal(14_200_000, SsbMode.Lsb, Level: 22, Symmetric: true)),
        options: EdgeOptions(), diagnostics: true);
    RequireSymmetricRejection(detector.GetSnapshot().Count == 0, "symmetric spectrum was accepted as LSB: "
        + string.Join(", ", detector.GetSnapshot().Select(d => $"{d.FrequencyHz} (edge {d.EdgeFrequencyHz:F0})")));
}

static void LeakageStrengths()
{
    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    foreach (var leak in new[] { -20, -10, -7, -3, -1 })
    foreach (var irregular in new[] { false, true })
    {
        var detector = new SsbSignalDetector();
        var signal = new Signal(14_200_000, mode, Level: 28, BandwidthHz: 3500,
            LeakageDb: leak, Irregular: irregular);
        Feed(detector, mode, 0, 20, t => Frame(t, signal), options: EdgeOptions());
        var detections = detector.GetSnapshot();
        Require(detections.Count == 1 && Math.Abs(detections[0].FrequencyHz - signal.Carrier) <= 250,
            $"missed {mode} with leakage {leak} dB and irregular={irregular}: "
            + string.Join(", ", detections.Select(d => d.FrequencyHz)));
    }
}

static void FrequencyRaster()
{
    Require(SsbSignalDetector.RoundAbsoluteFrequency(14_200_049, 50) == 14_200_050,
        "50 Hz raster rounding is incorrect");
    Require(SsbSignalDetector.RoundAbsoluteFrequency(14_200_149, 200) == 14_200_200,
        "200 Hz raster rounding is incorrect");
    Require(SsbSignalDetector.RoundAbsoluteFrequency(14_200_499, 1000) == 14_200_000,
        "1000 Hz raster rounding is incorrect");
}

static void StabilizationParameters()
{
    Require(new SsbDetectorOptions().CarrierOffsetHz == 0, "internal default carrier offset is not zero");
    var legacyOptions = JsonSerializer.Deserialize<SsbDetectorOptions>(
        "{\"Aggregation\":2,\"Algorithm\":0,\"CarrierOffsetHz\":300}")!;
    Require(legacyOptions.CarrierOffsetHz == 300 && legacyOptions.SuppressionEnabled
        && legacyOptions.DirectionalTrackingEnabled
        && legacyOptions.DirectionalTrackingStrength == 50
        && legacyOptions.MinimumSeparationHz == 0
        && !legacyOptions.ExperimentalSensitivityEnabled && legacyOptions.LevelExponent == 1
        && legacyOptions.MinimumMatchScore == 0.18,
        "legacy recorded options were not preserved with experimental sensitivity disabled");
    Require(SsbSignalDetector.CandidateWidths(2500, 3200).SequenceEqual(new double[] { 2500, 2750, 3000, 3200 }),
        "non-aligned maximum bandwidth was omitted");
    Require(SsbSignalDetector.CandidateWidths(2500, 2500).SequenceEqual(new double[] { 2500 }),
        "equal minimum and maximum bandwidth was duplicated");
    Require(SsbSignalDetector.MeetsAsymmetry(-10, 0, 0, 0, 50)
        && !SsbSignalDetector.MeetsAsymmetry(-10, 0, 2, 0.36, 50),
        "zero asymmetry did not disable both threshold conditions");
    var shape0 = SsbSignalDetector.ShapeScore(0.7, 0.8, 0.6, 0.5, 0, 0.7, 0.9, 0.8, false);
    var shape1 = SsbSignalDetector.ShapeScore(0.7, 0.8, 0.6, 0.5, 1, 0.7, 0.9, 0.8, false);
    Require(shape0 == shape1 && Math.Abs(SsbSignalDetector.ShapeScore(1, 1, 1, 1, 0, 1, 1, 1, false) - 1) < 1e-12,
        "zero asymmetry affected the shape score or its normalization");
    foreach (var ratio in new[] { 0d, 0.1, 0.6, 0.8, 1, 1.02, 1.5, 4 })
    {
        double previous = 0;
        for (int tolerance = 0; tolerance <= 100; tolerance++)
        {
            double value = SsbSignalDetector.LeakagePenalty(ratio, tolerance);
            Require(double.IsFinite(value) && value >= previous && value >= 0.25 && value <= 1,
                $"leakage penalty is non-monotonic for ratio {ratio}, tolerance {tolerance}");
            previous = value;
        }
    }

    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var detector = new SsbSignalDetector();
        var signal = new Signal(14_200_000, mode);
        var options = new SsbDetectorOptions(SuppressionEnabled: false);
        Feed(detector, mode, 0, 16, t => Frame(t, signal), options: options);
        var original = Near(detector, signal.Carrier);
        foreach (var grid in new[] { 50, 100, 200, 500, 1000 })
        {
            var changed = options with { CarrierOffsetHz = 525, FrequencyRasterHz = grid };
            detector.ConfigureOutput(changed);
            var updated = detector.GetSnapshot().Single();
            var expected = SsbSignalDetector.RoundAbsoluteFrequency(original.EstimatedFrequencyHz
                + (mode == SsbMode.Usb ? -525 : 525), grid);
            Require(updated.FrequencyHz == expected && updated.EstimatedFrequencyHz == original.EstimatedFrequencyHz
                && updated.MatchScore == original.MatchScore && updated.BandwidthHz == original.BandwidthHz
                && updated.FirstDetectedUtc == original.FirstDetectedUtc && updated.LastDetectedUtc == original.LastDetectedUtc
                && updated.LastActivityUtc == original.LastActivityUtc,
                $"offset/grid changed classification or did not update immediately: {mode}/{grid}");
        }

        var other = new SsbSignalDetector();
        Feed(other, mode, 0, 16, t => Frame(t, signal),
            options: options with { CarrierOffsetHz = 1000, FrequencyRasterHz = 50 });
        var independent = other.GetSnapshot().Single();
        Require(independent.EstimatedFrequencyHz == original.EstimatedFrequencyHz
            && independent.MatchScore == original.MatchScore && independent.BandwidthHz == original.BandwidthHz,
            "offset or grid changed the DSP classification");

        var negativeOffset = new SsbSignalDetector();
        Feed(negativeOffset, mode, 0, 16, t => Frame(t, signal),
            options: options with { CarrierOffsetHz = -525, FrequencyRasterHz = 50 });
        var negative = negativeOffset.GetSnapshot().Single();
        var expectedNegative = SsbSignalDetector.RoundAbsoluteFrequency(original.EstimatedFrequencyHz
            + (mode == SsbMode.Usb ? 525 : -525), 50);
        Require(negative.FrequencyHz == expectedNegative
            && negative.EstimatedFrequencyHz == original.EstimatedFrequencyHz
            && negative.MatchScore == original.MatchScore && negative.BandwidthHz == original.BandwidthHz,
            $"negative offset changed DSP classification or did not update carrier: {mode}");
    }

    var weak = new Signal(14_200_000, SsbMode.Usb, Level: 5);
    var reclassified = new SsbSignalDetector();
    Feed(reclassified, SsbMode.Usb, 0, 20, t => Frame(t, weak), sensitivity: 100);
    Near(reclassified, weak.Carrier, 600);
    reclassified.Process(Frame(21, weak), SsbMode.Usb, 0, Epoch().AddMilliseconds(21 * 250));
    Require(reclassified.GetSnapshot().Count == 0,
        "a track failing updated classification continued to be renewed by live energy");
}

static void StabilizationHistoryAndActivity()
{
    foreach (var method in Enum.GetValues<SsbAggregationMethod>())
    {
        var actual = SsbSignalDetector.AggregateValid(new byte[] { 10, 0, 180 },
            new[] { true, false, true }, method);
        var expectedAggregate = SsbSignalDetector.Aggregate(new byte[] { 10, 180 }, method);
        Require(Math.Abs(actual - expectedAggregate) < 1e-10,
            $"{method} included missing data in the temporal aggregation");
        Require(double.IsNaN(SsbSignalDetector.AggregateValid(new byte[] { 0 },
            new[] { false }, method)), $"{method} turned missing data into a measurement");
    }
    var signal = new Signal(14_200_000, SsbMode.Usb);
    foreach (double seconds in new[] { 0.5, 5.0 })
    {
        var detector = new SsbSignalDetector();
        var options = new SsbDetectorOptions(HistorySeconds: seconds);
        Feed(detector, SsbMode.Usb, 0, 20, t => Frame(t, signal), options: options);
        Near(detector, signal.Carrier);
    }

    var shifting = new SsbSignalDetector();
    Feed(shifting, SsbMode.Usb, 0, 16, t => Frame(t, signal));
    var first = Near(shifting, signal.Carrier).FirstDetectedUtc;
    for (int t = 17; t <= 36; t++)
    {
        int[] shifts = [47, -47, 140, -140];
        var center = (ulong)(14_200_000 + shifts[(t - 17) % shifts.Length]);
        shifting.Process(MakeFrame(t, center, 48_000, 512, 512, 1, signal),
            SsbMode.Usb, 50, Epoch().AddMilliseconds(250 * t));
        Require(Near(shifting, signal.Carrier).FirstDetectedUtc == first,
            "repeated fractional-bin shifts reset a common-range track");
    }
    var quiet = new SsbSignalDetector();
    for (int t = 0; t < 32; t++)
    {
        var center = (ulong)(14_200_000 + (t % 2 == 0 ? 5000 : -5000));
        quiet.Process(MakeFrame(t, center, 48_000, 512, 512, 1),
            SsbMode.Usb, 50, Epoch().AddMilliseconds(250 * t));
        Require(quiet.GetSnapshot().Count == 0, "missing history created a false RF edge");
    }

    var tracked = new SsbSignalDetector();
    var config = new SsbDetectorOptions(Aggregation: SsbAggregationMethod.Percentile90,
        HistorySeconds: 5, HoldSeconds: 1);
    Feed(tracked, SsbMode.Usb, 0, 20, t => Frame(t, signal), options: config);
    var original = Near(tracked, signal.Carrier);
    for (int t = 21; t <= 23; t++)
    {
        tracked.Process(MakeFrame(t, (ulong)(14_200_000 + (t % 2 == 0 ? 47 : -47)),
            48_000, 512, 512, 1), SsbMode.Usb, 50, Epoch().AddMilliseconds(250 * t), config);
        var held = Near(tracked, signal.Carrier);
        Require(held.FirstDetectedUtc == original.FirstDetectedUtc
            && held.LastActivityUtc == original.LastActivityUtc, "history prolonged activity or replaced the track");
    }
    Feed(tracked, SsbMode.Usb, 24, 24, t => Frame(t, signal), options: config);
    var resumed = Near(tracked, signal.Carrier);
    Require(resumed.FirstDetectedUtc == original.FirstDetectedUtc && resumed.LastActivityUtc > original.LastActivityUtc,
        "short speech pause lost the track or activity did not resume");
    Feed(tracked, SsbMode.Usb, 25, 36, t => Frame(t), options: config);
    Require(tracked.GetSnapshot().Count == 0, "historical P90 energy renewed or recreated an expired track");

    var remapped = new SsbSignalDetector();
    var alternating = Enumerable.Range(0, 512).Select(i => (byte)(i % 2 == 0 ? 60 : 100)).ToArray();
    remapped.Process(Frame(0) with { SpectrumData = alternating }, SsbMode.Usb, 50, Epoch());
    var shiftedFrame = Frame(1) with { CenterFrequencyHz = 14_200_047 };
    remapped.Process(shiftedFrame, SsbMode.Usb, 50, Epoch().AddMilliseconds(250));
    var history = (System.Collections.IList)typeof(SsbSignalDetector)
        .GetField("_history", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(remapped)!;
    var originalSample = history[0]!;
    var originalData = (byte[])originalSample.GetType().GetProperty("Data")!.GetValue(originalSample)!;
    Require(originalData.SequenceEqual(alternating), "remapping changed the original stored history");
    var aligned = (System.Collections.IList)typeof(SsbSignalDetector)
        .GetMethod("RemapHistoryForFrame", BindingFlags.NonPublic | BindingFlags.Instance)!
        .Invoke(remapped, new object[] { shiftedFrame })!;
    var sample = aligned[0]!;
    var valid = (bool[])sample.GetType().GetProperty("Valid")!.GetValue(sample)!;
    var data = (byte[])sample.GetType().GetProperty("Data")!.GetValue(sample)!;
    Require(valid[0] && !valid[511], "remapped sample validity is wrong");
    var fraction = 47 / (48000d / 512);
    var low = Math.Pow(10, (-160 + 60 * 128d / 255) / 10);
    var high = Math.Pow(10, (-160 + 100 * 128d / 255) / 10);
    var expected = (byte)Math.Round((10 * Math.Log10(low * (1 - fraction) + high * fraction) + 160) * 255 / 128);
    Require(data[0] == expected, "fractional-bin remapping did not interpolate linear power");
}

static void StabilizationWorker()
{
    using var worker = new SsbDetectionWorker();
    var signal = new Signal(14_200_000, SsbMode.Usb);
    var options = new SsbDetectorOptions();
    worker.Configure(true, SsbMode.Usb, 50, false, 5000);
    worker.ConfigureDetector(options, false);
    for (int t = 0; t < 18; t++)
    {
        worker.Submit(Frame(t, signal));
        Thread.Sleep(125);
    }
    var original = worker.GetSnapshot().Single();
    worker.ConfigureDetector(options with { CarrierOffsetHz = 500, FrequencyRasterHz = 50 }, false);
    var updated = worker.GetSnapshot().Single();
    Require(updated.FrequencyHz == SsbSignalDetector.RoundAbsoluteFrequency(original.EstimatedFrequencyHz - 500, 50)
        && updated.FirstDetectedUtc == original.FirstDetectedUtc && updated.LastDetectedUtc == original.LastDetectedUtc,
        "worker did not immediately update the existing snapshot");
    worker.Configure(true, SsbMode.Usb, 70, false, 5000);
    worker.ConfigureDetector(options with { HistorySeconds = 4, HoldSeconds = 6, CarrierOffsetHz = 500,
        FrequencyRasterHz = 50 }, false);
    Require(worker.GetSnapshot().Single().FirstDetectedUtc == original.FirstDetectedUtc,
        "live classification or aggregation changes cleared the track");
    for (int t = 18; t < 25; t++)
    {
        worker.Submit(Frame(t, signal));
        Thread.Sleep(125);
    }
    Require(worker.GetSnapshot().Single().FirstDetectedUtc == original.FirstDetectedUtc,
        "live option changes reset the detector on the next frame");
    var detector = (SsbSignalDetector)typeof(SsbDetectionWorker)
        .GetField("_detector", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
    var classificationOptions = typeof(SsbSignalDetector)
        .GetField("_lastClassificationOptions", BindingFlags.NonPublic | BindingFlags.Instance)!;
    foreach (var enabled in new[] { true, false })
    {
        var changed = options with { HistorySeconds = 4, HoldSeconds = 6, CarrierOffsetHz = 500,
            FrequencyRasterHz = 50, AdjacentEmissionDetectionEnabled = enabled };
        worker.ConfigureDetector(changed, true);
        bool Applied()
        {
            var snapshot = worker.GetProfile()?.Snapshot;
            return snapshot is not null && snapshot.Options.AdjacentEmissionDetectionEnabled == enabled
                && (enabled || snapshot.Candidates.All(c => !c.Components.ContainsKey("RegionWidthHz")));
        }
        for (int t = 0; t < 20 && !Applied(); t++)
        {
            worker.Submit(Frame(30 + t, signal));
            Thread.Sleep(300);
        }
        Require(Applied()
            && ((SsbDetectorOptions)classificationOptions.GetValue(detector)!).AdjacentEmissionDetectionEnabled == enabled,
            $"worker did not apply contextual classification={enabled} on a fresh analysis");
    }
}

static void StabilizationWorkerTransmitTransitions()
{
    const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    using var worker = new SsbDetectionWorker();
    var type = typeof(SsbDetectionWorker);
    var detectorType = typeof(SsbSignalDetector);
    var gate = type.GetField("_gate", privateInstance)!.GetValue(worker)!;
    var detector = (SsbSignalDetector)type.GetField("_detector", privateInstance)!.GetValue(worker)!;
    var pending = type.GetField("_pending", privateInstance)!;
    var running = type.GetField("_running", privateInstance)!;
    var generation = type.GetField("_generation", privateInstance)!;
    var revision = type.GetField("_settingsRevision", privateInstance)!;
    var lastFrame = type.GetField("_lastFrameTimestamp", privateInstance)!;
    var lastSample = detectorType.GetField("_lastSample", privateInstance)!;
    var lastAnalysis = detectorType.GetField("_lastAnalysis", privateInstance)!;
    var lastTime = detectorType.GetField("_lastTime", privateInstance)!;
    var history = detectorType.GetField("_history", privateInstance)!;
    var processFrame = type.GetMethod("ProcessFrame", privateInstance)!;
    var signal = new Signal(14_200_000, SsbMode.Usb);
    var options = new SsbDetectorOptions();
    void Configure(bool transmitting) => worker.Configure(true, SsbMode.Usb, 50, transmitting, 5000);
    void WaitIdle() => Require(SpinWait.SpinUntil(() =>
    {
        lock (gate) return !(bool)running.GetValue(worker)!;
    }, TimeSpan.FromSeconds(5)), "SSB worker did not become idle");
    void PopulateDetector()
    {
        var start = DateTime.UtcNow.AddSeconds(-4.5);
        for (var i = 0; i <= 16; i++)
            detector.Process(Frame(i, signal), SsbMode.Usb, 50, start.AddMilliseconds(i * 250), options, true);
        Require(detector.GetSnapshot().Count == 1, "failed to prepare a tracked RX signal");
    }

    Configure(false);
    worker.ConfigureDetector(options, true);
    WaitIdle();
    PopulateDetector();
    type.GetField("_geometry", privateInstance)!.SetValue(worker, (1u, 48000u, (ushort)512, 512));
    type.GetField("_workerGeneration", privateInstance)!.SetValue(worker, generation.GetValue(worker));
    lastFrame.SetValue(worker, Stopwatch.GetTimestamp());
    worker.Submit(Frame(17, signal));
    WaitIdle();
    var initial = worker.GetSnapshot().Single();
    var internalTrack = detector.GetSnapshot().Single();
    var historyCount = ((System.Collections.ICollection)history.GetValue(detector)!).Count;
    Require(worker.FindNext(14_199_000, true, '2') is not null && worker.GetProfile() is not null,
        "fresh RX results were not available to SEEK and diagnostics");

    long oldGeneration;
    long oldRevision;
    lock (gate)
    {
        worker.Submit(Frame(18, signal));
        Require(pending.GetValue(worker) is not null, "RX frame was not queued");
        oldGeneration = (long)generation.GetValue(worker)!;
        oldRevision = (long)revision.GetValue(worker)!;
        Configure(true);
        Require(pending.GetValue(worker) is null && worker.GetSnapshot().Count == 0
            && worker.FindNext(14_199_000, true, '2') is null && worker.GetProfile() is null,
            "TX did not discard pending RX and hide all results");
        worker.Submit(Frame(19, signal));
        Require(pending.GetValue(worker) is null
            && ((System.Collections.ICollection)history.GetValue(detector)!).Count == historyCount
            && detector.GetSnapshot().Single() == internalTrack,
            "TX processed a frame or discarded detector history");
        for (var i = 0; i < 4; i++)
        {
            Configure(false);
            Require(worker.GetSnapshot().Count == 0 && worker.FindNext(14_199_000, true, '2') is null,
                "rapid RX transition exposed pre-TX results");
            Configure(true);
        }
        Configure(false);
        worker.Submit(Frame(20, signal) with { FrequencyTrusted = false });
        Require(worker.GetSnapshot().Count == 0 && pending.GetValue(worker) is null,
            "untrusted RX data exposed pre-TX results");
        lastSample.SetValue(detector, DateTime.UtcNow.AddHours(1));
        worker.Submit(Frame(21, signal));
    }
    WaitIdle();
    Require(worker.GetSnapshot().Count == 0 && worker.FindNext(14_199_000, true, '2') is null,
        "an RX frame skipped by the detector exposed old results");
    worker.Submit(Frame(22, signal) with { CenterFrequencyHz = 0 });
    WaitIdle();
    Require(worker.GetSnapshot().Count == 0 && worker.FindNext(14_199_000, true, '2') is null,
        "an invalid RX frame exposed old results");
    var processedTime = lastTime.GetValue(detector);
    processFrame.Invoke(worker, new object[] { Frame(23, signal), SsbMode.Usb, 50, oldGeneration, oldRevision, options, true });
    Require(Equals(processedTime, lastTime.GetValue(detector)) && worker.GetSnapshot().Count == 0,
        "a late pre-TX frame was processed or published after RX resumed");

    lastSample.SetValue(detector, DateTime.UtcNow.AddSeconds(-1));
    lastAnalysis.SetValue(detector, DateTime.UtcNow.AddSeconds(-1));
    worker.Submit(Frame(24, signal));
    WaitIdle();
    Require(worker.GetSnapshot().Single().FirstDetectedUtc == initial.FirstDetectedUtc
        && worker.FindNext(14_199_000, true, '2') is not null,
        "fresh RX analysis did not restore the preserved track and SEEK");

    var detectorGate = detectorType.GetField("_gate", privateInstance)!.GetValue(detector)!;
    using var transitionStarted = new ManualResetEventSlim();
    Task? transition = null;
    Monitor.Enter(detectorGate);
    try
    {
        worker.Submit(Frame(25, signal));
        Require(SpinWait.SpinUntil(() =>
        {
            lock (gate) return pending.GetValue(worker) is null && (bool)running.GetValue(worker)!;
        }, TimeSpan.FromSeconds(5)), "worker did not begin its RX analysis");
        transition = Task.Factory.StartNew(() =>
        {
            transitionStarted.Set();
            Configure(true);
        }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        Require(transitionStarted.Wait(TimeSpan.FromSeconds(5)) && transition.Wait(TimeSpan.FromSeconds(5)),
            "TX transition blocked on the in-flight analysis");
        Require(worker.GetSnapshot().Count == 0 && worker.GetProfile() is null,
            "TX exposed an in-flight RX result");
    }
    finally
    {
        Monitor.Exit(detectorGate);
    }
    Require(transition!.Wait(TimeSpan.FromSeconds(5)) && worker.GetSnapshot().Count == 0
        && worker.FindNext(14_199_000, true, '2') is null,
        "an in-flight result remained visible after the TX transition");
    Configure(false);
    Require(worker.GetSnapshot().Count == 0, "RX exposed an in-flight pre-TX result");
    WaitIdle();

    lock (gate)
    {
        Configure(true);
        lastFrame.SetValue(worker, Stopwatch.GetTimestamp() - Stopwatch.Frequency * 6);
        Configure(false);
        var before = (long)generation.GetValue(worker)!;
        worker.Submit(Frame(26, signal));
        Require((long)generation.GetValue(worker)! > before && worker.GetSnapshot().Count == 0,
            "RX after a long TX did not invalidate the old generation");
    }
    WaitIdle();
    Require(detector.GetSnapshot().Count == 0 && worker.FindNext(14_199_000, true, '2') is null,
        "a timed-out TX retained old tracks");
    lock (gate)
    {
        PopulateDetector();
        worker.Submit(Frame(27, signal));
    }
    WaitIdle();
    Require(worker.GetSnapshot().Count == 1 && worker.FindNext(14_199_000, true, '2') is not null,
        "detection and SEEK did not recover after the timeout reset");
}

static void StabilizationSuppressionAndSeek()
{
    var competing = new[]
    {
        (Index: 0, Edge: 14_200_000d, Score: 0.80, Tracked: true),
        (Index: 1, Edge: 14_201_000d, Score: 0.81, Tracked: false),
        (Index: 2, Edge: 14_202_500d, Score: 0.70, Tracked: false)
    };
    var selected = SsbSignalDetector.SelectBySeparation(competing, 2500);
    Require(selected.SequenceEqual(new[] { 0, 2 })
        && SsbSignalDetector.SelectBySeparation(competing.Reverse(), 2500).SequenceEqual(selected),
        "candidate suppression was unstable, direction-dependent or rejected exact separation");
    competing[1].Score = 0.83;
    Require(SsbSignalDetector.SelectBySeparation(competing, 2500)[0] == 1,
        "suppression retained a substantially worse existing estimate");

    static SsbDetection Track(long edge, double quality) => new(edge, SsbMode.Usb, quality, 10, 2500, Epoch(), Epoch())
    {
        EdgeFrequencyHz = edge, EstimatedFrequencyHz = edge, LastActivityUtc = Epoch()
    };
    var detector = new SsbSignalDetector();
    var tracks = (List<SsbDetection>)typeof(SsbSignalDetector)
        .GetField("_detections", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(detector)!;
    tracks.AddRange(new[] { Track(14_200_000, 0.9), Track(14_202_000, 0.5), Track(14_202_500, 0.8) });
    detector.ConfigureOutput(new SsbDetectorOptions(SuppressionEnabled: false));
    Require(detector.GetSnapshot().Count == 3, "disabled suppression removed tracks");
    detector.ConfigureOutput(new SsbDetectorOptions(SuppressionEnabled: true, MinimumSeparationHz: 0));
    var remaining = detector.GetSnapshot();
    Require(remaining.Select(x => x.EstimatedFrequencyHz).SequenceEqual(new double[] { 14_200_000, 14_202_500 }),
        "automatic suppression failed to remove a held duplicate or rejected exact minimum separation");

    foreach (var grid in new[] { 50, 100, 200, 500, 1000 })
    {
        var duplicate = new SsbSignalDetector();
        var list = (List<SsbDetection>)typeof(SsbSignalDetector)
            .GetField("_detections", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(duplicate)!;
        list.Add(Track(14_200_001, 0.8));
        list.Add(Track(14_200_002, 0.7));
        duplicate.ConfigureOutput(new SsbDetectorOptions(FrequencyRasterHz: grid, SuppressionEnabled: false));
        Require(duplicate.GetSnapshot().Count == 1, $"duplicate rounded output with grid {grid}");
    }

    var targets = new[] { Track(14_200_000, 0.9), Track(14_200_100, 0.8), Track(14_200_200, 0.7) };
    Require(SsbDetectionWorker.FindNext(targets, 14_200_000, true, '2', 100) == 14_200_100
        && SsbDetectionWorker.FindNext(targets, 14_200_200, false, '2', 100) == 14_200_100
        && SsbDetectionWorker.FindNext(targets, 14_200_020, true, '2', 100) == 14_200_100,
        "SEEK skipped a nearby independent target or selected the current target");

    var separate = new SsbSignalDetector();
    Signal[] independent =
    [
        new(14_197_500, SsbMode.Usb, Level: 20, BandwidthHz: 2500),
        new(14_202_000, SsbMode.Usb, Level: 20, BandwidthHz: 2500)
    ];
    Feed(separate, SsbMode.Usb, 0, 24, t => Frame(t, independent), options: EdgeOptions());
    Require(separate.GetSnapshot().Count == 2, "symmetric-band rejection suppressed independent similar stations");
    foreach (var signal in independent)
        Near(separate, signal.Carrier, 400);
}

static void StabilizationDirectionalModes()
{
    foreach (var sideband in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var direction = sideband == SsbMode.Usb ? 1 : -1;
        var signal = new Signal(14_200_000, sideband, Level: 22);
        var shifted = signal with { Carrier = signal.Carrier + direction * 300 };
        var temporal = new SsbTemporalOptions(SsbTemporalMode.AdditionalDetections, 3, 500, 50, 20,
            SsbAggregationMethod.Percentile75, 500, 2, 0.4);
        var results = new Dictionary<SsbDirectionalTrackingMode, (SsbDetection Edge, SsbDetection Temporal, bool Energy)>();
        foreach (var mode in Enum.GetValues<SsbDirectionalTrackingMode>())
        {
            var options = new SsbDetectorOptions(HistorySeconds: 0.5, HoldSeconds: 2,
                DirectionalTrackingEnabled: mode is SsbDirectionalTrackingMode.EdgeShape or SsbDirectionalTrackingMode.Both,
                DirectionalTrackingStrength: 100)
            {
                DirectionalTrackingMode = mode,
                DirectionalTrackingEnergyAdaptation = 50,
                Temporal = temporal
            };
            var edge = new SsbSignalDetector();
            var analyzer = new SsbTemporalAnalyzer();
            analyzer.Configure(temporal, true, sideband, options, 50, 2000);
            var energy = false;
            for (var i = 0; i <= 160; i++)
            {
                var now = Epoch().AddMilliseconds(i * 50);
                var frame = Frame(i, i < 100 ? signal : shifted);
                edge.Process(frame, sideband, 50, now, options, true);
                analyzer.Observe(frame, now, false);
                analyzer.ProcessReadyWindows();
                foreach (var candidate in analyzer.GetDiagnosticsSnapshot().Candidates)
                {
                    if (candidate.TrackAfter?.DirectionalEnergy is not { } measurement)
                        continue;
                    var expected = SsbSignalDetector.DirectionalStrengths(100, 50, measurement.DeltaEnergyDb);
                    Require(Math.Abs(measurement.InwardStrength - expected.Inward) < 1e-8
                        && Math.Abs(measurement.OutwardStrength - expected.Outward) < 1e-8
                        && measurement.ThresholdDb == 10
                        && candidate.StabilizationReason is not null,
                        $"{sideband}/{mode}: temporal energy diagnostics or adaptation are incorrect");
                    energy = true;
                }
            }
            var edgeDetection = edge.GetSnapshot().Single();
            var temporalDetection = analyzer.GetDetections().Single();
            foreach (var combination in new[] { SsbDetectionCombination.And, SsbDetectionCombination.Or })
            {
                var combined = SsbDetectionCombiner.Combine([edgeDetection], [temporalDetection], [],
                    options with { Temporal = temporal with { Combination = combination, MatchToleranceHz = 1000 } },
                    Epoch().AddMilliseconds(160 * 50));
                Require(combined.Matches.Any(match => match.Matched
                    && match.EdgeShapeHz == edgeDetection.EstimatedFrequencyHz
                    && match.TemporalHz == temporalDetection.EstimatedFrequencyHz),
                    $"{sideband}/{mode}/{combination}: fusion did not receive both independent carriers");
            }
            results.Add(mode, (edgeDetection, temporalDetection, energy));
        }
        var off = results[SsbDirectionalTrackingMode.Disabled];
        var edgeOnly = results[SsbDirectionalTrackingMode.EdgeShape];
        var temporalOnly = results[SsbDirectionalTrackingMode.Temporal];
        var both = results[SsbDirectionalTrackingMode.Both];
        Require(off.Edge.EstimatedFrequencyHz == temporalOnly.Edge.EstimatedFrequencyHz
            && edgeOnly.Edge.EstimatedFrequencyHz == both.Edge.EstimatedFrequencyHz,
            $"{sideband}: temporal stabilization altered Edge & Shape");
        Require(off.Temporal.EstimatedFrequencyHz == edgeOnly.Temporal.EstimatedFrequencyHz
            && temporalOnly.Temporal.EstimatedFrequencyHz == both.Temporal.EstimatedFrequencyHz,
            $"{sideband}: Edge & Shape stabilization altered temporal tracking");
        Require(!off.Energy && !edgeOnly.Energy && temporalOnly.Energy && both.Energy,
            $"{sideband}: temporal energy diagnostics do not follow the four selected modes");
        Require(Math.Abs(off.Temporal.EstimatedFrequencyHz - temporalOnly.Temporal.EstimatedFrequencyHz) > 1,
            $"{sideband}: temporal stabilization did not affect the temporal carrier");
    }
}

static void StabilizationDirectionalTracking()
{
    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var direction = mode == SsbMode.Usb ? 1 : -1;
        var options = new SsbDetectorOptions(HistorySeconds: 0.5, HoldSeconds: 1,
            FrequencyRasterHz: 50, CarrierOffsetHz: 400);
        var stable = new SsbSignalDetector();
        var legacy = new SsbSignalDetector();
        var original = new Signal(14_200_000, mode, Level: 22);
        var inward = original with { Carrier = original.Carrier + direction * 500 };
        Feed(stable, mode, 0, 20, t => Frame(t, original), options: options);
        Feed(legacy, mode, 0, 20, t => Frame(t, original),
            options: options with { DirectionalTrackingEnabled = false });
        var before = stable.GetSnapshot().Single();
        for (int t = 21; t <= 23; t++)
        {
            stable.Process(Frame(t, inward), mode, 50, Epoch().AddMilliseconds(250 * t), options, true);
            legacy.Process(Frame(t, inward), mode, 50, Epoch().AddMilliseconds(250 * t),
                options with { DirectionalTrackingEnabled = false }, true);
        }
        var after = stable.GetSnapshot().Single();
        var legacyAfter = legacy.GetSnapshot().Single();
        Require(after.FirstDetectedUtc == before.FirstDetectedUtc
            && after.LastActivityUtc > before.LastActivityUtc
            && after.EdgeConfirmation is not null
            && Math.Abs(after.EstimatedFrequencyHz - before.EstimatedFrequencyHz) < 1
            && Math.Abs(legacyAfter.EstimatedFrequencyHz - before.EstimatedFrequencyHz) > 10,
            $"{mode} transient inward edge was not held while legacy tracking moved: "
            + $"{before.EstimatedFrequencyHz:F1} -> {after.EstimatedFrequencyHz:F1}, legacy {legacyAfter.EstimatedFrequencyHz:F1}");
        Feed(stable, mode, 24, 40, t => Frame(t, inward), options: options);
        var corrected = stable.GetSnapshot().Single();
        Require((corrected.EstimatedFrequencyHz - before.EstimatedFrequencyHz) * direction > 100
            && corrected.FirstDetectedUtc == before.FirstDetectedUtc,
            $"{mode} sustained inward change did not correct the existing track: {corrected.EstimatedFrequencyHz:F1}");

        var interrupted = new SsbSignalDetector();
        Feed(interrupted, mode, 0, 20, t => Frame(t, original), options: options);
        Feed(interrupted, mode, 21, 23, t => Frame(t, inward), options: options);
        Require(interrupted.GetSnapshot().Single().EdgeConfirmation is not null,
            $"{mode} did not start an inward confirmation");
        Feed(interrupted, mode, 24, 30, t => Frame(t, original), options: options);
        var resetBefore = interrupted.GetSnapshot().Single();
        Feed(interrupted, mode, 31, 33, t => Frame(t, inward), options: options);
        var resetAfter = interrupted.GetSnapshot().Single();
        Require(resetAfter.EdgeConfirmation is not null
            && Math.Abs(resetAfter.EstimatedFrequencyHz - resetBefore.EstimatedFrequencyHz) < 1,
            $"{mode} reused interrupted confirmations");
        var disabled = options with { DirectionalTrackingEnabled = false };
        interrupted.ConfigureOutput(disabled);
        Require(interrupted.GetSnapshot().Single().EdgeConfirmation is null,
            $"{mode} disabling stabilization retained pending evidence");
        Feed(interrupted, mode, 34, 34, t => Frame(t, inward), options: disabled);
        Require((interrupted.GetSnapshot().Single().EstimatedFrequencyHz - resetAfter.EstimatedFrequencyHz) * direction > 10,
            $"{mode} disabling stabilization did not immediately restore legacy tracking");

        var outward = original with { Carrier = original.Carrier - direction * 500 };
        var preferred = new SsbSignalDetector();
        Feed(preferred, mode, 0, 20, t => Frame(t, original), options: options);
        var first = preferred.GetSnapshot().Single();
        Feed(preferred, mode, 21, 23, t => Frame(t, outward), options: options);
        var moved = preferred.GetSnapshot().Single();
        Require((moved.EstimatedFrequencyHz - first.EstimatedFrequencyHz) * direction < -10,
            $"{mode} preferred correction was unexpectedly delayed: {first.EstimatedFrequencyHz:F1} -> {moved.EstimatedFrequencyHz:F1}");

        var noDrift = new SsbSignalDetector();
        Feed(noDrift, mode, 0, 20, t => Frame(t, original), options: options);
        var initial = noDrift.GetSnapshot().Single();
        Feed(noDrift, mode, 21, 100, t => Frame(t, original), options: options);
        var final = noDrift.GetSnapshot().Single();
        Require(Math.Abs(final.EstimatedFrequencyHz - initial.EstimatedFrequencyHz) <= 150
            && final.FirstDetectedUtc == initial.FirstDetectedUtc,
            $"{mode} stationary transmission drifted outward: {initial.EstimatedFrequencyHz:F1} -> {final.EstimatedFrequencyHz:F1}");
        Require(final.FrequencyHz == SsbSignalDetector.RoundAbsoluteFrequency(final.EstimatedFrequencyHz
            + (mode == SsbMode.Usb ? -options.CarrierOffsetHz : options.CarrierOffsetHz), options.FrequencyRasterHz),
            $"{mode} tracking did not precede the output offset and raster");

        var distant = new SsbSignalDetector();
        Feed(distant, mode, 0, 20, t => Frame(t, original), options: options);
        var distantBefore = distant.GetSnapshot().Single();
        var farOutward = original with { Carrier = original.Carrier - direction * 1400 };
        Feed(distant, mode, 21, 25, t => Frame(t, farOutward), options: options, diagnostics: true);
        var distantAfter = distant.GetSnapshot().Single();
        Require(distant.GetProfile()!.Edges!.Any(e => e.Accepted
                && (e.EdgeFrequencyHz - distantBefore.EstimatedFrequencyHz) * direction < -1000)
            && Math.Abs(distantAfter.EstimatedFrequencyHz - distantBefore.EstimatedFrequencyHz) < 1
            && distantAfter.FirstDetectedUtc == distantBefore.FirstDetectedUtc,
            $"{mode} NMS proximity alone allowed an unrelated outward jump");

        var overlap = new SsbSignalDetector();
        var longHistory = options with { HistorySeconds = 3, HoldSeconds = 5 };
        Feed(overlap, mode, 0, 30, t => Frame(t, original), options: longHistory);
        var historyBefore = overlap.GetSnapshot().Single();
        var sawOverlappingConfirmations = false;
        for (int t = 31; t <= 54; t++)
        {
            overlap.Process(Frame(t, inward), mode, 50, Epoch().AddMilliseconds(250 * t), longHistory);
            var current = overlap.GetSnapshot().Single();
            if (current.EdgeConfirmation is { Count: >= 3 } pending
                && pending.LastUtc - pending.FirstUtc < TimeSpan.FromSeconds(1.5))
            {
                sawOverlappingConfirmations = true;
                Require(Math.Abs(current.EstimatedFrequencyHz - historyBefore.EstimatedFrequencyHz) < 1,
                    $"{mode} overlapping history was counted as independent confirmation");
            }
        }
        Require(sawOverlappingConfirmations
            && (overlap.GetSnapshot().Single().EstimatedFrequencyHz - historyBefore.EstimatedFrequencyHz) * direction > 50,
            $"{mode} did not confirm a persistent change after the history-aware delay");

        var competingEdge = new SsbSignalDetector();
        Feed(competingEdge, mode, 0, 20, t => Frame(t, original), options: options);
        var heldBefore = competingEdge.GetSnapshot().Single();
        var innerPeak = inward with { Level = 28 };
        Feed(competingEdge, mode, 21, 40, t => Frame(t, original, innerPeak), options: options, diagnostics: true);
        var heldAfter = competingEdge.GetSnapshot().Single();
        var profile = competingEdge.GetProfile()!;
        var oldFit = profile.Points.MinBy(p => Math.Abs(p.FrequencyHz - heldBefore.EstimatedFrequencyHz));
        var chosen = profile.Edges!.Where(e => e.Accepted).OrderBy(e => Math.Abs(e.EdgeFrequencyHz - heldBefore.EstimatedFrequencyHz))
            .First();
        Require(oldFit.Eligible && (chosen.EdgeFrequencyHz - heldBefore.EstimatedFrequencyHz) * direction > 100
            && Math.Abs(heldAfter.EstimatedFrequencyHz - heldBefore.EstimatedFrequencyHz) < 10
            && heldAfter.FirstDetectedUtc == heldBefore.FirstDetectedUtc
            && heldAfter.LastActivityUtc > heldBefore.LastActivityUtc,
            $"{mode} credible edge was not retained during an interior maximum: "
            + $"old={heldBefore.EstimatedFrequencyHz:F1}, new={heldAfter.EstimatedFrequencyHz:F1}, "
            + $"old fit={oldFit.Eligible}/{oldFit.Shape:F2}, peak={chosen.EdgeFrequencyHz:F0}/{chosen.Score:F2}");

        var neighbors = new SsbSignalDetector();
        var other = original with { Carrier = original.Carrier + direction * 6000, Level = 18 };
        Feed(neighbors, mode, 0, 20, t => Frame(t, original, other), options: options);
        var originalTrack = Near(neighbors, original.Carrier, 1000);
        Feed(neighbors, mode, 21, 40, t => Frame(t, original, innerPeak, other), options: options, diagnostics: true);
        var targets = neighbors.GetSnapshot();
        Require(targets.Count == 2 && Near(neighbors, original.Carrier, 1000).FirstDetectedUtc == originalTrack.FirstDetectedUtc,
            $"{mode} NMS lost or duplicated a track while rejecting an interior edge");
        var left = targets[0].FrequencyHz;
        var right = targets[1].FrequencyHz;
        var modeCode = mode == SsbMode.Usb ? '2' : '1';
        Require(SsbDetectionWorker.FindNext(targets, left, true, modeCode, options.FrequencyRasterHz) == right
            && SsbDetectionWorker.FindNext(targets, right, false, modeCode, options.FrequencyRasterHz) == left,
            $"{mode} SEEK did not navigate both stabilized neighboring transmissions");
    }
}

static void StabilizationDirectionalStrength()
{
    foreach (var invalid in new[] { -1, 101 })
    {
        var rejected = false;
        try
        {
            new SsbSignalDetector().Process(Frame(0), SsbMode.Usb, 50, Epoch(),
                new SsbDetectorOptions(DirectionalTrackingStrength: invalid));
        }
        catch (ArgumentOutOfRangeException) { rejected = true; }
        Require(rejected, $"out-of-range directional strength {invalid} was accepted");
    }
    var levels = new (int Strength, int Confirmations, double Margin)[]
    {
        (0, 0, 0), (25, 2, 0.04), (50, 3, 0.08), (75, 4, 0.12), (100, 5, 0.16)
    };
    foreach (var (strength, confirmations, margin) in levels)
    {
        Require(SsbSignalDetector.DirectionalConfirmations(strength) == confirmations
            && Math.Abs(SsbSignalDetector.DirectionalScoreImprovement(strength) - margin) < 1e-10,
            $"incorrect directional characteristic at {strength}");
        if (strength > 0)
        {
            Require(!SsbSignalDetector.HasDirectionalEvidence(true, true, 0.5, 0.5 + margin - 0.001, strength)
                && SsbSignalDetector.HasDirectionalEvidence(true, true, 0.5, 0.5 + margin + 0.001, strength)
                && SsbSignalDetector.HasDirectionalEvidence(true, false, 0.9, 0.5, strength)
                && !SsbSignalDetector.HasDirectionalEvidence(false, false, 0.9, 0.5, strength),
                $"incorrect directional evidence at {strength}");
        }
    }
    for (int strength = 5; strength <= 100; strength += 5)
        Require(SsbSignalDetector.DirectionalConfirmations(strength) >= SsbSignalDetector.DirectionalConfirmations(strength - 5)
            && SsbSignalDetector.DirectionalScoreImprovement(strength) > SsbSignalDetector.DirectionalScoreImprovement(strength - 5),
            $"directional characteristic is not monotonic at {strength}");

    using (var worker = new SsbDetectionWorker())
    {
        var detector = (SsbSignalDetector)typeof(SsbDetectionWorker)
            .GetField("_detector", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(worker)!;
        var tracks = (List<SsbDetection>)typeof(SsbSignalDetector)
            .GetField("_detections", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(detector)!;
        tracks.Add(new SsbDetection(14_200_000, SsbMode.Usb, 0.8, 10, 2500, Epoch(), Epoch())
        {
            EstimatedFrequencyHz = 14_200_000, EdgeFrequencyHz = 14_200_000, LastActivityUtc = Epoch()
        });
        worker.ConfigureDetector(new SsbDetectorOptions(DirectionalTrackingStrength: 100), false);
        Require(detector.GetSnapshot().Count == 1,
            "changing only strength expired a track during worker reconfiguration");
    }

    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var direction = mode == SsbMode.Usb ? 1 : -1;
        var original = new Signal(14_200_000, mode, Level: 22);
        var inward = original with { Carrier = original.Carrier + direction * 500 };
        var outward = original with { Carrier = original.Carrier - direction * 500 };
        var options = new SsbDetectorOptions(HistorySeconds: 0.5, HoldSeconds: 1);
        double? preferredFrequency = null;
        SsbDiagnosticProfile? firstProfile = null;
        foreach (var (strength, confirmations, _) in levels)
        {
            var config = options with { DirectionalTrackingStrength = strength };
            var detector = new SsbSignalDetector();
            Feed(detector, mode, 0, 3, t => Frame(t, original), options: config, diagnostics: true);
            var profile = detector.GetProfile()!;
            firstProfile ??= profile;
            Require(profile.Points.SequenceEqual(firstProfile.Points)
                && profile.Edges!.SequenceEqual(firstProfile.Edges!),
                $"{mode} strength changed classification or NMS for a new transmission");
            Feed(detector, mode, 4, 20, t => Frame(t, original), options: config);
            var before = detector.GetSnapshot().Single();
            SsbDetection? firstCorrection = null;
            for (int t = 21; t <= 40; t++)
            {
                detector.Process(Frame(t, inward), mode, 50, Epoch().AddMilliseconds(250 * t), config);
                var current = detector.GetSnapshot().Single();
                if ((current.EstimatedFrequencyHz - before.EstimatedFrequencyHz) * direction > 1)
                {
                    firstCorrection = current;
                    break;
                }
            }
            Require(firstCorrection is not null && firstCorrection.FirstDetectedUtc == before.FirstDetectedUtc
                && (strength == 0 ? firstCorrection.EdgeConfirmation is null
                    : firstCorrection.EdgeConfirmation?.Count == confirmations),
                $"{mode} strength {strength} did not accept sustained inward correction after {confirmations} confirmations: "
                + $"{firstCorrection?.EdgeConfirmation?.Count}");

            var preferred = new SsbSignalDetector();
            Feed(preferred, mode, 0, 20, t => Frame(t, original), options: options);
            Feed(preferred, mode, 21, 22, t => Frame(t, outward), options: options);
            var beforePreferred = preferred.GetSnapshot().Single();
            Feed(preferred, mode, 23, 23, t => Frame(t, outward), options: config);
            var preferredTrack = preferred.GetSnapshot().Single();
            preferredFrequency ??= preferredTrack.EstimatedFrequencyHz;
            Require((preferredTrack.EstimatedFrequencyHz - beforePreferred.EstimatedFrequencyHz) * direction < -1
                && Math.Abs(preferredTrack.EstimatedFrequencyHz - preferredFrequency.Value) < 0.001,
                $"{mode} preferred correction changed with strength {strength}");
        }

        var zero = new SsbSignalDetector();
        var disabled = new SsbSignalDetector();
        var zeroOptions = options with { DirectionalTrackingStrength = 0 };
        var disabledOptions = options with { DirectionalTrackingEnabled = false };
        Feed(zero, mode, 0, 20, t => Frame(t, original), options: zeroOptions);
        Feed(disabled, mode, 0, 20, t => Frame(t, original), options: disabledOptions);
        Feed(zero, mode, 21, 30, t => Frame(t, inward), options: zeroOptions);
        Feed(disabled, mode, 21, 30, t => Frame(t, inward), options: disabledOptions);
        Require(zero.GetSnapshot().SequenceEqual(disabled.GetSnapshot()),
            $"{mode} strength zero did not exactly match disabled stabilization");

        var zeroFar = new SsbSignalDetector();
        var disabledFar = new SsbSignalDetector();
        Feed(zeroFar, mode, 0, 20, t => Frame(t, original), options: zeroOptions);
        Feed(disabledFar, mode, 0, 20, t => Frame(t, original), options: disabledOptions);
        var zeroBefore = zeroFar.GetSnapshot().Single();
        var farOutward = original with { Carrier = original.Carrier - direction * 1400 };
        Feed(zeroFar, mode, 21, 25, t => Frame(t, farOutward), options: zeroOptions);
        Feed(disabledFar, mode, 21, 25, t => Frame(t, farOutward), options: disabledOptions);
        Require(zeroFar.GetSnapshot().SequenceEqual(disabledFar.GetSnapshot())
            && Math.Abs(zeroFar.GetSnapshot().Single().EstimatedFrequencyHz
                - zeroBefore.EstimatedFrequencyHz) > 100,
            $"{mode} strength zero must follow disabled tracking, including candidates farther than SameTransmission; "
            + "the former hold expectation contradicted zero-strength equivalence");

        var weaker = new SsbSignalDetector();
        var strongerMargin = new SsbSignalDetector();
        Feed(weaker, mode, 0, 20, t => Frame(t, original), options: options);
        Feed(strongerMargin, mode, 0, 20, t => Frame(t, original), options: options);
        var credibleEdge = weaker.GetSnapshot().Single();
        var innerPeak = inward with { Level = 28 };
        Feed(weaker, mode, 21, 40, t => Frame(t, original, innerPeak),
            options: options with { DirectionalTrackingStrength = 25 });
        Feed(strongerMargin, mode, 21, 40, t => Frame(t, original, innerPeak),
            options: options with { DirectionalTrackingStrength = 100 });
        Require((weaker.GetSnapshot().Single().EstimatedFrequencyHz - credibleEdge.EstimatedFrequencyHz) * direction > 10
            && Math.Abs(strongerMargin.GetSnapshot().Single().EstimatedFrequencyHz - credibleEdge.EstimatedFrequencyHz) < 1,
            $"{mode} score margin did not affect a competing credible edge");

        var live = new SsbSignalDetector();
        Feed(live, mode, 0, 20, t => Frame(t, original), options: options);
        Feed(live, mode, 21, 23, t => Frame(t, inward), options: options);
        var pending = live.GetSnapshot().Single();
        Require(pending.EdgeConfirmation is not null, $"{mode} did not prepare pending evidence");
        var history = (System.Collections.IList)typeof(SsbSignalDetector)
            .GetField("_history", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(live)!;
        var firstSample = history[0];
        var count = history.Count;
        var stronger = options with { DirectionalTrackingStrength = 100 };
        live.ConfigureOutput(stronger);
        var held = live.GetSnapshot().Single();
        Require(held.EdgeConfirmation is null && held.EstimatedFrequencyHz == pending.EstimatedFrequencyHz
            && held.FrequencyHz == pending.FrequencyHz && held.FirstDetectedUtc == pending.FirstDetectedUtc
            && history.Count == count && ReferenceEquals(history[0], firstSample),
            $"{mode} strength change reset track or spectrum history");
        Feed(live, mode, 24, 24, t => Frame(t, inward), options: stronger);
        var resumed = live.GetSnapshot().Single();
        Require(resumed.FirstDetectedUtc == pending.FirstDetectedUtc
            && resumed.EstimatedFrequencyHz == pending.EstimatedFrequencyHz
            && resumed.EdgeConfirmation?.Count == 1,
            $"{mode} strength change reused confirmations or reclassified the track");
    }
}

static void StabilizationEnergyAdaptation()
{
    foreach (var invalid in new[] { -1, 101 })
    {
        var rejected = false;
        try
        {
            new SsbSignalDetector().Process(Frame(0), SsbMode.Usb, 50, Epoch(),
                new SsbDetectorOptions { DirectionalTrackingEnergyAdaptation = invalid });
        }
        catch (ArgumentOutOfRangeException) { rejected = true; }
        Require(rejected, $"out-of-range energy adaptation {invalid} was accepted");
    }

    foreach (var (adaptation, delta, expected) in new[]
    {
        (0, 20d, 80d), (100, -5d, 80d), (100, 0d, 80d),
        (50, 5d, 60d), (100, 5d, 40d), (50, 10d, 40d), (100, 10d, 0d), (100, 20d, 0d)
    })
        Require(Math.Abs(SsbSignalDetector.EffectiveDirectionalStrength(80, adaptation, delta) - expected) < 1e-10,
            $"incorrect energy adaptation at A={adaptation}, delta={delta}");

    foreach (var adaptation in new[] { 0, 50, 100 })
    foreach (var delta in new double?[] { null, -5, 0, 5, 10, 20 })
    {
        var k = delta.HasValue ? adaptation / 100d * Math.Clamp(delta.Value / 10, 0, 1) : 0;
        var (inwardStrength, outwardStrength) = SsbSignalDetector.DirectionalStrengths(80, adaptation, delta);
        Require(Math.Abs(inwardStrength - 80 * (1 - k)) < 1e-10
            && Math.Abs(outwardStrength - 80 * k) < 1e-10,
            $"incorrect directional energy distribution at A={adaptation}, delta={delta}");
    }
    var pendingInward = new SsbEdgeConfirmation(1000, Epoch(), Epoch(), 4)
        { Direction = SsbDirectionalMovement.Inward };
    var sameDirection = SsbSignalDetector.UpdateDirectionalConfirmation(
        pendingInward, SsbDirectionalMovement.Inward, Epoch(), 1050, Epoch().AddSeconds(1));
    var reversedDirection = SsbSignalDetector.UpdateDirectionalConfirmation(
        pendingInward, SsbDirectionalMovement.Outward, Epoch(), 1050, Epoch().AddSeconds(1));
    Require(sameDirection.Count == 5 && reversedDirection.Count == 1
        && reversedDirection.Direction == SsbDirectionalMovement.Outward
        && reversedDirection.FirstUtc == Epoch().AddSeconds(1),
        "directional confirmations leaked across opposite directions");
    var pendingOutward = pendingInward with { Direction = SsbDirectionalMovement.Outward };
    Require(SsbSignalDetector.UpdateDirectionalConfirmation(
        pendingOutward, SsbDirectionalMovement.Inward, Epoch(), 1050, Epoch().AddSeconds(1)).Count == 1,
        "outward confirmations leaked into inward movement");

    var spectrum = Enumerable.Range(0, 21).Select(i => i < 10 ? -120d : -100d).ToArray();
    var valid = Enumerable.Repeat(true, spectrum.Length).ToArray();
    Require(SsbSignalDetector.TryDirectionalEnergy(spectrum, valid, 0, 50, 300, 700, 1, out var outer, out var inner)
        && outer == -120 && inner == -100,
        "USB energy windows did not average the outward and inward positions");
    var mirrored = spectrum.Reverse().ToArray();
    Require(SsbSignalDetector.TryDirectionalEnergy(mirrored, valid, 0, 50, 700, 300, -1, out var mirroredOuter, out var mirroredInner)
        && mirroredOuter == outer && mirroredInner == inner,
        "LSB energy windows were not the mirror of USB");
    Require(SsbSignalDetector.TryDirectionalEnergy(spectrum, valid, 0, 50, 700, 300, 1, out var reversedOuter, out var reversedInner)
        && reversedOuter == outer && reversedInner == inner,
        "energy orientation depended on update direction");
    valid[6] = false;
    Require(!SsbSignalDetector.TryDirectionalEnergy(spectrum, valid, 0, 50, 300, 700, 1, out _, out _),
        "invalid spectrum data was used for energy adaptation");
    Require(!SsbSignalDetector.TryDirectionalEnergy(new[] { -120d, -100d }, new[] { true, true },
        0, 400, 0, 400, 1, out _, out _), "single-bin energy measurement was accepted");

    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var direction = mode == SsbMode.Usb ? 1 : -1;
        var original = new Signal(14_200_000, mode, Level: 22);
        var inward = original with { Carrier = original.Carrier + direction * 500 };
        var baseline = new SsbDetectorOptions(HistorySeconds: 0.5, HoldSeconds: 1,
            DirectionalTrackingStrength: 100);
        var zero = baseline with { DirectionalTrackingEnergyAdaptation = 0 };
        var adaptive = baseline with { DirectionalTrackingEnergyAdaptation = 100 };
        var partial = baseline with { DirectionalTrackingEnergyAdaptation = 50 };
        var originalDetector = new SsbSignalDetector();
        var zeroDetector = new SsbSignalDetector();
        var adaptiveDetector = new SsbSignalDetector();
        var unobservedDetector = new SsbSignalDetector();
        var partialDetector = new SsbSignalDetector();
        Feed(originalDetector, mode, 0, 20, t => Frame(t, original), options: baseline);
        Feed(zeroDetector, mode, 0, 20, t => Frame(t, original), options: zero);
        Feed(adaptiveDetector, mode, 0, 20, t => Frame(t, original), options: adaptive);
        Feed(unobservedDetector, mode, 0, 20, t => Frame(t, original), options: adaptive);
        Feed(partialDetector, mode, 0, 20, t => Frame(t, original), options: partial);
        var before = adaptiveDetector.GetSnapshot().Single();
        var observedEnergy = false;
        var observedFullEffect = false;
        var observedPartialThresholds = false;
        for (var t = 21; t <= 30; t++)
        {
            var frame = Frame(t, inward);
            var now = Epoch().AddMilliseconds(250 * t);
            originalDetector.Process(frame, mode, 50, now, baseline, true);
            zeroDetector.Process(frame, mode, 50, now, zero, true);
            adaptiveDetector.Process(frame, mode, 50, now, adaptive, true);
            unobservedDetector.Process(frame, mode, 50, now, adaptive, false);
            partialDetector.Process(frame, mode, 50, now, partial, true);
            if (t == 21)
                Require(originalDetector.GetProfile()!.Points.SequenceEqual(adaptiveDetector.GetProfile()!.Points),
                    $"{mode} energy adaptation changed candidate classification");
            foreach (var observation in partialDetector.GetProfile()!.Candidates)
            {
                var checks = observation.StabilizationMeasurements;
                if (checks is null || observation.PreviousEdgeScore is not { } oldScore
                    || !checks.Any(m => m.Name == "DirectionalDurationSeconds"))
                    continue;
                var limits = checks.ToDictionary(m => m.Name);
                var strength = limits["EffectiveDirectionalStrength"].Value;
                if (strength >= 100)
                    continue;
                Require(strength > 0
                    && Math.Abs(limits["QualityAdvantage"].Threshold - oldScore
                        - SsbSignalDetector.DirectionalScoreImprovement(strength)) < 1e-10
                    && limits["DirectionalConfirmations"].Threshold == SsbSignalDetector.DirectionalConfirmations(strength)
                    && Math.Abs(limits["DirectionalDurationSeconds"].Threshold - 0.25 * strength / 100) < 1e-10,
                    $"{mode} partial adaptation did not scale all directional thresholds");
                observedPartialThresholds = true;
            }
            Require(originalDetector.GetSnapshot().SequenceEqual(zeroDetector.GetSnapshot()),
                $"{mode} zero adaptation changed tracking");
            var measured = adaptiveDetector.GetProfile()!.Candidates
                .Select(c => c.StabilizationMeasurements)
                .FirstOrDefault(m => m?.Any(x => x.Name == "DeltaEnergyDb") == true);
            if (measured is null)
                continue;
            observedEnergy = true;
            var values = measured.ToDictionary(m => m.Name);
            var delta = values["DeltaEnergyDb"].Value;
            var effective = values["EffectiveDirectionalStrength"].Value;
            Require(Math.Abs(delta - (values["InnerEnergyDb"].Value - values["OuterEnergyDb"].Value)) < 1e-9
                && Math.Abs(effective - SsbSignalDetector.EffectiveDirectionalStrength(100, 100, delta)) < 1e-9
                && values["DirectionalMovement"].Value == 1
                && Math.Abs(values["InwardDirectionalStrength"].Value - effective) < 1e-9
                && Math.Abs(values["OutwardDirectionalStrength"].Value + effective - 100) < 1e-9
                && values["NominalDirectionalStrength"].Value == 100,
                $"{mode} diagnostics did not record the energy characteristic");
            var serialized = JsonSerializer.Serialize(measured);
            Require(serialized.Contains("\"OuterEnergyDb\"") && serialized.Contains("\"InnerEnergyDb\"")
                && serialized.Contains("\"DeltaEnergyDb\"") && serialized.Contains("\"NominalDirectionalStrength\"")
                && serialized.Contains("\"EffectiveDirectionalStrength\""),
                $"{mode} energy diagnostics could not be serialized for session recording");
            if (delta >= 10 && effective == 0)
            {
                var track = adaptiveDetector.GetSnapshot().Single();
                Require(track.EdgeConfirmation is null
                    && (track.EstimatedFrequencyHz - before.EstimatedFrequencyHz) * direction > 0,
                    $"{mode} zero effective strength still blocked the qualified inward candidate");
                var unobserved = unobservedDetector.GetSnapshot().Single();
                Require(unobserved.DirectionalEnergy is { EffectiveStrength: 0 }
                    && unobserved.EstimatedFrequencyHz == track.EstimatedFrequencyHz,
                    $"{mode} tracking energy was not recorded with diagnostics disabled");
                if (mode == SsbMode.Usb && !observedFullEffect)
                    VerifyEnergySessionRecording(unobserved);
                observedFullEffect = true;
            }
        }
        Require(observedEnergy && observedFullEffect && observedPartialThresholds,
            $"{mode} did not exercise full and partial energy adaptation");

        var noCandidate = new SsbSignalDetector();
        Feed(noCandidate, mode, 0, 20, t => Frame(t, original), options: adaptive);
        var noCandidateBefore = noCandidate.GetSnapshot().Single().EstimatedFrequencyHz;
        Feed(noCandidate, mode, 21, 21, t => Frame(t), options: adaptive);
        Require(noCandidate.GetSnapshot().Single().EstimatedFrequencyHz == noCandidateBefore,
            $"{mode} adaptation moved the track without a qualified candidate");

        foreach (var adaptation in new[] { 0, 50, 100 })
        {
            var outwardDetector = new SsbSignalDetector();
            var outwardOptions = baseline with { DirectionalTrackingEnergyAdaptation = adaptation };
            Feed(outwardDetector, mode, 0, 20, t => Frame(t, inward), options: outwardOptions);
            var initial = outwardDetector.GetSnapshot().Single();
            var sawOutward = false;
            var sawResistance = false;
            var sawOutwardConfirmations = false;
            var savedOutward = false;
            for (var t = 21; t <= 34; t++)
            {
                outwardDetector.Process(Frame(t, original), mode, 50,
                    Epoch().AddMilliseconds(250 * t), outwardOptions, true);
                foreach (var candidate in outwardDetector.GetProfile()!.Candidates)
                {
                    if (candidate.StabilizationMeasurements is not { } measurements
                        || !measurements.Any(m => m.Name == "DirectionalMovement" && m.Value == -1)
                        || !measurements.Any(m => m.Name == "DeltaEnergyDb"))
                        continue;
                    var values = measurements.ToDictionary(m => m.Name);
                    var delta = values["DeltaEnergyDb"].Value;
                    var strengths = SsbSignalDetector.DirectionalStrengths(100, adaptation, delta);
                    Require(Math.Abs(values["InwardDirectionalStrength"].Value - strengths.Inward) < 1e-9
                        && Math.Abs(values["OutwardDirectionalStrength"].Value - strengths.Outward) < 1e-9
                        && Math.Abs(values["EffectiveDirectionalStrength"].Value - strengths.Outward) < 1e-9,
                        $"{mode} outward strength incorrect at adaptation {adaptation}");
                    sawOutward = true;
                    if (strengths.Outward > 0 && candidate.Status == SsbCandidateStatus.StabilizationBlocked)
                    {
                        sawResistance = true;
                        if (candidate.PreviousEdgeScore is { } oldScore
                            && values.TryGetValue("QualityAdvantage", out var quality))
                            Require(Math.Abs(quality.Threshold - oldScore
                                - SsbSignalDetector.DirectionalScoreImprovement(strengths.Outward)) < 1e-9,
                                $"{mode} outward score threshold incorrect at adaptation {adaptation}");
                    }
                    if (values.TryGetValue("DirectionalConfirmations", out var confirmations)
                        && values.TryGetValue("DirectionalDurationSeconds", out var duration))
                    {
                        Require(confirmations.Threshold == SsbSignalDetector.DirectionalConfirmations(strengths.Outward)
                            && Math.Abs(duration.Threshold - 0.25 * strengths.Outward / 100) < 1e-10
                            && candidate.Confirmation?.Direction == SsbDirectionalMovement.Outward,
                            $"{mode} outward confirmation thresholds incorrect at adaptation {adaptation}");
                        sawOutwardConfirmations = true;
                    }
                    if (mode == SsbMode.Usb && adaptation == 100 && !savedOutward
                        && candidate.TrackAfter is { DirectionalEnergy.Direction: SsbDirectionalMovement.Outward } recordedTrack)
                    {
                        VerifyEnergySessionRecording(recordedTrack);
                        savedOutward = true;
                    }
                    if (adaptation == 0)
                        Require(candidate.TrackAfter is null
                            || candidate.TrackAfter.EdgeConfirmation is null,
                            $"{mode} zero adaptation added outward confirmation");
                }
            }
            Require(sawOutward && (adaptation == 0 || (sawResistance && sawOutwardConfirmations)),
                $"{mode} outward scenario did not exercise adaptation {adaptation}; initial={initial.EstimatedFrequencyHz}");
            Require(mode != SsbMode.Usb || adaptation != 100 || savedOutward,
                "outward directional diagnostics were not recorded");
        }
    }
}

static void VerifyEnergySessionRecording(SsbDetection detection)
{
    var root = Path.Combine(Path.GetTempPath(), "FTX1Control-energy-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(root);
    try
    {
        var settings = new SsbAcquisitionSettings(OutputFolder: root, MaximumSessionMinutes: 0,
            MaximumSessionGigabytes: 0, CompressData: false);
        using var session = new SsbAcquisitionService(settings);
        Require(session.StartAsync(settings).GetAwaiter().GetResult(), "energy recording did not start");
        var analysis = new SsbAcquisitionAnalysis("energy", "", Epoch(), 0, "settings",
            null, null, new[] { detection }, null, null);
        Require(session.TryRecordAnalysis(analysis), "energy analysis was not accepted for recording");
        var sessionId = session.GetStats().SessionId!;
        session.StopAsync().GetAwaiter().GetResult();
        var path = Path.Combine(root, sessionId, "analysis.jsonl");
        using var recorded = JsonDocument.Parse(File.ReadAllLines(path).Single());
        var energy = recorded.RootElement.GetProperty("detections")[0].GetProperty("directionalEnergy");
        Require(energy.GetProperty("outerEnergyDb").GetDouble() == detection.DirectionalEnergy!.OuterEnergyDb
            && energy.GetProperty("innerEnergyDb").GetDouble() == detection.DirectionalEnergy.InnerEnergyDb
            && energy.GetProperty("deltaEnergyDb").GetDouble() == detection.DirectionalEnergy.DeltaEnergyDb
            && energy.GetProperty("nominalStrength").GetDouble() == detection.DirectionalEnergy.NominalStrength
            && energy.GetProperty("effectiveStrength").GetDouble() == detection.DirectionalEnergy.EffectiveStrength
            && energy.GetProperty("inwardStrength").GetDouble() == detection.DirectionalEnergy.InwardStrength
            && energy.GetProperty("outwardStrength").GetDouble() == detection.DirectionalEnergy.OutwardStrength
            && energy.GetProperty("direction").GetString() == detection.DirectionalEnergy.Direction.ToString(),
            "session recording lost directional energy measurements");
    }
    finally
    {
        Directory.Delete(root, recursive: true);
    }
}

static void StabilizationTrackingRecovery()
{
    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var direction = mode == SsbMode.Usb ? 1 : -1;
        var original = new Signal(14_200_000, mode, Level: 22);
        var neighbor = original with { Carrier = original.Carrier + direction * 6000, Level = 18 };
        var relocatedSignal = original with { Carrier = original.Carrier + direction * 1400 };
        var options = new SsbDetectorOptions(HistorySeconds: 0.5, HoldSeconds: 1,
            DirectionalTrackingStrength: 100, MinimumSeparationHz: 2500);
        var detector = new SsbSignalDetector();
        Feed(detector, mode, 0, 20, t => Frame(t, original, neighbor), options: options);
        var before = Near(detector, original.Carrier, 1000);
        var neighborBefore = Near(detector, neighbor.Carrier, 1000);
        var firstUntrustedTick = -1;
        var relocationTick = -1;
        for (int t = 21; t <= 60; t++)
        {
            detector.Process(Frame(t, relocatedSignal, neighbor), mode, 50,
                Epoch().AddMilliseconds(250 * t), options, diagnostics: true);
            var tracking = detector.GetProfile()?.Tracking ?? [];
            if (firstUntrustedTick < 0 && tracking.Any(x => x.Reason == SsbTrackingReason.EdgeNotCredible))
                firstUntrustedTick = t;
            if (relocationTick < 0 && tracking.Any(x => x.Reason == SsbTrackingReason.Relocation))
                relocationTick = t;
        }
        var recovered = Near(detector, relocatedSignal.Carrier, 1000);
        var other = Near(detector, neighbor.Carrier, 1000);
        Require(relocationTick >= 0 && firstUntrustedTick >= 0
            && relocationTick - firstUntrustedTick <= 12
            && recovered.FirstDetectedUtc == before.FirstDetectedUtc
            && (recovered.EstimatedFrequencyHz - before.EstimatedFrequencyHz) * direction > 1000
            && Math.Abs((recovered.EstimatedFrequencyHz - before.EstimatedFrequencyHz) - direction * 1400) < 400
            && other.FirstDetectedUtc == neighborBefore.FirstDetectedUtc
            && detector.GetSnapshot().Count == 2,
            $"{mode} sustained invalid edge did not relocate within its confirmation bound or damaged its neighbor: "
            + $"first={before.EstimatedFrequencyHz:F1}, final={recovered.EstimatedFrequencyHz:F1}, "
            + $"untrusted={firstUntrustedTick}, relocated={relocationTick}, count={detector.GetSnapshot().Count}");
        var targets = detector.GetSnapshot();
        var left = targets[0].FrequencyHz;
        var right = targets[1].FrequencyHz;
        var modeCode = mode == SsbMode.Usb ? '2' : '1';
        Require(SsbDetectionWorker.FindNext(targets, left, true, modeCode, options.FrequencyRasterHz) == right
            && SsbDetectionWorker.FindNext(targets, right, false, modeCode, options.FrequencyRasterHz) == left,
            $"{mode} relocation broke SSB SEEK or NMS");

        var transient = new SsbSignalDetector();
        Feed(transient, mode, 0, 20, t => Frame(t, original), options: options);
        var stable = transient.GetSnapshot().Single();
        Feed(transient, mode, 21, 25, t => Frame(t,
            original with { Level = t % 2 == 0 ? 10 : 24, Irregular = true }), options: options);
        Feed(transient, mode, 26, 34, t => Frame(t, original), options: options);
        var resumed = transient.GetSnapshot().Single();
        Require(resumed.FirstDetectedUtc == stable.FirstDetectedUtc
            && Math.Abs(resumed.EstimatedFrequencyHz - stable.EstimatedFrequencyHz) < 100
            && resumed.EdgeUntrustedSinceUtc is null,
            $"{mode} short speech-spectrum changes destabilized a credible track");

        var uncertain = new SsbSignalDetector();
        var holdOptions = options with { HoldSeconds = 5 };
        Feed(uncertain, mode, 0, 20, t => Frame(t, original), options: holdOptions);
        var originalTrack = Near(uncertain, original.Carrier, 1000);
        Feed(uncertain, mode, 21, 29, t => Frame(t, original with { Level = 5 }),
            options: holdOptions);
        var heldTrack = Near(uncertain, original.Carrier, 1000);
        Require(heldTrack.FirstDetectedUtc == originalTrack.FirstDetectedUtc
            && heldTrack.EdgeUntrustedSinceUtc is not null,
            $"{mode} active signal lost its track during temporary edge uncertainty: before={originalTrack}, after={heldTrack}");
        Feed(uncertain, mode, 30, 40, t => Frame(t, original), options: holdOptions);
        Require(Near(uncertain, original.Carrier, 1000).FirstDetectedUtc == originalTrack.FirstDetectedUtc,
            $"{mode} recovered signal did not retain its track");

        var expired = new SsbSignalDetector();
        Feed(expired, mode, 0, 20, t => Frame(t, original), options: holdOptions);
        Feed(expired, mode, 21, 29, t => Frame(t, original with { Level = 5 }), options: holdOptions);
        Feed(expired, mode, 30, 34, t => Frame(t), options: holdOptions);
        Require(expired.GetSnapshot().Count > 0, $"{mode} a short activity gap removed the untrusted track");
        Feed(expired, mode, 35, 48, t => Frame(t), options: holdOptions);
        Require(expired.GetSnapshot().Count == 0,
            $"{mode} inactive, untrusted edge was retained");

        var close = new SsbSignalDetector();
        var closeNeighbor = original with { Carrier = original.Carrier + direction * 4000, Level = 20 };
        Feed(close, mode, 0, 28, t => Frame(t, original, closeNeighbor),
            options: options with { MinimumSeparationHz = 2500 });
        Require(close.GetSnapshot().Count == 2
            && Math.Abs(Near(close, original.Carrier, 500).FrequencyHz - original.Carrier) <= 500
            && Math.Abs(Near(close, closeNeighbor.Carrier, 500).FrequencyHz - closeNeighbor.Carrier) <= 500,
            $"{mode} two independent stations inside one bandwidth were merged");

        var unavailable = new SsbSignalDetector();
        Feed(unavailable, mode, 0, 20, t => Frame(t, original), options: options);
        var unavailableOriginal = unavailable.GetSnapshot().Single();
        var movedCenter = (ulong)(unavailableOriginal.EstimatedFrequencyHz + direction * 14_200);
        var sawNoData = false;
        var sawInvalidEdge = false;
        for (int t = 21; t <= 30; t++)
        {
            unavailable.Process(MakeFrame(t, movedCenter, 48_000, 512, 512, 1, relocatedSignal),
                mode, 50, Epoch().AddMilliseconds(250 * t), options, diagnostics: true);
            var reasons = unavailable.GetProfile()?.Tracking ?? [];
            sawNoData |= reasons.Any(x => x.Reason == SsbTrackingReason.NoData);
            sawInvalidEdge |= reasons.Any(x => x.Reason == SsbTrackingReason.Relocation);
        }
        Require(sawNoData && !sawInvalidEdge,
            $"{mode} missing old-edge RF data was treated as evidence for relocation");
    }
}

static void TemporalCorrections()
{
    var config = new SsbTemporalOptions(Mode: SsbTemporalMode.AdditionalDetections,
        MinimumIndependentConfirmations: 2, MinimumConfidence: 0.4);
    var options = EdgeOptions() with { Temporal = config, SuppressionEnabled = false };
    var analyzer = new SsbTemporalAnalyzer();
    analyzer.Configure(config, true, SsbMode.Usb, options, 50, 2000);
    var start = Epoch();
    var signal = new Signal(14_200_000, SsbMode.Usb, Level: 18);
    for (var i = 0; i <= 200; i++)
        analyzer.Observe(Frame(i, signal), start.AddMilliseconds(i * 40), false);
    var statistics = analyzer.GetDiagnosticsSnapshot();
    Require(statistics.ReceivedFrames == 201 && statistics.StoredFrames == 161
        && statistics.ObservedHistoryRateHz is > 19.8 and < 20.2,
        $"25 Hz sampling mismatch: {statistics.ReceivedFrames} input, {statistics.StoredFrames} stored, "
        + $"{statistics.ObservedHistoryRateHz:F2} Hz");
    var irregular = new SsbTemporalAnalyzer();
    irregular.Configure(config, true, SsbMode.Usb, options, 50, 2000);
    for (var i = 0; i <= 200; i++)
        irregular.Observe(Frame(i, signal), start.AddMilliseconds(i * 40 + (i % 3 - 1) * 5), false);
    var irregularStats = irregular.GetDiagnosticsSnapshot();
    Require(irregularStats.StoredFrames is >= 158 and <= 162
        && irregularStats.ObservedHistoryRateHz is > 19.5 and < 20.5,
        $"Irregular sampling mismatch: {irregularStats.StoredFrames} frames, {irregularStats.ObservedHistoryRateHz:F2} Hz");
    var presampled = new SsbTemporalAnalyzer();
    presampled.Configure(config, true, SsbMode.Usb, options, 50, 2000);
    var jitteredTimes = new[] { 0, 51, 99, 151, 199, 251, 299 };
    for (var i = 0; i < jitteredTimes.Length; i++)
        presampled.Observe(Frame(i, signal), start.AddMilliseconds(jitteredTimes[i]), false,
            alreadySampled: true);
    Require(presampled.GetDiagnosticsSnapshot().StoredFrames == jitteredTimes.Length,
        "Already sampled live frames were sampled a second time.");

    var source = MakeFrame(0, 14_200_000, 192_000, 16_384, 16_384, 1, signal);
    foreach (var resolution in Enum.GetValues<SsbTemporalResolution>())
    {
        var reduced = SsbSignalDetector.ReduceTemporalResolution(source, resolution);
        var desired = resolution == SsbTemporalResolution.Native ? source.BinSpacingHz
            : resolution == SsbTemporalResolution.Hz50 ? 50 : 100;
        Require(Math.Abs(reduced.BinSpacingHz - desired) < 0.1
            && reduced.CenterFrequencyHz == source.CenterFrequencyHz,
            $"Wrong {resolution} resolution or frequency center: {reduced.BinSpacingHz}");
    }
    var coarse = MakeFrame(0, 14_200_000, 48_000, 256, 256, 1, signal);
    Require(coarse.Equals(SsbSignalDetector.ReduceTemporalResolution(coarse, SsbTemporalResolution.Hz50))
        && coarse.Equals(SsbSignalDetector.ReduceTemporalResolution(coarse, SsbTemporalResolution.Hz100)),
        "Temporal processing artificially increased input frequency resolution.");
    var oldOptions = JsonSerializer.Deserialize<SsbTemporalOptions>("{}", SsbDiagnosticExport.JsonOptions)!;
    Require(oldOptions.Resolution == SsbTemporalResolution.Hz100,
        "Older settings did not retain the 100 Hz default.");
    var recordedOptions = options with { Temporal = new SsbTemporalOptions() };
    var radio = new SsbRecordingRadioState("USB", signal.Carrier, true, 50, recordedOptions, true, 2000);
    var recordingFrames = Enumerable.Range(0, 21).Select(i =>
    {
        var frame = Frame(i, signal);
        return new SsbRecordingFrame(start.AddMilliseconds(i * 50), frame.TimestampUs,
            frame.ProtocolVersion, frame.SequenceNumber, frame.StreamId, frame.Flags, frame.FrequencyTrusted,
            false, frame.CenterFrequencyHz, frame.SampleRateHz, frame.FftSize, frame.BinSpacingHz,
            frame.FirstBinCenterHz, frame.SpectrumData, radio);
    }).ToArray();
    var recording = new SsbRecording(1, "frequency", "dBFS", start, start.AddSeconds(1), recordingFrames);
    var replay = SsbTemporalAnalyzer.Replay(recording, config);
    Require(replay.TemporalDiagnostics.AnalyzedWindows > 0
        && replay.TemporalDiagnostics.Options == config
        && recording.Frames[0].Radio.Options.Temporal.Mode == SsbTemporalMode.Disabled,
        "Temporal replay override was ignored or modified the recording.");
    var fasterRecording = recording with
    {
        Frames = Enumerable.Range(0, 26).Select(i =>
            recordingFrames[i % recordingFrames.Length] with { ReceivedUtc = start.AddMilliseconds(i * 40) })
            .ToArray()
    };
    var fasterReplay = SsbTemporalAnalyzer.Replay(fasterRecording, config);
    Require(fasterReplay.TemporalDiagnostics.ReceivedFrames == 26
        && fasterReplay.TemporalDiagnostics.StoredFrames == 21,
        "Temporal replay did not sample the recorded input at the configured rate.");
    var disabledReplay = SsbTemporalAnalyzer.Replay(recording, config with { Mode = SsbTemporalMode.Disabled });
    var diagnosticsReplay = SsbTemporalAnalyzer.Replay(recording, config with { Mode = SsbTemporalMode.DiagnosticsOnly });
    Require(disabledReplay.Detections.SequenceEqual(diagnosticsReplay.Detections),
        "Diagnostics-only temporal replay changed the base detections.");

    var add = typeof(SsbTemporalAnalyzer).GetMethod("AddObservations",
        BindingFlags.NonPublic | BindingFlags.Instance)!;
    var refresh = typeof(SsbTemporalAnalyzer).GetMethod("RefreshCandidates",
        BindingFlags.NonPublic | BindingFlags.Instance)!;
    var isolated = new SsbTemporalAnalyzer();
    isolated.Configure(config, true, SsbMode.Usb, options, 50, 2000);
    SsbCandidateDiagnostics Candidate(double frequency, bool contextual)
    {
        var values = new Dictionary<string, double>
        {
            ["SignalToNoiseDb"] = 12, ["WidthHz"] = 2600, ["OccupiedFraction"] = 0.9,
            ["ShapeConfidence"] = 0.8, ["AsymmetryScore"] = 0.8, ["AsymmetryDb"] = 4,
            ["BinSpacingHz"] = 100
        };
        values[contextual ? "CorrectedEdgeContrastDb" : "EdgeContrastDb"] = 6;
        values[contextual ? "ContextLeakagePenalty" : "LeakagePenalty"] = 0.8;
        if (contextual) values["RegionWidthHz"] = 4000;
        return new SsbCandidateDiagnostics(frequency, SsbMode.Usb, 0.7, values,
            Array.Empty<SsbDiagnosticMeasurement>(), Array.Empty<SsbAnalysisRegion>())
            { BeforeSelection = !contextual };
    }
    for (var window = 0; window < 3; window++)
    {
        var candidates = Enumerable.Range(0, 10).Select(i => Candidate(14_100_000 + i * 7000, i == 0))
            .Concat(new[] { Candidate(14_100_000, false) })
            .Concat(Enumerable.Range(0, 30).Select(i =>
            {
                var invalid = Candidate(14_300_000 + i * 7000, false);
                var metrics = new Dictionary<string, double>(invalid.Components) { ["SignalToNoiseDb"] = 0 };
                return invalid with { Score = 0.9, Components = metrics };
            })).ToArray();
        add.Invoke(isolated, new object[] { candidates, start.AddMilliseconds(window * 500),
            start.AddMilliseconds((window + 1) * 500) });
    }
    refresh.Invoke(isolated, new object[] { start.AddMilliseconds(1500) });
    var result = isolated.GetDiagnosticsSnapshot();
    Require(result.AdditionalDetections == 10 && result.ActiveGroups == 10,
        $"Ten distinct groups were blocked: groups={result.ActiveGroups}, detections={result.AdditionalDetections}");
    Require(result.ObservationRejections.GetValueOrDefault("InsufficientSnr") == 90
        && result.RecentRejections.Any(item => item.Reason == "InsufficientSnr"),
        "Rejected candidates were not counted or retained in diagnostics.");
    var exportedStats = JsonSerializer.Deserialize<SsbTemporalDiagnosticsSnapshot>(
        JsonSerializer.Serialize(result, SsbDiagnosticExport.JsonOptions), SsbDiagnosticExport.JsonOptions)!;
    Require(exportedStats.ObservationRejections.GetValueOrDefault("InsufficientSnr") == 90
        && exportedStats.RecentRejections.Any(item => item.Reason == "InsufficientSnr"
            && item.FrequencyHz >= 14_300_000),
        "Diagnostic export lost rejection reasons or frequencies.");
    Require(result.Candidates.Single(c => c.EdgeHz == 14_100_000).Components["ObservationCount"] == 3,
        "Contextual observations were lost or counted twice.");
    Require(result.Candidates.Single(c => c.EdgeHz == 14_100_000).Components["ContextualObservationCount"] == 3,
        "Contextual observation source was not preserved.");

    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var contextualOptions = options with { AdjacentEmissionDetectionEnabled = true };
        Signal[] neighbors =
        [
            new(14_200_000, mode, Level: 28, BandwidthHz: 3000),
            new(14_200_000 + (mode == SsbMode.Usb ? 1800 : -1800),
                mode, Level: 12, BandwidthHz: 2700)
        ];
        var frames = Enumerable.Range(0, 11)
            .Select(i => new SsbTemporalFrame(start.AddMilliseconds(i * 50), Frame(i, neighbors))).ToArray();
        var windowResult = SsbSignalDetector.AnalyzeTemporalWindow(frames, mode, 50, contextualOptions);
        Require(windowResult.Candidates.Any(c => c.Components.ContainsKey("ContextLeakagePenalty")),
            $"Temporal {mode} window did not produce a contextual observation.");
        Require(windowResult.Candidates.Any(c => c.Components.ContainsKey("ContextLeakagePenalty")
                && c.Score < c.Components["EffectiveMatchScoreThreshold"]),
            $"Temporal {mode} subthreshold contextual evidence was not generated.");
        var contextualAnalyzer = new SsbTemporalAnalyzer();
        contextualAnalyzer.Configure(config, true, mode, contextualOptions, 50, 2000);
        for (var i = 0; i <= 50; i++)
        {
            contextualAnalyzer.Observe(Frame(i, neighbors), start.AddMilliseconds(i * 50), false);
            contextualAnalyzer.ProcessReadyWindows();
        }
        var contextStats = contextualAnalyzer.GetDiagnosticsSnapshot();
        Require(contextStats.LocalMaximumRejections > 0
            && contextStats.RecentRejections.Any(item => item.Reason == "NotLocalMaximum")
            && contextStats.LatestWindowEndUtc is not null
            && contextStats.LatestNonMaximumFrequencies.Count > 0,
            $"Temporal {mode} local maximum rejections were not recorded.");
        Require(contextStats.Candidates.Any(c =>
                c.Components["ContextualObservationCount"] > 0),
            $"Temporal {mode} analyzer did not accumulate generated contextual observations: "
            + string.Join(", ", contextStats.ObservationRejections.Select(item => $"{item.Key}={item.Value}"))
            + "; contexts: " + string.Join("; ", windowResult.Candidates
                .Where(c => c.Components.ContainsKey("ContextLeakagePenalty"))
                .Select(c => $"{c.EdgeHz:F0} score={c.Score:F2} "
                    + string.Join(",", c.Components.Select(kv => $"{kv.Key}:{kv.Value:F2}")))));
    }

    var intersects = typeof(SsbTemporalAnalyzer).GetMethod("IntersectsBand",
        BindingFlags.NonPublic | BindingFlags.Static)!;
    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var detection = new SsbDetection(10000, mode, 0.7, 10, 2000, start, start)
        {
            BandStartFrequencyHz = mode == SsbMode.Usb ? 10000 : 8000,
            BandEndFrequencyHz = mode == SsbMode.Usb ? 12000 : 10000
        };
        Require((bool)intersects.Invoke(null, new object[] { detection, 10000d, 2000d, mode })!,
            $"Matching {mode} bands did not overlap.");
        Require(!(bool)intersects.Invoke(null, new object[]
            { detection, mode == SsbMode.Usb ? 8000d : 12000d, 2000d, mode })!,
            $"Disjoint {mode} bands overlapped.");

        foreach (var suppression in new[] { false, true })
        {
            var separated = new SsbTemporalAnalyzer();
            separated.Configure(config, true, mode,
                options with { SuppressionEnabled = suppression, MinimumSeparationHz = 12000 }, 50, 2000);
            for (var window = 0; window < 3; window++)
                add.Invoke(separated, new object[] {
                    new[] { Candidate(14_100_000, false), Candidate(14_107_000, false) },
                    start.AddMilliseconds(window * 500), start.AddMilliseconds((window + 1) * 500) });
            refresh.Invoke(separated, new object[] { start.AddMilliseconds(1500) });
            Require(separated.GetDetections().Count == (suppression ? 1 : 2),
                $"Temporal {mode} did not respect suppression={suppression}.");
        }
        foreach (var contextualBase in new[] { false, true })
        {
            var conflict = new SsbTemporalAnalyzer();
            conflict.Configure(config, true, mode, options, 50, 2000);
            conflict.UpdateBaseDetections(new[]
            {
                new SsbDetection(14_100_000, mode, 0.9, 10, 2600, start, start)
                {
                    ContextualCandidate = contextualBase,
                    EstimatedFrequencyHz = 14_100_000,
                    BandStartFrequencyHz = mode == SsbMode.Usb ? 14_100_000 : 14_097_400,
                    BandEndFrequencyHz = mode == SsbMode.Usb ? 14_102_600 : 14_100_000
                }
            });
            for (var window = 0; window < 3; window++)
                add.Invoke(conflict, new object[] { new[] { Candidate(14_100_000, false) },
                    start.AddMilliseconds(window * 500), start.AddMilliseconds((window + 1) * 500) });
            refresh.Invoke(conflict, new object[] { start.AddMilliseconds(1500) });
            Require(conflict.GetDetections().Count == 0
                && conflict.GetDiagnosticsSnapshot().Candidates.Single().Reason == "ConflictWithExistingDetection",
                $"Temporal {mode} did not suppress overlap with contextual={contextualBase} base detection.");
        }
    }
}

static void TemporalResolutionComparison()
{
    var signal = new Signal(14_200_000, SsbMode.Usb, Level: 14, Irregular: true, BandwidthHz: 2900);
    var start = Epoch();
    foreach (var resolution in Enum.GetValues<SsbTemporalResolution>())
    {
        var config = new SsbTemporalOptions(Mode: SsbTemporalMode.DiagnosticsOnly,
            WindowMilliseconds: 500, MinimumIndependentConfirmations: 2, MinimumConfidence: 0.4)
            { Resolution = resolution };
        var analyzer = new SsbTemporalAnalyzer();
        analyzer.Configure(config, true, SsbMode.Usb, EdgeOptions() with { Temporal = config }, 50, 2000);
        for (var i = 0; i <= 30; i++)
        {
            analyzer.Observe(MakeFrame(i, 14_200_000, 192_000, 16_384, 16_384, 1, signal),
                start.AddMilliseconds(i * 50), false);
            analyzer.ProcessReadyWindows();
        }
        var stats = analyzer.GetDiagnosticsSnapshot();
        var nearest = stats.Candidates.OrderBy(c => Math.Abs(c.EdgeHz - signal.Carrier)).FirstOrDefault();
        Console.WriteLine($"Temporal {resolution}: input {stats.ObservedInputRateHz:F2} Hz, "
            + $"history {stats.ObservedHistoryRateHz:F2} Hz, windows {stats.AnalyzedWindows}, skipped {stats.SkippedWindows}, "
            + $"observations {stats.PotentialObservations}/{stats.AdmittedObservations}, groups {stats.ActiveGroups}, "
            + $"nearest error {(nearest is null ? "none" : Math.Abs(nearest.EdgeHz - signal.Carrier).ToString("F0") + " Hz")}, "
            + $"mean/max {stats.AverageAnalysisMilliseconds:F2}/{stats.MaximumAnalysisMilliseconds:F2} ms, "
            + $"{stats.AverageAllocatedBytes} B/window");
        Require(stats.AnalyzedWindows > 0, $"No temporal windows analyzed at {resolution} resolution.");
    }
}

static void TemporalWorkerBenchmark(bool directional = false)
{
    const int frameRate = 50;
    const int durationSeconds = 8;
    var temporal = new SsbTemporalOptions(SsbTemporalMode.AdditionalDetections,
        HistorySeconds: 5, WindowMilliseconds: 500, OverlapPercent: 50, SampleRateHz: 20,
        MinimumIndependentConfirmations: 2, MinimumConfidence: 0.4)
    {
        Combination = SsbDetectionCombination.And,
        Resolution = SsbTemporalResolution.Hz100
    };
    var options = EdgeOptions() with
    {
        HoldSeconds = 5, Temporal = temporal,
        DirectionalTrackingMode = directional ? SsbDirectionalTrackingMode.Both : SsbDirectionalTrackingMode.EdgeShape
    };
    using var worker = new SsbDetectionWorker();
    worker.ConfigureDetector(options, diagnostics: false);
    worker.Configure(true, SsbMode.Usb, 50, false, 2000);
    var elapsed = Stopwatch.StartNew();
    var submitMilliseconds = new List<double>();
    var frames = frameRate * durationSeconds;
    for (var i = 0; i < frames; i++)
    {
        var target = TimeSpan.FromSeconds(i / (double)frameRate);
        var delay = target - elapsed.Elapsed;
        if (delay > TimeSpan.Zero)
            Thread.Sleep(delay);
        var frame = MakeFrame(i, 14_200_000, 192_000, 32_768, 32_768, 1,
            new Signal(14_200_000, SsbMode.Usb, Level: 14 + 2 * Math.Sin(i * 0.17),
                Irregular: true, BandwidthHz: 2900));
        var started = Stopwatch.GetTimestamp();
        worker.Submit(frame);
        submitMilliseconds.Add(Stopwatch.GetElapsedTime(started).TotalMilliseconds);
    }
    var inputDurationSeconds = elapsed.Elapsed.TotalSeconds;
    var inputRate = frames / inputDurationSeconds;
    Require(inputRate >= 45, $"The benchmark input rate was only {inputRate:F1} frames per second.");
    var type = typeof(SsbDetectionWorker);
    const BindingFlags flags = BindingFlags.Instance | BindingFlags.NonPublic;
    var gate = type.GetField("_gate", flags)!.GetValue(worker)!;
    var temporalRunning = type.GetField("_temporalRunning", flags)!;
    var temporalReadSequence = type.GetField("_temporalReadSequence", flags)!;
    var temporalWriteSequence = type.GetField("_temporalWriteSequence", flags)!;
    Require(SpinWait.SpinUntil(() =>
    {
        lock (gate)
        {
            return !(bool)temporalRunning.GetValue(worker)!
                && !(bool)type.GetField("_publishing", flags)!.GetValue(worker)!
                && (long)temporalReadSequence.GetValue(worker)!
                    == (long)temporalWriteSequence.GetValue(worker)!;
        }
    }, TimeSpan.FromSeconds(15)), "Temporal worker did not drain its sampled frame queue.");
    var stats = worker.GetTemporalStatistics()
        ?? throw new InvalidOperationException("Worker statistics unavailable.");
    var sampledRate = stats.ReceivedFrames / inputDurationSeconds;
    Require(stats.TemporalOverloadFrames == 0,
        $"Sampled worker overloaded its queue by {stats.TemporalOverloadFrames} frames.");
    Require(stats.MaximumTemporalQueueLength < 40,
        $"Sampled worker queue grew beyond the expected short burst: {stats.MaximumTemporalQueueLength}.");
    Require(sampledRate is >= 16 and <= 22,
        $"Temporal input rate {sampledRate:F1} Hz did not follow its configured 20 Hz sample rate.");
    Require(stats.AnalyzedWindows >= 24,
        $"Only {stats.AnalyzedWindows} windows were analyzed during normal real-time input.");
    Console.WriteLine($"Worker AND 32768: input {inputRate:F1} frames/s, "
        + $"temporal {sampledRate:F1} Hz, submit mean/max "
        + $"{submitMilliseconds.Average():F2}/{submitMilliseconds.Max():F2} ms, "
        + $"base mean/max {stats.AverageBaseAnalysisMilliseconds:F1}/{stats.MaximumBaseAnalysisMilliseconds:F1} ms, "
        + $"temporal mean/max {stats.AverageAnalysisMilliseconds:F1}/{stats.MaximumAnalysisMilliseconds:F1} ms, "
        + $"frame wait mean/max {stats.AverageTemporalFrameWaitMilliseconds:F1}/"
        + $"{stats.MaximumTemporalFrameWaitMilliseconds:F1} ms, windows {stats.AnalyzedWindows}, "
        + $"queue max {stats.MaximumTemporalQueueLength}, overload {stats.TemporalOverloadFrames}, "
        + $"detections {worker.GetSnapshot().Count}");
}

static void TemporalRingRecovery()
{
    const int frameCount = 300;
    const int sampleRate = 20;
    const int sampleIntervalMilliseconds = 1000 / sampleRate;
    var temporal = new SsbTemporalOptions(SsbTemporalMode.AdditionalDetections,
        HistorySeconds: 8, WindowMilliseconds: 500, OverlapPercent: 50, SampleRateHz: sampleRate)
    {
        Combination = SsbDetectionCombination.And,
        Resolution = SsbTemporalResolution.Hz100
    };
    var options = EdgeOptions() with { Temporal = temporal };
    using var worker = new SsbDetectionWorker();
    worker.ConfigureDetector(options, diagnostics: false);
    worker.Configure(true, SsbMode.Lsb, 50, false, 2000);

    var start = DateTime.UtcNow.AddSeconds(-frameCount / (double)sampleRate);
    var spectrum = new byte[32_768];
    Array.Fill(spectrum, (byte)80);
    var gate = typeof(SsbDetectionWorker).GetField("_gate",
        BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(worker)!;
    lock (gate)
    {
        for (var i = 0; i < frameCount; i++)
        {
            var frame = new FtxSpectrumFrame(1, 0, (uint)i, 1, (ulong)i * 50_000,
                14_200_000, 1_000_000, 32_768, spectrum, true);
            var identity = new SsbFrameIdentity($"recovery-{i}", i, 0, (ulong)i, 0);
            worker.SubmitIdentified(frame, identity,
                start.AddMilliseconds(i * sampleIntervalMilliseconds), forceTemporalSample: true);
        }
    }

    var workerType = typeof(SsbDetectionWorker);
    var running = workerType.GetField("_running", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var temporalRunning = workerType.GetField("_temporalRunning", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var publishing = workerType.GetField("_publishing", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var readSequence = workerType.GetField("_temporalReadSequence", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var writeSequence = workerType.GetField("_temporalWriteSequence", BindingFlags.Instance | BindingFlags.NonPublic)!;
    Require(SpinWait.SpinUntil(() =>
    {
        lock (gate)
            return !(bool)running.GetValue(worker)!
                && !(bool)temporalRunning.GetValue(worker)!
                && !(bool)publishing.GetValue(worker)!
                && (long)readSequence.GetValue(worker)! == (long)writeSequence.GetValue(worker)!;
    }, TimeSpan.FromSeconds(30)), "Temporal ring did not recover and drain after the input burst.");

    var stats = worker.GetTemporalStatistics()
        ?? throw new InvalidOperationException("Temporal ring recovery did not publish statistics.");
    var latestInput = start.AddMilliseconds((frameCount - 1) * sampleIntervalMilliseconds);
    var latestWindowEnd = stats.LatestWindowEndUtc
        ?? throw new InvalidOperationException("Temporal ring recovery analyzed no complete window.");
    var windowAge = latestInput - latestWindowEnd;
    var expectedHistoryFrames = (int)Math.Ceiling(temporal.HistorySeconds * temporal.SampleRateHz) + 1;
    Require(stats.ReceivedFrames == frameCount && stats.StoredFrames == frameCount,
        $"Temporal ring did not account for all input frames: received {stats.ReceivedFrames}, stored {stats.StoredFrames}.");
    Require(stats.History.Count == expectedHistoryFrames,
        $"Temporal ring retained {stats.History.Count} history frames instead of {expectedHistoryFrames}.");
    Require(stats.TemporalOverloadFrames > 0 && stats.TemporalQueueLength == 0,
        "Temporal backlog was not coalesced and drained.");
    Require(windowAge >= TimeSpan.Zero && windowAge < TimeSpan.FromMilliseconds(250),
        $"Temporal analysis remained {windowAge.TotalMilliseconds:F0} ms behind the newest complete window.");
    Require(stats.AnalyzedWindows == 1 && stats.BacklogWindows > 0,
        $"Expected one newest-window analysis after skipping stale tasks; got {stats.AnalyzedWindows} windows.");
    Console.WriteLine($"Temporal ring recovery: {stats.History.Count} retained samples, "
        + $"{stats.TemporalOverloadFrames} stale tasks coalesced, "
        + $"latest window age {windowAge.TotalMilliseconds:F1} ms.");
}

static void TemporalResolutionScenarios()
{
    var scenarios = new (string Name, SsbMode Mode, Signal[] Signals, long? Carrier)[]
    {
        ("weak USB", SsbMode.Usb, [new Signal(14_200_000, SsbMode.Usb, Level: 14, Irregular: true)], 14_200_000),
        ("weak LSB", SsbMode.Lsb, [new Signal(14_200_000, SsbMode.Lsb, Level: 14, Irregular: true)], 14_200_000),
        ("noise", SsbMode.Usb, [], null),
        ("CW", SsbMode.Usb, [new Signal(14_200_000, SsbMode.Usb, Cw: true)], null),
        ("digital tones", SsbMode.Usb,
            [new Signal(14_198_000, SsbMode.Usb, Cw: true),
             new Signal(14_200_000, SsbMode.Usb, Cw: true),
             new Signal(14_202_000, SsbMode.Usb, Cw: true)], null),
        ("broadband", SsbMode.Usb, [], null)
    };
    var start = Epoch();
    foreach (var scene in scenarios)
    {
        var frames = Enumerable.Range(0, 31).Select(i =>
        {
            var frame = MakeFrame(i, 14_200_000, 48_000, 4096, 4096, 1, scene.Signals);
            if (scene.Name == "broadband")
            {
                var data = (byte[])frame.SpectrumData.Clone();
                for (var bin = 0; bin < data.Length; bin++)
                {
                    var db = -105 + 7 * Math.Sin(bin * frame.BinSpacingHz / 93.75 * 0.17 + i * 0.3);
                    data[bin] = (byte)Math.Clamp((int)Math.Round((db + 160) * 255 / 128), 0, 255);
                }
                frame = frame with { SpectrumData = data };
            }
            return frame;
        }).ToArray();
        foreach (var resolution in Enum.GetValues<SsbTemporalResolution>())
        {
            var config = new SsbTemporalOptions(Mode: SsbTemporalMode.DiagnosticsOnly,
                MinimumIndependentConfirmations: 2, MinimumConfidence: 0.4) { Resolution = resolution };
            var analyzer = new SsbTemporalAnalyzer();
            analyzer.Configure(config, true, scene.Mode, EdgeOptions() with { Temporal = config }, 50, 2000);
            for (var i = 0; i < frames.Length; i++)
            {
                analyzer.Observe(frames[i], start.AddMilliseconds(i * 50), false);
                analyzer.ProcessReadyWindows();
            }
            var stats = analyzer.GetDiagnosticsSnapshot();
            var accepted = stats.Candidates.Where(c => c.Status == SsbCandidateStatus.TemporalAccepted).ToArray();
            var nearest = scene.Carrier is { } carrier
                ? accepted.OrderBy(c => Math.Abs(c.EdgeHz - carrier)).FirstOrDefault() : null;
            Console.WriteLine($"Temporal scene {scene.Name}/{resolution}: accepted groups={accepted.Length}, "
                + $"error={(nearest is null || scene.Carrier is null ? "n/a" : Math.Abs(nearest.EdgeHz - scene.Carrier.Value).ToString("F0") + " Hz")}, "
                + $"windows={stats.AnalyzedWindows}, observations={stats.PotentialObservations}/{stats.AdmittedObservations}, "
                + $"mean={stats.AverageAnalysisMilliseconds:F2} ms, "
                + $"bytes={stats.AverageAllocatedBytes}");
            Require(stats.AnalyzedWindows > 0, $"No windows for {scene.Name}/{resolution}.");
        }
    }
}

static void TemporalOptionValidation()
{
    var config = new SsbTemporalOptions(SsbTemporalMode.AdditionalDetections,
        HistorySeconds: 1, WindowMilliseconds: 500, OverlapPercent: 50,
        SampleRateHz: 20, MinimumIndependentConfirmations: 3, MinimumConfidence: 0.8);
    Require(SsbSignalDetector.IsValidTemporalOptions(config),
        "Three touching 500 ms windows must fit when their ends span the inclusive one-second history.");
    Require(!SsbSignalDetector.IsValidTemporalOptions(config with { MinimumIndependentConfirmations = 4 }),
        "Four independent windows cannot fit in one second of retained end times.");
    Require(!SsbSignalDetector.IsValidTemporalOptions(config with { MinimumConfidence = 0.81 }),
        "Confidence above the maximum permitted by repeatability must be rejected.");
    Require(!SsbSignalDetector.IsValidTemporalOptions(config with { MinimumConfidence = Math.BitIncrement(0.8) }),
        "Even the next representable confidence above the attainable limit must be rejected.");
    Require(SsbSignalDetector.IsValidTemporalOptions(config with { HistorySeconds = 1.5, MinimumConfidence = 0.85 }),
        "The confidence limit must include the oldest observation at the history boundary.");

    var uneven = config with { WindowMilliseconds = 750, OverlapPercent = 25,
        HistorySeconds = 1.125, MinimumIndependentConfirmations = 2 };
    Require(SsbSignalDetector.IsValidTemporalOptions(uneven),
        "The independent step is two 562.5 ms hops, including the boundary.");
    Require(!SsbSignalDetector.IsValidTemporalOptions(uneven with { HistorySeconds = 1.1249 }),
        "Overlapping windows cannot be treated as independent after one hop.");
    Require(!SsbSignalDetector.IsValidTemporalOptions(config with { WindowMilliseconds = 250, SampleRateHz = 5 }),
        "A window too short to admit five sampled frames must be rejected.");
    var samplingBoundary = config with { HistorySeconds = 2, WindowMilliseconds = 600, SampleRateHz = 5 };
    Require(!SsbSignalDetector.IsValidTemporalOptions(samplingBoundary),
        "Five distinct samples cannot fit in a window exactly three sampling intervals long.");
    var jointBoundary = samplingBoundary with { WindowMilliseconds = 601 };
    Require(!SsbSignalDetector.IsValidTemporalOptions(jointBoundary),
        "Three independent 601 ms windows cannot jointly obtain enough samples at 5 Hz in two seconds.");
    Require(SsbSignalDetector.IsValidTemporalOptions(config)
        && !SsbSignalDetector.IsValidTemporalOptions(jointBoundary)
        && SsbSignalDetector.IsValidTemporalOptions(config with { }),
        "Cached temporal validation must follow changed option values.");
    Require(!SsbSignalDetector.IsValidTemporalOptions(jointBoundary with
        { HistorySeconds = 3, MinimumIndependentConfirmations = 2, MinimumConfidence = 0.4 }),
        "Separately feasible windows can still have incompatible sampling phases.");
    var aligned = jointBoundary with { WindowMilliseconds = 625, OverlapPercent = 20,
        MinimumConfidence = 0.4 };
    Require(SsbSignalDetector.IsValidTemporalOptions(aligned),
        "Three 625 ms windows at one-second offsets can each contain five samples at 5 Hz.");
    Require(!SsbSignalDetector.IsValidTemporalOptions(aligned with { HistorySeconds = 1.9999 }),
        "The third aligned window must remain inside the inclusive history boundary.");
    var touching = jointBoundary with { WindowMilliseconds = 750, HistorySeconds = 1.5,
        MinimumConfidence = 0.4 };
    Require(SsbSignalDetector.IsValidTemporalOptions(touching),
        "Independent touching windows may share a boundary frame.");
    Require(SsbSignalDetector.HasValidTemporalDependencies(config with
        { WindowMilliseconds = 750, SampleRateHz = 5, MinimumIndependentConfirmations = 2 }),
        "Late sampling can place five frames in less than four nominal sample intervals.");

    var invalid = config with { HistorySeconds = 1, MinimumIndependentConfirmations = 5 };
    var effective = SsbSignalDetector.EffectiveTemporalOptions(invalid);
    Require(effective == (invalid with { Mode = SsbTemporalMode.Disabled })
        && SsbSignalDetector.IsValidTemporalOptions(effective)
        && SsbSignalDetector.EffectiveTemporalOptions(config) == config,
        "Invalid temporal options must only disable the effective mode, without changing saved values.");
    Require(!SsbSignalDetector.HasValidTemporalOptionValues(config with { SampleRateHz = 0 }),
        "Invalid individual option values must still be rejected.");
    foreach (var preset in SsbPresetCatalog.Temporal)
        Require(SsbSignalDetector.HasValidTemporalDependencies(new SsbTemporalOptions(
            SsbTemporalMode.DiagnosticsOnly, preset.HistorySeconds, preset.WindowMilliseconds,
            preset.OverlapPercent, preset.SampleRateHz, preset.Aggregation, preset.FrequencyToleranceHz,
            preset.MinimumIndependentConfirmations, preset.MinimumConfidence)),
            "A built-in temporal preset failed dependency validation.");
}

static void TemporalReplayInvalidDependencies()
{
    var invalid = new SsbTemporalOptions(SsbTemporalMode.AdditionalDetections,
        HistorySeconds: 1, WindowMilliseconds: 500, OverlapPercent: 50,
        SampleRateHz: 20, MinimumIndependentConfirmations: 5, MinimumConfidence: 0.8)
        { Combination = SsbDetectionCombination.And };
    var options = EdgeOptions() with { Temporal = invalid };
    var signal = new Signal(14_200_000, SsbMode.Usb, Level: 18);
    var start = Epoch();
    var radio = new SsbRecordingRadioState("USB", signal.Carrier, true, 50, options, true, 2000);
    var frames = Enumerable.Range(0, 40).Select(i =>
    {
        var frame = Frame(i, signal);
        return new SsbRecordingFrame(start.AddMilliseconds(i * 250), frame.TimestampUs,
            frame.ProtocolVersion, frame.SequenceNumber, frame.StreamId, frame.Flags, frame.FrequencyTrusted,
            false, frame.CenterFrequencyHz, frame.SampleRateHz, frame.FftSize, frame.BinSpacingHz,
            frame.FirstBinCenterHz, frame.SpectrumData, radio);
    }).ToArray();
    var source = new SsbRecording(1, "frequency", "dBFS", start, start.AddSeconds(10), frames);
    var recording = JsonSerializer.Deserialize<SsbRecording>(
        JsonSerializer.Serialize(source, SsbDiagnosticExport.JsonOptions), SsbDiagnosticExport.JsonOptions)!;
    var disabled = invalid with { Mode = SsbTemporalMode.Disabled };
    var baseline = SsbTemporalAnalyzer.Replay(recording, disabled);
    var replay = SsbTemporalAnalyzer.Replay(recording);
    var overridden = SsbTemporalAnalyzer.Replay(recording, invalid);
    Require(baseline.Detections.Count > 0 && replay.Detections.SequenceEqual(baseline.Detections)
        && overridden.Detections.SequenceEqual(baseline.Detections)
        && replay.TemporalDiagnostics.Options == disabled
        && overridden.TemporalDiagnostics.Options == disabled
        && replay.TemporalDiagnostics.AnalyzedWindows == 0
        && recording.Frames.All(item => item.Radio.Options.Temporal == invalid),
        "Replay must disable invalid temporal combinations without changing the recording or base detections.");

    foreach (var bad in new[] { invalid with { SampleRateHz = 0 }, invalid with { Mode = (SsbTemporalMode)999 } })
    {
        var rejected = false;
        try { SsbTemporalAnalyzer.Replay(recording, bad); }
        catch (ArgumentOutOfRangeException) { rejected = true; }
        Require(rejected, "Replay accepted an invalid individual temporal option.");
    }
}

var tests = new (string Name, Action Run)[]
{
    ("noise percentile selection", NoisePercentileSelection),
    ("USB and API", UsbAndApi),
    ("LSB", Lsb),
    ("irregular single transmission", Irregular),
    ("noise, CW and impulse", Rejections),
    ("resolution and sensitivity", ResolutionAndSensitivity),
    ("configuration and stream changes", ConfigurationChanges),
    ("untrusted and discontinuous frames", UntrustedAndDiscontinuous),
    ("absolute frequencies near zero", NearZero),
    ("input buffer reuse and clock rollback", BufferReuseAndClock),
    ("concurrent snapshots and reset", Concurrency),
    ("time aggregation and linear power", Aggregation),
    ("frequency raster", FrequencyRaster),
    ("stabilization parameters", StabilizationParameters),
    ("stabilization history and activity", StabilizationHistoryAndActivity),
    ("stabilization suppression and SEEK", StabilizationSuppressionAndSeek),
    ("stabilization directional tracking", StabilizationDirectionalTracking),
    ("stabilization directional modes", StabilizationDirectionalModes),
    ("stabilization directional strength", StabilizationDirectionalStrength),
    ("stabilization energy adaptation", StabilizationEnergyAdaptation),
    ("stabilization tracking recovery", StabilizationTrackingRecovery),
    ("stabilization worker configuration", StabilizationWorker),
    ("stabilization worker RX TX transitions", StabilizationWorkerTransmitTransitions),
    ("adjacent emission experimental pass", AdjacentEmissionAlgorithm),
    ("SSB preset catalog", SsbPresetCatalogChecks),
    ("temporal option validation", TemporalOptionValidation),
    ("temporal replay invalid dependencies", TemporalReplayInvalidDependencies),
    ("threshold regulation and diagnostics", ThresholdRegulation),
    ("classification option independence", ClassificationOptionIndependence),
    ("worker nonblocking concurrency", WorkerConcurrencyChecks.Run),
    ("harmonic carrier analysis", HarmonicAnalysisChecks.Run),
    ("worker mask concurrency", WorkerMaskConcurrencyChecks.Run),
    ("worker startup result delay", WorkerConcurrencyChecks.StartupResultsDelay),
    ("worker live SSB range filtering", WorkerConcurrencyChecks.RangeFilterConfiguration),
    ("worker live SSB range processing", LiveIaruRangeFiltering),
    ("worker controlled sequence", () => WorkerConcurrencyChecks.Sequence(i =>
        Frame(i, new Signal(14_200_000, SsbMode.Usb)))),
    ("worker dispose and configuration stress", WorkerConcurrencyChecks.DisposeAndConfigurationStress),
    ("worker center change", WorkerConcurrencyChecks.CenterChangeDiscardsInFlight),
    ("worker fault recovery", WorkerConcurrencyChecks.FaultRecovery),
    ("temporal configuration independence", WorkerConcurrencyChecks.TemporalConfiguration),
    ("real SSB acquisition integration", () => SsbAcquisitionIntegrationChecks.RunAsync().GetAwaiter().GetResult()),
    ("continuous narrowband rejection", NarrowbandChecks.Run),
    ("IARU Region 1 SSB ranges", IaruRegion1SsbRangeFilter),
    ("stationary emission rejection", StationaryEmissionRejection),
    ("temporal stationary emission rejection", TemporalStationaryEmissionRejection),
    ("detection combination", SsbCombinationChecks.Run),
    ("confidence estimator", SsbConfidenceChecks.Run),
    ("low threshold interference", LowThresholdInterference),
    ("edge and shape algorithm", () => EdgeShapeAlgorithm()),
    ("time-frequency temporal evidence", () => EdgeShapeAlgorithm(temporalOnly: true)),
    ("time-frequency corrections", TemporalCorrections),
    ("time-frequency resolution comparison", TemporalResolutionComparison),
    ("time-frequency worker benchmark", () => TemporalWorkerBenchmark()),
    ("time-frequency directional benchmark", () => TemporalWorkerBenchmark(directional: true)),
    ("time-frequency ring overload recovery", TemporalRingRecovery),
    ("time-frequency resolution scenarios", TemporalResolutionScenarios),
    ("symmetric USB", SymmetricUsb),
    ("symmetric LSB", SymmetricLsb),
    ("SSB leakage strengths", LeakageStrengths),
    ("recording and offline replay", RecordingRoundtrip),
    ("recording failure handling", RecordingFailures),
    ("diagnostics observational snapshots", DiagnosticSnapshots),
    ("diagnostics freeze and export", DiagnosticFreezeAndExport),
    ("benchmark", Benchmark)
};
int passed = 0, failures = 0, expectedFailures = 0, unexpectedPasses = 0;
foreach (var (name, run) in tests)
{
    bool expectedFailure = name is "symmetric USB" or "symmetric LSB";
    if (args.Length == 1 && ((args[0] == "--stabilization-only" && !name.StartsWith("stabilization", StringComparison.Ordinal))
        || (args[0] == "--performance-only" && name is not
            ("noise percentile selection" or "time-frequency corrections" or "time-frequency ring overload recovery"
            or "diagnostics observational snapshots" or "diagnostics freeze and export"
            or "detection combination" or "real SSB acquisition integration")
            && !name.StartsWith("worker ", StringComparison.Ordinal)
            && name != "temporal configuration independence")
        || (args[0] == "--edge-only" && name is not ("edge and shape algorithm" or "symmetric USB"))
        || (args[0] == "--temporal-only" && name != "time-frequency temporal evidence")
        || (args[0] == "--temporal-corrections-only" && name != "time-frequency corrections")
        || (args[0] == "--temporal-resolution-only" && name != "time-frequency resolution comparison")
        || (args[0] == "--temporal-worker-benchmark" && name != "time-frequency worker benchmark")
        || (args[0] == "--temporal-ring-recovery" && name != "time-frequency ring overload recovery")
        || (args[0] == "--temporal-scenarios-only" && name != "time-frequency resolution scenarios")
        || (args[0] == "--thresholds-only" && name is not ("threshold regulation and diagnostics" or "classification option independence" or "low threshold interference"))
        || (args[0] == "--presets-only" && name != "SSB preset catalog")
        || (args[0] == "--temporal-validation-only" && name is not ("temporal option validation" or "temporal replay invalid dependencies"))
        || (args[0] == "--acquisition-integration-only" && name != "real SSB acquisition integration")
        || (args[0] == "--narrowband-only" && name != "continuous narrowband rejection")
        || (args[0] == "--iaru-filters-only" && name is not ("continuous narrowband rejection"
            or "IARU Region 1 SSB ranges" or "stationary emission rejection"
            or "temporal stationary emission rejection"))
        || (args[0] == "--stationary-only" && name is not ("stationary emission rejection" or "temporal stationary emission rejection"))
        || (args[0] == "--confidence-only" && name != "confidence estimator")
        || (args[0] == "--energy-adaptation-only" && name != "stabilization energy adaptation")
        || (args[0] == "--directional-modes-only" && name != "stabilization directional modes")
        || (args[0] == "--directional-perf-only" && name is not
            ("time-frequency worker benchmark" or "time-frequency directional benchmark"))
        || (args[0] == "--combination-only" && name != "detection combination")
        || (args[0] == "--worker-concurrency-only" && name is not ("worker nonblocking concurrency" or "worker mask concurrency" or "worker live SSB range filtering" or "worker live SSB range processing" or "worker controlled sequence" or "worker dispose and configuration stress" or "worker center change" or "worker fault recovery" or "temporal configuration independence"))
        || (args[0] == "--worker-mask-concurrency-only" && name != "worker mask concurrency")
        || (args[0] == "--worker-startup-delay-only" && name != "worker startup result delay")
        || (args[0] == "--symmetry-only" && name is not ("edge and shape algorithm" or "symmetric USB" or "symmetric LSB"))
        || (args[0] == "--leakage-only" && name != "SSB leakage strengths")
        || (args[0] == "--diagnostics-only" && !name.StartsWith("diagnostics", StringComparison.Ordinal))))
        continue;
    try
    {
        run();
        if (expectedFailure) { unexpectedPasses++; Console.Error.WriteLine("XPASS " + name); }
        else { passed++; Console.WriteLine("PASS " + name); }
    }
    catch (SymmetricClassificationException e) when (expectedFailure)
    {
        expectedFailures++;
        Console.WriteLine("XFAIL " + name + ": " + e.Message);
    }
    catch (Exception e) { failures++; Console.Error.WriteLine("FAIL " + name + ": " + e); }
}
Console.WriteLine($"Summary: PASS {passed}, FAIL {failures}, XFAIL {expectedFailures}, XPASS {unexpectedPasses}");
return failures == 0 && unexpectedPasses == 0 ? 0 : 1;

static void RequireSymmetricRejection(bool condition, string message)
{
    if (!condition) throw new SymmetricClassificationException(message);
}

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static DateTime Epoch() => new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

static FtxSpectrumFrame Frame(int tick, params Signal[] signals) =>
    SsbTestFixtures.Frame(tick, signals);

static FtxSpectrumFrame MakeFrame(int tick, ulong center, uint rate, ushort fft, int bins, uint stream,
    params Signal[] signals) => SsbTestFixtures.MakeFrame(tick, center, rate, fft, bins, stream, signals);

static void Feed(SsbSignalDetector detector, SsbMode mode, int firstTick, int lastTick,
    Func<int, FtxSpectrumFrame> frames, int sensitivity = 50, SsbDetectorOptions? options = null, bool diagnostics = false)
{
    for (int t = firstTick; t <= lastTick; t++)
        detector.Process(frames(t), mode, sensitivity, Epoch().AddMilliseconds(250 * t), options, diagnostics);
}

static SsbDetection Near(SsbSignalDetector detector, long frequency, int tolerance = 500)
{
    var nearest = detector.FindNearest(frequency);
    Require(nearest != null && Math.Abs(nearest.FrequencyHz - frequency) <= tolerance,
        $"missing {frequency}; found: {string.Join(", ", detector.GetSnapshot().Select(x => $"{x.FrequencyHz} (shape {x.MatchScore:F2}, SNR {x.SignalToNoiseDb:F1})"))}; "
        + $"edges: {string.Join("; ", detector.GetProfile()?.Edges?.Select(e => $"{e.EdgeFrequencyHz:F0} score={e.Score:F2} asym={e.AsymmetryDb:F1} contrast={e.EdgeContrastDb:F1} eligible={e.Eligible}") ?? [])}");
    return nearest!;
}

static void UsbAndApi()
{
    var d = new SsbSignalDetector();
    var s = new Signal(14_200_000, SsbMode.Usb);
    Feed(d, SsbMode.Usb, 0, 16, t => Frame(t, s));
    var found = Near(d, s.Carrier);
    Require(d.GetSnapshot().Count == 1, "expected one USB signal");
    Require(found.Mode == SsbMode.Usb && found.FrequencyHz % 100 == 0, "mode or raster");
    Require(found.MatchScore > 0 && found.MatchScore <= 1 && found.SignalToNoiseDb > 4 &&
        found.BandwidthHz >= 900 && found.BandwidthHz <= 2500, "invalid measurements");
    Require(found.FirstDetectedUtc.Kind == DateTimeKind.Utc && found.FirstDetectedUtc <= found.LastDetectedUtc, "timestamps");
    var snapshot = d.GetSnapshot();
    d.Reset();
    Require(d.GetSnapshot().Count == 0 && d.FindNearest(s.Carrier) == null && snapshot.Count == 1, "reset/snapshot");
}

static void Lsb()
{
    var d = new SsbSignalDetector();
    var s = new Signal(14_201_000, SsbMode.Lsb);
    Feed(d, SsbMode.Lsb, 0, 16, t => Frame(t, s));
    Require(Near(d, s.Carrier).Mode == SsbMode.Lsb, "LSB mode");
    var wrong = new SsbSignalDetector();
    Feed(wrong, SsbMode.Usb, 0, 16, t => Frame(t, s));
    Require(!wrong.GetSnapshot().Any(x => Math.Abs(x.FrequencyHz - s.Carrier) <= 500), "LSB matched as USB at carrier");
}

static void Irregular()
{
    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    foreach (long carrier in new long[] { 14_198_700, 14_200_000, 14_203_100 })
    {
        var detector = new SsbSignalDetector();
        var signal = new Signal(carrier, mode, Irregular: true);
        Feed(detector, mode, 0, 20, t => Frame(t, signal));
        Near(detector, signal.Carrier);
        Require(detector.GetSnapshot().Count == 1, "irregular spectrum produced duplicate detections: " +
            string.Join(", ", detector.GetSnapshot().Select(x => $"{x.FrequencyHz}({x.MatchScore:F2}/{x.SignalToNoiseDb:F1}/{x.BandwidthHz:F0})")));
    }
}

static void Rejections()
{
    var noise = new SsbSignalDetector();
    Feed(noise, SsbMode.Usb, 0, 24, t => Frame(t));
    Require(noise.GetSnapshot().Count == 0, "noise detected");
    var cw = new SsbSignalDetector();
    Feed(cw, SsbMode.Usb, 0, 24, t => Frame(t, new Signal(14_200_000, SsbMode.Usb, Cw: true)));
    Require(cw.GetSnapshot().Count == 0, "CW detected");
    var impulse = new SsbSignalDetector();
    Feed(impulse, SsbMode.Usb, 0, 24, t => t == 12 ? Frame(t, new Signal(14_200_000, SsbMode.Usb)) : Frame(t));
    Require(impulse.GetSnapshot().Count == 0, "impulse detected");
}

static void ResolutionAndSensitivity()
{
    var signal = new Signal(14_200_000, SsbMode.Usb);
    foreach (var (rate, fft, bins) in new (uint, ushort, int)[] { (48_000, 256, 256), (48_000, 1024, 1024) })
    {
        var detector = new SsbSignalDetector();
        Feed(detector, SsbMode.Usb, 0, 12, t => MakeFrame(t, 14_200_000, rate, fft, bins, 1, signal));
        Near(detector, signal.Carrier, 500);
    }

    var weak = new Signal(14_200_000, SsbMode.Usb, Level: 5);
    var low = new SsbSignalDetector();
    var high = new SsbSignalDetector();
    Feed(low, SsbMode.Usb, 0, 16, t => Frame(t, weak), sensitivity: 0);
    Feed(high, SsbMode.Usb, 0, 16, t => Frame(t, weak), sensitivity: 100);
    Require(low.GetSnapshot().Count == 0, "weak signal exceeded low sensitivity threshold");
    Near(high, weak.Carrier, 600);
}

static void ConfigurationChanges()
{
    var d = new SsbSignalDetector();
    var s = new Signal(14_200_000, SsbMode.Usb);
    var options = EdgeOptions();
    Feed(d, SsbMode.Usb, 0, 16, t => Frame(t, s), options: options);
    var beforeShift = Near(d, s.Carrier);
    d.Process(MakeFrame(17, 14_205_000, 48_000, 512, 512, 1), SsbMode.Usb, 50,
        Epoch().AddMilliseconds(4250), options);
    var afterShift = Near(d, s.Carrier);
    Require(afterShift.FirstDetectedUtc == beforeShift.FirstDetectedUtc,
        "centre shift replaced an existing track");
    Feed(d, SsbMode.Usb, 18, 30, t => MakeFrame(t, 14_205_000, 48_000, 512, 512, 1, s), options: options);
    Near(d, s.Carrier);
    d.Process(MakeFrame(31, 14_200_000, 48_000, 512, 256, 1), SsbMode.Usb, 50,
        Epoch().AddMilliseconds(7750), options);
    Require(d.GetSnapshot().Count == 0, "width change retained track");
    Feed(d, SsbMode.Usb, 32, 44, t => MakeFrame(t, 14_200_000, 48_000, 512, 256, 1, s), options: options);
    Near(d, s.Carrier);
    d.Process(MakeFrame(45, 14_200_000, 48_000, 512, 256, 2), SsbMode.Usb, 50,
        Epoch().AddMilliseconds(11250), options);
    Require(d.GetSnapshot().Count == 0, "stream change retained track");
    Feed(d, SsbMode.Usb, 46, 58, t => MakeFrame(t, 14_200_000, 48_000, 512, 256, 2, s), options: options);
    Near(d, s.Carrier);
    d.Process(MakeFrame(59, 14_200_000, 48_000, 1024, 256, 2), SsbMode.Usb, 50,
        Epoch().AddMilliseconds(14750), options);
    Require(d.GetSnapshot().Count == 0, "FFT resolution change retained track");
}

static void UntrustedAndDiscontinuous()
{
    var detector = new SsbSignalDetector();
    var signal = new Signal(14_200_000, SsbMode.Usb);
    Feed(detector, SsbMode.Usb, 0, 12, t => Frame(t, signal));
    var beforeUntrusted = Near(detector, signal.Carrier);
    detector.Process(Frame(13, signal) with { FrequencyTrusted = false }, SsbMode.Usb, 50, Epoch().AddMilliseconds(3250));
    var afterUntrusted = Near(detector, signal.Carrier);
    Require(afterUntrusted.FirstDetectedUtc == beforeUntrusted.FirstDetectedUtc
        && afterUntrusted.LastDetectedUtc == beforeUntrusted.LastDetectedUtc,
        "untrusted frame changed the existing track");
    Feed(detector, SsbMode.Usb, 14, 14, t => Frame(t, signal));
    Feed(detector, SsbMode.Usb, 15, 25, t => Frame(t, signal));
    Near(detector, signal.Carrier);
    int start = 26;
    foreach (ushort flags in new ushort[] { 3, 5 })
    {
        for (int t = start; t < start + 3; t++)
        {
            detector.Process(Frame(t, signal) with { Flags = flags }, SsbMode.Usb, 50, Epoch().AddMilliseconds(250 * t));
            Require(detector.GetSnapshot().Count == 0, "repeated discontinuity flags mixed frames");
        }
        Feed(detector, SsbMode.Usb, start + 3, start + 14, t => Frame(t, signal));
        Near(detector, signal.Carrier);
        start += 15;
    }
}

static void NearZero()
{
    var detector = new SsbSignalDetector();
    var signal = new Signal(10_000, SsbMode.Usb);
    Feed(detector, SsbMode.Usb, 0, 16, t => MakeFrame(t, 10_000, 48_000, 512, 512, 1, signal));
    Near(detector, signal.Carrier);
    Require(detector.GetSnapshot().All(x => x.FrequencyHz >= 0), "negative RF frequency");
}

static void BufferReuseAndClock()
{
    var detector = new SsbSignalDetector();
    var signal = new Signal(14_200_000, SsbMode.Usb);
    for (int t = 0; t <= 12; t++)
    {
        var frame = Frame(t, signal);
        detector.Process(frame, SsbMode.Usb, 50, Epoch().AddMilliseconds(250 * t));
        Array.Clear(frame.SpectrumData);
    }
    Near(detector, signal.Carrier);
    detector.Process(Frame(0), SsbMode.Usb, 50, Epoch());
    Require(detector.GetSnapshot().Count == 0, "clock rollback retained track");
}

static void Concurrency()
{
    var d = new SsbSignalDetector();
    var s = new Signal(14_200_000, SsbMode.Usb);
    var writer = Task.Run(() => Feed(d, SsbMode.Usb, 0, 40, t => Frame(t, s)));
    var reader = Task.Run(() =>
    {
        for (int i = 0; i < 1000; i++)
        {
            _ = d.GetSnapshot();
            _ = d.FindNearest(s.Carrier);
            if (i % 31 == 0) d.Reset();
        }
    });
    Task.WaitAll(writer, reader);
    Feed(d, SsbMode.Usb, 41, 56, t => Frame(t, s));
    Near(d, s.Carrier);
}

static void Benchmark()
{
    foreach (var (rate, fft, bins) in new (uint, ushort, ushort)[]
    {
        (192_000, 2048, 2048), (192_000, 16384, 16384),
        (388_888, 16384, 2048), (555_555, 16384, 16384)
    })
    {
        {
            var detector = new SsbSignalDetector();
            var signal = new Signal(14_200_000, SsbMode.Usb);
            var timings = new List<double>();
            var options = new SsbDetectorOptions();
            for (int t = 0; t < 28; t++)
            {
                var frame = MakeFrame(t, 14_200_000, rate, fft, bins, 1, signal);
                long start = Stopwatch.GetTimestamp();
                detector.Process(frame, SsbMode.Usb, 50, Epoch().AddMilliseconds(250 * t), options);
                if (t >= 12) timings.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            Console.WriteLine($"  Edge & Shape: {bins}/{fft} bins, {rate} Sa/s: mean {timings.Average():F1}, max {timings.Max():F1} ms/frame");
        }
    }
}

static void Aggregation()
{
    var samples = Enumerable.Range(0, 11).Select(i => (byte)(100 + i)).ToArray();
    foreach (var (method, index) in new[]
    {
        (SsbAggregationMethod.Median, 5), (SsbAggregationMethod.Percentile70, 7),
        (SsbAggregationMethod.Percentile75, 7), (SsbAggregationMethod.Percentile80, 8),
        (SsbAggregationMethod.Percentile90, 9)
    })
    {
        double actual = SsbSignalDetector.Aggregate((byte[])samples.Clone(), method);
        double expected = -160 + samples[index] * 128d / 255;
        Require(Math.Abs(actual - expected) < 1e-10, $"wrong percentile {method}");
    }
    byte[] levels = [80, 120];
    double db0 = -160 + levels[0] * 128d / 255;
    double db1 = -160 + levels[1] * 128d / 255;
    double powerMean = 10 * Math.Log10((Math.Pow(10, db0 / 10) + Math.Pow(10, db1 / 10)) / 2);
    Require(Math.Abs(SsbSignalDetector.Aggregate(levels, SsbAggregationMethod.MeanPower) - powerMean) < 1e-9,
        "power mean is not calculated in linear units");
}

static void RecordingRoundtrip()
{
    var path = Path.Combine(Path.GetTempPath(), "ssb-recording-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        using var recorder = new SsbSpectrumRecorder(TimeSpan.FromMilliseconds(2100));
        using var completed = new ManualResetEventSlim();
        string? status = null;
        recorder.StatusChanged += message => { status = message; completed.Set(); };
        var options = new SsbDetectorOptions(SsbAggregationMethod.Percentile80, 0.5, 1)
        {
            ExperimentalSensitivityEnabled = true,
            LevelExponent = 0.75,
            MinimumMatchScore = 0.12
        };
        var radio = new SsbRecordingRadioState("LSB", 14_200_000, true, 70, options, true, 2000);
        recorder.UpdateRadio(radio);
        Require(recorder.Start(path), "recorder did not start");
        Require(!recorder.Start(path), "recorder allowed concurrent recordings");
        var signal = new Signal(14_200_000, SsbMode.Lsb);
        for (int i = 0; i < 22; i++)
        {
            if (i == 5)
                recorder.UpdateRadio(radio with { FrequencyHz = 14_201_000 });
            recorder.Observe(Frame(i, signal), i == 21);
            Thread.Sleep(80);
        }
        Require(completed.Wait(TimeSpan.FromSeconds(5)), "recording did not complete");
        Require(status?.StartsWith("Zapisano ramki widma:", StringComparison.Ordinal) == true,
            "recording failed: " + status);
        var recording = JsonSerializer.Deserialize<SsbRecording>(File.ReadAllText(path))!;
        Require(recording.FormatVersion == 1 && recording.Frames.Count == 22,
            "recording did not preserve all frames");
        var first = recording.Frames[0];
        Require(first.Radio.Mode == "LSB" && first.Radio.FrequencyHz == 14_200_000
            && first.Radio.Sensitivity == 70 && first.Radio.Options == options
            && first.BinSpacingHz == 48000d / 512
            && first.FirstBinFrequencyHz == 14_176_000
            && first.SpectrumData.SequenceEqual(Frame(0, signal).SpectrumData)
            && recording.Frames[5].Radio.FrequencyHz == 14_201_000
            && recording.Frames[^1].IsTransmitting,
            "recording metadata or raw bins changed");
        var detector = new SsbSignalDetector();
        foreach (var item in recording.Frames.Where(f => !f.IsTransmitting))
        {
            var replay = new FtxSpectrumFrame(item.ProtocolVersion, item.Flags, item.SequenceNumber, item.StreamId,
                item.SourceTimestampUs, item.CenterFrequencyHz, item.SampleRateHz, item.FftSize,
                item.SpectrumData, item.FrequencyTrusted);
            detector.Process(replay, SsbMode.Lsb, item.Radio.Sensitivity, item.ReceivedUtc, item.Radio.Options);
        }
        Near(detector, signal.Carrier);
        Require(Replay(recording).Any(f => Math.Abs(f - signal.Carrier) <= 500),
            "recording could not be replayed");
        var edgeFrequencies = Replay(recording);
        Require(edgeFrequencies.Any(f => Math.Abs(f - signal.Carrier) <= 500),
            $"edge replay comparison failed: {string.Join(",", edgeFrequencies)}");
    }
    finally
    {
        if (File.Exists(path)) File.Delete(path);
    }
}

static void RecordingFailures()
{
    var path = Path.Combine(Path.GetTempPath(), "ssb-missing-" + Guid.NewGuid().ToString("N"), "recording.json");
    using (var recorder = new SsbSpectrumRecorder(TimeSpan.FromMilliseconds(100)))
    using (var completed = new ManualResetEventSlim())
    {
        string? status = null;
        recorder.StatusChanged += message => { status = message; completed.Set(); };
        Require(recorder.Start(path), "empty recording did not start");
        Require(completed.Wait(TimeSpan.FromSeconds(5))
            && status == "Nie zapisano widma: brak ramek SDR." && !File.Exists(path),
            "empty recording was not reported");
        completed.Reset();
        Require(recorder.Start(path), "recording did not restart after empty capture");
        recorder.Observe(Frame(0), false);
        Require(completed.Wait(TimeSpan.FromSeconds(5))
            && status?.StartsWith("Nie można zapisać widma:", StringComparison.Ordinal) == true
            && !File.Exists(path), "recording write failure was not reported");
    }
    using (var recorder = new SsbSpectrumRecorder(TimeSpan.FromSeconds(5)))
    {
        string? status = null;
        recorder.StatusChanged += message => status = message;
        Require(recorder.Start(path), "overflow test did not start");
        var frame = Frame(0);
        for (int i = 0; i <= 2048; i++)
            recorder.Observe(frame, false);
        Require(status == "Przekroczono limit pamięci zapisu widma." && !File.Exists(path),
            "recording frame limit was not reported");
    }
}

static void VerifyDiagnosticReplay(SsbDiagnosticSnapshot snapshot)
{
    Require(snapshot.FormatVersion == 1, "unsupported diagnostic snapshot format");
    var detector = new SsbSignalDetector();
    detector.RestoreDiagnosticState(snapshot.Before);
    Require(detector.Process(snapshot.Frame, snapshot.Mode, snapshot.Sensitivity, snapshot.AnalysisUtc,
        snapshot.Options, diagnostics: true), "snapshot replay did not analyze");
    var replay = detector.GetProfile()!.Snapshot!;
    string Json<T>(T value) => JsonSerializer.Serialize(value, SsbDiagnosticExport.JsonOptions);
    Require(Json(replay.After) == Json(snapshot.After), "replay tracking state differs");
    Require(Json(replay.Candidates) == Json(snapshot.Candidates), "replay candidate decisions differ");
    Require(replay.AggregatedDbFs.SequenceEqual(snapshot.AggregatedDbFs)
        && replay.SmoothedDbFs.SequenceEqual(snapshot.SmoothedDbFs)
        && replay.LiveDbFs.SequenceEqual(snapshot.LiveDbFs)
        && replay.ScoreCurve.SequenceEqual(snapshot.ScoreCurve), "replay processing stages differ");
}

static void DiagnosticSnapshots()
{
    var statuses = new HashSet<SsbCandidateStatus>();
    foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
    {
        var enabled = new SsbSignalDetector();
        var disabled = new SsbSignalDetector();
        for (int t = 0; t <= 40; t++)
        {
            var options = EdgeOptions() with { MinimumSeparationHz = t < 24 ? 1000 : 3000 };
            var frame = Frame(t,
                new Signal(14_198_000 + (t >= 16 ? 300 : 0), mode, Level: 26, BandwidthHz: 2700),
                new Signal(14_201_000, mode, Level: 14, BandwidthHz: 2500));
            if (t >= 32)
                frame = frame with { CenterFrequencyHz = 14_200_037 };
            var now = Epoch().AddMilliseconds(t * 250);
            var a = enabled.Process(frame, mode, 50, now, options, diagnostics: true);
            var b = disabled.Process(frame, mode, 50, now, options, diagnostics: false);
            Require(a == b && enabled.GetSnapshot().SequenceEqual(disabled.GetSnapshot()),
                $"diagnostics changed detector results at {mode}/{t}");
            Require(disabled.GetProfile() is null, "disabled diagnostics collected a profile");
            if (enabled.GetProfile()?.Snapshot is not { } snapshot)
                continue;
            Require(snapshot.Candidates.Count == snapshot.ScoreCurve.Count
                && snapshot.Valid.Count == frame.SpectrumData.Length
                && snapshot.AlignedHistory[^1].Time == now, "snapshot contains mixed runs");
            Require(snapshot.Frame.SequenceNumber == frame.SequenceNumber
                && snapshot.FirstBinCenterHz == frame.FirstBinCenterHz
                && snapshot.BinSpacingHz == frame.BinSpacingHz, "snapshot frequency metadata differs");
            foreach (var candidate in snapshot.Candidates)
            {
                statuses.Add(candidate.Status);
                var main = candidate.Regions.Single(r => r.Role == "Main");
                var tail = candidate.Regions.Single(r => r.Role == "TailPenalty");
                var opposite = candidate.Regions.Single(r => r.Role == "OppositePenalty");
                var inside = candidate.Regions.Single(r => r.Role == "EdgeInside");
                var outside = candidate.Regions.Single(r => r.Role == "EdgeOutside");
                var sign = mode == SsbMode.Usb ? 1 : -1;
                var width = candidate.Components["WidthHz"];
                void Range(SsbAnalysisRegion region, double start, double end)
                {
                    var a = candidate.EdgeHz + sign * start;
                    var b = candidate.EdgeHz + sign * end;
                    Require(region.StartHz == Math.Min(a, b) && region.EndHz == Math.Max(a, b),
                        $"incorrect {mode} {region.Role} analysis range");
                }
                Range(main, 0, width);
                Range(tail, width, width + 600);
                Range(opposite, -3000, -300);
                Range(inside, 80, 480);
                Range(outside, -420, -80);
                var failures = candidate.Measurements.Where(m => !m.Passed).Select(m => m.Name).ToArray();
                if (candidate.Status == SsbCandidateStatus.ClassificationRejected)
                    Require(failures.Length > 0 && candidate.Reason == string.Join(", ", failures),
                        "classification reason differs from evaluated thresholds");
                if (candidate.Status == SsbCandidateStatus.NmsRejected)
                    Require(candidate.ConflictHz is not null && candidate.ConflictHz != candidate.EdgeHz
                        && candidate.Reason is "SameMainRegion" or "NearbyOverlappingEdge" or "MinimumSeparation" or "TrackMinimumSeparation",
                        "NMS rejection has no real conflict");
                if (candidate.Status == SsbCandidateStatus.StabilizationBlocked)
                    Require(candidate.BeforeSelection && candidate.Reason.Length > 0
                        && candidate.Reason != "AwaitingTrackUpdate", "blocked update lacks its exact reason");
            }
            if (t is 16 or 40)
                VerifyDiagnosticReplay(snapshot);
        }
    }
    var conflicts = new SsbSignalDetector();
    for (int t = 0; t <= 20; t++)
    {
        conflicts.Process(Frame(t, new Signal(14_198_000, SsbMode.Usb, Level: 26,
            BandwidthHz: 3500, Irregular: true)), SsbMode.Usb, 100, Epoch().AddMilliseconds(t * 250),
            EdgeOptions() with { SmoothingHz = 50, MinimumEdgeProminenceDb = 0.5,
                RequiredAsymmetryDb = 0, LeakageTolerancePercent = 100 }, diagnostics: true);
        if (conflicts.GetProfile()?.Snapshot is { } snapshot)
            foreach (var candidate in snapshot.Candidates.Where(c => c.Status == SsbCandidateStatus.NmsRejected))
            {
                statuses.Add(candidate.Status);
                Require(candidate.ConflictHz is not null && snapshot.Candidates.Any(c => c.EdgeHz == candidate.ConflictHz),
                    "conflict does not point to an evaluated candidate");
            }
    }
    Require(statuses.Contains(SsbCandidateStatus.Accepted)
        && statuses.Contains(SsbCandidateStatus.ClassificationRejected)
        && statuses.Contains(SsbCandidateStatus.StabilizationBlocked)
        && statuses.Contains(SsbCandidateStatus.NmsRejected), "synthetic cases did not exercise candidate stages: " + string.Join(", ", statuses));
}

static void DiagnosticFreezeAndExport()
{
    var detector = new SsbSignalDetector();
    Feed(detector, SsbMode.Usb, 0, 20, t => Frame(t,
        new Signal(14_198_000, SsbMode.Usb, Level: 22)), options: EdgeOptions(), diagnostics: true);
    var presentation = new SsbDiagnosticPresentation();
    Require(!presentation.Freeze(), "empty presentation was frozen");
    presentation.Update(detector.GetProfile(), 14_200_000, 10_000);
    var original = presentation.Profile!.Snapshot!;
    Require(presentation.Freeze(), "usable diagnostic presentation did not freeze");
    var originalJson = JsonSerializer.Serialize(original, SsbDiagnosticExport.JsonOptions);
    Feed(detector, SsbMode.Usb, 21, 40, t => Frame(t,
        new Signal(14_204_000, SsbMode.Usb, Level: 22)), options: EdgeOptions(), diagnostics: true);
    presentation.Update(detector.GetProfile(), 14_205_000, 6000);
    Require(ReferenceEquals(presentation.Profile!.Snapshot, original)
        && presentation.CenterHz == 14_200_000 && presentation.WidthHz == 10_000,
        "freeze changed curves, candidates or frequency axis");
    Require(detector.GetProfile()!.Snapshot!.AnalysisUtc > original.AnalysisUtc
        && detector.GetSnapshot().Any(d => d.FrequencyHz > 14_202_000),
        "presentation freeze stopped detection");
    var path = Path.Combine(Path.GetTempPath(), "ssb-snapshot-" + Guid.NewGuid().ToString("N") + ".json");
    try
    {
        SsbDiagnosticExport.SaveAsync(path, original).GetAwaiter().GetResult();
        var restored = JsonSerializer.Deserialize<SsbDiagnosticSnapshot>(File.ReadAllText(path), SsbDiagnosticExport.JsonOptions)!;
        Require(JsonSerializer.Serialize(restored, SsbDiagnosticExport.JsonOptions) == originalJson,
            "snapshot export lost candidates, tracking state, FFT history or metadata");
        Require(!string.IsNullOrEmpty(restored.ApplicationVersion), "application version is absent");
        VerifyDiagnosticReplay(restored);
    }
    finally { if (File.Exists(path)) File.Delete(path); }
    presentation.Resume();
    presentation.Update(detector.GetProfile(), 14_205_000, 6000);
    Require(ReferenceEquals(presentation.Profile, detector.GetProfile())
        && presentation.CenterHz == 14_205_000, "resume did not return to live diagnostics");
}

static IReadOnlyList<long> Replay(SsbRecording recording)
{
    var detector = new SsbSignalDetector();
    var frequencies = new SortedSet<long>();
    SsbRecordingRadioState? previous = null;
    DateTime? lastTime = null;
    foreach (var item in recording.Frames)
    {
        if (!item.Radio.DetectionEnabled
            || !Enum.TryParse<SsbMode>(item.Radio.Mode, true, out var mode))
        {
            detector.Reset();
            previous = null;
            lastTime = null;
            continue;
        }
        if (item.IsTransmitting || !item.FrequencyTrusted)
            continue;
        if (previous is null || previous.Mode != item.Radio.Mode
            || (lastTime.HasValue && (item.ReceivedUtc - lastTime.Value).TotalMilliseconds > item.Radio.DataTimeoutMilliseconds))
            detector.Reset();
        previous = item.Radio;
        lastTime = item.ReceivedUtc;
        var frame = new FtxSpectrumFrame(item.ProtocolVersion, item.Flags, item.SequenceNumber,
            item.StreamId, item.SourceTimestampUs, item.CenterFrequencyHz, item.SampleRateHz,
            item.FftSize, item.SpectrumData, item.FrequencyTrusted);
        detector.Process(frame, mode, item.Radio.Sensitivity, item.ReceivedUtc, item.Radio.Options);
        foreach (var detection in detector.GetSnapshot())
            frequencies.Add(detection.FrequencyHz);
    }
    return frequencies.ToArray();
}

internal sealed class SymmetricClassificationException(string message) : Exception(message);

internal readonly record struct Signal(long Carrier, SsbMode Mode, double Level = 16, bool Cw = false,
    bool Irregular = false, int BandwidthHz = 2500, double LeakageDb = -200, bool Symmetric = false);
namespace FTX1Control.Services
{
    // The protocol frame's optional diagnostic field is irrelevant to this isolated test project.
    internal sealed class SdrFrameTiming { }
}
