using System;

namespace FTX1Control.Services;

internal sealed class HarmonicIqZoom
{
    internal const int FftSize = 1024;
    internal const int MaximumDecimation = 1024;
    private const int Warmup = 4;
    private readonly float[] _window = new float[FftSize];
    private readonly float[] _fft = new float[FftSize * 2];
    private readonly double[] _power = new double[FftSize];

    internal HarmonicIqZoom()
    {
        for (var i = 0; i < _window.Length; i++)
            _window[i] = (float)(0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (_window.Length - 1)));
    }

    internal static int Decimation(uint sampleRate, int targetSampleRate = 16000) =>
        (int)Math.Clamp(Math.Round(sampleRate / (double)targetSampleRate), 1, MaximumDecimation);

    internal static int RequiredFloats(int decimation) => 2 * decimation * (FftSize + Warmup);

    internal ReadOnlySpan<double> Transform(ReadOnlySpan<float> input, uint rate, int decimation, double offsetHz)
    {
        var angle = -2 * Math.PI * offsetHz / rate;
        var (sine, cosine) = Math.SinCos(angle);
        double re = 1, im = 0;
        var real = new CicChannel();
        var imaginary = new CicChannel();
        var position = 0;
        var gain = 1d / (131072d * Math.Pow(decimation, 4));
        for (var i = -Warmup; i < FftSize; i++)
        {
            for (var j = 0; j < decimation; j++)
            {
                var a = input[position++];
                var b = input[position++];
                real.Integrate((long)((a * re - b * im) * 131072));
                imaginary.Integrate((long)((a * im + b * re) * 131072));
                (re, im) = (re * cosine - im * sine, re * sine + im * cosine);
            }
            var x = real.Differentiate();
            var y = imaginary.Differentiate();
            if (i < 0)
                continue;
            var scale = gain * _window[i];
            _fft[2 * i] = (float)(x * scale);
            _fft[2 * i + 1] = (float)(y * scale);
        }
        ComplexFft.Transform(_fft);
        for (var i = 0; i < FftSize; i++)
        {
            var shifted = (i + FftSize / 2) % FftSize;
            var a = (double)_fft[2 * shifted];
            var b = (double)_fft[2 * shifted + 1];
            _power[i] = a * a + b * b;
        }
        return _power;
    }

    // Four-stage CIC: normalized response |sin(Dω/2)/(D·sin(ω/2))|^4.
    // Modular integer accumulation avoids catastrophic cancellation of large
    // integrator states; the bounded output is recovered by the four combs.
    private struct CicChannel
    {
        private long _a, _b, _c, _d, _previousA, _previousB, _previousC, _previousD;

        internal void Integrate(long value)
        {
            unchecked
            {
                _a += value;
                _b += _a;
                _c += _b;
                _d += _c;
            }
        }

        internal long Differentiate()
        {
            unchecked
            {
                var a = _d - _previousA;
                var b = a - _previousB;
                var c = b - _previousC;
                var d = c - _previousD;
                _previousA = _d;
                _previousB = a;
                _previousC = b;
                _previousD = c;
                return d;
            }
        }
    }
}
