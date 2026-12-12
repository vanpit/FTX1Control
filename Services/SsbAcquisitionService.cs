using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal enum SsbAcquisitionStatus
{
    Ready, Unavailable, Starting, Active, Finalizing, Completed, Error
}

internal sealed record SsbAcquisitionSettings(
    bool ShowOsd = false,
    string? OutputFolder = null,
    bool StartAutomatically = false,
    int MaximumSessionMinutes = 60,
    int MaximumSessionGigabytes = 5,
    int BeforeEventSeconds = 10,
    int AfterEventSeconds = 5,
    bool CompressData = true,
    bool NewBasicDetections = true,
    bool ContextualDetections = true,
    bool TemporalDetections = true,
    bool ClassifierDisagreements = true,
    bool NearAcceptanceThreshold = true,
    bool NmsConflicts = true,
    bool StabilizationBlocks = true,
    bool Relocations = true,
    bool CandidateClusters = true,
    bool RandomSpectrumSamples = true);

internal sealed record SsbAcquisitionStats(
    SsbAcquisitionStatus Status,
    DateTime? StartedUtc,
    long RecordedBytes,
    long FftFrameCount,
    long AutomaticEventCount,
    long OperatorAnnotationCount,
    long LostFftFrames,
    long SkippedDiagnosticSnapshots,
    long WriteErrors,
    long AvailableBytes,
    string StatusDetail);

internal sealed record SsbAcquisitionAnnotation(
    string AnnotationId,
    string SessionId,
    DateTime TimeUtc,
    long MonotonicTicks,
    string Kind,
    long? FrequencyHz,
    string? Mode,
    int? Receiver,
    string? NearestDetectionId,
    bool IsUnambiguous,
    string? BaseFrameId,
    string? PostFrameId,
    string ConfigurationId,
    string AnalysisId,
    IReadOnlyList<SsbDetection> Detections,
    IReadOnlyList<SsbCandidateDiagnostics> Candidates);

internal sealed record SsbAcquisitionAnalysis(
    string AnalysisId,
    string SessionId,
    DateTime TimeUtc,
    long MonotonicTicks,
    string ConfigurationId,
    string? BaseFrameId,
    string? TemporalFrameId,
    IReadOnlyList<SsbDetection> Detections,
    IReadOnlyList<SsbCandidateDiagnostics>? Candidates,
    SsbTemporalDiagnosticsSnapshot? TemporalStatistics);

internal sealed record SsbAcquisitionFrame(
    string FrameId,
    DateTime ReceivedUtc,
    long MonotonicTicks,
    ulong SourceTimestampUs,
    uint SequenceNumber,
    uint StreamId,
    ushort ProtocolVersion,
    ushort Flags,
    bool FrequencyTrusted,
    bool IsTransmitting,
    ulong CenterFrequencyHz,
    uint SampleRateHz,
    ushort FftSize,
    int BinCount,
    double BinSpacingHz,
    double FirstBinFrequencyHz,
    byte[] SpectrumData,
    string? RadioMode,
    long? VfoFrequencyHz,
    int? Receiver);

internal sealed class SsbAcquisitionService : IDisposable
{
    private const long SafeFreeSpaceBytes = 512L * 1024 * 1024;
    private const int QueueCapacity = 4096;
    private const int DeduplicationFrequencyToleranceHz = 100;
    private static readonly TimeSpan DeduplicationInterval = TimeSpan.FromSeconds(10);
    private readonly object _gate = new();
    private readonly Channel<AcquisitionItem> _channel =
        Channel.CreateBounded<AcquisitionItem>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.DropWrite
        });
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };
    private SsbAcquisitionSettings _settings;
    private SsbAcquisitionStatus _status = SsbAcquisitionStatus.Ready;
    private string _statusDetail = "";
    private string? _sessionDirectory;
    private string? _sessionId;
    private DateTime? _startedUtc;
    private long _startedTimestamp;
    private long _recordedBytes;
    private long _fftFrameCount;
    private long _automaticEventCount;
    private long _operatorAnnotationCount;
    private long _lostFftFrames;
    private long _skippedDiagnostics;
    private long _writeErrors;
    private Task? _writerTask;
    private CancellationTokenSource? _stopSource;
    private bool _disposed;
    private long _configurationRevision;
    private long _frameSequence;
    private long _analysisSequence;
    private long _annotationSequence;
    private readonly Random _random = new();
    private DateTime _lastRandomSampleUtc = DateTime.MinValue;

    internal event Action<SsbAcquisitionStats>? StatsChanged;
    internal event Action<string>? AnnotationWritten;

    internal SsbAcquisitionService(SsbAcquisitionSettings? settings = null)
    {
        _settings = settings ?? new SsbAcquisitionSettings();
    }

    internal SsbAcquisitionSettings Settings
    {
        get { lock (_gate) return _settings; }
    }

    internal SsbAcquisitionStatus Status
    {
        get { lock (_gate) return _status; }
    }

    internal SsbAcquisitionStats GetStats()
    {
        lock (_gate)
        {
            return new SsbAcquisitionStats(_status, _startedUtc, _recordedBytes, _fftFrameCount,
                _automaticEventCount, _operatorAnnotationCount, _lostFftFrames, _skippedDiagnostics,
                _writeErrors, GetAvailableBytes(_settings.OutputFolder), _statusDetail);
        }
    }

    internal void UpdateSettings(SsbAcquisitionSettings settings)
    {
        lock (_gate)
        {
            if (_status is SsbAcquisitionStatus.Active or SsbAcquisitionStatus.Starting
                or SsbAcquisitionStatus.Finalizing)
                throw new InvalidOperationException("Cannot change the acquisition folder or limits during a session.");
            _settings = settings;
        }
    }

    internal static string ValidateOutputFolder(string? folder, long maximumGigabytes)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return "Nie wskazano katalogu docelowego akwizycji.";
        try
        {
            var fullPath = Path.GetFullPath(folder);
            if (!Directory.Exists(fullPath))
                return "Wybrany katalog akwizycji nie istnieje.";
            var drive = new DriveInfo(Path.GetPathRoot(fullPath)!);
            if (!drive.IsReady)
                return "Napęd z katalogiem akwizycji jest niedostępny.";
            var required = maximumGigabytes <= 0
                ? SafeFreeSpaceBytes
                : Math.Min((long)maximumGigabytes * 1024 * 1024 * 1024, Math.Max(SafeFreeSpaceBytes, 1024L * 1024 * 1024));
            if (drive.AvailableFreeSpace < required + SafeFreeSpaceBytes)
                return $"Za mało miejsca na dysku. Dostępne: {FormatBytes(drive.AvailableFreeSpace)}.";
            var previousBytes = Directory.GetDirectories(fullPath, "SSB-Session-*", SearchOption.TopDirectoryOnly)
                .Sum(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                    .Sum(file => new FileInfo(file).Length));
            if (maximumGigabytes > 0
                && previousBytes >= (long)maximumGigabytes * 1024 * 1024 * 1024)
                return "Limit miejsca obejmuje wcześniejsze sesje; dostępny limit został już wykorzystany.";
            var probe = Path.Combine(fullPath, ".ftx1-acquisition-write-test-" + Guid.NewGuid().ToString("N"));
            File.WriteAllBytes(probe, [0]);
            File.Delete(probe);
            return "";
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            return "Katalog akwizycji jest niedostępny: " + exception.Message;
        }
    }

    internal bool TryStart(out string error)
    {
        error = "";
        lock (_gate)
        {
            if (_status is SsbAcquisitionStatus.Active or SsbAcquisitionStatus.Starting
                or SsbAcquisitionStatus.Finalizing)
            {
                error = "Sesja akwizycji jest już uruchomiona.";
                return false;
            }
            error = ValidateOutputFolder(_settings.OutputFolder, _settings.MaximumSessionGigabytes);
            if (!string.IsNullOrEmpty(error))
            {
                SetStatusLocked(SsbAcquisitionStatus.Unavailable, error);
                return false;
            }
            SetStatusLocked(SsbAcquisitionStatus.Starting, "Rozpoczynanie sesji.");
        }

        try
        {
            var sessionId = "SSB-Session-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            var sessionDirectory = Path.Combine(_settings.OutputFolder!, sessionId);
            Directory.CreateDirectory(sessionDirectory);
            _sessionDirectory = sessionDirectory;
            _sessionId = sessionId;
            _startedUtc = DateTime.UtcNow;
            _startedTimestamp = Stopwatch.GetTimestamp();
            _recordedBytes = 0;
            _fftFrameCount = 0;
            _automaticEventCount = 0;
            _operatorAnnotationCount = 0;
            _lostFftFrames = 0;
            _skippedDiagnostics = 0;
            _writeErrors = 0;
            _configurationRevision++;
            _frameSequence = 0;
            _analysisSequence = 0;
            _annotationSequence = 0;
            _stopSource = new CancellationTokenSource();

            Directory.CreateDirectory(Path.Combine(sessionDirectory, "spectrum"));
            Directory.CreateDirectory(Path.Combine(sessionDirectory, "snapshots"));
            SaveJson(Path.Combine(sessionDirectory, "manifest.json"),
                CreateManifest(_sessionId, _startedUtc.Value));
            AppendJsonLines(Path.Combine(sessionDirectory, "configuration.jsonl"),
                new { Revision = _configurationRevision, TimeUtc = _startedUtc, Configuration = _settings });

            _writerTask = Task.Run(() => WriteLoopAsync(_stopSource.Token));
            lock (_gate)
            {
                SetStatusLocked(SsbAcquisitionStatus.Active, "Aktywna rejestracja.");
            }
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or ArgumentException or NotSupportedException or System.Security.SecurityException)
        {
            lock (_gate)
            {
                _writeErrors++;
                error = "Nie można rozpocząć sesji akwizycji: " + exception.Message;
                SetStatusLocked(SsbAcquisitionStatus.Error, error);
            }
            return false;
        }
    }

    internal Task StopAsync(string reason = "manual stop")
    {
        lock (_gate)
        {
            if (_status is not (SsbAcquisitionStatus.Active or SsbAcquisitionStatus.Starting))
                return Task.CompletedTask;
            SetStatusLocked(SsbAcquisitionStatus.Finalizing, "Finalizowanie sesji.");
        }
        return Task.Run(async () =>
        {
            _channel.Writer.TryComplete();
            if (_writerTask is not null)
                await _writerTask.ConfigureAwait(false);
            lock (_gate)
            {
                if (_sessionDirectory is not null)
                {
                    SaveJson(Path.Combine(_sessionDirectory, "summary.json"),
                        new
                        {
                            SessionId = _sessionId,
                            Status = "completed",
                            EndReason = reason,
                            EndedUtc = DateTime.UtcNow,
                            RecordedBytes = _recordedBytes,
                            FftFrameCount = _fftFrameCount,
                            AutomaticEventCount = _automaticEventCount,
                            OperatorAnnotationCount = _operatorAnnotationCount,
                            LostFftFrames = _lostFftFrames,
                            SkippedDiagnosticSnapshots = _skippedDiagnostics,
                            WriteErrors = _writeErrors
                        });
                    if (_sessionDirectory is not null)
                        UpdateManifestCompletion(_sessionDirectory);
                }
                SetStatusLocked(SsbAcquisitionStatus.Completed, "Zakończono rejestrację.");
                _sessionDirectory = null;
            }
        });
    }

    internal void Observe(FtxSpectrumFrame frame, bool transmitting)
    {
        lock (_gate)
        {
            if (_status != SsbAcquisitionStatus.Active)
                return;
            if (!frame.FrequencyTrusted)
            {
                _lostFftFrames++;
                return;
            }
            if (_settings.MaximumSessionMinutes > 0 && _startedTimestamp != 0
                && Stopwatch.GetElapsedTime(_startedTimestamp).TotalMinutes >= _settings.MaximumSessionMinutes)
            {
                _ = StopAsync("time limit");
                return;
            }
        }

        var item = new AcquisitionItem.AcquisitionFrame(
            new SsbAcquisitionFrame(
                "fft-" + Interlocked.Increment(ref _frameSequence).ToString("D12", CultureInfo.InvariantCulture),
                DateTime.UtcNow,
                Stopwatch.GetTimestamp(),
                frame.TimestampUs,
                frame.SequenceNumber,
                frame.StreamId,
                frame.ProtocolVersion,
                frame.Flags,
                frame.FrequencyTrusted,
                transmitting,
                frame.CenterFrequencyHz,
                frame.SampleRateHz,
                frame.FftSize,
                frame.SpectrumData.Length,
                frame.BinSpacingHz,
                frame.FirstBinCenterHz,
                (byte[])frame.SpectrumData.Clone(),
                null,
                null,
                null));
        if (!_channel.Writer.TryWrite(item))
        {
            lock (_gate) _lostFftFrames++;
        }
    }

    internal bool RecordAnnotation(string kind, long? frequencyHz, string? mode, int? receiver,
        string? nearestDetectionId, bool isUnambiguous, IReadOnlyList<SsbDetection> detections,
        IReadOnlyList<SsbCandidateDiagnostics>? candidates, string? baseFrameId = null,
        string? postFrameId = null)
    {
        lock (_gate)
        {
            if (_status != SsbAcquisitionStatus.Active)
                return false;
        }
        var annotation = new SsbAcquisitionAnnotation(
            "annotation-" + Interlocked.Increment(ref _annotationSequence).ToString("D12", CultureInfo.InvariantCulture),
            _sessionId ?? "",
            DateTime.UtcNow,
            Stopwatch.GetTimestamp(),
            kind,
            frequencyHz,
            mode,
            receiver,
            nearestDetectionId,
            isUnambiguous,
            baseFrameId,
            postFrameId,
            "config-" + _configurationRevision.ToString(CultureInfo.InvariantCulture),
            "analysis-" + _analysisSequence.ToString("D12", CultureInfo.InvariantCulture),
            detections,
            candidates ?? Array.Empty<SsbCandidateDiagnostics>());
        if (!_channel.Writer.TryWrite(new AcquisitionItem.AcquisitionAnnotation(annotation)))
        {
            lock (_gate)
            {
                _writeErrors++;
                _statusDetail = "Nie udało się umieścić oznaczenia operatora w kolejce.";
                PublishStatsLocked();
            }
            return false;
        }
        return true;
    }

    internal void RecordAnalysis(SsbAcquisitionAnalysis analysis)
    {
        lock (_gate)
        {
            if (_status != SsbAcquisitionStatus.Active)
                return;
        }
        var enriched = analysis with { SessionId = _sessionId ?? "" };
        if (!_channel.Writer.TryWrite(new AcquisitionItem.AcquisitionAnalysis(enriched)))
            lock (_gate) { _lostFftFrames++; }
    }

    private async Task WriteLoopAsync(CancellationToken cancellationToken)
    {
        if (_sessionDirectory is null)
            return;
        var spectrumPath = Path.Combine(_sessionDirectory, "spectrum",
            _settings.CompressData ? "frames.jsonl.gz" : "frames.jsonl");
        await using var spectrumStream = new FileStream(spectrumPath, FileMode.CreateNew, FileAccess.Write,
            FileShare.Read, 65536, useAsync: true);
        await using Stream spectrumOutput = _settings.CompressData
            ? new GZipStream(spectrumStream, CompressionLevel.SmallestSize, leaveOpen: false)
            : spectrumStream;
        await using var spectrumWriter = new StreamWriter(spectrumOutput, new UTF8Encoding(false), 65536, leaveOpen: true);
        var annotationsPath = Path.Combine(_sessionDirectory, "annotations.jsonl");
        var analysisPath = Path.Combine(_sessionDirectory,
            _settings.CompressData ? "analysis.jsonl.gz" : "analysis.jsonl");

        await foreach (var item in _channel.Reader.ReadAllAsync(cancellationToken))
        {
            try
            {
                switch (item)
                {
                    case AcquisitionItem.AcquisitionFrame frameItem:
                        await spectrumWriter.WriteLineAsync(JsonSerializer.Serialize(frameItem.Frame, _jsonOptions));
                        await spectrumWriter.FlushAsync();
                        var estimatedBytes = frameItem.Frame.SpectrumData.Length;
                        lock (_gate)
                        {
                            _fftFrameCount++;
                            _recordedBytes += estimatedBytes;
                            if (CheckLimitsLocked())
                            {
                                _ = StopAsync("disk limit");
                            }
                        }
                        break;
                    case AcquisitionItem.AcquisitionAnnotation annotation:
                        await AppendJsonLineAsync(annotationsPath, annotation.Annotation);
                        lock (_gate)
                        {
                            _operatorAnnotationCount++;
                            _recordedBytes = new FileInfo(annotationsPath).Length;
                            PublishStatsLocked();
                        }
                        AnnotationWritten?.Invoke(annotation.Annotation.Kind);
                        break;
                    case AcquisitionItem.AcquisitionAnalysis analysis:
                        await AppendCompressedJsonLineAsync(analysisPath, analysis.Analysis, _settings.CompressData);
                        lock (_gate)
                        {
                            _recordedBytes += analysis.Analysis.Detections.Count * 64;
                        }
                        break;
                    case AcquisitionItem.AcquisitionEvent automaticEvent:
                        await AppendCompressedJsonLineAsync(
                            Path.Combine(_sessionDirectory, _settings.CompressData ? "events.jsonl.gz" : "events.jsonl"),
                            automaticEvent.Event, _settings.CompressData);
                        lock (_gate) _automaticEventCount++;
                        break;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or System.Security.SecurityException)
            {
                lock (_gate)
                {
                    _writeErrors++;
                    _statusDetail = "Błąd zapisu akwizycji: " + exception.Message;
                    SetStatusLocked(SsbAcquisitionStatus.Error, _statusDetail);
                    PublishStatsLocked();
                }
                break;
            }
        }
    }

    private bool CheckLimitsLocked()
    {
        var limitBytes = _settings.MaximumSessionGigabytes <= 0
            ? long.MaxValue
            : (long)_settings.MaximumSessionGigabytes * 1024 * 1024 * 1024;
        if (_recordedBytes >= limitBytes)
            return true;
        var available = GetAvailableBytes(_settings.OutputFolder);
        return available < SafeFreeSpaceBytes;
    }

    private async Task AppendJsonLineAsync(string path, object value)
    {
        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
            FileShare.Read, 65536, useAsync: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 65536, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(value, _jsonOptions));
    }

    private async Task AppendCompressedJsonLineAsync(string path, object value, bool compressed)
    {
        if (!compressed)
        {
            await AppendJsonLineAsync(path, value);
            return;
        }
        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
            FileShare.Read, 65536, useAsync: true);
        await using var gzip = new GZipStream(stream, CompressionLevel.SmallestSize, leaveOpen: true);
        await using var writer = new StreamWriter(gzip, new UTF8Encoding(false), 65536, leaveOpen: true);
        await writer.WriteLineAsync(JsonSerializer.Serialize(value, _jsonOptions));
    }

    private void SaveJson(string path, object value)
    {
        var json = JsonSerializer.Serialize(value, _jsonOptions);
        File.WriteAllText(path, json, new UTF8Encoding(false));
    }

    private void AppendJsonLines(string path, params object[] values)
    {
        using var writer = new StreamWriter(path, append: false, new UTF8Encoding(false));
        foreach (var value in values)
            writer.WriteLine(JsonSerializer.Serialize(value, _jsonOptions));
    }

    private object CreateManifest(string sessionId, DateTime startedUtc) => new
    {
        SchemaVersion = 1,
        SessionId = sessionId,
        StartedUtc = startedUtc,
        CompletedUtc = (DateTime?)null,
        Status = "active",
        ApplicationVersion = typeof(SsbAcquisitionService).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
        BuildNumber = typeof(SsbAcquisitionService).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "BuildNumber")?.Value,
        Commit = GetCommitId(),
        Format = "JSONL + optional gzip + original FFT byte arrays",
        SpectrumBlockFormat = "frames.jsonl.gz",
        EventDeduplicationFrequencyToleranceHz = DeduplicationFrequencyToleranceHz,
        EventDeduplicationIntervalSeconds = DeduplicationInterval.TotalSeconds,
        RandomSampleIntervalSeconds = "30-60"
    };

    private void UpdateManifestCompletion(string sessionDirectory)
    {
        var path = Path.Combine(sessionDirectory, "manifest.json");
        SaveJson(path, new
        {
            SchemaVersion = 1,
            SessionId = _sessionId,
            StartedUtc = _startedUtc,
            CompletedUtc = DateTime.UtcNow,
            Status = "completed",
            Format = "JSONL + optional gzip + original FFT byte arrays",
            SpectrumBlockFormat = "frames.jsonl.gz",
            EventDeduplicationFrequencyToleranceHz = DeduplicationFrequencyToleranceHz,
            EventDeduplicationIntervalSeconds = DeduplicationInterval.TotalSeconds,
            RandomSampleIntervalSeconds = "30-60"
        });
    }

    private static string? GetCommitId()
    {
        try
        {
            var assembly = typeof(SsbAcquisitionService).Assembly;
            var sourceLink = assembly.GetCustomAttribute<AssemblyMetadataAttribute>();
            return sourceLink?.Value;
        }
        catch
        {
            return null;
        }
    }

    private static long GetAvailableBytes(string? folder)
    {
        if (string.IsNullOrWhiteSpace(folder))
            return 0;
        try
        {
            var root = Path.GetPathRoot(Path.GetFullPath(folder));
            return root is null ? 0 : new DriveInfo(root).AvailableFreeSpace;
        }
        catch
        {
            return 0;
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private void SetStatusLocked(SsbAcquisitionStatus status, string detail)
    {
        _status = status;
        _statusDetail = detail;
        PublishStatsLocked();
    }

    private void PublishStatsLocked()
    {
        StatsChanged?.Invoke(new SsbAcquisitionStats(_status, _startedUtc, _recordedBytes,
            _fftFrameCount, _automaticEventCount, _operatorAnnotationCount, _lostFftFrames,
            _skippedDiagnostics, _writeErrors, GetAvailableBytes(_settings.OutputFolder), _statusDetail));
    }

    internal static Task ExportZipAsync(string sessionDirectory, string zipPath)
    {
        if (!Directory.Exists(sessionDirectory))
            throw new DirectoryNotFoundException(sessionDirectory);
        return Task.Run(() =>
        {
            if (File.Exists(zipPath))
                File.Delete(zipPath);
            ZipFile.CreateFromDirectory(sessionDirectory, zipPath,
                CompressionLevel.SmallestSize, includeBaseDirectory: true);
        });
    }

    internal static SsbAcquisitionSessionReader OpenSession(string sessionDirectory) =>
        new(sessionDirectory);

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            _disposed = true;
        }
        _stopSource?.Cancel();
        _channel.Writer.TryComplete();
    }

    private abstract record AcquisitionItem
    {
        internal sealed record AcquisitionFrame(SsbAcquisitionFrame Frame) : AcquisitionItem;
        internal sealed record AcquisitionAnnotation(SsbAcquisitionAnnotation Annotation) : AcquisitionItem;
        internal sealed record AcquisitionAnalysis(SsbAcquisitionAnalysis Analysis) : AcquisitionItem;
        internal sealed record AcquisitionEvent(object Event) : AcquisitionItem;
    }
}

internal sealed class SsbAcquisitionSessionReader
{
    private readonly string _sessionDirectory;

    internal SsbAcquisitionSessionReader(string sessionDirectory)
    {
        if (!Directory.Exists(sessionDirectory))
            throw new DirectoryNotFoundException(sessionDirectory);
        _sessionDirectory = sessionDirectory;
    }

    internal JsonDocument ReadManifest()
    {
        var json = File.ReadAllText(Path.Combine(_sessionDirectory, "manifest.json"));
        return JsonDocument.Parse(json);
    }

    internal IEnumerable<SsbAcquisitionFrame> ReadSpectrumFrames(bool gzip = true)
    {
        var path = Path.Combine(_sessionDirectory, "spectrum",
            gzip ? "frames.jsonl.gz" : "frames.jsonl");
        if (!File.Exists(path))
            yield break;
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        Stream input = gzip ? new GZipStream(stream, CompressionMode.Decompress) : stream;
        using var reader = new StreamReader(input);
        while (reader.ReadLine() is { } line)
        {
            var frame = JsonSerializer.Deserialize<SsbAcquisitionFrame>(line,
                new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true,
                    Converters = { new JsonStringEnumConverter() }
                });
            if (frame is not null)
                yield return frame;
        }
    }
}
