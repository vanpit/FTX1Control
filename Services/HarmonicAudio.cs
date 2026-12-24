using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace FTX1Control.Services;

internal readonly record struct AudioReceiver(int Hz, SsbMode Mode, double Low, double High,
    long TxRevision, long RoutingRevision, int Dial, int FilterKey);

internal readonly record struct AudioEvidence(AudioReceiver Receiver, long Sample, long LastLock,
    HarmonicLockState State, HarmonicReason Reason, double? Carrier)
{
    internal static AudioEvidence Missing => new(default, 0, 0, HarmonicLockState.Fallback,
        HarmonicReason.NoFreshSpectrum, null);
}

// Same C projection, eligibility and stationary evidence policy as the 16 kHz replay.
// Only the worker touches the estimator. A generation change discards even in-flight results.
internal sealed class HarmonicAudio
{
    internal const long Delay = 75 * TimeSpan.TicksPerMillisecond;
    private const long Gap = TimeSpan.TicksPerSecond / 2;
    private const int Size = 1024, Rate = 16000, Taps = 48;
    private static readonly HarmonicAnalysisSettings Settings = new();
    private static readonly HarmonicEvidencePolicy Policy = HarmonicEvidencePolicy.Stationary;
    private readonly HarmonicPeakExtractor _peaks = new();
    private readonly float[] _fft = new float[Size * 2], _hann = new float[Size];
    private readonly double[] _power = new double[Size];
    private readonly float[] _ring = new float[16384], _window = new float[16384];
    private readonly float[] _kernel = new float[128 * Taps];
    private readonly object _gate = new();
    private int _rate, _count, _head, _generation, _kernelRate, _workerGeneration = -1;
    private long _session, _last, _readyAfter;
    private int _samplesSinceAnalysis;
    private bool _busy;
    private AudioReceiver? _receiver;
    private HarmonicTrackState? _track;
    private SsbDetection? _band;
    private AudioEvidence _output = AudioEvidence.Missing;
    internal long CpuTicks;
    internal long Frames;

    internal HarmonicAudio()
    {
        for (int i = 0; i < Size; i++)
            _hann[i] = (float)(.5 - .5 * Math.Cos(2 * Math.PI * i / (Size - 1)));
    }

    private void Reset(long now)
    {
        _generation++;
        _head = _count = 0;
        _last = _samplesSinceAnalysis = 0;
        // Flush the measured receiver delay plus a packet before collecting a new window.
        _readyAfter = now + 2 * Delay;
        _output = AudioEvidence.Missing;
    }

    internal AudioEvidence Configure(AudioReceiver? receiver, long session, long now)
    {
        lock (_gate)
        {
            if (_session != session || receiver != _receiver || (_last != 0 && now - _last > Gap))
            {
                var reason = _session != session || receiver != _receiver
                    ? HarmonicReason.SpectrumUnavailable : HarmonicReason.NoFreshSpectrum;
                _receiver = receiver;
                _session = session;
                Reset(now);
                _output = _output with { Reason = reason };
            }
            return _output.Sample != 0 && now - _output.Sample > Gap ? AudioEvidence.Missing : _output;
        }
    }

    internal void Push(List<float>? samples, int rate, long session, long now)
    {
        lock (_gate)
        {
            if (_receiver is not { } rx || session != _session) return;
            if (samples is not { Count: > 0 } || rate is < 8000 or > 192000)
            {
                if (_last != 0) Reset(now);
                return;
            }
            if (_rate != rate || (_last != 0 && now - _last > Gap))
            {
                _rate = rate;
                Reset(now);
            }
            if (now < _readyAfter) return;
            _last = now;
            int length = (int)Math.Ceiling(Size * rate / (double)Rate) + Taps;
            foreach (var x in samples)
            {
                if (!float.IsFinite(x)) { Reset(now); return; }
                _ring[_head] = x;
                _head = (_head + 1) % _ring.Length;
            }
            _count = Math.Min(length, _count + samples.Count);
            // Schedule by sample count: packet jitter must not halve the observation rate.
            int interval = rate / Settings.AnalysesPerSecond;
            _samplesSinceAnalysis = Math.Min(2 * interval, _samplesSinceAnalysis + samples.Count);
            if (_busy || _count < length || _samplesSinceAnalysis < interval) return;
            _samplesSinceAnalysis %= interval;
            int from = (_head + _ring.Length - length) % _ring.Length;
            int part = Math.Min(length, _ring.Length - from);
            Array.Copy(_ring, from, _window, 0, part);
            Array.Copy(_ring, 0, _window, part, length - part);
            _busy = true;
            ThreadPool.QueueUserWorkItem(static job => job.worker.Process(job.rx, job.rate, job.time, job.generation),
                (worker: this, rx, rate, time: now - Delay, generation: _generation), false);
        }
    }

    private void Process(AudioReceiver rx, int rate, long time, int generation)
    {
        long cpu = HceCpu.Read();
        var result = AudioEvidence.Missing;
        try
        {
            if (_workerGeneration != generation)
            {
                _track = null;
                _workerGeneration = generation;
            }
            result = Analyze(rx, rate, time, _window);
        }
        catch (Exception ex)
        {
            _track = null;
            Trace.TraceError($"HCE Audio: {ex}");
        }
        finally
        {
            Interlocked.Add(ref CpuTicks, HceCpu.Read() - cpu);
            Interlocked.Increment(ref Frames);
            lock (_gate)
            {
                if (generation == _generation) _output = result;
                _busy = false;
            }
        }
    }

    // Fractional-delay low-pass FIR. The history includes the filter shoulders.
    private void PrepareKernel(int rate)
    {
        double cutoff = Math.Min(.47, 6000d / rate);
        for (int phase = 0; phase < 128; phase++)
        {
            double sum = 0;
            var taps = _kernel.AsSpan(phase * Taps, Taps);
            for (int j = 0; j < Taps; j++)
            {
                double x = j - Taps / 2 - phase / 128d;
                double sinc = x == 0 ? 2 * cutoff : Math.Sin(2 * Math.PI * cutoff * x) / (Math.PI * x);
                taps[j] = (float)(sinc * (.5 - .5 * Math.Cos(2 * Math.PI * j / (Taps - 1))));
                sum += taps[j];
            }
            for (int j = 0; j < Taps; j++) taps[j] /= (float)sum;
        }
        _kernelRate = rate;
    }

    internal AudioEvidence Analyze(AudioReceiver rx, int rate, long time, ReadOnlySpan<float> pcm)
    {
        long start = Stopwatch.GetTimestamp();
        if (_track == null)
        {
            _track = new(1, rx.Mode, DateTime.UnixEpoch, rx.Hz, rx.High - rx.Low, Settings, Policy);
            _band = new(rx.Hz, rx.Mode, 1, 0, rx.High - rx.Low, DateTime.UnixEpoch, DateTime.UnixEpoch)
                { BandStartFrequencyHz = rx.Low, BandEndFrequencyHz = rx.High };
            Array.Clear(_power);
        }
        if (_kernelRate != rate) PrepareKernel(rate);
        for (int i = 0; i < Size; i++)
        {
            double pos = i * (double)rate / Rate;
            int index = (int)pos;
            int phase = (int)((pos - index) * 128);
            float x = 0;
            if (rate == Rate) x = pcm[index + Taps / 2];
            else for (int j = 0; j < Taps; j++) x += pcm[index + j] * _kernel[phase * Taps + j];
            _fft[2*i] = x * _hann[i];
            _fft[2*i+1] = 0;
        }
        ComplexFft.Transform(_fft);
        int sign = rx.Mode == SsbMode.Usb ? 1 : -1;
        for (int i = 0; i < Size / 2; i++)
            _power[Size/2 + sign*i] = _fft[2*i] * _fft[2*i] + _fft[2*i+1] * _fft[2*i+1];
        var spectrum = new HarmonicSpectrum(rx.Hz - Rate/2, Rate/(double)Size, Rate, Size,
            HarmonicSpectrumSource.LocalIqFft, time);
        Span<SpectralPeak> peaks = stackalloc SpectralPeak[HarmonicPeakExtractor.MaximumPeaks];
        Span<HarmonicGrid> grids = stackalloc HarmonicGrid[3];
        int count = _peaks.Extract(spectrum, _power, default, rx.Hz, sign, rx.Low, rx.High,
            Settings, peaks, out var features, out var reason);
        if (reason == HarmonicReason.InsufficientHarmonics && features.LevelDb < Policy.MinimumLevelDb)
            reason = HarmonicReason.InsufficientSignalLevel;
        int fits = reason == HarmonicReason.InsufficientHarmonics
            ? SpectrumComb.Fit(_power, spectrum, rx.Hz, sign, _band!, Settings, grids, false) : 0;
        _track.LastAttemptTicks = time;
        _track.Observe(spectrum, rx.Hz, grids[..fits], features, count,
            Stopwatch.GetElapsedTime(start).TotalMilliseconds, fits == 0 ? reason : HarmonicReason.GatheringData, Settings);
        var r = _track.GetResult(time, rx.Hz, Settings);
        return new(rx, time, r.UsesHarmonicCarrier ? _track.ValidUntil(Settings) - Settings.HoldSeconds * TimeSpan.TicksPerSecond : 0,
            r.State, r.Reason, r.UsesHarmonicCarrier ? r.OutputCarrierHz : null);
    }
}

internal static class HceCpu
{
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(IntPtr thread, out long created, out long exited, out long kernel, out long user);
    internal static long Read() => OperatingSystem.IsWindows() &&
        GetThreadTimes(GetCurrentThread(), out _, out _, out var kernel, out var user) ? kernel + user : 0;
}
