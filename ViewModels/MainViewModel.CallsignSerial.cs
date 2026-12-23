using Avalonia.Threading;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FTX1Control.Services;
using FTX1Control.Models;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Security;
using System.Text.Json;
using static FTX1Control.Models.RadioCatParser;

namespace FTX1Control.ViewModels;

public partial class MainViewModel
{
    private readonly CallsignSerialSettingsStore _callsignSerialSettingsStore;
    private readonly CallsignSerialConnection _callsignSerial = new();
    private readonly HashSet<PinnedFrequencyViewModel> _observedPinnedFrequencies = new();
    private string? _selectedCallsignPort;
    private string _selectedCallsignBaudRate = "115200";
    private bool _externalSpectrumEnabled;
    private string _callsignSerialSettingsError = string.Empty;
    private string _callsignSerialDiagnosticsError = string.Empty;
    private string _callsignSerialConnectionError = string.Empty;
    private bool _refreshingCallsignPorts;
    private bool _callsignSerialInitialized;
    private bool _isCallsignSerialConnected;
    private HdmiStatusPanelSettings _statusPanelSettings = CreateDefaultStatusPanelSettings();
    private readonly HdmiStatusSMeterPeakWindow[] _statusPanelSMeterPeaks = [new(), new()];
    private readonly DispatcherTimer _statusPanelSMeterTimer = new();
    private long? _statusPanelSMeterDeadline;

    private static HdmiStatusPanelSettings CreateDefaultStatusPanelSettings() =>
        new(Enabled: false,
            FieldCount: 5,
            ParameterIds: HdmiStatusPanelCatalog.DefaultIds.ToArray(),
            AutoScale: true,
            AutoShortenLabels: true,
            LabelScale: 2,
            ValueScale: 4,
            LeftMargin: 16,
            RightMargin: 16,
            TopMargin: 16,
            VerticalGap: 8,
            HorizontalGap: 16,
            LayoutMode: HdmiStatusLayoutMode.Equal);

    [ObservableProperty]
    private HdmiBottomPanelMode _bottomPanelMode = HdmiBottomPanelMode.AudioSpectrum;

    [ObservableProperty]
    private int _waterfallFramesPerSecond = 20;

    [ObservableProperty]
    private int _waterfallWidthHz = 20_000;

    [ObservableProperty]
    private int _hdmiAutoOffMinutes;

    public int BottomPanelModeIndex
    {
        get => (int)BottomPanelMode;
        set
        {
            if (Enum.IsDefined(typeof(HdmiBottomPanelMode), value))
                BottomPanelMode = (HdmiBottomPanelMode)value;
        }
    }

    public bool IsSdrWaterfallMode => BottomPanelMode == HdmiBottomPanelMode.SdrWaterfall;

    public int WaterfallWidthIndex
    {
        get
        {
            var index = Array.IndexOf(FpgaWaterfallProtocol.WidthOptionsHz, WaterfallWidthHz);
            return index >= 0 ? index : 3;
        }
        set
        {
            if (value is >= 0 and < 9)
                WaterfallWidthHz = FpgaWaterfallProtocol.WidthOptionsHz[value];
        }
    }

    public IReadOnlyList<CallsignColorOption> CallsignColors { get; } = new CallsignColorOption[]
    {
        new(0xFF, "#FFFFFF", "Biały", "White"),
        new(0xE0, "#FF0000", "Czerwony", "Red"),
        new(0xFC, "#FFFF00", "Żółty", "Yellow"),
        new(0x1C, "#00FF00", "Zielony", "Green"),
        new(0x1F, "#00FFFF", "Turkusowy", "Cyan"),
        new(0x03, "#0000FF", "Niebieski", "Blue"),
        new(0xE3, "#FF00FF", "Fioletowy", "Magenta"),
        new(0xF0, "#FF9200", "Pomarańczowy", "Orange")
    };
    private CallsignColorOption? _prefixColor;
    private CallsignColorOption? _digitsColor;
    private CallsignColorOption? _suffixColor;
    private readonly CallsignColorOption _defaultFrequencyColor = new(0, "#4080FF", "Niebieski (domyślny)", "Blue (default)");
    private IReadOnlyList<CallsignColorOption>? _frequencyColorOptions;
    private CallsignColorOption? _frequencyColor;
    private CallsignColorOption? _tuneColor;
    private CallsignColorOption? _tuneFrequencyColor;

    public IReadOnlyList<CallsignColorOption> FrequencyColorOptions =>
        _frequencyColorOptions ??= new[] { _defaultFrequencyColor }.Concat(CallsignColors).ToArray();

    public CallsignColorOption FrequencyColor
    {
        get => _frequencyColor ?? _defaultFrequencyColor;
        set { if (value is not null && SetProperty(ref _frequencyColor, value)) SaveAndUpdateCallsignSerial(); }
    }

    public CallsignColorOption TuneColor
    {
        get => _tuneColor ?? CallsignColors[0];
        set { if (value is not null && SetProperty(ref _tuneColor, value)) SaveAndUpdateCallsignSerial(); }
    }

    public CallsignColorOption TuneFrequencyColor
    {
        get => _tuneFrequencyColor ?? _defaultFrequencyColor;
        set { if (value is not null && SetProperty(ref _tuneFrequencyColor, value)) SaveAndUpdateCallsignSerial(); }
    }

    public CallsignColorOption PrefixColor
    {
        get => _prefixColor ?? CallsignColors[0];
        set { if (value is not null && SetProperty(ref _prefixColor, value)) SaveAndUpdateCallsignSerial(); }
    }
    public CallsignColorOption DigitsColor
    {
        get => _digitsColor ?? CallsignColors[0];
        set { if (value is not null && SetProperty(ref _digitsColor, value)) SaveAndUpdateCallsignSerial(); }
    }
    public CallsignColorOption SuffixColor
    {
        get => _suffixColor ?? CallsignColors[0];
        set { if (value is not null && SetProperty(ref _suffixColor, value)) SaveAndUpdateCallsignSerial(); }
    }

    internal bool IsCallsignTerminalSuspended => _callsignSerial.IsSuspended;

    public bool IsCallsignSerialConnected
    {
        get => _isCallsignSerialConnected;
        private set
        {
            if (SetProperty(ref _isCallsignSerialConnected, value))
                OnPropertyChanged(nameof(ConnectionIndicatorDeviceText));
        }
    }

    public string ConnectionIndicatorDeviceText =>
        IsCallsignSerialConnected ? "FTX-1 + TERM" : "FTX-1";

    public ObservableCollection<string> CallsignSerialPorts { get; } = new();
    public IReadOnlyList<string> CallsignSerialBaudRates { get; } = new[] { "115200", "3000000" };
    public string? SelectedCallsignPort
    {
        get => _selectedCallsignPort;
        set
        {
            if (!_refreshingCallsignPorts && SetProperty(ref _selectedCallsignPort, value))
                SaveAndUpdateCallsignSerial();
        }
    }

    public string SelectedCallsignBaudRate
    {
        get => _selectedCallsignBaudRate;
        set
        {
            if (value is null) return;
            if (!CallsignSerialBaudRates.Contains(value))
            {
                CallsignSerialSettingsError = "Nieobsługiwana prędkość portu wyświetlacza.";
                return;
            }
            if (SetProperty(ref _selectedCallsignBaudRate, value))
            {
                OnPropertyChanged(nameof(CanEnableExternalSpectrum));
                SaveAndUpdateCallsignSerial();
            }
        }
    }

    public bool CanEnableExternalSpectrum => SelectedCallsignBaudRate == "3000000";

    public bool ExternalSpectrumEnabled
    {
        get => _externalSpectrumEnabled;
        set
        {
            if (SetProperty(ref _externalSpectrumEnabled, value))
                SaveAndUpdateCallsignSerial();
        }
    }

    public IReadOnlyList<HdmiStatusParameter> StatusPanelParameters => HdmiStatusPanelCatalog.All;
    public IReadOnlyList<int> StatusPanelFieldCounts => [1, 2, 3, 4, 5, 6, 7, 8];
    public IReadOnlyList<int> StatusPanelFontScales => [1, 2, 3, 4, 6, 8];

    public bool StatusPanelEnabled
    {
        get => _statusPanelSettings.Enabled;
        set
        {
            if (_statusPanelSettings.Enabled == value) return;
            _statusPanelSettings = _statusPanelSettings with { Enabled = value };
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusPanelPreviewText));
            SaveAndUpdateCallsignSerial();
        }
    }

    public int StatusPanelFieldCount
    {
        get => _statusPanelSettings.FieldCount;
        set
        {
            value = Math.Clamp(value, 1, 8);
            if (_statusPanelSettings.FieldCount == value) return;
            var ids = _statusPanelSettings.ParameterIds?.ToArray() ?? HdmiStatusPanelCatalog.DefaultIds.ToArray();
            Array.Resize(ref ids, value);
            for (var i = 0; i < value; i++)
            {
                if (string.IsNullOrWhiteSpace(ids[i]))
                    ids[i] = HdmiStatusPanelCatalog.DefaultIds.ToArray()[i % 5];
            }
            _statusPanelSettings = _statusPanelSettings with { FieldCount = value, ParameterIds = ids };
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusPanelParameterIds));
            OnPropertyChanged(nameof(StatusPanelPreviewText));
            SaveAndUpdateCallsignSerial();
        }
    }

    public string[] StatusPanelParameterIds => _statusPanelSettings.ParameterIds?.ToArray()
        ?? HdmiStatusPanelCatalog.DefaultIds.ToArray();

    public bool StatusPanelAutoScale
    {
        get => _statusPanelSettings.AutoScale;
        set
        {
            if (_statusPanelSettings.AutoScale == value) return;
            _statusPanelSettings = _statusPanelSettings with { AutoScale = value };
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusPanelPreviewText));
            SaveAndUpdateCallsignSerial();
        }
    }

    public bool StatusPanelAutoShortenLabels
    {
        get => _statusPanelSettings.AutoShortenLabels;
        set
        {
            if (_statusPanelSettings.AutoShortenLabels == value) return;
            _statusPanelSettings = _statusPanelSettings with { AutoShortenLabels = value };
            OnPropertyChanged();
            OnPropertyChanged(nameof(StatusPanelPreviewText));
            SaveAndUpdateCallsignSerial();
        }
    }

    public int StatusPanelLabelScale
    {
        get => _statusPanelSettings.LabelScale;
        set { UpdateStatusPanelSettings(_statusPanelSettings with { LabelScale = value }); }
    }

    public int StatusPanelValueScale
    {
        get => _statusPanelSettings.ValueScale;
        set { UpdateStatusPanelSettings(_statusPanelSettings with { ValueScale = value }); }
    }

    public int StatusPanelLeftMargin
    {
        get => _statusPanelSettings.LeftMargin;
        set { UpdateStatusPanelSettings(_statusPanelSettings with { LeftMargin = value }); }
    }

    public int StatusPanelRightMargin
    {
        get => _statusPanelSettings.RightMargin;
        set { UpdateStatusPanelSettings(_statusPanelSettings with { RightMargin = value }); }
    }

    public int StatusPanelTopMargin
    {
        get => _statusPanelSettings.TopMargin;
        set { UpdateStatusPanelSettings(_statusPanelSettings with { TopMargin = value }); }
    }

    public int StatusPanelVerticalGap
    {
        get => _statusPanelSettings.VerticalGap;
        set { UpdateStatusPanelSettings(_statusPanelSettings with { VerticalGap = value }); }
    }

    public int StatusPanelHorizontalGap
    {
        get => _statusPanelSettings.HorizontalGap;
        set { UpdateStatusPanelSettings(_statusPanelSettings with { HorizontalGap = value }); }
    }

    public HdmiStatusLayoutMode StatusPanelLayoutMode
    {
        get => _statusPanelSettings.LayoutMode;
        set { UpdateStatusPanelSettings(_statusPanelSettings with { LayoutMode = value }); }
    }

    public int StatusPanelLayoutModeIndex
    {
        get => (int)StatusPanelLayoutMode;
        set
        {
            if (Enum.IsDefined(typeof(HdmiStatusLayoutMode), value))
                StatusPanelLayoutMode = (HdmiStatusLayoutMode)value;
        }
    }

    public string StatusPanelPreviewText
    {
        get
        {
            var fields = StatusPanelParameterIds
                .Select(HdmiStatusPanelCatalog.Find)
                .Where(parameter => parameter is not null)
                .Select(parameter => parameter!)
                .Take(StatusPanelFieldCount)
                .ToList();
            var snapshot = CreateStatusPanelSnapshot();
            var layout = HdmiStatusPanelLayout.Calculate(_statusPanelSettings, fields, snapshot);
            return layout.Valid
                ? $"Skala etykiet: {layout.LabelScale}; skala wartości: {layout.ValueScale}"
                : layout.Error ?? "Nieprawidlowy uklad panelu.";
        }
    }

    public string StatusPanelSettingsError
    {
        get
        {
            var fields = StatusPanelParameterIds
                .Select(HdmiStatusPanelCatalog.Find)
                .Where(parameter => parameter is not null)
                .Select(parameter => parameter!)
                .Take(StatusPanelFieldCount)
                .ToList();
            var layout = HdmiStatusPanelLayout.Calculate(_statusPanelSettings, fields, CreateStatusPanelSnapshot());
            return layout.Valid ? string.Empty : layout.Error ?? "Nieprawidlowy uklad panelu.";
        }
    }

    private void UpdateStatusPanelSettings(HdmiStatusPanelSettings settings)
    {
        if (Equals(_statusPanelSettings, settings)) return;
        _statusPanelSettings = settings;
        OnPropertyChanged(nameof(StatusPanelPreviewText));
        OnPropertyChanged(nameof(StatusPanelSettingsError));
        SaveAndUpdateCallsignSerial();
    }

    public void SetStatusPanelParameter(int index, string id)
    {
        if (index < 0 || index >= StatusPanelFieldCount || HdmiStatusPanelCatalog.Find(id) is null) return;
        var ids = StatusPanelParameterIds;
        ids[index] = id;
        UpdateStatusPanelSettings(_statusPanelSettings with { ParameterIds = ids });
        OnPropertyChanged(nameof(StatusPanelParameterIds));
    }

    [RelayCommand]
    private void ResetStatusPanelSettings()
    {
        _statusPanelSettings = CreateDefaultStatusPanelSettings();
        OnPropertyChanged(nameof(StatusPanelEnabled));
        OnPropertyChanged(nameof(StatusPanelFieldCount));
        OnPropertyChanged(nameof(StatusPanelParameterIds));
        OnPropertyChanged(nameof(StatusPanelAutoScale));
        OnPropertyChanged(nameof(StatusPanelAutoShortenLabels));
        OnPropertyChanged(nameof(StatusPanelLabelScale));
        OnPropertyChanged(nameof(StatusPanelValueScale));
        OnPropertyChanged(nameof(StatusPanelLeftMargin));
        OnPropertyChanged(nameof(StatusPanelRightMargin));
        OnPropertyChanged(nameof(StatusPanelTopMargin));
        OnPropertyChanged(nameof(StatusPanelVerticalGap));
        OnPropertyChanged(nameof(StatusPanelHorizontalGap));
        OnPropertyChanged(nameof(StatusPanelLayoutMode));
        OnPropertyChanged(nameof(StatusPanelPreviewText));
        OnPropertyChanged(nameof(StatusPanelSettingsError));
        SaveAndUpdateCallsignSerial();
    }

    public string CallsignSerialSettingsError
    {
        get => LanguageService.TranslateStatus(string.Join(" ",
            new[] { _callsignSerialSettingsError, _callsignSerialDiagnosticsError }
                .Where(error => error.Length > 0)));
        private set
        {
            if (SetProperty(ref _callsignSerialSettingsError, value))
                OnPropertyChanged(nameof(HasCallsignSerialSettingsError));
        }
    }
    public bool HasCallsignSerialSettingsError =>
        _callsignSerialSettingsError.Length > 0 || _callsignSerialDiagnosticsError.Length > 0;
    public string CallsignSerialConnectionError
    {
        get => LanguageService.TranslateStatus(_callsignSerialConnectionError);
        private set
        {
            if (SetProperty(ref _callsignSerialConnectionError, value))
                OnPropertyChanged(nameof(HasCallsignSerialConnectionError));
        }
    }
    public bool HasCallsignSerialConnectionError => _callsignSerialConnectionError.Length > 0;

    private void InitializeCallsignSerial()
    {
        _callsignSerial.SetSuspended(!IsConnected);
        _callsignSerial.ErrorChanged += OnCallsignSerialErrorChanged;
        _callsignSerial.ConnectionStateChanged += OnCallsignSerialConnectionStateChanged;
        _callsignSerial.DiagnosticsError += OnCallsignSerialDiagnosticsError;
        try
        {
            _callsignSerial.EnableDiagnostics(Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FTX1Control", "Logs", "FPGA"));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            OnCallsignSerialDiagnosticsError($"Nie można uruchomić dziennika terminala FPGA: {exception.Message}");
        }
        MainPinnedFrequencies.CollectionChanged += OnMainPinnedFrequenciesChanged;
        SubPinnedFrequencies.CollectionChanged += OnSubPinnedFrequenciesChanged;
        var migrateBaudRate = false;
        try
        {
            var settings = _callsignSerialSettingsStore.Load();
            var savedBaud = settings.BaudRate.ToString(CultureInfo.InvariantCulture);
            var baud = CallsignSerialBaudRates.Contains(savedBaud) ? savedBaud : "115200";
            var prefixColor = CallsignColors.FirstOrDefault(color => color.Value == settings.PrefixColor);
            var digitsColor = CallsignColors.FirstOrDefault(color => color.Value == settings.DigitsColor);
            var suffixColor = CallsignColors.FirstOrDefault(color => color.Value == settings.SuffixColor);
            var frequencyColor = FrequencyColorOptions.FirstOrDefault(color => color.Value == settings.FrequencyColor);
            var tuneColor = CallsignColors.FirstOrDefault(color => color.Value == settings.TuneColor);
            var tuneFrequencyColor = FrequencyColorOptions.FirstOrDefault(color => color.Value == settings.TuneFrequencyColor);
            if (prefixColor is null || digitsColor is null || suffixColor is null || frequencyColor is null
                || tuneColor is null || tuneFrequencyColor is null)
                throw new InvalidDataException("Unsupported saved display color.");
            _selectedCallsignPort = settings.PortName;
            _selectedCallsignBaudRate = baud;
            _externalSpectrumEnabled = settings.ExternalSpectrumEnabled;
            BottomPanelMode = settings.BottomPanelMode;
            WaterfallFramesPerSecond = settings.WaterfallFramesPerSecond;
            WaterfallWidthHz = settings.WaterfallWidthHz;
            HdmiAutoOffMinutes = settings.HdmiAutoOffMinutes;
            _statusPanelSettings = settings.StatusPanel ?? CreateDefaultStatusPanelSettings();
            _prefixColor = prefixColor;
            _digitsColor = digitsColor;
            _suffixColor = suffixColor;
            _frequencyColor = frequencyColor;
            _tuneColor = tuneColor;
            _tuneFrequencyColor = tuneFrequencyColor;
            migrateBaudRate = baud != savedBaud;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or JsonException)
        {
            Trace.TraceError($"Unable to read callsign serial settings: {exception}");
            CallsignSerialSettingsError = $"Nie można odczytać ustawień portu wyświetlacza: {exception.Message}";
        }
        _callsignSerialInitialized = true;
        _callsignSerial.SetHdmiAutoOffMinutes(HdmiAutoOffMinutes);
        _callsignSerial.SetRadioConnected(IsConnected);
        RefreshCallsignSerialPorts();
        if (migrateBaudRate) SaveAndUpdateCallsignSerial();
        else UpdateCallsignSerial();
    }

    public void RefreshCallsignSerialPorts()
    {
        try
        {
            var ports = SerialPort.GetPortNames().OrderBy(port => port, StringComparer.OrdinalIgnoreCase).ToList();
            if (_selectedCallsignPort is not null && !ports.Contains(_selectedCallsignPort, StringComparer.OrdinalIgnoreCase))
                ports.Add(_selectedCallsignPort);
            _refreshingCallsignPorts = true;
            try
            {
                CallsignSerialPorts.Clear();
                foreach (var port in ports) CallsignSerialPorts.Add(port);
            }
            finally { _refreshingCallsignPorts = false; }
            OnPropertyChanged(nameof(SelectedCallsignPort));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to enumerate callsign serial ports: {exception}");
            CallsignSerialSettingsError = $"Nie można odczytać listy portów wyświetlacza: {exception.Message}";
        }
    }

    [RelayCommand]
    private void DisableCallsignSerial() => SelectedCallsignPort = null;

    private void SaveAndUpdateCallsignSerial()
    {
        if (!_callsignSerialInitialized) return;
        try
        {
            _callsignSerialSettingsStore.Save(new CallsignSerialSettings(
                SelectedCallsignPort, int.Parse(SelectedCallsignBaudRate, CultureInfo.InvariantCulture),
                PrefixColor.Value, DigitsColor.Value, SuffixColor.Value, FrequencyColor.Value,
                TuneColor.Value, TuneFrequencyColor.Value, ExternalSpectrumEnabled,
                BottomPanelMode, WaterfallFramesPerSecond, WaterfallWidthHz, _statusPanelSettings,
                HdmiAutoOffMinutes));
            CallsignSerialSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save callsign serial settings: {exception}");
            CallsignSerialSettingsError = $"Nie można zapisać ustawień portu wyświetlacza: {exception.Message}";
        }
        UpdateCallsignSerial();
    }

    private PinnedFrequencyViewModel? GetSelectedTransmitPinnedFrequency() =>
        TransmitVfo switch
        {
            0 => MainPinnedFrequencies.FirstOrDefault(item => item.IsSelected),
            1 => SubPinnedFrequencies.FirstOrDefault(item => item.IsSelected),
            _ => null
        };

    private void UpdateCallsignSerial()
    {
        _callsignSerial.SetHdmiAutoOffMinutes(HdmiAutoOffMinutes);
        var selected = GetSelectedTransmitPinnedFrequency();
        var pinnedVisible = selected?.IsCallSignDisplayVisible == true;
        var wasPinnedVisible = _pinnedCallsignVisible;
        _pinnedCallsignVisible = pinnedVisible;
        if (pinnedVisible && !wasPinnedVisible)
            System.Threading.Interlocked.Increment(ref _pinnedDisplayGeneration);
        if (pinnedVisible) ClearLog4OmContact();
        var isBand = !pinnedVisible && _log4OmContact is null;
        var frequency = isBand && IsConnected
            ? TransmitVfo == 0 ? _mainFrequencyHz : TransmitVfo == 1 ? _subFrequencyHz : null
            : pinnedVisible ? selected!.FrequencyHz : null;
        var frequencyColor = Color.Parse((isBand ? TuneFrequencyColor : FrequencyColor).Brush);
        var colors = isBand
            ? new CallsignColors(TuneColor.Value, TuneColor.Value, TuneColor.Value)
            : new CallsignColors(PrefixColor.Value, DigitsColor.Value, SuffixColor.Value);
        _callsignSerial.Update(SelectedCallsignPort,
            int.Parse(SelectedCallsignBaudRate, CultureInfo.InvariantCulture),
            pinnedVisible ? selected!.CallSign : _log4OmContact?.Callsign ?? TransmitAmateurBand.Replace(" ", string.Empty).ToUpperInvariant(),
            frequency, colors,
            new FrequencyColor(frequencyColor.R, frequencyColor.G, frequencyColor.B),
            isBand ? frequency is int currentFrequency ? FormatFrequency(currentFrequency) : "-- MHz"
                : _log4OmContact?.FrequencyText,
            CreateFpgaSpectrumConfiguration(), IsTransmitting,
            new HdmiWaterfallConfiguration(
                BottomPanelMode,
                WaterfallFramesPerSecond,
                WaterfallWidthHz,
                GetReceiveFrequencyHz(),
                GetReceiveModeCode(),
                GetReceiverFilterOsdState(GetReceiveVfo(), GetReceiveModeCode()),
                ShowCenterLine: true,
                ShowBoundaryLines: RfPassbandBoundaryLinesEnabled,
                HighlightIntensityPercent: RfPassbandHighlightIntensity,
                DataTimeoutMilliseconds: SdrDataTimeoutMilliseconds,
                FrequencySmoothingPercent: SdrConnectFrequencySmoothingPercent,
                TemporalSmoothingPercent: SdrConnectTemporalSmoothingPercent),
            _statusPanelSettings,
            CreateStatusPanelSnapshot());
    }

    private HdmiStatusPanelSnapshot CreateStatusPanelSnapshot()
    {
        var transmitVfo = TransmitVfo;
        var txPower = IsConnected && _rfPowerWatts is int watts
            ? $"{watts} W"
            : null;
        var mode = transmitVfo == 0 ? _mainModeCode : transmitVfo == 1 ? _subModeCode : null;
        ReceiverFilterCatState? filters = null;
        if (TryGetActiveReceiverFilterState(out _, out _, out var activeFilters))
            filters = activeFilters;
        var dnrEnabled = DigitalNoiseReductionLevel is int dnr && dnr > 0;
        var procEnabled = ProcessorEnabled == true;
        int? sMeter = null;
        if (IsConnected && !IsTransmitting && transmitVfo is 0 or 1)
        {
            var peak = _statusPanelSMeterPeaks[transmitVfo.Value];
            sMeter = peak.GetPeak(Stopwatch.GetTimestamp());
        }
        return new HdmiStatusPanelSnapshot(
            TxPower: txPower,
            Mode: mode is char code ? GetModeDisplay(code) : null,
            DnrEnabled: dnrEnabled,
            DnrLevel: DigitalNoiseReductionLevel,
            ProcessorEnabled: procEnabled,
            ProcessorLevel: ProcessorLevel,
            MicrophoneGain: MicrophoneGainLevel,
            DLevel: DLevel,
            NoiseBlankerLevel: NoiseBlankerLevel,
            MainRfGain: MainRfGainLevel,
            SubRfGain: SubRfGainLevel,
            MainSquelch: MainSquelchLevel,
            SubSquelch: SubSquelchLevel,
            WidthHz: filters?.WidthCode is int widthCode && mode is char modeCode
                ? GetWidthHz(widthCode, modeCode)
                : null,
            ShiftHz: filters?.ShiftHz,
            NotchEnabled: filters?.NotchEnabled,
            NotchHz: filters?.NotchHz,
            ContourEnabled: filters?.ContourEnabled,
            ContourHz: filters?.ContourFrequencyHz,
            Split: _isSplit,
            Temperature: null,
            Vdd: null,
            SMeter: sMeter is int raw ? FormatSMeterValue(raw) : null,
            SMeterRaw: sMeter);
    }

    private void ObserveStatusPanelSMeter(int vfo, int raw)
    {
        var peak = _statusPanelSMeterPeaks[vfo];
        var previous = peak.Peak;
        var now = Stopwatch.GetTimestamp();
        var current = peak.GetPeak(now);
        peak.Observe(raw, now);
        if (peak.Peak != previous || current != previous)
            UpdateStatusPanelSMeter(vfo);
        ScheduleStatusPanelSMeterExpiration();
    }

    private void OnStatusPanelSMeterTimerTick(object? sender, EventArgs e)
    {
        _statusPanelSMeterTimer.Stop();
        _statusPanelSMeterDeadline = null;
        var now = Stopwatch.GetTimestamp();
        for (var vfo = 0; vfo < _statusPanelSMeterPeaks.Length; vfo++)
        {
            var peak = _statusPanelSMeterPeaks[vfo];
            var previous = peak.Peak;
            peak.Expire(now);
            if (peak.Peak != previous)
                UpdateStatusPanelSMeter(vfo);
        }
        ScheduleStatusPanelSMeterExpiration();
    }

    private void ScheduleStatusPanelSMeterExpiration()
    {
        var next = _statusPanelSMeterPeaks
            .Select(peak => peak.NextExpiration)
            .Where(timestamp => timestamp.HasValue)
            .Min();
        if (next is not long deadline)
        {
            _statusPanelSMeterTimer.Stop();
            _statusPanelSMeterDeadline = null;
            return;
        }
        if (_statusPanelSMeterDeadline is long scheduled && scheduled <= deadline)
            return;

        _statusPanelSMeterTimer.Stop();
        _statusPanelSMeterDeadline = deadline;
        var remaining = deadline - Stopwatch.GetTimestamp();
        _statusPanelSMeterTimer.Interval = TimeSpan.FromSeconds(
            Math.Max(0.001, remaining / (double)Stopwatch.Frequency));
        _statusPanelSMeterTimer.Start();
    }

    private void ClearStatusPanelSMeter()
    {
        _statusPanelSMeterTimer.Stop();
        _statusPanelSMeterDeadline = null;
        for (var vfo = 0; vfo < _statusPanelSMeterPeaks.Length; vfo++)
        {
            var peak = _statusPanelSMeterPeaks[vfo];
            var previous = peak.Peak;
            peak.Clear();
            if (previous is not null)
                UpdateStatusPanelSMeter(vfo);
        }
    }

    private void UpdateStatusPanelSMeter(int vfo)
    {
        if (IsConnected && !IsTransmitting && TransmitVfo == vfo && _statusPanelSettings.Enabled
            && StatusPanelParameterIds.Take(StatusPanelFieldCount).Contains("s-meter"))
            UpdateCallsignSerial();
    }

    private FpgaSpectrumConfiguration CreateFpgaSpectrumConfiguration()
    {
        var vfo = TransmitVfo;
        var mode = vfo == 0 ? _mainModeCode : vfo == 1 ? _subModeCode : null;
        return FpgaSpectrumProtocol.CreateConfiguration(
            ExternalSpectrumEnabled && CanEnableExternalSpectrum, mode, GetReceiverFilterOsdState(vfo, mode), vfo);
    }

    internal void SubmitExternalSpectrum(float[] samples, int sampleRate, long timestamp) =>
        _callsignSerial.SubmitSpectrum(samples, sampleRate, timestamp);

    internal void SubmitExternalWaterfallFrame(FtxSpectrumFrame? frame,
        SdrWaterfallLevels levels, long receivedTimestamp, byte[]? intensitySnapshot) =>
        _callsignSerial.SubmitWaterfallFrame(frame, levels, receivedTimestamp, intensitySnapshot);

    internal void InvalidateExternalSpectrum() => _callsignSerial.InvalidateSpectrumFrame();

    private readonly long[] _pinnedFrequencyRevisions = new long[2];

    private PinnedFrequencyViewModel? GetRadioApiSelectedPinnedFrequency()
    {
        if (!IsConnected || TransmitVfo is not (0 or 1)) return null;
        var vfo = TransmitVfo.Value;
        var frequency = vfo == 0 ? _mainFrequencyHz : _subFrequencyHz;
        var mode = vfo == 0 ? _mainModeCode : _subModeCode;
        return GetPinnedFrequencies(vfo).FirstOrDefault(item => item.FrequencyHz == frequency && item.ModeCode == mode);
    }

    private string? GetRadioApiPinnedCallSign()
    {
        var callSign = GetRadioApiSelectedPinnedFrequency()?.CallSign;
        return string.IsNullOrWhiteSpace(callSign) ? null : callSign;
    }

    private string? GetRadioApiPinnedFrequencyValue()
    {
        var pin = GetRadioApiSelectedPinnedFrequency();
        if (pin is null) return null;
        return string.IsNullOrWhiteSpace(pin.CallSign)
            ? (pin.FrequencyHz / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture)
            : pin.CallSign;
    }

    private void OnMainPinnedFrequenciesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _pinnedFrequencyRevisions[0]++;
        OnPinnedFrequenciesChanged();
    }

    private void OnSubPinnedFrequenciesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        _pinnedFrequencyRevisions[1]++;
        OnPinnedFrequenciesChanged();
    }

    private void OnPinnedFrequenciesChanged()
    {
        var pinnedFrequencies = MainPinnedFrequencies.Concat(SubPinnedFrequencies).ToHashSet();
        foreach (var item in _observedPinnedFrequencies.Except(pinnedFrequencies).ToArray())
        {
            item.PropertyChanged -= OnPinnedFrequencyChanged;
            _observedPinnedFrequencies.Remove(item);
        }

        foreach (var item in pinnedFrequencies)
        {
            if (_observedPinnedFrequencies.Add(item)) item.PropertyChanged += OnPinnedFrequencyChanged;
        }
        UpdateCallsignSerial();
        PublishRadioApiStateChanged();
    }

    partial void OnBottomPanelModeChanged(HdmiBottomPanelMode value)
    {
        OnPropertyChanged(nameof(BottomPanelModeIndex));
        OnPropertyChanged(nameof(IsSdrWaterfallMode));
        SaveAndUpdateCallsignSerial();
    }

    partial void OnWaterfallFramesPerSecondChanged(int value)
    {
        if (value is < 5 or > 30)
            WaterfallFramesPerSecond = Math.Clamp(value, 5, 30);
        else if (value % 5 != 0)
            WaterfallFramesPerSecond = Math.Clamp(
                (int)Math.Round(value / 5d, MidpointRounding.AwayFromZero) * 5, 5, 30);
        else
            SaveAndUpdateCallsignSerial();
    }

    partial void OnWaterfallWidthHzChanged(int value)
    {
        OnPropertyChanged(nameof(WaterfallWidthIndex));
        if (!Array.Exists(FpgaWaterfallProtocol.WidthOptionsHz, width => width == value))
            WaterfallWidthHz = 20_000;
        else
            SaveAndUpdateCallsignSerial();
    }

    partial void OnHdmiAutoOffMinutesChanged(int value)
    {
        if (value is < 0 or > 60)
        {
            HdmiAutoOffMinutes = Math.Clamp(value, 0, 60);
            return;
        }
        SaveAndUpdateCallsignSerial();
    }

    private void OnPinnedFrequencyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(PinnedFrequencyViewModel.CallSign) or nameof(PinnedFrequencyViewModel.IsSelected))
            UpdateCallsignSerial();
        if (e.PropertyName == nameof(PinnedFrequencyViewModel.CallSign) && sender is PinnedFrequencyViewModel item)
        {
            if (MainPinnedFrequencies.Contains(item)) _pinnedFrequencyRevisions[0]++;
            if (SubPinnedFrequencies.Contains(item)) _pinnedFrequencyRevisions[1]++;
            PublishRadioApiStateChanged();
        }
    }

    private void OnCallsignSerialErrorChanged(string error) => Dispatcher.UIThread.Post(() =>
    {
        if (!_isDisposed) CallsignSerialConnectionError = error;
    });

    private void OnCallsignSerialConnectionStateChanged(bool isConnected) => Dispatcher.UIThread.Post(() =>
    {
        if (!_isDisposed) IsCallsignSerialConnected = isConnected;
    });

    private void OnCallsignSerialDiagnosticsError(string error) => Dispatcher.UIThread.Post(() =>
    {
        if (_isDisposed || _callsignSerialDiagnosticsError == error) return;
        _callsignSerialDiagnosticsError = error;
        OnPropertyChanged(nameof(CallsignSerialSettingsError));
        OnPropertyChanged(nameof(HasCallsignSerialSettingsError));
    });

    private void DisposeCallsignSerial()
    {
        MainPinnedFrequencies.CollectionChanged -= OnMainPinnedFrequenciesChanged;
        SubPinnedFrequencies.CollectionChanged -= OnSubPinnedFrequenciesChanged;
        foreach (var item in _observedPinnedFrequencies) item.PropertyChanged -= OnPinnedFrequencyChanged;
        _callsignSerial.ErrorChanged -= OnCallsignSerialErrorChanged;
        _callsignSerial.ConnectionStateChanged -= OnCallsignSerialConnectionStateChanged;
        _callsignSerial.DiagnosticsError -= OnCallsignSerialDiagnosticsError;
        _callsignSerial.Dispose();
    }
}
