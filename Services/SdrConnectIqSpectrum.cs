using System;
using System.Buffers.Binary;
using System.Diagnostics;

namespace FTX1Control.Services;

internal sealed class SdrConnectIqSpectrum
{
    internal const int DefaultFftSize = 32768;
    internal int FftSize { get; }
    private readonly float[] _samples;
    private readonly float[] _fft;
    private readonly float[] _window;
    private readonly double[] _power;
    private readonly double _windowSum;
    private int _writePosition;
    private int _sampleCount;
    private byte[]? _reference;
    private long _lastOutput;

    internal SdrConnectIqSpectrum(int fftSize = DefaultFftSize)
    {
        if (fftSize is not (8192 or 16384 or 32768))
            throw new ArgumentOutOfRangeException(nameof(fftSize));
        FftSize = fftSize;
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
        _reference = null;
        _lastOutput = 0;
    }

    internal void SetReference(byte[] spectrum) => _reference = spectrum;

    internal bool TryAppend(ReadOnlySpan<byte> iq, out byte[]? spectrum)
    {
        spectrum = null;
        if (iq.Length == 0 || iq.Length % 4 != 0)
            return false;
        for (var i = 0; i < iq.Length; i += 4)
        {
            _samples[2 * _writePosition] = BinaryPrimitives.ReadInt16LittleEndian(iq.Slice(i, 2)) / 32768f;
            _samples[2 * _writePosition + 1] = BinaryPrimitives.ReadInt16LittleEndian(iq.Slice(i + 2, 2)) / 32768f;
            _writePosition = (_writePosition + 1) % FftSize;
        }
        _sampleCount = Math.Min(FftSize, _sampleCount + iq.Length / 4);
        var now = Stopwatch.GetTimestamp();
        if (_sampleCount < FftSize || _reference is not { Length: > 0 } reference
            || reference.Length > FftSize || FftSize % reference.Length != 0
            || (_lastOutput != 0 && Stopwatch.GetElapsedTime(_lastOutput, now).TotalMilliseconds < 40))
            return false;

        for (var i = 0; i < FftSize; i++)
        {
            var position = (_writePosition + i) % FftSize;
            _fft[2 * i] = _samples[2 * position] * _window[i];
            _fft[2 * i + 1] = _samples[2 * position + 1] * _window[i];
        }
        ComplexFft.Transform(_fft);
        var normalization = _windowSum * _windowSum;
        for (var i = 0; i < FftSize; i++)
        {
            var index = (i + FftSize / 2) % FftSize;
            var real = _fft[2 * index];
            var imaginary = _fft[2 * index + 1];
            _power[i] = ((double)real * real + (double)imaginary * imaginary) / normalization;
        }

        // Anchor IQ power to the API's displayed spectrum without assuming an absolute IQ gain.
        var offsets = new double[reference.Length];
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
        _lastOutput = now;
        return true;
    }
}
