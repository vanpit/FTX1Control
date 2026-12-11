using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed record SsbRecordingRadioState(
    string? Mode, long? FrequencyHz, bool DetectionEnabled, int Sensitivity,
    SsbDetectorOptions Options, bool DiagnosticsEnabled, int DataTimeoutMilliseconds);

internal sealed record SsbRecordingFrame(
    DateTime ReceivedUtc, ulong SourceTimestampUs, ushort ProtocolVersion, uint SequenceNumber, uint StreamId,
    ushort Flags, bool FrequencyTrusted, bool IsTransmitting, ulong CenterFrequencyHz,
    uint SampleRateHz, ushort FftSize, double BinSpacingHz, double FirstBinFrequencyHz,
    byte[] SpectrumData, SsbRecordingRadioState Radio);

internal sealed record SsbRecording(
    int FormatVersion, string FrequencyMapping, string LevelMapping,
    DateTime StartedUtc, DateTime EndedUtc, IReadOnlyList<SsbRecordingFrame> Frames);

internal sealed class SsbSpectrumRecorder : IDisposable
{
    private const int MaxFrames = 2048;
    private const long MaxBytes = 32 * 1024 * 1024;
    private readonly object _gate = new();
    private readonly TimeSpan _duration;
    private List<SsbRecordingFrame>? _frames;
    private Timer? _timer;
    private string? _path;
    private DateTime _startedUtc;
    private long _startedTimestamp;
    private long _bytes;
    private bool _busy;
    private bool _disposed;
    private SsbRecordingRadioState _radio = new(null, null, false, 50, new(), false, 2000);

    internal event Action<string>? StatusChanged;

    internal SsbSpectrumRecorder() : this(TimeSpan.FromSeconds(15)) { }

    internal SsbSpectrumRecorder(TimeSpan duration) => _duration = duration;

    internal void UpdateRadio(SsbRecordingRadioState radio)
    {
        lock (_gate) _radio = radio;
    }

    internal bool Start(string path)
    {
        lock (_gate)
        {
            if (_disposed || _busy)
                return false;
            _busy = true;
            _path = path;
            _frames = [];
            _bytes = 0;
            _startedUtc = DateTime.UtcNow;
            _startedTimestamp = Stopwatch.GetTimestamp();
            _timer = new Timer(Finish, null, _duration, Timeout.InfiniteTimeSpan);
            return true;
        }
    }

    internal void Observe(FtxSpectrumFrame frame, bool transmitting)
    {
        var overflow = false;
        var timedOut = false;
        lock (_gate)
        {
            if (_frames is null)
                return;
            if (Stopwatch.GetElapsedTime(_startedTimestamp) >= _duration)
                timedOut = true;
            else if (_frames.Count >= MaxFrames || _bytes + frame.SpectrumData.Length > MaxBytes)
                overflow = true;
            else
            {
                var spacing = frame.BinSpacingHz;
                _frames.Add(new SsbRecordingFrame(DateTime.UtcNow, frame.TimestampUs,
                    frame.ProtocolVersion, frame.SequenceNumber, frame.StreamId, frame.Flags, frame.FrequencyTrusted,
                    transmitting, frame.CenterFrequencyHz, frame.SampleRateHz, frame.FftSize,
                    spacing, frame.FirstBinCenterHz,
                    frame.SpectrumData, _radio));
                _bytes += frame.SpectrumData.Length;
            }
        }
        if (timedOut)
            Finish(null);
        else if (overflow)
            Abort("Przekroczono limit pamięci zapisu widma.");
    }

    private void Finish(object? state)
    {
        List<SsbRecordingFrame>? frames;
        string? path;
        DateTime started;
        lock (_gate)
        {
            if (_disposed || _frames is null)
                return;
            frames = _frames;
            _frames = null;
            path = _path;
            started = _startedUtc;
            _timer?.Dispose();
            _timer = null;
        }
        if (frames.Count == 0)
        {
            Complete("Nie zapisano widma: brak ramek SDR.");
            return;
        }
        var recording = new SsbRecording(1,
            "frequencyHz(i) = centerFrequencyHz + (i - floor(binCount / 2)) * sampleRateHz / fftSize",
            "dBFS = -160 + value * 128 / 255; power = 10^(dBFS / 10)",
            started, started + _duration, frames);
        _ = Task.Run(async () =>
        {
            var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write,
                    FileShare.None, 65536, useAsync: true))
                    await JsonSerializer.SerializeAsync(stream, recording).ConfigureAwait(false);
                File.Move(temporary, path!, overwrite: true);
                Complete($"Zapisano ramki widma: {frames.Count}");
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or ArgumentException or NotSupportedException or System.Security.SecurityException)
            {
                Trace.TraceError($"SSB spectrum recording failed: {exception}");
                Complete($"Nie można zapisać widma: {exception.Message}");
            }
            finally
            {
                try
                {
                    if (File.Exists(temporary))
                        File.Delete(temporary);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
                {
                    Trace.TraceWarning($"Unable to remove temporary SSB recording: {exception.Message}");
                }
            }
        });
    }

    private void Abort(string message)
    {
        lock (_gate)
        {
            if (_frames is null)
                return;
            _frames = null;
            _timer?.Dispose();
            _timer = null;
        }
        Trace.TraceWarning(message);
        Complete(message);
    }

    private void Complete(string message)
    {
        lock (_gate) _busy = false;
        StatusChanged?.Invoke(message);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _frames = null;
            _timer?.Dispose();
            _timer = null;
        }
    }
}
