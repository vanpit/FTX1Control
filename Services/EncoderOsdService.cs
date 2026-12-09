using System;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using FTX1Control.ViewModels;
using FTX1Control.Views;

namespace FTX1Control.Services;

internal sealed class EncoderOsdService : IDisposable
{
    private static readonly TimeSpan RfCoverageDebounce = TimeSpan.FromMilliseconds(200);
    private readonly MainViewModel _model;
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _shortcutHoldTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _fadeTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly DispatcherTimer _audioRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _rfCoverageTimer = new() { Interval = RfCoverageDebounce };
    private readonly AudioSpectrumService _audio = new();
    private readonly SdrSpectrumService _sdr = new();
    private readonly object _pendingContentGate = new();
    private EncoderOsdContent? _pendingContent;
    private EncoderOsdContent? _pendingFilterOverrideEnd;
    private bool _contentDispatchPending;
    private readonly object _pendingSpectrumGate = new();
    private (float[] Samples, int SampleRate, long SessionId)? _pendingSpectrum;
    private bool _spectrumDispatchPending;
    private readonly object _pendingRfGate = new();
    private bool _rfDispatchPending;
    private long _rfDispatchQueued;
    private double _rfDispatcherDelayMs;
    private EncoderOsdContent? _lastTuningContent;
    private EncoderOsdContent? _lastContent;
    private EncoderOsdContent? _savedContent;
    private bool _filterOverrideActive;
    private bool _shortcutHoldActive;
    private bool _savedContentWasVisible;
    private long _savedContentDeadlineTimestamp;
    private long _idleDeadlineTimestamp;
    private string _audioStatus = "Brak urządzenia audio";
    private bool _rfSpectrumVisible;
    private long _rfCoverageChangeTimestamp;
    private int _rfVisibilityChanges;
    private string _rfLastHideReason = string.Empty;
    private string? _lastLoggedAudioStatus;
    private long _lastAudioStatusLogTimestamp;
    private long _lastSdrDiagnosticsTimestamp;
    private EncoderOsdWindow? _window;
    private bool _disposed;

    public EncoderOsdService(MainViewModel model)
    {
        _model = model;
        _model.EncoderFunctionUsed += OnEncoderFunctionUsed;
        _model.EncoderFunctionChanged += OnEncoderFunctionChanged;
        _model.PropertyChanged += OnPropertyChanged;
        _audio.SpectrumUpdated += OnSpectrumUpdated;
        _audio.StateChanged += OnAudioStateChanged;
        _audio.AvailableChannelsChanged += OnAvailableChannelsChanged;
        _sdr.StateChanged += OnSdrStateChanged;
        EncoderKeyboardStateTracker.EscapePressed += OnEscapePressed;
        EncoderKeyboardStateTracker.TuningOsdShortcutPressed += OnTuningOsdShortcutPressed;
        EncoderKeyboardStateTracker.TuningOsdShortcutHoldChanged += OnTuningOsdShortcutHoldChanged;
        ConfigureTuningOsdShortcut();
        _idleTimer.Tick += OnIdle;
        _shortcutHoldTimer.Tick += OnShortcutHold;
        _fadeTimer.Tick += OnFadeComplete;
        _audioRefreshTimer.Tick += OnAudioRefresh;
        _rfCoverageTimer.Tick += OnRfCoverageTimer;
        UpdateSpectrumGain();
        UpdateAudioDevice();
        UpdateSdrConfiguration();
        _sdr.SetTransmitting(_model.IsTransmitting);
    }

    private long _lastSequence;

    private void OnEncoderFunctionUsed(EncoderOsdContent content)
    {
        lock (_pendingContentGate)
        {
            if (content.FilterOverrideEnded
                && (_pendingFilterOverrideEnd is null || content.Sequence > _pendingFilterOverrideEnd.Sequence))
                _pendingFilterOverrideEnd = content;
            if (_pendingContent is null || content.Sequence > _pendingContent.Sequence)
                _pendingContent = content;
            else if (_pendingContent.Sequence == content.Sequence)
            {
                if (_pendingContent.RefreshOnly && !content.RefreshOnly)
                    _pendingContent = content;
                else if (!_pendingContent.RefreshOnly && content.RefreshOnly)
                    _pendingContent = MergeRefresh(_pendingContent, content);
            }
            if (_contentDispatchPending)
                return;
            _contentDispatchPending = true;
        }
        Dispatcher.UIThread.Post(FlushPendingContent);
    }

    private static EncoderOsdContent MergeRefresh(EncoderOsdContent current, EncoderOsdContent refresh)
    {
        var sameFunction = current.EncoderAction == refresh.EncoderAction
            && current.EncoderOverrideFunction == refresh.EncoderOverrideFunction;
        var tuningRefresh = refresh.EncoderAction == "Normal"
            && refresh.EncoderOverrideFunction is null
            && current.EncoderOverrideFunction is null
            && current.EncoderAction is "Normal" or "Slow" or "Fine" or "Fast";
        if (!sameFunction && !tuningRefresh)
            return current;

        return refresh with
        {
            FunctionName = current.FunctionName,
            RefreshOnly = current.RefreshOnly,
            IsTuning = current.IsTuning,
            IsFilterOverride = current.IsFilterOverride,
            ActiveFilterParameter = current.ActiveFilterParameter,
            EncoderAction = current.EncoderAction,
            EncoderOverrideFunction = current.EncoderOverrideFunction
        };
    }

    private void OnEncoderFunctionChanged(string functionName, bool isTuning, long sequence)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed || !_model.EncoderOsdEnabled || _filterOverrideActive
                || _window?.IsVisible != true || !isTuning || sequence != _lastSequence
                || _lastContent is not { IsTuning: true, EncoderOverrideFunction: null })
                return;

            _window.SetFunctionName(functionName);
            if (_lastContent is not null)
                _lastContent = _lastContent with { FunctionName = functionName };
            if (_lastTuningContent is not null)
                _lastTuningContent = _lastTuningContent with { FunctionName = functionName };
        });
    }

    private void FlushPendingContent()
    {
        EncoderOsdContent? content;
        EncoderOsdContent? filterOverrideEnd;
        lock (_pendingContentGate)
        {
            content = _pendingContent;
            filterOverrideEnd = _pendingFilterOverrideEnd;
            _pendingContent = null;
            _pendingFilterOverrideEnd = null;
            _contentDispatchPending = false;
        }
        if (filterOverrideEnd is not null && filterOverrideEnd != content
            && filterOverrideEnd.Sequence > _lastSequence)
            Show(filterOverrideEnd);
        if (content is not null)
            Show(content);
    }

    private void Show(EncoderOsdContent content)
    {
        if (_disposed) return;
        if (content.FilterOverrideEnded)
        {
            CompleteFilterOverride(content);
            return;
        }
        if (!_model.EncoderOsdEnabled) return;
        if (content.RefreshOnly)
        {
            if (content.Sequence == _lastSequence && _window?.IsVisible == true
                && _lastContent is not null)
            {
                _fadeTimer.Stop();
                _window.SetPanelVisible(true);
                content = MergeRefresh(_lastContent, content);
                if (ReferenceEquals(content, _lastContent))
                    return;
                _window.SetContent(content, resizeToContent: false);
                _lastContent = content;
                if (_lastTuningContent is not null)
                    _lastTuningContent = content.IsTuning ? content : null;
                if (content.IsTuning)
                    EnqueueRfPresentation();
            }
            return;
        }
        if (_filterOverrideActive && !content.IsFilterOverride)
            return;
        if (content.Sequence <= _lastSequence) return;
        _lastSequence = content.Sequence;
        if (content.IsFilterOverride && !_filterOverrideActive)
        {
            _savedContent = _lastContent;
            _savedContentWasVisible = _window?.IsVisible == true;
            _savedContentDeadlineTimestamp = _idleTimer.IsEnabled
                ? _idleDeadlineTimestamp
                : 0;
        }
        if (content.IsFilterOverride)
            _filterOverrideActive = true;
        try
        {
            if (_window is null)
            {
                _window = new EncoderOsdWindow();
                _window.SetRfPassbandHighlightIntensity(_model.RfPassbandHighlightIntensity);
                _window.SetRfPassbandBoundaryLinesEnabled(_model.RfPassbandBoundaryLinesEnabled);
                _window.SetRfPassbandColorScheme(_model.RfPassbandColorScheme);
                Trace.TraceInformation("Encoder OSD window and spectrum component created.");
            }
            var resizeToContent = !_window.IsVisible || _lastContent is null
                || _lastContent.IsTuning != content.IsTuning
                || !string.Equals(_lastContent.FunctionName, content.FunctionName, StringComparison.Ordinal)
                || !string.Equals(_lastContent.EncoderAction, content.EncoderAction, StringComparison.Ordinal)
                || !string.Equals(_lastContent.EncoderOverrideFunction, content.EncoderOverrideFunction, StringComparison.Ordinal);
            _lastContent = content;
            _lastTuningContent = content.IsTuning ? content : null;
            if (content.IsTuning)
            {
                UpdateAudioDevice();
            }
            else
            {
                _audioRefreshTimer.Stop();
                UpdateAudioDevice();
            }
            _window.SetContent(content, resizeToContent);
            _fadeTimer.Stop();
            if (!_window.IsVisible)
            {
                _window.PositionOnPrimaryScreen();
                _window.Show();
                _window.ApplyWindowStyles();
            }
            _window.SetPanelVisible(true);
            if (content.IsTuning)
            {
                _audioRefreshTimer.Start();
                UpdateAudioPresentation();
                EnqueueRfPresentation();
            }
            if (content.IsFilterOverride || (content.IsTuning && _shortcutHoldActive))
            {
                _idleTimer.Stop();
                _fadeTimer.Stop();
                _idleDeadlineTimestamp = 0;
            }
            else
            {
                _idleTimer.Stop();
                _idleTimer.Interval = content.IsTuning
                    ? TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds)
                    : TimeSpan.FromSeconds(2);
                _idleDeadlineTimestamp = Stopwatch.GetTimestamp()
                    + (long)(_idleTimer.Interval.TotalSeconds * Stopwatch.Frequency);
                _idleTimer.Start();
            }
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            _idleTimer.Stop();
            _fadeTimer.Stop();
            _window?.Hide();
            Trace.TraceError($"Unable to show encoder OSD: {exception}");
        }
    }

    private void OnEscapePressed()
    {
        Dispatcher.UIThread.Post(HideNow);
    }

    private void OnTuningOsdShortcutPressed()
    {
        Trace.TraceInformation("Encoder OSD requested by the configured modifier shortcut.");
        Dispatcher.UIThread.Post(_model.RequestTuningOsd);
    }

    private void OnTuningOsdShortcutHoldChanged(bool held)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
                return;
            _shortcutHoldTimer.Stop();
            if (held)
            {
                _shortcutHoldTimer.Start();
                return;
            }

            var wasActive = _shortcutHoldActive;
            _shortcutHoldActive = false;
            if (wasActive && _window?.IsVisible == true && _lastContent?.IsTuning == true
                && !_filterOverrideActive && !_idleTimer.IsEnabled)
            {
                _idleTimer.Interval = TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds);
                _idleDeadlineTimestamp = Stopwatch.GetTimestamp()
                    + (long)(_idleTimer.Interval.TotalSeconds * Stopwatch.Frequency);
                _idleTimer.Start();
            }
        });
    }

    private void OnShortcutHold(object? sender, EventArgs e)
    {
        _shortcutHoldTimer.Stop();
        _shortcutHoldActive = true;
        EncoderKeyboardStateTracker.SuppressNextTuningOsdShortcutPress();
        _model.RequestTuningOsd();
    }

    private void ConfigureTuningOsdShortcut() =>
        EncoderKeyboardStateTracker.ConfigureTuningOsdShortcut(
            _model.EncoderOsdEnabled
                ? _model.TuningOsdShortcutModifiers
                : EncoderModifiers.None);

    private void HideNow()
    {
        if (_disposed || _window?.IsVisible != true)
            return;
        _idleTimer.Stop();
        _fadeTimer.Stop();
        _audioRefreshTimer.Stop();
        _lastTuningContent = null;
        _idleDeadlineTimestamp = 0;
        if (_filterOverrideActive)
        {
            _savedContent = null;
            _savedContentWasVisible = false;
            _savedContentDeadlineTimestamp = 0;
        }
        UpdateAudioDevice();
        lock (_pendingContentGate)
        {
            if (_pendingContent is not null)
                _lastSequence = Math.Max(_lastSequence, _pendingContent.Sequence);
            _pendingContent = null;
            _pendingFilterOverrideEnd = null;
            _contentDispatchPending = false;
        }
        _window.SetPanelVisible(false);
        _window.Hide();
        Trace.TraceInformation("Encoder OSD hidden by Escape.");
    }

    private void OnIdle(object? sender, EventArgs e)
    {
        _idleTimer.Stop();
        _idleDeadlineTimestamp = 0;
        _audioRefreshTimer.Stop();
        _window?.SetPanelVisible(false);
        _fadeTimer.Start();
    }

    private void OnFadeComplete(object? sender, EventArgs e)
    {
        _fadeTimer.Stop();
        _window?.Hide();
        _lastTuningContent = null;
        _idleDeadlineTimestamp = 0;
        UpdateAudioDevice();
    }

    private void CompleteFilterOverride(EncoderOsdContent endContent)
    {
        if (!_filterOverrideActive)
            return;

        _lastSequence = Math.Max(_lastSequence, endContent.Sequence);
        _filterOverrideActive = false;
        var savedContent = _savedContent;
        var savedDeadlineTimestamp = _savedContentDeadlineTimestamp;
        var remainingTicks = savedDeadlineTimestamp - Stopwatch.GetTimestamp();
        var restoreVisible = _savedContentWasVisible && savedContent is not null
            && remainingTicks > 0 && _model.EncoderOsdEnabled;
        _savedContent = null;
        _savedContentWasVisible = false;
        _savedContentDeadlineTimestamp = 0;
        _idleTimer.Stop();
        _fadeTimer.Stop();
        if (!restoreVisible)
        {
            _audioRefreshTimer.Stop();
            _lastTuningContent = null;
            _lastContent = null;
            _idleDeadlineTimestamp = 0;
            UpdateAudioDevice();
            _window?.SetPanelVisible(false);
            _window?.Hide();
            return;
        }

        var restoredContent = _model.RefreshEncoderOsdContent(savedContent!, endContent.Sequence);
        _lastContent = restoredContent;
        _lastTuningContent = restoredContent.IsTuning ? restoredContent : null;
        _window?.SetContent(restoredContent, resizeToContent: !restoredContent.IsTuning);
        _window?.SetPanelVisible(true);
        if (_window?.IsVisible != true)
        {
            _window?.PositionOnPrimaryScreen();
            _window?.Show();
            _window?.ApplyWindowStyles();
        }
        if (restoredContent.IsTuning)
        {
            UpdateAudioDevice();
            _audioRefreshTimer.Start();
            UpdateAudioPresentation();
            EnqueueRfPresentation();
        }
        else
        {
            _audioRefreshTimer.Stop();
            UpdateAudioDevice();
        }

        _idleTimer.Interval = TimeSpan.FromSeconds((double)remainingTicks / Stopwatch.Frequency);
        _idleDeadlineTimestamp = savedDeadlineTimestamp;
        _idleTimer.Start();
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.RfPassbandHighlightIntensity))
            _window?.SetRfPassbandHighlightIntensity(_model.RfPassbandHighlightIntensity);

        if (e.PropertyName == nameof(MainViewModel.RfPassbandBoundaryLinesEnabled))
            _window?.SetRfPassbandBoundaryLinesEnabled(_model.RfPassbandBoundaryLinesEnabled);

        if (e.PropertyName == nameof(MainViewModel.RfPassbandColorScheme))
            _window?.SetRfPassbandColorScheme(_model.RfPassbandColorScheme);

        if (e.PropertyName == nameof(MainViewModel.IsTransmitting))
            _sdr.SetTransmitting(_model.IsTransmitting);

        if (e.PropertyName is nameof(MainViewModel.SdrSpectrumEnabled)
            or nameof(MainViewModel.SdrListenAddress)
            or nameof(MainViewModel.SdrUdpPort)
            or nameof(MainViewModel.SdrDataTimeoutMilliseconds)
            or nameof(MainViewModel.SdrViewWidthHz)
            or nameof(MainViewModel.SdrAbsoluteFrequencyScale))
        {
            UpdateSdrConfiguration();
            EnqueueRfPresentation();
        }

        if (e.PropertyName is nameof(MainViewModel.SpectrumGainMode)
            or nameof(MainViewModel.ManualSpectrumGainDb)
            or nameof(MainViewModel.AutoSpectrumMaxGainDb))
        {
            UpdateSpectrumGain();
        }

        if (e.PropertyName is nameof(MainViewModel.EncoderOsdEnabled)
            or nameof(MainViewModel.TuningOsdShortcutModifiers))
        {
            ConfigureTuningOsdShortcut();
        }

        if (e.PropertyName == nameof(MainViewModel.EncoderOsdEnabled) && !_model.EncoderOsdEnabled)
        {
            _filterOverrideActive = false;
            _savedContent = null;
            _savedContentWasVisible = false;
            _savedContentDeadlineTimestamp = 0;
            _idleTimer.Stop();
            _fadeTimer.Stop();
            _audioRefreshTimer.Stop();
            _window?.SetPanelVisible(false);
            _window?.Hide();
            _lastTuningContent = null;
            _lastContent = null;
            _idleDeadlineTimestamp = 0;
            UpdateAudioDevice();
        }
        if (e.PropertyName is nameof(MainViewModel.AudioInputDeviceId)
            or nameof(MainViewModel.AudioChannel)
            or nameof(MainViewModel.ExternalSpectrumEnabled)
            or nameof(MainViewModel.SelectedCallsignBaudRate))
        {
            if (e.PropertyName is nameof(MainViewModel.ExternalSpectrumEnabled)
                or nameof(MainViewModel.SelectedCallsignBaudRate))
            {
                Trace.TraceInformation(
                    $"FPGA spectrum requested={_model.ExternalSpectrumEnabled}; baud={_model.SelectedCallsignBaudRate}; "
                    + $"audioDeviceConfigured={!string.IsNullOrWhiteSpace(_model.AudioInputDeviceId)}.");
            }
            if (e.PropertyName is nameof(MainViewModel.AudioInputDeviceId)
                or nameof(MainViewModel.AudioChannel))
            {
                _model.InvalidateExternalSpectrum();
                if (e.PropertyName == nameof(MainViewModel.AudioChannel))
                {
                    lock (_pendingSpectrumGate)
                    {
                        _pendingSpectrum = null;
                        _spectrumDispatchPending = false;
                    }
                }
            }
            UpdateAudioDevice();
        }
    }

    private bool IsOsdSpectrumRequested =>
        _model.EncoderOsdEnabled && _lastTuningContent?.IsTuning == true;

    private bool IsExternalSpectrumRequested =>
        _model.ExternalSpectrumEnabled && _model.CanEnableExternalSpectrum;

    private void UpdateAudioDevice()
    {
        _audio.SetChannel(_model.AudioChannel);
        _audio.SetDevice(IsOsdSpectrumRequested || IsExternalSpectrumRequested
            ? _model.AudioInputDeviceId
            : null);
    }

    private void UpdateSpectrumGain() =>
        _audio.SetSpectrumGain(
            _model.SpectrumGainMode,
            _model.ManualSpectrumGainDb,
            _model.AutoSpectrumMaxGainDb);

    private void UpdateSdrConfiguration()
    {
        _sdr.Configure(new SdrSpectrumSettings(
            _model.SdrSpectrumEnabled,
            _model.SdrListenAddress,
            _model.SdrUdpPort,
            _model.SdrDataTimeoutMilliseconds,
            _model.SdrViewWidthHz,
            120,
            8,
            25,
            true,
            60,
            10,
            -120,
            -40,
            true,
            true,
            _model.SdrAbsoluteFrequencyScale));
    }

    private void OnSdrStateChanged() =>
        EnqueueRfPresentation();

    private void SetRfVisible(bool visible, string? hideReason)
    {
        if (_window is not null)
            _window.SetRfSpectrumVisible(visible);
        if (_rfSpectrumVisible == visible)
        {
            if (!visible && !string.IsNullOrEmpty(hideReason))
                _rfLastHideReason = hideReason;
            return;
        }
        _rfSpectrumVisible = visible;
        _rfVisibilityChanges++;
        if (!visible)
            _rfLastHideReason = hideReason ?? "nieznana przyczyna";
        UpdateSdrDiagnostics();
    }

    private void UpdateSdrDiagnostics()
    {
        var now = Stopwatch.GetTimestamp();
        if (_lastSdrDiagnosticsTimestamp != 0
            && Stopwatch.GetElapsedTime(_lastSdrDiagnosticsTimestamp, now) < TimeSpan.FromMilliseconds(250))
            return;
        _lastSdrDiagnosticsTimestamp = now;

        var age = _sdr.HasCurrentValidData(out var ageMilliseconds)
            ? ageMilliseconds
            : _sdr.LastValidFrame is null ? (long?)null : ageMilliseconds;
        _model.SdrWaterfallVisible = _rfSpectrumVisible;
        _model.SdrLastValidFrameAgeText = age is long ms
            ? $"{ms} ms"
            : "—";
        var radioFrequencyHz = _window?.IsVisible == true && _lastTuningContent is not null
            ? _lastTuningContent.FrequencyHz
            : _model.GetReceiveFrequencyHz();
        if (_sdr.LastValidFrame is { } frame && radioFrequencyHz is long centerHz)
        {
            var binWidth = frame.SampleRateHz / (double)frame.FftSize;
            var packetMin = frame.CenterFrequencyHz - frame.SpectrumData.Length / 2d * binWidth;
            var packetMax = frame.CenterFrequencyHz + frame.SpectrumData.Length / 2d * binWidth;
            var viewportMin = centerHz - _model.SdrViewWidthHz / 2d;
            var viewportMax = centerHz + _model.SdrViewWidthHz / 2d;
            _model.SdrViewportCoverageText = packetMax >= viewportMin && packetMin <= viewportMax
                ? "częściowe/pełne"
                : "brak";
        }
        else
            _model.SdrViewportCoverageText = "—";
        _model.SdrNoiseDbText = _sdr.Levels.NoiseDb is double noise
            ? $"{noise:F1} dBFS"
            : "—";
        _model.SdrPaletteMinimumText = $"{_sdr.Levels.MinimumDb:F1} dBFS";
        _model.SdrPaletteMaximumText = $"{_sdr.Levels.MaximumDb:F1} dBFS";
        _model.SdrDynamicRangeText = $"{_sdr.Levels.DynamicRangeDb} dB";
        _model.SdrVisibilityChanges = _rfVisibilityChanges;
        _model.SdrLastHideReason = string.IsNullOrEmpty(_rfLastHideReason)
            ? "—"
            : _rfLastHideReason;
    }

    private void EnqueueRfPresentation()
    {
        lock (_pendingRfGate)
        {
            if (_rfDispatchPending)
                return;
            _rfDispatchPending = true;
            if (SdrTimingDiagnostics.Enabled)
            {
                _rfDispatchQueued = Stopwatch.GetTimestamp();
                SdrTimingDiagnostics.PendingRfUpdates(1);
            }
        }
        Dispatcher.UIThread.Post(FlushPendingRfPresentation);
    }

    private void FlushPendingRfPresentation()
    {
        lock (_pendingRfGate)
        {
            _rfDispatchPending = false;
            if (SdrTimingDiagnostics.Enabled && _rfDispatchQueued != 0)
            {
                _rfDispatcherDelayMs = Stopwatch.GetElapsedTime(_rfDispatchQueued).TotalMilliseconds;
                SdrTimingDiagnostics.PendingRfUpdates(0);
            }
        }
        UpdateRfPresentation();
    }

    private void UpdateRfPresentation()
    {
        if (_window?.IsVisible != true || _lastTuningContent is null)
        {
            _rfCoverageTimer.Stop();
            UpdateSdrDiagnostics();
            return;
        }

        var radioFrequencyHz = _model.GetReceiveFrequencyHz() is not null
            ? _lastTuningContent.FrequencyHz
            : null;
        if (!_model.SdrSpectrumEnabled)
        {
            _rfCoverageTimer.Stop();
            SetRfVisible(false, "integracja wyłączona");
            UpdateSdrDiagnostics();
            return;
        }
        if (_model.SdrSpectrumEnabled
            && radioFrequencyHz is int centerHz
            && _sdr.HasCurrentValidData(out var ageMilliseconds)
            && _sdr.LastValidFrame is { FrequencyTrusted: true } frame)
        {
            var viewportMin = centerHz - _model.SdrViewWidthHz / 2d;
            var viewportMax = centerHz + _model.SdrViewWidthHz / 2d;
            var binWidth = frame.SampleRateHz / (double)frame.FftSize;
            var packetMin = frame.CenterFrequencyHz - frame.SpectrumData.Length / 2d * binWidth;
            var packetMax = frame.CenterFrequencyHz + frame.SpectrumData.Length / 2d * binWidth;
            var coverage = packetMin <= viewportMin && packetMax >= viewportMax;
            if (coverage == _rfSpectrumVisible)
                _rfCoverageTimer.Stop();
            else if (!_rfCoverageTimer.IsEnabled)
            {
                _rfCoverageChangeTimestamp = Stopwatch.GetTimestamp();
                _rfCoverageTimer.Interval = RfCoverageDebounce;
                _rfCoverageTimer.Start();
            }
            else if (Stopwatch.GetElapsedTime(_rfCoverageChangeTimestamp) >= RfCoverageDebounce)
            {
                _rfCoverageTimer.Stop();
                SetRfVisible(coverage, coverage ? null : "niepełne pokrycie zakresu");
            }
            var history = _sdr.GetHistory();
            if (SdrTimingDiagnostics.Enabled)
            {
                var snapshot = Stopwatch.GetTimestamp();
                var (vfo, confirmed, requested) = _model.GetSdrDiagnosticFrequency();
                _window.SetRfDiagnosticContext(new SdrOsdDiagnosticContext(
                    _lastTuningContent.Value.Text + " " + _lastTuningContent.Value.Unit,
                    vfo, confirmed, requested), snapshot, _rfDispatcherDelayMs);
            }
            _window.UpdateRfSpectrum(history, centerHz,
                _model.SdrViewWidthHz, _model.SdrAbsoluteFrequencyScale, _sdr.Levels);
            UpdateSdrDiagnostics();
            return;
        }

        _rfCoverageTimer.Stop();
        SetRfVisible(false, "brak prawidłowych danych");
        UpdateSdrDiagnostics();
    }

    private void OnRfCoverageTimer(object? sender, EventArgs e)
    {
        var remaining = RfCoverageDebounce - Stopwatch.GetElapsedTime(_rfCoverageChangeTimestamp);
        if (remaining > TimeSpan.Zero)
            _rfCoverageTimer.Interval = remaining;
        UpdateRfPresentation();
    }

    private void OnAvailableChannelsChanged(int channels)
    {
        Dispatcher.UIThread.Post(() => _model.SetAvailableAudioChannels(channels));
    }

    private void OnSpectrumUpdated(float[] samples, int sampleRate)
    {
        _model.SubmitExternalSpectrum(samples, sampleRate, Stopwatch.GetTimestamp());
        lock (_pendingSpectrumGate)
        {
            _pendingSpectrum = (samples, sampleRate, _audio.GetSnapshot().SessionId);
            if (_spectrumDispatchPending)
                return;
            _spectrumDispatchPending = true;
        }
        Dispatcher.UIThread.Post(FlushPendingSpectrum);
    }

    private void FlushPendingSpectrum()
    {
        (float[] Samples, int SampleRate, long SessionId)? spectrum;
        lock (_pendingSpectrumGate)
        {
            spectrum = _pendingSpectrum;
            _pendingSpectrum = null;
            _spectrumDispatchPending = false;
        }
        if (spectrum is { } latest && _window?.IsVisible == true && _lastTuningContent is not null)
        {
            var snapshot = _audio.GetSnapshot();
            if (snapshot.State == AudioCaptureState.Active && snapshot.SessionId == latest.SessionId)
                _window.SetSpectrum(latest.Samples, latest.SampleRate);
        }
    }

    private void OnAudioStateChanged(AudioCaptureState state, string detail)
    {
        if (state != AudioCaptureState.Active)
            _model.InvalidateExternalSpectrum();
        Dispatcher.UIThread.Post(() =>
        {
            if (_lastTuningContent is not null)
                UpdateAudioPresentation();
        });
    }

    private void OnAudioRefresh(object? sender, EventArgs e)
    {
        UpdateAudioPresentation();
        EnqueueRfPresentation();
    }

    private void UpdateAudioPresentation()
    {
        if (_window?.IsVisible != true || _lastTuningContent is null)
            return;

        var snapshot = _audio.GetSnapshot();
        var now = Stopwatch.GetTimestamp();
        var presentation = AudioSpectrumService.EvaluatePresentation(snapshot, now);
        if (!string.Equals(presentation.Status, _audioStatus, StringComparison.Ordinal))
        {
            _audioStatus = presentation.Status;
            var logTimestamp = Stopwatch.GetTimestamp();
            if (!string.Equals(presentation.Status, _lastLoggedAudioStatus, StringComparison.Ordinal)
                && (_lastAudioStatusLogTimestamp == 0
                    || Stopwatch.GetElapsedTime(_lastAudioStatusLogTimestamp, logTimestamp) >= TimeSpan.FromSeconds(5)))
            {
                Trace.TraceInformation(
                    $"Encoder OSD audio status: '{presentation.Status}'; pcmAgeMs={presentation.PcmAge.TotalMilliseconds:0}; "
                    + $"fftAgeMs={presentation.FftAge.TotalMilliseconds:0}; session={snapshot.SessionId}");
                _lastLoggedAudioStatus = presentation.Status;
                _lastAudioStatusLogTimestamp = logTimestamp;
            }
            _window.SetAudioStatus(presentation.Status);
        }

        _window.SetSpectrumOpacity(presentation.SpectrumOpacity);
    }

    public void Dispose()
    {
        _disposed = true;
        _model.EncoderFunctionUsed -= OnEncoderFunctionUsed;
        _model.EncoderFunctionChanged -= OnEncoderFunctionChanged;
        _model.PropertyChanged -= OnPropertyChanged;
        _audio.AvailableChannelsChanged -= OnAvailableChannelsChanged;
        EncoderKeyboardStateTracker.EscapePressed -= OnEscapePressed;
        EncoderKeyboardStateTracker.TuningOsdShortcutPressed -= OnTuningOsdShortcutPressed;
        EncoderKeyboardStateTracker.TuningOsdShortcutHoldChanged -= OnTuningOsdShortcutHoldChanged;
        EncoderKeyboardStateTracker.ConfigureTuningOsdShortcut(EncoderModifiers.None);
        _audio.StateChanged -= OnAudioStateChanged;
        _audio.SpectrumUpdated -= OnSpectrumUpdated;
        _sdr.StateChanged -= OnSdrStateChanged;
        _idleTimer.Stop();
        _shortcutHoldTimer.Stop();
        _fadeTimer.Stop();
        _audioRefreshTimer.Stop();
        _rfCoverageTimer.Stop();
        if (_window is not null)
            Trace.TraceInformation("Encoder OSD window and spectrum component disposed.");
        _window?.Close();
        _window = null;
        _audio.Dispose();
        _sdr.Dispose();
    }
}
