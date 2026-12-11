using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Services;

if (args.Length > 0 && args[0] is "--replay" or "--compare")
{
    if (args.Length != 2)
    {
        Console.Error.WriteLine("Usage: --replay|--compare <recording.json>");
        return 2;
    }
    try
    {
        var recording = JsonSerializer.Deserialize<SsbRecording>(File.ReadAllText(args[1]))
            ?? throw new InvalidDataException("Empty recording.");
        if (recording.FormatVersion != 1)
            throw new InvalidDataException("Unsupported recording version.");
        if (args[0] == "--compare")
        {
            foreach (var algorithm in new[] { SsbDetectorAlgorithm.TemplateMatching, SsbDetectorAlgorithm.EdgeShape })
                Console.WriteLine($"{algorithm}: {string.Join(", ", Replay(recording, algorithm))} Hz");
        }
        else
        {
            var replay = Replay(recording);
            Console.WriteLine($"Replayed {recording.Frames.Count} frames; detected RF carriers: {string.Join(", ", replay)} Hz");
        }
        return 0;
    }
    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
        or JsonException or InvalidDataException or ArgumentException)
    {
        Console.Error.WriteLine($"Replay failed: {exception.Message}");
        return 1;
    }
}

static SsbDetectorOptions EdgeOptions(double offset = 300, SsbDiagnosticView view = SsbDiagnosticView.MatchScore) =>
    new(Algorithm: SsbDetectorAlgorithm.EdgeShape, CarrierOffsetHz: offset, DiagnosticView: view);

static void EdgeShapeAlgorithm()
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

    var symmetric = new SsbSignalDetector();
    Feed(symmetric, SsbMode.Usb, 0, 24, t => Frame(t,
        new Signal(14_200_000, SsbMode.Usb, Level: 22, Symmetric: true)), options: EdgeOptions(), diagnostics: true);
    Require(symmetric.GetSnapshot().Count == 0, "symmetric spectrum was accepted as SSB: "
        + string.Join(";", symmetric.GetSnapshot().Select(x => $"{x.FrequencyHz} {x.MatchScore:F2} edge={x.EdgeFrequencyHz:F0}"))
        + "; " + string.Join(";", symmetric.GetProfile()!.Edges!.Select(e =>
            $"{e.EdgeFrequencyHz:F0} score={e.Score:F2} asym={e.AsymmetryDb:F1} contrast={e.EdgeContrastDb:F1} trend={e.TrendDb:F1} eligible={e.Eligible} accepted={e.Accepted}")));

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

var tests = new (string Name, Action Run)[]
{
    ("USB and API", UsbAndApi),
    ("LSB", Lsb),
    ("multiple and close transmissions", Multiple),
    ("very close unequal transmissions", VeryClose),
    ("irregular single transmission", Irregular),
    ("noise, CW and impulse", Rejections),
    ("dropout and hold", Dropout),
    ("resolution and sensitivity", ResolutionAndSensitivity),
    ("configuration and stream changes", ConfigurationChanges),
    ("untrusted and discontinuous frames", UntrustedAndDiscontinuous),
    ("full template coverage", Edge),
    ("absolute frequencies near zero", NearZero),
    ("input buffer reuse and clock rollback", BufferReuseAndClock),
    ("concurrent snapshots and reset", Concurrency),
    ("time aggregation and linear power", Aggregation),
    ("configurable history, hold and diagnostic profile", ConfigurableOptions),
    ("edge and shape algorithm", EdgeShapeAlgorithm),
    ("recording and offline replay", RecordingRoundtrip),
    ("recording failure handling", RecordingFailures),
    ("benchmark", Benchmark)
};
int failures = 0;
foreach (var (name, run) in tests)
{
    try { run(); Console.WriteLine("PASS " + name); }
    catch (Exception e) { failures++; Console.Error.WriteLine("FAIL " + name + ": " + e.Message); }
}
return failures == 0 ? 0 : 1;

static void Require(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static DateTime Epoch() => new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

static FtxSpectrumFrame Frame(int tick, params Signal[] signals) =>
    MakeFrame(tick, 14_200_000, 48_000, 512, 512, 1, signals);

static FtxSpectrumFrame MakeFrame(int tick, ulong center, uint rate, ushort fft, int bins, uint stream,
    params Signal[] signals)
{
    var random = new Random(10000 + tick * 97);
    var data = new byte[bins];
    double spacing = (double)rate / fft;
    for (int i = 0; i < bins; i++)
    {
        double hz = center + (i - bins / 2) * spacing;
        // Independent, low-level FFT noise with slowly changing speech-like spectral ripples.
        double db = -120 + (random.NextDouble() + random.NextDouble() - 1) * 3;
        double power = 1;
        foreach (var signal in signals)
        {
            double offset = (hz - signal.Carrier) * (signal.Mode == SsbMode.Usb ? 1 : -1);
            if (signal.Cw)
            {
                if (Math.Abs(offset - 800) < 70) power += Math.Pow(10, 28.0 / 10) - 1;
            }
            else if (offset >= 300 && offset <= 300 + signal.BandwidthHz)
            {
                double envelope = 1 - 0.25 * (offset - 300) / Math.Max(1, signal.BandwidthHz);
                double ripple = 1.5 * Math.Sin(offset / 260 + tick * 0.7);
                double irregular = signal.Irregular ? 7 * Math.Sin(offset / 140) + 4 * Math.Sin(offset / 53) : 0;
                power += Math.Pow(10, Math.Max(0, signal.Level * envelope + ripple + irregular) / 10) - 1;
            }
            else if (signal.LeakageDb > -100 && Math.Abs(offset) >= 300
                && Math.Abs(offset) <= 300 + signal.BandwidthHz)
            {
                var leakEnvelope = 1 - 0.25 * (Math.Abs(offset) - 300) / Math.Max(1, signal.BandwidthHz);
                var leak = signal.Level + signal.LeakageDb;
                power += Math.Pow(10, Math.Max(0, leak * leakEnvelope) / 10) - 1;
            }
            if (signal.Symmetric && offset <= -300 && offset >= -300 - signal.BandwidthHz)
            {
                var symmetricLevel = signal.Level * (1 - 0.25 * (-offset - 300) / signal.BandwidthHz);
                power += Math.Pow(10, Math.Max(0, symmetricLevel) / 10) - 1;
            }
        }
        db += 10 * Math.Log10(power);
        data[i] = (byte)Math.Clamp((int)Math.Round((db + 160) * 255 / 128), 0, 255);
    }
    return new FtxSpectrumFrame(1, 1, (uint)tick, stream, 0, center, rate, fft, data, true);
}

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
        $"missing {frequency}; found: {string.Join(", ", detector.GetSnapshot().Select(x => $"{x.FrequencyHz} (shape {x.MatchScore:F2}, SNR {x.SignalToNoiseDb:F1})"))}");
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

static void Multiple()
{
    var d = new SsbSignalDetector();
    Signal[] signals = [new(14_193_000, SsbMode.Usb, 13), new(14_200_000, SsbMode.Usb, 19), new(14_204_000, SsbMode.Usb, 11)];
    Feed(d, SsbMode.Usb, 0, 16, t => Frame(t, signals));
    foreach (var signal in signals) Near(d, signal.Carrier, 600);
    Require(d.GetSnapshot().Count == 3, "unexpected peaks: " + string.Join(", ", d.GetSnapshot().Select(x => $"{x.FrequencyHz} ({x.MatchScore:F2}, {x.SignalToNoiseDb:F1})")));
}

static void VeryClose()
{
    foreach (var (mode, firstLevel, secondLevel) in new[]
    {
        (SsbMode.Usb, 19.0, 12.0), (SsbMode.Lsb, 19.0, 12.0),
        (SsbMode.Usb, 12.0, 19.0), (SsbMode.Lsb, 12.0, 19.0),
        (SsbMode.Usb, 16.0, 16.0), (SsbMode.Lsb, 16.0, 16.0)
    })
    {
        var detector = new SsbSignalDetector();
        Signal[] signals = [new(14_200_000, mode, firstLevel), new(14_201_700, mode, secondLevel)];
        Feed(detector, mode, 0, 20, t => Frame(t, signals));
        foreach (var signal in signals) Near(detector, signal.Carrier, 250);
        Require(detector.GetSnapshot().Count == 2, "expected two close signals: " +
            string.Join(", ", detector.GetSnapshot().Select(x => $"{x.FrequencyHz}({x.MatchScore:F2}/{x.SignalToNoiseDb:F1}/{x.BandwidthHz:F0})")));
        Require(detector.GetSnapshot()[1].FrequencyHz - detector.GetSnapshot()[0].FrequencyHz < 2000, "peaks were not resolved below 2 kHz");
    }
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

static void Dropout()
{
    var d = new SsbSignalDetector();
    var s = new Signal(14_200_000, SsbMode.Usb);
    Feed(d, SsbMode.Usb, 0, 16, t => Frame(t, s));
    var last = Near(d, s.Carrier).LastDetectedUtc;
    Feed(d, SsbMode.Usb, 17, 24, t => Frame(t));
    Require(Near(d, s.Carrier).LastDetectedUtc == last, "silence updated LastDetectedUtc");
    Feed(d, SsbMode.Usb, 25, 32, t => Frame(t, s));
    var resumed = Near(d, s.Carrier);
    Require(resumed.FirstDetectedUtc < last && resumed.LastDetectedUtc > last, "short dropout replaced track");
    last = resumed.LastDetectedUtc;
    Feed(d, SsbMode.Usb, 33, 54, t => Frame(t));
    Require(d.GetSnapshot().Count == 0, "hold did not expire");
    Feed(d, SsbMode.Usb, 55, 70, t => Frame(t, s));
    Require(Near(d, s.Carrier).FirstDetectedUtc > last, "new track after expiry");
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
    Feed(d, SsbMode.Usb, 0, 16, t => Frame(t, s));
    Near(d, s.Carrier);
    d.Process(MakeFrame(17, 14_205_000, 48_000, 512, 512, 1), SsbMode.Usb, 50, Epoch().AddMilliseconds(4250));
    Require(d.GetSnapshot().Count == 0, "centre change retained track");
    Feed(d, SsbMode.Usb, 18, 30, t => MakeFrame(t, 14_205_000, 48_000, 512, 512, 1, s));
    Near(d, s.Carrier);
    d.Process(MakeFrame(31, 14_205_000, 48_000, 512, 256, 1), SsbMode.Usb, 50, Epoch().AddMilliseconds(7750));
    Require(d.GetSnapshot().Count == 0, "width change retained track");
    Feed(d, SsbMode.Usb, 32, 44, t => MakeFrame(t, 14_205_000, 48_000, 512, 256, 1, s));
    Near(d, s.Carrier);
    d.Process(MakeFrame(45, 14_205_000, 48_000, 512, 256, 2), SsbMode.Usb, 50, Epoch().AddMilliseconds(11250));
    Require(d.GetSnapshot().Count == 0, "stream change retained track");
    Feed(d, SsbMode.Usb, 46, 58, t => MakeFrame(t, 14_205_000, 48_000, 512, 256, 2, s));
    Near(d, s.Carrier);
    d.Process(MakeFrame(59, 14_205_000, 48_000, 1024, 256, 2), SsbMode.Usb, 50, Epoch().AddMilliseconds(14750));
    Require(d.GetSnapshot().Count == 0, "FFT resolution change retained track");
}

static void UntrustedAndDiscontinuous()
{
    var detector = new SsbSignalDetector();
    var signal = new Signal(14_200_000, SsbMode.Usb);
    Feed(detector, SsbMode.Usb, 0, 12, t => Frame(t, signal));
    Near(detector, signal.Carrier);
    detector.Process(Frame(13, signal) with { FrequencyTrusted = false }, SsbMode.Usb, 50, Epoch().AddMilliseconds(3250));
    Require(detector.GetSnapshot().Count == 0, "untrusted frame retained detections");
    Feed(detector, SsbMode.Usb, 14, 14, t => Frame(t, signal));
    Require(detector.GetSnapshot().Count == 0, "untrusted frame contributed to history");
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

static void Edge()
{
    var d = new SsbSignalDetector();
    // Crop is approximately +/- 12 kHz; the right hand template ends beyond the edge.
    var s = new Signal(14_210_000, SsbMode.Usb);
    Feed(d, SsbMode.Usb, 0, 20, t => MakeFrame(t, 14_200_000, 24_000, 512, 512, 1, s));
    Require(!d.GetSnapshot().Any(x => Math.Abs(x.FrequencyHz - s.Carrier) < 500), "partial edge template accepted");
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
        foreach (var algorithm in new[] { SsbDetectorAlgorithm.TemplateMatching, SsbDetectorAlgorithm.EdgeShape })
        {
            var detector = new SsbSignalDetector();
            var signal = new Signal(14_200_000, SsbMode.Usb);
            var timings = new List<double>();
            var options = new SsbDetectorOptions(Algorithm: algorithm);
            for (int t = 0; t < 28; t++)
            {
                var frame = MakeFrame(t, 14_200_000, rate, fft, bins, 1, signal);
                long start = Stopwatch.GetTimestamp();
                detector.Process(frame, SsbMode.Usb, 50, Epoch().AddMilliseconds(250 * t), options);
                if (t >= 12) timings.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            }
            Console.WriteLine($"  {algorithm}: {bins}/{fft} bins, {rate} Sa/s: mean {timings.Average():F1}, max {timings.Max():F1} ms/frame");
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

static void ConfigurableOptions()
{
    var withGraph = new SsbSignalDetector();
    var withoutGraph = new SsbSignalDetector();
    var options = new SsbDetectorOptions(SsbAggregationMethod.Percentile75, 0.5, 1);
    var signal = new Signal(14_200_000, SsbMode.Lsb);
    for (int i = 0; i < 30; i++)
    {
        var frame = Frame(i, signal);
        var time = Epoch().AddMilliseconds(100 * i);
        withGraph.Process(frame, SsbMode.Lsb, 50, time, options, true);
        withoutGraph.Process(frame, SsbMode.Lsb, 50, time, options, false);
    }
    Near(withGraph, signal.Carrier);
    Require(withGraph.GetSnapshot().SequenceEqual(withoutGraph.GetSnapshot()),
        "diagnostics changed the detector results");
    var profile = withGraph.GetProfile();
    Require(profile is not null && profile.Points.Count > 10
        && profile.Points.Any(p => p.LocalMaximum && p.Accepted)
        && profile.Points.Any(p => p.LocalMaximum && !p.Accepted),
        "diagnostic profile omitted accepted or rejected maxima");
    for (int i = 30; i < 45; i++)
    {
        var time = Epoch().AddMilliseconds(100 * i);
        withGraph.Process(Frame(i), SsbMode.Lsb, 50, time, options, true);
    }
    Require(withGraph.GetSnapshot().Count == 0, "configured one-second hold did not expire");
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
        var options = new SsbDetectorOptions(SsbAggregationMethod.Percentile80, 0.5, 1);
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
        var templateFrequencies = Replay(recording, SsbDetectorAlgorithm.TemplateMatching);
        var edgeFrequencies = Replay(recording, SsbDetectorAlgorithm.EdgeShape);
        Require(templateFrequencies.Any(f => Math.Abs(f - signal.Carrier) <= 500)
            && edgeFrequencies.Any(f => Math.Abs(f - signal.Carrier) <= 500),
            $"algorithm comparison failed (template: {string.Join(",", templateFrequencies)}; edge: {string.Join(",", edgeFrequencies)})");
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

static IReadOnlyList<long> Replay(SsbRecording recording, SsbDetectorAlgorithm? algorithm = null)
{
    var detector = new SsbSignalDetector();
    var frequencies = new SortedSet<long>();
    SsbRecordingRadioState? previous = null;
    DateTime? lastTime = null;
    foreach (var item in recording.Frames)
    {
        if (item.IsTransmitting || !item.Radio.DetectionEnabled
            || !Enum.TryParse<SsbMode>(item.Radio.Mode, true, out var mode))
        {
            detector.Reset();
            previous = null;
            lastTime = null;
            continue;
        }
        if (previous is null || previous.Mode != item.Radio.Mode
            || previous.Sensitivity != item.Radio.Sensitivity || previous.Options != item.Radio.Options
            || previous.DataTimeoutMilliseconds != item.Radio.DataTimeoutMilliseconds
            || (lastTime.HasValue && (item.ReceivedUtc - lastTime.Value).TotalMilliseconds > item.Radio.DataTimeoutMilliseconds))
            detector.Reset();
        previous = item.Radio;
        lastTime = item.ReceivedUtc;
        var frame = new FtxSpectrumFrame(item.ProtocolVersion, item.Flags, item.SequenceNumber,
            item.StreamId, item.SourceTimestampUs, item.CenterFrequencyHz, item.SampleRateHz,
            item.FftSize, item.SpectrumData, item.FrequencyTrusted);
        detector.Process(frame, mode, item.Radio.Sensitivity, item.ReceivedUtc,
            algorithm is { } selected ? item.Radio.Options with { Algorithm = selected } : item.Radio.Options);
        foreach (var detection in detector.GetSnapshot())
            frequencies.Add(detection.FrequencyHz);
    }
    return frequencies.ToArray();
}

internal readonly record struct Signal(long Carrier, SsbMode Mode, double Level = 16, bool Cw = false,
    bool Irregular = false, int BandwidthHz = 2500, double LeakageDb = -200, bool Symmetric = false);
namespace FTX1Control.Services
{
    // The protocol frame's optional diagnostic field is irrelevant to this isolated test project.
    internal sealed class SdrFrameTiming { }
}
