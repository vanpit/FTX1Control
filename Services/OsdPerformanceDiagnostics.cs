using System;
using System.Diagnostics;
using System.Text;

namespace FTX1Control.Services;

internal enum OsdStream { Panorama, PanoramaMarkers, Rf, Audio }
internal enum OsdDuration
{
    Raster, Geometry, BitmapLock, BitmapCopy, Render, Dispatcher, PresentationDelay, UiPublish, PresentationInterval
}
internal enum OsdEvent { Invalidate, Render, RasterRequested, RasterCompleted, Published, Skipped, Merged }

internal static class OsdPerformanceDiagnostics
{
    private const int Capacity = 512;
    private static readonly StreamStatistics[]? Streams =
        SdrTimingDiagnostics.Enabled ? [new(), new(), new(), new()] : null;

    internal static void Count(OsdStream stream, OsdEvent kind)
    {
        if (Streams is { } streams)
            streams[(int)stream].Count(kind);
    }

    internal static void Duration(OsdStream stream, OsdDuration kind, long start, long end)
    {
        if (Streams is { } streams && start != 0)
            streams[(int)stream].Duration(kind, Stopwatch.GetElapsedTime(start, end).TotalMilliseconds);
    }

    internal static void Published(OsdStream stream)
    {
        if (Streams is { } streams)
            streams[(int)stream].Published();
    }

    internal readonly struct RenderScope(OsdStream stream) : IDisposable
    {
        private readonly long _start = SdrTimingDiagnostics.Enabled ? Stopwatch.GetTimestamp() : 0;

        public void Dispose()
        {
            if (_start == 0)
                return;
            Count(stream, OsdEvent.Render);
            Duration(stream, OsdDuration.Render, _start, Stopwatch.GetTimestamp());
        }
    }

    internal static string TakeSummary(double seconds)
    {
        var result = new StringBuilder(" OSD[");
        var streams = Streams ?? throw new InvalidOperationException("OSD diagnostics are disabled.");
        for (var i = 0; i < streams.Length; i++)
        {
            if (i != 0)
                result.Append(" | ");
            streams[i].AppendAndReset(result, (OsdStream)i, seconds);
        }
        return result.Append(']').ToString();
    }

    private sealed class StreamStatistics
    {
        private readonly object _gate = new();
        private readonly long[] _events = new long[7];
        private readonly double[][] _samples = CreateSamples();
        private readonly long[] _sampleCounts = new long[9];
        private readonly double[] _sums = new double[9];
        private readonly double[] _maxima = new double[9];
        private long _lastPresentation;

        private static double[][] CreateSamples()
        {
            var result = new double[9][];
            for (var i = 0; i < result.Length; i++)
                result[i] = new double[Capacity];
            return result;
        }

        internal void Count(OsdEvent kind)
        {
            lock (_gate)
                _events[(int)kind]++;
        }

        internal void Duration(OsdDuration kind, double milliseconds)
        {
            lock (_gate)
                AddSample(kind, milliseconds);
        }

        internal void Published()
        {
            var now = Stopwatch.GetTimestamp();
            lock (_gate)
            {
                _events[(int)OsdEvent.Published]++;
                if (_lastPresentation != 0)
                    AddSample(OsdDuration.PresentationInterval,
                        Stopwatch.GetElapsedTime(_lastPresentation, now).TotalMilliseconds);
                _lastPresentation = now;
            }
        }

        private void AddSample(OsdDuration kind, double milliseconds)
        {
            var index = (int)kind;
            _samples[index][(int)(_sampleCounts[index] % Capacity)] = milliseconds;
            _sampleCounts[index]++;
            _sums[index] += milliseconds;
            _maxima[index] = Math.Max(_maxima[index], milliseconds);
        }

        internal void AppendAndReset(StringBuilder result, OsdStream stream, double seconds)
        {
            lock (_gate)
            {
                result.Append(stream);
                for (var i = 0; i < _events.Length; i++)
                {
                    result.Append(' ').Append((OsdEvent)i).Append("/s=")
                        .Append((_events[i] / seconds).ToString("F1"));
                    _events[i] = 0;
                }
                for (var i = 0; i < _samples.Length; i++)
                {
                    var count = _sampleCounts[i];
                    if (count == 0)
                        continue;
                    var length = (int)Math.Min(count, Capacity);
                    var sorted = new double[length];
                    Array.Copy(_samples[i], sorted, length);
                    Array.Sort(sorted);
                    result.Append(' ').Append((OsdDuration)i).Append("Ms(avg/p95/p99/max)=")
                        .Append((_sums[i] / count).ToString("F3")).Append('/')
                        .Append(sorted[(int)Math.Ceiling(length * 0.95) - 1].ToString("F3")).Append('/')
                        .Append(sorted[(int)Math.Ceiling(length * 0.99) - 1].ToString("F3")).Append('/')
                        .Append(_maxima[i].ToString("F3"));
                    _sampleCounts[i] = 0;
                    _sums[i] = _maxima[i] = 0;
                }
            }
        }
    }
}
