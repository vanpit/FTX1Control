using System;
using System.ComponentModel;
using System.Diagnostics;
using Avalonia.Threading;
using FTX1Control.ViewModels;
using FTX1Control.Views;

namespace FTX1Control.Services;

internal sealed class EncoderOsdService : IDisposable
{
    private readonly MainViewModel _model;
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _fadeTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private readonly DispatcherTimer _audioRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly AudioSpectrumService _audio = new();
    private readonly object _pendingContentGate = new();
    private EncoderOsdContent? _pendingContent;
    private bool _contentDispatchPending;
    private readonly object _pendingSpectrumGate = new();
    private (float[] Samples, int SampleRate, long SessionId)? _pendingSpectrum;
    private bool _spectrumDispatchPending;
    private EncoderOsdContent? _lastTuningContent;
    private string _audioStatus = "Brak urządzenia audio";
    private string? _lastLoggedAudioStatus;
    private long _lastAudioStatusLogTimestamp;
    private EncoderOsdWindow? _window;
    private bool _disposed;

    public EncoderOsdService(MainViewModel model)
    {
        _model = model;
        _model.EncoderFunctionUsed += OnEncoderFunctionUsed;
        _model.PropertyChanged += OnPropertyChanged;
        _audio.SpectrumUpdated += OnSpectrumUpdated;
        _audio.StateChanged += OnAudioStateChanged;
        _audio.AvailableChannelsChanged += OnAvailableChannelsChanged;
        EncoderKeyboardStateTracker.EscapePressed += OnEscapePressed;
        EncoderKeyboardStateTracker.TuningOsdShortcutPressed += OnTuningOsdShortcutPressed;
        ConfigureTuningOsdShortcut();
        _idleTimer.Tick += OnIdle;
        _fadeTimer.Tick += OnFadeComplete;
        _audioRefreshTimer.Tick += OnAudioRefresh;
        UpdateAudioDevice();
    }

    private long _lastSequence;

    private void OnEncoderFunctionUsed(EncoderOsdContent content)
    {
        lock (_pendingContentGate)
        {
            if (_pendingContent is null || content.Sequence > _pendingContent.Sequence)
                _pendingContent = content;
            else if (_pendingContent.Sequence == content.Sequence)
            {
                if (_pendingContent.RefreshOnly && !content.RefreshOnly)
                    _pendingContent = content;
                else if (!_pendingContent.RefreshOnly && content.RefreshOnly)
                    _pendingContent = content with { RefreshOnly = false };
            }
            if (_contentDispatchPending)
                return;
            _contentDispatchPending = true;
        }
        Dispatcher.UIThread.Post(FlushPendingContent);
    }

    private void FlushPendingContent()
    {
        EncoderOsdContent? content;
        lock (_pendingContentGate)
        {
            content = _pendingContent;
            _pendingContent = null;
            _contentDispatchPending = false;
        }
        if (content is not null)
            Show(content);
    }

    private void Show(EncoderOsdContent content)
    {
        if (_disposed || !_model.EncoderOsdEnabled) return;
        if (content.RefreshOnly)
        {
            if (content.Sequence == _lastSequence && _window?.IsVisible == true)
                _window.SetContent(content, resizeToContent: false);
            return;
        }
        if (content.Sequence <= _lastSequence) return;
        _lastSequence = content.Sequence;
        try
        {
            if (_window is null)
            {
                _window = new EncoderOsdWindow();
                Trace.TraceInformation("Encoder OSD window and spectrum component created.");
            }
            if (content.IsTuning && !_model.TuningSpectrumEnabled)
                content = content with { IsTuning = false };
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
            var resizeToContent = !_window.IsVisible;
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
            }
            _idleTimer.Stop();
            _idleTimer.Interval = content.IsTuning
                ? TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds)
                : TimeSpan.FromSeconds(2);
            _idleTimer.Start();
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

    private void ConfigureTuningOsdShortcut() =>
        EncoderKeyboardStateTracker.ConfigureTuningOsdShortcut(
            _model.EncoderOsdEnabled && _model.TuningSpectrumEnabled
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
        UpdateAudioDevice();
        lock (_pendingContentGate)
        {
            if (_pendingContent is not null)
                _lastSequence = Math.Max(_lastSequence, _pendingContent.Sequence);
            _pendingContent = null;
            _contentDispatchPending = false;
        }
        _window.SetPanelVisible(false);
        _window.Hide();
        Trace.TraceInformation("Encoder OSD hidden by Escape.");
    }

    private void OnIdle(object? sender, EventArgs e)
    {
        _idleTimer.Stop();
        _audioRefreshTimer.Stop();
        _window?.SetPanelVisible(false);
        _fadeTimer.Start();
    }

    private void OnFadeComplete(object? sender, EventArgs e)
    {
        _fadeTimer.Stop();
        _window?.Hide();
        _lastTuningContent = null;
        UpdateAudioDevice();
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.EncoderOsdEnabled)
            or nameof(MainViewModel.TuningSpectrumEnabled)
            or nameof(MainViewModel.TuningOsdShortcutModifiers))
        {
            ConfigureTuningOsdShortcut();
        }

        if (e.PropertyName == nameof(MainViewModel.EncoderOsdEnabled) && !_model.EncoderOsdEnabled)
        {
            _idleTimer.Stop();
            _fadeTimer.Stop();
            _audioRefreshTimer.Stop();
            _window?.SetPanelVisible(false);
            _window?.Hide();
            _lastTuningContent = null;
            UpdateAudioDevice();
        }
        if (e.PropertyName is nameof(MainViewModel.AudioInputDeviceId)
            or nameof(MainViewModel.AudioChannel)
            or nameof(MainViewModel.TuningSpectrumEnabled)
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
            if (e.PropertyName == nameof(MainViewModel.TuningSpectrumEnabled)
                && !_model.TuningSpectrumEnabled)
            {
                _lastTuningContent = null;
                _audioRefreshTimer.Stop();
                _window?.SetSpectrumOpacity(0);
                _model.InvalidateExternalSpectrum();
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
        _model.EncoderOsdEnabled && _model.TuningSpectrumEnabled && _lastTuningContent?.IsTuning == true;

    private bool IsExternalSpectrumRequested =>
        _model.ExternalSpectrumEnabled && _model.CanEnableExternalSpectrum;

    private void UpdateAudioDevice()
    {
        _audio.SetChannel(_model.AudioChannel);
        _audio.SetDevice(IsOsdSpectrumRequested || IsExternalSpectrumRequested
            ? _model.AudioInputDeviceId
            : null);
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

    private void OnAudioRefresh(object? sender, EventArgs e) => UpdateAudioPresentation();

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
        _model.PropertyChanged -= OnPropertyChanged;
        _audio.AvailableChannelsChanged -= OnAvailableChannelsChanged;
        EncoderKeyboardStateTracker.EscapePressed -= OnEscapePressed;
        EncoderKeyboardStateTracker.TuningOsdShortcutPressed -= OnTuningOsdShortcutPressed;
        EncoderKeyboardStateTracker.ConfigureTuningOsdShortcut(EncoderModifiers.None);
        _audio.StateChanged -= OnAudioStateChanged;
        _audio.SpectrumUpdated -= OnSpectrumUpdated;
        _idleTimer.Stop();
        _fadeTimer.Stop();
        _audioRefreshTimer.Stop();
        if (_window is not null)
            Trace.TraceInformation("Encoder OSD window and spectrum component disposed.");
        _window?.Close();
        _window = null;
        _audio.Dispose();
    }
}
