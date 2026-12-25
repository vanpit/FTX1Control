using System;
using System.Collections.Generic;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using FTX1Control.Services;

internal static partial class HarmonicAnalysisChecks
{
    private const double Rf = 14_200_000;
    private const double Carrier = Rf + 36.35;
    private const int Size = 2048;
    private const uint Rate = 24000;
    private static readonly SsbDetectorOptions Options = new(CarrierOffsetHz: 50, FrequencyRasterHz: 100);
    private static readonly HarmonicAnalysisSettings Defaults = new();

    private enum Signal { Voice, StaticComb, OctaveComb, Tone, Ft8Like, Ft4Like, RttyLike, Noise, Impulse, Overlap, Adjacent,
        Cw, MultiTone, Radar, Chords, TwoVoices, Clipped }

    internal static void Run()
    {
        var policy = HarmonicEvidencePolicy.Default;
        if (Environment.GetEnvironmentVariable("FTX1_HCE_V1") == "1")
            Require(policy == HarmonicEvidencePolicy.Baseline, "V1 must override the other HCE flags.");
        else if (Environment.GetEnvironmentVariable("FTX1_HCE_V2") == "1" ||
                 (Environment.GetEnvironmentVariable("FTX1_HCE_RF_TRACK") != "1" &&
                  Environment.GetEnvironmentVariable("FTX1_HCE_SHORT_WINDOW") != "1"))
            Require(policy == HarmonicEvidencePolicy.Version2, "Expected HCE V2 at startup.");
        Console.WriteLine($"PASS HCE startup: {(policy.V2 != null ? "V2" : policy == HarmonicEvidencePolicy.Baseline ? "V1" : "legacy experiment")}");
        CheckExtractionControls();
        CheckTonesAndMetadata();
        CheckZoom();
        CheckZoomCarrier();
        CheckAdaptiveZoom();
        foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
        {
            CheckRfTrajectories(mode);
            VoiceScenario("clean", mode, 120, 0.0007, 0, Size, true);
            VoiceScenario("low voice / missing harmonics", mode, 86, 0.009, 1, Size, true);
            VoiceScenario("high voice / QSB", mode, 211, 0.013, 2, Size, true);
            VoiceScenario("typical AM envelope, noise & interferer", mode, 138, 0.02, 3, Size, true);
            VoiceScenario("adjacent SSB", mode, 120, 0.008, 1, Size, true, Signal.Adjacent);
            VoiceScenario("insufficient resolution", mode, 120, 0.005, 0, 512, false);
            VoiceScenario("very weak / impulsive fading", mode, 120, 1.1, 2, Size, false);
        }
        foreach (var signal in new[] { Signal.StaticComb, Signal.OctaveComb, Signal.Tone, Signal.Ft8Like, Signal.Ft4Like,
                     Signal.RttyLike, Signal.Noise, Signal.Impulse, Signal.Overlap })
            NonSpeechOrAmbiguous(signal);
        CheckOutputAndRecovery();
        CheckCarrierRelocation();
        CheckConfiguration();
        CheckPublicationWorker();
        CheckCarrierPublication(SsbMode.Usb);
        CheckCarrierPublication(SsbMode.Lsb);
    }

    private static void CheckRfTrajectories(SsbMode mode)
    {
        var sign = mode == SsbMode.Usb ? 1 : -1;
        foreach (var fixedComb in new[] { false, true })
        {
            var track = new HarmonicTrackState(1, mode, DateTime.UnixEpoch, Rf, 2600,
                Defaults, HarmonicEvidencePolicy.Stationary);
            var locked = false;
            for (var i = 0; i < 60; i++)
            {
                var t = Ticks(1 + .10 * i);
                var center = Rf + (i < 25 ? 0 : 75);
                var pitch = fixedComb ? 59 * (2 + i % 3) + Math.Sin(i) : 105 + i * 19 % 113;
                // Present a different representative of the same comb in each FFT.
                var offset = sign * (Carrier - center) + (i % 3 - 1) * pitch;
                var grid = new HarmonicGrid(offset, pitch, .85, 2, 2, 2, .8, .8, 400, 2600, 10);
                var spectrum = new HarmonicSpectrum(Rf - Rate / 2, (double)Rate / Size,
                    Rate, Size, HarmonicSpectrumSource.SdrConnectIqFft, t);
                track.Observe(spectrum, center, [grid], default, 10, 0, HarmonicReason.None, Defaults);
                var result = track.GetResult(t, center, Defaults);
                if (!result.UsesHarmonicCarrier) continue;
                Require(!fixedComb && Math.Abs(result.OutputCarrierHz - Carrier) < 2,
                    "Stationary RF selected a moving alias or a commensurate comb.");
                locked |= result.State == HarmonicLockState.Locked;
            }
            Require(locked != fixedComb, "Unexpected stationary RF acquisition.");
        }
    }

    private static void VoiceScenario(string label, SsbMode mode, double pitch, double noise,
        int fading, int size, bool shouldLock, Signal signal = Signal.Voice)
    {
        var settings = Defaults with { FilterSpeech = true };
        var hce = new HarmonicCarrierEstimator();
        var detection = Detection(mode);
        var track = Track(detection, settings);
        var errors = new List<double>();
        var timer = 0d;
        double? firstLock = null;
        HarmonicAnalysisResult result = default;
        for (var i = 0; i < 72; i++)
        {
            timer += i % 8 == 3 ? 0.13 : 0.10;
            var t = Ticks(timer);
            // Shift the tracker baseline but leave actual RF unchanged.
            if (i == 28)
                detection = detection with { EstimatedFrequencyHz = detection.EstimatedFrequencyHz + 38 };
            var f0 = pitch + 21 * Math.Sin(timer * 3.2) + 10 * Math.Sin(timer * 7.1);
            var slope = 18 * Math.Cos(timer * 3.2);
            var power = MakeSpectrum(signal, mode, f0, timer, noise, fading, size, seed: i, slope: slope);
            Analyze(hce, track, detection, power, size, t, settings);
            result = track.GetResult(t, Base(detection), settings);
            if (result.State != HarmonicLockState.Locked)
                continue;
            firstLock ??= timer;
            errors.Add(Math.Abs(result.OutputCarrierHz - Carrier));
        }
        Print(label + " " + mode, result, errors, firstLock);
        Require((errors.Count > 0) == shouldLock, label + ": unexpected lock status");
        Require(errors.All(error => error < 25), label + ": incorrect high-confidence carrier");
        if (shouldLock)
            Require(result.SpeechConfidence is >= 55, label + ": no meaningful speech score");
    }

    private static void NonSpeechOrAmbiguous(Signal signal)
    {
        var settings = Defaults with { FilterSpeech = true };
        var hce = new HarmonicCarrierEstimator();
        var detection = Detection(SsbMode.Usb);
        var track = Track(detection, settings);
        HarmonicAnalysisResult result = default;
        for (var i = 0; i < 80; i++)
        {
            var seconds = 1 + i * 0.10;
            var time = Ticks(seconds);
            var pitch = signal == Signal.OctaveComb && i % 12 >= 6 ? 264 : 132;
            var power = MakeSpectrum(signal, SsbMode.Usb, pitch, seconds, 0.008, 0, Size, i);
            Analyze(hce, track, detection, power, Size, time, settings);
            result = track.GetResult(time, Base(detection), settings);
            Require(result.State != HarmonicLockState.Locked, signal + ": an ambiguous signal locked");
            Require(result.CarrierConfidence < 40, signal + ": high carrier confidence without resolution");
        }
        Print(signal.ToString(), result, [], null);
        if (signal is not (Signal.Overlap or Signal.OctaveComb))
            Require(result.Filter == SpeechFilterState.Rejected, signal + ": no sustained negative speech classification");
    }

    private static bool IsAcquiring(HarmonicLockState? state) =>
        state == HarmonicLockState.Acquiring ||
        (HarmonicEvidencePolicy.Default.V2 != null && state == HarmonicLockState.Candidate);

    private static void CheckOutputAndRecovery()
    {
        var settings = Defaults with { FilterSpeech = true, HoldSeconds = 1 };
        var hce = new HarmonicCarrierEstimator();
        var original = Detection(SsbMode.Usb);
        var track = Track(original, settings);
        HarmonicAnalysisResult result = default;
        for (var i = 0; i < 100; i++)
        {
            var seconds = 1 + i * 0.1;
            var time = Ticks(seconds);
            var signal = i < 36 || i >= 70 ? Signal.Voice : Signal.Noise;
            var pitch = 133 + 25 * Math.Sin(seconds * 3.3) + 6 * Math.Sin(seconds * 9.5);
            Analyze(hce, track, original, MakeSpectrum(signal, original.Mode, pitch, seconds, 0.006, 0, Size, i),
                Size, time, settings);
            result = track.GetResult(time, Base(original), settings);
            if (i < 9)
                Require(IsAcquiring(result.State) && !result.UsesHarmonicCarrier && result.OutputCarrierHz == Base(original),
                    "Acquiring did not preserve the detector's original result.");
            if (i == 35)
            {
                Require(result.State == HarmonicLockState.Locked && result.QuantizedCarrierHz is null
                    && Math.Abs(result.OutputCarrierHz - Carrier) < 3,
                    "DSP applied a raster or applied the empirical offset twice.");
                var noCorrection = track.GetResult(time, Base(original),
                    settings with { CorrectCarrier = false });
                Require(noCorrection.SpeechConfidence == result.SpeechConfidence
                    && noCorrection.OutputCarrierHz == Base(original),
                    "Disabling correction still changed tuning or disabled speech.");
                var filterOff = track.GetResult(time, Base(original),
                    settings with { FilterSpeech = false });
                Require(filterOff.State == HarmonicLockState.Locked && Math.Abs(filterOff.OutputCarrierHz - Carrier) < 3,
                    "Disabling speech filtering disabled correction.");
            }
            if (i == 37)
                Require(result.State == HarmonicLockState.Hold && result.Filter != SpeechFilterState.Rejected,
                    "Brief missing voice did not hold the carrier and speech decision.");
            if (i == 54)
                Require(result.State == HarmonicLockState.Fallback && result.OutputCarrierHz == Base(original),
                    "Expired hold did not revert to the detector estimate.");
            if (i == 69)
                Require(result.Filter == SpeechFilterState.Rejected, "Persistent lack of voice did not reject.");
        }
        Require(result.TrackId == 1 && result.State == HarmonicLockState.Locked && result.Filter == SpeechFilterState.Accepted,
            "The same emission did not recover after rejection.");
        var movedCarrier = Base(original) + 2 * settings.SearchRadiusHz;
        var moved = track.GetResult(Ticks(10.9), movedCarrier, settings);
        Require(moved.State == HarmonicLockState.Fallback && moved.Reason == HarmonicReason.OutsideSearchRange
            && moved.OutputCarrierHz == movedCarrier && track.ValidUntil(settings) == 0,
            "An estimate outside the new search range was still eligible for cached correction.");
        var noData = track.GetResult(Ticks(20), Base(original), settings);
        Require(noData.SpeechConfidence is null && noData.Filter == SpeechFilterState.Unknown
            && noData.OutputCarrierHz == Base(original), "Stale speech result was used to reject.");
    }

    private static void CheckTonesAndMetadata()
    {
        foreach (var (size, rate) in new[] { (1024, 24000u), (2048, 32000u), (8192, 96000u) })
        foreach (var sign in new[] { -1, 1 })
        foreach (var fractional in new[] { 0d, 0.17, 0.36, 0.49 })
        foreach (var windowKind in new[] { "Hann", "Blackman", "Rectangular" })
        {
            var bin = sign * (73 + fractional);
            var fft = new float[2 * size];
            double coherentGain = 0;
            for (var i = 0; i < size; i++)
            {
                var phase = 2 * Math.PI * i / (size - 1);
                var window = windowKind switch
                {
                    "Hann" => 0.5 - 0.5 * Math.Cos(phase),
                    "Blackman" => 0.42 - 0.5 * Math.Cos(phase) + 0.08 * Math.Cos(2 * phase),
                    _ => 1
                };
                var (sin, cos) = Math.SinCos(2 * Math.PI * bin * i / size);
                fft[2 * i] = (float)(0.23 * window * cos);
                fft[2 * i + 1] = (float)(0.23 * window * sin);
                coherentGain += window;
            }
            ComplexFft.Transform(fft);
            var power = ShiftedPower(fft);
            var k = Array.IndexOf(power, power.Max());
            Require(k == size / 2 + sign * 73, "IQ sign or FFT shift incorrect.");
            var frame = new FtxSpectrumFrame(1, 1, 1, 2, 100, (ulong)Rf, rate, (ushort)size, new byte[size], true);
            Require(frame.BinSpacingHz == (double)rate / size && frame.FirstBinCenterHz == Rf - rate / 2d,
                "FFT bin spacing or RF origin does not match stream metadata.");
            Require(HarmonicPeakExtractor.TryInterpolate(10 * Math.Log10(power[k - 1]),
                10 * Math.Log10(power[k]), 10 * Math.Log10(power[k + 1]), out var shift),
                $"{windowKind} peak interpolation failed.");
            var estimated = frame.FirstBinCenterHz + (k + shift) * frame.BinSpacingHz;
            var errorLimit = windowKind == "Rectangular" ? 0.18 : 0.019;
            Require(Math.Abs(estimated - (Rf + bin * frame.BinSpacingHz)) < errorLimit * frame.BinSpacingHz,
                $"{windowKind} off-bin interpolation error exceeded the bound.");
            if (fractional == 0)
                Require(Math.Abs(Math.Sqrt(power[k]) / coherentGain - 0.23) < 0.00003,
                    "Incorrect FFT amplitude for a coherent tone.");
            for (var i = 0; i < size; i++)
                if (Math.Abs(i - k) > 10 && (fractional == 0 || windowKind != "Rectangular"))
                    Require(power[i] < power[k] * 1e-6, "Unexpected spectral image or periodic artifact.");
        }
        Console.WriteLine("PASS HCE FFT sign, shift, RF/rate metadata, Hann/Blackman/rectangular calibration and off-bin interpolation");
    }

    private static void CheckCarrierRelocation()
    {
        var hce = new HarmonicCarrierEstimator();
        var settings = Defaults with { HoldSeconds = 1 };
        var detection = Detection(SsbMode.Usb);
        var track = Track(detection, settings);
        const double change = 168.0;
        var found = false;
        for (var i = 0; i < 80; i++)
        {
            var seconds = 1 + i * 0.1;
            var timestamp = Ticks(seconds);
            var relocated = i >= 35;
            var power = MakeSpectrum(Signal.Voice, detection.Mode, 130 + 27 * Math.Sin(seconds * 3.3),
                seconds, .009, 1, Size, i, rfShift: relocated ? change : 0);
            Analyze(hce, track, detection, power, Size, timestamp, settings);
            var result = track.GetResult(timestamp, Base(detection), settings);
            if (i == 34)
                Require(result.State == HarmonicLockState.Locked, "No starting carrier for the relocation test.");
            if (i >= 52 && result.State == HarmonicLockState.Locked)
            {
                Require(Math.Abs(result.OutputCarrierHz - Carrier - change) < 10,
                    "A genuine carrier relocation locked to a harmonic alias.");
                found = true;
            }
        }
        Require(found, "HCE did not reacquire the relocated carrier.");
    }

    private static void CheckZoom()
    {
        var zoom = new HarmonicIqZoom();
        foreach (var rate in new[] { 250_000u, 1_000_000u, 2_000_000u, 8_000_000u })
        {
            var decimation = HarmonicIqZoom.Decimation(rate);
            var actual = rate / (double)decimation;
            var iq = new float[HarmonicIqZoom.RequiredFloats(decimation)];
            const double centerOffset = -45_615;
            const double wanted = 712.1;
            // Deliberately stronger image in the first folding band.
            for (var i = 0; i < iq.Length / 2; i++)
            {
                var (s1, c1) = Math.SinCos(2 * Math.PI * (centerOffset + wanted) * i / rate);
                var (s2, c2) = Math.SinCos(2 * Math.PI * (centerOffset + actual + wanted + 400) * i / rate);
                iq[2 * i] = (float)(0.045 * c1 + 0.80 * c2);
                iq[2 * i + 1] = (float)(0.045 * s1 + 0.80 * s2);
            }
            var started = Stopwatch.GetTimestamp();
            var power = zoom.Transform(iq, rate, decimation, centerOffset);
            var milliseconds = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var k = ArgMax(power);
            var bin = actual / HarmonicIqZoom.FftSize;
            Require(Math.Abs((k - power.Length / 2) * bin - wanted) < bin / 2,
                "Local IQ FFT returned the wrong sideband or an alias.");
            var alias = (int)Math.Round((wanted + 400) / bin) + power.Length / 2;
            Require(power[k] > 100 * power[alias], "Local IQ decimator did not suppress the folding-band blocker.");
            Console.WriteLine($"PASS HCE local IQ {rate} S/s: {bin:F2} Hz/bin, tone cost {milliseconds:F2} ms (single call)");
        }
    }

    private static void CheckConfiguration()
    {
        var configuration = System.Text.Json.JsonSerializer.Deserialize<HarmonicAnalysisSettings>("{}")!;
        Require(configuration == Defaults && configuration.Enabled && configuration.CorrectCarrier
            && !configuration.FilterSpeech, "Absent fields did not migrate to documented defaults.");
        var invalid = Defaults with { SearchRadiusHz = -2, WindowSeconds = 1, MinimumObservationMilliseconds = 3000,
            MaximumPitchHz = 0, MinimumPitchHz = 5000, MinimumSpeechConfidence = 701 };
        var corrected = invalid.Normalize();
        Require(corrected.SearchRadiusHz == 100 && corrected.WindowSeconds == 1
            && corrected.MinimumObservationMilliseconds == 1000 && corrected.MaximumPitchHz > corrected.MinimumPitchHz
            && corrected.MinimumSpeechConfidence == 100, "HCE settings validation or cross-validation failed.");
        Require((Defaults with { WindowSeconds = 1, AnalysesPerSecond = 2 }).Normalize().WindowSeconds == 2,
            "The slowest analysis pace cannot collect enough independent frames in the shortest window.");
        var serialized = System.Text.Json.JsonSerializer.Serialize(corrected);
        Require(System.Text.Json.JsonSerializer.Deserialize<HarmonicAnalysisSettings>(serialized) == corrected,
            "HCE settings did not round-trip.");
    }

    private static void CheckZoomCarrier()
    {
        const uint rate = 250_000;
        const int FFT = 8192; // The panorama's 30.5 Hz bins cannot resolve the lowest configured F0.
        foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
        {
            var detection = Detection(mode);
            var hce = new HarmonicCarrierEstimator();
            var input = new FtxSpectrumFrame(1, 1, 0, 3, 0, (ulong)(Rf - 19037), rate, FFT, new byte[FFT], true)
                { HasSdrConnectIqFft = true };
            double? result = null;
            var readCalls = 0;
            var capture = 0L;
            float[] samples = [];
            HarmonicSpectrumReader reader = Read;
            var detections = new[] { detection };
            for (var i = 1; i <= 55; i++)
            {
                var seconds = 1 + i * 0.1;
                capture = Ticks(seconds);
                var pitch = 120 + 29 * Math.Sin(seconds * 3.2);
                samples = BenchmarkIq(rate, pitch, mode, Carrier - input.CenterFrequencyHz);
                input = input with { SequenceNumber = (uint)i };
                _ = hce.Process(detections, input, capture, true, reader, capture, 1, Options, Defaults,
                    diagnostics: true, out var diagnostic);
                var report = diagnostic!.Single();
                Require(report.Source == HarmonicSpectrumSource.LocalIqFft
                    && report.InputSampleRateHz == rate && report.BinSpacingHz < 17,
                    "HCE tried to use the insufficient-resolution panorama FFT instead of the local RF band.");
                if (report.State == HarmonicLockState.Locked)
                {
                    result = report.OutputCarrierHz;
                    Require(Math.Abs(result.Value - Carrier) < 10, "Local IQ source returned a false carrier.");
                }
            }
            var readCount = readCalls;
            _ = hce.Process(detections, input, capture + Ticks(0.2), true, reader, capture + Ticks(0.2),
                1, Options, Defaults, diagnostics: false, out _);
            Require(readCalls == readCount, "A duplicate source sequence was analyzed twice.");
            Require(result.HasValue, $"Local IQ path never acquired the {mode} carrier.");

            bool Read(FtxSpectrumFrame frame, Span<double> power, Span<float> zoomIq, out long time)
            {
                Require(power.IsEmpty && samples.Length == zoomIq.Length, "Wrong local IQ snapshot size.");
                samples.AsSpan().CopyTo(zoomIq);
                readCalls++;
                time = capture;
                return true;
            }
        }
        Console.WriteLine("PASS HCE local IQ carrier recovery, RF transposition and duplicate suppression");
    }

    private static void CheckAdaptiveZoom()
    {
        const uint rate = 500_000;
        const ushort size = 32768;
        var engine = new HarmonicCarrierEstimator(HarmonicEvidencePolicy.ShortWindow);
        var detection = Detection(SsbMode.Usb);
        var timestamp = Ticks(1);
        var rawReads = 0;
        var zoomReads = 0;
        for (var i = 0; i < 4; i++)
        {
            timestamp = Ticks(1 + i * .12);
            var frame = new FtxSpectrumFrame(1, 1, (uint)i + 1, 1, 0,
                (ulong)Rf, rate, size, new byte[size], true) { HasSdrConnectIqFft = true };
            // More than eight tracks disables optional per-track zoom.
            var detections = i < 2 ? new[] { detection } : Enumerable.Repeat(detection, 9).ToArray();
            engine.Process(detections, frame, timestamp, true, Read, timestamp, 0, Options, Defaults,
                diagnostics: false, out _);
        }
        Require(rawReads == 2 && zoomReads == 2,
            "The live policy did not prefer shorter independent windows or bound optional zoom at high load.");
        Console.WriteLine("PASS HCE adaptive independent window selection and overload guard");

        bool Read(FtxSpectrumFrame _, Span<double> power, Span<float> iq, out long captured)
        {
            captured = timestamp;
            if (power.IsEmpty) zoomReads++;
            else rawReads++;
            return true;
        }
    }

    private static void CheckPublicationWorker()
    {
        var frames = new double[16][];
        for (var i = 0; i < frames.Length; i++)
            frames[i] = MakeSpectrum(Signal.Voice, SsbMode.Usb, 100 + 4.8 * i, i * .12, 0.008, 1, Size, i);
        var tone = MakeSpectrum(Signal.Tone, SsbMode.Usb, 135, 0, 0.008, 0, Size, 1);
        var readerCalls = 0;
        var current = frames[0];
        var inputTime = HarmonicCarrierEstimator.TimeTicks();
        using var worker = new SsbDetectionWorker { HarmonicSpectrumReader = Read };
        var options = Options with { CarrierOffsetHz = 0 };
        worker.ConfigureDetector(options, diagnostics: true);
        worker.Configure(true, SsbMode.Usb, 100, false, 2000);
        var settings = Defaults with { FilterSpeech = true, HoldSeconds = 1 };
        var source = 3u;
        var frameNumber = 0;
        var identity = new SsbFrameIdentityTracker();

        TimeSpan Pump(double seconds, bool voiced)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                var input = SsbTestFixtures.MakeFrame(++frameNumber, (ulong)Rf, Rate, Size, Size, source,
                    new global::Signal((long)Math.Round(Carrier + 160), SsbMode.Usb))
                    with { HasSdrConnectIqFft = true };
                Volatile.Write(ref current, voiced ? frames[(frameNumber / 2) % frames.Length] : tone);
                Volatile.Write(ref inputTime, HarmonicCarrierEstimator.TimeTicks());
                worker.SubmitIdentified(input, identity.Observe(input), DateTime.UtcNow, fromSdrConnect: true);
                Thread.Sleep(40);
            } while (elapsed.Elapsed.TotalSeconds < seconds);
            return elapsed.Elapsed;
        }

        Pump(2, true);
        var original = worker.GetSnapshot().Single().FrequencyHz;
        Require(original != Rf && readerCalls == 0, "Disabled HCE changed legacy tuning or read IQ.");
        worker.ConfigureHarmonics(settings);
        var elapsed = Pump(3.2, true);
        var result = worker.GetProfile()!.HarmonicResults!.Single();
        var id = result.TrackId;
        Require(result.State is HarmonicLockState.Locked or HarmonicLockState.Hold
            && worker.GetSnapshot().Single().FrequencyHz == Rf && Math.Abs(result.OriginalCarrierHz - original) < 70,
            "The live worker did not correct the published carrier independently of the tracker.");
        Require(readerCalls / elapsed.TotalSeconds >= 7,
            "HCE was limited to the slower base detector publication rhythm.");
        Console.WriteLine($"PASS HCE publication worker: {readerCalls / elapsed.TotalSeconds:F1} reads/s, "
            + $"{result.ValidFrames} retained independent fits; raw tracker {original}, published {result.QuantizedCarrierHz}");

        worker.ConfigureHarmonics(settings with { CorrectCarrier = false });
        Pump(.45, true);
        result = worker.GetProfile()!.HarmonicResults!.Single();
        Require(result.TrackId == id && result.SpeechConfidence is > 60 && worker.GetSnapshot().Single().FrequencyHz == original,
            "Disabling correction changed speech evidence or failed to restore the baseline tuning.");

        Pump(4.1, false);
        result = worker.GetProfile()!.HarmonicResults!.Single();
        Require(result.TrackId == id && result.Filter == SpeechFilterState.Rejected && worker.GetSnapshot().Count == 0,
            "Speech rejection did not suppress publication while preserving the original track.");
        worker.ConfigureHarmonics(settings);
        Pump(3.2, true);
        result = worker.GetProfile()!.HarmonicResults!.Single();
        Require(result.TrackId == id && result.Filter == SpeechFilterState.Accepted
            && worker.GetSnapshot().Single().FrequencyHz == Rf, "Rejected live track did not recover.");

        source++;
        Pump(.7, true);
        var replacement = worker.GetProfile()?.HarmonicResults?.Single();
        Require(replacement is null || (IsAcquiring(replacement.Value.State)
            && !replacement.Value.UsesHarmonicCarrier && replacement.Value.SpeechConfidence is null),
            "HCE carried prior evidence into a replacement stream.");
        worker.ConfigureHarmonics(settings with { Enabled = false });
        var before = Volatile.Read(ref readerCalls);
        Pump(1.5, true);
        Require(worker.GetProfile()?.HarmonicResults is null && readerCalls == before
            && worker.GetSnapshot().Single().FrequencyHz == original,
            "Live deactivation left harmonic results, data reads or correction.");

        bool Read(FtxSpectrumFrame frame, Span<double> power, Span<float> iq, out long time)
        {
            Interlocked.Increment(ref readerCalls);
            Volatile.Read(ref current).AsSpan().CopyTo(power);
            time = Volatile.Read(ref inputTime);
            return true;
        }
    }

    private static void CheckCarrierPublication(SsbMode mode)
    {
        var sign = mode == SsbMode.Usb ? 1 : -1;
        var frames = Enumerable.Range(0, 20).Select(i =>
            MakeSpectrum(Signal.Voice, mode, 100 + 4.8 * i, i * .12, 0.008, 1, Size, i)).ToArray();
        var input = frames[0];
        var inputTime = HarmonicCarrierEstimator.TimeTicks();
        var supplyIq = true;
        var settings = Defaults with { HoldSeconds = 1 };
        var options = Options with { CarrierOffsetHz = 120, FrequencyRasterHz = 1000 };
        using var worker = new SsbDetectionWorker { HarmonicSpectrumReader = Read };
        worker.ConfigureDetector(options, diagnostics: false);
        worker.Configure(true, mode, 100, false, 2000);
        worker.ConfigureHarmonics(settings);
        SsbDetectionAnalysisSnapshot? published = null;
        worker.AnalysisCompleted += snapshot => Volatile.Write(ref published, snapshot);
        var identity = new SsbFrameIdentityTracker();
        var frameNumber = 0;

        SsbDetection? PumpUntil(Func<SsbDetection, bool> predicate, double timeout)
        {
            var elapsed = Stopwatch.StartNew();
            do
            {
                var frame = SsbTestFixtures.MakeFrame(++frameNumber, (ulong)Rf, Rate, Size, Size, 3,
                    new global::Signal((long)Math.Round(Carrier + sign * 160), mode))
                    with { HasSdrConnectIqFft = true };
                Volatile.Write(ref input, frames[(frameNumber / 2) % frames.Length]);
                Volatile.Write(ref inputTime, HarmonicCarrierEstimator.TimeTicks());
                worker.SubmitIdentified(frame, identity.Observe(frame), DateTime.UtcNow, fromSdrConnect: true);
                Thread.Sleep(35);
                var detection = worker.GetSnapshot().SingleOrDefault();
                if (detection is not null && predicate(detection))
                    return detection;
            } while (elapsed.Elapsed.TotalSeconds < timeout);
            return null;
        }

        Require(PumpUntil(d => IsAcquiring(d.HarmonicEstimate?.State)
            && d.CarrierSource == SsbCarrierSource.Standard, 2) is not null,
            $"{mode}: missing pre-lock metadata with diagnostics off.");
        var locked = PumpUntil(d => d.HarmonicEstimate?.State == HarmonicLockState.Locked, 5);
        Require(locked is not null, $"{mode}: did not publish LOCKED with diagnostics off.");
        var hce = locked!.SelectedCarrierBeforeRasterHz!.Value;
        Require(locked.CarrierSource == SsbCarrierSource.Harmonic
            && Math.Abs(hce - Carrier) < 5
            && locked.StandardCarrierBeforeRasterHz == locked.EstimatedFrequencyHz - sign * options.CarrierOffsetHz
            && locked.FrequencyHz == SsbSignalDetector.RoundAbsoluteFrequency(locked.StandardCarrierBeforeRasterHz!.Value, 1000),
            $"{mode}: selected carrier, tracker offset or same-raster test setup is wrong: {locked}.");
        Require(worker.GetProfile() is null, $"{mode}: diagnostics unexpectedly enabled.");
        Require(PumpUntil(_ => Volatile.Read(ref published)?.Detections.Any(d =>
            d.CarrierSource == SsbCarrierSource.Harmonic) == true, 2) is not null,
            $"{mode}: analysis snapshot still published the standard carrier.");

        var before = worker.GetSnapshot().Single();
        worker.ConfigureHarmonics(settings with { CorrectCarrier = false });
        var standard = worker.GetSnapshot().Single();
        Require(standard.FrequencyHz == before.FrequencyHz && standard.CarrierSource == SsbCarrierSource.Standard
            && standard.SelectedCarrierBeforeRasterHz == before.StandardCarrierBeforeRasterHz
            && standard.EstimatedFrequencyHz == before.EstimatedFrequencyHz
            && standard.HarmonicCarrierBeforeRasterHz == before.HarmonicCarrierBeforeRasterHz,
            $"{mode}: correction toggle did not immediately restore standard carrier or mutated the tracker.");
        worker.ConfigureHarmonics(settings);
        Require(worker.GetSnapshot().Single().CarrierSource == SsbCarrierSource.Harmonic,
            $"{mode}: enabling correction did not immediately reuse the valid lock.");
        worker.ConfigureDetector(options with { FrequencyRasterHz = 50 }, diagnostics: false);
        var rerasterized = worker.GetSnapshot().Single();
        Require(rerasterized.SelectedCarrierBeforeRasterHz == before.SelectedCarrierBeforeRasterHz
            && rerasterized.FrequencyHz == SsbSignalDetector.RoundAbsoluteFrequency(hce, 50),
            $"{mode}: changing the raster did not preserve the HCE carrier.");

        Volatile.Write(ref supplyIq, false);
        Require(PumpUntil(d => d.HarmonicEstimate?.State == HarmonicLockState.Hold
            && d.CarrierSource == SsbCarrierSource.Harmonic, 2) is not null, $"{mode}: missing HOLD on IQ loss.");
        Require(PumpUntil(d => d.HarmonicEstimate?.State == HarmonicLockState.Fallback
            && d.CarrierSource == SsbCarrierSource.Standard, 2) is not null, $"{mode}: expired HOLD still selected.");
        worker.ConfigureHarmonics(settings with { Enabled = false });
        var disabled = worker.GetSnapshot().Single();
        Require(disabled.HarmonicEstimate is null && disabled.CarrierSource == SsbCarrierSource.Standard,
            $"{mode}: disabling HCE left published evidence or correction.");
        Console.WriteLine($"PASS {mode}: whole-worker same-raster publication, toggles, re-rasterization, HOLD and FALLBACK.");

        bool Read(FtxSpectrumFrame frame, Span<double> power, Span<float> iq, out long timestamp)
        {
            Volatile.Read(ref input).AsSpan().CopyTo(power);
            timestamp = Volatile.Read(ref inputTime);
            return Volatile.Read(ref supplyIq);
        }
    }

    private static void CheckExtractionControls()
    {
        foreach (var variant in "ABCD")
        foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
        foreach (var signal in new[] { Signal.Voice, Signal.Noise, Signal.Tone, Signal.StaticComb,
                     Signal.OctaveComb, Signal.Impulse, Signal.Ft8Like, Signal.RttyLike, Signal.Overlap })
        {
            var detection = Detection(mode);
            var engine = new HarmonicCarrierEstimator(HarmonicEvidencePolicy.Stationary)
                { ExtractionMode = variant, TimingOnly = true };
            var track = new HarmonicTrackState(1, mode, detection.FirstDetectedUtc, Base(detection),
                detection.BandwidthHz, Defaults, HarmonicEvidencePolicy.Stationary);
            var acquired = false;
            for (var i = 0; i < 80; i++)
            {
                var t = Ticks(1+i*.1);
                var pitch = signal == Signal.Voice ? 110 + i*7%83 :
                    signal == Signal.OctaveComb && i%12 >= 6 ? 264 : 132;
                var spectrum = MakeSpectrum(signal, mode, pitch, 1+i*.1, .008, 0, Size, i);
                Analyze(engine, track, detection, spectrum, Size, t, Defaults);
                var result = track.GetResult(t, Base(detection), Defaults);
                if (!result.UsesHarmonicCarrier) continue;
                acquired = true;
                Require(signal == Signal.Voice && Math.Abs(result.OutputCarrierHz-Carrier) <= 20,
                    $"{variant}/{mode}/{signal}: spurious carrier or alias.");
            }
            Require(acquired == (signal == Signal.Voice), $"{variant}/{mode}/{signal}: missing acquisition.");
        }
    }

    private static void BenchmarkExtraction(char mode)
    {
        var detection = Detection(SsbMode.Usb);
        var engine = new HarmonicCarrierEstimator(HarmonicEvidencePolicy.Stationary)
            { ExtractionMode = mode, TimingOnly = true };
        var tracks = Enumerable.Range(0, 40).Select(i => new HarmonicTrackState(i, detection.Mode,
            detection.FirstDetectedUtc, Base(detection), detection.BandwidthHz,
            Defaults, HarmonicEvidencePolicy.Stationary)).ToArray();
        var spectra = Enumerable.Range(0, 32).Select(i => MakeSpectrum(Signal.Voice, detection.Mode,
            100 + i * 3.9, i * .1, .008, 1, Size, i)).ToArray();
        var times = new double[300];
        using var process = Process.GetCurrentProcess();
        for (var i = 0; i < 80; i++) Step(i);
        var cpu = process.TotalProcessorTime;
        var bytes = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < times.Length; i++)
        {
            var start = Stopwatch.GetTimestamp();
            Step(i + 80);
            times[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - bytes;
        var cost = (process.TotalProcessorTime - cpu).TotalMilliseconds / times.Length;
        Array.Sort(times);
        Console.WriteLine(FormattableString.Invariant(
            $"{mode}: CPU={cost:F3} ms/40 tracks, p95={Percentile(times,.95):F3} ms, over6={times.Count(t => t>6)}, bytes={allocated}"));
        void Step(int i)
        {
            for (var j = 0; j < tracks.Length; j++)
                Analyze(engine, tracks[j], detection, spectra[(i+j)%spectra.Length], Size, Ticks(1+i*.1), Defaults);
        }
    }

    internal static void Benchmark()
    {
        if (Environment.GetEnvironmentVariable("HCE_EXTRACT") is { Length: > 0 } modes)
        {
            foreach (var mode in modes)
                BenchmarkExtraction(mode);
            return;
        }
        const int frames = 70;
        var detections = new SsbDetection[40];
        var templates = new double[12][];
        var metadata = new HarmonicSpectrum(Rf - Rate / 2d, (double)Rate / Size, Rate, Size,
            HarmonicSpectrumSource.SdrConnectIqFft, 0);
        for (var i = 0; i < templates.Length; i++)
            templates[i] = MakeSpectrum(Signal.Voice, SsbMode.Usb, 115 + i * 4.7, i * 0.1, 0.008, 1, Size, i);
        Array.Fill(detections, Detection(SsbMode.Usb));
        var warm = new HarmonicCarrierEstimator();
        var warmTrack = Track(detections[0], Defaults);
        for (var i = 0; i < 1800; i++)
            warm.Analyze(warmTrack, detections[0], metadata with { Timestamp = Ticks(1 + i * 0.1) },
                templates[i % templates.Length], default, Options, Defaults, Stopwatch.GetTimestamp());
        foreach (var n in new[] { 1, 5, 10, 20, 40 })
        {
            var hce = new HarmonicCarrierEstimator();
            var tracks = new HarmonicTrackState[n];
            for (var i = 0; i < n; i++)
                tracks[i] = Track(detections[i], Defaults);
            var times = new double[frames * n];
            for (var frame = 0; frame < 60; frame++)
                for (var i = 0; i < n; i++)
                    Step(frame, i);
            using var process = Process.GetCurrentProcess();
            var cpu = process.TotalProcessorTime;
            var before = GC.GetAllocatedBytesForCurrentThread();
            var started = Stopwatch.GetTimestamp();
            for (var frame = 0; frame < frames; frame++)
                for (var i = 0; i < n; i++)
                {
                    var trackStart = Stopwatch.GetTimestamp();
                    Step(frame + 60, i);
                    times[frame * n + i] = Stopwatch.GetElapsedTime(trackStart).TotalMilliseconds;
                }
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
            var cpuCost = (process.TotalProcessorTime - cpu).TotalMilliseconds;
            Array.Sort(times);
            Console.WriteLine($"HCE {n,2} tracks: mean {times.Average():F3}, p50 {Percentile(times, .5):F3}, "
                + $"p95 {Percentile(times, .95):F3}, p99 {Percentile(times, .99):F3}, max {times[^1]:F3} ms/track; "
                + $"{elapsed / frames:F3} ms/tick; {bytes} B / {times.Length}; "
                + $"CPU {cpuCost / frames / 1000 * 10:P1} of one core at 10 Hz (timer quantized)");

            void Step(int frame, int i)
            {
                var time = Ticks(1 + frame * 0.1);
                var power = templates[frame % templates.Length];
                hce.Analyze(tracks[i], detections[i], metadata with { Timestamp = time }, power, default,
                    Options, Defaults, Stopwatch.GetTimestamp());
                _ = tracks[i].GetResult(time, Base(detections[i]), Defaults);
            }
        }

        foreach (var n in new[] { 1, 5, 10, 20, 40 })
            BenchmarkPublisher(n, templates, 192_000, zoom: false);
        foreach (var n in new[] { 1, 5, 10, 20, 40 })
            BenchmarkPublisher(n, templates, 1_000_000, zoom: true);
        BenchmarkPublisher(40, templates, 8_000_000, zoom: true);
        foreach (var n in new[] { 1, 8, 9 })
            BenchmarkPublisher(n, templates, 500_000, zoom: false, adaptive: true);
        CompareWorkerCost(false, report: false);
        CompareWorkerCost(true, report: false);
        CompareWorkerCost(false, report: true);
        CompareWorkerCost(true, report: true);
    }

    internal static void Soak()
    {
        var templates = Enumerable.Range(0, 12).Select(i =>
            MakeSpectrum(Signal.Voice, SsbMode.Usb, 112 + 5.2 * i, i * 0.1, 0.007, 1, Size, i)).ToArray();
        BenchmarkPublisher(40, templates, 192_000, zoom: false, pace: 6000); // 10 min of RF time
        BenchmarkPublisher(40, templates, 1_000_000, zoom: true, pace: 1600);
    }

    private static void BenchmarkPublisher(int count, double[][] templates, uint rate, bool zoom, int pace = 200,
        bool adaptive = false)
    {
        var bins = adaptive ? (ushort)32768 : (ushort)16384;
        var legacy = Detection(SsbMode.Usb);
        var detections = Enumerable.Range(0, count)
            .Select(i => legacy with { FirstDetectedUtc = legacy.FirstDetectedUtc.AddTicks(i) }).ToArray();
        var hce = new HarmonicCarrierEstimator(adaptive ? HarmonicEvidencePolicy.ShortWindow : HarmonicEvidencePolicy.Default);
        var settings = Defaults with { CorrectCarrier = false };
        var timestamps = new double[pace];
        var input = new FtxSpectrumFrame(1, 1, 0, 3, 0, (ulong)Rf, rate, bins, new byte[bins], true)
            { HasSdrConnectIqFft = true };
        var iq = zoom || adaptive ? BenchmarkIq(rate, targetSampleRate: adaptive ? 21_333 : 16_000) : [];
        var nativePower = new double[bins];
        var time = 0L;
        var template = 0;
        var successfulReads = 0;
        HarmonicSpectrumReader reader = Read;
        for (var i = 1; i <= 50; i++)
            Sample(i, false, out _);
        successfulReads = 0;
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < pace; i++)
        {
            var start = Stopwatch.GetTimestamp();
            Sample(i + 51, false, out _);
            timestamps[i] = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }
        var bytes = GC.GetAllocatedBytesForCurrentThread() - allocated;
        var cpuPerSecond = (process.TotalProcessorTime - cpu).TotalMilliseconds / (pace / 10d);
        Sample(pace + 51, true, out var diagnostic);
        var skipped = diagnostic!.Sum(result => result.BudgetSkippedFrames);
        Array.Sort(timestamps);
        Console.WriteLine($"Publisher {count,2} tracks {rate} S/s {(adaptive ? "adaptive" : zoom ? "zoom" : "raw")}: "
            + $"mean {timestamps.Average():F3}, p50 {Percentile(timestamps, .5):F3}, "
            + $"p95 {Percentile(timestamps, .95):F3}, p99 {Percentile(timestamps, .99):F3}, max {timestamps[^1]:F3} ms/tick; "
            + $"{bytes} B/{pace} ticks; CPU {cpuPerSecond / 1000:P1} at 10 Hz; {successfulReads - 1} reads, "
            + $"{skipped} budget skips including 50 warm-up ticks");

        void Sample(int tick, bool diagnostics, out IReadOnlyList<HarmonicAnalysisResult>? reports)
        {
            time = Ticks(tick * 0.1);
            input = input with { SequenceNumber = (uint)tick };
            template = tick % templates.Length;
            _ = hce.Process(detections, input, time, true, reader, time, 1, Options, settings, diagnostics, out reports);
        }

        bool Read(FtxSpectrumFrame frame, Span<double> power, Span<float> zoomIq, out long captured)
        {
            if (!zoomIq.IsEmpty)
                iq.AsSpan().CopyTo(zoomIq);
            else
            {
                var middle = (nativePower.Length - Size) / 2;
                templates[template].AsSpan().CopyTo(nativePower.AsSpan(middle, Size));
                nativePower.AsSpan().CopyTo(power);
            }
            successfulReads++;
            captured = time;
            return true;
        }
    }

    private static float[] BenchmarkIq(uint rate, double pitch = 139.21, SsbMode mode = SsbMode.Usb,
        double carrierOffset = Carrier - Rf, int targetSampleRate = 16_000)
    {
        var iq = new float[HarmonicIqZoom.RequiredFloats(HarmonicIqZoom.Decimation(rate, targetSampleRate))];
        var random = new Random(256);
        var sign = mode == SsbMode.Usb ? 1 : -1;
        for (var i = 0; i < iq.Length; i++)
            iq[i] = (float)(random.NextDouble() - 0.5) * 0.012f;
        for (var h = 3; h * pitch < 2670; h++)
            for (var i = 0; i < iq.Length / 2; i++)
            {
                var (sin, cos) = Math.SinCos(2 * Math.PI * (carrierOffset + sign * h * pitch) * i / rate);
                iq[2 * i] += (float)(cos * 0.06);
                iq[2 * i + 1] += (float)(sin * 0.06);
            }
        return iq;
    }

    private static void CompareWorkerCost(bool enabled, bool report)
    {
        const int frames = 100;
        var signals = Enumerable.Range(-4, 10).Select(i => new global::Signal((long)Rf + i * 6500, SsbMode.Usb))
            .ToArray();
        var inputs = Enumerable.Range(1, frames).Select(i =>
            SsbTestFixtures.MakeFrame(i, (ulong)Rf, 192_000, 16384, 16384, 1, signals)).ToArray();
        using var worker = new SsbDetectionWorker();
        worker.ConfigureDetector(Options, diagnostics: false);
        worker.ConfigureHarmonics(Defaults with { Enabled = enabled, CorrectCarrier = false });
        worker.Configure(true, SsbMode.Usb, 100, false, 2000);
        var submission = new double[frames];
        var publications = 0;
        worker.AnalysisCompleted += _ => Interlocked.Increment(ref publications);
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        var allocated = GC.GetTotalAllocatedBytes(precise: true);
        var start = Stopwatch.GetTimestamp();
        for (var i = 0; i < frames; i++)
        {
            var before = Stopwatch.GetTimestamp();
            worker.Submit(inputs[i]);
            submission[i] = Stopwatch.GetElapsedTime(before).TotalMilliseconds;
            Thread.Sleep(40);
        }
        if (!report)
            return;
        var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var cpuFraction = (process.TotalProcessorTime - cpu).TotalMilliseconds / elapsed;
        var bytes = GC.GetTotalAllocatedBytes(precise: true) - allocated;
        var tracks = worker.GetSnapshot().Count;
        var stats = worker.GetTemporalStatistics()!;
        Array.Sort(submission);
        Console.WriteLine($"Whole worker HCE {(enabled ? "on" : "off")}, {tracks} tracks: "
            + $"base mean {stats.AverageBaseAnalysisMilliseconds:F3} max {stats.MaximumBaseAnalysisMilliseconds:F3} ms; "
            + $"submit p95 {Percentile(submission, .95):F3} max {submission[^1]:F3} ms; "
            + $"{publications} publications, {stats.BaseOverloadFrames} dropped base frames, process CPU {cpuFraction:P1}, {bytes} B");
    }

    internal static void ReplaySpeech(string[] paths)
    {
        var locks = new List<double>();
        var holds = new List<double>();
        var streams = 0;
        var streamsWithLock = 0;
        var accepted = 0;
        var rejected = 0;
        var unknown = 0;
        foreach (var path in paths)
        {
            var (rate, samples) = ReadWave(path);
            var analytic = AnalyticBandpass(samples, rate);
            foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
            {
                var hce = new HarmonicCarrierEstimator();
                var detection = Detection(mode);
                var settings = Defaults with { FilterSpeech = true };
                var track = Track(detection, settings);
                var errors = new List<double>();
                double? first = null;
                var result = default(HarmonicAnalysisResult);
                const int size = 1024;
                var fft = new float[size * 2];
                for (var start = 0; start + size <= samples.Length; start += (int)rate / 10)
                {
                    var sign = mode == SsbMode.Usb ? 1 : -1;
                    for (var i = 0; i < size; i++)
                    {
                        var center = 2 * Math.PI * (Carrier - Rf) * (start + i) / rate;
                        var (sin, cos) = Math.SinCos(center);
                        var a = analytic[2 * (start + i)];
                        var b = sign * analytic[2 * (start + i) + 1];
                        var w = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (size - 1)));
                        fft[2 * i] = (float)(a * cos - b * sin) * w;
                        fft[2 * i + 1] = (float)(a * sin + b * cos) * w;
                    }
                    ComplexFft.Transform(fft);
                    var seconds = (start + size) / (double)rate;
                    var time = Ticks(seconds);
                    var spectrum = new HarmonicSpectrum(Rf - rate / 2d, (double)rate / size, rate,
                        size, HarmonicSpectrumSource.SdrConnectIqFft, time);
                    hce.Analyze(track, detection, spectrum, ShiftedPower(fft), default, Options, settings,
                        Stopwatch.GetTimestamp());
                    result = track.GetResult(time, Base(detection), settings);
                    if (result.Filter == SpeechFilterState.Accepted) accepted++;
                    else if (result.Filter == SpeechFilterState.Rejected) rejected++;
                    else unknown++;
                    var error = Math.Abs(Carrier - result.OutputCarrierHz);
                    if (result.State == HarmonicLockState.Hold)
                        holds.Add(error);
                    if (result.State != HarmonicLockState.Locked)
                        continue;
                    if (error > 25)
                        Console.WriteLine($"Outlier {Path.GetFileNameWithoutExtension(path)} {mode} at {seconds:F2}s: "
                            + $"{error:F1} Hz; {result.ValidFrames} fits in {result.ObservedSeconds:F2}s, "
                            + $"F0 {result.PitchHz:F1}; raw/folded spread {result.PitchSpreadHz:F1}/{result.FoldedPitchSpreadHz:F1}; "
                            + $"alias {result.PhaseAlias:P0}, dominance {result.Dominance:P0}, agreement {result.Consensus:P0}; "
                            + $"RMS {result.FitRmsHz:F1} Hz, uncertainty {result.CarrierUncertaintyHz:F1} Hz");
                    first ??= seconds;
                    errors.Add(error);
                }
                Print(Path.GetFileNameWithoutExtension(path) + " " + mode, result, errors, first);
                if (errors.Count != 0)
                    streamsWithLock++;
                streams++;
                locks.AddRange(errors);
            }
        }
        var sorted = locks.Order().ToArray();
        Console.WriteLine($"Speech replay: {streamsWithLock}/{streams} streams locked; {locks.Count} locked, {holds.Count} held; "
            + $"speech decisions {accepted} accepted / {rejected} rejected / {unknown} unknown");
        if (sorted.Length > 0)
            Console.WriteLine($"MAE {sorted.Average():F2}, median {Percentile(sorted, .5):F2}, P95 {Percentile(sorted, .95):F2}, "
                + $"P99 {Percentile(sorted, .99):F2}, max {sorted[^1]:F2} Hz; >25 Hz: "
                + $"{locks.Count(error => error > 25)} locked, {holds.Count(error => error > 25)} held");
    }

    // Actual human voice with digitally known SSB carrier, not an off-air recording.
    // Feed PCM IQ through the SDRconnect FFT front-end, then the normal detector worker.
    internal static void ReplayWorkerSpeech(string path, string source)
    {
        var (audioRate, samples) = ReadWave(path);
        var analytic = AnalyticBandpass(samples, audioRate);
        var rate = source switch
        {
            "raw" or "udp-short" => 500_000u,
            "long" or "udp" => 192_000u,
            "zoom" => 1_000_000u,
            _ => throw new ArgumentException("Expected raw, long, zoom, udp or udp-short.", nameof(source))
        };
        var sdrConnect = source is not ("udp" or "udp-short");
        const int pace = 25;
        var chunkSamples = (int)rate / pace;
        var packet = new byte[chunkSamples * 4];
        foreach (var mode in new[] { SsbMode.Usb, SsbMode.Lsb })
        {
            var fft = new SdrConnectIqSpectrum(framesPerSecond: pace);
            fft.SetReference(Enumerable.Repeat((byte)92, 512).ToArray());
            var actualIqGate = new object();
            var sign = mode == SsbMode.Usb ? 1 : -1;
            var random = new Random(319);
            var timestamp = 0L;
            var start = HarmonicCarrierEstimator.TimeTicks();
            using var worker = new SsbDetectionWorker { HarmonicSpectrumReader = Read };
            worker.ConfigureDetector(new SsbDetectorOptions(), diagnostics: false);
            worker.Configure(true, mode, 50, false, 2000);
            worker.ConfigureHarmonics(Defaults);
            var identity = new SsbFrameIdentityTracker();
            var counts = new Dictionary<string, int>();
            var total = samples.Length * (long)rate / audioRate / chunkSamples;
            var detected = 0;
            var corrected = 0;
            var locked = 0;
            var standardError = 0d;
            var selectedError = 0d;
            var correctedError = 0d;
            var standardWhenCorrected = 0d;
            for (var index = 0; index < total; index++)
            {
                for (var i = 0; i < chunkSamples; i++)
                {
                    var n = (long)index * chunkSamples + i;
                    var audioPosition = n * (double)audioRate / rate;
                    var pos = Math.Min((int)audioPosition, samples.Length - 2);
                    var fraction = Math.Min(audioPosition - pos, 1);
                    var a = analytic[pos * 2] * (1 - fraction) + analytic[pos * 2 + 2] * fraction;
                    var b = sign * (analytic[pos * 2 + 1] * (1 - fraction) + analytic[pos * 2 + 3] * fraction);
                    var (sin, cos) = Math.SinCos(2 * Math.PI * (Carrier - Rf) * n / rate);
                    Write(i * 4, a * cos - b * sin);
                    Write(i * 4 + 2, a * sin + b * cos);
                }

                var deadline = start + (index + 1) * TimeSpan.TicksPerSecond / pace;
                var wait = deadline - HarmonicCarrierEstimator.TimeTicks();
                if (wait > 0)
                    Thread.Sleep(TimeSpan.FromTicks(wait));
                byte[]? bins;
                lock (actualIqGate)
                {
                    fft.AppendIq(packet, rate);
                    if (fft.TryGenerate(rate, out bins, out var end))
                        timestamp = start + end * TimeSpan.TicksPerSecond / rate;
                }
                if (bins is not null)
                {
                    var frame = new FtxSpectrumFrame(1, 1, (uint)index + 1, 1, 0,
                        (ulong)Rf, rate, (ushort)bins.Length, bins, true) { HasSdrConnectIqFft = sdrConnect };
                    worker.SubmitIdentified(frame, identity.Observe(frame), DateTime.UtcNow, fromSdrConnect: sdrConnect);
                }

                var detection = worker.GetSnapshot().MinBy(d => Math.Abs(d.StandardCarrierBeforeRasterHz!.Value - Carrier));
                if (detection is null)
                    continue;
                detected++;
                var baseline = Math.Abs(detection.StandardCarrierBeforeRasterHz!.Value - Carrier);
                var selected = Math.Abs(detection.SelectedCarrierBeforeRasterHz!.Value - Carrier);
                standardError += baseline;
                selectedError += selected;
                var key = detection.HarmonicEstimate is { } result ? $"{result.State}/{result.Reason}" : "No estimate";
                counts[key] = counts.GetValueOrDefault(key) + 1;
                if (detection.CarrierSource == SsbCarrierSource.Harmonic)
                {
                    corrected++;
                    if (detection.HarmonicEstimate?.State == HarmonicLockState.Locked)
                        locked++;
                    standardWhenCorrected += baseline;
                    correctedError += selected;
                }
            }

            Console.WriteLine(FormattableString.Invariant(
                $"{Path.GetFileName(path)} {source} {mode}: detection={detected}/{total}; HCE={corrected}/{total} ({corrected / (double)total:P1}) including {locked} locked; pre-raster MAE all={standardError / detected:F2} -> {selectedError / detected:F2} Hz; HCE-selected subset={standardWhenCorrected / corrected:F2} -> {correctedError / corrected:F2} Hz"));
            Console.WriteLine(string.Join(", ", counts.Select(pair => $"{pair.Key}={pair.Value}")));

            bool Read(FtxSpectrumFrame frame, Span<double> power, Span<float> iq, out long captured)
            {
                lock (actualIqGate)
                {
                    captured = timestamp;
                    return fft.TryGetAnalysisInput(power.Length, iq.Length, out var window)
                        && fft.TryCopyAnalysisInput(window, power, iq);
                }
            }

            void Write(int offset, double sample) => BinaryPrimitives.WriteInt16LittleEndian(packet.AsSpan(offset, 2),
                (short)Math.Clamp(Math.Round((sample + 0.025 * (random.NextDouble() - 0.5)) * 32768), -32768, 32767));
        }
    }

    internal static (uint Rate, double[] Samples) ReadWave(string path)
    {
        using var reader = new BinaryReader(File.OpenRead(path));
        if (new string(reader.ReadChars(4)) != "RIFF")
            throw new InvalidDataException("Expected a RIFF WAV file.");
        _ = reader.ReadUInt32();
        if (new string(reader.ReadChars(4)) != "WAVE")
            throw new InvalidDataException("Expected WAVE format.");
        uint rate = 0;
        while (reader.BaseStream.Position + 8 <= reader.BaseStream.Length)
        {
            var tag = new string(reader.ReadChars(4));
            var count = reader.ReadUInt32();
            var end = reader.BaseStream.Position + count + (count & 1);
            if (tag == "fmt " && count >= 16)
            {
                var format = reader.ReadUInt16();
                var channels = reader.ReadUInt16();
                rate = reader.ReadUInt32();
                _ = reader.ReadUInt32();
                _ = reader.ReadUInt16();
                var bits = reader.ReadUInt16();
                if (format != 1 || channels != 1 || bits != 16 || rate < 8000)
                    throw new InvalidDataException("Expected mono PCM16 WAV at 8 kHz or higher.");
            }
            if (tag == "data" && rate > 0)
            {
                var samples = new double[count / 2];
                for (var i = 0; i < samples.Length; i++)
                    samples[i] = reader.ReadInt16() / 32768d;
                return (rate, samples);
            }
            reader.BaseStream.Position = end;
        }
        throw new InvalidDataException("No WAV payload.");
    }

    internal static double[] AnalyticBandpass(double[] samples, uint rate)
    {
        // A complex, windowed sinc bandpass keeps only positive audio frequencies.
        // Its conjugate yields LSB, with the carrier added independently during FFT preparation.
        const int half = 80;
        var filter = new double[2 * (2 * half + 1)];
        for (var i = -half; i <= half; i++)
        {
            const double low = 300, high = 2800;
            var x = (double)i / rate;
            var window = 0.5 + 0.5 * Math.Cos(Math.PI * i / half);
            var gain = window * (i == 0 ? (high - low) / rate : Math.Sin(Math.PI * (high - low) * x) / (Math.PI * i));
            var (sin, cos) = Math.SinCos(Math.PI * (high + low) * x);
            filter[2 * (i + half)] = gain * cos;
            filter[2 * (i + half) + 1] = gain * sin;
        }
        var result = new double[2 * samples.Length];
        for (var i = half; i < samples.Length - half; i++)
            for (var j = -half; j <= half; j++)
            {
                result[2 * i] += samples[i - j] * filter[2 * (j + half)];
                result[2 * i + 1] += samples[i - j] * filter[2 * (j + half) + 1];
            }
        return result;
    }

    private static SsbDetection Detection(SsbMode mode)
    {
        var sign = mode == SsbMode.Usb ? 1 : -1;
        var baseHz = Carrier + sign * 149.8;
        var edge = baseHz + sign * Options.CarrierOffsetHz;
        return new(SsbSignalDetector.RoundAbsoluteFrequency(baseHz, 100), mode, 0.9, 20, 2900,
            DateTime.UnixEpoch, DateTime.UnixEpoch.AddSeconds(1))
        {
            EstimatedFrequencyHz = edge,
            BandStartFrequencyHz = Math.Min(edge, Carrier + sign * 2950),
            BandEndFrequencyHz = Math.Max(edge, Carrier + sign * 2950)
        };
    }

    private static double Base(SsbDetection detection) => detection.EstimatedFrequencyHz
        + (detection.Mode == SsbMode.Usb ? -Options.CarrierOffsetHz : Options.CarrierOffsetHz);

    private static HarmonicTrackState Track(SsbDetection detection, HarmonicAnalysisSettings settings) =>
        new(1, detection.Mode, detection.FirstDetectedUtc, Base(detection), detection.BandwidthHz, settings);

    private static void Analyze(HarmonicCarrierEstimator hce, HarmonicTrackState track, SsbDetection detection,
        double[] power, int size, long time, HarmonicAnalysisSettings settings)
    {
        var binHz = (double)Rate / size;
        var spectrum = new HarmonicSpectrum(Rf - Rate / 2d, binHz, Rate, size,
            HarmonicSpectrumSource.SdrConnectIqFft, time);
        hce.Analyze(track, detection, spectrum, power, default, Options, settings, Stopwatch.GetTimestamp(),
            binHz * 2.5 > settings.MinimumPitchHz);
    }

    private static double[] MakeSpectrum(Signal signal, SsbMode mode, double pitch, double seconds,
        double noise, int fading, int size, int seed, double slope = 0, double rfShift = 0, bool hann = true)
    {
        var fft = new float[2 * size];
        var random = new Random(77173 + seed);
        var sign = mode == SsbMode.Usb ? 1 : -1;
        var dt = size / (double)Rate;
        for (var i = 0; i < size; i++)
        {
            var (sin, cos) = Math.SinCos(2 * Math.PI * random.NextDouble());
            var magnitude = noise * Math.Sqrt(-2 * Math.Log(Math.Max(1e-12, random.NextDouble())));
            fft[i * 2] = (float)(magnitude * cos);
            fft[i * 2 + 1] = (float)(magnitude * sin);
        }
        if (signal is Signal.Voice or Signal.StaticComb or Signal.OctaveComb or Signal.Overlap or Signal.Adjacent
            or Signal.TwoVoices or Signal.Clipped)
        {
            var comb = signal is Signal.StaticComb or Signal.OctaveComb;
            AddVoice(Carrier - Rf + rfShift, pitch, slope, 1, comb);
            if (signal == Signal.Adjacent)
                AddVoice(Carrier - Rf + sign * 3110, 166 + 28 * Math.Sin(seconds), -8, 1.3, false);
            else if (signal == Signal.Overlap)
                AddVoice(Carrier - Rf + sign * 140, 180, 0, 0.95, true);
            else if (signal == Signal.TwoVoices)
                AddVoice(Carrier - Rf + sign * 175, 198 + 29 * Math.Cos(seconds * 3), -12, 1, false);
        }
        if (signal == Signal.Cw && seed % 7 < 4) AddTone(sign * 803, .3, 0);
        if (signal == Signal.MultiTone)
            foreach (var hz in new[] { 402, 612, 711, 1000, 1172, 1419, 1853, 1932, 2122, 2579 })
                AddTone(sign * hz, .1, 0);
        if (signal == Signal.Radar && seed % 5 < 3) AddTone(sign * 1550, .35, sign * 30000);
        if (signal == Signal.Chords)
            foreach (var ratio in new[] { 1, 1.25, 1.5 })
                for (var n = 1; n <= 6; n++)
                    AddTone(sign * 220 * ratio * n * (1 + seed / 5 % 4 * .08), .18 / n, 0);
        if (signal == Signal.Clipped)
            for (var k = 0; k < fft.Length; k++) fft[k] = Math.Clamp(fft[k], -.16f, .16f);
        if (signal == Signal.Tone || fading == 3)
            AddTone(Carrier - Rf + sign * 1122.1, 0.1, 0);
        if (signal is Signal.Ft8Like or Signal.Ft4Like or Signal.RttyLike)
        {
            var spacing = signal == Signal.Ft8Like ? 6.25 : signal == Signal.Ft4Like ? 20.8333 : 170;
            var baud = signal == Signal.Ft8Like ? 6.25 : signal == Signal.Ft4Like ? 20.8333 : 45.45;
            var symbols = signal == Signal.Ft8Like ? 8 : signal == Signal.Ft4Like ? 4 : 2;
            double phase = 0;
            for (var i = 0; i < size; i++)
            {
                var n = (int)((seconds + i / (double)Rate) * baud);
                var tone = ((n * 17) ^ (n / 3)) % symbols;
                phase += 2 * Math.PI * (Carrier - Rf + sign * (1000 + spacing * tone)) / Rate;
                fft[2 * i] += (float)(0.35 * Math.Cos(phase));
                fft[2 * i + 1] += (float)(0.35 * Math.Sin(phase));
            }
        }
        if (signal == Signal.Impulse)
            for (var i = seed % 7; i < size; i += (int)(Rate / 125))
                fft[2 * i] += 1;
        for (var i = 0; i < size; i++)
        {
            var window = hann ? (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (size - 1))) : 1f;
            fft[2 * i] *= window;
            fft[2 * i + 1] *= window;
        }
        ComplexFft.Transform(fft);
        return ShiftedPower(fft);

        void AddVoice(double rf, double f0, double df, double strength, bool constant)
        {
            var formant = constant ? 850 : 700 + 310 * Math.Sin(seconds * 4.5);
            var formant2 = constant ? 1800 : 1700 + 420 * Math.Sin(seconds * 6.2 + 1);
            for (var n = 2; n * f0 <= 2820; n++)
            {
                var audio = n * f0;
                if (audio < 285 || (fading == 1 && n is 5 or 6 or 7)
                    || (fading == 2 && n % 6 == 2))
                    continue;
                var shape = 0.11 + 0.46 * Math.Exp(-Math.Pow((audio - formant) / 370, 2))
                    + 0.36 * Math.Exp(-Math.Pow((audio - formant2) / 480, 2));
                var qsb = fading == 2 ? 0.27 + 0.73 * Math.Pow(Math.Sin(seconds * 2.1), 2) : 1;
                var ripple = fading > 0 ? 0.33 + 0.67 * random.NextDouble() : 1;
                AddTone(rf + sign * audio, strength * 0.22 * shape * qsb * ripple, sign * n * df);
            }
        }

        void AddTone(double hz, double amplitude, double drift)
        {
            var phase = random.NextDouble() * 2 * Math.PI;
            for (var i = 0; i < size; i++)
            {
                var t = i / (double)Rate - dt / 2;
                var (sin, cos) = Math.SinCos(phase + 2 * Math.PI * (hz * t + 0.5 * drift * t * t));
                fft[2 * i] += (float)(amplitude * cos);
                fft[2 * i + 1] += (float)(amplitude * sin);
            }
        }
    }

    private static double[] ShiftedPower(float[] fft)
    {
        var power = new double[fft.Length / 2];
        for (var k = 0; k < power.Length; k++)
        {
            var j = (k + power.Length / 2) % power.Length;
            power[k] = (double)fft[2 * j] * fft[2 * j] + (double)fft[2 * j + 1] * fft[2 * j + 1];
        }
        return power;
    }

    private static int ArgMax(ReadOnlySpan<double> bins)
    {
        var winner = 0;
        for (var i = 1; i < bins.Length; i++)
            if (bins[i] > bins[winner])
                winner = i;
        return winner;
    }

    private static long Ticks(double seconds) => (long)Math.Round(TimeSpan.TicksPerSecond * seconds);
    private static double Percentile(double[] sorted, double p) => sorted[(int)Math.Round((sorted.Length - 1) * p)];

    private static void Print(string label, HarmonicAnalysisResult result, List<double> errors, double? first)
    {
        var values = errors.Order().ToArray();
        var accuracy = values.Length == 0 ? "—" : $"MAE {values.Average():F2}, median {Percentile(values, .5):F2}, "
            + $"P95 {Percentile(values, .95):F2}, P99 {Percentile(values, .99):F2}, max {values[^1]:F2} Hz";
        Console.WriteLine($"{label}: {values.Length} locked frames, first {first:F2} s, {accuracy}; "
            + $"final {result.State}, carrier {result.CarrierConfidence:F0}%, speech {result.SpeechConfidence:F0}% "
            + $"({result.Filter}), F0 {result.PitchHz:F1} ±spread {result.PitchSpreadHz:F1}, "
            + $"{result.Harmonics} harmonics, {result.Reason}, RF {result.EstimatedCarrierHz:F2}, second {result.SecondCarrierHz:F2}, "
            + $"dominance {result.Dominance:P0}, agreement {result.Consensus:P0}");
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
