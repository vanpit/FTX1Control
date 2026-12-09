using System;

namespace FTX1Control.Services;

internal sealed class SdrWaterfallLevels
{
    internal readonly record struct PaletteSnapshot(long Revision, uint[] Colors);

    private readonly object _gate = new();
    private readonly int[] _histogram = new int[256];
    private readonly uint[] _palette = CreatePalette();
    private uint[] _colors = new uint[256];
    private long _revision;
    private double? _noiseDb;

    public bool AutoLevels { get; private set; } = true;
    public int DynamicRangeDb
    {
        get { lock (_gate) return DynamicRangeDbCore; }
    }
    private int DynamicRangeDbCore { get; set; } = 60;
    public double MinimumDb
    {
        get { lock (_gate) return MinimumDbCore; }
    }
    private double MinimumDbCore { get; set; } = -130;
    public double MaximumDb
    {
        get { lock (_gate) return MaximumDbCore; }
    }
    private double MaximumDbCore { get; set; } = -70;
    public double? NoiseDb
    {
        get { lock (_gate) return _noiseDb; }
    }

    public SdrWaterfallLevels() => RebuildColors();

    public uint ColorFor(byte value)
    {
        lock (_gate)
            return _colors[value];
    }

    internal byte NormalizeIntensity(byte value)
    {
        lock (_gate)
        {
            var normalized = Math.Clamp(
                (ToDb(value) - MinimumDbCore) / (MaximumDbCore - MinimumDbCore), 0d, 1d);
            return (byte)Math.Round(normalized * byte.MaxValue, MidpointRounding.AwayFromZero);
        }
    }

    public PaletteSnapshot GetPaletteSnapshot()
    {
        lock (_gate)
            return new PaletteSnapshot(_revision, _colors);
    }

    public void Observe(FtxSpectrumFrame frame)
    {
        if (frame.SpectrumData.Length == 0)
            return;

        lock (_gate)
        {
            Array.Clear(_histogram);
            foreach (var value in frame.SpectrumData)
                _histogram[value]++;

            var measuredNoise = ToDb(Percentile((frame.SpectrumData.Length - 1) / 4));
            _noiseDb = _noiseDb is null
                ? measuredNoise
                : _noiseDb.Value + 0.02 * (measuredNoise - _noiseDb.Value);
            if (AutoLevels)
                ApplyAutoLevels();
        }
    }

    public void SetDynamicRange(int rangeDb)
    {
        if (rangeDb is < 10 or > 100)
            return;
        lock (_gate)
        {
            DynamicRangeDbCore = rangeDb;
            if (AutoLevels)
            {
                if (_noiseDb.HasValue)
                    ApplyAutoLevels();
                else
                    SetLimits(MinimumDbCore, MinimumDbCore + rangeDb);
            }
        }
    }

    private int Percentile(int rank)
    {
        var cumulative = 0;
        for (var i = 0; i < _histogram.Length; i++)
        {
            cumulative += _histogram[i];
            if (cumulative > rank)
                return i;
        }
        return 255;
    }

    private void ApplyAutoLevels()
    {
        var minimum = Math.Round((_noiseDb!.Value - 10) * 2, MidpointRounding.AwayFromZero) / 2;
        SetLimits(minimum, minimum + DynamicRangeDbCore);
    }

    private void SetLimits(double minimum, double maximum)
    {
        if (MinimumDbCore == minimum && MaximumDbCore == maximum)
            return;
        MinimumDbCore = minimum;
        MaximumDbCore = maximum;
        RebuildColors();
    }

    private void RebuildColors()
    {
        var colors = new uint[_colors.Length];
        for (var i = 0; i < _colors.Length; i++)
        {
            var normalized = Math.Clamp((ToDb(i) - MinimumDbCore) / (MaximumDbCore - MinimumDbCore), 0, 1);
            colors[i] = _palette[(int)Math.Round(normalized * 255)];
        }
        _colors = colors;
        _revision++;
    }

    private static double ToDb(int value) => -160.0 + value * 128.0 / 255.0;

    private static uint[] CreatePalette()
    {
        var stops = new (double Position, byte R, byte G, byte B)[]
        {
            (0.00, 0x00, 0x00, 0x00),
            (0.18, 0x07, 0x13, 0x37),
            (0.36, 0x17, 0x4B, 0xBB),
            (0.53, 0x00, 0xC8, 0xDD),
            (0.68, 0x4D, 0xD9, 0x5B),
            (0.82, 0xFF, 0xE4, 0x31),
            (0.94, 0xFF, 0x46, 0x1C),
            (1.00, 0xFF, 0xFF, 0xFF)
        };
        var result = new uint[256];
        var segment = 0;
        for (var i = 0; i < result.Length; i++)
        {
            var position = i / 255.0;
            while (segment < stops.Length - 2 && position > stops[segment + 1].Position)
                segment++;
            var a = stops[segment];
            var b = stops[segment + 1];
            var t = (position - a.Position) / (b.Position - a.Position);
            var r = (uint)Math.Round(a.R + (b.R - a.R) * t);
            var g = (uint)Math.Round(a.G + (b.G - a.G) * t);
            var blue = (uint)Math.Round(a.B + (b.B - a.B) * t);
            result[i] = 0xff000000u | r << 16 | g << 8 | blue;
        }
        return result;
    }
}
