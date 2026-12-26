using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed record SsbDetectionAnalysisSnapshot(
    long AnalysisId,
    long? BaseAnalysisId,
    long? TemporalAnalysisId,
    int TemporalWindowsAnalyzed,
    DateTime AnalysisUtc,
    long MonotonicTicks,
    long SettingsRevision,
    SsbMode Mode,
    int Sensitivity,
    bool BaseDiagnosticsChanged,
    bool TemporalDiagnosticsChanged,
    SsbFrameIdentity? BaseFrame,
    IReadOnlyList<SsbFrameIdentity> TemporalFrames,
    IReadOnlyList<SsbDetection> Detections,
    IReadOnlyList<SsbDetection> BaseDetections,
    SsbDiagnosticProfile? DiagnosticProfile,
    SsbTemporalDiagnosticsSnapshot TemporalStatistics);

internal sealed class SsbDetectionWorker : IDisposable
{
    private readonly object _gate = new();
    private readonly SsbFrameIdentityTracker _identityTracker = new();
    private readonly SsbSignalDetector _detector = new();
    private readonly SsbTemporalAnalyzer _temporalAnalyzer = new();
    private SsbConfidenceEstimator _confidenceEstimator = new();
    private const int TemporalHistoryCapacity = 201;
    private const int PublicationQueueCapacity = 128;
    private readonly TemporalInput[] _temporalHistory = new TemporalInput[TemporalHistoryCapacity];
    private long _temporalWriteSequence;
    private long _temporalReadSequence;
    private int _temporalHistoryCount;
    private FtxSpectrumFrame? _pending;
    private SsbFrameIdentity? _pendingIdentity;
    private DateTime _pendingReceivedUtc;
    private IReadOnlyList<SsbDetection> _snapshot = Array.Empty<SsbDetection>();
    private IReadOnlyList<SsbDetection> _legacySnapshot = Array.Empty<SsbDetection>();
    private HarmonicAnalysisSettings _harmonicSettings = new() { Enabled = false };
    private HarmonicCarrierEstimator? _harmonic;
    private FtxSpectrumFrame? _harmonicInput;
    private long _harmonicInputTime;
    private long _harmonicEpoch;
    private long _harmonicStreamEpoch;
    private long _nextInterimHarmonicSample;
    private long _nextHarmonicExpiry = long.MaxValue;
    private long _nextHarmonicTrace;
    private static readonly bool TraceHarmonics = Environment.GetEnvironmentVariable("FTX1_HCE_TRACE") == "1";
    private bool _harmonicInputIsSdrConnect;
    private IReadOnlyList<SsbDetection> _combinedTracks = Array.Empty<SsbDetection>();
    private SsbDiagnosticProfile? _profile;
    private SsbTemporalDiagnosticsSnapshot? _temporalStatistics;
    private SsbDetectorOptions _options = new();
    private bool _diagnostics;
    private (uint Stream, uint Rate, ushort Fft, int Bins)? _geometry;
    private SsbMode? _mode;
    private bool _enabled;
    private bool _transmitting;
    private bool _hasFreshAnalysis;
    private bool _running;
    private bool _disposed;
    private bool _faulted;
    private int _sensitivity = 50;
    private int _timeoutMilliseconds = 2000;
    private int _resultsDelaySeconds;
    private long _resultsDelayStartedTimestamp;
    private long _lastFrameTimestamp;
    private long _generation;
    private long _workerGeneration = -1;
    private long _settingsRevision;
    private long _temporalOverloadFrames;
    private int _maximumTemporalQueueLength;
    private long _staleResults;
    private ulong _centerFrequencyHz;
    private long _temporalGeneration;
    private long _workerTemporalGeneration = -1;
    private long _nextTemporalEnqueueTimestamp;
    private bool _forceTemporalFrame = true;
    private long _appliedSettingsRevision = -1;
    private long _baseAnalysisTicks;
    private long _maximumBaseAnalysisTicks;
    private long _baseAnalyses;
    private long _analysisSequence;
    private long _baseAnalysisSequence;
    private long _temporalAnalysisSequence;
    private long _baseProcessCalls;
    private DateTime? _firstProcessedUtc;
    private DateTime? _lastProcessedUtc;
    private IReadOnlyList<SsbCandidateDiagnostics> _lastPublishedBaseCandidates = Array.Empty<SsbCandidateDiagnostics>();
    private SsbTemporalDiagnosticsSnapshot? _lastPublishedTemporalDiagnostics;
    private long _lastPublishedDiagnosticSettingsRevision = -1;
    private bool _temporalRunning;
    private long _temporalAppliedSettingsRevision = -1;
    private long _maskRevision;
    private long _temporalAppliedMaskRevision = -1;
    private IReadOnlyList<SsbNarrowbandMask>? _pendingAnalysisMasks;
    private DateTime _lastMaskBatchUtc;
    private BaseResult? _baseResult;
    private TemporalResult? _temporalResult;
    private long _baseOverloadFrames;
    private int _maximumBaseQueueLength;
    private long _baseWaitTicks;
    private long _maximumBaseWaitTicks;
    private long _baseFramesProcessed;
    private long _temporalWaitTicks;
    private long _maximumTemporalWaitTicks;
    private long _temporalFramesProcessed;
    private int _unpublishedTemporalWindows;
    private long _pendingWindowsGeneration = -1;
    private long _pendingWindowsTemporalGeneration = -1;
    private long _pendingWindowsRevision = -1;
    private readonly Queue<(SsbDetectionAnalysisSnapshot Snapshot, long Generation, long TemporalGeneration)>
        _notifications = new();
    private bool _notifying;
    private readonly Queue<PublicationRequest> _publications = new();
    private bool _publishing;
    private long _publishedGeneration = -1;
    private long _publicationOverloadResults;
    private long _reportedPublicationOverloads;

    private readonly record struct TemporalInput(long Sequence, SsbTemporalFrame Frame);

    private readonly record struct HarmonicSample(
        HarmonicCarrierEstimator? Engine, HarmonicAnalysisSettings Settings, FtxSpectrumFrame? Input,
        long InputTime, bool IsSdrConnect, long Epoch);

    private sealed record BaseResult(
        long Generation, long TemporalGeneration, long SettingsRevision,
        IReadOnlyList<SsbDetection> Detections, IReadOnlyList<SsbNarrowbandMask> Masks,
        IReadOnlyList<SsbNarrowbandMask> AnalysisMasks,
        Func<double, double, bool>? StationaryFilter, SsbDiagnosticProfile? Profile,
        long MaskRevision, DateTime ReceivedUtc, IReadOnlyList<SsbDetection> RecoveryEdges);

    private sealed record TemporalResult(
        long Generation, long TemporalGeneration, long SettingsRevision, long MaskRevision,
        IReadOnlyList<SsbDetection> Detections, IReadOnlyList<SsbDetection> MatchingDetections,
        SsbTemporalDiagnosticsSnapshot Statistics);

    private sealed record PublicationRequest(
        BaseResult Base, TemporalResult? Temporal,
        SsbDetectorOptions Options, SsbMode Mode, int Sensitivity, bool Diagnostics,
        SsbTemporalDiagnosticsSnapshot Statistics, bool Analyzed, SsbFrameIdentity? Identity,
        int Windows, DateTime Now);

    internal event Action<SsbDetectionAnalysisSnapshot>? AnalysisCompleted;
    internal event Action? HarmonicPresentationChanged;
    internal HarmonicSpectrumReader? HarmonicSpectrumReader { private get; init; }

    internal void ConfigureHarmonics(HarmonicAnalysisSettings settings)
    {
        lock (_gate)
        {
            if (_disposed || _harmonicSettings == settings)
                return;
            var previous = _harmonicSettings;
            _harmonicSettings = settings;
            if (previous.EvidenceSettings != settings.EvidenceSettings)
                ClearHarmonicInputLocked();
            else if ((previous with { CorrectCarrier = settings.CorrectCarrier }) == settings)
                ReprojectHarmonicsLocked();
            else
            {
                // A new validity or speech policy needs a fresh projection by the estimator.
                SetHarmonicOutputLocked(_legacySnapshot);
                if (_profile?.HarmonicResults is not null)
                    _profile = WithoutHarmonicDiagnostics(_profile);
            }
        }
    }

    private void ClearHarmonicInputLocked()
    {
        _harmonicEpoch++;
        _harmonicInput = null;
        _harmonic = null;
        _nextInterimHarmonicSample = 0;
        SetHarmonicOutputLocked(_legacySnapshot);
        if (_profile?.HarmonicResults is not null)
            _profile = WithoutHarmonicDiagnostics(_profile);
    }

    // Re-select from cached evidence; settings changes never wait for the next FFT.
    private void ReprojectHarmonicsLocked()
    {
        if (!_harmonicSettings.Enabled)
            return;
        var now = HarmonicCarrierEstimator.TimeTicks();
        var output = _snapshot.Select(detection =>
        {
            var standard = detection.StandardCarrier(_options.CarrierOffsetHz);
            var estimate = detection.HarmonicEstimate;
            var validUntil = detection.HarmonicValidUntilTicks;
            if (validUntil != 0 && now > validUntil)
            {
                estimate = new(null, HarmonicLockState.Fallback, 0, HarmonicReason.HoldExpired,
                    estimate!.Value.SpectrumSource, estimate.Value.BinSpacingHz);
                validUntil = 0;
            }
            var harmonic = estimate?.CarrierHz;
            var useHarmonic = _harmonicSettings.CorrectCarrier && validUntil != 0
                && harmonic.HasValue && Math.Abs(harmonic.Value - standard) <= _harmonicSettings.SearchRadiusHz;
            return detection with
            {
                FrequencyHz = SsbSignalDetector.RoundAbsoluteFrequency(
                    useHarmonic ? harmonic.GetValueOrDefault() : standard, _options.FrequencyRasterHz),
                StandardCarrierBeforeRasterHz = standard,
                CarrierSource = useHarmonic ? SsbCarrierSource.Harmonic : SsbCarrierSource.Standard,
                HarmonicEstimate = estimate,
                HarmonicValidUntilTicks = validUntil
            };
        });
        if (_options.LimitToIaruRegion1SsbRanges)
            output = output.Where(detection => !IaruRegion1BandPlan.IsOutsideSsbEmissionRanges(detection));
        SetHarmonicOutputLocked(Array.AsReadOnly(output.ToArray()));
        if (_profile?.HarmonicResults is not null)
            _profile = WithoutHarmonicDiagnostics(_profile);
    }

    private void SetHarmonicOutputLocked(IReadOnlyList<SsbDetection> output)
    {
        _snapshot = output;
        _nextHarmonicExpiry = long.MaxValue;
        foreach (var detection in output)
            if (detection.HarmonicValidUntilTicks != 0)
                _nextHarmonicExpiry = Math.Min(_nextHarmonicExpiry, detection.HarmonicValidUntilTicks);
    }

    private IReadOnlyList<SsbDetection> CurrentOutputLocked()
    {
        if (_nextHarmonicExpiry != long.MaxValue && HarmonicCarrierEstimator.TimeTicks() > _nextHarmonicExpiry)
            ReprojectHarmonicsLocked();
        return _snapshot;
    }

    private static bool SameCarrierPresentation(IReadOnlyList<SsbDetection> previous, IReadOnlyList<SsbDetection> next)
    {
        if (previous.Count != next.Count)
            return false;
        for (var i = 0; i < next.Count; i++)
            if (previous[i].CarrierSource != next[i].CarrierSource || previous[i].FrequencyHz != next[i].FrequencyHz
                || previous[i].SelectedCarrierBeforeRasterHz != next[i].SelectedCarrierBeforeRasterHz)
                return false;
        return true;
    }

    private void TraceHarmonicOutputLocked()
    {
        if (!TraceHarmonics || !_harmonicSettings.Enabled || _legacySnapshot.Count == 0)
            return;
        var now = HarmonicCarrierEstimator.TimeTicks();
        if (now < _nextHarmonicTrace)
            return;
        _nextHarmonicTrace = now + 10 * TimeSpan.TicksPerSecond;
        var selected = _snapshot.Count(d => d.CarrierSource == SsbCarrierSource.Harmonic);
        var reasons = _snapshot.Where(d => d.CarrierSource == SsbCarrierSource.Standard)
            .GroupBy(d => d.HarmonicValidUntilTicks != 0 && !_harmonicSettings.CorrectCarrier
                ? "CorrectionDisabled" : d.HarmonicEstimate?.Reason.ToString() ?? "NoEstimate")
            .Select(group => $"{group.Key}={group.Count()}");
        Trace.TraceInformation($"SSB HCE: selected {selected}/{_legacySnapshot.Count}; "
            + $"speech rejected={_legacySnapshot.Count - _snapshot.Count}; standard: {string.Join(", ", reasons)}");
    }

    // Called with _gate held. The publisher owns the estimator; no caller on
    // the UI/SDR input threads waits for DSP when it needs to reset that state.
    private HarmonicSample CurrentHarmonicSample() => new(_harmonic, _harmonicSettings,
        _harmonicInput, _harmonicInputTime, _harmonicInputIsSdrConnect, _harmonicEpoch);

    public void Configure(bool enabled, SsbMode? mode, int sensitivity, bool transmitting,
        int timeoutMilliseconds, int resultsDelaySeconds = 0)
    {
        if (resultsDelaySeconds is < 0 or > 10)
            throw new ArgumentOutOfRangeException(nameof(resultsDelaySeconds));
        lock (_gate)
        {
            if (_disposed || (_enabled == enabled && _mode == mode
                && _sensitivity == sensitivity && _transmitting == transmitting
                && _timeoutMilliseconds == timeoutMilliseconds
                && _resultsDelaySeconds == resultsDelaySeconds))
                return;
            var detectorConfigurationChanged = _enabled != enabled || _mode != mode;
            var transmitChanged = _transmitting != transmitting;
            var resultsDelayChanged = _resultsDelaySeconds != resultsDelaySeconds;
            _enabled = enabled;
            _mode = mode;
            _sensitivity = sensitivity;
            _transmitting = transmitting;
            _timeoutMilliseconds = timeoutMilliseconds;
            _resultsDelaySeconds = resultsDelaySeconds;
            _settingsRevision++;
            if (detectorConfigurationChanged || resultsDelayChanged)
            {
                _resultsDelayStartedTimestamp = 0;
                if (resultsDelayChanged && !detectorConfigurationChanged)
                {
                    _snapshot = [];
                    _legacySnapshot = [];
                    _profile = null;
                    _hasFreshAnalysis = false;
                }
            }
            if (transmitChanged)
            {
                ClearHarmonicInputLocked();
                _temporalGeneration++;
                _pending = null;
                ClearTemporalHistoryLocked();
                _hasFreshAnalysis = false;
                _profile = null;
                _temporalStatistics = null;
                if (!_transmitting)
                    _resultsDelayStartedTimestamp = 0;
            }

            if (detectorConfigurationChanged)
            {
                ClearHarmonicInputLocked();
                _generation++;
                _temporalGeneration++;
                _pending = null;
                ClearTemporalHistoryLocked();
                _snapshot = [];
                _legacySnapshot = [];
                _profile = null;
                _geometry = null;
                _lastFrameTimestamp = 0;
                _hasFreshAnalysis = false;
                _faulted = false;
                _centerFrequencyHz = 0;
            }
            StartWorker();
        }
    }

    public void ConfigureDetector(SsbDetectorOptions options, bool diagnostics)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            if (_options != options)
            {
                var temporalSamplingChanged = _options.Temporal.Mode != options.Temporal.Mode
                    || _options.Temporal.SampleRateHz != options.Temporal.SampleRateHz;
                if ((_options.Temporal.Mode == SsbTemporalMode.Disabled)
                    != (options.Temporal.Mode == SsbTemporalMode.Disabled))
                {
                    _temporalGeneration++;
                    ClearTemporalHistoryLocked();
                    _temporalStatistics = null;
                }
                _options = options;
                if (temporalSamplingChanged)
                {
                    _nextTemporalEnqueueTimestamp = 0;
                    _forceTemporalFrame = true;
                }
                _faulted = false;
                _settingsRevision++;
                _profile = null;
                var previousOutput = _harmonicSettings.Enabled ? _legacySnapshot : _snapshot;
                var updatedSnapshot = previousOutput.Select(detection =>
                {
                    var standard = detection.StandardCarrier(options.CarrierOffsetHz);
                    return detection with
                    {
                        FrequencyHz = SsbSignalDetector.RoundAbsoluteFrequency(standard, options.FrequencyRasterHz),
                        StandardCarrierBeforeRasterHz = standard
                    };
                });
                if (options.LimitToIaruRegion1SsbRanges)
                    updatedSnapshot = updatedSnapshot.Where(detection =>
                        !IaruRegion1BandPlan.IsOutsideSsbEmissionRanges(detection));
                _legacySnapshot = Array.AsReadOnly(updatedSnapshot.ToArray());
                if (_harmonicSettings.Enabled)
                    ReprojectHarmonicsLocked();
                else
                    SetHarmonicOutputLocked(_legacySnapshot);
            }
            if (_diagnostics != diagnostics)
            {
                _diagnostics = diagnostics;
                _settingsRevision++;
                _profile = null;
            }
            StartWorker();
        }
    }

    public void Submit(FtxSpectrumFrame frame)
        => SubmitIdentified(frame, _identityTracker.Observe(frame));

    internal void SubmitIdentified(FtxSpectrumFrame frame, SsbFrameIdentity identity)
        => SubmitIdentified(frame, identity, DateTime.UtcNow, forceTemporalSample: false);

    internal void SubmitIdentified(FtxSpectrumFrame frame, SsbFrameIdentity identity,
        DateTime receivedUtc, bool forceTemporalSample = false, bool fromSdrConnect = false)
    {
        lock (_gate)
        {
            if (_disposed || _faulted || !_enabled || _transmitting || _mode is null)
                return;
            if (!frame.FrequencyTrusted || frame.CenterFrequencyHz == 0)
            {
                if (_harmonicInput is not null)
                    ClearHarmonicInputLocked();
                _pending = null;
                ClearTemporalHistoryLocked();
                AddTemporalHistoryLocked(frame with
                {
                    FrequencyTrusted = false,
                    SpectrumData = (byte[])frame.SpectrumData.Clone()
                }, receivedUtc, identity);
                _nextTemporalEnqueueTimestamp = 0;
                _forceTemporalFrame = true;
                StartWorker();
                return;
            }
            var geometry = (frame.StreamId, frame.SampleRateHz, frame.FftSize, frame.SpectrumData.Length);
            var now = Stopwatch.GetTimestamp();
            var forceTemporalFrame = _forceTemporalFrame;
            if (_geometry != geometry || (frame.Flags & 0x0006) != 0 || (_lastFrameTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalMilliseconds > _timeoutMilliseconds))
            {
                ClearHarmonicInputLocked();
                _geometry = geometry;
                _generation++;
                _temporalGeneration++;
                _pending = null;
                ClearTemporalHistoryLocked();
                _snapshot = [];
                _legacySnapshot = [];
                _profile = null;
                _temporalStatistics = null;
                _hasFreshAnalysis = false;
                _resultsDelayStartedTimestamp = now;
                forceTemporalFrame = true;
            }
            else if (frame.CenterFrequencyHz != 0 && _centerFrequencyHz != 0
                && _centerFrequencyHz != frame.CenterFrequencyHz)
            {
                ClearHarmonicInputLocked();
                _settingsRevision++;
                _temporalGeneration++;
                _pending = null;
                ClearTemporalHistoryLocked();
                _profile = null;
                _temporalStatistics = null;
                _hasFreshAnalysis = false;
                _resultsDelayStartedTimestamp = now;
                forceTemporalFrame = true;
            }
            if (_resultsDelayStartedTimestamp == 0)
                _resultsDelayStartedTimestamp = now;
            if (frame.CenterFrequencyHz != 0)
                _centerFrequencyHz = frame.CenterFrequencyHz;
            _lastFrameTimestamp = now;
            var owned = frame with { SpectrumData = (byte[])frame.SpectrumData.Clone() };
            if (_harmonicSettings.Enabled)
            {
                if (_harmonicInput is { } previous && (_harmonicStreamEpoch != identity.StreamEpoch
                    || _harmonicInputIsSdrConnect != fromSdrConnect
                    || previous.HasSdrConnectIqFft != owned.HasSdrConnectIqFft
                    || (!fromSdrConnect && owned.TimestampUs != 0 && owned.TimestampUs < previous.TimestampUs)))
                    ClearHarmonicInputLocked();
                _harmonicInput = owned;
                _harmonicInputTime = Stopwatch.GetElapsedTime(0, now).Ticks;
                _harmonicInputIsSdrConnect = fromSdrConnect;
                _harmonicStreamEpoch = identity.StreamEpoch;
            }
            if (_options.Temporal.Mode != SsbTemporalMode.Disabled
                && (forceTemporalSample || forceTemporalFrame || _nextTemporalEnqueueTimestamp == 0
                    || now >= _nextTemporalEnqueueTimestamp))
            {
                AddTemporalHistoryLocked(owned, receivedUtc, identity);
                var intervalTicks = Math.Max(1, Stopwatch.Frequency / _options.Temporal.SampleRateHz);
                if (forceTemporalSample || forceTemporalFrame || _nextTemporalEnqueueTimestamp == 0)
                    _nextTemporalEnqueueTimestamp = now + intervalTicks;
                else
                {
                    do
                        _nextTemporalEnqueueTimestamp += intervalTicks;
                    while (_nextTemporalEnqueueTimestamp <= now);
                }
                _forceTemporalFrame = false;
            }
            if (_pending is not null)
                _baseOverloadFrames++;
            _pending = owned;
            _pendingIdentity = identity;
            _pendingReceivedUtc = receivedUtc;
            _maximumBaseQueueLength = 1;
            StartWorker();
        }
    }

    private void ClearTemporalHistoryLocked()
    {
        Array.Clear(_temporalHistory, 0, _temporalHistory.Length);
        _temporalHistoryCount = 0;
        _temporalReadSequence = _temporalWriteSequence;
    }

    private void AddTemporalHistoryLocked(FtxSpectrumFrame frame, DateTime receivedUtc,
        SsbFrameIdentity identity)
    {
        var sequence = _temporalWriteSequence++;
        _temporalHistory[(int)(sequence % TemporalHistoryCapacity)] = new TemporalInput(sequence,
            new SsbTemporalFrame(receivedUtc, frame) { Identity = identity });
        _temporalHistoryCount = Math.Min(TemporalHistoryCapacity, _temporalHistoryCount + 1);
        _maximumTemporalQueueLength = Math.Max(_maximumTemporalQueueLength,
            (int)Math.Min(int.MaxValue, PendingTemporalCountLocked));
    }

    private long PendingTemporalCountLocked =>
        Math.Max(0, _temporalWriteSequence - _temporalReadSequence);

    private SsbTemporalFrame[] SnapshotTemporalHistoryLocked()
    {
        var result = new List<SsbTemporalFrame>(_temporalHistoryCount);
        var firstSequence = _temporalWriteSequence - _temporalHistoryCount;
        for (var sequence = firstSequence; sequence < _temporalWriteSequence; sequence++)
        {
            var input = _temporalHistory[(int)(sequence % TemporalHistoryCapacity)];
            if (input.Sequence == sequence)
                result.Add(input.Frame);
        }
        return result.ToArray();
    }

    public SsbDiagnosticProfile? GetProfile()
    {
        lock (_gate)
            return !_transmitting && _hasFreshAnalysis && _diagnostics && _lastFrameTimestamp != 0
                && ResultsDelayElapsed()
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds
                ? _profile : null;
    }

    internal SsbTemporalDiagnosticsSnapshot? GetTemporalStatistics()
    {
        lock (_gate)
            return _temporalStatistics is { } stats ? AddWorkerStatistics(stats) : null;
    }

    public IReadOnlyList<SsbDetection> GetSnapshot()
    {
        lock (_gate)
            return !_transmitting && _hasFreshAnalysis && _lastFrameTimestamp != 0
                && ResultsDelayElapsed()
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds
                ? CurrentOutputLocked() : Array.Empty<SsbDetection>();
    }

    internal bool TryGetCurrentSnapshot(out IReadOnlyList<SsbDetection> snapshot)
    {
        lock (_gate)
        {
            var current = !_transmitting && _enabled && _hasFreshAnalysis && _lastFrameTimestamp != 0
                && ResultsDelayElapsed()
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds;
            snapshot = current ? CurrentOutputLocked() : Array.Empty<SsbDetection>();
            return current;
        }
    }

    private bool ResultsDelayElapsed() =>
        _resultsDelaySeconds == 0
        || _resultsDelayStartedTimestamp != 0
            && Stopwatch.GetElapsedTime(_resultsDelayStartedTimestamp).TotalSeconds >= _resultsDelaySeconds;

    public long? FindNext(long frequencyHz, bool seekRight, char? mode)
    {
        int raster;
        lock (_gate) raster = _options.FrequencyRasterHz;
        return FindNext(GetSnapshot(), frequencyHz, seekRight, mode, raster);
    }

    internal static long? FindNext(IReadOnlyList<SsbDetection> detections, long frequencyHz,
        bool seekRight, char? mode, int raster)
    {
        var snapshot = detections.Where(detection => mode switch
        {
            '1' => detection.Mode == SsbMode.Lsb,
            '2' => detection.Mode == SsbMode.Usb,
            _ => true
        }).ToArray();
        var current = snapshot.OrderBy(d => Math.Abs((double)d.FrequencyHz - frequencyHz))
            .ThenBy(d => d.FrequencyHz).FirstOrDefault();
        var currentFrequency = current is not null
            && Math.Abs((double)current.FrequencyHz - frequencyHz) <= raster / 2d
                ? (long?)current.FrequencyHz : null;
        SsbDetection? best = null;
        var targets = new HashSet<long>();
        foreach (var detection in snapshot)
        {
            if (!targets.Add(detection.FrequencyHz) || detection.FrequencyHz == currentFrequency)
                continue;
            var distance = seekRight
                ? (double)detection.FrequencyHz - frequencyHz
                : frequencyHz - (double)detection.FrequencyHz;
            if (distance <= 0)
                continue;
            if (seekRight)
            {
                if (best is null || detection.FrequencyHz < best.FrequencyHz)
                    best = detection;
            }
            else if (best is null || detection.FrequencyHz > best.FrequencyHz)
            {
                best = detection;
            }
        }
        return best?.FrequencyHz;
    }

    public SsbDetection? FindNearest(long frequencyHz)
    {
        SsbDetection? nearest = null;
        var distance = double.PositiveInfinity;
        foreach (var detection in GetSnapshot())
        {
            var candidateDistance = Math.Abs((double)detection.FrequencyHz - frequencyHz);
            if (candidateDistance < distance)
            {
                nearest = detection;
                distance = candidateDistance;
            }
        }
        return nearest;
    }

    private void StartWorker()
    {
        if (_disposed || _faulted || !_enabled || _transmitting || _mode is null)
            return;
        if (!_running && (_pending is not null || _appliedSettingsRevision != _settingsRevision))
        {
            _running = true;
            _ = Task.Run(ProcessPending);
        }
        if (!_temporalRunning && (PendingTemporalCountLocked > 0
            || _temporalAppliedSettingsRevision != _settingsRevision
            || _temporalAppliedMaskRevision != _maskRevision || _pendingAnalysisMasks is not null))
        {
            _temporalRunning = true;
            _ = Task.Run(ProcessTemporalPending);
        }
    }

    private void ProcessPending()
    {
        while (true)
        {
            FtxSpectrumFrame? frame;
            SsbFrameIdentity? identity;
            DateTime receivedUtc;
            SsbMode mode;
            int sensitivity;
            long generation, temporalGeneration, revision;
            SsbDetectorOptions options;
            bool diagnostics;
            lock (_gate)
            {
                if (_disposed || _faulted || !_enabled || _transmitting || _mode is not { } currentMode
                    || (_pending is null && _appliedSettingsRevision == _settingsRevision))
                {
                    _running = false;
                    return;
                }
                frame = _pending;
                identity = _pendingIdentity;
                receivedUtc = frame is null ? DateTime.UtcNow : _pendingReceivedUtc;
                _pending = null;
                _pendingIdentity = null;
                mode = currentMode;
                sensitivity = _sensitivity;
                generation = _generation;
                temporalGeneration = _temporalGeneration;
                revision = _settingsRevision;
                options = _options;
                diagnostics = _diagnostics;
            }
            ProcessBase(frame, identity, receivedUtc, mode, sensitivity, generation,
                temporalGeneration, revision, options, diagnostics);
        }
    }

    private void ProcessFrame(FtxSpectrumFrame frame, SsbMode mode, int sensitivity, long generation,
        long settingsRevision, SsbDetectorOptions options, bool diagnostics)
    {
        long temporalGeneration;
        lock (_gate)
        {
            if (!IsCurrent(generation, _temporalGeneration, settingsRevision))
                return;
            temporalGeneration = _temporalGeneration;
        }
        ProcessBase(frame, _identityTracker.Observe(frame), DateTime.UtcNow, mode, sensitivity,
            generation, temporalGeneration, settingsRevision, options, diagnostics);
    }

    private void ProcessBase(FtxSpectrumFrame? frame, SsbFrameIdentity? identity, DateTime receivedUtc,
        SsbMode mode, int sensitivity, long generation, long temporalGeneration, long revision,
        SsbDetectorOptions options, bool diagnostics)
    {
        if (_workerGeneration != generation)
        {
            _detector.Reset();
            _workerGeneration = generation;
        }
        var before = _detector.CaptureState();
        try
        {
            _detector.ConfigureOutput(options, DateTime.UtcNow);
            var analyzed = false;
            long elapsed = 0;
            long wait = 0;
            if (frame is not null)
            {
                wait = Math.Max(0, (DateTime.UtcNow - receivedUtc).Ticks);
                var started = Stopwatch.GetTimestamp();
                analyzed = _detector.Process(frame.Value, mode, sensitivity, receivedUtc, options, diagnostics);
                elapsed = Stopwatch.GetTimestamp() - started;
            }
            var detections = FilterDetections(_detector.GetSnapshot(), options);
            var masks = Array.AsReadOnly(_detector.GetNarrowbandMasks().ToArray());
            var analysisMasksForFrame = frame is { } spectrum
                ? EffectiveMasks(masks, spectrum.FirstBinCenterHz, spectrum.BinSpacingHz, spectrum.SpectrumData.Length)
                : null;
            if (frame is null && !before.NarrowbandMasks.SequenceEqual(masks) && before.History.Count > 0)
            {
                var latest = before.History[^1];
                var spacing = (double)latest.Rate / latest.Fft;
                var firstCenter = latest.Center - (latest.Bins / 2) * spacing;
                analysisMasksForFrame = EffectiveMasks(masks, firstCenter, spacing, latest.Bins);
            }
            var filter = _detector.CreateStationaryEmissionFilter(options);
            var profile = diagnostics ? _detector.GetProfile() : null;
            if (profile?.Snapshot is { } source && source.Options != options)
                profile = null;
            bool stale;
            HarmonicSample? interim = null;
            IReadOnlyList<SsbDetection>? interimTracks = null;
            lock (_gate)
            {
                stale = !IsCurrent(generation, temporalGeneration, revision);
                if (stale)
                {
                    _staleResults++;
                }
                else
                {
                    if (frame is not null)
                    {
                        _baseWaitTicks += wait;
                        _maximumBaseWaitTicks = Math.Max(_maximumBaseWaitTicks, wait);
                        _baseFramesProcessed++;
                        _baseAnalysisTicks += elapsed;
                        _maximumBaseAnalysisTicks = Math.Max(_maximumBaseAnalysisTicks, elapsed);
                        _baseProcessCalls++;
                        if (analyzed) _baseAnalyses++;
                        _firstProcessedUtc ??= receivedUtc;
                        _lastProcessedUtc = receivedUtc;
                    }
                    if (_baseResult is not null && _baseResult.Generation != generation)
                    {
                        _temporalResult = null;
                    }
                    var currentMasks = analysisMasksForFrame ?? _baseResult?.AnalysisMasks ?? masks;
                    var changed = _baseResult is null || _baseResult.Generation != generation
                        || _baseResult.TemporalGeneration != temporalGeneration
                        || _baseResult.SettingsRevision != revision;
                    var analysisMasks = changed ? currentMasks : _baseResult!.AnalysisMasks;
                    var detectionsChanged = _baseResult is null
                        || !_baseResult.Detections.SequenceEqual(detections);
                    if (changed)
                    {
                        _maskRevision++;
                        _pendingAnalysisMasks = null;
                        _lastMaskBatchUtc = receivedUtc;
                    }
                    else if (frame is not null && (_pendingAnalysisMasks is not null
                        || receivedUtc - _lastMaskBatchUtc >= TimeSpan.FromSeconds(3)))
                    {
                        _pendingAnalysisMasks = MaskBoundsEqual(analysisMasks, currentMasks) ? null : currentMasks;
                    }
                    _baseResult = new BaseResult(generation, temporalGeneration, revision, detections,
                        masks, analysisMasks, filter, profile, _maskRevision, receivedUtc,
                        _detector.GetRecoveryEdges());
                    _appliedSettingsRevision = revision;
                    if (analyzed || changed || detectionsChanged || frame is null)
                        Publish(analyzed, identity, 0, receivedUtc);
                    else if (!_publishing && _harmonicSettings.Enabled && _harmonicInput is not null
                        && _legacySnapshot.Count > 0 && _harmonicInputTime >= _nextInterimHarmonicSample)
                    {
                        _publishing = true;
                        var interval = TimeSpan.TicksPerSecond / _harmonicSettings.AnalysesPerSecond;
                        _nextInterimHarmonicSample = _harmonicInputTime + interval / 2;
                        interim = CurrentHarmonicSample();
                        interimTracks = _legacySnapshot;
                    }
                    StartWorker();
                }
            }
            if (stale)
                _detector.RestoreDiagnosticState(before);
            if (interim is { } sample)
            {
                var harmonic = sample.Engine;
                var output = ApplyHarmonics(interimTracks!, sample, options, diagnostics,
                    ref harmonic, out var harmonicResults);
                var presentationChanged = false;
                lock (_gate)
                {
                    if (IsCurrent(generation, temporalGeneration, revision) && sample.Epoch == _harmonicEpoch)
                    {
                        _harmonic = harmonic;
                        if (sample.Settings == _harmonicSettings)
                        {
                            presentationChanged = !SameCarrierPresentation(_snapshot, output);
                            SetHarmonicOutputLocked(output);
                            _profile = WithHarmonicDiagnostics(_profile, harmonicResults);
                            TraceHarmonicOutputLocked();
                        }
                    }
                    if (_publications.Count == 0)
                        _publishing = false;
                    else
                        _ = Task.Run(ProcessPublications);
                }
                if (presentationChanged)
                    HarmonicPresentationChanged?.Invoke();
            }
        }
        catch (Exception exception)
        {
            _detector.RestoreDiagnosticState(before);
            FailWorker(exception, generation, temporalGeneration, revision);
        }
    }

    private void ProcessTemporalPending()
    {
        while (true)
        {
            SsbTemporalFrame? item = null;
            SsbTemporalFrame[]? resyncHistory = null;
            long processedInputs = 0;
            long waitTicks = 0;
            long maximumWaitTicks = 0;
            BaseResult baseResult;
            SsbMode mode;
            int sensitivity, timeout;
            long generation, temporalGeneration, revision;
            SsbDetectorOptions options;
            bool stale;
            lock (_gate)
            {
                var pendingCount = PendingTemporalCountLocked;
                if (_disposed || _faulted || !_enabled || _transmitting || _mode is not { } currentMode
                    || (pendingCount == 0 && _temporalAppliedSettingsRevision == _settingsRevision
                        && _temporalAppliedMaskRevision == _maskRevision && _pendingAnalysisMasks is null))
                {
                    _temporalRunning = false;
                    return;
                }
                if (_baseResult is not { } currentBase || currentBase.Generation != _generation
                    || currentBase.TemporalGeneration != _temporalGeneration
                    || currentBase.SettingsRevision != _settingsRevision)
                {
                    _temporalRunning = false;
                    return;
                }
                if (_pendingAnalysisMasks is { } pendingMasks)
                {
                    _maskRevision++;
                    _lastMaskBatchUtc = currentBase.ReceivedUtc;
                    currentBase = currentBase with { AnalysisMasks = pendingMasks, MaskRevision = _maskRevision };
                    _baseResult = currentBase;
                    _pendingAnalysisMasks = null;
                }
                if (pendingCount > 0)
                {
                    var now = DateTime.UtcNow;
                    var firstAvailable = Math.Max(_temporalReadSequence,
                        _temporalWriteSequence - TemporalHistoryCapacity);
                    var oldest = _temporalHistory[(int)(firstAvailable % TemporalHistoryCapacity)];
                    var latest = _temporalHistory[(int)((_temporalWriteSequence - 1)
                        % TemporalHistoryCapacity)];
                    var stepTicks = TimeSpan.FromMilliseconds(_options.Temporal.WindowMilliseconds
                        * (100 - _options.Temporal.OverlapPercent) / 100d).Ticks;
                    var needsResync = pendingCount > TemporalHistoryCapacity
                        || oldest.Sequence != firstAvailable
                        || latest.Frame.ReceivedUtc - oldest.Frame.ReceivedUtc
                            > TimeSpan.FromTicks(Math.Max(1, stepTicks * 2));
                    if (needsResync)
                    {
                        resyncHistory = SnapshotTemporalHistoryLocked();
                        processedInputs = pendingCount;
                        _temporalOverloadFrames += pendingCount;
                        _temporalReadSequence = _temporalWriteSequence;
                        var availableCount = _temporalWriteSequence - firstAvailable;
                        if (availableCount > 0)
                        {
                            long availableWaitTicks = 0;
                            for (var sequence = firstAvailable; sequence < _temporalWriteSequence; sequence++)
                            {
                                var input = _temporalHistory[(int)(sequence % TemporalHistoryCapacity)];
                                if (input.Sequence != sequence)
                                    continue;
                                var ageTicks = Math.Max(0, (now - input.Frame.ReceivedUtc).Ticks);
                                availableWaitTicks += ageTicks;
                                maximumWaitTicks = Math.Max(maximumWaitTicks, ageTicks);
                            }
                            waitTicks = availableWaitTicks * processedInputs / availableCount;
                        }
                    }
                    else
                    {
                        var input = _temporalHistory[(int)(_temporalReadSequence % TemporalHistoryCapacity)];
                        if (input.Sequence == _temporalReadSequence)
                        {
                            item = input.Frame;
                            _temporalReadSequence++;
                            processedInputs = 1;
                            waitTicks = Math.Max(0, (now - item.ReceivedUtc).Ticks);
                            maximumWaitTicks = waitTicks;
                        }
                        else
                        {
                            resyncHistory = SnapshotTemporalHistoryLocked();
                            processedInputs = pendingCount;
                            _temporalOverloadFrames += pendingCount;
                            _temporalReadSequence = _temporalWriteSequence;
                        }
                    }
                }
                mode = currentMode;
                sensitivity = _sensitivity;
                timeout = _timeoutMilliseconds;
                generation = _generation;
                temporalGeneration = _temporalGeneration;
                revision = _settingsRevision;
                options = _options;
                if (_pendingWindowsGeneration != generation || _pendingWindowsTemporalGeneration != temporalGeneration
                    || _pendingWindowsRevision != revision)
                {
                    _unpublishedTemporalWindows = 0;
                    _pendingWindowsGeneration = generation;
                    _pendingWindowsTemporalGeneration = temporalGeneration;
                    _pendingWindowsRevision = revision;
                }
                baseResult = currentBase;
            }
            try
            {
                if (_workerTemporalGeneration != temporalGeneration)
                {
                    _temporalAnalyzer.Configure(options.Temporal, false, mode, options, sensitivity, timeout);
                    _workerTemporalGeneration = temporalGeneration;
                }
                _temporalAnalyzer.Configure(options.Temporal, true, mode, options, sensitivity, timeout);
                _temporalAnalyzer.UpdateBaseDetections(baseResult.Detections);
                _temporalAnalyzer.UpdateNarrowbandMasks(baseResult.AnalysisMasks);
                var windowsBefore = _temporalAnalyzer.AnalyzedWindows;
                if (item is { } input)
                    _temporalAnalyzer.Observe(input.Frame, input.ReceivedUtc, false, input.Identity,
                        alreadySampled: true, frameDataOwned: true);
                else if (resyncHistory is { Length: > 0 })
                    _temporalAnalyzer.SynchronizeHistory(resyncHistory, processedInputs);
                _temporalAnalyzer.ProcessReadyWindows(baseResult.StationaryFilter);
                var detections = FilterDetections(_temporalAnalyzer.GetDetections(), options);
                var matching = FilterDetections(_temporalAnalyzer.GetMatchingDetections(), options);
                var stats = _temporalAnalyzer.GetDiagnosticsSnapshot();
                var windows = Math.Max(0, stats.AnalyzedWindows - windowsBefore);
                lock (_gate)
                {
                    stale = !IsCurrent(generation, temporalGeneration, revision);
                    if (stale)
                        _staleResults++;
                    else
                    {
                        var resultUnchanged = _temporalResult is { } previous
                            && previous.Generation == generation
                            && previous.TemporalGeneration == temporalGeneration
                            && previous.SettingsRevision == revision
                            && (previous.Statistics.StoredFrames > 0 || stats.StoredFrames == 0)
                            && previous.Detections.SequenceEqual(detections)
                            && previous.MatchingDetections.SequenceEqual(matching);
                        if (processedInputs > 0)
                        {
                            _temporalWaitTicks += waitTicks;
                            _maximumTemporalWaitTicks = Math.Max(_maximumTemporalWaitTicks, maximumWaitTicks);
                            _temporalFramesProcessed += processedInputs;
                        }
                        _temporalAppliedSettingsRevision = revision;
                        _temporalAppliedMaskRevision = baseResult.MaskRevision;
                        _unpublishedTemporalWindows += windows;
                        _temporalResult = new TemporalResult(generation, temporalGeneration, revision,
                            baseResult.MaskRevision, detections, matching, stats);
                        var latestBase = _baseResult!;
                        var inputTime = item?.ReceivedUtc
                            ?? (resyncHistory is { Length: > 0 } ? resyncHistory[^1].ReceivedUtc : DateTime.MinValue);
                        var now = inputTime > latestBase.ReceivedUtc ? inputTime : latestBase.ReceivedUtc;
                        if (windows > 0 || !resultUnchanged)
                        {
                            Publish(false, null, _unpublishedTemporalWindows, now);
                            _unpublishedTemporalWindows = 0;
                        }
                    }
                }
            }
            catch (Exception exception)
            {
                _temporalAnalyzer.ResetAfterWorkerFailure();
                _workerTemporalGeneration = -1;
                FailWorker(exception, generation, temporalGeneration, revision);
            }
        }
    }

    private bool IsCurrent(long generation, long temporalGeneration, long revision) =>
        !_disposed && !_faulted && _enabled && !_transmitting && generation == _generation
        && temporalGeneration == _temporalGeneration && revision == _settingsRevision;

    private void FailWorker(Exception exception, long generation, long temporalGeneration, long revision)
    {
        Trace.TraceError($"SSB detection stopped: {exception}");
        lock (_gate)
        {
            if (!IsCurrent(generation, temporalGeneration, revision))
                return;
            _faulted = true;
            _snapshot = [];
            _legacySnapshot = [];
            ClearHarmonicInputLocked();
            _profile = null;
            _temporalStatistics = null;
            _pending = null;
            ClearTemporalHistoryLocked();
            _appliedSettingsRevision = revision;
        }
    }

    private static IReadOnlyList<SsbDetection> FilterDetections(
        IReadOnlyList<SsbDetection> detections, SsbDetectorOptions options) =>
        Array.AsReadOnly((options.LimitToIaruRegion1SsbRanges
            ? detections.Where(detection => !IaruRegion1BandPlan.IsOutsideSsbEmissionRanges(detection))
            : detections).ToArray());

    private static bool MaskBoundsEqual(IReadOnlyList<SsbNarrowbandMask> left,
        IReadOnlyList<SsbNarrowbandMask> right) =>
        left.Select(mask => (mask.StartHz, mask.EndHz))
            .SequenceEqual(right.Select(mask => (mask.StartHz, mask.EndHz)));

    private static IReadOnlyList<SsbNarrowbandMask> EffectiveMasks(
        IReadOnlyList<SsbNarrowbandMask> masks, double firstCenter, double spacing, int bins)
    {
        if (spacing <= 0 || !double.IsFinite(spacing))
            return masks;
        var result = new List<SsbNarrowbandMask>(masks.Count);
        foreach (var mask in masks)
        {
            var start = Math.Max(1, (int)Math.Ceiling((mask.StartHz - firstCenter) / spacing));
            var end = Math.Min(bins - 2, (int)Math.Floor((mask.EndHz - firstCenter) / spacing));
            if (start <= end)
            {
                result.Add(mask with
                {
                    StartHz = firstCenter + (start - 0.125) * spacing,
                    EndHz = firstCenter + (end + 0.125) * spacing
                });
            }
        }
        return Array.AsReadOnly(result.OrderBy(mask => mask.StartHz).ThenBy(mask => mask.EndHz).ToArray());
    }

    // Called with _gate held.
    private void Publish(bool analyzed, SsbFrameIdentity? identity, int windows, DateTime now)
    {
        if (_baseResult is not { } baseResult || !IsCurrent(baseResult.Generation,
            baseResult.TemporalGeneration, baseResult.SettingsRevision))
            return;
        var temporal = _temporalResult is { } result && result.Generation == _generation
            && result.TemporalGeneration == _temporalGeneration && result.SettingsRevision == _settingsRevision
            ? result : null;
        var stats = temporal?.Statistics ?? new SsbTemporalDiagnosticsSnapshot(_options.Temporal,
            Array.Empty<SsbTemporalFrame>(), Array.Empty<SsbCandidateDiagnostics>(), 0, 0, 0, 0);
        if (_publications.Count == PublicationQueueCapacity)
        {
            _publications.Dequeue();
            _publicationOverloadResults++;
        }
        _publications.Enqueue(new PublicationRequest(baseResult, temporal,
            _options, _mode!.Value, _sensitivity, _diagnostics, AddWorkerStatistics(stats),
            analyzed, identity, windows, now));
        if (!_publishing)
        {
            _publishing = true;
            _ = Task.Run(ProcessPublications);
        }
    }

    private void ProcessPublications()
    {
        while (true)
        {
            PublicationRequest request;
            HarmonicSample sample;
            lock (_gate)
            {
                if (_publications.Count == 0)
                {
                    _publishing = false;
                    return;
                }
                request = _publications.Dequeue();
                if (!IsCurrent(request.Base.Generation, request.Base.TemporalGeneration,
                    request.Base.SettingsRevision))
                {
                    _staleResults++;
                    continue;
                }
                sample = CurrentHarmonicSample();
                if (_publications.Count > 4)
                    sample = sample with { Input = null };
            }

            try
            {
                if (request.Statistics.PublicationOverloadResults > _reportedPublicationOverloads)
                {
                    _reportedPublicationOverloads = request.Statistics.PublicationOverloadResults;
                    Trace.TraceWarning($"SSB publication queue discarded {_reportedPublicationOverloads} results due to overload.");
                }
                var baseResult = request.Base;
                var temporal = request.Temporal;
                var options = request.Options;
                var and = options.Temporal.Mode == SsbTemporalMode.AdditionalDetections
                    && options.Temporal.Combination == SsbDetectionCombination.And;
                var temporalDetections = temporal?.Detections ?? Array.Empty<SsbDetection>();
                var temporalMatching = temporal?.MatchingDetections ?? Array.Empty<SsbDetection>();
                if (baseResult.StationaryFilter is { } stationaryFilter)
                {
                    temporalDetections = Array.AsReadOnly(temporalDetections.Where(detection => !stationaryFilter(
                        detection.BandStartFrequencyHz, detection.BandEndFrequencyHz)).ToArray());
                    temporalMatching = Array.AsReadOnly(temporalMatching.Where(detection => !stationaryFilter(
                        detection.BandStartFrequencyHz, detection.BandEndFrequencyHz)).ToArray());
                }
                var tracks = _publishedGeneration == baseResult.Generation
                    ? _combinedTracks : Array.Empty<SsbDetection>();
                var previousTracks = baseResult.StationaryFilter is null ? tracks
                    : tracks.Where(detection => !baseResult.StationaryFilter(
                        detection.BandStartFrequencyHz, detection.BandEndFrequencyHz)).ToArray();
                var combined = SsbDetectionCombiner.Combine(baseResult.Detections,
                    temporalMatching, previousTracks, options, request.Now,
                    baseResult.RecoveryEdges, temporal?.Statistics.Candidates, baseResult.StationaryFilter);
                IReadOnlyList<SsbDetection> snapshot = and
                    ? combined.Detections
                    : temporalDetections.Count == 0 ? baseResult.Detections
                    : Array.AsReadOnly(baseResult.Detections.Concat(temporalDetections).ToArray());
                var nextTracks = and ? combined.Detections : Array.Empty<SsbDetection>();
                var stats = request.Statistics with
                {
                    NarrowbandMasks = baseResult.Masks,
                    CombinationMatches = combined.Matches
                };
                var profile = request.Diagnostics ? MergeTemporalDiagnostics(baseResult.Profile, stats) : null;
                var candidates = profile?.Candidates ?? Array.Empty<SsbCandidateDiagnostics>();
                var baseChanged = baseResult.SettingsRevision != _lastPublishedDiagnosticSettingsRevision
                    || !CandidateListsEqual(_lastPublishedBaseCandidates, candidates);
                var temporalChanged = baseResult.SettingsRevision != _lastPublishedDiagnosticSettingsRevision
                    || !TemporalDiagnosticsEqual(_lastPublishedTemporalDiagnostics, stats);
                var confidence = _confidenceEstimator.Clone();
                var adjusted = Array.AsReadOnly(confidence.Update(snapshot, stats, request.Now)
                    .Select(detection => detection with
                    {
                        StandardCarrierBeforeRasterHz = detection.StandardCarrier(options.CarrierOffsetHz)
                    }).ToArray());
                var harmonic = sample.Engine;
                var output = ApplyHarmonics(adjusted, sample, options, request.Diagnostics,
                    ref harmonic, out var harmonicResults);
                profile = WithHarmonicDiagnostics(profile, harmonicResults);
                var identities = stats.History.Where(frame => frame.Identity.HasValue)
                    .Select(frame => frame.Identity!.Value).ToArray();
                lock (_gate)
                {
                    if (!IsCurrent(baseResult.Generation, baseResult.TemporalGeneration,
                        baseResult.SettingsRevision))
                    {
                        _staleResults++;
                        continue;
                    }
                    _combinedTracks = nextTracks;
                    _publishedGeneration = baseResult.Generation;
                    _confidenceEstimator = confidence;
                    _legacySnapshot = adjusted;
                    // A UI update or untrusted input may have invalidated harmonic work
                    // while the publisher was outside the lock. Never publish that result.
                    if (sample.Epoch == _harmonicEpoch)
                        _harmonic = harmonic;
                    if (sample.Settings == _harmonicSettings && sample.Epoch == _harmonicEpoch)
                    {
                        SetHarmonicOutputLocked(output);
                        TraceHarmonicOutputLocked();
                    }
                    else
                    {
                        if (sample.Epoch == _harmonicEpoch
                            && (sample.Settings with { CorrectCarrier = _harmonicSettings.CorrectCarrier }) == _harmonicSettings)
                        {
                            SetHarmonicOutputLocked(output);
                            ReprojectHarmonicsLocked();
                        }
                        else
                            SetHarmonicOutputLocked(adjusted);
                        if (profile?.HarmonicResults is not null)
                            profile = WithoutHarmonicDiagnostics(profile);
                    }
                    _profile = profile;
                    _temporalStatistics = stats;
                    _lastPublishedBaseCandidates = candidates;
                    _lastPublishedTemporalDiagnostics = stats;
                    _lastPublishedDiagnosticSettingsRevision = baseResult.SettingsRevision;
                    if (request.Analyzed)
                        _hasFreshAnalysis = true;
                    if (!request.Analyzed && request.Windows == 0)
                        continue;
                    _notifications.Enqueue((new SsbDetectionAnalysisSnapshot(++_analysisSequence,
                        request.Analyzed ? ++_baseAnalysisSequence : null,
                        request.Windows > 0 ? ++_temporalAnalysisSequence : null,
                        request.Windows, DateTime.UtcNow, Stopwatch.GetTimestamp(), baseResult.SettingsRevision,
                        request.Mode, request.Sensitivity, baseChanged, temporalChanged, request.Identity,
                        identities, _snapshot, snapshot, profile, stats), baseResult.Generation,
                        baseResult.TemporalGeneration));
                    if (!_notifying)
                    {
                        _notifying = true;
                        _ = Task.Run(DispatchNotifications);
                    }
                }
            }
            catch (Exception exception)
            {
                lock (_gate)
                {
                    _publishing = false;
                    _publications.Clear();
                    FailWorker(exception, request.Base.Generation, request.Base.TemporalGeneration,
                        request.Base.SettingsRevision);
                }
                return;
            }
        }
    }

    internal volatile bool MeasureHceCpu = false;
    internal long HarmonicCpuTicks;

    private IReadOnlyList<SsbDetection> ApplyHarmonics(IReadOnlyList<SsbDetection> detections, in HarmonicSample sample,
        SsbDetectorOptions options, bool diagnostics, ref HarmonicCarrierEstimator? harmonic,
        out IReadOnlyList<HarmonicAnalysisResult>? reports)
    {
        reports = null;
        if (!sample.Settings.Enabled || (harmonic is null && detections.Count == 0))
            return detections;
        var measure = MeasureHceCpu;
        long startCpu = measure ? HceCpu.Read() : 0;
        try
        {
            harmonic ??= new HarmonicCarrierEstimator();
            return harmonic.Process(detections, sample.Input, sample.InputTime, sample.IsSdrConnect,
                HarmonicSpectrumReader, HarmonicCarrierEstimator.TimeTicks(), sample.Epoch, options,
                sample.Settings, diagnostics, out reports);
        }
        catch (Exception exception)
        {
            // An optional refinement must never take down the legacy detector.
            Trace.TraceError($"HCE failed; publishing the original SSB estimate: {exception}");
            harmonic = null;
            reports = null;
            lock (_gate)
                if (sample.Epoch == _harmonicEpoch)
                    ClearHarmonicInputLocked();
            return detections;
        }
        finally
        {
            if (measure) Interlocked.Add(ref HarmonicCpuTicks, HceCpu.Read() - startCpu);
        }
    }

    private static SsbDiagnosticProfile? WithHarmonicDiagnostics(SsbDiagnosticProfile? profile,
        IReadOnlyList<HarmonicAnalysisResult>? reports) => profile is not null && reports is not null
        ? profile with
        {
            HarmonicResults = reports,
            Snapshot = profile.Snapshot is { } diagnostic ? diagnostic with { HarmonicResults = reports } : null
        }
        : profile;

    private static SsbDiagnosticProfile WithoutHarmonicDiagnostics(SsbDiagnosticProfile profile) =>
        profile with
        {
            HarmonicResults = null,
            Snapshot = profile.Snapshot is { } diagnostic ? diagnostic with { HarmonicResults = null } : null
        };

    private SsbTemporalDiagnosticsSnapshot AddWorkerStatistics(SsbTemporalDiagnosticsSnapshot stats)
    {
        var duration = _lastProcessedUtc.HasValue && _firstProcessedUtc.HasValue
            ? (_lastProcessedUtc.Value - _firstProcessedUtc.Value).TotalSeconds : 0;
        var totalFrames = _baseFramesProcessed + _temporalFramesProcessed;
        return stats with
        {
            AverageBaseAnalysisMilliseconds = _baseProcessCalls == 0 ? 0
                : _baseAnalysisTicks * 1000d / Stopwatch.Frequency / _baseProcessCalls,
            MaximumBaseAnalysisMilliseconds = _maximumBaseAnalysisTicks * 1000d / Stopwatch.Frequency,
            AverageFrameWaitMilliseconds = totalFrames == 0 ? 0
                : (_baseWaitTicks + _temporalWaitTicks) / (double)TimeSpan.TicksPerMillisecond / totalFrames,
            MaximumFrameWaitMilliseconds = Math.Max(_maximumBaseWaitTicks, _maximumTemporalWaitTicks)
                / (double)TimeSpan.TicksPerMillisecond,
            AverageBaseFrameWaitMilliseconds = _baseFramesProcessed == 0 ? 0
                : _baseWaitTicks / (double)TimeSpan.TicksPerMillisecond / _baseFramesProcessed,
            MaximumBaseFrameWaitMilliseconds = _maximumBaseWaitTicks / (double)TimeSpan.TicksPerMillisecond,
            AverageTemporalFrameWaitMilliseconds = _temporalFramesProcessed == 0 ? 0
                : _temporalWaitTicks / (double)TimeSpan.TicksPerMillisecond / _temporalFramesProcessed,
            MaximumTemporalFrameWaitMilliseconds = _maximumTemporalWaitTicks / (double)TimeSpan.TicksPerMillisecond,
            BaseAnalysesPerSecond = duration > 0 ? _baseAnalyses / duration : 0,
            BaseQueueLength = _pending is null ? 0 : 1,
            MaximumBaseQueueLength = _maximumBaseQueueLength,
            BaseOverloadFrames = _baseOverloadFrames,
            PublicationOverloadResults = _publicationOverloadResults,
            TemporalQueueLength = (int)Math.Min(int.MaxValue, PendingTemporalCountLocked),
            MaximumTemporalQueueLength = _maximumTemporalQueueLength,
            TemporalOverloadFrames = _temporalOverloadFrames,
            StaleResults = _staleResults
        };
    }

    private void DispatchNotifications()
    {
        while (true)
        {
            SsbDetectionAnalysisSnapshot notification;
            lock (_gate)
            {
                if (_notifications.Count == 0)
                {
                    _notifying = false;
                    return;
                }
                var queued = _notifications.Dequeue();
                notification = queued.Snapshot;
                if (!IsCurrent(queued.Generation, queued.TemporalGeneration, notification.SettingsRevision))
                    continue;
            }
            try { AnalysisCompleted?.Invoke(notification); }
            catch (Exception exception) { Trace.TraceError($"SSB analysis callback failed: {exception}"); }
        }
    }

    private SsbDiagnosticProfile? MergeTemporalDiagnostics(SsbDiagnosticProfile? profile, SsbTemporalDiagnosticsSnapshot temporal)
    {
        if (profile is null)
            return null;
        SsbCandidateDiagnostics AttachMatch(SsbCandidateDiagnostics candidate)
        {
            var match = temporal.CombinationMatches
                .Where(item => item.Mode == candidate.Mode
                    && (candidate.IsTemporal ? item.TemporalHz : item.EdgeShapeHz).HasValue)
                .MinBy(item => Math.Abs((candidate.IsTemporal ? item.TemporalHz : item.EdgeShapeHz)!.Value - candidate.EdgeHz));
            var frequency = candidate.IsTemporal ? match?.TemporalHz : match?.EdgeShapeHz;
            return frequency.HasValue && Math.Abs(frequency.Value - candidate.EdgeHz) <= 100
                ? candidate with { CombinationMatch = match } : candidate;
        }
        var temporalCandidates = temporal.Candidates.Select(AttachMatch).ToArray();
        var baseCandidates = profile.Candidates.Select(AttachMatch).ToArray();
        var snapshot = profile.Snapshot is { } source
            ? source with
            {
                TemporalOptions = temporal.Options,
                TemporalHistory = temporal.History,
                Candidates = baseCandidates,
                TemporalCandidates = temporalCandidates,
                TemporalStatistics = temporal,
                CombinationMatches = temporal.CombinationMatches
            }
            : null;
        return profile with
        {
            Candidates = baseCandidates,
            TemporalCandidates = temporalCandidates,
            Snapshot = snapshot
        };
    }

    private static bool TemporalDiagnosticsEqual(
        SsbTemporalDiagnosticsSnapshot? left, SsbTemporalDiagnosticsSnapshot right) =>
        left is not null
        && left.Options == right.Options
        && CandidateListsEqual(left.Candidates, right.Candidates)
        && left.RecentRejections.SequenceEqual(right.RecentRejections)
        && left.LatestNonMaximumFrequencies.SequenceEqual(right.LatestNonMaximumFrequencies)
        && left.NarrowbandMasks.SequenceEqual(right.NarrowbandMasks)
        && left.CombinationMatches.SequenceEqual(right.CombinationMatches)
        && left.ObservationRejections.Count == right.ObservationRejections.Count
        && left.ObservationRejections.All(item =>
            right.ObservationRejections.TryGetValue(item.Key, out var value) && value == item.Value);

    private static bool CandidateListsEqual(
        IReadOnlyList<SsbCandidateDiagnostics> left, IReadOnlyList<SsbCandidateDiagnostics> right)
    {
        if (ReferenceEquals(left, right))
            return true;
        if (left.Count != right.Count)
            return false;
        for (var index = 0; index < left.Count; index++)
        {
            var first = left[index];
            var second = right[index];
            if (!DoubleEquals(first.EdgeHz, second.EdgeHz) || first.Mode != second.Mode
                || !DoubleEquals(first.Score, second.Score)
                || !DictionaryEquals(first.Components, second.Components)
                || !first.Measurements.SequenceEqual(second.Measurements)
                || !first.Regions.SequenceEqual(second.Regions)
                || first.BeforeSelection != second.BeforeSelection || first.Status != second.Status
                || first.Reason != second.Reason || first.ConflictHz != second.ConflictHz
                || first.TrackBefore != second.TrackBefore || first.TrackAfter != second.TrackAfter
                || first.Confirmation != second.Confirmation
                || !NullableMeasurementsEqual(first.StabilizationMeasurements, second.StabilizationMeasurements)
                || !NullableMeasurementsEqual(first.LiveActivityMeasurements, second.LiveActivityMeasurements)
                || first.PreviousEdgeEligible != second.PreviousEdgeEligible
                || !NullableDoubleEquals(first.PreviousEdgeScore, second.PreviousEdgeScore)
                || !NullableDictionaryEquals(first.ConflictMetrics, second.ConflictMetrics)
                || first.IsTemporal != second.IsTemporal || first.CombinationMatch != second.CombinationMatch)
                return false;
        }
        return true;
    }

    private static bool NullableMeasurementsEqual(
        IReadOnlyList<SsbDiagnosticMeasurement>? left, IReadOnlyList<SsbDiagnosticMeasurement>? right) =>
        left is null ? right is null : right is not null && left.SequenceEqual(right);

    private static bool DictionaryEquals(
        IReadOnlyDictionary<string, double> left, IReadOnlyDictionary<string, double> right) =>
        left.Count == right.Count && left.All(item =>
            right.TryGetValue(item.Key, out var value) && DoubleEquals(item.Value, value));

    private static bool NullableDictionaryEquals(
        IReadOnlyDictionary<string, double>? left, IReadOnlyDictionary<string, double>? right) =>
        left is null ? right is null : right is not null && DictionaryEquals(left, right);

    private static bool NullableDoubleEquals(double? left, double? right) =>
        left.HasValue ? right.HasValue && DoubleEquals(left.Value, right.Value) : !right.HasValue;

    private static bool DoubleEquals(double left, double right) =>
        left == right || double.IsNaN(left) && double.IsNaN(right);

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _generation++;
            _pending = null;
            ClearHarmonicInputLocked();
            ClearTemporalHistoryLocked();
            _snapshot = [];
            _legacySnapshot = [];
            _profile = null;
            _temporalStatistics = null;
        }
    }
}
