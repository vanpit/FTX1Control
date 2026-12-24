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
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal enum SsbAcquisitionStatus
{
    Standby, Starting, Recording, Finalizing, Error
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
    string? SessionId,
    long Revision,
    SsbAcquisitionStatus Status,
    DateTime? StartedUtc,
    TimeSpan Duration,
    long RecordedBytes,
    long LogicalBytes,
    long FftFrameCount,
    long AutomaticEventCount,
    long OperatorAnnotationCount,
    long LostFftFrames,
    long SkippedDiagnosticSnapshots,
    long WriteErrors,
    long PendingFftFrames,
    long PendingAnalyses,
    long PendingAnnotations,
    long PendingEvents,
    long InFlightWrites,
    long AcceptedFftFrames,
    long AcceptedAnalyses,
    long AcceptedBaseAnalyses,
    long AcceptedTemporalAnalyses,
    long AcceptedAnnotations,
    long AcceptedEvents,
    long AcceptedSnapshots,
    long WrittenAnalyses,
    long WrittenBaseAnalyses,
    long WrittenTemporalAnalyses,
    long WrittenSnapshots,
    double AnalysisSerializationMilliseconds,
    double AnalysisWriteMilliseconds,
    double MaximumAnalysisWriteMilliseconds,
    long AcceptedSnapshotHistoryFrames,
    long WrittenSnapshotHistoryFrames,
    long RejectedAfterCutoff,
    long PendingPayloadBytes,
    long InFlightPayloadBytes,
    IReadOnlyList<SsbAcquisitionFinalizationStage> FinalizationStages,
    string? LastError,
    long AvailableBytes,
    string StatusDetail);

internal sealed record SsbAcquisitionFinalizationStage(
    string Name,
    long ElapsedMilliseconds,
    long PendingItems,
    long PendingFftFrames,
    long PendingAnalyses,
    long PendingAnnotations,
    string? Error);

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
    SsbTemporalDiagnosticsSnapshot? TemporalStatistics)
{
    public long? BaseAnalysisId { get; init; }
    public long? TemporalAnalysisId { get; init; }
    public int TemporalWindowsAnalyzed { get; init; }
    public long? BaseFrameOrdinal { get; init; }
    public IReadOnlyList<SsbFrameIdentity> TemporalFrameReferences { get; init; } = Array.Empty<SsbFrameIdentity>();
    public bool BaseDiagnosticsChanged { get; init; } = true;
    public bool TemporalDiagnosticsChanged { get; init; } = true;
    public IReadOnlyList<SsbAcquisitionFrameReference> FrameReferences { get; init; } =
        Array.Empty<SsbAcquisitionFrameReference>();
}

internal sealed record SsbAcquisitionFrameReference(
    string FrameId, long SourceOrdinal, string Availability);

internal sealed record SsbAcquisitionAnalysisJournal(
    string AnalysisId,
    string SessionId,
    DateTime TimeUtc,
    long MonotonicTicks,
    string ConfigurationId,
    string? BaseFrameId,
    string? TemporalFrameId,
    long? BaseAnalysisId,
    long? TemporalAnalysisId,
    bool BaseDiagnosticsChanged,
    bool TemporalDiagnosticsChanged,
    string? DiagnosticSnapshotId,
    IReadOnlyList<SsbDetection> Detections,
    IReadOnlyList<SsbAcquisitionFrameReference> FrameReferences,
    int TemporalWindowsAnalyzed,
    int TemporalAnalyzedWindows,
    long TemporalReceivedFrames,
    long TemporalStoredFrames,
    long TemporalPotentialObservations,
    long TemporalAdmittedObservations,
    int TemporalSkippedWindows)
{
    public int BaseQueueLength { get; init; }
    public int MaximumBaseQueueLength { get; init; }
    public long BaseOverloadFrames { get; init; }
    public long PublicationOverloadResults { get; init; }
    public int TemporalQueueLength { get; init; }
    public int MaximumTemporalQueueLength { get; init; }
    public long TemporalOverloadFrames { get; init; }
    public long StaleResults { get; init; }
    public double AverageBaseAnalysisMilliseconds { get; init; }
    public double MaximumBaseAnalysisMilliseconds { get; init; }
    public double AverageTemporalAnalysisMilliseconds { get; init; }
    public double MaximumTemporalAnalysisMilliseconds { get; init; }
    public double AverageBaseFrameWaitMilliseconds { get; init; }
    public double MaximumBaseFrameWaitMilliseconds { get; init; }
    public double AverageTemporalFrameWaitMilliseconds { get; init; }
    public double MaximumTemporalFrameWaitMilliseconds { get; init; }
}

internal sealed record SsbAcquisitionDiagnosticSnapshot(
    string AnalysisId,
    string SessionId,
    DateTime TimeUtc,
    long? BaseAnalysisId,
    long? TemporalAnalysisId,
    IReadOnlyList<SsbCandidateDiagnostics>? BaseCandidates,
    SsbTemporalDiagnosticsSnapshot? TemporalStatistics,
    IReadOnlyList<SsbAcquisitionFrameReference> FrameReferences,
    bool BaseDiagnosticsChanged,
    bool TemporalDiagnosticsChanged);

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
    int? Receiver)
{
    public long SourceOrdinal { get; init; }
    public long StreamEpoch { get; init; }
    public ulong ExtendedSequence { get; init; }
    public ulong MissingFramesBefore { get; init; }
}

internal sealed class SsbAcquisitionService : IDisposable
{
    private const long SafeFreeSpaceBytes = 512L * 1024 * 1024;
    private const int QueueCapacity = 4096;
    private const long MaximumQueuedPayloadBytes = 64L * 1024 * 1024;
    private const int DeduplicationFrequencyToleranceHz = 100;
    private static readonly TimeSpan DeduplicationInterval = TimeSpan.FromSeconds(10);
    private readonly object _gate = new();
    private readonly SsbFrameIdentityTracker _identityTracker = new();
    private readonly HashSet<long> _acceptedFrameOrdinals = [];
    private readonly CompressionLevel _compressionLevel;
    private Channel<AcquisitionItem> _channel = CreateChannel();
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultBufferSize = 65536,
        Converters = { new JsonStringEnumConverter() }
    };
    private static readonly byte[] JsonLineEnding = Encoding.UTF8.GetBytes(Environment.NewLine);
    private SsbAcquisitionSettings _settings;
    private SsbAcquisitionStatus _status = SsbAcquisitionStatus.Standby;
    private string _statusDetail = "";
    private string? _lastError;
    private string? _sessionDirectory;
    private string? _sessionId;
    private DateTime? _startedUtc;
    private long _startedTimestamp;
    private TimeSpan _finalDuration;
    private long _revision;
    private long _recordedBytes;
    private long _logicalBytes;
    private long _existingSessionBytes;
    private long _fftFrameCount;
    private long _automaticEventCount;
    private long _operatorAnnotationCount;
    private long _lostFftFrames;
    private long _skippedDiagnostics;
    private long _writeErrors;
    private long _pendingFftFrames;
    private long _pendingAnalyses;
    private long _pendingAnnotations;
    private long _pendingEvents;
    private long _inFlightWrites;
    private long _acceptedFftFrames;
    private long _acceptedAnalyses;
    private long _acceptedBaseAnalyses;
    private long _acceptedTemporalAnalyses;
    private long _acceptedAnnotations;
    private long _acceptedEvents;
    private long _acceptedSnapshots;
    private long _writtenAnalyses;
    private long _writtenBaseAnalyses;
    private long _writtenTemporalAnalyses;
    private long _writtenSnapshots;
    private long _acceptedSnapshotHistoryFrames;
    private long _writtenSnapshotHistoryFrames;
    private long _rejectedAfterCutoff;
    private long _pendingPayloadBytes;
    private long _inFlightPayloadBytes;
    private long _unflushedPayloadBytes;
    private long _analysisSerializationTicks;
    private long _analysisWriteTicks;
    private long _maximumAnalysisWriteTicks;
    private Task? _writerTask;
    private Task<bool>? _startTask;
    private Task? _stopAfterStartTask;
    private Task? _finalizationTask;
    private readonly List<SsbAcquisitionFinalizationStage> _finalizationStages = [];
    private bool _disposed;
    private bool _acceptingData;
    private bool _initialTemporalHistoryStored;
    private long _lastFinalizationProgressTimestamp;
    private long _configurationRevision;
    private long _annotationSequence;
    private string? _lastAnalysisId;
    private readonly Random _random = new();
    private DateTime _lastRandomSampleUtc = DateTime.MinValue;

    private readonly record struct JsonLineWriteResult(
        long Bytes, long SerializationTicks, long WriteTicks);

    private sealed class CountingStream(Stream inner, bool leaveOpen) : Stream
    {
        private long _bytesWritten;
        private long _innerWriteTicks;
        private bool _disposed;

        internal long BytesWritten => Interlocked.Read(ref _bytesWritten);
        internal long InnerWriteTicks => Interlocked.Read(ref _innerWriteTicks);

        public override bool CanRead => false;
        public override bool CanSeek => false;
        public override bool CanWrite => inner.CanWrite;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() => inner.Flush();

        public override Task FlushAsync(CancellationToken cancellationToken) =>
            inner.FlushAsync(cancellationToken);

        public override void Write(byte[] buffer, int offset, int count)
        {
            var started = Stopwatch.GetTimestamp();
            inner.Write(buffer, offset, count);
            Interlocked.Add(ref _bytesWritten, count);
            Interlocked.Add(ref _innerWriteTicks, Stopwatch.GetTimestamp() - started);
        }

        public override void Write(ReadOnlySpan<byte> buffer)
        {
            var started = Stopwatch.GetTimestamp();
            inner.Write(buffer);
            Interlocked.Add(ref _bytesWritten, buffer.Length);
            Interlocked.Add(ref _innerWriteTicks, Stopwatch.GetTimestamp() - started);
        }

        public override async Task WriteAsync(byte[] buffer, int offset, int count,
            CancellationToken cancellationToken)
        {
            var started = Stopwatch.GetTimestamp();
            await inner.WriteAsync(buffer, offset, count, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _bytesWritten, count);
            Interlocked.Add(ref _innerWriteTicks, Stopwatch.GetTimestamp() - started);
        }

        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer,
            CancellationToken cancellationToken = default)
        {
            var started = Stopwatch.GetTimestamp();
            await inner.WriteAsync(buffer, cancellationToken).ConfigureAwait(false);
            Interlocked.Add(ref _bytesWritten, buffer.Length);
            Interlocked.Add(ref _innerWriteTicks, Stopwatch.GetTimestamp() - started);
        }

        public override int Read(byte[] buffer, int offset, int count) =>
            throw new NotSupportedException();

        public override long Seek(long offset, SeekOrigin origin) =>
            throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (!_disposed)
            {
                _disposed = true;
                if (disposing && !leaveOpen)
                    inner.Dispose();
            }
            base.Dispose(disposing);
        }

        public override async ValueTask DisposeAsync()
        {
            if (!_disposed)
            {
                _disposed = true;
                if (!leaveOpen)
                    await inner.DisposeAsync().ConfigureAwait(false);
            }
            await base.DisposeAsync().ConfigureAwait(false);
        }
    }

    internal event Action<SsbAcquisitionStats>? StatsChanged;
    internal event Action<string>? AnnotationWritten;

    internal SsbAcquisitionService(SsbAcquisitionSettings? settings = null,
        CompressionLevel compressionLevel = CompressionLevel.Fastest)
    {
        _settings = settings ?? new SsbAcquisitionSettings();
        _compressionLevel = compressionLevel;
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
            return GetStatsLocked();
    }

    internal void UpdateSettings(SsbAcquisitionSettings settings)
    {
        if (!TryUpdateSettings(settings))
            throw new InvalidOperationException("Cannot change acquisition settings during a session.");
    }

    internal bool TryUpdateSettings(SsbAcquisitionSettings settings)
    {
        lock (_gate)
        {
            if (_status is SsbAcquisitionStatus.Recording or SsbAcquisitionStatus.Starting
                or SsbAcquisitionStatus.Finalizing || _finalizationTask is { IsCompleted: false })
                return false;
            _settings = settings;
            return true;
        }
    }

    private static Channel<AcquisitionItem> CreateChannel() =>
        Channel.CreateBounded<AcquisitionItem>(new BoundedChannelOptions(QueueCapacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait
        });

    private static long GetPreviousSessionBytes(string folder) =>
        Directory.GetDirectories(Path.GetFullPath(folder), "SSB-Session-*", SearchOption.TopDirectoryOnly)
            .Sum(directory => Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories)
                .Sum(file => new FileInfo(file).Length));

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
            var previousBytes = GetPreviousSessionBytes(fullPath);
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

    internal Task<bool> StartAsync(SsbAcquisitionSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        lock (_gate)
        {
            if (_disposed || _status is SsbAcquisitionStatus.Starting or SsbAcquisitionStatus.Recording
                or SsbAcquisitionStatus.Finalizing || _finalizationTask is { IsCompleted: false })
            {
                TraceTransitionRejectedLocked("start", "a session is already starting, recording, or finalizing");
                return Task.FromResult(false);
            }

            _settings = settings;
            var sessionId = "SSB-Session-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff",
                CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N");
            var sessionDirectory = Path.Combine(settings.OutputFolder ?? string.Empty, sessionId);
            _channel = CreateChannel();
            _sessionId = sessionId;
            _sessionDirectory = sessionDirectory;
            _startedUtc = null;
            _startedTimestamp = 0;
            _finalDuration = TimeSpan.Zero;
            _lastError = null;
            _recordedBytes = 0;
            _logicalBytes = 0;
            _existingSessionBytes = 0;
            _fftFrameCount = 0;
            _automaticEventCount = 0;
            _operatorAnnotationCount = 0;
            _lostFftFrames = 0;
            _skippedDiagnostics = 0;
            _writeErrors = 0;
            _pendingFftFrames = 0;
            _pendingAnalyses = 0;
            _pendingAnnotations = 0;
            _pendingEvents = 0;
            _inFlightWrites = 0;
            _acceptedFftFrames = 0;
            _acceptedAnalyses = 0;
            _acceptedBaseAnalyses = 0;
            _acceptedTemporalAnalyses = 0;
            _acceptedAnnotations = 0;
            _acceptedEvents = 0;
            _acceptedSnapshots = 0;
            _writtenAnalyses = 0;
            _writtenBaseAnalyses = 0;
            _writtenTemporalAnalyses = 0;
            _writtenSnapshots = 0;
            _acceptedSnapshotHistoryFrames = 0;
            _writtenSnapshotHistoryFrames = 0;
            _rejectedAfterCutoff = 0;
            _pendingPayloadBytes = 0;
            _inFlightPayloadBytes = 0;
            _unflushedPayloadBytes = 0;
            _acceptedFrameOrdinals.Clear();
            _analysisSerializationTicks = 0;
            _analysisWriteTicks = 0;
            _maximumAnalysisWriteTicks = 0;
            _writerTask = null;
            _stopAfterStartTask = null;
            _finalizationStages.Clear();
            _acceptingData = false;
            _initialTemporalHistoryStored = false;
            _lastFinalizationProgressTimestamp = 0;
            _configurationRevision++;
            _annotationSequence = 0;
            _lastAnalysisId = null;
            var context = new AcquisitionSessionContext(sessionId, sessionDirectory, settings, _channel);
            SetStatusLocked(SsbAcquisitionStatus.Starting, "Rozpoczynanie sesji.", "start requested");
            _startTask = Task.Run(() => StartSessionAsync(context));
            return _startTask;
        }
    }

    internal Task StopAsync(string reason = "manual stop")
    {
        lock (_gate)
        {
            if (_status == SsbAcquisitionStatus.Starting && _startTask is not null)
                    return _stopAfterStartTask ??= StopAfterStartAsync(_startTask, reason);
            if (_status == SsbAcquisitionStatus.Finalizing)
                    return _finalizationTask ?? Task.CompletedTask;
            if (_status != SsbAcquisitionStatus.Recording)
                return Task.CompletedTask;
            return BeginFinalizationLocked(reason);
        }
    }

    internal void ReportStartError(string detail)
    {
        lock (_gate)
        {
            if (_disposed || _status is SsbAcquisitionStatus.Starting or SsbAcquisitionStatus.Recording
                    or SsbAcquisitionStatus.Finalizing)
                    return;
            _lastError = detail;
            SetStatusLocked(SsbAcquisitionStatus.Error, detail, "start rejected");
        }
    }

    private async Task<bool> StartSessionAsync(AcquisitionSessionContext context)
    {
        TaskCompletionSource<bool>? writerReady = null;
        try
        {
            var validationError = ValidateOutputFolder(
                    context.Settings.OutputFolder, context.Settings.MaximumSessionGigabytes);
            if (!string.IsNullOrEmpty(validationError))
                    throw new IOException(validationError);
            var existingSessionBytes = GetPreviousSessionBytes(context.Settings.OutputFolder!);

            Directory.CreateDirectory(context.Directory);
            Directory.CreateDirectory(Path.Combine(context.Directory, "spectrum"));
            Directory.CreateDirectory(Path.Combine(context.Directory, "snapshots"));
            var preparingUtc = DateTime.UtcNow;
            SaveJson(Path.Combine(context.Directory, "manifest.json"),
                    CreateManifest(context.SessionId, preparingUtc));
            AppendJsonLines(Path.Combine(context.Directory, "configuration.jsonl"),
                    new { Revision = _configurationRevision, TimeUtc = preparingUtc, Configuration = context.Settings });

            writerReady = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var writerTask = WriteLoopAsync(context, writerReady);
            lock (_gate)
            {
                    if (_sessionId != context.SessionId)
                        throw new InvalidOperationException("The acquisition session changed during startup.");
                    _existingSessionBytes = existingSessionBytes;
                    _writerTask = writerTask;
            }
            await writerReady.Task.ConfigureAwait(false);

            var startedUtc = DateTime.UtcNow;
            UpdateManifestStarted(context.Directory, startedUtc);
            lock (_gate)
            {
                    if (_sessionId != context.SessionId || _status != SsbAcquisitionStatus.Starting)
                        throw new InvalidOperationException("The acquisition session left Starting during initialization.");
                    if (_disposed)
                        throw new InvalidOperationException("The acquisition service is shutting down.");
                    _startedUtc = startedUtc;
                    _startedTimestamp = Stopwatch.GetTimestamp();
                    _acceptingData = true;
                    SetStatusLocked(SsbAcquisitionStatus.Recording, "Aktywna rejestracja.", "writer ready");
            }
            return true;
        }
        catch (Exception exception)
        {
            context.Channel.Writer.TryComplete(exception);
            var writerTask = _writerTask;
            if (writerTask is not null)
            {
                    try { await writerTask.ConfigureAwait(false); }
                    catch (Exception writerException) { Trace.TraceError($"SSB acquisition startup writer failed: {writerException}"); }
            }
            lock (_gate)
            {
                    if (_sessionId == context.SessionId)
                    {
                        _writeErrors++;
                        _lastError = "Nie można rozpocząć sesji akwizycji: " + exception.Message;
                        SetStatusLocked(SsbAcquisitionStatus.Error, _lastError, "startup failed");
                    }
            }
            return false;
        }
    }

    private async Task StopAfterStartAsync(Task<bool> startTask, string reason)
    {
        if (!await startTask.ConfigureAwait(false))
            return;
        await StopAsync(reason).ConfigureAwait(false);
    }

    private Task BeginFinalizationLocked(string reason)
    {
        var context = new AcquisitionSessionContext(_sessionId!, _sessionDirectory!, _settings, _channel);
        var writerTask = _writerTask ?? Task.CompletedTask;
        var finalizationStarted = Stopwatch.GetTimestamp();
        _finalDuration = _startedTimestamp == 0
            ? TimeSpan.Zero
            : Stopwatch.GetElapsedTime(_startedTimestamp, finalizationStarted);
        var stopAcceptingStarted = Stopwatch.GetTimestamp();
        _acceptingData = false;
        SetStatusLocked(SsbAcquisitionStatus.Finalizing, "Finalizowanie sesji.", reason);
        context.Channel.Writer.TryComplete();
        RecordFinalizationStageLocked("Stop accepting data and close queue",
            Stopwatch.GetElapsedTime(stopAcceptingStarted), null);
        _stopAfterStartTask = null;
        _finalizationTask = Task.Run(() => FinalizeSessionAsync(context, writerTask, reason, finalizationStarted));
        LogFinalizationProgressLocked(context, "STOP cutoff", force: true);
        return _finalizationTask;
    }

    private async Task FinalizeSessionAsync(
        AcquisitionSessionContext context, Task writerTask, string reason, long finalizationStarted)
    {
        using var progressCancellation = new CancellationTokenSource();
        var progressTask = LogFinalizationProgressAsync(context, progressCancellation.Token);
        try
        {
            var drainStarted = Stopwatch.GetTimestamp();
            try
            {
                await writerTask.ConfigureAwait(false);
            }
            catch (Exception exception)
            {
                SetFinalizationError(context.SessionId, "Błąd zadania zapisującego: " + exception.Message);
            }
            RecordFinalizationStage(context.SessionId, "Drain queued writes and close streams",
                Stopwatch.GetElapsedTime(drainStarted), null);

            var endedUtc = DateTime.UtcNow;
            bool succeeded;
            try
            {
                var summaryStarted = Stopwatch.GetTimestamp();
                SsbAcquisitionStats snapshot;
                lock (_gate)
                    snapshot = GetStatsLocked();
                succeeded = string.IsNullOrEmpty(snapshot.LastError);
                SaveJson(Path.Combine(context.Directory, "summary.json"), new
                {
                    SessionId = context.SessionId,
                    Status = succeeded ? "completed" : "error",
                    EndReason = reason,
                    StartedUtc = snapshot.StartedUtc,
                    EndedUtc = endedUtc,
                    DurationSeconds = snapshot.Duration.TotalSeconds,
                    RecordedBytes = snapshot.RecordedBytes,
                    LogicalBytes = snapshot.LogicalBytes,
                    FftFrameCount = snapshot.FftFrameCount,
                    AutomaticEventCount = snapshot.AutomaticEventCount,
                    OperatorAnnotationCount = snapshot.OperatorAnnotationCount,
                    LostFftFrames = snapshot.LostFftFrames,
                    SkippedDiagnosticSnapshots = snapshot.SkippedDiagnosticSnapshots,
                    AcceptedBaseAnalyses = snapshot.AcceptedBaseAnalyses,
                    AcceptedTemporalAnalyses = snapshot.AcceptedTemporalAnalyses,
                    WrittenBaseAnalyses = snapshot.WrittenBaseAnalyses,
                    WrittenTemporalAnalyses = snapshot.WrittenTemporalAnalyses,
                    AnalysisSerializationMilliseconds = snapshot.AnalysisSerializationMilliseconds,
                    AnalysisWriteMilliseconds = snapshot.AnalysisWriteMilliseconds,
                    WriteErrors = snapshot.WriteErrors,
                    LastError = snapshot.LastError,
                    FinalizationStages = snapshot.FinalizationStages
                });
                RecordFinalizationStage(context.SessionId, "Write session summary",
                    Stopwatch.GetElapsedTime(summaryStarted), null);
            }
            catch (Exception exception)
            {
                SetFinalizationError(context.SessionId, "Nie można zapisać podsumowania sesji: " + exception.Message);
                succeeded = false;
            }

            try
            {
                var manifestStarted = Stopwatch.GetTimestamp();
                lock (_gate)
                    succeeded &= string.IsNullOrEmpty(_lastError);
                UpdateManifestCompletion(context.Directory, context.SessionId, endedUtc, succeeded);
                RecordFinalizationStage(context.SessionId, "Update session manifest",
                    Stopwatch.GetElapsedTime(manifestStarted), null);
            }
            catch (Exception exception)
            {
                SetFinalizationError(context.SessionId, "Nie można zaktualizować manifestu sesji: " + exception.Message);
                succeeded = false;
            }

            lock (_gate)
            {
                if (_sessionId != context.SessionId)
                {
                    Trace.TraceError($"SSB acquisition finalizer ignored: stale session={context.SessionId}, current={_sessionId}.");
                    return;
                }
                _recordedBytes = CalculateRecordedBytes(context.Directory, null, null, null, null, null);
                _unflushedPayloadBytes = 0;
                var finalState = succeeded && string.IsNullOrEmpty(_lastError)
                    ? SsbAcquisitionStatus.Standby
                    : SsbAcquisitionStatus.Error;
                var detail = finalState == SsbAcquisitionStatus.Standby
                    ? "Zakończono rejestrację."
                    : _lastError ?? "Finalizacja zakończyła się błędem.";
                SetStatusLocked(finalState, detail, "finalization completed");
                _startTask = null;
            }
            RecordFinalizationStage(context.SessionId, "Publish final state",
                Stopwatch.GetElapsedTime(finalizationStarted), null);
        }
        finally
        {
            progressCancellation.Cancel();
            try
            {
                await progressTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (progressCancellation.IsCancellationRequested)
            {
            }
        }
    }

    private async Task LogFinalizationProgressAsync(
        AcquisitionSessionContext context, CancellationToken cancellationToken)
    {
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken).ConfigureAwait(false);
            lock (_gate)
            {
                if (_sessionId != context.SessionId || _status != SsbAcquisitionStatus.Finalizing)
                    return;
                LogFinalizationProgressLocked(context, "periodic", force: false);
            }
        }
    }

    private void LogFinalizationProgressLocked(
        AcquisitionSessionContext context, string reason, bool force)
    {
        var now = Stopwatch.GetTimestamp();
        if (!force && _lastFinalizationProgressTimestamp != 0
            && now - _lastFinalizationProgressTimestamp < Stopwatch.Frequency)
            return;
        _lastFinalizationProgressTimestamp = now;
        var queuedItems = context.Channel.Reader.CanCount ? context.Channel.Reader.Count : -1;
        Trace.TraceInformation(
            $"SSB-ACQ finalizing {DateTimeOffset.UtcNow:O} session={context.SessionId} "
            + $"revision={_revision} reason=\"{reason}\" accepted(fft={_acceptedFftFrames},"
            + $"analysis={_acceptedAnalyses},events={_acceptedEvents},annotations={_acceptedAnnotations},"
            + $"snapshots={_acceptedSnapshots},historyFrames={_acceptedSnapshotHistoryFrames}) "
            + $"written(fft={_fftFrameCount},analysis={_writtenAnalyses},events={_automaticEventCount},"
            + $"annotations={_operatorAnnotationCount},snapshots={_writtenSnapshots},"
            + $"historyFrames={_writtenSnapshotHistoryFrames}) "
            + $"historyFramesDeduplicated={Math.Max(0, _acceptedSnapshotHistoryFrames - _writtenSnapshotHistoryFrames)} "
            + $"pending(fft={_pendingFftFrames},analysis={_pendingAnalyses},events={_pendingEvents},"
            + $"annotations={_pendingAnnotations},inFlight={_inFlightWrites},queueItems={queuedItems},"
            + $"payloadBytes~={_pendingPayloadBytes + _inFlightPayloadBytes}) "
            + $"analysisSerializationMs={_analysisSerializationTicks * 1000d / Stopwatch.Frequency:F1} "
            + $"analysisWriteMs={_analysisWriteTicks * 1000d / Stopwatch.Frequency:F1} "
            + $"maxAnalysisWriteMs={_maximumAnalysisWriteTicks * 1000d / Stopwatch.Frequency:F1} "
            + $"rejectedAfterCutoff={_rejectedAfterCutoff} "
            + $"writerTask={_writerTask?.Status.ToString() ?? "none"} "
            + $"finalizerTask={_finalizationTask?.Status.ToString() ?? "starting"} "
            + "producerTasks=external-synchronous.");
    }

    internal void Observe(FtxSpectrumFrame frame, bool transmitting)
        => ObserveIdentified(frame, transmitting, _identityTracker.Observe(frame));

    internal void ObserveIdentified(
        FtxSpectrumFrame frame, bool transmitting, SsbFrameIdentity identity)
    {
        string sessionId;
        bool timeLimitReached;
        lock (_gate)
        {
            if (!CanAcceptDataLocked() || _sessionId is null)
            {
                RejectAfterCutoffLocked(_status, _sessionId is not null);
                return;
            }
            if (!frame.FrequencyTrusted)
            {
                _lostFftFrames++;
                _revision++;
                return;
            }
            sessionId = _sessionId;
            timeLimitReached = _settings.MaximumSessionMinutes > 0 && _startedTimestamp != 0
                && Stopwatch.GetElapsedTime(_startedTimestamp).TotalMinutes >= _settings.MaximumSessionMinutes;
        }
        if (timeLimitReached)
        {
            _ = StopAsync("time limit");
            return;
        }

        var acquiredFrame = new SsbAcquisitionFrame(
                identity.FrameId,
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
                null)
            {
                SourceOrdinal = identity.Ordinal,
                StreamEpoch = identity.StreamEpoch,
                ExtendedSequence = identity.ExtendedSequence,
                MissingFramesBefore = identity.MissingFramesBefore
            };
        var item = new AcquisitionItem.AcquisitionFrame(
            acquiredFrame, acquiredFrame.SpectrumData.LongLength + 320);
        lock (_gate)
        {
            if (!CanAcceptDataLocked() || _sessionId != sessionId)
            {
                RejectAfterCutoffLocked(_status, _sessionId == sessionId);
                return;
            }
            if (!TryEnqueueLocked(item))
            {
                _lostFftFrames++;
                _revision++;
            }
        }
    }

    internal bool RecordAnnotation(string kind, long? frequencyHz, string? mode, int? receiver,
        string? nearestDetectionId, bool isUnambiguous, IReadOnlyList<SsbDetection> detections,
        IReadOnlyList<SsbCandidateDiagnostics>? candidates, string? baseFrameId = null,
        string? postFrameId = null)
    {
        string sessionId;
        long annotationSequence;
        string configurationId;
        string analysisId;
        lock (_gate)
        {
            if (!CanAcceptDataLocked() || _sessionId is null)
            {
                RejectAfterCutoffLocked(_status, _sessionId is not null);
                return false;
            }
            sessionId = _sessionId;
            annotationSequence = ++_annotationSequence;
            configurationId = "config-" + _configurationRevision.ToString(CultureInfo.InvariantCulture);
            analysisId = _lastAnalysisId ?? "analysis-unavailable";
        }
        var annotation = new SsbAcquisitionAnnotation(
            "annotation-" + annotationSequence.ToString("D12", CultureInfo.InvariantCulture),
            sessionId,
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
            configurationId,
            analysisId,
            detections,
            candidates ?? Array.Empty<SsbCandidateDiagnostics>());
        var item = new AcquisitionItem.AcquisitionAnnotation(
            annotation, EstimateAnnotationPayloadBytes(annotation));
        lock (_gate)
        {
            if (!CanAcceptDataLocked() || _sessionId != sessionId)
            {
                RejectAfterCutoffLocked(_status, _sessionId == sessionId);
                return false;
            }
            if (!TryEnqueueLocked(item))
            {
                _writeErrors++;
                _lastError = "Nie udało się umieścić oznaczenia operatora w kolejce.";
                _statusDetail = "Nie udało się umieścić oznaczenia operatora w kolejce.";
                _revision++;
                PublishStatsLocked();
                return false;
            }
        }
        return true;
    }

    internal bool RecordAutomaticEvent(object automaticEvent)
    {
        ArgumentNullException.ThrowIfNull(automaticEvent);
        lock (_gate)
        {
            if (!CanAcceptDataLocked())
            {
                RejectAfterCutoffLocked(_status, _sessionId is not null);
                return false;
            }
        }
        var item = new AcquisitionItem.AcquisitionEvent(automaticEvent,
            JsonSerializer.SerializeToUtf8Bytes(automaticEvent, _jsonOptions).LongLength + 128);
        lock (_gate)
        {
            if (!CanAcceptDataLocked())
            {
                RejectAfterCutoffLocked(_status, _sessionId is not null);
                return false;
            }
            return TryEnqueueLocked(item);
        }
    }

    internal void RecordAnalysis(SsbAcquisitionAnalysis analysis) =>
        TryRecordAnalysis(analysis);

    internal bool TryRecordAnalysis(SsbDetectionAnalysisSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var temporalFrameIds = snapshot.TemporalFrames;
        var analysis = new SsbAcquisitionAnalysis(
            "analysis-" + snapshot.AnalysisId.ToString("D12", CultureInfo.InvariantCulture),
            "",
            snapshot.AnalysisUtc,
            snapshot.MonotonicTicks,
            "ssb-settings-" + snapshot.SettingsRevision.ToString(CultureInfo.InvariantCulture),
            snapshot.BaseFrame?.FrameId,
            temporalFrameIds.Count == 0 ? null : temporalFrameIds[^1].FrameId,
            snapshot.BaseDetections,
            snapshot.DiagnosticProfile?.Candidates,
            snapshot.TemporalStatistics)
        {
            BaseAnalysisId = snapshot.BaseAnalysisId,
            TemporalAnalysisId = snapshot.TemporalAnalysisId,
            TemporalWindowsAnalyzed = snapshot.TemporalWindowsAnalyzed,
            BaseFrameOrdinal = snapshot.BaseFrame?.Ordinal,
            TemporalFrameReferences = temporalFrameIds,
            BaseDiagnosticsChanged = snapshot.BaseDiagnosticsChanged,
            TemporalDiagnosticsChanged = snapshot.TemporalDiagnosticsChanged
        };
        return TryRecordAnalysis(analysis);
    }

    internal bool TryRecordAnalysis(SsbAcquisitionAnalysis analysis)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        var estimatedPayloadBytes = EstimateAnalysisPayloadBytes(analysis,
            analysis.TemporalStatistics?.History.Count ?? 0);
        lock (_gate)
        {
            if (!CanAcceptDataLocked() || _sessionId is null)
            {
                RejectAfterCutoffLocked(_status, _sessionId is not null);
                return false;
            }
            return TryRecordAnalysisLocked(analysis, estimatedPayloadBytes);
        }
    }

    internal bool TryRecordAnalysis(Func<SsbAcquisitionAnalysis> createAnalysis)
    {
        ArgumentNullException.ThrowIfNull(createAnalysis);
        lock (_gate)
        {
            if (!CanAcceptDataLocked() || _sessionId is null)
            {
                RejectAfterCutoffLocked(_status, _sessionId is not null);
                return false;
            }

            var analysis = createAnalysis();
            return TryRecordAnalysisLocked(analysis, EstimateAnalysisPayloadBytes(
                analysis, analysis.TemporalStatistics?.History.Count ?? 0));
        }
    }

    private bool TryRecordAnalysisLocked(SsbAcquisitionAnalysis analysis, long estimatedPayloadBytes)
    {
        var originalHistoryFrames = analysis.TemporalStatistics?.History.Count ?? 0;
        var persistInitialHistory = analysis.TemporalStatistics is not null
            && !_initialTemporalHistoryStored;
        var temporalDiagnosticsChanged = analysis.TemporalDiagnosticsChanged || persistInitialHistory;
        var temporalStatistics = analysis.TemporalStatistics;
        // The first snapshot preserves pre-session history; new session frames are stored individually.
        if (temporalStatistics is not null)
        {
            if (!temporalDiagnosticsChanged)
                temporalStatistics = temporalStatistics with
                {
                    Candidates = Array.Empty<SsbCandidateDiagnostics>(),
                    RecentRejections = Array.Empty<SsbTemporalRejection>(),
                    LatestNonMaximumFrequencies = Array.Empty<double>(),
                    ObservationRejections = new Dictionary<string, long>()
                };
            if (!persistInitialHistory)
                temporalStatistics = temporalStatistics with { History = Array.Empty<SsbTemporalFrame>() };
        }

        var references = new List<SsbAcquisitionFrameReference>(analysis.TemporalFrameReferences.Count + 1);
        if (analysis.BaseFrameId is { } baseFrameId && analysis.BaseFrameOrdinal is { } baseOrdinal)
            references.Add(CreateFrameReference(baseFrameId, baseOrdinal, analysis, persistInitialHistory));
        foreach (var identity in analysis.TemporalFrameReferences)
            if (!references.Any(reference => reference.SourceOrdinal == identity.Ordinal))
                references.Add(CreateFrameReference(identity.FrameId, identity.Ordinal, analysis, persistInitialHistory));

        var enriched = analysis with
        {
            SessionId = _sessionId!,
            Candidates = analysis.BaseDiagnosticsChanged ? analysis.Candidates : null,
            TemporalDiagnosticsChanged = temporalDiagnosticsChanged,
            TemporalStatistics = temporalStatistics,
            FrameReferences = references
        };
        var persistedHistoryFrames = persistInitialHistory ? originalHistoryFrames : 0;
        if (!TryEnqueueLocked(new AcquisitionItem.AcquisitionAnalysis(
            enriched, originalHistoryFrames, persistedHistoryFrames, estimatedPayloadBytes)))
        {
            _skippedDiagnostics++;
            _revision++;
            return false;
        }
        if (persistInitialHistory)
            _initialTemporalHistoryStored = true;
        _lastAnalysisId = enriched.AnalysisId;
        return true;
    }

    private SsbAcquisitionFrameReference CreateFrameReference(
        string frameId, long ordinal, SsbAcquisitionAnalysis analysis, bool persistedHistory)
    {
        var availability = _acceptedFrameOrdinals.Contains(ordinal)
            ? "recorded-spectrum"
            : persistedHistory && analysis.TemporalStatistics?.History.Any(frame =>
                frame.Identity?.Ordinal == ordinal && frame.Identity.Value.FrameId == frameId) == true
                    ? "included-in-initial-temporal-history"
                    : "not-recorded-before-or-during-session";
        return new SsbAcquisitionFrameReference(frameId, ordinal, availability);
    }

    private static SsbAcquisitionAnalysisJournal CreateAnalysisJournal(
        SsbAcquisitionAnalysis analysis, string? diagnosticSnapshotId)
    {
        var temporal = analysis.TemporalStatistics;
        return new SsbAcquisitionAnalysisJournal(
            analysis.AnalysisId,
            analysis.SessionId,
            analysis.TimeUtc,
            analysis.MonotonicTicks,
            analysis.ConfigurationId,
            analysis.BaseFrameId,
            analysis.TemporalFrameId,
            analysis.BaseAnalysisId,
            analysis.TemporalAnalysisId,
            analysis.BaseDiagnosticsChanged,
            analysis.TemporalDiagnosticsChanged,
            diagnosticSnapshotId,
            analysis.Detections,
            analysis.FrameReferences,
            analysis.TemporalWindowsAnalyzed,
            temporal?.AnalyzedWindows ?? 0,
            temporal?.ReceivedFrames ?? 0,
            temporal?.StoredFrames ?? 0,
            temporal?.PotentialObservations ?? 0,
            temporal?.AdmittedObservations ?? 0,
            temporal?.SkippedWindows ?? 0)
        {
            BaseQueueLength = temporal?.BaseQueueLength ?? 0,
            MaximumBaseQueueLength = temporal?.MaximumBaseQueueLength ?? 0,
            BaseOverloadFrames = temporal?.BaseOverloadFrames ?? 0,
            PublicationOverloadResults = temporal?.PublicationOverloadResults ?? 0,
            TemporalQueueLength = temporal?.TemporalQueueLength ?? 0,
            MaximumTemporalQueueLength = temporal?.MaximumTemporalQueueLength ?? 0,
            TemporalOverloadFrames = temporal?.TemporalOverloadFrames ?? 0,
            StaleResults = temporal?.StaleResults ?? 0,
            AverageBaseAnalysisMilliseconds = temporal?.AverageBaseAnalysisMilliseconds ?? 0,
            MaximumBaseAnalysisMilliseconds = temporal?.MaximumBaseAnalysisMilliseconds ?? 0,
            AverageTemporalAnalysisMilliseconds = temporal?.AverageAnalysisMilliseconds ?? 0,
            MaximumTemporalAnalysisMilliseconds = temporal?.MaximumAnalysisMilliseconds ?? 0,
            AverageBaseFrameWaitMilliseconds = temporal?.AverageBaseFrameWaitMilliseconds ?? 0,
            MaximumBaseFrameWaitMilliseconds = temporal?.MaximumBaseFrameWaitMilliseconds ?? 0,
            AverageTemporalFrameWaitMilliseconds = temporal?.AverageTemporalFrameWaitMilliseconds ?? 0,
            MaximumTemporalFrameWaitMilliseconds = temporal?.MaximumTemporalFrameWaitMilliseconds ?? 0
        };
    }

    private static SsbAcquisitionDiagnosticSnapshot CreateDiagnosticSnapshot(
        SsbAcquisitionAnalysis analysis) =>
        new(analysis.AnalysisId, analysis.SessionId, analysis.TimeUtc,
            analysis.BaseAnalysisId, analysis.TemporalAnalysisId,
            analysis.BaseDiagnosticsChanged ? analysis.Candidates : null,
            analysis.TemporalDiagnosticsChanged ? analysis.TemporalStatistics : null,
            analysis.FrameReferences,
            analysis.BaseDiagnosticsChanged,
            analysis.TemporalDiagnosticsChanged);

    private async Task WriteLoopAsync(
        AcquisitionSessionContext context, TaskCompletionSource<bool> writerReady)
    {
        var spectrumPath = Path.Combine(context.Directory, "spectrum",
            context.Settings.CompressData ? "frames.jsonl.gz" : "frames.jsonl");
        var spectrumStream = (FileStream?)null;
        FileStream? analysisStream = null;
        FileStream? eventsStream = null;
        FileStream? snapshotsStream = null;
        Stream? spectrumOutput = null;
        CountingStream? spectrumWriter = null;
        CountingStream? analysisWriter = null;
        CountingStream? eventsWriter = null;
        CountingStream? snapshotsWriter = null;
        var annotationFileBytes = 0L;
        var writesSinceFlush = 0;
        var lastProgressFlush = Stopwatch.GetTimestamp();
        try
        {
            spectrumStream = new FileStream(spectrumPath, FileMode.CreateNew, FileAccess.Write,
                FileShare.Read, 65536, useAsync: true);
            spectrumOutput = context.Settings.CompressData
                ? new GZipStream(spectrumStream, _compressionLevel, leaveOpen: true)
                : spectrumStream;
            spectrumWriter = new CountingStream(spectrumOutput, leaveOpen: true);
            writerReady.TrySetResult(true);

            await foreach (var item in context.Channel.Reader.ReadAllAsync())
            {
                MarkWriteStarted(context.SessionId, item);
                var requestStop = false;
                try
                {
                    switch (item)
                    {
                        case AcquisitionItem.AcquisitionFrame frameItem:
                            var frameWrite = await WriteJsonLineAsync(spectrumWriter, frameItem.Frame)
                                .ConfigureAwait(false);
                            lock (_gate)
                            {
                                if (_sessionId == context.SessionId)
                                {
                                    _fftFrameCount++;
                                    _logicalBytes += frameWrite.Bytes;
                                    _revision++;
                                    requestStop = _fftFrameCount % 32 == 0 && CheckLimitsLocked();
                                }
                            }
                            break;
                        case AcquisitionItem.AcquisitionAnnotation annotation:
                            var annotationJson = JsonSerializer.Serialize(annotation.Annotation, _jsonOptions);
                            annotationFileBytes = await AppendJsonLineAsync(
                                Path.Combine(context.Directory, "annotations.jsonl"), annotationJson).ConfigureAwait(false);
                            lock (_gate)
                            {
                                if (_sessionId == context.SessionId)
                                {
                                    _operatorAnnotationCount++;
                                    _logicalBytes += GetSerializedLineBytes(annotationJson);
                                    _recordedBytes = CalculateRecordedBytes(context.Directory,
                                        spectrumStream, analysisStream, eventsStream, snapshotsStream,
                                        annotationFileBytes);
                                    _revision++;
                                    PublishStatsLocked();
                                }
                            }
                            AnnotationWritten?.Invoke(annotation.Annotation.Kind);
                            break;
                        case AcquisitionItem.AcquisitionAnalysis analysis:
                            if (analysisWriter is null)
                            {
                                var path = Path.Combine(context.Directory,
                                    context.Settings.CompressData ? "analysis.jsonl.gz" : "analysis.jsonl");
                                analysisWriter = OpenJsonLinesWriter(path, context.Settings.CompressData,
                                    out analysisStream);
                            }
                            var serializationStarted = Stopwatch.GetTimestamp();
                            var writeSnapshot = analysis.Analysis.BaseDiagnosticsChanged
                                || analysis.Analysis.TemporalDiagnosticsChanged;
                            var journal = CreateAnalysisJournal(analysis.Analysis,
                                writeSnapshot ? analysis.Analysis.AnalysisId : null);
                            var snapshot = writeSnapshot
                                ? CreateDiagnosticSnapshot(analysis.Analysis)
                                : null;
                            var preparationTicks = Stopwatch.GetTimestamp() - serializationStarted;
                            var analysisWrite = await WriteJsonLineAsync(analysisWriter, journal)
                                .ConfigureAwait(false);
                            var snapshotWrite = default(JsonLineWriteResult);
                            if (snapshot is not null)
                            {
                                if (snapshotsWriter is null)
                                {
                                    var path = Path.Combine(context.Directory, "snapshots",
                                        context.Settings.CompressData ? "diagnostics.jsonl.gz" : "diagnostics.jsonl");
                                    snapshotsWriter = OpenJsonLinesWriter(path, context.Settings.CompressData,
                                        out snapshotsStream);
                                }
                                snapshotWrite = await WriteJsonLineAsync(snapshotsWriter, snapshot)
                                    .ConfigureAwait(false);
                            }
                            var serializationTicks = preparationTicks
                                + analysisWrite.SerializationTicks + snapshotWrite.SerializationTicks;
                            var analysisWriteTicks = analysisWrite.WriteTicks + snapshotWrite.WriteTicks;
                            lock (_gate)
                            {
                                if (_sessionId == context.SessionId)
                                {
                                    _writtenAnalyses++;
                                    if (analysis.Analysis.BaseAnalysisId.HasValue)
                                        _writtenBaseAnalyses++;
                                    if (analysis.Analysis.TemporalAnalysisId.HasValue)
                                        _writtenTemporalAnalyses++;
                                    if (writeSnapshot)
                                        _writtenSnapshots++;
                                    _writtenSnapshotHistoryFrames += analysis.PersistedHistoryFrames;
                                    _analysisSerializationTicks += serializationTicks;
                                    _analysisWriteTicks += analysisWriteTicks;
                                    _maximumAnalysisWriteTicks = Math.Max(_maximumAnalysisWriteTicks, analysisWriteTicks);
                                    _logicalBytes += analysisWrite.Bytes + snapshotWrite.Bytes;
                                    _revision++;
                                }
                            }
                            break;
                        case AcquisitionItem.AcquisitionEvent automaticEvent:
                            if (eventsWriter is null)
                            {
                                var path = Path.Combine(context.Directory,
                                    context.Settings.CompressData ? "events.jsonl.gz" : "events.jsonl");
                                eventsWriter = OpenJsonLinesWriter(path, context.Settings.CompressData,
                                    out eventsStream);
                            }
                            var eventWrite = await WriteJsonLineAsync(eventsWriter, automaticEvent.Event)
                                .ConfigureAwait(false);
                            lock (_gate)
                            {
                                if (_sessionId == context.SessionId)
                                {
                                    _automaticEventCount++;
                                    _logicalBytes += eventWrite.Bytes;
                                    _revision++;
                                }
                            }
                            break;
                    }
                }
                catch (Exception exception)
                {
                    RegisterWriteError(context.SessionId, exception);
                    requestStop = true;
                }
                finally
                {
                    MarkWriteCompleted(context.SessionId, item);
                    lock (_gate)
                    {
                        if (_sessionId == context.SessionId && _status == SsbAcquisitionStatus.Finalizing)
                            LogFinalizationProgressLocked(context, "writer progress", force: false);
                    }
                }
                if (requestStop)
                    _ = StopAsync(_lastError is null ? "disk limit" : "write error");
                writesSinceFlush++;
                if (writesSinceFlush >= 64
                    || Stopwatch.GetElapsedTime(lastProgressFlush).TotalMilliseconds >= 500)
                {
                    await FlushProgressWritersAsync(spectrumWriter, analysisWriter, eventsWriter, snapshotsWriter)
                        .ConfigureAwait(false);
                    lock (_gate)
                    {
                        if (_sessionId == context.SessionId)
                        {
                            _recordedBytes = CalculateRecordedBytes(context.Directory,
                                spectrumStream, analysisStream, eventsStream, snapshotsStream,
                                annotationFileBytes);
                            _unflushedPayloadBytes = 0;
                            _revision++;
                            PublishStatsLocked();
                        }
                    }
                    writesSinceFlush = 0;
                    lastProgressFlush = Stopwatch.GetTimestamp();
                }
            }
        }
        catch (Exception exception)
        {
            writerReady.TrySetException(exception);
            RegisterWriteError(context.SessionId, exception);
            throw;
        }
        finally
        {
            writerReady.TrySetResult(true);
            await FlushAndCloseWriterAsync(context.SessionId, "Flush and close FFT stream",
                spectrumWriter, spectrumOutput, spectrumStream).ConfigureAwait(false);
            await FlushAndCloseWriterAsync(context.SessionId, "Flush and close analysis stream",
                analysisWriter, null, null).ConfigureAwait(false);
            await FlushAndCloseWriterAsync(context.SessionId, "Flush and close event stream",
                eventsWriter, null, null).ConfigureAwait(false);
            await FlushAndCloseWriterAsync(context.SessionId, "Flush and close diagnostic snapshots",
                snapshotsWriter, null, null).ConfigureAwait(false);
            lock (_gate)
            {
                if (_sessionId == context.SessionId)
                {
                    _recordedBytes = CalculateRecordedBytes(context.Directory, null, null, null, null, null);
                    _unflushedPayloadBytes = 0;
                    _revision++;
                    PublishStatsLocked();
                }
            }
        }
    }

    private async Task FlushAndCloseWriterAsync(
        string sessionId, string stage, CountingStream? writer, Stream? output, FileStream? file)
    {
        if (writer is null)
            return;
        await RunFinalizationStageAsync(sessionId, stage + ": flush writer",
            () => writer.FlushAsync()).ConfigureAwait(false);
        await RunFinalizationStageAsync(sessionId, stage + ": close writer",
            () => writer.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (output is not null && !ReferenceEquals(output, file))
            await RunFinalizationStageAsync(sessionId, stage + ": finish compression",
                () => output.DisposeAsync().AsTask()).ConfigureAwait(false);
        if (file is not null)
        {
            await RunFinalizationStageAsync(sessionId, stage + ": flush file",
                () => file.FlushAsync()).ConfigureAwait(false);
            await RunFinalizationStageAsync(sessionId, stage + ": close file",
                () => file.DisposeAsync().AsTask()).ConfigureAwait(false);
        }
    }

    private static async Task FlushProgressWritersAsync(
        CountingStream? spectrum, CountingStream? analysis,
        CountingStream? events, CountingStream? snapshots)
    {
        if (spectrum is not null)
            await spectrum.FlushAsync().ConfigureAwait(false);
        if (analysis is not null)
            await analysis.FlushAsync().ConfigureAwait(false);
        if (events is not null)
            await events.FlushAsync().ConfigureAwait(false);
        if (snapshots is not null)
            await snapshots.FlushAsync().ConfigureAwait(false);
    }

    private CountingStream OpenJsonLinesWriter(string path, bool compressed, out FileStream stream)
    {
        stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.Read, 65536, useAsync: true);
        Stream output = compressed
            ? new GZipStream(stream, _compressionLevel, leaveOpen: false)
            : stream;
        return new CountingStream(output, leaveOpen: false);
    }

    private async Task<JsonLineWriteResult> WriteJsonLineAsync<T>(
        CountingStream writer, T value)
    {
        var bytesBefore = writer.BytesWritten;
        var innerTicksBefore = writer.InnerWriteTicks;
        var started = Stopwatch.GetTimestamp();
        await JsonSerializer.SerializeAsync(writer, value, _jsonOptions).ConfigureAwait(false);
        await writer.WriteAsync(JsonLineEnding, 0, JsonLineEnding.Length).ConfigureAwait(false);
        var elapsed = Stopwatch.GetTimestamp() - started;
        var writeTicks = writer.InnerWriteTicks - innerTicksBefore;
        return new JsonLineWriteResult(writer.BytesWritten - bytesBefore,
            Math.Max(0, elapsed - writeTicks), writeTicks);
    }

    private static long CalculateRecordedBytes(
        string directory, FileStream? spectrum, FileStream? analysis, FileStream? events,
        FileStream? snapshots, long? annotations)
    {
        var spectrumPath = Path.Combine(directory, "spectrum");
        var length = GetLength(spectrum, Path.Combine(spectrumPath, "frames.jsonl.gz"),
            Path.Combine(spectrumPath, "frames.jsonl"));
        length += GetLength(analysis, Path.Combine(directory, "analysis.jsonl.gz"),
            Path.Combine(directory, "analysis.jsonl"));
        length += GetLength(events, Path.Combine(directory, "events.jsonl.gz"),
            Path.Combine(directory, "events.jsonl"));
        length += GetLength(snapshots, Path.Combine(directory, "snapshots", "diagnostics.jsonl.gz"),
            Path.Combine(directory, "snapshots", "diagnostics.jsonl"));
        length += annotations ?? GetFileLength(Path.Combine(directory, "annotations.jsonl"));
        length += GetFileLength(Path.Combine(directory, "configuration.jsonl"));
        length += GetFileLength(Path.Combine(directory, "manifest.json"));
        length += GetFileLength(Path.Combine(directory, "summary.json"));
        return length;
    }

    private static long GetLength(FileStream? stream, string compressedPath, string uncompressedPath) =>
        stream?.Length ?? GetFileLength(File.Exists(compressedPath) ? compressedPath : uncompressedPath);

    private static long GetFileLength(string path) =>
        File.Exists(path) ? new FileInfo(path).Length : 0;

    private void MarkWriteStarted(string sessionId, AcquisitionItem item)
    {
        lock (_gate)
        {
            if (_sessionId != sessionId)
                return;
            UpdatePendingLocked(item, -1);
            _inFlightWrites++;
            _revision++;
        }
    }

    private void MarkWriteCompleted(string sessionId, AcquisitionItem item)
    {
        lock (_gate)
        {
            if (_sessionId != sessionId)
                return;
            _inFlightWrites = Math.Max(0, _inFlightWrites - 1);
            var payloadBytes = GetEstimatedPayloadBytes(item);
            _inFlightPayloadBytes = Math.Max(0, _inFlightPayloadBytes - payloadBytes);
            _unflushedPayloadBytes += payloadBytes;
            _revision++;
        }
    }

    private bool TryEnqueueLocked(AcquisitionItem item)
    {
        var payloadBytes = GetEstimatedPayloadBytes(item);
        if (payloadBytes < 0 || _pendingPayloadBytes + _inFlightPayloadBytes
                > MaximumQueuedPayloadBytes - payloadBytes)
            return false;
        if (!_channel.Writer.TryWrite(item))
            return false;
        UpdatePendingLocked(item, 1);
        switch (item)
        {
            case AcquisitionItem.AcquisitionFrame frame:
                _acceptedFftFrames++;
                _acceptedFrameOrdinals.Add(frame.Frame.SourceOrdinal);
                break;
            case AcquisitionItem.AcquisitionAnalysis analysis:
                _acceptedAnalyses++;
                if (analysis.Analysis.BaseAnalysisId.HasValue)
                    _acceptedBaseAnalyses++;
                if (analysis.Analysis.TemporalAnalysisId.HasValue)
                    _acceptedTemporalAnalyses++;
                if (analysis.Analysis.BaseDiagnosticsChanged || analysis.Analysis.TemporalDiagnosticsChanged)
                {
                    _acceptedSnapshots++;
                    _acceptedSnapshotHistoryFrames += analysis.OriginalHistoryFrames;
                }
                break;
            case AcquisitionItem.AcquisitionAnnotation:
                _acceptedAnnotations++;
                break;
            case AcquisitionItem.AcquisitionEvent:
                _acceptedEvents++;
                break;
        }
        _revision++;
        return true;
    }

    private void UpdatePendingLocked(AcquisitionItem item, int delta)
    {
        var payloadBytes = GetEstimatedPayloadBytes(item);
        switch (item)
        {
            case AcquisitionItem.AcquisitionFrame:
                _pendingFftFrames = Math.Max(0, _pendingFftFrames + delta);
                break;
            case AcquisitionItem.AcquisitionAnalysis:
                _pendingAnalyses = Math.Max(0, _pendingAnalyses + delta);
                break;
            case AcquisitionItem.AcquisitionAnnotation:
                _pendingAnnotations = Math.Max(0, _pendingAnnotations + delta);
                break;
            case AcquisitionItem.AcquisitionEvent:
                _pendingEvents = Math.Max(0, _pendingEvents + delta);
                break;
        }
        _pendingPayloadBytes = Math.Max(0, _pendingPayloadBytes + delta * payloadBytes);
        if (delta < 0)
            _inFlightPayloadBytes += payloadBytes;
    }

    private static long GetEstimatedPayloadBytes(AcquisitionItem item) => item switch
    {
        AcquisitionItem.AcquisitionFrame frame => frame.EstimatedPayloadBytes,
        AcquisitionItem.AcquisitionAnnotation annotation => annotation.EstimatedPayloadBytes,
        AcquisitionItem.AcquisitionAnalysis analysis => analysis.EstimatedPayloadBytes,
        AcquisitionItem.AcquisitionEvent automaticEvent => automaticEvent.EstimatedPayloadBytes,
        _ => throw new InvalidOperationException("Unknown SSB acquisition queue item.")
    };

    private static long EstimateAnalysisPayloadBytes(
        SsbAcquisitionAnalysis analysis, long historyFrameCount)
    {
        var bytes = 1024L + analysis.Detections.Count * 256L
            + (analysis.Candidates?.Sum(EstimateCandidatePayloadBytes) ?? 0)
            + analysis.FrameReferences.Count * 128L
            + analysis.TemporalFrameReferences.Count * 128L;
        if (analysis.TemporalStatistics is { } temporal)
            bytes += EstimateTemporalStatisticsPayloadBytes(temporal, historyFrameCount);
        return bytes;
    }

    private static long EstimateAnnotationPayloadBytes(SsbAcquisitionAnnotation annotation) =>
        768L + annotation.Detections.Count * 256L
        + annotation.Candidates.Sum(EstimateCandidatePayloadBytes)
        + (annotation.BaseFrameId?.Length ?? 0) * sizeof(char)
        + (annotation.PostFrameId?.Length ?? 0) * sizeof(char);

    private static long EstimateCandidatePayloadBytes(SsbCandidateDiagnostics candidate)
    {
        long bytes = 320L + candidate.Components.Sum(component => 64L + component.Key.Length * sizeof(char))
            + candidate.Measurements.Sum(EstimateMeasurementPayloadBytes)
            + candidate.Regions.Count * 64L
            + (candidate.StabilizationMeasurements?.Sum(EstimateMeasurementPayloadBytes) ?? 0)
            + (candidate.LiveActivityMeasurements?.Sum(EstimateMeasurementPayloadBytes) ?? 0)
            + (candidate.ConflictMetrics?.Sum(component => 64L + component.Key.Length * sizeof(char)) ?? 0);
        return bytes;
    }

    private static long EstimateMeasurementPayloadBytes(SsbDiagnosticMeasurement measurement) =>
        96L + (measurement.Name.Length + measurement.Comparison.Length) * sizeof(char);

    private static long EstimateTemporalStatisticsPayloadBytes(
        SsbTemporalDiagnosticsSnapshot temporal, long historyFrameCount)
    {
        long bytes = 1024L + temporal.Candidates.Sum(EstimateCandidatePayloadBytes)
            + temporal.RecentRejections.Count * 128L
            + temporal.LatestNonMaximumFrequencies.Count * sizeof(double)
            + temporal.ObservationRejections.Sum(item => 64L + item.Key.Length * sizeof(char));
        if (historyFrameCount > 0)
        {
            foreach (var frame in temporal.History.Take(checked((int)Math.Min(historyFrameCount, int.MaxValue))))
                bytes += frame.Frame.SpectrumData.LongLength + 192L;
        }
        return bytes;
    }

    private bool CanAcceptDataLocked() =>
        !_disposed && _acceptingData && _status == SsbAcquisitionStatus.Recording && _sessionId is not null;

    private void RejectAfterCutoffLocked(SsbAcquisitionStatus status, bool hasSession)
    {
        if (hasSession && !_acceptingData
            && status is SsbAcquisitionStatus.Finalizing or SsbAcquisitionStatus.Standby or SsbAcquisitionStatus.Error)
            _rejectedAfterCutoff++;
    }

    private static long GetSerializedLineBytes(string json) =>
        Encoding.UTF8.GetByteCount(json) + Environment.NewLine.Length;

    private bool CheckLimitsLocked()
    {
        var limitBytes = _settings.MaximumSessionGigabytes <= 0
            ? long.MaxValue
            : (long)_settings.MaximumSessionGigabytes * 1024 * 1024 * 1024;
        var pendingReserve = _pendingPayloadBytes + _inFlightPayloadBytes + _unflushedPayloadBytes;
        if (_existingSessionBytes + _recordedBytes + pendingReserve >= limitBytes)
            return true;
        return GetAvailableBytes(_settings.OutputFolder) < SafeFreeSpaceBytes + pendingReserve;
    }

    private async Task<long> AppendJsonLineAsync(string path, string json)
    {
        await using var stream = new FileStream(path, FileMode.Append, FileAccess.Write,
            FileShare.Read, 65536, useAsync: true);
        await using var writer = new StreamWriter(stream, new UTF8Encoding(false), 65536, leaveOpen: true);
        await writer.WriteLineAsync(json);
        await writer.FlushAsync().ConfigureAwait(false);
        return stream.Length;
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

    private static void UpdateManifestStarted(string sessionDirectory, DateTime startedUtc)
    {
        var path = Path.Combine(sessionDirectory, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new InvalidDataException("Acquisition session manifest is not a JSON object.");
        manifest["startedUtc"] = startedUtc;
        File.WriteAllText(path, manifest.ToJsonString(), new UTF8Encoding(false));
    }

    private void UpdateManifestCompletion(
        string sessionDirectory, string sessionId, DateTime completedUtc, bool succeeded)
    {
        var path = Path.Combine(sessionDirectory, "manifest.json");
        var manifest = JsonNode.Parse(File.ReadAllText(path)) as JsonObject
            ?? throw new InvalidDataException("Acquisition session manifest is not a JSON object.");
        manifest["sessionId"] = sessionId;
        manifest["completedUtc"] = completedUtc;
        manifest["status"] = succeeded ? "completed" : "error";
        lock (_gate)
        {
            if (_sessionId == sessionId && !string.IsNullOrEmpty(_lastError))
                manifest["error"] = _lastError;
        }
        File.WriteAllText(path, manifest.ToJsonString(_jsonOptions), new UTF8Encoding(false));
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

    private void SetStatusLocked(SsbAcquisitionStatus status, string detail, string reason)
    {
        var previous = _status;
        _status = status;
        _statusDetail = detail;
        _revision++;
        var stats = GetStatsLocked();
        Trace.TraceInformation(
            $"SSB-ACQ {DateTimeOffset.UtcNow:O} session={_sessionId ?? "-"} revision={_revision} "
            + $"state={previous}->{status} reason=\"{reason}\" durationMs={stats.Duration.TotalMilliseconds:F0} "
            + $"pending={stats.PendingFftFrames + stats.PendingAnalyses + stats.PendingAnnotations + stats.PendingEvents + stats.InFlightWrites} "
            + $"fft={stats.PendingFftFrames} analyses={stats.PendingAnalyses} annotations={stats.PendingAnnotations}.");
        PublishStatsLocked();
    }

    private void PublishStatsLocked()
    {
        StatsChanged?.Invoke(GetStatsLocked());
    }

    private SsbAcquisitionStats GetStatsLocked()
    {
        var duration = _status == SsbAcquisitionStatus.Recording && _startedTimestamp != 0
            ? Stopwatch.GetElapsedTime(_startedTimestamp)
            : _finalDuration;
        return new SsbAcquisitionStats(_sessionId, _revision, _status, _startedUtc, duration,
            _recordedBytes, _logicalBytes, _fftFrameCount, _automaticEventCount, _operatorAnnotationCount,
            _lostFftFrames, _skippedDiagnostics, _writeErrors, _pendingFftFrames,
            _pendingAnalyses, _pendingAnnotations, _pendingEvents, _inFlightWrites,
            _acceptedFftFrames, _acceptedAnalyses, _acceptedBaseAnalyses, _acceptedTemporalAnalyses,
            _acceptedAnnotations, _acceptedEvents, _acceptedSnapshots, _writtenAnalyses,
            _writtenBaseAnalyses, _writtenTemporalAnalyses, _writtenSnapshots,
            _analysisSerializationTicks * 1000d / Stopwatch.Frequency,
            _analysisWriteTicks * 1000d / Stopwatch.Frequency,
            _maximumAnalysisWriteTicks * 1000d / Stopwatch.Frequency,
            _acceptedSnapshotHistoryFrames, _writtenSnapshotHistoryFrames, _rejectedAfterCutoff,
            _pendingPayloadBytes, _inFlightPayloadBytes,
            _finalizationStages.ToArray(), _lastError, GetAvailableBytes(_settings.OutputFolder),
            _statusDetail);
    }

    private void TraceTransitionRejectedLocked(string operation, string reason) =>
        Trace.TraceInformation(
            $"SSB-ACQ {DateTimeOffset.UtcNow:O} session={_sessionId ?? "-"} revision={_revision} "
            + $"operation={operation} rejected=\"{reason}\" state={_status} "
            + $"pending={_pendingFftFrames + _pendingAnalyses + _pendingAnnotations + _pendingEvents + _inFlightWrites}.");

    private void RecordFinalizationStageLocked(
        string name, TimeSpan elapsed, string? error)
    {
        var stage = new SsbAcquisitionFinalizationStage(name, (long)elapsed.TotalMilliseconds,
            _pendingFftFrames + _pendingAnalyses + _pendingAnnotations + _pendingEvents + _inFlightWrites,
            _pendingFftFrames, _pendingAnalyses, _pendingAnnotations, error);
        _finalizationStages.Add(stage);
        _revision++;
        Trace.TraceInformation(
            $"SSB-ACQ {DateTimeOffset.UtcNow:O} session={_sessionId ?? "-"} revision={_revision} "
            + $"stage=\"{name}\" elapsedMs={stage.ElapsedMilliseconds} pending={stage.PendingItems} "
            + $"fft={stage.PendingFftFrames} analyses={stage.PendingAnalyses} "
            + $"annotations={stage.PendingAnnotations} error=\"{error ?? ""}\".");
        PublishStatsLocked();
    }

    private void RecordFinalizationStage(
        string sessionId, string name, TimeSpan elapsed, string? error)
    {
        lock (_gate)
        {
            if (_sessionId != sessionId)
            {
                Trace.TraceInformation(
                    $"SSB-ACQ {DateTimeOffset.UtcNow:O} session={sessionId} stale stage ignored; current={_sessionId ?? "-"}.");
                return;
            }
            RecordFinalizationStageLocked(name, elapsed, error);
        }
    }

    private async Task RunFinalizationStageAsync(
        string sessionId, string name, Func<Task> action)
    {
        var started = Stopwatch.GetTimestamp();
        string? error = null;
        try
        {
            await action().ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            error = exception.Message;
            RegisterWriteError(sessionId, exception);
        }
        RecordFinalizationStage(sessionId, name, Stopwatch.GetElapsedTime(started), error);
    }

    private void RegisterWriteError(string sessionId, Exception exception)
    {
        lock (_gate)
        {
            if (_sessionId != sessionId)
            {
                Trace.TraceInformation(
                    $"SSB-ACQ {DateTimeOffset.UtcNow:O} session={sessionId} stale write error ignored; current={_sessionId ?? "-"}.");
                return;
            }
            _writeErrors++;
            _lastError = "Błąd zapisu akwizycji: " + exception.Message;
            _statusDetail = _lastError;
            _revision++;
            Trace.TraceError(
                $"SSB-ACQ {DateTimeOffset.UtcNow:O} session={sessionId} revision={_revision} "
                + $"writeError={exception.GetType().Name}: {exception.Message} "
                + $"pending={_pendingFftFrames + _pendingAnalyses + _pendingAnnotations + _pendingEvents + _inFlightWrites}.");
            PublishStatsLocked();
        }
    }

    private void SetFinalizationError(string sessionId, string error)
    {
        lock (_gate)
        {
            if (_sessionId != sessionId)
                return;
            _lastError = error;
            _statusDetail = error;
            _revision++;
            PublishStatsLocked();
            Trace.TraceError(
                $"SSB-ACQ {DateTimeOffset.UtcNow:O} session={sessionId} revision={_revision} finalizationError=\"{error}\".");
        }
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
            _acceptingData = false;
        }
        try
        {
            StopAsync("application shutdown").GetAwaiter().GetResult();
        }
        catch (Exception exception)
        {
            Trace.TraceError($"SSB acquisition shutdown finalization failed: {exception}");
        }
    }

    private sealed record AcquisitionSessionContext(
        string SessionId,
        string Directory,
        SsbAcquisitionSettings Settings,
        Channel<AcquisitionItem> Channel);

    private abstract record AcquisitionItem
    {
        internal sealed record AcquisitionFrame(SsbAcquisitionFrame Frame, long EstimatedPayloadBytes) : AcquisitionItem;
        internal sealed record AcquisitionAnnotation(
            SsbAcquisitionAnnotation Annotation, long EstimatedPayloadBytes) : AcquisitionItem;
        internal sealed record AcquisitionAnalysis(
            SsbAcquisitionAnalysis Analysis, long OriginalHistoryFrames, long PersistedHistoryFrames,
            long EstimatedPayloadBytes)
            : AcquisitionItem;
        internal sealed record AcquisitionEvent(object Event, long EstimatedPayloadBytes) : AcquisitionItem;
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
