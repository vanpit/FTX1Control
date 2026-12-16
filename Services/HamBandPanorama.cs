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
    private readonly Dictionary<long, SmoothedRow> _smoothedRows = [];
    private readonly HashSet<OsdWaterfallLine> _visible = new(ReferenceEqualityComparer.Instance);
    private readonly List<OsdWaterfallLine> _obsolete = [];
    private readonly HashSet<long> _visibleSmoothedIds = [];
    private readonly List<long> _obsoleteSmoothedIds = [];
    private readonly OsdWaterfallLine[] _singleRow = new OsdWaterfallLine[1];
    private readonly SdrConnectWaterfallSmoother _smoother = new();
    private byte[] _pixels = [];
    private byte[] _rowValues = [];
    private bool[] _rowCoverage = [];
    private byte[] _rowMaxima = [];
    private long[] _rowSums = [];
    private int[] _rowCounts = [];
    private PanoramaRange _range;
    private int _width;
    private int _height;
    private bool _hasSmoothedGeometry;
    private uint _generation;
    private SdrConnectWaterfallSettings? _smoothingSettings;
    private int _smoothingLinesPerSecond;
    private long _smoothingResetRevision;
    private long _lastProcessedIdentity;
    private uint[]? _palette;
    private bool _noisePreserving;

    private sealed record SmoothedRow(byte[] Values, bool[] Coverage, bool IsPending);

    internal byte[] Render(IReadOnlyList<OsdWaterfallLine> history, PanoramaRange range,
        int width, int height, uint[] palette) => Render(history, range, width, height, palette, true);

    internal byte[] Render(IReadOnlyList<OsdWaterfallLine> history, PanoramaRange range,
        int width, int height, uint[] palette, bool noisePreserving)
    {
        if (_width != width || _height != height || _range != range || !ReferenceEquals(_palette, palette)
            || _noisePreserving != noisePreserving)
        {
            _rows.Clear();
            _palette = palette;
            _noisePreserving = noisePreserving;
            _width = width;
            _height = height;
            _range = range;
            if (_pixels.Length != width * height * 4)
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
                pixels = noisePreserving
                    ? HamBandPanorama.SdrConnectWaterfallPixels(_singleRow, range, width, 1, palette)
                    : HamBandPanorama.WaterfallPixels(_singleRow, range, width, 1, palette);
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

    internal byte[] Render(IReadOnlyList<OsdWaterfallLine> history, PanoramaRange range,
        int width, int height, uint[] palette, SdrWaterfallLevels levels, int linesPerSecond)
        => Render(history, range, width, height, palette,
            levels.IsSdrConnect ? levels.SdrConnectSettings : null, levels.SmoothingResetRevision, linesPerSecond);

    internal byte[] Render(IReadOnlyList<OsdWaterfallLine> history, PanoramaRange range,
        int width, int height, uint[] palette, SdrConnectWaterfallSettings? settings,
        long resetRevision, int linesPerSecond)
    {
        if (settings is null)
            return Render(history, range, width, height, palette);

        if (settings.FrequencySmoothingPercent == 0 && settings.TemporalSmoothingPercent == 0)
        {
            if (_smoothingSettings is { } previousSettings
                && (previousSettings.FrequencySmoothingPercent != 0
                    || previousSettings.TemporalSmoothingPercent != 0))
                _rows.Clear();
            _smoothedRows.Clear();
            _smoother.Reset();
            _lastProcessedIdentity = 0;
            _hasSmoothedGeometry = false;
            _smoothingSettings = settings;
            _smoothingLinesPerSecond = linesPerSecond;
            _smoothingResetRevision = resetRevision;
            return Render(history, range, width, height, palette);
        }

        var generation = history.Count == 0 ? 0 : history[^1].Generation;
        var geometryChanged = !_hasSmoothedGeometry || _width != width || _height != height || _range != range
            || (history.Count > 0 && _generation != generation);
        var settingsChanged = _smoothingSettings != settings
            || _smoothingLinesPerSecond != linesPerSecond;
        if (geometryChanged || settingsChanged)
        {
            _rows.Clear();
            _smoothedRows.Clear();
            _smoother.Reset();
            _lastProcessedIdentity = 0;
            _width = width;
            _height = height;
            _range = range;
            _generation = generation;
            _smoothingSettings = settings;
            _smoothingLinesPerSecond = linesPerSecond;
            _hasSmoothedGeometry = true;
        }
        else if (_smoothingResetRevision != resetRevision)
        {
            _smoother.Reset();
            _lastProcessedIdentity = 0;
            foreach (var line in history)
                _lastProcessedIdentity = Math.Max(_lastProcessedIdentity, line.Identity);
        }
        _smoothingResetRevision = resetRevision;

        EnsureSmoothedBuffers(width, height);
        FillBackground(_pixels);
        var count = Math.Min(history.Count, height);
        var firstVisible = history.Count - count;
        for (var index = 0; index < history.Count; index++)
        {
            var line = history[index];
            var visible = index >= firstVisible;
            var identity = line.Identity != 0 ? line.Identity : index + 1L;
            var shouldRefreshPending = line.IsPending;
            var shouldProcessNewLine = !line.IsPending && identity > _lastProcessedIdentity;
            var needsRender = visible && (!_smoothedRows.TryGetValue(identity, out var cached)
                || cached.IsPending != line.IsPending || shouldRefreshPending);

            if (shouldProcessNewLine || needsRender)
            {
                HamBandPanorama.FillSdrConnectWaterfallRow(
                    line, range, width, _rowValues, _rowCoverage, _rowMaxima, _rowSums, _rowCounts);
                var commitLine = !line.IsPending && identity > _lastProcessedIdentity;
                _smoother.ProcessLine(
                    _rowValues, _rowCoverage, range.StartHz, range.EndHz,
                    line.StreamId, line.Generation, identity, line.Timestamp,
                    linesPerSecond, settings.FrequencySmoothingPercent,
                    settings.TemporalSmoothingPercent, commitLine);
                if (commitLine)
                    _lastProcessedIdentity = identity;

                if (visible)
                {
                    var values = _smoothedRows.TryGetValue(identity, out var previousRow)
                        && previousRow.Values.Length == width ? previousRow.Values : new byte[width];
                    var coverage = previousRow is not null && previousRow.Coverage.Length == width
                        ? previousRow.Coverage : new bool[width];
                    _rowValues.CopyTo(values, 0);
                    _rowCoverage.CopyTo(coverage, 0);
                    _smoothedRows[identity] = new SmoothedRow(values, coverage, line.IsPending);
                }
            }

            if (visible && _smoothedRows.TryGetValue(identity, out var row))
                CopyColoredRow(row, palette, history.Count - 1 - index, width);
        }

        _visibleSmoothedIds.Clear();
        for (var index = firstVisible; index < history.Count; index++)
            _visibleSmoothedIds.Add(history[index].Identity != 0
                ? history[index].Identity : index + 1L);
        _obsoleteSmoothedIds.Clear();
        foreach (var identity in _smoothedRows.Keys)
            if (!_visibleSmoothedIds.Contains(identity))
                _obsoleteSmoothedIds.Add(identity);
        foreach (var identity in _obsoleteSmoothedIds)
            _smoothedRows.Remove(identity);
        if (history.Count == 0)
        {
            _smoother.Reset();
            _lastProcessedIdentity = 0;
            _hasSmoothedGeometry = false;
            _smoothedRows.Clear();
        }
        return _pixels;
    }

    private void EnsureSmoothedBuffers(int width, int height)
    {
        if (_pixels.Length != width * height * 4)
            _pixels = new byte[width * height * 4];
        if (_rowValues.Length == width)
            return;
        _rowValues = new byte[width];
        _rowCoverage = new bool[width];
        _rowMaxima = new byte[width];
        _rowSums = new long[width];
        _rowCounts = new int[width];
    }

    private static void FillBackground(byte[] pixels)
    {
        for (var index = 0; index < pixels.Length; index += 4)
        {
            pixels[index] = 58;
            pixels[index + 1] = 37;
            pixels[index + 2] = 16;
            pixels[index + 3] = 255;
        }
    }

    private void CopyColoredRow(SmoothedRow row, uint[] palette, int targetRow, int width)
    {
        for (var x = 0; x < width; x++)
        {
            if (!row.Coverage[x] || palette.Length == 0)
                continue;
            var color = palette[row.Values[x]];
            var offset = (targetRow * width + x) * 4;
            _pixels[offset] = (byte)color;
            _pixels[offset + 1] = (byte)(color >> 8);
            _pixels[offset + 2] = (byte)(color >> 16);
            _pixels[offset + 3] = 255;
        }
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

    internal static void FillSdrConnectWaterfallRow(OsdWaterfallLine line, PanoramaRange range, int width,
        byte[] values, bool[] covered, byte[] maxima, long[] sums, int[] counts)
    {
        Array.Clear(values);
        Array.Clear(covered);
        Array.Clear(maxima);
        Array.Clear(sums);
        Array.Clear(counts);
        var pixelsPerHz = width / (range.EndHz - range.StartHz);
        foreach (var frame in line.Frames)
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
                    sums[x] += frame.SpectrumData[bin];
                    counts[x]++;
                }
            }
        }
        for (var x = 0; x < width; x++)
        {
            if (covered[x])
                values[x] = counts[x] > 1
                    ? SdrWaterfallLevels.NoisePreservingIntensity(sums[x], counts[x], maxima[x])
                    : maxima[x];
        }
    }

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
