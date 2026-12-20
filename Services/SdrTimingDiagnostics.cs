using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;

namespace FTX1Control.Services;

internal sealed class SdrFrameTiming
{
    internal required byte[] Datagram { get; init; }
    internal long Received { get; init; }
    internal long ReceivedUtcUs { get; init; }
    internal long Parsed { get; init; }
    internal long Stored { get; set; }
}

internal sealed record SdrOsdDiagnosticContext(
    string Header, int? Vfo, int? ConfirmedHz, int? RequestedHz);

internal sealed record SdrRasterDiagnostic(
    FtxSpectrumFrame Frame, SdrOsdDiagnosticContext? Osd, double PassedCenterHz,
    double CenterHz, double WidthHz, int PixelWidth, int PixelHeight, int HistoryCount,
    int HistoryStart, long Snapshot, long Updated, long Started, long Finished, long Copied,
    double DispatcherDelayMs, double RenderIntervalMs);

internal sealed record SdrDrawDiagnostic(
    SdrRasterDiagnostic Raster, long Drawn, double Left, double Top, double Width, double Height, double MarkerX);

internal static class SdrTimingDiagnostics
{
    private static readonly string? DirectoryPath = Environment.GetEnvironmentVariable("FTX1_SDR_DIAGNOSTICS");
    private static readonly object Gate = new();
    private static uint? _receivedSequence;
    private static uint? _historySequence;
    private static long _receivedTimestamp;
    private static int _pendingRfUpdates;
    private static SdrRasterDiagnostic? _rasterized;
    private static SdrDrawDiagnostic? _drawn;
    private static SdrDrawDiagnostic? _firstDraw;
    private static bool _snapshotWritten;
    private static int _flushing;
    private static readonly Dictionary<string, string> RendererMeasurements = [];
    private static readonly Dictionary<string, double> UiMeasurements = [];
    private static long _mouseHookMaxTicks;
    private static double _mouseUiDelayMs;
    private static long _lastOsdFlush;

    internal static void RendererPresented(string name, long started, long finished, long copied,
        long uiStarted, long uiFinished, long allocatedBytes)
    {
        if (!Enabled)
            return;
        var measurement = $"{name}: RasterMs={Elapsed(started, finished):F3} "
            + $"BitmapCopyMs={Elapsed(finished, copied):F3} "
            + $"PresentationDelayMs={Elapsed(copied, uiStarted):F3} "
            + $"UiPresentMs={Elapsed(uiStarted, uiFinished):F3} AllocatedBytes={allocatedBytes}";
        lock (Gate)
            RendererMeasurements[name] = measurement;
    }

    internal readonly struct UiRenderScope(string name) : IDisposable
    {
        private readonly long _started = Enabled ? Stopwatch.GetTimestamp() : 0;
        public void Dispose()
        {
            if (_started == 0)
                return;
            var elapsed = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
            lock (Gate)
                UiMeasurements[name] = elapsed;
        }
    }

    internal static void MouseHookCompleted(long started)
    {
        var elapsed = Stopwatch.GetTimestamp() - started;
        long previous;
        do
        {
            previous = Interlocked.Read(ref _mouseHookMaxTicks);
            if (previous >= elapsed)
                return;
        } while (Interlocked.CompareExchange(ref _mouseHookMaxTicks, elapsed, previous) != previous);
    }

    internal static void MouseUiDispatched(double delayMs)
    {
        if (Enabled)
            lock (Gate)
                _mouseUiDelayMs = delayMs;
    }
    private static readonly Timer? FlushTimer = Enabled ? new Timer(Flush, null, 1000, 1000) : null;

    internal static bool Enabled => !string.IsNullOrWhiteSpace(DirectoryPath);

    internal static void Received(FtxSpectrumFrame frame)
    {
        lock (Gate)
        {
            _receivedSequence = frame.SequenceNumber;
            _receivedTimestamp = frame.DiagnosticTiming!.Received;
        }
    }

    internal static void Stored(FtxSpectrumFrame frame)
    {
        frame.DiagnosticTiming!.Stored = Stopwatch.GetTimestamp();
        lock (Gate) _historySequence = frame.SequenceNumber;
    }

    internal static void PendingRfUpdates(int count)
    {
        lock (Gate) _pendingRfUpdates = count;
    }

    internal static void Rasterized(SdrRasterDiagnostic raster)
    {
        lock (Gate) _rasterized = raster;
    }

    internal static void Draw(SdrRasterDiagnostic raster, double left, double top,
        double width, double height, double markerX)
    {
        var drawn = new SdrDrawDiagnostic(raster, Stopwatch.GetTimestamp(), left, top, width, height, markerX);
        lock (Gate)
        {
            _drawn = drawn;
            _firstDraw ??= drawn;
        }
    }

    private static void Flush(object? state)
    {
        if (Interlocked.Exchange(ref _flushing, 1) != 0)
            return;
        try
        {
            uint? receivedSequence;
            uint? historySequence;
            long receivedTimestamp;
            int pending;
            SdrRasterDiagnostic? rasterized;
            SdrDrawDiagnostic? drawn;
            SdrDrawDiagnostic? firstDraw;
            string rendering;
            lock (Gate)
            {
                receivedSequence = _receivedSequence;
                historySequence = _historySequence;
                receivedTimestamp = _receivedTimestamp;
                pending = _pendingRfUpdates;
                rasterized = _rasterized;
                drawn = _drawn;
                firstDraw = _firstDraw;
                rendering = string.Join(" | ", RendererMeasurements.Values);
                foreach (var (name, milliseconds) in UiMeasurements)
                    rendering += $" {name}.UiDrawMs={milliseconds:F3}";
                rendering += $" MouseUiDelayMs={_mouseUiDelayMs:F3}";
            }
            rendering += $" MouseHookMaxMs={Interlocked.Exchange(ref _mouseHookMaxTicks, 0) * 1000d / Stopwatch.Frequency:F3}";

            Directory.CreateDirectory(DirectoryPath!);
            if (!_snapshotWritten && firstDraw is not null)
            {
                WriteSnapshot(firstDraw);
                _snapshotWritten = true;
            }
            var now = Stopwatch.GetTimestamp();
            var osdSeconds = _lastOsdFlush == 0 ? 1 : Stopwatch.GetElapsedTime(_lastOsdFlush, now).TotalSeconds;
            _lastOsdFlush = now;
            rendering += OsdPerformanceDiagnostics.TakeSummary(Math.Max(osdSeconds, 0.001));
            var raster = drawn?.Raster;
            var timing = raster?.Frame.DiagnosticTiming;
            var line =
                $"LatestReceivedSequence={receivedSequence} LatestHistorySequence={historySequence} "
                + $"LatestRasterizedSequence={rasterized?.Frame.SequenceNumber} LatestDisplayedSequence={raster?.Frame.SequenceNumber} "
                + $"LatestReceivedFrameAgeMs={Elapsed(receivedTimestamp, now):F2} "
                + $"LatestDisplayedFrameAgeMs={Elapsed(timing?.Received ?? 0, now):F2} "
                + $"PendingRfUpdates={pending}";
            if (raster is not null && timing is not null && drawn is not null)
            {
                line +=
                    $" DisplayedStreamId={raster.Frame.StreamId} DisplayedTimestampUs={raster.Frame.TimestampUs} "
                    + $"PluginTimestampToReceiveWallMs={(timing.ReceivedUtcUs - (double)raster.Frame.TimestampUs) / 1000:F2} "
                    + $"ReceiveToParseMs={Elapsed(timing.Received, timing.Parsed):F2} "
                    + $"ParseToHistoryMs={Elapsed(timing.Parsed, timing.Stored):F2} "
                    + $"HistoryToSnapshotMs={Elapsed(timing.Stored, raster.Snapshot):F2} "
                    + $"SnapshotToControlMs={Elapsed(raster.Snapshot, raster.Updated):F2} "
                    + $"ControlToRasterMs={Elapsed(raster.Updated, raster.Started):F2} "
                    + $"DispatcherDelayMs={raster.DispatcherDelayMs:F2} "
                    + $"RasterizationTimeMs={Elapsed(raster.Started, raster.Finished):F2} "
                    + $"BitmapCopyTimeMs={Elapsed(raster.Finished, raster.Copied):F2} "
                    + $"CopyToDrawImageMs={Elapsed(raster.Copied, drawn.Drawn):F2} "
                    + $"RenderIntervalMs={raster.RenderIntervalMs:F2}";
            }
            File.AppendAllText(Path.Combine(DirectoryPath!, "timing.log"),
                DateTimeOffset.UtcNow.ToString("O") + " " + line + " " + rendering + Environment.NewLine);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException)
        {
            Trace.TraceError($"SDR diagnostics failed: {exception}");
        }
        finally
        {
            Volatile.Write(ref _flushing, 0);
        }
    }

    private static void WriteSnapshot(SdrDrawDiagnostic draw)
    {
        var raster = draw.Raster;
        var frame = raster.Frame;
        var timing = frame.DiagnosticTiming!;
        var minHz = raster.CenterHz - raster.WidthHz / 2;
        var maxHz = raster.CenterHz + raster.WidthHz / 2;
        var binWidth = frame.BinSpacingHz;
        var packetMin = frame.FirstBinCenterHz;
        var peak = -1;
        for (var i = 0; i < frame.SpectrumData.Length; i++)
        {
            var frequency = packetMin + i * binWidth;
            if (frequency >= minHz && frequency < maxHz
                && (peak < 0 || frame.SpectrumData[i] > frame.SpectrumData[peak]))
                peak = i;
        }
        double? peakHz = peak < 0 ? null : packetMin + peak * binWidth;
        var snapshot = new
        {
            raster.Osd, raster.PassedCenterHz, RasterCenterHz = raster.CenterHz,
            ViewportMinHz = minHz, ViewportMaxHz = maxHz,
            frame.SequenceNumber, frame.StreamId, frame.TimestampUs,
            frame.CenterFrequencyHz, frame.SampleRateHz, frame.FftSize,
            BinCount = frame.SpectrumData.Length, PeakBin = peak,
            PeakFrequencyHz = peakHz,
            PeakBitmapX = peakHz is double peakFrequency ? (peakFrequency - minHz) / raster.WidthHz * raster.PixelWidth : (double?)null,
            raster.PixelWidth, raster.PixelHeight, raster.HistoryCount, raster.HistoryStart,
            PlotLeftDip = draw.Left, PlotTopDip = draw.Top, PlotWidthDip = draw.Width, PlotHeightDip = draw.Height,
            MarkerXDip = draw.MarkerX, StopwatchFrequency = Stopwatch.Frequency,
            timing.ReceivedUtcUs, timing.Received, timing.Parsed, timing.Stored, raster.Snapshot,
            raster.Updated, raster.Started, raster.Finished, raster.Copied, DrawImageTimestamp = draw.Drawn,
            Note = "DrawImage is not physical screen presentation; TimestampUs is plugin wall-clock FFT-window estimate."
        };
        File.WriteAllBytes(Path.Combine(DirectoryPath!, "frame.ftxs"), timing.Datagram);
        File.WriteAllBytes(Path.Combine(DirectoryPath!, "history-spectrum.bin"), frame.SpectrumData);
        File.WriteAllText(Path.Combine(DirectoryPath!, "snapshot.json"),
            JsonSerializer.Serialize(snapshot, new JsonSerializerOptions { WriteIndented = true }));
    }

    private static double Elapsed(long start, long end) =>
        start == 0 || end == 0 ? double.NaN : Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
}
