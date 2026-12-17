using Avalonia.Threading;
using FTX1Control.Services;
using System;
using System.Diagnostics;
using System.IO;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.ViewModels;

public partial class MainViewModel
{
    private Log4OmAdifReceiver? _log4OmReceiver;
    private int? _activeLog4OmReceivePort;
    private int _log4OmReceiverGeneration;
    private Log4OmAdifContact? _log4OmContact;
    private Timer? _log4OmDisplayTimer;
    private long _log4OmContactTimestamp;
    private volatile bool _pinnedCallsignVisible;
    private int _pinnedDisplayGeneration;
    private string _log4OmReceiverError = string.Empty;
    private long _log4OmLastReceiverWarning;

    public string Log4OmReceiverError
    {
        get => LanguageService.TranslateStatus(_log4OmReceiverError);
        private set
        {
            if (SetProperty(ref _log4OmReceiverError, value))
                OnPropertyChanged(nameof(HasLog4OmReceiverError));
        }
    }

    public bool HasLog4OmReceiverError => _log4OmReceiverError.Length > 0;
    public event Action<string>? Log4OmMessageReceived;

    internal async Task SendSelectedCallsignToLog4OmAsync()
    {
        var callsign = GetSelectedTransmitPinnedFrequency()?.CallSign;
        if (string.IsNullOrWhiteSpace(callsign) || _savedLog4OmSettings is not { Port: > 0 } settings)
            return;

        try
        {
            if (await Log4OmRemoteControl.IsAliveAsync(settings))
                await SendCallsignToLog4OmAsync(callsign);
        }
        catch (Exception exception) when (exception is SocketException or IOException or InvalidOperationException
            or OperationCanceledException or ArgumentException)
        {
            Trace.TraceError($"Unable to send selected callsign to Log4OM 2: {exception}");
        }
    }

    private void ApplyLog4OmReceiver()
    {
        var settings = _savedLog4OmSettings;
        if (settings?.ReceiveEnabled == true && _activeLog4OmReceivePort == settings.ReceivePort)
        {
            ScheduleLog4OmDisplayTimeout();
            return;
        }

        DisposeLog4OmReceiver();
        UpdateCallsignSerial();
        Log4OmReceiverError = string.Empty;
        if (settings?.ReceiveEnabled != true) return;

        var generation = _log4OmReceiverGeneration;
        var starting = true;
        var startingThread = Environment.CurrentManagedThreadId;
        Exception? initialFailure = null;
        void ReportFailure(Exception exception)
        {
            if (_isDisposed || generation != _log4OmReceiverGeneration) return;
            if (_log4OmLastReceiverWarning == 0
                || Stopwatch.GetElapsedTime(_log4OmLastReceiverWarning) >= TimeSpan.FromSeconds(30))
            {
                Trace.TraceError($"Log4OM ADIF receiver failed: {exception}");
                _log4OmLastReceiverWarning = Stopwatch.GetTimestamp();
            }
            Log4OmReceiverError = $"Błąd odbiornika Log4OM 2: {exception.Message}";
            ClearLog4OmContact();
            UpdateCallsignSerial();
        }

        _log4OmReceiver = new Log4OmAdifReceiver(settings.ReceivePort,
            contact =>
            {
                var displayGeneration = Volatile.Read(ref _pinnedDisplayGeneration);
                var displayWasOccupied = _pinnedCallsignVisible;
                Dispatcher.UIThread.Post(() =>
                {
                    if (_isDisposed || generation != _log4OmReceiverGeneration) return;
                    Log4OmMessageReceived?.Invoke(contact.Callsign);
                    if (!_isDisposed && !displayWasOccupied && displayGeneration == _pinnedDisplayGeneration)
                        ReceiveLog4OmContact(contact);
                });
            },
            exception =>
            {
                if (Volatile.Read(ref starting) && Environment.CurrentManagedThreadId == startingThread)
                    initialFailure = exception;
                else
                    Dispatcher.UIThread.Post(() => ReportFailure(exception));
            },
            () => Dispatcher.UIThread.Post(() =>
            {
                if (!_isDisposed && generation == _log4OmReceiverGeneration)
                    Log4OmReceiverError = string.Empty;
            }));
        Volatile.Write(ref starting, false);
        _activeLog4OmReceivePort = settings.ReceivePort;
        if (initialFailure is not null)
            ReportFailure(initialFailure);
    }

    private void ReceiveLog4OmContact(Log4OmAdifContact contact)
    {
        if (GetSelectedTransmitPinnedFrequency()?.IsCallSignDisplayVisible == true) return;
        _log4OmContact = contact;
        _log4OmContactTimestamp = Stopwatch.GetTimestamp();
        ScheduleLog4OmDisplayTimeout();
        UpdateCallsignSerial();
    }

    private void ScheduleLog4OmDisplayTimeout()
    {
        if (_log4OmContact is null) return;
        var seconds = _savedLog4OmSettings?.DisplayTimeoutSeconds ?? Log4OmSettingsStore.DefaultDisplayTimeoutSeconds;
        var remaining = TimeSpan.FromSeconds(seconds) - Stopwatch.GetElapsedTime(_log4OmContactTimestamp);
        if (remaining <= TimeSpan.Zero)
        {
            ClearLog4OmContact();
            UpdateCallsignSerial();
            return;
        }

        _log4OmDisplayTimer ??= new Timer(_ => Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed) ScheduleLog4OmDisplayTimeout();
        }), null, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _log4OmDisplayTimer.Change(remaining, Timeout.InfiniteTimeSpan);
    }

    private void ClearLog4OmContact()
    {
        _log4OmDisplayTimer?.Change(Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        _log4OmContact = null;
    }

    private void DisposeLog4OmReceiver()
    {
        _log4OmReceiverGeneration++;
        _log4OmReceiver?.Dispose();
        _log4OmReceiver = null;
        _activeLog4OmReceivePort = null;
        ClearLog4OmContact();
        _log4OmDisplayTimer?.Dispose();
        _log4OmDisplayTimer = null;
    }
}
