using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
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
    private const string RadioLabel = "FTX-1";
    private static readonly IReadOnlyDictionary<TrayIndicatorColor, Bitmap> StatusIcons =
        new Dictionary<TrayIndicatorColor, Bitmap>
        {
            [TrayIndicatorColor.Gray] = CreateStatusIcon(TrayIndicatorColor.Gray),
            [TrayIndicatorColor.Green] = CreateStatusIcon(TrayIndicatorColor.Green),
            [TrayIndicatorColor.Red] = CreateStatusIcon(TrayIndicatorColor.Red),
            [TrayIndicatorColor.Orange] = CreateStatusIcon(TrayIndicatorColor.Orange),
            [TrayIndicatorColor.Yellow] = CreateStatusIcon(TrayIndicatorColor.Yellow)
        };
    private readonly Application _application;
    private readonly MainWindow _window;
    private readonly MainViewModel _model;
    private readonly EncoderOsdService _osd;
    private readonly TrayIcon _icon;
    private readonly NativeMenu _menu;
    private readonly NativeMenuItem[] _statusItems;
    private readonly Dictionary<TrayRadioState, WindowIcon> _radioIcons = new();
    private readonly EventHandler _iconClicked;
    private readonly EventHandler _showMainClicked;
    private readonly EventHandler _showOsdClicked;
    private readonly EventHandler _settingsClicked;
    private readonly EventHandler _exitClicked;
    private readonly DispatcherTimer _sdrFreshnessTimer =
        new() { Interval = TimeSpan.FromMilliseconds(1) };
    private bool _disposed;
    private int _updatePending;
    private TrayRadioState? _currentRadioState;
    private string? _currentToolTip;

    internal SystemTrayController(Application application, MainWindow window, MainViewModel model,
        EncoderOsdService osd)
    {
        Dispatcher.UIThread.VerifyAccess();
        _application = application;
        _window = window;
        _model = model;
        _osd = osd;

        _statusItems =
        [
            CreateStatusItem(),
            CreateStatusItem(),
            CreateStatusItem(),
            CreateStatusItem(),
            CreateStatusItem(),
            CreateStatusItem(),
            CreateStatusItem()
        ];
        _menu = new NativeMenu();
        foreach (var item in _statusItems)
            _menu.Items.Add(item);
        _menu.Items.Add(new NativeMenuItemSeparator());

        _showMainClicked = (_, _) => _window.RestoreFromSystemTray();
        _showOsdClicked = (_, _) => _model.RequestTuningOsd();
        _settingsClicked = (_, _) => _window.ShowSettingsFromSystemTray();
        _exitClicked = (_, _) => ExitApplication();
        _menu.Items.Add(CreateCommand("Pokaż główne okno", _showMainClicked));
        _menu.Items.Add(CreateCommand("Pokaż OSD", _showOsdClicked));
        _menu.Items.Add(CreateCommand("Ustawienia", _settingsClicked));
        _menu.Items.Add(new NativeMenuItem
        {
            Header = LanguageService.TranslateStatus("Wyłącz FTX-1"),
            Command = _model.PowerOffRadioAndWaitCommand
        });
        _menu.Items.Add(CreateCommand("Zamknij aplikację", _exitClicked));

        _icon = new TrayIcon
        {
            ToolTipText = "FTX1Control",
            Menu = _menu,
            IsVisible = true
        };
        _iconClicked = (_, _) => _window.RestoreFromSystemTray();
        _icon.Clicked += _iconClicked;
        _model.PropertyChanged += OnModelPropertyChanged;
        _osd.SdrStatusChanged += OnSdrStatusChanged;
        _sdrFreshnessTimer.Tick += OnSdrFreshnessTimer;

        var trayRegistered = false;
        try
        {
            TrayIcon.SetIcons(application, new TrayIcons { _icon });
            trayRegistered = true;
            UpdateFromModel();
        }
        catch
        {
            if (trayRegistered)
                TrayIcon.SetIcons(application, null);
            Unsubscribe();
            _icon.Dispose();
            DisposeRadioIcons();
            DisposeStatusIcons();
            throw;
        }
    }

    internal NativeMenu Menu => _menu;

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
            return (TrayIndicatorColor.Red, "Błąd SDR");
        if (status.Lifecycle is SdrLifecycleState.Suspending or SdrLifecycleState.Suspended)
            return (TrayIndicatorColor.Gray, "Akwizycja SDR wstrzymana");
        if (!string.IsNullOrEmpty(status.Error))
            return (TrayIndicatorColor.Red, "Błąd SDR");
        if (status.Lifecycle == SdrLifecycleState.Rx2Only)
            return (TrayIndicatorColor.Yellow, "Tylko RX2");
        if (status.Lifecycle == SdrLifecycleState.Resuming)
            return (TrayIndicatorColor.Yellow, "Wznawianie akwizycji SDR");
        if (status.IsInitializing)
            return (TrayIndicatorColor.Yellow, "Trwa inicjalizacja SDR");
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
                : (TrayIndicatorColor.Gray, "Połączono, nieaktywne")
            : connecting
                ? (TrayIndicatorColor.Orange, "Łączenie")
                : (TrayIndicatorColor.Red, "Rozłączono");

    internal static (TrayIndicatorColor Indicator, string Text) GetTerminalPresentation(
        bool connected, bool configured, bool hasError) =>
        connected
            ? (TrayIndicatorColor.Green, "Połączono")
            : !configured
                ? (TrayIndicatorColor.Gray, "Wyłączone")
                : hasError
                    ? (TrayIndicatorColor.Red, "Błąd połączenia")
                    : (TrayIndicatorColor.Orange, "Łączenie");

    internal static (TrayIndicatorColor Indicator, string Text) GetLocalApiPresentation(
        bool enabled, string status, bool hasError)
    {
        if (!enabled)
            return (TrayIndicatorColor.Gray, "Wyłączone");
        if (status == LanguageService.TranslateStatus("Serwer uruchomiony"))
            return (TrayIndicatorColor.Green, "API gotowe");
        if (status == LanguageService.TranslateStatus("Błąd serwera") || hasError)
            return (TrayIndicatorColor.Red, "Błąd API");
        return (TrayIndicatorColor.Orange, "Uruchamianie");
    }

    internal static (TrayIndicatorColor Indicator, string Text) GetOmniRigPresentation(
        bool enabled, bool hasError, int clientCount) =>
        enabled
            ? (TrayIndicatorColor.Green, $"Uruchomiony (Klienci: {clientCount})")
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

    internal static NativeMenuItem CreateStatusItem() => new()
    {
        IsEnabled = true,
        Icon = StatusIcons[TrayIndicatorColor.Gray]
    };

    private static NativeMenuItem CreateCommand(string header, EventHandler handler)
    {
        var item = new NativeMenuItem { Header = LanguageService.TranslateStatus(header) };
        item.Click += handler;
        return item;
    }

    private static Bitmap CreateStatusIcon(TrayIndicatorColor indicator)
    {
        var bitmap = new RenderTargetBitmap(new PixelSize(12, 12));
        using (var context = bitmap.CreateDrawingContext())
            context.DrawEllipse(new SolidColorBrush(GetColor(indicator)), new Pen(Brushes.White, 1),
                new Point(6, 6), 4, 4);
        return bitmap;
    }

    private static Color GetColor(TrayIndicatorColor indicator) => indicator switch
    {
        TrayIndicatorColor.Green => Color.Parse("#41C76B"),
        TrayIndicatorColor.Red => Color.Parse("#E34B4B"),
        TrayIndicatorColor.Orange => Color.Parse("#F2A640"),
        TrayIndicatorColor.Yellow => Color.Parse("#F2D640"),
        _ => Color.Parse("#858B96")
    };

    private void OnModelPropertyChanged(object? sender, PropertyChangedEventArgs e) => RequestUpdate();
    private void OnSdrStatusChanged() => RequestUpdate();

    private void RequestUpdate()
    {
        if (_disposed)
            return;
        if (Dispatcher.UIThread.CheckAccess())
        {
            UpdateFromModel();
            return;
        }
        if (Interlocked.Exchange(ref _updatePending, 1) != 0)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            Interlocked.Exchange(ref _updatePending, 0);
            if (!_disposed)
                UpdateFromModel();
        });
    }

    private void UpdateFromModel()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_disposed)
            return;

        var radioState = GetRadioState(_model.IsConnected, _model.IsConnecting, _model.IsTransmitting);
        var radioDetails = GetRadioDetails(radioState);
        SetStatus(0, RadioLabel, radioDetails, GetRadioIndicator(radioState));

        var encoderStatus = GetEncoderPresentation(_model.IsEncoderConnected,
            _model.IsEncoderConnecting, _model.IsEncoderAvailable);
        SetStatus(1, "Enkoder", encoderStatus.Text, encoderStatus.Indicator);

        var terminalStatus = GetTerminalPresentation(_model.IsCallsignSerialConnected,
            _model.SelectedCallsignPort is not null, _model.HasCallsignSerialConnectionError);
        SetStatus(2, "FPGA LCD Terminal", terminalStatus.Text, terminalStatus.Indicator);

        var apiStatus = GetLocalApiPresentation(_model.IsLocalApiEnabled, _model.LocalApiStatus,
            _model.HasLocalApiSettingsError);
        SetStatus(3, "Stream Deck / API", apiStatus.Text, apiStatus.Indicator);

        var sdrStatus = _osd.GetSdrDataStatus();
        var sdrPresentation = GetSdrPresentation(_model.IsAnySdrEnabled, sdrStatus,
            _model.SdrDataTimeoutMilliseconds);
        SetStatus(4, _model.SdrConnectEnabled ? "SDRconnect"
            : _model.SdrSpectrumEnabled ? "SDRuno" : "Dane SDR", sdrPresentation.Text, sdrPresentation.Indicator);
        ScheduleSdrRefresh(sdrStatus);

        var omniRigStatus = GetOmniRigPresentation(_model.IsOmniRigServerEnabled,
            !string.IsNullOrWhiteSpace(_model.OmniRigSettingsError), _model.OmniRigActiveApplicationCount);
        SetStatus(5, "Serwer OmniRig", omniRigStatus.Text, omniRigStatus.Indicator);

        var arbitrationStatus = GetArbitrationPresentation(_model.IsOmniRigServerEnabled,
            _model.ArbitrationEnabled);
        SetStatus(6, "Arbitraż klientów", arbitrationStatus.Text, arbitrationStatus.Indicator);

        UpdateRadioIcon(radioState);
        UpdateToolTip(radioState, radioDetails);
        UpdateCommandLabels();
    }

    private void ScheduleSdrRefresh(SdrDataStatus status)
    {
        _sdrFreshnessTimer.Stop();
        if (!status.IsEnabled || !status.IsListening || !string.IsNullOrEmpty(status.Error))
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

    private void SetStatus(int index, string label, string value, TrayIndicatorColor indicator)
    {
        UpdateStatusItem(_statusItems[index], label, value, indicator);
    }

    internal static void UpdateStatusItem(NativeMenuItem item, string label, string value,
        TrayIndicatorColor indicator)
    {
        var header = $"{LanguageService.TranslateStatus(label)}: {LanguageService.TranslateStatus(value)}";
        if (!Equals(item.Header, header))
            item.Header = header;
        var icon = StatusIcons[indicator];
        if (!ReferenceEquals(item.Icon, icon))
            item.Icon = icon;
    }

    private string GetRadioDetails(TrayRadioState state)
    {
        var frequency = state is TrayRadioState.Receive or TrayRadioState.Transmit
            && _model.MainFrequencyHz is int frequencyHz
                ? $"{(frequencyHz / 1_000_000d).ToString("0.000", CultureInfo.InvariantCulture)} MHz"
                : "—";
        var mode = state is TrayRadioState.Receive or TrayRadioState.Transmit
            && _model.MainModeCode is char modeCode
                ? RadioCatParser.GetModeDisplay(modeCode) ?? "—"
                : "—";
        var stateText = state switch
        {
            TrayRadioState.Receive => "RX",
            TrayRadioState.Transmit => "TX",
            TrayRadioState.Connecting => "Łączenie",
            _ => GetDisconnectedRadioDetails(_model.ConnectionStatus)
        };
        return $"{LanguageService.TranslateStatus(stateText)} · {frequency} · {mode}";
    }

    internal static string GetDisconnectedRadioDetails(string connectionStatus) =>
        connectionStatus == LanguageService.TranslateStatus("OCZEKIWANIE NA RADIO")
        || connectionStatus == LanguageService.TranslateStatus("UTRACONO POŁĄCZENIE — OCZEKIWANIE")
        || connectionStatus == LanguageService.TranslateStatus("BŁĄD CAT")
            ? connectionStatus
            : LanguageService.TranslateStatus("Rozłączono");

    internal static TrayIndicatorColor GetRadioIndicator(TrayRadioState state) => state switch
    {
        TrayRadioState.Receive => TrayIndicatorColor.Green,
        TrayRadioState.Transmit or TrayRadioState.Disconnected => TrayIndicatorColor.Red,
        TrayRadioState.Connecting => TrayIndicatorColor.Orange,
        _ => TrayIndicatorColor.Gray
    };

    internal static TrayIndicatorColor GetRadioIconIndicator(TrayRadioState state) => state switch
    {
        TrayRadioState.Receive => TrayIndicatorColor.Green,
        TrayRadioState.Transmit => TrayIndicatorColor.Red,
        TrayRadioState.Connecting => TrayIndicatorColor.Orange,
        _ => TrayIndicatorColor.Gray
    };

    private void UpdateRadioIcon(TrayRadioState state)
    {
        if (_currentRadioState == state)
            return;
        if (!_radioIcons.TryGetValue(state, out var icon))
        {
            icon = CreateRadioIcon(state);
            _radioIcons.Add(state, icon);
        }
        _icon.Icon = icon;
        _currentRadioState = state;
    }

    private void UpdateToolTip(TrayRadioState state, string details)
    {
        var connection = state switch
        {
            TrayRadioState.Receive or TrayRadioState.Transmit => "Połączono",
            TrayRadioState.Connecting => "Łączenie",
            _ => GetDisconnectedRadioDetails(_model.ConnectionStatus)
        };
        var text = $"FTX1Control\n{LanguageService.TranslateStatus(connection)} · {details}";
        if (_currentToolTip == text)
            return;
        _icon.ToolTipText = text;
        _currentToolTip = text;
    }

    private void UpdateCommandLabels()
    {
        SetCommandHeader(8, "Pokaż główne okno");
        SetCommandHeader(9, "Pokaż OSD");
        SetCommandHeader(10, "Ustawienia");
        SetCommandHeader(11, "Wyłącz FTX-1");
        SetCommandHeader(12, "Zakończ");
    }

    private void SetCommandHeader(int index, string header)
    {
        if (_menu.Items[index] is NativeMenuItem item)
        {
            var translated = LanguageService.TranslateStatus(header);
            if (!Equals(item.Header, translated))
                item.Header = translated;
        }
    }

    private void ExitApplication()
    {
        _window.RequestExitFromSystemTray();
    }

    private static WindowIcon CreateRadioIcon(TrayRadioState state)
    {
        using var output = new MemoryStream(CreateRadioIconBytes(state), writable: false);
        return new WindowIcon(output);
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

    private void Unsubscribe()
    {
        _icon.Clicked -= _iconClicked;
        _model.PropertyChanged -= OnModelPropertyChanged;
        _osd.SdrStatusChanged -= OnSdrStatusChanged;
        _sdrFreshnessTimer.Tick -= OnSdrFreshnessTimer;
        _sdrFreshnessTimer.Stop();
        if (_menu.Items.Count >= 13)
        {
            if (_menu.Items[8] is NativeMenuItem showMain) showMain.Click -= _showMainClicked;
            if (_menu.Items[9] is NativeMenuItem showOsd) showOsd.Click -= _showOsdClicked;
            if (_menu.Items[10] is NativeMenuItem settingsItem) settingsItem.Click -= _settingsClicked;
            if (_menu.Items[12] is NativeMenuItem exit) exit.Click -= _exitClicked;
        }
    }

    private void DisposeRadioIcons()
    {
        foreach (var icon in _radioIcons.Values)
            if (icon is IDisposable disposable)
                disposable.Dispose();
        _radioIcons.Clear();
        _currentRadioState = null;
    }

    private static void DisposeStatusIcons()
    {
        foreach (var icon in StatusIcons.Values)
            icon.Dispose();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Unsubscribe();
        TrayIcon.SetIcons(_application, null);
        _icon.Dispose();
        DisposeRadioIcons();
        DisposeStatusIcons();
    }
}
