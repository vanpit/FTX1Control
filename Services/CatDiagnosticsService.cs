using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace FTX1Control.Services;

public sealed record CatDiagnosticEvent(
    long Sequence,
    DateTimeOffset TimestampUtc,
    double MonotonicMilliseconds,
    string Event,
    string? Direction,
    string? Frame,
    long? TransactionId,
    string? SessionId,
    string? Source,
    string? ExpectedResponse,
    int? QueueLength,
    DateTimeOffset? EnqueuedUtc,
    double? QueueWaitMilliseconds,
    DateTimeOffset? SentUtc,
    DateTimeOffset? ResponseUtc,
    double? ResponseWaitMilliseconds,
    double? DurationMilliseconds,
    string? MatchResult,
    string? Reason,
    long? LostEventCount)
{
    [JsonIgnore]
    public string? ContinuousLogFolder { get; init; }
    public CatDiagnosticSessionMetadata? SessionMetadata { get; init; }
}

public sealed record CatDiagnosticSessionMetadata(string? ContinuousLogFolder);

public sealed class CatDiagnosticsService : IDisposable
{
    private const long DefaultMaxFileBytes = 20_000_000;
    private const long DefaultMaxTotalBytes = 200_000_000;
    private const int DefaultRoutineCapacity = 8192;
    private const int DefaultCriticalCapacity = 512;
    private const int DefaultMaxRingEvents = 50000;
    private const long DefaultMaxRingBytes = 32 * 1024 * 1024;
    private static readonly TimeSpan DefaultRingWindow = TimeSpan.FromSeconds(60);
    private static readonly TimeSpan DefaultIncidentTail = TimeSpan.FromSeconds(10);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly object _ringSync = new();
    private readonly object _recordSync = new();
    private readonly Queue<CatDiagnosticEvent> _ring = new();
    private readonly Channel<CatDiagnosticEvent> _routineEvents;
    private readonly Channel<CatDiagnosticEvent> _criticalEvents;
    private readonly ConcurrentQueue<Incident> _readyIncidents = new();
    private readonly Task _writerTask;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly TimeSpan _ringWindow;
    private readonly TimeSpan _incidentTail;
    private readonly int _maxRingEvents;
    private readonly long _maxRingBytes;
    private readonly long _maxFileBytes;
    private readonly long _maxTotalBytes;
    private readonly Func<string, Stream> _openWrite;
    private readonly AsyncLocal<OperationContext?> _operationContext = new();
    private readonly string _defaultLogsFolder;
    private readonly string _knownFoldersPath;
    private readonly HashSet<string> _knownContinuousFolders = new(StringComparer.OrdinalIgnoreCase);

    private long _sequence;
    private long _ringBytes;
    private long _droppedRoutineEvents;
    private long _droppedCriticalEvents;
    private string? _sessionId;
    private string? _continuousFolder;
    private string? _failedContinuousFolder;
    private Incident? _activeIncident;
    private ContinuousWriter? _continuousWriter;
    private DateTimeOffset _lastFlushUtc;
    private int _disposed;
    private int _storageFailureReported;
    private int _stopping;

    private sealed record OperationContext(
        string Source,
        int QueueLength,
        DateTimeOffset EnqueuedUtc,
        double QueueWaitMilliseconds);

    private sealed class Incident(string reason, CatDiagnosticEvent trigger)
    {
        public string Reason { get; set; } = reason;
        public DateTimeOffset TriggeredAtUtc { get; } = trigger.TimestampUtc;
        public double TriggeredAtMonotonicMilliseconds { get; } = trigger.MonotonicMilliseconds;
        public string? ContinuousFolder { get; } = trigger.ContinuousLogFolder;
        public List<CatDiagnosticEvent> Events { get; } = new();
        public long EventsOmitted { get; set; }
        public long EventBytes { get; set; }
        public double DeadlineMonotonicMilliseconds { get; set; }
    }

    private sealed class ContinuousWriter(string folder, string path, Stream stream, StreamWriter writer, long maxBytes)
    {
        public string Folder { get; } = folder;
        public string Path { get; } = path;
        public Stream Stream { get; } = stream;
        public StreamWriter Writer { get; } = writer;
        public long MaxBytes { get; } = maxBytes;
        public long BytesWritten { get; set; }
    }

    public CatDiagnosticsService(
        string? defaultLogsFolder = null,
        int routineCapacity = DefaultRoutineCapacity,
        int criticalCapacity = DefaultCriticalCapacity,
        int maxRingEvents = DefaultMaxRingEvents,
        long maxRingBytes = DefaultMaxRingBytes,
        TimeSpan? ringWindow = null,
        TimeSpan? incidentTail = null,
        long maxFileBytes = DefaultMaxFileBytes,
        long maxTotalBytes = DefaultMaxTotalBytes,
        Func<string, Stream>? openWrite = null)
    {
        if (routineCapacity <= 0 || criticalCapacity <= 0 || maxRingEvents <= 0
            || maxRingBytes <= 0 || maxFileBytes <= 0 || maxTotalBytes <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(routineCapacity), "CAT diagnostics capacities and limits must be positive.");
        }

        _routineEvents = CreateChannel(routineCapacity);
        _criticalEvents = CreateChannel(criticalCapacity);
        _defaultLogsFolder = Path.GetFullPath(defaultLogsFolder ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "FTX1Control", "Logs"));
        _knownFoldersPath = Path.Combine(_defaultLogsFolder, "cat-diagnostic-folders.txt");
        _maxRingEvents = maxRingEvents;
        _maxRingBytes = maxRingBytes;
        _ringWindow = ringWindow ?? DefaultRingWindow;
        _incidentTail = incidentTail ?? DefaultIncidentTail;
        _maxFileBytes = maxFileBytes;
        _maxTotalBytes = maxTotalBytes;
        _openWrite = openWrite ?? (path => new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.Read, 16 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan));
        _writerTask = Task.Run(WriterLoopAsync);
    }

    public event Action<Exception>? StorageError;

    public string? ContinuousFolder => Volatile.Read(ref _continuousFolder);
    public string? CurrentOperationSource => _operationContext.Value?.Source;

    public long DroppedRoutineEvents => Interlocked.Read(ref _droppedRoutineEvents);
    public long DroppedCriticalEvents => Interlocked.Read(ref _droppedCriticalEvents);

    public void SetContinuousLogFolder(string? folder)
    {
        if (folder is not null && !Path.IsPathFullyQualified(folder))
        {
            throw new ArgumentException("The CAT log folder must be an absolute path.", nameof(folder));
        }

        var normalizedFolder = folder is null ? null : Path.GetFullPath(folder);
        var previousFolder = Volatile.Read(ref _continuousFolder);
        Volatile.Write(ref _continuousFolder, normalizedFolder);
        Volatile.Write(ref _failedContinuousFolder, null);
        Interlocked.Exchange(ref _storageFailureReported, 0);
        if (GetSessionId() is not null
            && !string.Equals(previousFolder, normalizedFolder, StringComparison.OrdinalIgnoreCase))
        {
            RecordSessionMetadata();
        }
    }

    public IDisposable BeginOperation(string source, int queueLength, DateTimeOffset enqueuedUtc,
        double queueWaitMilliseconds)
    {
        var previous = _operationContext.Value;
        _operationContext.Value = new OperationContext(source, queueLength, enqueuedUtc, queueWaitMilliseconds);
        Record("operation.started", queueLength: queueLength, enqueuedUtc: enqueuedUtc,
            queueWaitMilliseconds: queueWaitMilliseconds, source: source);
        return new Scope(() => _operationContext.Value = previous);
    }

    public void SetSession(Guid? sessionId)
    {
        Volatile.Write(ref _sessionId, sessionId?.ToString("N"));
        if (sessionId is not null)
        {
            RecordSessionMetadata();
        }
    }

    private void RecordSessionMetadata() =>
        Record("session.metadata", source: "diagnostics",
            sessionMetadata: new CatDiagnosticSessionMetadata(ContinuousFolder),
            inheritOperationContext: false);

    public void Record(
        string eventName,
        string? direction = null,
        string? frame = null,
        long? transactionId = null,
        string? expectedResponse = null,
        int? queueLength = null,
        DateTimeOffset? enqueuedUtc = null,
        double? queueWaitMilliseconds = null,
        DateTimeOffset? sentUtc = null,
        DateTimeOffset? responseUtc = null,
        double? responseWaitMilliseconds = null,
        double? durationMilliseconds = null,
        string? matchResult = null,
        string? reason = null,
        bool critical = false,
        long? lostEventCount = null,
        string? source = null,
        CatDiagnosticSessionMetadata? sessionMetadata = null,
        bool inheritOperationContext = true)
    {
        lock (_recordSync)
        {
            if (Volatile.Read(ref _disposed) != 0)
            {
                return;
            }

            var nowUtc = DateTimeOffset.UtcNow;
            var context = inheritOperationContext ? _operationContext.Value : null;
            var entry = new CatDiagnosticEvent(
                Interlocked.Increment(ref _sequence),
                nowUtc,
                _clock.Elapsed.TotalMilliseconds,
                eventName,
                direction,
                frame,
                transactionId,
                GetSessionId(),
                source ?? context?.Source,
                expectedResponse,
                queueLength ?? context?.QueueLength,
                enqueuedUtc ?? context?.EnqueuedUtc,
                queueWaitMilliseconds ?? context?.QueueWaitMilliseconds,
                sentUtc,
                responseUtc,
                responseWaitMilliseconds,
                durationMilliseconds,
                matchResult,
                reason,
                lostEventCount)
            {
                ContinuousLogFolder = Volatile.Read(ref _continuousFolder),
                SessionMetadata = sessionMetadata
            };

            AddToRing(entry);
            var writer = critical ? _criticalEvents.Writer : _routineEvents.Writer;
            if (!writer.TryWrite(entry))
            {
                if (critical)
                {
                    Interlocked.Increment(ref _droppedCriticalEvents);
                }
                else
                {
                    Interlocked.Increment(ref _droppedRoutineEvents);
                }

                var lostCount = critical
                    ? Interlocked.Read(ref _droppedCriticalEvents)
                    : Interlocked.Read(ref _droppedRoutineEvents);
                var overflow = CreateEvent("diagnostics.queue_overflow", reason: critical
                    ? "Critical diagnostic queue is full."
                    : "Routine diagnostic queue is full.", lostEventCount: lostCount);
                AddToRing(overflow);
                _criticalEvents.Writer.TryWrite(overflow);
            }
        }
    }

    public IReadOnlyList<CatDiagnosticEvent> GetRecentEvents()
    {
        lock (_ringSync)
        {
            TrimRing(_clock.Elapsed.TotalMilliseconds);
            return _ring.ToArray();
        }
    }

    private static Channel<CatDiagnosticEvent> CreateChannel(int capacity) =>
        Channel.CreateBounded<CatDiagnosticEvent>(new BoundedChannelOptions(capacity)
        {
            SingleReader = true,
            SingleWriter = false,
            FullMode = BoundedChannelFullMode.Wait,
            AllowSynchronousContinuations = false
        });

    private string? GetSessionId() => Volatile.Read(ref _sessionId);

    private CatDiagnosticEvent CreateEvent(string eventName, string? reason = null,
        long? lostEventCount = null)
    {
        return new CatDiagnosticEvent(
            Interlocked.Increment(ref _sequence), DateTimeOffset.UtcNow, _clock.Elapsed.TotalMilliseconds,
            eventName, null, null, null, GetSessionId(), null, null,
            null, null, null, null, null, null, null, null,
            reason, lostEventCount)
        {
            ContinuousLogFolder = Volatile.Read(ref _continuousFolder)
        };
    }

    private void AddToRing(CatDiagnosticEvent entry)
    {
        lock (_ringSync)
        {
            TrimRing(entry.MonotonicMilliseconds);
            _ring.Enqueue(entry);
            _ringBytes += EstimateBytes(entry);
            if (_activeIncident is { } incident)
            {
                if (entry.MonotonicMilliseconds <= incident.DeadlineMonotonicMilliseconds
                    && entry.Sequence != incident.Events.LastOrDefault()?.Sequence)
                {
                    AddIncidentEvent(incident, entry);
                }
            }

            if (IsIncidentTrigger(entry))
            {
                if (_activeIncident is { } existing
                    && entry.MonotonicMilliseconds <= existing.DeadlineMonotonicMilliseconds)
                {
                    var reasonSuffix = $"; {entry.Event}: {entry.Reason}";
                    if (existing.Reason.Length < 4096)
                    {
                        existing.Reason += reasonSuffix[..Math.Min(reasonSuffix.Length, 4096 - existing.Reason.Length)];
                    }
                    existing.DeadlineMonotonicMilliseconds = entry.MonotonicMilliseconds + _incidentTail.TotalMilliseconds;
                    if (existing.Events.LastOrDefault()?.Sequence != entry.Sequence)
                    {
                        AddIncidentEvent(existing, entry);
                    }
                }
                else
                {
                    if (_activeIncident is { } expired)
                    {
                        _readyIncidents.Enqueue(expired);
                    }

                    var newIncident = new Incident($"{entry.Event}: {entry.Reason}", entry)
                    {
                        DeadlineMonotonicMilliseconds = entry.MonotonicMilliseconds + _incidentTail.TotalMilliseconds
                    };
                    foreach (var bufferedEvent in _ring)
                    {
                        AddIncidentEvent(newIncident, bufferedEvent);
                    }
                    _activeIncident = newIncident;
                }
            }

            TrimRing(entry.MonotonicMilliseconds);
        }
    }

    private static bool IsIncidentTrigger(CatDiagnosticEvent entry) =>
        entry.Event is "query.timeout" or "transport.error" or "synchronization.failed"
            or "operation.queue_overflow" or "connection.unexpected_disconnect"
            or "recovery.failed" or "diagnostics.queue_overflow";

    private void TrimRing(double nowMilliseconds)
    {
        var earliest = nowMilliseconds - _ringWindow.TotalMilliseconds;
        while (_ring.Count > 0
            && (_ring.Peek().MonotonicMilliseconds < earliest
                || _ring.Count > _maxRingEvents
                || _ringBytes > _maxRingBytes))
        {
            _ringBytes -= EstimateBytes(_ring.Dequeue());
        }
    }

    private static long EstimateBytes(CatDiagnosticEvent entry) =>
        256L + (entry.Event.Length + (entry.Frame?.Length ?? 0) + (entry.Reason?.Length ?? 0)
            + (entry.Source?.Length ?? 0) + (entry.ExpectedResponse?.Length ?? 0)
            + (entry.ContinuousLogFolder?.Length ?? 0)) * 2L;

    private void AddIncidentEvent(Incident incident, CatDiagnosticEvent entry)
    {
        incident.Events.Add(entry);
        incident.EventBytes += EstimateBytes(entry);
        while (incident.Events.Count > _maxRingEvents || incident.EventBytes > _maxRingBytes)
        {
            incident.EventBytes -= EstimateBytes(incident.Events[0]);
            incident.Events.RemoveAt(0);
            incident.EventsOmitted++;
        }
    }

    private async Task WriterLoopAsync()
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(50));
        _lastFlushUtc = DateTimeOffset.UtcNow;
        try
        {
            while (await timer.WaitForNextTickAsync())
            {
                var batch = new List<CatDiagnosticEvent>();
                lock (_recordSync)
                {
                    while (_criticalEvents.Reader.TryRead(out var critical))
                    {
                        batch.Add(critical);
                    }
                    while (_routineEvents.Reader.TryRead(out var routine))
                    {
                        batch.Add(routine);
                    }
                }
                batch.Sort((left, right) => left.Sequence.CompareTo(right.Sequence));

                foreach (var entry in batch)
                {
                    await WriteContinuousEventAsync(entry);
                }

                FinalizeExpiredIncident();
                while (_readyIncidents.TryDequeue(out var incident))
                {
                    await WriteIncidentAsync(incident);
                }

                if (DateTimeOffset.UtcNow - _lastFlushUtc >= TimeSpan.FromSeconds(1))
                {
                    await FlushContinuousAsync();
                    _lastFlushUtc = DateTimeOffset.UtcNow;
                }

                if (Volatile.Read(ref _stopping) != 0
                    && !_criticalEvents.Reader.TryPeek(out _)
                    && !_routineEvents.Reader.TryPeek(out _))
                {
                    FinalizeActiveIncident();
                    while (_readyIncidents.TryDequeue(out var incident))
                    {
                        await WriteIncidentAsync(incident);
                    }
                    break;
                }
            }
        }
        catch (Exception exception)
        {
            ReportStorageFailure(exception);
        }
        finally
        {
            await CloseContinuousWriterAsync();
        }
    }

    private async Task WriteContinuousEventAsync(CatDiagnosticEvent entry)
    {
        var folder = entry.ContinuousLogFolder;
        if (folder is null || string.Equals(Volatile.Read(ref _failedContinuousFolder), folder,
            StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        try
        {
            var line = JsonSerializer.Serialize(entry, JsonOptions);
            var bytes = Encoding.UTF8.GetByteCount(line) + Encoding.UTF8.GetByteCount(Environment.NewLine);
            if (_continuousWriter is null || !string.Equals(_continuousWriter.Folder, folder, StringComparison.OrdinalIgnoreCase))
            {
                await CloseContinuousWriterAsync();
                if (!Directory.Exists(folder))
                {
                    throw new DirectoryNotFoundException($"The configured continuous CAT log folder is unavailable: {folder}");
                }
                RegisterContinuousFolder(folder);
                EnforceStorageBudget(folder, null);
                var path = Path.Combine(folder, $"CAT-session-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.jsonl");
                var stream = _openWrite(path);
                _continuousWriter = new ContinuousWriter(folder, path, stream,
                    new StreamWriter(stream, new UTF8Encoding(false), 16 * 1024, leaveOpen: true), _maxFileBytes);
            }

            if (_continuousWriter.BytesWritten > 0 && _continuousWriter.BytesWritten + bytes > _continuousWriter.MaxBytes)
            {
                await CloseContinuousWriterAsync();
                var path = Path.Combine(folder, $"CAT-session-{DateTimeOffset.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.jsonl");
                var stream = _openWrite(path);
                _continuousWriter = new ContinuousWriter(folder, path, stream,
                    new StreamWriter(stream, new UTF8Encoding(false), 16 * 1024, leaveOpen: true), _maxFileBytes);
            }

            await _continuousWriter.Writer.WriteLineAsync(line);
            _continuousWriter.BytesWritten += bytes;
        }
        catch (Exception exception) when (IsFileSystemException(exception) || exception is ObjectDisposedException)
        {
            Volatile.Write(ref _failedContinuousFolder, folder);
            await CloseContinuousWriterAsync();
            ReportStorageFailure(exception);
        }
    }

    private async Task FlushContinuousAsync()
    {
        if (_continuousWriter is null)
        {
            return;
        }

        try
        {
            await _continuousWriter.Writer.FlushAsync();
        }
        catch (Exception exception) when (IsFileSystemException(exception) || exception is ObjectDisposedException)
        {
            Volatile.Write(ref _failedContinuousFolder, _continuousWriter?.Folder);
            await CloseContinuousWriterAsync();
            ReportStorageFailure(exception);
        }
    }

    private async Task CloseContinuousWriterAsync()
    {
        if (_continuousWriter is not { } current)
        {
            return;
        }

        _continuousWriter = null;
        try
        {
            try
            {
                await current.Writer.FlushAsync();
            }
            finally
            {
                try
                {
                    current.Writer.Dispose();
                }
                finally
                {
                    await current.Stream.DisposeAsync();
                }
            }
            EnforceStorageBudget(current.Folder, null);
        }
        catch (Exception exception) when (IsFileSystemException(exception) || exception is ObjectDisposedException)
        {
            ReportStorageFailure(exception);
        }
    }

    private async Task WriteIncidentAsync(Incident incident)
    {
        var report = new
        {
            reportType = "FTX1Control CAT incident",
            reason = incident.Reason,
            triggeredAtUtc = incident.TriggeredAtUtc,
            triggeredAtMonotonicMilliseconds = incident.TriggeredAtMonotonicMilliseconds,
            eventsOmitted = incident.EventsOmitted,
            events = incident.Events
        };
        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions(JsonOptions) { WriteIndented = true });
        var name = $"CAT-incident-{incident.TriggeredAtUtc:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}.json";
        var preferredFolder = incident.ContinuousFolder;
        var candidates = new List<(string Base, string Incidents)>();
        if (preferredFolder is not null)
        {
            candidates.Add((preferredFolder, Path.Combine(preferredFolder, "Incidents")));
        }
        var defaultIncidentFolder = Path.Combine(_defaultLogsFolder, "Incidents");
        if (!candidates.Any(candidate => string.Equals(candidate.Incidents, defaultIncidentFolder,
            StringComparison.OrdinalIgnoreCase)))
        {
            candidates.Add((_defaultLogsFolder, defaultIncidentFolder));
        }

        Exception? lastError = null;
        foreach (var candidate in candidates)
        {
            try
            {
                if (preferredFolder is not null
                    && string.Equals(candidate.Base, preferredFolder, StringComparison.OrdinalIgnoreCase)
                    && !Directory.Exists(candidate.Base))
                {
                    throw new DirectoryNotFoundException($"The configured CAT log folder is unavailable: {candidate.Base}");
                }
                Directory.CreateDirectory(candidate.Incidents);
                if (!string.Equals(candidate.Base, _defaultLogsFolder, StringComparison.OrdinalIgnoreCase))
                {
                    RegisterContinuousFolder(candidate.Base);
                }
                var path = Path.Combine(candidate.Incidents, name);
                await using var stream = _openWrite(path);
                var bytes = Encoding.UTF8.GetBytes(json);
                await stream.WriteAsync(bytes);
                await stream.FlushAsync();
                EnforceStorageBudget(preferredFolder, path);
                return;
            }
            catch (Exception exception) when (IsFileSystemException(exception) || exception is ObjectDisposedException)
            {
                lastError = exception;
            }
        }

        if (lastError is not null)
        {
            ReportStorageFailure(lastError);
        }
    }

    private void FinalizeExpiredIncident()
    {
        lock (_ringSync)
        {
            if (_activeIncident is { } incident
                && _clock.Elapsed.TotalMilliseconds >= incident.DeadlineMonotonicMilliseconds)
            {
                _readyIncidents.Enqueue(incident);
                _activeIncident = null;
            }
        }
    }

    private void FinalizeActiveIncident()
    {
        lock (_ringSync)
        {
            if (_activeIncident is { } incident)
            {
                _readyIncidents.Enqueue(incident);
                _activeIncident = null;
            }
        }
    }

    private void EnforceStorageBudget(string? continuousFolder, string? protectedPath)
    {
        LoadKnownFolders();
        var files = new List<(string Path, long Length, DateTime LastWriteUtc, bool IsIncident, bool Protected)>();
        var folders = _knownContinuousFolders
            .Concat(new[] { continuousFolder, _defaultLogsFolder })
            .Where(folder => folder is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase);
        foreach (var folder in folders)
        {
            try
            {
                if (!Directory.Exists(folder))
                {
                    continue;
                }

                foreach (var path in Directory.EnumerateFiles(folder!, "CAT-session-*.jsonl"))
                {
                    var info = new FileInfo(path);
                    var protectedFile = string.Equals(path, protectedPath, StringComparison.OrdinalIgnoreCase)
                        || IsActiveFile(path);
                    files.Add((path, info.Length, info.LastWriteTimeUtc, false, protectedFile));
                }
                var incidentFolder = Path.Combine(folder!, "Incidents");
                if (!Directory.Exists(incidentFolder))
                {
                    continue;
                }
                foreach (var path in Directory.EnumerateFiles(incidentFolder, "CAT-incident-*.json"))
                {
                    var info = new FileInfo(path);
                    var protectedFile = string.Equals(path, protectedPath, StringComparison.OrdinalIgnoreCase);
                    files.Add((path, info.Length, info.LastWriteTimeUtc, true, protectedFile));
                }
            }
            catch (Exception exception) when (IsFileSystemException(exception))
            {
                ReportStorageFailure(exception);
            }
        }

        long total = files.Sum(file => file.Length);
        foreach (var file in files.Where(file => !file.Protected)
            .OrderBy(file => file.IsIncident).ThenBy(file => file.LastWriteUtc))
        {
            if (total <= _maxTotalBytes)
            {
                break;
            }
            try
            {
                File.Delete(file.Path);
                total -= file.Length;
            }
            catch (Exception exception) when (IsFileSystemException(exception))
            {
                ReportStorageFailure(exception);
            }
        }
    }

    private void RegisterContinuousFolder(string folder)
    {
        LoadKnownFolders();
        if (!_knownContinuousFolders.Add(Path.GetFullPath(folder)))
        {
            return;
        }

        try
        {
            Directory.CreateDirectory(_defaultLogsFolder);
            var temporaryPath = $"{_knownFoldersPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                File.WriteAllLines(temporaryPath, _knownContinuousFolders);
                File.Move(temporaryPath, _knownFoldersPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporaryPath))
                {
                    File.Delete(temporaryPath);
                }
            }
        }
        catch (Exception exception) when (IsFileSystemException(exception))
        {
            ReportStorageFailure(exception);
        }
    }

    private void LoadKnownFolders()
    {
        if (_knownContinuousFolders.Count > 0 || !File.Exists(_knownFoldersPath))
        {
            return;
        }

        try
        {
            foreach (var folder in File.ReadLines(_knownFoldersPath))
            {
                if (Path.IsPathFullyQualified(folder))
                {
                    _knownContinuousFolders.Add(Path.GetFullPath(folder));
                }
            }
        }
        catch (Exception exception) when (IsFileSystemException(exception))
        {
            ReportStorageFailure(exception);
        }
    }

    private bool IsActiveFile(string path) =>
        _continuousWriter is { } writer && string.Equals(writer.Path, path, StringComparison.OrdinalIgnoreCase);

    private void ReportStorageFailure(Exception exception)
    {
        if (Interlocked.Exchange(ref _storageFailureReported, 1) == 0)
        {
            StorageError?.Invoke(exception);
        }
    }

    private static bool IsFileSystemException(Exception exception) =>
        exception is IOException or UnauthorizedAccessException or System.Security.SecurityException
            or ArgumentException or NotSupportedException;

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _routineEvents.Writer.TryComplete();
        _criticalEvents.Writer.TryComplete();
        Interlocked.Exchange(ref _stopping, 1);
        _writerTask.GetAwaiter().GetResult();
    }

    private sealed class Scope(Action dispose) : IDisposable
    {
        private Action? _dispose = dispose;
        public void Dispose() => Interlocked.Exchange(ref _dispose, null)?.Invoke();
    }
}
