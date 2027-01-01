using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FTX1Control.Models;
using FTX1Control.ViewModels;
using FTX1Control.Views;

[assembly: InternalsVisibleTo("ConnectionTimeoutChecks")]

namespace FTX1Control.Services;

internal enum TrayIndicatorColor
{
    Gray,
    Green,
    Red,
    Orange,
    Yellow
}

internal enum TrayRadioState
{
    Disconnected,
    Connecting,
    Receive,
    Transmit
}

internal sealed class SystemTrayController : IDisposable
{
    private const string RadioIconUri = "avares://FTX1Control/Assets/ftx1-radio.ico";
    private readonly MainWindow _window;
    private readonly MainViewModel _model;
    private readonly EncoderOsdService _osd;
    private readonly WindowsTrayIcon _icon;
    private readonly Dictionary<TrayRadioState, byte[]> _radioIcons = new();
    private TrayControlPanel? _panel;
    private readonly DispatcherTimer _sdrFreshnessTimer =
        new() { Interval = TimeSpan.FromMilliseconds(1) };
    private bool _disposed;
    private int _updatePending;
    private TrayRadioState? _currentRadioState;
    private string? _currentToolTip;

    internal SystemTrayController(MainWindow window, MainViewModel model,
        EncoderOsdService osd)
    {
        Dispatcher.UIThread.VerifyAccess();
        _window = window;
        _model = model;
        _osd = osd;

        _icon = new WindowsTrayIcon(RestoreMainWindow, TogglePanel);
        try
        {
            UpdateFromModel();
        }
        catch
        {
            _icon.Dispose();
            throw;
        }

        _window.Closed += OnMainWindowClosed;
        _model.PropertyChanged += OnModelPropertyChanged;
        _sdrFreshnessTimer.Tick += OnSdrFreshnessTimer;
    }

    private void RestoreMainWindow()
    {
        _panel?.Close();
        _window.RestoreFromSystemTray();
    }

    private void OnMainWindowClosed(object? sender, EventArgs e) => Dispose();

    private void TogglePanel(PixelRect anchor)
    {
        if (_panel is not null)
        {
            _panel.Close();
            return;
        }

        var version = typeof(SystemTrayController).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .First(attribute => attribute.Key == "BuildNumber").Value;
        var panel = new TrayControlPanel(RadioIconUri, version ?? string.Empty,
            _window.RestoreFromSystemTray, _window.ResetWindowPosition, _model.RequestTuningOsd, _window.ShowSettingsFromSystemTray,
            _model.PowerOffRadioAndWaitCommand, _window.RequestExitFromSystemTray, _model);
        _panel = panel;
        panel.Closed += OnPanelClosed;
        _osd.SdrStatusChanged += OnSdrStatusChanged;
        try
        {
            UpdateFromModel();
            panel.ShowAt(anchor);
        }
        catch
        {
            panel.Close();
            throw;
        }
    }

    private void OnPanelClosed(object? sender, EventArgs e)
    {
        if (sender is TrayControlPanel panel)
            panel.Closed -= OnPanelClosed;
        _panel = null;
        _osd.SdrStatusChanged -= OnSdrStatusChanged;
        _sdrFreshnessTimer.Stop();
    }

    internal static TrayRadioState GetRadioState(bool isConnected, bool isConnecting, bool isTransmitting) =>
        isConnected
            ? isTransmitting ? TrayRadioState.Transmit : TrayRadioState.Receive
            : isConnecting ? TrayRadioState.Connecting : TrayRadioState.Disconnected;

    internal static (TrayIndicatorColor Indicator, string Text) GetSdrPresentation(
        bool enabled, SdrDataStatus status, int timeoutMilliseconds)
    {
        if (!enabled)
            return (TrayIndicatorColor.Gray, "Wyłączone");
        if (status.Lifecycle == SdrLifecycleState.Faulted)
            return (TrayIndicatorColor.Red, "Błąd");
        if (status.Lifecycle is SdrLifecycleState.Suspending or SdrLifecycleState.Suspended)
            return (TrayIndicatorColor.Gray, "Wstrzymano");
        if (!string.IsNullOrEmpty(status.Error))
            return (TrayIndicatorColor.Red, "Błąd");
        if (status.Lifecycle == SdrLifecycleState.Rx2Only)
            return (TrayIndicatorColor.Yellow, "Tylko RX2");
        if (status.Lifecycle == SdrLifecycleState.SuspensionPending)
            return (TrayIndicatorColor.Yellow, "Wstrzymywanie");
        if (status.Lifecycle == SdrLifecycleState.Resuming)
            return (TrayIndicatorColor.Yellow, "Wznawianie");
        if (status.IsInitializing)
            return (TrayIndicatorColor.Yellow, "Inicjalizacja");
        if (status.HasCurrentData)
            return (TrayIndicatorColor.Green, "Odbieranie danych");
        if (!status.IsListening)
            return (TrayIndicatorColor.Orange, "Uruchamianie");
        if (status.HasReceivedData)
            return (TrayIndicatorColor.Red, "Utracono dane");

        return status.TimeWithoutDataMilliseconds >= timeoutMilliseconds
            ? (TrayIndicatorColor.Red, "Brak danych")
            : (TrayIndicatorColor.Orange, "Oczekiwanie na dane");
    }

    internal static (TrayIndicatorColor Indicator, string Text) GetEncoderPresentation(
        bool connected, bool connecting, bool available) =>
        connected
            ? available
                ? (TrayIndicatorColor.Green, "Połączono")
                : (TrayIndicatorColor.Gray, "Nieaktywny")
            : connecting
                ? (TrayIndicatorColor.Orange, "Łączenie")
                : (TrayIndicatorColor.Red, "Rozłączono");

    internal static (TrayIndicatorColor Indicator, string Text) GetTerminalPresentation(
        bool connected, bool configured, bool hasError, bool suspended = false) =>
        !configured ? (TrayIndicatorColor.Gray, "Wyłączone")
            : hasError ? (TrayIndicatorColor.Red, "Błąd połączenia")
            : suspended ? (TrayIndicatorColor.Gray, "Wstrzymano")
            : connected ? (TrayIndicatorColor.Green, "Połączono")
            : (TrayIndicatorColor.Orange, "Łączenie");

    internal static (TrayIndicatorColor Indicator, string Text) GetLocalApiPresentation(
        bool enabled, string status, bool hasError)
    {
        if (!enabled)
            return (TrayIndicatorColor.Gray, "Wyłączone");
        if (status == LanguageService.TranslateStatus("Serwer uruchomiony"))
            return (TrayIndicatorColor.Green, "Gotowe");
        if (status == LanguageService.TranslateStatus("Błąd serwera") || hasError)
            return (TrayIndicatorColor.Red, "Błąd");
        return (TrayIndicatorColor.Orange, "Uruchamianie");
    }

    internal static (TrayIndicatorColor Indicator, string Text) GetOmniRigPresentation(
        bool enabled, bool hasError, int clientCount) =>
        enabled
            ? (TrayIndicatorColor.Green, $"Klienci: {clientCount}")
            : hasError
                ? (TrayIndicatorColor.Red, "Błąd serwera")
                : (TrayIndicatorColor.Gray, "Wyłączony");

    internal static (TrayIndicatorColor Indicator, string Text) GetArbitrationPresentation(
        bool serverEnabled, bool arbitrationEnabled) =>
        serverEnabled && arbitrationEnabled
            ? (TrayIndicatorColor.Green, "Włączony")
            : serverEnabled
                ? (TrayIndicatorColor.Gray, "Wyłączony")
                : (TrayIndicatorColor.Gray, "Nieaktywny");

    private static Color GetColor(TrayIndicatorColor indicator) => indicator switch
    {
        TrayIndicatorColor.Green => Color.Parse("#41C76B"),
        TrayIndicatorColor.Red => Color.Parse("#E34B4B"),
        TrayIndicatorColor.Orange => Color.Parse("#F2A640"),
        TrayIndicatorColor.Yellow => Color.Parse("#F2D640"),
        _ => Color.Parse("#858B96")
    };

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case null or "":
            case nameof(MainViewModel.IsConnected):
            case nameof(MainViewModel.IsConnecting):
            case nameof(MainViewModel.IsTransmitting):
            case nameof(MainViewModel.ConnectionStatus):
            case nameof(MainViewModel.TransmitVfo):
            case nameof(MainViewModel.MainFrequencyHz):
            case nameof(MainViewModel.SubFrequencyHz):
            case nameof(MainViewModel.MainModeCode):
            case nameof(MainViewModel.SubModeCode):
            case nameof(MainViewModel.SelectedLanguageIndex):
                RequestUpdate();
                break;
            case nameof(MainViewModel.IsEncoderConnected):
            case nameof(MainViewModel.IsEncoderConnecting):
            case nameof(MainViewModel.IsEncoderAvailable):
            case nameof(MainViewModel.IsCatDisconnecting):
            case nameof(MainViewModel.IsCallsignSerialConnected):
            case nameof(MainViewModel.SelectedCallsignPort):
            case nameof(MainViewModel.HasCallsignSerialConnectionError):
            case nameof(MainViewModel.IsLocalApiEnabled):
            case nameof(MainViewModel.LocalApiStatus):
            case nameof(MainViewModel.HasLocalApiSettingsError):
            case nameof(MainViewModel.SdrConnectEnabled):
            case nameof(MainViewModel.SdrSpectrumEnabled):
            case nameof(MainViewModel.SdrDataTimeoutMilliseconds):
            case nameof(MainViewModel.IsOmniRigServerEnabled):
            case nameof(MainViewModel.OmniRigSettingsError):
            case nameof(MainViewModel.OmniRigActiveApplicationCount):
            case nameof(MainViewModel.ArbitrationEnabled):
                if (_panel is not null) RequestUpdate();
                break;
        }
    }

    private void OnSdrStatusChanged() => RequestUpdate();

    private void RequestUpdate()
    {
        if (_disposed)
            return;
        if (Interlocked.Exchange(ref _updatePending, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _updatePending, 0);
            if (!_disposed)
                UpdateFromModel();
        }, DispatcherPriority.Background);
    }

    private void UpdateFromModel()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_disposed)
            return;

        var radioState = GetRadioState(_model.IsConnected, _model.IsConnecting, _model.IsTransmitting);
        var radio = GetRadioReadout(radioState, _model.TransmitVfo, _model.MainFrequencyHz,
            _model.SubFrequencyHz, _model.MainModeCode, _model.SubModeCode);
        var status = GetRadioStatus(radioState, _model.ConnectionStatus);
        var tooltipStatus = radioState switch
        {
            TrayRadioState.Connecting => LanguageService.TranslateStatus("Łączenie"),
            TrayRadioState.Disconnected when _model.ConnectionStatus != LanguageService.TranslateStatus("OCZEKIWANIE NA RADIO")
                && status.Indicator != TrayIndicatorColor.Red => LanguageService.TranslateStatus("Rozłączono"),
            _ => status.Text
        };
        var tooltip = $"FTX1Control\n{tooltipStatus}";
        if (radio.Frequency != "—")
            tooltip += $" · {radio.Frequency} MHz · {radio.Mode} · {radio.Receiver}";
        UpdateTrayIcon(radioState, tooltip);

        if (_panel is { } panel)
        {
            panel.UpdateLanguage();
            UpdatePanel(panel, radio, status);
        }
    }

    private void UpdatePanel(TrayControlPanel panel, (string Frequency, string Receiver, string Mode) radio,
        (TrayIndicatorColor Indicator, string Text) status)
    {
        panel.SetRadio(radio.Frequency, radio.Receiver, radio.Mode, status.Text, status.Indicator);
        var encoderStatus = GetEncoderPresentation(_model.IsEncoderConnected,
            _model.IsEncoderConnecting, _model.IsEncoderAvailable);
        SetStatus(0, "Enkoder", encoderStatus);

        var terminalStatus = GetTerminalPresentation(_model.IsCallsignSerialConnected,
            _model.SelectedCallsignPort is not null, _model.HasCallsignSerialConnectionError,
            _model.IsCallsignTerminalSuspended);
        SetStatus(1, "FPGA LCD Terminal", terminalStatus);

        var apiStatus = GetLocalApiPresentation(_model.IsLocalApiEnabled, _model.LocalApiStatus,
            _model.HasLocalApiSettingsError);
        SetStatus(2, "Stream Deck / API", apiStatus);

        var sdrStatus = _osd.GetSdrDataStatus();
        var sdrPresentation = GetSdrPresentation(_model.IsAnySdrEnabled, sdrStatus,
            _model.SdrDataTimeoutMilliseconds);
        SetStatus(3, !_model.SdrConnectEnabled && _model.SdrSpectrumEnabled ? "SDRuno" : "SDRconnect", sdrPresentation);
        ScheduleSdrRefresh(sdrStatus);

        var omniRigStatus = GetOmniRigPresentation(_model.IsOmniRigServerEnabled,
            !string.IsNullOrWhiteSpace(_model.OmniRigSettingsError), _model.OmniRigActiveApplicationCount);
        SetStatus(4, "Serwer OmniRig", omniRigStatus);

        var arbitrationStatus = GetArbitrationPresentation(_model.IsOmniRigServerEnabled,
            _model.ArbitrationEnabled);
        SetStatus(5, "Arbitraż klientów", arbitrationStatus);

        void SetStatus(int index, string label, (TrayIndicatorColor Indicator, string Text) presentation) =>
            panel.SetStatus(index, label, TranslatePanelStatus(presentation.Text), presentation.Indicator);
    }

    private static string TranslatePanelStatus(string status) =>
        !LanguageService.IsEnglish ? status : status switch
        {
            "Błąd" => "Error",
            "Wstrzymano" => "Paused",
            "Wznawianie" => "Resuming",
            "Wstrzymywanie" => "Pausing",
            "Inicjalizacja" => "Initializing",
            "Gotowe" => "Ready",
            _ => LanguageService.TranslateStatus(status)
        };

    // Existing freshness deadline, valid only while the panel is open. It does not read hardware.
    private void ScheduleSdrRefresh(SdrDataStatus status)
    {
        _sdrFreshnessTimer.Stop();
        if (!status.IsEnabled || !status.IsListening || !string.IsNullOrEmpty(status.Error)
            || status.IsInitializing || status.Lifecycle != SdrLifecycleState.Active)
            return;
        var ageMilliseconds = status.HasReceivedData
            ? status.DataAgeMilliseconds
            : status.TimeWithoutDataMilliseconds;
        var remainingMilliseconds = _model.SdrDataTimeoutMilliseconds - ageMilliseconds;
        if (remainingMilliseconds <= 0)
            return;
        _sdrFreshnessTimer.Interval = TimeSpan.FromMilliseconds(remainingMilliseconds + 1);
        _sdrFreshnessTimer.Start();
    }

    private void OnSdrFreshnessTimer(object? sender, EventArgs e)
    {
        _sdrFreshnessTimer.Stop();
        UpdateFromModel();
    }

    internal static (string Frequency, string Receiver, string Mode) GetRadioReadout(
        TrayRadioState state, int? vfo, int? mainFrequency, int? subFrequency, char? mainMode, char? subMode)
    {
        if (state is not (TrayRadioState.Receive or TrayRadioState.Transmit) || vfo is not (0 or 1))
            return ("—", string.Empty, string.Empty);

        var frequency = vfo == 0 ? mainFrequency : subFrequency;
        var mode = vfo == 0 ? mainMode : subMode;
        return (frequency is > 0 ? (frequency.Value / 1_000_000m).ToString("0.000000", CultureInfo.InvariantCulture) : "—",
            vfo == 0 ? "MAIN" : "SUB", mode is char code ? RadioCatParser.GetModeDisplay(code) ?? "—" : "—");
    }

    internal static (TrayIndicatorColor Indicator, string Text) GetRadioStatus(
        TrayRadioState state, string connectionStatus)
    {
        if (state is TrayRadioState.Receive or TrayRadioState.Transmit)
            return (GetRadioIconIndicator(state), $"{(state == TrayRadioState.Receive ? "RX" : "TX")} · {LanguageService.TranslateStatus("Połączono")}");

        var lost = connectionStatus == LanguageService.TranslateStatus("UTRACONO POŁĄCZENIE — OCZEKIWANIE");
        var error = connectionStatus == LanguageService.TranslateStatus("BŁĄD CAT");
        return (lost || error ? TrayIndicatorColor.Red : TrayIndicatorColor.Orange,
            error ? (LanguageService.IsEnglish ? "CAT error" : "Błąd CAT")
            : lost ? (LanguageService.IsEnglish ? "Connection lost" : "Utracono połączenie")
            : LanguageService.IsEnglish ? "Waiting for radio" : "Oczekiwanie na radio");
    }

    internal static TrayIndicatorColor GetRadioIconIndicator(TrayRadioState state) => state switch
    {
        TrayRadioState.Receive => TrayIndicatorColor.Green,
        TrayRadioState.Transmit => TrayIndicatorColor.Red,
        TrayRadioState.Connecting => TrayIndicatorColor.Orange,
        _ => TrayIndicatorColor.Gray
    };

    private void UpdateTrayIcon(TrayRadioState state, string tooltip)
    {
        if (_currentRadioState == state && _currentToolTip == tooltip)
            return;
        byte[]? icon = null;
        if (_currentRadioState != state && !_radioIcons.TryGetValue(state, out icon))
        {
            icon = CreateRadioIconBytes(state);
            _radioIcons.Add(state, icon);
        }
        _icon.Update(icon, tooltip);
        _currentRadioState = state;
        _currentToolTip = tooltip;
    }

    // The bundled ICO contains PNG frames. Prefer the closest size, favoring a larger
    // image over a smaller one if two frames are equally close.
    internal static ReadOnlySpan<byte> GetIconFrame(byte[] ico, int pixels)
    {
        var count = BinaryPrimitives.ReadUInt16LittleEndian(ico.AsSpan(4, 2));
        var entry = 6;
        var best = int.MaxValue;
        for (var index = 0; index < count; index++)
        {
            var offset = 6 + index * 16;
            var width = ico[offset] == 0 ? 256 : ico[offset];
            var score = Math.Abs(width - pixels) * 2 + (width < pixels ? 1 : 0);
            if (score >= best) continue;
            best = score;
            entry = offset;
        }
        var length = BinaryPrimitives.ReadInt32LittleEndian(ico.AsSpan(entry + 8, 4));
        var start = BinaryPrimitives.ReadInt32LittleEndian(ico.AsSpan(entry + 12, 4));
        return ico.AsSpan(start, length);
    }

    internal static byte[] CreateRadioIconBytes(TrayRadioState state)
    {
        using var iconStream = AssetLoader.Open(new Uri(RadioIconUri));
        using var source = new MemoryStream();
        iconStream.CopyTo(source);
        var sourceBytes = source.ToArray();
        if (sourceBytes.Length < 6 || BinaryPrimitives.ReadUInt16LittleEndian(sourceBytes.AsSpan(0, 2)) != 0
            || BinaryPrimitives.ReadUInt16LittleEndian(sourceBytes.AsSpan(2, 2)) != 1)
            throw new InvalidDataException("The FTX1Control tray icon has an invalid ICO header.");

        var imageCount = BinaryPrimitives.ReadUInt16LittleEndian(sourceBytes.AsSpan(4, 2));
        var directoryLength = 6 + imageCount * 16;
        if (imageCount == 0 || sourceBytes.Length < directoryLength)
            throw new InvalidDataException("The FTX1Control tray icon has no valid image entries.");

        var images = new List<byte[]>(imageCount);
        for (var index = 0; index < imageCount; index++)
        {
            var entryOffset = 6 + index * 16;
            var imageLength = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(sourceBytes.AsSpan(entryOffset + 8, 4)));
            var imageOffset = checked((int)BinaryPrimitives.ReadUInt32LittleEndian(sourceBytes.AsSpan(entryOffset + 12, 4)));
            if (imageLength <= 0 || imageOffset < directoryLength || imageOffset > sourceBytes.Length - imageLength)
                throw new InvalidDataException("The FTX1Control tray icon contains an invalid image entry.");

            using var png = new MemoryStream(sourceBytes, imageOffset, imageLength, writable: false);
            using var bitmap = new Bitmap(png);
            var width = bitmap.PixelSize.Width;
            var height = bitmap.PixelSize.Height;
            using var rendered = new RenderTargetBitmap(new PixelSize(width, height));
            using (var context = rendered.CreateDrawingContext())
            {
                context.DrawImage(bitmap, new Rect(0, 0, width, height));
                var radius = Math.Max(2, width * 0.13);
                var inset = Math.Max(1, width * 0.045);
                var center = new Point(width - inset - radius, height - inset - radius);
                context.DrawEllipse(new SolidColorBrush(GetColor(GetRadioIconIndicator(state))),
                    new Pen(Brushes.White, Math.Max(0.75, width * 0.035)), center, radius, radius);
            }
            using var encoded = new MemoryStream();
            rendered.Save(encoded, new PngBitmapEncoderOptions());
            images.Add(encoded.ToArray());
        }

        var outputLength = directoryLength;
        foreach (var image in images)
            outputLength = checked(outputLength + image.Length);
        var iconBytes = new byte[outputLength];
        sourceBytes.AsSpan(0, directoryLength).CopyTo(iconBytes);
        var imagePosition = directoryLength;
        for (var index = 0; index < images.Count; index++)
        {
            var entryOffset = 6 + index * 16;
            BinaryPrimitives.WriteUInt32LittleEndian(iconBytes.AsSpan(entryOffset + 8, 4),
                checked((uint)images[index].Length));
            BinaryPrimitives.WriteUInt32LittleEndian(iconBytes.AsSpan(entryOffset + 12, 4),
                checked((uint)imagePosition));
            images[index].CopyTo(iconBytes, imagePosition);
            imagePosition += images[index].Length;
        }

        return iconBytes;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _window.Closed -= OnMainWindowClosed;
        _model.PropertyChanged -= OnModelPropertyChanged;
        _panel?.Close();
        _sdrFreshnessTimer.Tick -= OnSdrFreshnessTimer;
        _sdrFreshnessTimer.Stop();
        _icon.Dispose();
    }
}
