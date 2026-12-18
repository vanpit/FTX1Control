using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed class FpgaLcdLog
{
    private const long DefaultMaxBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan DefaultSummaryInterval = TimeSpan.FromSeconds(30);
    internal static readonly FpgaLcdLog Shared = new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control", "Logs", "FPGA_LCD.log"));

    private readonly record struct Entry(DateTimeOffset Time, string Level, string Operation, string Message, string Key, bool Coalesce);
    private sealed class Repetition(Entry entry, long timestamp)
    {
        internal Entry Entry = entry;
        internal long Timestamp = timestamp;
        internal int Count;
    }

    private readonly string _path;
    private readonly long _maxBytes;
    private readonly TimeSpan _summaryInterval;
    private readonly Channel<Entry> _queue = Channel.CreateBounded<Entry>(new BoundedChannelOptions(1024)
    {
        SingleReader = true,
        FullMode = BoundedChannelFullMode.Wait
    });
    private readonly Task _writer;
    private long _dropped;

    internal FpgaLcdLog(string path, long maxBytes = DefaultMaxBytes, TimeSpan? summaryInterval = null)
    {
        _path = path;
        _maxBytes = maxBytes;
        _summaryInterval = summaryInterval ?? DefaultSummaryInterval;
        _writer = Task.Run(WriteLoopAsync);
    }

    internal void Record(string level, string operation, string message, string? key = null, bool coalesce = true)
    {
        try
        {
            if (!_queue.Writer.TryWrite(new Entry(DateTimeOffset.Now, level, operation, message,
                    key ?? level + "|" + operation + "|" + message, coalesce)))
                Interlocked.Increment(ref _dropped);
        }
        catch (Exception exception)
        {
            Trace.TraceError("FPGA LCD log enqueue failed: {0}", exception);
        }
    }

    internal async Task CompleteAsync()
    {
        _queue.Writer.TryComplete();
        await _writer.ConfigureAwait(false);
    }

    private async Task WriteLoopAsync()
    {
        var repetitions = new Dictionary<string, Repetition>();
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        var tick = timer.WaitForNextTickAsync().AsTask();
        var available = _queue.Reader.WaitToReadAsync().AsTask();
        var storageFailureReported = false;
        while (true)
        {
            await Task.WhenAny(tick, available).ConfigureAwait(false);
            if (available.IsCompleted)
            {
                if (!await available.ConfigureAwait(false))
                    break;
                while (_queue.Reader.TryRead(out var entry))
                {
                    if (!entry.Coalesce)
                    {
                        WriteSafely(entry, ref storageFailureReported);
                        continue;
                    }
                    var now = Stopwatch.GetTimestamp();
                    if (repetitions.TryGetValue(entry.Key, out var previous))
                    {
                        previous.Count++;
                    }
                    else
                    {
                        repetitions.Add(entry.Key, new Repetition(entry, now));
                        WriteSafely(entry, ref storageFailureReported);
                    }
                }
                available = _queue.Reader.WaitToReadAsync().AsTask();
            }
            if (tick.IsCompleted)
            {
                await tick.ConfigureAwait(false);
                FlushSummaries(repetitions, false, ref storageFailureReported);
                var dropped = Interlocked.Exchange(ref _dropped, 0);
                if (dropped > 0)
                    WriteSafely(new Entry(DateTimeOffset.Now, "WARNING", "logger.overflow",
                        $"Pominięto {dropped} zdarzeń: kolejka logu jest pełna.", "", false), ref storageFailureReported);
                tick = timer.WaitForNextTickAsync().AsTask();
            }
        }
        FlushSummaries(repetitions, true, ref storageFailureReported);
        var remainingDropped = Interlocked.Exchange(ref _dropped, 0);
        if (remainingDropped > 0)
            WriteSafely(new Entry(DateTimeOffset.Now, "WARNING", "logger.overflow",
                $"Pominięto {remainingDropped} zdarzeń: kolejka logu jest pełna.", "", false), ref storageFailureReported);
    }

    private void FlushSummaries(Dictionary<string, Repetition> repetitions, bool final, ref bool storageFailureReported)
    {
        var now = Stopwatch.GetTimestamp();
        foreach (var pair in repetitions)
        {
            var item = pair.Value;
            if (!final && Stopwatch.GetElapsedTime(item.Timestamp, now) < _summaryInterval)
                continue;
            if (item.Count > 0)
            {
                WriteSafely(item.Entry with
                {
                    Time = DateTimeOffset.Now,
                    Message = $"{item.Entry.Message} | Powtórzenia od poprzedniego wpisu: {item.Count}"
                }, ref storageFailureReported);
                item.Count = 0;
                item.Timestamp = now;
            }
            else
                repetitions.Remove(pair.Key);
        }
    }

    private void WriteSafely(Entry entry, ref bool storageFailureReported)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            var text = $"{entry.Time:yyyy-MM-dd HH:mm:ss.fff zzz} [{entry.Level}] {entry.Operation} | "
                + entry.Message.Replace("\r", "\\r").Replace("\n", "\\n") + Environment.NewLine;
            var length = Encoding.UTF8.GetByteCount(text);
            if (File.Exists(_path) && new FileInfo(_path).Length + length > _maxBytes)
            {
                for (var index = 3; index >= 2; index--)
                {
                    var source = _path + "." + (index - 1);
                    if (File.Exists(source))
                        File.Move(source, _path + "." + index, true);
                }
                File.Move(_path, _path + ".1", true);
            }
            File.AppendAllText(_path, text, new UTF8Encoding(false));
            storageFailureReported = false;
        }
        catch (Exception exception)
        {
            if (!storageFailureReported)
                Trace.TraceError("FPGA LCD log storage failed: {0}", exception);
            storageFailureReported = true;
        }
    }
}
