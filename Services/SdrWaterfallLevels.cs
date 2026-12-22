using System;
using System.Diagnostics;

namespace FTX1Control.Services;

internal sealed record SdrConnectWaterfallSettings(
    bool Automatic = true, int DynamicRangeDb = 60, double Gamma = 1,
    int PanoramaLinesPerSecond = 20, int TuningLinesPerSecond = 40)
{
    public int FrequencySmoothingPercent { get; init; } = 15;
    public int TemporalSmoothingPercent { get; init; } = 20;
}

internal sealed class SdrWaterfallLevels
{
    internal readonly record struct PaletteSnapshot(long Revision, uint[] Colors);
    internal sealed record RenderSnapshot(uint[] Palette, byte[] Intensities,
        SdrConnectWaterfallSettings? Settings, long ResetRevision);
    private RenderSnapshot? _renderSnapshot;
    private long _renderSnapshotRevision = -1;

    internal RenderSnapshot CaptureRenderSnapshot()
    {
        lock (_gate)
        {
            if (_renderSnapshot is { } cached && _renderSnapshotRevision == _revision
                && cached.Settings == (_sdrConnect ? _connectSettings : null)
                && cached.ResetRevision == _smoothingResetRevision)
                return cached;
            var intensities = _intensities;
            if (!_sdrConnect)
            {
                intensities = new byte[256];
                for (var i = 0; i < intensities.Length; i++)
                {
                    var normalized = Math.Clamp(
                        (ToDb((byte)i) - MinimumDbCore) / (MaximumDbCore - MinimumDbCore), 0d, 1d);
                    intensities[i] = (byte)Math.Round(normalized * 255, MidpointRounding.AwayFromZero);
                }
            }
            _renderSnapshotRevision = _revision;
            return _renderSnapshot = new RenderSnapshot(_sdrConnect ? _palette : _colors, intensities,
                _sdrConnect ? _connectSettings : null, _smoothingResetRevision);
        }
    }

    private readonly object _gate = new();
    private readonly int[] _histogram = new int[256];
    private readonly uint[] _palette = CreatePalette();
    private uint[] _colors = new uint[256];
    private long _revision;
    private double? _noiseDb;
    private readonly bool _sdrConnect;
    private SdrConnectWaterfallSettings _connectSettings = new();
    private double _connectBrightnessDb;
    private long _smoothingResetRevision;
    private long _lastObservation;
    private (string? Band, uint Rate, ushort Fft, int Bins)? _geometry;
    private byte[] _intensities = new byte[256];
    internal bool IsSdrConnect => _sdrConnect;
    internal SdrConnectWaterfallSettings SdrConnectSettings
    {
        get { lock (_gate) return _connectSettings; }
    }
    internal long SmoothingResetRevision
    {
        get { lock (_gate) return _smoothingResetRevision; }
    }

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

    public SdrWaterfallLevels() : this(false) { }

    public SdrWaterfallLevels(bool sdrConnect)
    {
        _sdrConnect = sdrConnect;
        RebuildColors();
    }

    internal void ConfigureSdrConnect(SdrConnectWaterfallSettings settings, double brightnessDb = 0)
    {
        if (!_sdrConnect) throw new InvalidOperationException("Not an SDRconnect level estimator.");
        if (!IsValid(settings) || !double.IsFinite(brightnessDb) || brightnessDb is < -40 or > 40)
            throw new ArgumentOutOfRangeException(nameof(settings));
        lock (_gate)
        {
            if (_connectSettings == settings && _connectBrightnessDb == brightnessDb) return;
            var oldGamma = _connectSettings.Gamma;
            _connectSettings = settings;
            _connectBrightnessDb = brightnessDb;
            DynamicRangeDbCore = settings.DynamicRangeDb;
            ApplySdrConnectLevels(oldGamma != settings.Gamma);
        }
    }

    internal static bool IsValid(SdrConnectWaterfallSettings settings) =>
        settings.DynamicRangeDb is >= 10 and <= 100
        && double.IsFinite(settings.Gamma) && settings.Gamma is >= 0.2 and <= 3
        && settings.PanoramaLinesPerSecond is >= 1 and <= 60
        && settings.TuningLinesPerSecond is >= 1 and <= 60
        && settings.FrequencySmoothingPercent is >= 0 and <= 30
        && settings.TemporalSmoothingPercent is >= 0 and <= 80;

    internal void ResetVisualSmoothing()
    {
        lock (_gate)
            _smoothingResetRevision++;
    }

    internal byte[] GetIntensitySnapshot()
    {
        lock (_gate) return _intensities;
    }

    internal static byte NoisePreservingIntensity(long sum, int count, byte maximum)
    {
        var mean = (int)Math.Round(sum / (double)count);
        return maximum >= mean + 50 ? maximum : (byte)mean;
    }

    internal uint[] GetWaterfallPalette() => _sdrConnect ? _palette : GetPaletteSnapshot().Colors;

    public uint ColorFor(byte value)
    {
        lock (_gate)
            return _colors[value];
    }

    internal byte NormalizeIntensity(byte value)
    {
        lock (_gate)
        {
            if (_sdrConnect)
                return _intensities[value];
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

    public void Observe(FtxSpectrumFrame frame) => Observe(frame, Stopwatch.GetTimestamp(), 2000);

    internal void Observe(FtxSpectrumFrame frame, long timestamp, int timeoutMilliseconds = 2000)
    {
        if (frame.SpectrumData.Length == 0)
            return;

        lock (_gate)
        {
            Array.Clear(_histogram);
            foreach (var value in frame.SpectrumData)
                _histogram[value]++;

            if (_sdrConnect)
            {
                var band = SdrConnectBandPlan.Find((long)frame.CenterFrequencyHz)?.Name;
                var geometry = (band, frame.SampleRateHz, frame.FftSize, frame.SpectrumData.Length);
                if (_geometry != geometry)
                {
                    _geometry = geometry;
                    _noiseDb = null;
                    _lastObservation = 0;
                }
                if (!_connectSettings.Automatic)
                    return;
                var measured = ToDb(Percentile((frame.SpectrumData.Length - 1) / 5));
                var elapsed = _lastObservation == 0 ? 0
                    : Math.Max(0, (timestamp - _lastObservation) / (double)Stopwatch.Frequency);
                if (elapsed * 1000 > timeoutMilliseconds)
                    elapsed = 0;
                _noiseDb = _noiseDb is null ? measured
                    : _noiseDb.Value + (1 - Math.Exp(-elapsed / 7)) * (measured - _noiseDb.Value);
                _lastObservation = timestamp;
                ApplySdrConnectLevels();
                return;
            }

            var measuredNoise = ToDb(Percentile((frame.SpectrumData.Length - 1) / 4));
            _noiseDb = _noiseDb is null
                ? measuredNoise
                : _noiseDb.Value + 0.02 * (measuredNoise - _noiseDb.Value);
            if (AutoLevels)
                ApplyAutoLevels();
        }
    }

    internal void PauseSdrConnect()
    {
        lock (_gate)
            _lastObservation = 0;
    }

    private void ApplySdrConnectLevels(bool forcePalette = false)
    {
        var noise = _connectSettings.Automatic ? _noiseDb ?? -120 : -120;
        var minimum = Math.Round((noise - 6 - _connectBrightnessDb) * 2,
            MidpointRounding.AwayFromZero) / 2;
        if (minimum != MinimumDbCore || minimum + _connectSettings.DynamicRangeDb != MaximumDbCore)
            SetLimits(minimum, minimum + _connectSettings.DynamicRangeDb);
        else if (forcePalette)
            RebuildColors();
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
        var intensities = new byte[_colors.Length];
        for (var i = 0; i < _colors.Length; i++)
        {
            var normalized = Math.Clamp((ToDb(i) - MinimumDbCore) / (MaximumDbCore - MinimumDbCore), 0, 1);
            if (_sdrConnect)
                normalized = Math.Pow(normalized, 1d / _connectSettings.Gamma);
            var index = (byte)Math.Round(normalized * 255);
            intensities[i] = index;
            colors[i] = _palette[index];
        }
        _colors = colors;
        _intensities = intensities;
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
