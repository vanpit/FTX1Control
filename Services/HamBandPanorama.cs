using System;
using System.Collections.Generic;

namespace FTX1Control.Services;

internal readonly record struct PanoramaRange(double StartHz, double EndHz, string Band);
internal readonly record struct PanoramaSpectrumFrame(double LowerEdgeHz, double BinSpacingHz, byte[] SpectrumData)
{
    internal double UpperEdgeHz => LowerEdgeHz + BinSpacingHz * SpectrumData.Length;
}

internal sealed class SdrConnectWaterfallRasterCache
{
    private readonly Dictionary<OsdWaterfallLine, byte[]> _rows = new(ReferenceEqualityComparer.Instance);
    private readonly HashSet<OsdWaterfallLine> _visible = new(ReferenceEqualityComparer.Instance);
    private readonly List<OsdWaterfallLine> _obsolete = [];
    private readonly OsdWaterfallLine[] _singleRow = new OsdWaterfallLine[1];
    private byte[] _pixels = [];
    private PanoramaRange _range;
    private int _width;
    private int _height;

    internal byte[] Render(IReadOnlyList<OsdWaterfallLine> history, PanoramaRange range,
        int width, int height, uint[] palette)
    {
        if (_width != width || _height != height || _range != range)
        {
            _rows.Clear();
            _width = width;
            _height = height;
            _range = range;
            _pixels = new byte[width * height * 4];
        }
        for (var i = 0; i < _pixels.Length; i += 4)
        {
            _pixels[i] = 58;
            _pixels[i + 1] = 37;
            _pixels[i + 2] = 16;
            _pixels[i + 3] = 255;
        }
        _visible.Clear();
        var count = Math.Min(history.Count, height);
        for (var row = 0; row < count; row++)
        {
            var line = history[history.Count - 1 - row];
            _visible.Add(line);
            if (!_rows.TryGetValue(line, out var pixels))
            {
                _singleRow[0] = line;
                pixels = HamBandPanorama.SdrConnectWaterfallPixels(_singleRow, range, width, 1, palette);
                _rows.Add(line, pixels);
            }
            Buffer.BlockCopy(pixels, 0, _pixels, row * width * 4, width * 4);
        }
        _obsolete.Clear();
        foreach (var line in _rows.Keys)
            if (!_visible.Contains(line))
                _obsolete.Add(line);
        foreach (var line in _obsolete)
            _rows.Remove(line);
        return _pixels;
    }
}

internal static class HamBandPanorama
{
    internal static PanoramaRange? GetRange(long frequencyHz, double dataStartHz, double dataEndHz)
    {
        if (!double.IsFinite(dataStartHz) || !double.IsFinite(dataEndHz) || dataEndHz <= dataStartHz)
            return null;
        var band = IaruRegion1BandPlan.FindAmateurBand(frequencyHz);
        if (band is not { } found)
            return new PanoramaRange(dataStartHz, dataEndHz, string.Empty);
        var start = Math.Max(found.StartHz, dataStartHz);
        var end = Math.Min(found.EndHz, dataEndHz);
        if (end <= start)
            return null;
        var name = found.StartHz switch
        {
            135_700 => "2200 m", 472_000 => "630 m", 1_810_000 => "160 m",
            3_500_000 => "80 m", 5_351_500 => "60 m", 7_000_000 => "40 m",
            10_100_000 => "30 m", 14_000_000 => "20 m", 18_068_000 => "17 m",
            21_000_000 => "15 m", 24_890_000 => "12 m", 28_000_000 => "10 m",
            50_000_000 => "6 m", 70_000_000 => "4 m", 144_000_000 => "2 m",
            430_000_000 => "70 cm", _ => throw new InvalidOperationException("Unknown amateur band.")
        };
        return new PanoramaRange(start, end, name);
    }

    internal static double? CursorPosition(PanoramaRange range, double frequencyHz) =>
        double.IsFinite(frequencyHz) && range.EndHz > range.StartHz
        && frequencyHz >= range.StartHz && frequencyHz <= range.EndHz
            ? (frequencyHz - range.StartHz) / (range.EndHz - range.StartHz)
            : null;

    internal static byte[] MaxResample(PanoramaSpectrumFrame frame, PanoramaRange range, int width)
    {
        var result = new byte[width];
        var spacing = frame.BinSpacingHz;
        for (var x = 0; x < width; x++)
        {
            var left = range.StartHz + (range.EndHz - range.StartHz) * x / width;
            var right = range.StartHz + (range.EndHz - range.StartHz) * (x + 1) / width;
            var first = Math.Clamp((int)Math.Floor((left - frame.LowerEdgeHz) / spacing), 0, frame.SpectrumData.Length);
            var last = Math.Clamp((int)Math.Ceiling((right - frame.LowerEdgeHz) / spacing), 0, frame.SpectrumData.Length);
            for (var bin = first; bin < last; bin++)
                result[x] = Math.Max(result[x], frame.SpectrumData[bin]);
        }
        return result;
    }

    internal static byte[] WaterfallPixels(IReadOnlyList<OsdWaterfallLine> history,
        PanoramaRange range, int width, int height, uint[] palette)
        => RenderWaterfall(history, range, width, height, palette, false, null);

    internal static byte[] SdrConnectWaterfallPixels(IReadOnlyList<OsdWaterfallLine> history,
        PanoramaRange range, int width, int height, uint[] palette, byte[]? buffer = null)
        => RenderWaterfall(history, range, width, height, palette, true, buffer);

    private static byte[] RenderWaterfall(IReadOnlyList<OsdWaterfallLine> history,
        PanoramaRange range, int width, int height, uint[] palette, bool noisePreserving, byte[]? buffer)
    {
        var result = buffer is not null && buffer.Length == width * height * 4
            ? buffer : new byte[width * height * 4];
        for (var i = 0; i < result.Length; i += 4)
        {
            result[i] = 58;
            result[i + 1] = 37;
            result[i + 2] = 16;
            result[i + 3] = 255;
        }
        if (palette.Length == 0)
            return result;
        var rows = Math.Min(history.Count, height);
        var maxima = new byte[width];
        var covered = new bool[width];
        var sums = noisePreserving ? new long[width] : null;
        var counts = noisePreserving ? new int[width] : null;
        var pixelsPerHz = width / (range.EndHz - range.StartHz);
        for (var row = 0; row < rows; row++)
        {
            Array.Clear(maxima);
            Array.Clear(covered);
            if (noisePreserving)
            {
                Array.Clear(sums!);
                Array.Clear(counts!);
            }
            foreach (var frame in history[history.Count - 1 - row].Frames)
            {
                var start = Math.Clamp((int)Math.Floor((frame.LowerEdgeHz - range.StartHz) * pixelsPerHz), 0, width);
                var end = Math.Clamp((int)Math.Ceiling((frame.UpperEdgeHz - range.StartHz) * pixelsPerHz), 0, width);
                for (var x = start; x < end; x++)
                {
                    var left = range.StartHz + x / pixelsPerHz;
                    var right = range.StartHz + (x + 1) / pixelsPerHz;
                    var first = Math.Clamp((int)Math.Floor((left - frame.LowerEdgeHz) / frame.BinSpacingHz),
                        0, frame.SpectrumData.Length);
                    var last = Math.Clamp((int)Math.Ceiling((right - frame.LowerEdgeHz) / frame.BinSpacingHz),
                        0, frame.SpectrumData.Length);
                    if (first >= last)
                        continue;
                    covered[x] = true;
                    for (var bin = first; bin < last; bin++)
                    {
                        maxima[x] = Math.Max(maxima[x], frame.SpectrumData[bin]);
                        if (noisePreserving)
                        {
                            sums![x] += frame.SpectrumData[bin];
                            counts![x]++;
                        }
                    }
                }
            }
            for (var x = 0; x < width; x++)
            {
                if (!covered[x]) continue;
                var value = maxima[x];
                if (noisePreserving && counts![x] > 1)
                    value = SdrWaterfallLevels.NoisePreservingIntensity(sums![x], counts[x], maxima[x]);
                var color = palette[value];
                var offset = (row * width + x) * 4;
                result[offset] = (byte)color;
                result[offset + 1] = (byte)(color >> 8);
                result[offset + 2] = (byte)(color >> 16);
                result[offset + 3] = 255;
            }
        }
        return result;
    }

}
