using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed class SsbDetectionWorker : IDisposable
{
    private readonly object _gate = new();
    private readonly SsbSignalDetector _detector = new();
    private FtxSpectrumFrame? _pending;
    private IReadOnlyList<SsbDetection> _snapshot = Array.Empty<SsbDetection>();
    private SsbDiagnosticProfile? _profile;
    private SsbDetectorOptions _options = new();
    private bool _diagnostics;
    private (uint Stream, uint Rate, ushort Fft, int Bins)? _geometry;
    private SsbMode? _mode;
    private bool _enabled;
    private bool _transmitting;
    private bool _running;
    private bool _disposed;
    private bool _faulted;
    private int _sensitivity = 50;
    private int _timeoutMilliseconds = 2000;
    private long _lastFrameTimestamp;
    private long _generation;
    private long _workerGeneration = -1;

    public void Configure(bool enabled, SsbMode? mode, int sensitivity, bool transmitting,
        int timeoutMilliseconds)
    {
        lock (_gate)
        {
            if (_disposed || (_enabled == enabled && _mode == mode
                && _sensitivity == sensitivity && _transmitting == transmitting
                && _timeoutMilliseconds == timeoutMilliseconds))
                return;
            var detectorConfigurationChanged = _enabled != enabled || _mode != mode
                || _sensitivity != sensitivity || _timeoutMilliseconds != timeoutMilliseconds;
            _enabled = enabled;
            _mode = mode;
            _sensitivity = sensitivity;
            _transmitting = transmitting;
            _timeoutMilliseconds = timeoutMilliseconds;
            if (detectorConfigurationChanged)
            {
                _generation++;
                _pending = null;
                _snapshot = [];
                _profile = null;
                _geometry = null;
                _lastFrameTimestamp = 0;
                _faulted = false;
            }
        }
    }

    public void ConfigureDetector(SsbDetectorOptions options, bool diagnostics)
    {
        lock (_gate)
        {
            if (_disposed)
                return;
            var detectionOptionsChanged = _options with
            {
                DiagnosticView = _options.DiagnosticView,
                FrequencyRasterHz = _options.FrequencyRasterHz
            } != options with
            {
                DiagnosticView = _options.DiagnosticView,
                FrequencyRasterHz = _options.FrequencyRasterHz
            };
            if (detectionOptionsChanged)
            {
                _options = options;
                _generation++;
                _pending = null;
                _snapshot = [];
                _profile = null;
                _geometry = null;
                _lastFrameTimestamp = 0;
                _faulted = false;
            }
            else if (_options != options)
            {
                _options = options;
                _profile = null;
            }
            if (_diagnostics != diagnostics)
            {
                _diagnostics = diagnostics;
                _profile = null;
            }
        }
    }

    public void Submit(FtxSpectrumFrame frame)
    {
        lock (_gate)
        {
            if (_disposed || _faulted || !_enabled || _transmitting || _mode is null)
                return;
            if (!frame.FrequencyTrusted)
            {
                _pending = null;
                return;
            }
            var geometry = (frame.StreamId, frame.SampleRateHz, frame.FftSize, frame.SpectrumData.Length);
            var now = Stopwatch.GetTimestamp();
            if (_geometry != geometry || (frame.Flags & 0x0006) != 0 || (_lastFrameTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp, now).TotalMilliseconds > _timeoutMilliseconds))
            {
                _geometry = geometry;
                _generation++;
                _snapshot = [];
                _profile = null;
            }
            _lastFrameTimestamp = now;
            _pending = frame;
            if (_running)
                return;
            _running = true;
            _ = Task.Run(ProcessPending);
        }
    }

    public SsbDiagnosticProfile? GetProfile()
    {
        lock (_gate)
            return _diagnostics && _lastFrameTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds
                ? _profile : null;
    }

    public IReadOnlyList<SsbDetection> GetSnapshot()
    {
        lock (_gate)
            return _lastFrameTimestamp != 0
                && Stopwatch.GetElapsedTime(_lastFrameTimestamp).TotalMilliseconds <= _timeoutMilliseconds
                ? _snapshot : Array.Empty<SsbDetection>();
    }

    public long? FindNext(long frequencyHz, bool seekRight, char? mode)
    {
        SsbDetection? best = null;
        var targets = new HashSet<long>();
        foreach (var detection in GetSnapshot())
        {
            if (!targets.Add(detection.FrequencyHz))
                continue;
            var isMode = mode switch
            {
                '1' => detection.Mode == SsbMode.Lsb,
                '2' => detection.Mode == SsbMode.Usb,
                _ => true
            };
            if (!isMode)
                continue;
            var distance = seekRight
                ? (double)detection.FrequencyHz - frequencyHz
                : frequencyHz - (double)detection.FrequencyHz;
            if (distance <= 250)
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

    private void ProcessPending()
    {
        while (true)
        {
            FtxSpectrumFrame frame;
            SsbMode mode;
            int sensitivity;
            long generation;
            SsbDetectorOptions options;
            bool diagnostics;
            lock (_gate)
            {
                if (_disposed || _pending is not { } latest || _mode is not { } currentMode)
                {
                    _running = false;
                    return;
                }
                frame = latest;
                _pending = null;
                mode = currentMode;
                sensitivity = _sensitivity;
                generation = _generation;
                options = _options;
                diagnostics = _diagnostics;
            }
            try
            {
                if (_workerGeneration != generation)
                {
                    _detector.Reset();
                    _workerGeneration = generation;
                }
                _detector.Process(frame, mode, sensitivity, DateTime.UtcNow, options, diagnostics);
                var result = _detector.GetSnapshot().ToArray();
                var profile = _detector.GetProfile();
                lock (_gate)
                {
                    if (!_disposed && generation == _generation)
                    {
                        _snapshot = Array.AsReadOnly(result);
                        _profile = _diagnostics && diagnostics ? profile : null;
                    }
                }
            }
            catch (Exception exception)
            {
                Trace.TraceError($"SSB detection stopped: {exception}");
                lock (_gate)
                {
                    if (generation == _generation)
                    {
                        _faulted = true;
                        _snapshot = [];
                        _profile = null;
                        _pending = null;
                    }
                }
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _generation++;
            _pending = null;
            _snapshot = [];
            _profile = null;
        }
    }
}
