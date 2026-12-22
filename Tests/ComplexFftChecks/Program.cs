using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using FTX1Control.Services;

if (args.Length == 2 && args[0] == "--compare")
{
    var method = Assembly.LoadFrom(args[1]).GetType("FTX1Control.Services.ComplexFft", true)!
        .GetMethod("Transform", BindingFlags.Static | BindingFlags.NonPublic)!;
    var baseline = method.CreateDelegate<Action<float[]>>();
    var probe = new float[] { 0, 0, 1, 0, 0, 0, 0, 0 };
    baseline(probe);
    Require(Math.Abs(probe[3]) < 0.01, "The comparison assembly is not the original FFT.");
    Benchmark(4096, 500, baseline);
    Benchmark(32768, 100, baseline);
    return;
}

CheckImpulse();
CheckTone();
CheckWhiteNoise();
CheckSdrConnect();
CheckAudio();
Console.WriteLine("All FFT checks passed.");

static void Require(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static void CheckImpulse()
{
    foreach (var size in new[] { 4, 4096, 32768 })
    {
        var input = new float[size * 2];
        var position = size == 4 ? 1 : 7;
        input[2 * position] = 1;
        ComplexFft.Transform(input);
        double maximumError = 0;
        for (var k = 0; k < size; k++)
        {
            var angle = -2 * Math.PI * k * position / size;
            var realError = input[2 * k] - Math.Cos(angle);
            var imagError = input[2 * k + 1] - Math.Sin(angle);
            maximumError = Math.Max(maximumError, Math.Sqrt(realError * realError + imagError * imagError));
        }
        Require(maximumError < 0.003, $"Shifted impulse FFT {size}: maximum error {maximumError:G6}.");
        Console.WriteLine($"Impulse FFT {size}: max error {maximumError:G6}");
    }
}

static void CheckTone()
{
    const int size = 32768;
    const int bin = 513;
    var input = new float[size * 2];
    for (var i = 0; i < size; i++)
    {
        var angle = 2 * Math.PI * bin * i / size;
        input[2 * i] = (float)Math.Cos(angle);
        input[2 * i + 1] = (float)Math.Sin(angle);
    }
    ComplexFft.Transform(input);
    var peak = Math.Sqrt(Math.Pow(input[2 * bin], 2) + Math.Pow(input[2 * bin + 1], 2));
    double leakage = 0;
    for (var k = 0; k < size; k++)
        if (k != bin)
            leakage = Math.Max(leakage, Math.Sqrt(Math.Pow(input[2 * k], 2) + Math.Pow(input[2 * k + 1], 2)));
    Require(Math.Abs(peak / size - 1) < 0.003 && leakage / size < 0.003,
        $"Complex tone FFT: peak {peak / size:G6}, leakage {leakage / size:G6}.");
    Console.WriteLine($"Complex tone: bin {bin}, peak {peak / size:F6}, max leakage {leakage / size:G6}");
}

static void CheckWhiteNoise()
{
    const int size = 32768;
    var random = new Random(24876);
    var powers = new double[4];
    for (var frame = 0; frame < 16; frame++)
    {
        var input = new float[size * 2];
        for (var i = 0; i < size; i++)
        {
            var window = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / (size - 1));
            input[2 * i] = (float)((random.NextDouble() * 2 - 1) * window);
            input[2 * i + 1] = (float)((random.NextDouble() * 2 - 1) * window);
        }
        var original = frame == 0 ? (float[])input.Clone() : null;
        ComplexFft.Transform(input);
        if (original is not null)
        {
            double maximumError = 0;
            foreach (var bin in new[] { 0, 1, 7, 513, 8191, 16384, 32767 })
            {
                double real = 0, imaginary = 0;
                for (var i = 0; i < size; i++)
                {
                    var angle = -2 * Math.PI * bin * i / size;
                    var cos = Math.Cos(angle);
                    var sin = Math.Sin(angle);
                    real += original[2 * i] * cos - original[2 * i + 1] * sin;
                    imaginary += original[2 * i] * sin + original[2 * i + 1] * cos;
                }
                var dr = input[2 * bin] - real;
                var di = input[2 * bin + 1] - imaginary;
                maximumError = Math.Max(maximumError, Math.Sqrt(dr * dr + di * di) / Math.Sqrt(size));
            }
            Require(maximumError < 0.003, $"White-noise FFT versus DFT: error {maximumError:G6}.");
            Console.WriteLine($"White noise: max DFT error / sqrt(N) {maximumError:G6}");
        }
        for (var k = 0; k < size; k++)
            powers[k % 4] += (double)input[2 * k] * input[2 * k]
                + (double)input[2 * k + 1] * input[2 * k + 1];
    }
    var spreadDb = 10 * Math.Log10(powers.Max() / powers.Min());
    Require(spreadDb < 0.25, $"White-noise FFT modulo-4 power spread {spreadDb:F3} dB.");
    Console.WriteLine($"White noise: modulo-4 power spread {spreadDb:F3} dB");
}

static void CheckSdrConnect()
{
    const int size = 32768;
    const int bin = 513;
    const uint sampleRate = 1_000_000;
    var sampleCount = size + (int)sampleRate / 20;
    var iq = new byte[sampleCount * 4];
    var random = new Random(13579);
    for (var i = 0; i < sampleCount; i++)
    {
        var angle = 2 * Math.PI * bin * i / size;
        BinaryPrimitives.WriteInt16LittleEndian(iq.AsSpan(i * 4, 2),
            (short)(10000 * Math.Cos(angle) + random.Next(-600, 601)));
        BinaryPrimitives.WriteInt16LittleEndian(iq.AsSpan(i * 4 + 2, 2),
            (short)(10000 * Math.Sin(angle) + random.Next(-600, 601)));
    }
    var service = new SdrConnectIqSpectrum(size);
    service.SetReference(Enumerable.Repeat((byte)100, 512).ToArray());
    Require(service.AppendIq(iq, sampleRate), "SDRconnect did not accept IQ samples.");
    Require(service.TryGenerate(sampleRate, out var spectrum, out _) && spectrum is not null,
        "SDRconnect did not produce an IQ spectrum.");
    var peakBin = Array.IndexOf(spectrum!, spectrum!.Max());
    Require(peakBin == size / 2 + bin,
        $"SDRconnect IQ spectrum peak was {peakBin}, expected {size / 2 + bin}.");
    Console.WriteLine($"SDRconnect IQ: peak bin {size / 2 + bin}");
}

static void CheckAudio()
{
    const int bin = 129;
    using var service = new AudioSpectrumService();
    var input = (float[])typeof(AudioSpectrumService).GetField("_fftInput",
        BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(service)!;
    for (var i = 0; i < input.Length; i++)
        input[i] = (float)Math.Cos(2 * Math.PI * bin * i / input.Length);
    float[]? spectrum = null;
    service.SpectrumUpdated += (values, _) => spectrum = values;
    typeof(AudioSpectrumService).GetMethod("ComputeSpectrum",
        BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(service, null);
    Require(spectrum is not null && Array.IndexOf(spectrum, spectrum.Max()) == bin,
        "Audio spectrum peak was not at the expected frequency bin.");
    Console.WriteLine($"Audio: peak bin {bin}, frequency {48000d * bin / AudioSpectrumService.FFTSize:F3} Hz");
}

static void Benchmark(int size, int iterations, Action<float[]> baseline)
{
    var input = new float[size * 2];
    var random = new Random(1024);
    for (var i = 0; i < input.Length; i++)
        input[i] = (float)(random.NextDouble() * 2 - 1);
    var buffer = new float[input.Length];
    Action<float[]> current = ComplexFft.Transform;
    for (var i = 0; i < 50; i++)
    {
        Array.Copy(input, buffer, input.Length);
        baseline(buffer);
        Array.Copy(input, buffer, input.Length);
        current(buffer);
    }
    var before = new double[7];
    var after = new double[7];
    for (var round = 0; round < before.Length; round++)
    {
        Measure(round % 2 == 0 ? baseline : current, round % 2 == 0 ? before : after, round);
        Measure(round % 2 == 0 ? current : baseline, round % 2 == 0 ? after : before, round);
    }
    Array.Sort(before);
    Array.Sort(after);
    Console.WriteLine($"FFT {size}: before {before[3]:F4} ms, after {after[3]:F4} ms, "
        + $"change {(after[3] / before[3] - 1) * 100:F1}%");

    void Measure(Action<float[]> transform, double[] times, int round)
    {
        var timer = Stopwatch.StartNew();
        for (var i = 0; i < iterations; i++)
        {
            Array.Copy(input, buffer, input.Length);
            transform(buffer);
        }
        times[round] = timer.Elapsed.TotalMilliseconds / iterations;
    }
}
