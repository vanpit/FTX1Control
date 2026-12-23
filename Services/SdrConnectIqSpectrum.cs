using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Threading;

namespace FTX1Control.Services;

internal sealed class SdrConnectIqSpectrum
{
    internal const int DefaultFftSize = 32768;
    internal const int DefaultFramesPerSecond = 50;
    private const int MaximumBufferedSamples = 4 * 1024 * 1024;
    internal int FftSize { get; }
    internal int FramesPerSecond { get; }
    private float[] _samples;
    private readonly float[] _fft;
    private readonly float[] _window;
    private readonly double[] _power;
    private double[] _offsets = [];
    private readonly double _windowSum;
    private int _writePosition;
    private int _sampleCount;
    private long _totalSamples;
    private double _nextWindowEnd;
    private uint _sampleRate;
    private byte[]? _reference;
    private long _skippedWindows;
    private double _lastCalculationMilliseconds;
    private double _lastInputLagMilliseconds;
    private long _lastValidWindowEnd;
    private bool _powerValid;
    private int _iqVersion;
    private int _powerVersion;

    internal readonly record struct AnalysisInput(float[]? Samples, double[]? Power, int Index, int Version);
    internal long SkippedWindows => Interlocked.Read(ref _skippedWindows);
    internal double LastCalculationMilliseconds => Volatile.Read(ref _lastCalculationMilliseconds);
    internal double LastInputLagMilliseconds => Volatile.Read(ref _lastInputLagMilliseconds);

    internal SdrConnectIqSpectrum(int fftSize = DefaultFftSize, int framesPerSecond = DefaultFramesPerSecond)
    {
        if (fftSize is not (8192 or 16384 or 32768))
            throw new ArgumentOutOfRangeException(nameof(fftSize));
        FftSize = fftSize;
        if (framesPerSecond is not (15 or 25 or 30 or 40 or 50 or 60))
            throw new ArgumentOutOfRangeException(nameof(framesPerSecond));
        FramesPerSecond = framesPerSecond;
        _samples = new float[fftSize * 2];
        _fft = new float[fftSize * 2];
        _window = new float[fftSize];
        _power = new double[fftSize];
        for (var i = 0; i < FftSize; i++)
        {
            _window[i] = 0.5f - 0.5f * (float)Math.Cos(2 * Math.PI * i / (FftSize - 1));
            _windowSum += _window[i];
        }
    }

    internal void Reset()
    {
        _writePosition = 0;
        _sampleCount = 0;
        _totalSamples = 0;
        _nextWindowEnd = 0;
        _reference = null;
        _lastValidWindowEnd = 0;
        _powerValid = false;
        Interlocked.Add(ref _iqVersion, 2);
        Interlocked.Add(ref _powerVersion, 2);
    }

    internal void SetReference(byte[] spectrum) => _reference = spectrum;

    internal bool AppendIq(ReadOnlySpan<byte> iq, uint sampleRate)
    {
        if (iq.Length == 0 || iq.Length % 4 != 0)
            return false;
        if (sampleRate != 0 && sampleRate != _sampleRate)
        {
            var requested = (long)sampleRate / 4 + FftSize;
            if (requested > MaximumBufferedSamples)
                throw new ArgumentOutOfRangeException(nameof(sampleRate), "SDRconnect IQ sample rate exceeds the buffer limit.");
            var capacity = Math.Max(FftSize * 2, (int)requested);
            _samples = new float[capacity * 2];
            _sampleRate = sampleRate;
            _sampleCount = _writePosition = 0;
            _totalSamples = 0;
            _nextWindowEnd = 0;
            _lastValidWindowEnd = 0;
            _powerValid = false;
        }
        var capacitySamples = _samples.Length / 2;
        Interlocked.Increment(ref _iqVersion);
        for (var i = 0; i < iq.Length; i += 4)
        {
            _samples[2 * _writePosition] = BinaryPrimitives.ReadInt16LittleEndian(iq.Slice(i, 2)) / 32768f;
            _samples[2 * _writePosition + 1] = BinaryPrimitives.ReadInt16LittleEndian(iq.Slice(i + 2, 2)) / 32768f;
            if (++_writePosition == capacitySamples)
                _writePosition = 0;
        }
        _sampleCount = (int)Math.Min(capacitySamples, (long)_sampleCount + iq.Length / 4);
        _totalSamples += iq.Length / 4;
        Interlocked.Increment(ref _iqVersion);
        return true;
    }

    internal bool TryGenerate(uint sampleRate, out byte[]? spectrum, out long windowEnd)
    {
        spectrum = null;
        windowEnd = 0;
        if (_sampleRate != sampleRate || _sampleCount < FftSize
            || _reference is not { Length: > 0 } reference
            || reference.Length > FftSize || FftSize % reference.Length != 0)
            return false;

        // Keep one nominal IQ packet in reserve so its windows can be paced between packets.
        var reserve = sampleRate / 20d;
        if (_nextWindowEnd == 0)
        {
            if (_totalSamples < FftSize + reserve)
                return false;
            _nextWindowEnd = _totalSamples - reserve;
        }
        var oldestEnd = _totalSamples - _sampleCount + FftSize;
        if (_nextWindowEnd < oldestEnd || _totalSamples - _nextWindowEnd > sampleRate / 5d + FftSize)
        {
            var next = Math.Max(oldestEnd, _totalSamples - reserve);
            var skipped = (long)Math.Ceiling((next - _nextWindowEnd) * FramesPerSecond / sampleRate);
            Interlocked.Add(ref _skippedWindows, Math.Max(1, skipped));
            _nextWindowEnd = next;
        }
        windowEnd = (long)Math.Floor(_nextWindowEnd);
        if (windowEnd > _totalSamples)
            return false;
        if (!Calculate(windowEnd, reference, out spectrum))
            return false;
        _lastValidWindowEnd = windowEnd;
        _powerValid = true;
        Volatile.Write(ref _lastInputLagMilliseconds, (_totalSamples - windowEnd) * 1000d / sampleRate);
        // Windows may overlap, but each advances over new input samples.
        _nextWindowEnd += sampleRate / (double)FramesPerSecond;
        return true;
    }

    // Capture only indices and references under the source lock. Copying is done
    // outside that lock; races with producer writes invalidate the copy.
    internal bool TryGetAnalysisInput(int powerLength, int iqLength, out AnalysisInput input)
    {
        input = default;
        if (_lastValidWindowEnd == 0)
            return false;
        if (powerLength != 0)
        {
            if (!_powerValid || powerLength != _power.Length)
                return false;
            input = new(null, _power, 0, _powerVersion);
            return true;
        }

        var first = _lastValidWindowEnd - iqLength / 2;
        if (first < _totalSamples - _sampleCount || iqLength <= 0 || (iqLength & 1) != 0)
            return false;
        input = new(_samples, null, (int)(2 * (first % (_samples.Length / 2))), _iqVersion);
        return true;
    }

    internal bool TryCopyAnalysisInput(in AnalysisInput input, Span<double> power, Span<float> iq)
    {
        if (input.Power is { } sourcePower)
        {
            if (Volatile.Read(ref _powerVersion) != input.Version)
                return false;
            sourcePower.AsSpan().CopyTo(power);
            Thread.MemoryBarrier();
            return Volatile.Read(ref _powerVersion) == input.Version;
        }

        if (input.Samples is not { } samples || Volatile.Read(ref _iqVersion) != input.Version)
            return false;
        var tail = Math.Min(iq.Length, samples.Length - input.Index);
        samples.AsSpan(input.Index, tail).CopyTo(iq);
        samples.AsSpan(0, iq.Length - tail).CopyTo(iq[tail..]);
        Thread.MemoryBarrier();
        return Volatile.Read(ref _iqVersion) == input.Version;
    }

    private bool Calculate(long windowEnd, byte[] reference, out byte[]? spectrum)
    {
        spectrum = null;
        _powerValid = false;
        var started = Stopwatch.GetTimestamp();
        var capacitySamples = _samples.Length / 2;
        var first = windowEnd - FftSize;
        for (var i = 0; i < FftSize; i++)
        {
            var position = (int)((first + i) % capacitySamples);
            _fft[2 * i] = _samples[2 * position] * _window[i];
            _fft[2 * i + 1] = _samples[2 * position + 1] * _window[i];
        }
        ComplexFft.Transform(_fft);
        var normalization = _windowSum * _windowSum;
        Interlocked.Increment(ref _powerVersion);
        for (var i = 0; i < FftSize; i++)
        {
            var index = (i + FftSize / 2) % FftSize;
            var real = _fft[2 * index];
            var imaginary = _fft[2 * index + 1];
            _power[i] = ((double)real * real + (double)imaginary * imaginary) / normalization;
        }
        Interlocked.Increment(ref _powerVersion);

        // Anchor IQ power to the API's displayed spectrum without assuming an absolute IQ gain.
        if (_offsets.Length != reference.Length)
            _offsets = new double[reference.Length];
        var offsets = _offsets;
        var offsetCount = 0;
        var groupSize = FftSize / reference.Length;
        for (var i = 0; i < reference.Length; i++)
        {
            if (reference[i] is 0 or 255)
                continue;
            double sum = 0;
            for (var j = 0; j < groupSize; j++)
                sum += _power[i * groupSize + j];
            var iqDb = 10 * Math.Log10(Math.Max(sum / groupSize, 1e-20));
            var referenceDb = -160 + reference[i] * 128d / 255;
            offsets[offsetCount++] = referenceDb - iqDb;
        }
        if (offsetCount < Math.Max(1, reference.Length / 4))
            return false;
        Array.Sort(offsets, 0, offsetCount);
        var offset = offsets[offsetCount / 2];
        spectrum = new byte[FftSize];
        for (var i = 0; i < FftSize; i++)
        {
            var db = 10 * Math.Log10(Math.Max(_power[i], 1e-20)) + offset;
            spectrum[i] = (byte)Math.Clamp((int)Math.Round((db + 160) * 255 / 128), 0, 255);
        }
        Volatile.Write(ref _lastCalculationMilliseconds, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
        return true;
    }
}
