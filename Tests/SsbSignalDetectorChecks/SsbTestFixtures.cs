using System;
using FTX1Control.Services;

internal static class SsbTestFixtures
{
    internal static FtxSpectrumFrame Frame(int tick, params Signal[] signals) =>
        MakeFrame(tick, 14_200_000, 48_000, 512, 512, 1, signals);

    internal static FtxSpectrumFrame BroadbandInterferenceFrame(int tick)
    {
        var frame = Frame(tick);
        var data = (byte[])frame.SpectrumData.Clone();
        for (var index = 0; index < data.Length; index++)
        {
            var db = -105 + 7 * Math.Sin(index * 0.17 + tick * 0.3);
            data[index] = (byte)Math.Clamp((int)Math.Round((db + 160) * 255 / 128), 0, 255);
        }
        return frame with { SpectrumData = data };
    }

    internal static FtxSpectrumFrame MakeFrame(int tick, ulong center, uint rate, ushort fft, int bins,
        uint stream, params Signal[] signals)
    {
        var random = new Random(10000 + tick * 97);
        var data = new byte[bins];
        var spacing = (double)rate / fft;
        for (var index = 0; index < bins; index++)
        {
            var hz = center + (index - bins / 2) * spacing;
            var db = -120 + (random.NextDouble() + random.NextDouble() - 1) * 3;
            var power = 1d;
            foreach (var signal in signals)
            {
                var offset = (hz - signal.Carrier) * (signal.Mode == SsbMode.Usb ? 1 : -1);
                if (signal.Cw)
                {
                    if (Math.Abs(offset - 800) < 70)
                        power += Math.Pow(10, 28.0 / 10) - 1;
                }
                else if (offset >= 300 && offset <= 300 + signal.BandwidthHz)
                {
                    var envelope = 1 - 0.25 * (offset - 300) / Math.Max(1, signal.BandwidthHz);
                    var ripple = 1.5 * Math.Sin(offset / 260 + tick * 0.7);
                    var irregular = signal.Irregular ? 7 * Math.Sin(offset / 140) + 4 * Math.Sin(offset / 53) : 0;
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
            data[index] = (byte)Math.Clamp((int)Math.Round((db + 160) * 255 / 128), 0, 255);
        }
        return new FtxSpectrumFrame(1, 1, (uint)tick, stream, 0, center, rate, fft, data, true);
    }
}
