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
    private readonly AudioSpectrumService _audio = new();
    private EncoderOsdContent? _lastTuningContent;
    private string _audioStatus = "Brak urządzenia audio";
    private EncoderOsdWindow? _window;
    private bool _disposed;

    public EncoderOsdService(MainViewModel model)
    {
        _model = model;
        _model.EncoderFunctionUsed += OnEncoderFunctionUsed;
        _model.PropertyChanged += OnPropertyChanged;
        _audio.SpectrumUpdated += OnSpectrumUpdated;
        _audio.ErrorChanged += OnAudioErrorChanged;
        EncoderKeyboardStateTracker.EscapePressed += OnEscapePressed;
        _idleTimer.Tick += OnIdle;
        _fadeTimer.Tick += OnFadeComplete;
    }

    private long _lastSequence;

    private void OnEncoderFunctionUsed(EncoderOsdContent content) =>
        Dispatcher.UIThread.Post(() => Show(content));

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
            _window ??= new EncoderOsdWindow();
        _lastTuningContent = content.IsTuning ? content : null;
        if (content.IsTuning)
        {
            _audioStatus = string.IsNullOrWhiteSpace(_model.AudioInputDeviceId)
                ? "Brak urządzenia audio"
                : "Oczekiwanie na sygnał audio";
            _audio.SetDevice(_model.TuningSpectrumEnabled ? _model.AudioInputDeviceId : null);
            if (!_model.TuningSpectrumEnabled)
                content = content with { IsTuning = false };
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

    private void HideNow()
    {
        if (_disposed)
            return;
        _idleTimer.Stop();
        _fadeTimer.Stop();
        _lastTuningContent = null;
        if (_window?.IsVisible == true)
        {
            _window.SetPanelVisible(false);
            _window.Hide();
        }
        Trace.TraceInformation("Encoder OSD hidden by Escape.");
    }

    private void OnIdle(object? sender, EventArgs e)
    {
        _idleTimer.Stop();
        _window?.SetPanelVisible(false);
        _fadeTimer.Start();
    }

    private void OnFadeComplete(object? sender, EventArgs e)
    {
        _fadeTimer.Stop();
        _window?.Hide();
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.EncoderOsdEnabled) && !_model.EncoderOsdEnabled)
        {
            _idleTimer.Stop();
            _fadeTimer.Stop();
            _window?.SetPanelVisible(false);
            _window?.Hide();
            _audio.SetDevice(null);
        }
        if (e.PropertyName is nameof(MainViewModel.AudioInputDeviceId)
            or nameof(MainViewModel.TuningSpectrumEnabled))
        {
            _audio.SetDevice(_model.TuningSpectrumEnabled ? _model.AudioInputDeviceId : null);
        }
    }

    private void OnSpectrumUpdated(float[] samples, int sampleRate)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_window?.IsVisible == true && _lastTuningContent is not null)
            {
                _audioStatus = string.Empty;
                _window.SetSpectrum(samples, sampleRate, _lastTuningContent.ModeCode,
                    _lastTuningContent.Filters, _audioStatus);
            }
        });
    }

    private void OnAudioErrorChanged(string error)
    {
        _audioStatus = string.IsNullOrWhiteSpace(error)
            ? "Oczekiwanie na sygnał audio"
            : "Audio: " + error;
        Dispatcher.UIThread.Post(() =>
        {
            if (_window?.IsVisible == true && _lastTuningContent is not null)
                _window.SetSpectrum(null, 48000, _lastTuningContent.ModeCode,
                    _lastTuningContent.Filters, _audioStatus);
        });
    }

    public void Dispose()
    {
        _disposed = true;
        _model.EncoderFunctionUsed -= OnEncoderFunctionUsed;
        _model.PropertyChanged -= OnPropertyChanged;
        EncoderKeyboardStateTracker.EscapePressed -= OnEscapePressed;
        _audio.ErrorChanged -= OnAudioErrorChanged;
        _audio.SpectrumUpdated -= OnSpectrumUpdated;
        _idleTimer.Stop();
        _fadeTimer.Stop();
        _window?.Close();
        _window = null;
        _audio.Dispose();
    }
}
