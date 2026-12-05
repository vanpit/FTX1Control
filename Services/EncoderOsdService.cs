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
    private EncoderOsdWindow? _window;
    private bool _disposed;

    public EncoderOsdService(MainViewModel model)
    {
        _model = model;
        _model.EncoderFunctionUsed += OnEncoderFunctionUsed;
        _model.PropertyChanged += OnPropertyChanged;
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
        }
    }

    public void Dispose()
    {
        _disposed = true;
        _model.EncoderFunctionUsed -= OnEncoderFunctionUsed;
        _model.PropertyChanged -= OnPropertyChanged;
        _idleTimer.Stop();
        _fadeTimer.Stop();
        _window?.Close();
        _window = null;
    }
}
