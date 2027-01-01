using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FTX1Control.Models;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System;
using System.Diagnostics;
using System.Linq;
using System.Security;
using System.Threading.Tasks;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Immutable;
using Avalonia.Threading;
using FTX1Control.Services;
using System.IO;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.IO.Ports;
using System.Text.Json;
using System.Net;
using static FTX1Control.Models.RadioCatParser;

namespace FTX1Control.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    internal event Action<bool>? OmniRigServerActivationRequested;
    internal event Action? SdrConnectRx2AudioOutputsRefreshed;
    internal event Action<bool>? SdrConnectAudioMuteRequested;
    internal event Action<int>? SdrConnectAudioVolumeRequested;
    private bool _updatingSdrConnectAudio;
    internal bool? SavedSdrConnectAudioMuted { get; private set; }
    internal int? SavedSdrConnectAudioVolumePercent { get; private set; }

    private const int MaximumCatLogLines = 300;
    private const int MaximumPinnedFrequencies = 5;
    private const int FrequencyRefreshDelayMilliseconds = 200;
    private const int AltVirtualKey = 0x12;
    private const int ControlVirtualKey = 0x11;
    private const int ShiftVirtualKey = 0x10;
    private const int LeftWindowsVirtualKey = 0x5B;
    private const int RightWindowsVirtualKey = 0x5C;
    internal const int VolumeStep = 5;
    internal const double SwrAlarmCriticalThreshold = 2.5;
    private readonly bool _meterDiagnosticsEnabled =
        Environment.GetEnvironmentVariable("FTX1_CAT_METER_DIAGNOSTICS") == "1";
    private readonly EncoderTuningSettingsStore _encoderTuningSettingsStore;
    private readonly SdrSpectrumSettingsStore _sdrSpectrumSettingsStore;
    private SdrSpectrumSettings _sdrSpectrumSettings = new();
    private readonly Dictionary<string, double> _waterfallBrightnessByBand = new(StringComparer.OrdinalIgnoreCase);
    private bool _applyingBandWaterfallBrightness;
    private bool _waterfallBrightnessSavePending;
    private EncoderTuningSettings _encoderTuningSettings = new();
    private int _encoderResolutionDivider = 100;
    private int _tuningEncoderDivider = 100;
    private EncoderModifiers _tuningOsdShortcutModifiers =
        EncoderModifiers.Windows | EncoderModifiers.Shift;
    // Motion, availability, settings and override updates are serialized on the UI dispatcher.
    private long _encoderMotionRemainder;
    private long? _lastEncoderMotionTimestamp;
    private EncoderAction? _encoderMotionAction;
    private string? _encoderMotionOverrideFunction;
    private string _encoderTuningSettingsError = string.Empty;
    private string _encoderModifiersError = string.Empty;
    private readonly DispatcherTimer _encoderDialTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _encoderOverrideTimer = new() { Interval = TimeSpan.FromMilliseconds(100) };
    private readonly DispatcherTimer _waterfallBrightnessSaveTimer =
        new() { Interval = TimeSpan.FromMilliseconds(400) };
    private readonly DispatcherTimer _swrAlarmClearTimer = new();
    private readonly object _encoderOverrideGate = new();
    private string? _encoderOverrideFunction;
    private long _encoderOverrideDeadlineTimestamp;
    private long _encoderOverrideGeneration;
    private bool _isEncoderAvailable;
    private EncoderAction _encoderDialAction;
    private Func<long, bool, char?, long?>? _ssbSeekResolver;

    private enum EncoderAction
    {
        Normal, Slow, Fine, Fast, SsbSeek, MainVolume, SubVolume, Disabled, BandSelect
    }

    private enum SwrAlarmLevel
    {
        None, Orange, Red
    }

    public bool IsEncoderAvailable
    {
        get => _isEncoderAvailable;
        private set => SetProperty(ref _isEncoderAvailable, value);
    }
    private bool _isEncoderConnected;
    public bool IsEncoderConnected
    {
        get => _isEncoderConnected;
        private set => SetProperty(ref _isEncoderConnected, value);
    }
    private bool _isEncoderConnecting;
    public bool IsEncoderConnecting
    {
        get => _isEncoderConnecting;
        private set => SetProperty(ref _isEncoderConnecting, value);
    }

    internal event Action<EncoderOsdContent>? EncoderFunctionUsed;
    internal event Action? EncoderPulse;
    internal bool HasEncoderOverride => GetActiveEncoderOverrideFunction() != null;
    internal event Action<string, bool, long>? EncoderFunctionChanged;
    internal event Action<string>? SsbCaptureRequested;
    internal event Action<string>? SsbSnapshotExportRequested;
    internal event Action? SsbDiagnosticFreezeRequested;
    internal event Action? SsbAcquisitionStartRequested;
    internal event Action? SsbAcquisitionStopRequested;
    internal event Action<string>? SsbAcquisitionExportRequested;
    public SsbDiagnosticLayersViewModel SdrSsbLayers { get; } = new();
    [ObservableProperty]
    private bool _sdrSsbDiagnosticFrozen;

    internal void ToggleSsbDiagnosticFreeze() => SsbDiagnosticFreezeRequested?.Invoke();
    internal void RequestSsbAcquisitionStart() => SsbAcquisitionStartRequested?.Invoke();
    internal void RequestSsbAcquisitionStop() => SsbAcquisitionStopRequested?.Invoke();
    internal void RequestSsbAcquisitionExport(string path) => SsbAcquisitionExportRequested?.Invoke(path);
    internal void RequestSsbSnapshotExport(string path)
    {
        if (SsbSnapshotExportRequested is null)
            SetSsbCaptureStatus(LanguageService.IsEnglish ? "SDR receiver unavailable." : "Odbiornik SDR jest niedostępny.");
        else
            SsbSnapshotExportRequested(path);
    }
    private string _ssbCaptureStatus = string.Empty;
    public string SdrSsbCaptureStatus => LanguageService.TranslateStatus(_ssbCaptureStatus);

    internal void SetSsbCaptureStatus(string status)
    {
        _ssbCaptureStatus = status;
        OnPropertyChanged(nameof(SdrSsbCaptureStatus));
    }

    internal void RequestSsbCapture(string path)
    {
        if (SsbCaptureRequested is null)
            SetSsbCaptureStatus("Nie można zapisać widma: odbiornik SDR jest niedostępny.");
        else
            SsbCaptureRequested(path);
    }
    private long _encoderOsdSequence;

    internal void SetSsbSeekResolver(Func<long, bool, char?, long?> resolver) =>
        _ssbSeekResolver = resolver;

    internal void RequestTuningOsd()
    {
        if (_isDisposed || !EncoderOsdEnabled)
            return;

        var sequence = ++_encoderOsdSequence;
        EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(
            EncoderAction.Normal, null, 0, DLevel, sequence));
    }

    public string EncoderDialText => "ENCODER: " + GetEncoderActionDisplayName(_encoderDialAction, _encoderOverrideFunction);

    private static string GetEncoderActionDisplayName(EncoderAction action, string? overrideFunction) => action switch
    {
        EncoderAction.Normal => overrideFunction is { } function
            ? GetEncoderOverrideDisplayName(function)
            : Localize("Strojenie", "Tuning"),
        EncoderAction.Slow => Localize("Strojenie wolne", "Slow tuning"),
        EncoderAction.Fine => Localize("Strojenie precyzyjne", "Fine tuning"),
        EncoderAction.Fast => Localize("Strojenie szybkie", "Fast tuning"),
        EncoderAction.BandSelect => "BAND SELECT",
        EncoderAction.SsbSeek => "SSB SEEK",
        EncoderAction.MainVolume => Localize("Głośność MAIN", "MAIN volume"),
        EncoderAction.SubVolume => Localize("Głośność SUB", "SUB volume"),
        _ => Localize("Nieaktywne", "Inactive")
    };

    private static string GetEncoderOverrideDisplayName(string function) => function switch
    {
        "tx.power" => Localize("Moc nadawcza", "Transmit power"),
        "main.volume" => Localize("Głośność MAIN", "MAIN volume"),
        "sub.volume" => Localize("Głośność SUB", "SUB volume"),
        "main.rfGain" => Localize("RF gain MAIN", "RF gain MAIN"),
        "sub.rfGain" => Localize("RF gain SUB", "RF gain SUB"),
        "main.squelch" => Localize("SQUELCH MAIN", "SQUELCH MAIN"),
        "sub.squelch" => Localize("SQUELCH SUB", "SQUELCH SUB"),
        "nb.level" => Localize("Poziom NB", "NB level"),
        "dnr.level" => Localize("Poziom DNR", "DNR level"),
        "dLevel" => "D-LEVEL",
        "proc.level" => Localize("Poziom PROC", "PROC level"),
        "mic.gain" => "MIC GAIN",
        "amc.level" => "AMC LEVEL",
        "agc.mode" => "AGC",
        "clar.mode" => "CLAR MODE",
        "clar.offset" => "CLAR OFFSET",
        "filter.width" => Localize("Szerokość filtru", "Filter bandwidth"),
        "filter.shift" => Localize("Przesunięcie filtru", "Filter shift"),
        "filter.notch" => "NOTCH",
        "filter.contour" => "CONTOUR",
        "pinnedFrequency.select" => Localize("Przypięte częstotliwości", "Pinned frequencies"),
        _ => Localize("Strojenie", "Tuning")
    };

    [ObservableProperty]
    private string _encoderShiftStepHz = "3000";

    [ObservableProperty]
    private string _encoderNormalStepHz = "500";

    [ObservableProperty]
    private string _encoderAltStepHz = "10";

    [ObservableProperty]
    private string _encoderControlStepHz = "100";

    [ObservableProperty]
    private bool _disableEncoderTuningForDataU;

    [ObservableProperty]
    private bool _encoderOsdEnabled = true;

    [ObservableProperty]
    private bool _hamBandPanoramaEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GamingEnabled))]
    private int _gamingOsdMode;

    public bool GamingEnabled => GamingOsdMode is 1 or 2;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(GamingGlassEnabled))]
    private int _gamingColorScheme;

    public bool GamingGlassEnabled => GamingColorScheme == 1;

    [ObservableProperty]
    private int _gamingIdleOpacity = 30;

    [ObservableProperty]
    private int _gamingActiveOpacity = 80;

    partial void OnGamingColorSchemeChanged(int value) => SaveGamingTheme();
    partial void OnGamingIdleOpacityChanged(int value) => SaveGamingTheme();
    partial void OnGamingActiveOpacityChanged(int value) => SaveGamingTheme();

    private void SaveGamingTheme()
    {
        _encoderTuningSettings = _encoderTuningSettings with
        {
            GamingColorScheme = GamingColorScheme,
            GamingIdleOpacity = GamingIdleOpacity,
            GamingActiveOpacity = GamingActiveOpacity
        };
        SaveTuningSpectrumSettings(_encoderTuningSettings);
    }

    [ObservableProperty]
    private int _gamingGlowIntensity = 35;

    partial void OnGamingGlowIntensityChanged(int value)
    {
        _encoderTuningSettings = _encoderTuningSettings with { GamingGlowIntensity = value };
        SaveTuningSpectrumSettings(_encoderTuningSettings);
    }

    internal event Action? AntennaTuneRequested;

    partial void OnGamingOsdModeChanged(int value)
    {
        _encoderTuningSettings = _encoderTuningSettings with { GamingOsdMode = value };
        SaveTuningSpectrumSettings(_encoderTuningSettings);
    }

    [ObservableProperty]
    private bool _tuningSpectrumEnabled = true;

    [ObservableProperty]
    private bool _escapeHidesOsd = true;

    [ObservableProperty]
    private string? _audioInputDeviceId;

    [ObservableProperty]
    private int _audioChannel;

    [ObservableProperty]
    private SpectrumGainMode _spectrumGainMode = SpectrumGainMode.Auto;

    [ObservableProperty]
    private int _manualSpectrumGainDb = 6;

    [ObservableProperty]
    private int _autoSpectrumMaxGainDb = 18;

    [ObservableProperty]
    private bool _isAudioChannelSelectionEnabled = true;

    [ObservableProperty]
    private int _tuningOsdDurationSeconds = 10;

    [ObservableProperty]
    private int _ssbDetectionStartupDelaySeconds = 4;

    [ObservableProperty]
    private int _rfPassbandHighlightIntensity = 15;

    [ObservableProperty]
    private int _bandPanoramaWaterfallSpeed = 20;

    [ObservableProperty]
    private int _tuningOverlayWaterfallSpeed = 40;

    [ObservableProperty]
    private bool _rfPassbandBoundaryLinesEnabled = true;

    [ObservableProperty]
    private RfPassbandColorScheme _rfPassbandColorScheme = RfPassbandColorScheme.Default;

    [ObservableProperty]
    private bool _transmitOsdEnabled = true;

    [ObservableProperty]
    private int _transmitOsdPostTxMilliseconds = 1500;

    [ObservableProperty]
    private int _transmitPeakHoldMilliseconds = 1000;

    [ObservableProperty]
    private bool _transmitTimerEnabled = true;

    [ObservableProperty]
    private bool _transmitHiSwrBorderEnabled = true;

    [ObservableProperty]
    private bool _sdrSpectrumEnabled;

    [ObservableProperty]
    private bool _sdrConnectEnabled;

    public bool IsAnySdrEnabled => SdrSpectrumEnabled || SdrConnectEnabled;

    [ObservableProperty]
    private bool _sdrSuspendOnCatDisconnect = true;

    [ObservableProperty]
    private int _sdrSuspensionDelaySeconds = 30;

    [ObservableProperty]
    private bool _sdrReleaseConnectOnSuspend = true;

    [ObservableProperty]
    private bool _sdrKeepRx2OnSuspend = true;

    [ObservableProperty]
    private string _sdrConnectExecutablePath = @"C:\Program Files\SDRplay\SDRconnect\SDRconnect_headless.exe";

    [ObservableProperty]
    private string _sdrConnectHost = "127.0.0.1";

    [ObservableProperty]
    private int _sdrConnectPort = 5454;

    [ObservableProperty]
    private bool _sdrConnectAutoStart = true;

    [ObservableProperty]
    private bool _sdrConnectStopOnExit = true;

    [ObservableProperty]
    private bool _sdrConnectAutoReconnect = true;

    [ObservableProperty]
    private int _sdrConnectFftSize = SdrConnectIqSpectrum.DefaultFftSize;

    [ObservableProperty]
    private int _sdrConnectFftFramesPerSecond = SdrConnectIqSpectrum.DefaultFramesPerSecond;

    [ObservableProperty]
    private bool? _sdrConnectAudioMuted;

    [ObservableProperty]
    private int? _sdrConnectAudioVolumePercent;

    private const string NoSdrConnectAntennaPreset = "—";
    private string _sdrConnectHfAntenna = NoSdrConnectAntennaPreset;
    private string _sdrConnectSixMeterAntenna = NoSdrConnectAntennaPreset;
    private string _sdrConnectVhfUhfAntenna = NoSdrConnectAntennaPreset;

    [ObservableProperty]
    private string[] _sdrConnectAntennaOptions = [NoSdrConnectAntennaPreset, "A", "B", "C"];

    public string SdrConnectHfAntenna
    {
        get => _sdrConnectHfAntenna;
        set { if (value is not null && SetProperty(ref _sdrConnectHfAntenna, value)) SaveSdrSpectrumSettings(); }
    }

    public string SdrConnectSixMeterAntenna
    {
        get => _sdrConnectSixMeterAntenna;
        set { if (value is not null && SetProperty(ref _sdrConnectSixMeterAntenna, value)) SaveSdrSpectrumSettings(); }
    }

    public string SdrConnectVhfUhfAntenna
    {
        get => _sdrConnectVhfUhfAntenna;
        set { if (value is not null && SetProperty(ref _sdrConnectVhfUhfAntenna, value)) SaveSdrSpectrumSettings(); }
    }

    internal void UpdateSdrConnectAntennas(string[] antennas)
    {
        var available = antennas.Length == 0 ? new[] { "A", "B", "C" } : antennas;
        var options = new[] { NoSdrConnectAntennaPreset }.Concat(available)
            .Concat(new[] { SdrConnectHfAntenna, SdrConnectSixMeterAntenna, SdrConnectVhfUhfAntenna })
            .Distinct(StringComparer.Ordinal).ToArray();
        if (!SdrConnectAntennaOptions.SequenceEqual(options))
        {
            SdrConnectAntennaOptions = options;
            OnPropertyChanged(nameof(SdrConnectHfAntenna));
            OnPropertyChanged(nameof(SdrConnectSixMeterAntenna));
            OnPropertyChanged(nameof(SdrConnectVhfUhfAntenna));
        }
    }

    internal string GetSdrConnectAntenna(long frequencyHz)
    {
        var preset = frequencyHz < 50_000_000 ? SdrConnectHfAntenna
            : frequencyHz < 54_000_000 ? SdrConnectSixMeterAntenna : SdrConnectVhfUhfAntenna;
        return preset == NoSdrConnectAntennaPreset ? "" : preset;
    }

    public bool SdrConnectAudioMuteAvailable => SdrConnectAudioMuted.HasValue;
    public bool SdrConnectAudioVolumeAvailable => SdrConnectAudioVolumePercent.HasValue;
    public double SdrConnectAudioVolumeSlider
    {
        get => SdrConnectAudioVolumePercent ?? 0;
        set
        {
            if (SdrConnectAudioVolumeAvailable)
                SdrConnectAudioVolumePercent = (int)Math.Round(value / 2d, MidpointRounding.AwayFromZero) * 2;
        }
    }
    public string SdrConnectAudioVolumeLabel => SdrConnectAudioVolumePercent is int volume ? $"{volume}%" : "—";

    internal void UpdateSdrConnectAudioState(bool? muted, int? volume)
    {
        _updatingSdrConnectAudio = true;
        try
        {
            SdrConnectAudioMuted = muted;
            SdrConnectAudioVolumePercent = volume;
        }
        finally { _updatingSdrConnectAudio = false; }
    }

    partial void OnSdrConnectAudioMutedChanged(bool? value)
    {
        OnPropertyChanged(nameof(SdrConnectAudioMuteAvailable));
        if (!_updatingSdrConnectAudio && value is bool muted)
        {
            var captureVolume = SavedSdrConnectAudioVolumePercent is null && SdrConnectAudioVolumePercent is not null;
            if (captureVolume)
                SavedSdrConnectAudioVolumePercent = SdrConnectAudioVolumePercent;
            SavedSdrConnectAudioMuted = muted;
            SaveSdrSpectrumSettings();
            SdrConnectAudioMuteRequested?.Invoke(muted);
            if (captureVolume && SavedSdrConnectAudioVolumePercent is int volume)
                SdrConnectAudioVolumeRequested?.Invoke(volume);
        }
    }

    partial void OnSdrConnectAudioVolumePercentChanging(int? value)
    {
        if (value is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    partial void OnSdrConnectAudioVolumePercentChanged(int? value)
    {
        OnPropertyChanged(nameof(SdrConnectAudioVolumeAvailable));
        OnPropertyChanged(nameof(SdrConnectAudioVolumeSlider));
        OnPropertyChanged(nameof(SdrConnectAudioVolumeLabel));
        if (!_updatingSdrConnectAudio && value is int volume)
        {
            var captureMute = SavedSdrConnectAudioMuted is null && SdrConnectAudioMuted is not null;
            if (captureMute)
                SavedSdrConnectAudioMuted = SdrConnectAudioMuted;
            SavedSdrConnectAudioVolumePercent = volume;
            SaveSdrSpectrumSettings();
            if (captureMute && SavedSdrConnectAudioMuted is bool muted)
                SdrConnectAudioMuteRequested?.Invoke(muted);
            SdrConnectAudioVolumeRequested?.Invoke(volume);
        }
    }

    public ObservableCollection<SdrConnectAudioOutputOption> SdrConnectRx2AudioOutputs { get; } = [];

    [ObservableProperty]
    private string _sdrConnectRx2AudioDeviceId = "";

    [ObservableProperty]
    private int _sdrConnectRx2VolumePercent = 75;

    public SdrConnectAudioOutputOption? SelectedSdrConnectRx2AudioOutput
    {
        get => SdrConnectRx2AudioOutputs.FirstOrDefault(device => device.Id == SdrConnectRx2AudioDeviceId);
        set
        {
            if (value is not null && SdrConnectRx2AudioDeviceId != value.Id)
                SdrConnectRx2AudioDeviceId = value.Id;
        }
    }

    public int SdrConnectFftFramesPerSecondIndex
    {
        get => SdrConnectFftFramesPerSecond switch { 15 => 0, 25 => 1, 30 => 2, 40 => 3, 50 => 4, 60 => 5, _ => 4 };
        set
        {
            if (value is >= 0 and <= 5)
                SdrConnectFftFramesPerSecond = value switch { 0 => 15, 1 => 25, 2 => 30, 3 => 40, 4 => 50, _ => 60 };
        }
    }

    [ObservableProperty]
    private bool _sdrConnectAutoCalibration = true;
    [ObservableProperty]
    private double _waterfallBrightnessDb;
    [ObservableProperty]
    private int _sdrConnectDynamicRangeDb = 60;
    [ObservableProperty]
    private double _sdrConnectGamma = 1;
    [ObservableProperty]
    private int _sdrConnectPanoramaWaterfallSpeed = 20;
    [ObservableProperty]
    private int _sdrConnectTuningWaterfallSpeed = 40;
    [ObservableProperty]
    private int _sdrConnectFrequencySmoothingPercent = 15;
    [ObservableProperty]
    private int _sdrConnectTemporalSmoothingPercent = 20;

    [RelayCommand]
    private void ResetSdrConnectWaterfall()
    {
        SdrConnectAutoCalibration = true;
        SdrConnectDynamicRangeDb = 60;
        SdrConnectGamma = 1;
        SdrConnectPanoramaWaterfallSpeed = 20;
        SdrConnectTuningWaterfallSpeed = 40;
        SdrConnectFrequencySmoothingPercent = 15;
        SdrConnectTemporalSmoothingPercent = 20;
    }

    public int SdrConnectFftSizeIndex
    {
        get => SdrConnectFftSize switch { 8192 => 0, 16384 => 1, _ => 2 };
        set
        {
            if (value is >= 0 and <= 2)
                SdrConnectFftSize = value switch { 0 => 8192, 1 => 16384, _ => 32768 };
        }
    }

    [ObservableProperty]
    private string _sdrConnectStatus = "Nieaktywne";

    [ObservableProperty]
    private string _activeSdrBand = "";

    [ObservableProperty]
    private bool _bandSelectionOsdVisible = true;
    private readonly Dictionary<string, int> _bandLastFrequencies = new();
    private string? _lastObservedBand;

    [ObservableProperty]
    private string _sdrListenAddress = "127.0.0.1";

    [ObservableProperty]
    private int _sdrUdpPort = 49160;

    [ObservableProperty]
    private int _sdrDataTimeoutMilliseconds = 2000;

    [ObservableProperty]
    private int _sdrViewWidthHz = 10_000;

    [ObservableProperty]
    private bool _sdrAbsoluteFrequencyScale;

    [ObservableProperty]
    private bool _sdrSsbDetectionEnabled;

    [ObservableProperty]
    private bool _sdrSsbDetectionShadowsEnabled = true;

    [ObservableProperty]
    private bool _ssbDetectionListEnabled = true;

    [ObservableProperty]
    private int _ssbDetectionOsdSortOrderIndex;

    [ObservableProperty]
    private bool _ssbDetectionOsdLimitEnabled;

    [ObservableProperty]
    private int _ssbDetectionOsdMaximumItems = 10;

    [ObservableProperty]
    private int _ssbDetectionOsdBandPlanFilterIndex;

    [ObservableProperty]
    private bool _ssbDetectionOsdHamBandsOnly = true;

    [ObservableProperty]
    private bool _ssbDetectionConfidenceFilterEnabled;

    [ObservableProperty]
    private int _ssbDetectionMinimumConfidencePercent = 70;

    [ObservableProperty] private bool _ssbAcquisitionShowOsd;
    [ObservableProperty] private string? _ssbAcquisitionOutputFolder;
    [ObservableProperty] private bool _ssbAcquisitionStartAutomatically;
    [ObservableProperty] private int _ssbAcquisitionMaximumSessionMinutes = 60;
    [ObservableProperty] private int _ssbAcquisitionMaximumSessionGigabytes = 5;
    [ObservableProperty] private int _ssbAcquisitionBeforeEventSeconds = 10;
    [ObservableProperty] private int _ssbAcquisitionAfterEventSeconds = 5;
    [ObservableProperty] private bool _ssbAcquisitionCompressData = true;
    [ObservableProperty] private bool _ssbAcquisitionNewBasicDetections = true;
    [ObservableProperty] private bool _ssbAcquisitionContextualDetections = true;
    [ObservableProperty] private bool _ssbAcquisitionTemporalDetections = true;
    [ObservableProperty] private bool _ssbAcquisitionClassifierDisagreements = true;
    [ObservableProperty] private bool _ssbAcquisitionNearAcceptanceThreshold = true;
    [ObservableProperty] private bool _ssbAcquisitionNmsConflicts = true;
    [ObservableProperty] private bool _ssbAcquisitionStabilizationBlocks = true;
    [ObservableProperty] private bool _ssbAcquisitionRelocations = true;
    [ObservableProperty] private bool _ssbAcquisitionCandidateClusters = true;
    [ObservableProperty] private bool _ssbAcquisitionRandomSpectrumSamples = true;
    [ObservableProperty] private string _ssbAcquisitionStatus = "Gotowy";
    [ObservableProperty] private string _ssbAcquisitionStatusDetail = "";
    [ObservableProperty] private bool _ssbAcquisitionActive;
    [ObservableProperty] private bool _ssbAcquisitionCanStart = true;
    [ObservableProperty] private bool _ssbAcquisitionCanStop;
    [ObservableProperty] private string _ssbAcquisitionDuration = "00:00";
    [ObservableProperty] private string _ssbAcquisitionRecordedSize = "0 B";
    [ObservableProperty] private long _ssbAcquisitionFftFrames;
    [ObservableProperty] private long _ssbAcquisitionAutomaticEvents;
    [ObservableProperty] private long _ssbAcquisitionOperatorAnnotations;
    [ObservableProperty] private long _ssbAcquisitionLostFrames;
    [ObservableProperty] private long _ssbAcquisitionSkippedSnapshots;
    [ObservableProperty] private long _ssbAcquisitionWriteErrors;
    [ObservableProperty] private string _ssbAcquisitionAvailableSpace = "—";

    [ObservableProperty]
    private bool _sdrSsbAdjacentEmissionDetectionEnabled;

    [ObservableProperty]
    private bool _sdrSsbContinuousNarrowbandRejection;

    [ObservableProperty]
    private double _sdrSsbNarrowbandMinimumProminenceDb = 6;

    [ObservableProperty]
    private double _sdrSsbNarrowbandMinimumPresencePercent = 90;

    [ObservableProperty]
    private double _sdrSsbNarrowbandReleaseSeconds = 1;

    [ObservableProperty]
    private bool _sdrSsbStationaryEmissionRejection;

    [ObservableProperty]
    private int _sdrSsbStationaryEmissionAlgorithmIndex;

    [ObservableProperty]
    private double _sdrSsbStationaryEmissionMaximumSpreadDb = 2;

    [ObservableProperty]
    private double _sdrSsbStationaryEmissionMinimumDurationSeconds = 4;

    [ObservableProperty]
    private bool _sdrSsbLimitToIaruRegion1SsbRanges;

    [ObservableProperty]
    private string _sdrSsbNarrowbandStatisticsText = "—";

    [ObservableProperty]
    private int _sdrSsbNarrowbandCount;

    [ObservableProperty]
    private Vector _sdrSsbNarrowbandScrollOffset;

    [ObservableProperty]
    private bool _sdrSsbExperimentalSensitivityEnabled;

    [ObservableProperty]
    private double _sdrSsbLevelExponent = 1;

    [ObservableProperty]
    private double _sdrSsbMinimumMatchScore = 0.18;

    [ObservableProperty]
    private int _sdrSsbTemporalModeIndex;

    [ObservableProperty]
    private int _sdrSsbTemporalCombinationIndex;

    [ObservableProperty]
    private int _sdrSsbTemporalMatchToleranceHz = 500;

    [ObservableProperty]
    private int _sdrSsbTemporalCombinedCarrierIndex;

    [ObservableProperty]
    private double _sdrSsbTemporalHistorySeconds = 5;

    [ObservableProperty]
    private int _sdrSsbTemporalWindowMilliseconds = 500;

    [ObservableProperty]
    private int _sdrSsbTemporalOverlapPercent = 50;

    [ObservableProperty]
    private int _sdrSsbTemporalSampleRateHz = 20;

    [ObservableProperty]
    private int _sdrSsbTemporalAggregationIndex = (int)SsbAggregationMethod.Percentile75;

    [ObservableProperty]
    private int _sdrSsbTemporalResolutionIndex = (int)SsbTemporalResolution.Hz100;

    [ObservableProperty]
    private string _sdrSsbTemporalStatisticsText = "—";

    [ObservableProperty]
    private double _sdrSsbTemporalFrequencyToleranceHz = 200;

    [ObservableProperty]
    private int _sdrSsbTemporalMinimumConfirmations = 3;

    [ObservableProperty]
    private double _sdrSsbTemporalMinimumConfidence = 0.65;

    [ObservableProperty]
    private int _sdrSsbDetectionSensitivity = 50;

    [ObservableProperty]
    private int _sdrSsbAggregationIndex = 2;

    [ObservableProperty]
    private double _sdrSsbHistorySeconds = 3;

    [ObservableProperty]
    private double _sdrSsbHoldSeconds = 5;

    [ObservableProperty]
    private bool _sdrSsbDiagnosticsEnabled;

    [ObservableProperty]
    private double _sdrSsbMinimumBandwidthHz = 2500;

    [ObservableProperty]
    private double _sdrSsbMaximumBandwidthHz = 3500;

    [ObservableProperty]
    private double _sdrSsbSmoothingHz = 200;

    [ObservableProperty]
    private double _sdrSsbMinimumEdgeProminenceDb = 3;

    [ObservableProperty]
    private double _sdrSsbRequiredAsymmetryDb = 2;

    [ObservableProperty]
    private double _sdrSsbLeakageTolerancePercent = 60;

    [ObservableProperty]
    private double _sdrSsbCarrierOffsetHz;

    [ObservableProperty]
    private int _sdrSsbFrequencyRasterHz = 100;

    [ObservableProperty]
    private int _sdrSsbFrequencyRasterIndex = 1;

    [ObservableProperty]
    private bool _sdrSsbSuppressionEnabled = true;

    private int _sdrSsbDirectionalTrackingModeIndex = (int)SsbDirectionalTrackingMode.EdgeShape;

    public int SdrSsbDirectionalTrackingModeIndex
    {
        get => _sdrSsbDirectionalTrackingModeIndex;
        set
        {
            if (value is < 0 or > 3 || !SetProperty(ref _sdrSsbDirectionalTrackingModeIndex, value))
                return;
            OnPropertyChanged(nameof(SdrSsbDirectionalTrackingEnabled));
            SaveSdrSpectrumSettings();
        }
    }

    public bool SdrSsbDirectionalTrackingEnabled =>
        SdrSsbDirectionalTrackingModeIndex != (int)SsbDirectionalTrackingMode.Disabled;

    [ObservableProperty]
    private int _sdrSsbDirectionalTrackingStrength = 50;

    [ObservableProperty]
    private int _sdrSsbDirectionalTrackingEnergyAdaptation = 0;

    [ObservableProperty]
    private double _sdrSsbDirectionalTrackingEnergyThresholdDb = 10;

    [ObservableProperty]
    private int _sdrSsbMinimumSeparationHz;

    private static readonly int[] SsbMinimumSeparationsHz = [0, 1000, 1500, 2000, 2500, 3000];

    public int SdrSsbMinimumSeparationIndex
    {
        get => Array.IndexOf(SsbMinimumSeparationsHz, SdrSsbMinimumSeparationHz);
        set
        {
            if (value >= 0 && value < SsbMinimumSeparationsHz.Length)
                SdrSsbMinimumSeparationHz = SsbMinimumSeparationsHz[value];
        }
    }

    [ObservableProperty]
    private int _sdrSsbDiagnosticViewIndex = 2;

    [ObservableProperty]
    private bool _sdrWaterfallVisible;

    [ObservableProperty]
    private string _sdrLastValidFrameAgeText = "—";

    [ObservableProperty]
    private string _sdrViewportCoverageText = "—";

    [ObservableProperty]
    private string _sdrNoiseDbText = "—";

    [ObservableProperty]
    private string _sdrPaletteMinimumText = "—";

    [ObservableProperty]
    private string _sdrPaletteMaximumText = "—";

    [ObservableProperty]
    private string _sdrDynamicRangeText = "60 dB";

    [ObservableProperty]
    private int _sdrVisibilityChanges;

    [ObservableProperty]
    private string _sdrLastHideReason = "—";

    public IReadOnlyList<int> SdrViewWidthOptions { get; } =
        new[] { 4000, 6000, 8000, 10_000, 12_000, 16_000, 20_000, 24_000, 32_000, 48_000 };

    public IReadOnlyList<string> SdrViewWidthLabels { get; } =
        new[] { "4 kHz", "6 kHz", "8 kHz", "10 kHz", "12 kHz", "16 kHz", "20 kHz", "24 kHz", "32 kHz", "48 kHz" };

    public int SdrViewWidthIndex
    {
        get
        {
            var index = Array.IndexOf(SdrViewWidthOptions.ToArray(), SdrViewWidthHz);
            return index >= 0 ? index : 3;
        }
        set
        {
            if (value is < 0 or >= 10)
                return;
            SdrViewWidthHz = SdrViewWidthOptions[value];
        }
    }

    [ObservableProperty]
    private int _encoderOverrideTimeoutSeconds = 3;
    private int _encoderCatSendIntervalMilliseconds = 50;
    private long _lastEncoderCatSendTimestamp;

    public IReadOnlyList<int> EncoderOverrideTimeoutOptions { get; } =
        Enumerable.Range(1, 10).ToArray();

    public IReadOnlyList<SpectrumGainMode> SpectrumGainModes { get; } =
        new[] { SpectrumGainMode.Off, SpectrumGainMode.Auto, SpectrumGainMode.Manual };
    public bool IsManualSpectrumGainEnabled => SpectrumGainMode == SpectrumGainMode.Manual;
    public bool IsAutoSpectrumMaxGainEnabled => SpectrumGainMode == SpectrumGainMode.Auto;
    public string ManualSpectrumGainLabel => $"{ManualSpectrumGainDb} dB";
    public string RfPassbandHighlightIntensityLabel => $"{RfPassbandHighlightIntensity}%";
    public static IReadOnlyList<RfPassbandColorScheme> RfPassbandColorSchemes { get; } =
        Array.AsReadOnly(Enum.GetValues<RfPassbandColorScheme>());
    public string AutoSpectrumMaxGainLabel => $"{AutoSpectrumMaxGainDb} dB";

    public string EncoderTuningSettingsError
    {
        get => LanguageService.TranslateStatus(_encoderTuningSettingsError);
        private set
        {
            if (SetProperty(ref _encoderTuningSettingsError, value))
                OnPropertyChanged(nameof(HasEncoderTuningSettingsError));
        }
    }
    public bool HasEncoderTuningSettingsError => _encoderTuningSettingsError.Length > 0;
    public bool EncoderAutoCenterEnabled
    {
        get => _encoderTuningSettings.EncoderAutoCenterEnabled;
        set
        {
            if (value == EncoderAutoCenterEnabled) return;
            SaveEncoderCenteringSettings(_encoderTuningSettings with { EncoderAutoCenterEnabled = value });
        }
    }

    public int EncoderIdleTimeoutMilliseconds
    {
        get => _encoderTuningSettings.EncoderIdleTimeoutMilliseconds;
        set
        {
            if (value is < 100 or > 2000) throw new ArgumentOutOfRangeException(nameof(value));
            if (value == EncoderIdleTimeoutMilliseconds) return;
            SaveEncoderCenteringSettings(_encoderTuningSettings with { EncoderIdleTimeoutMilliseconds = value });
        }
    }

    private void SaveEncoderCenteringSettings(EncoderTuningSettings settings)
    {
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            _encoderTuningSettings = settings;
            OnPropertyChanged(nameof(EncoderAutoCenterEnabled));
            OnPropertyChanged(nameof(EncoderIdleTimeoutMilliseconds));
            EncoderTuningSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save encoder centering settings: {exception}");
            EncoderTuningSettingsError = $"Nie można zapisać ustawień strojenia enkodera: {exception.Message}";
        }
    }

    public int EncoderResolutionDivider
    {
        get => _encoderResolutionDivider;
        set
        {
            if (value is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(value));
            if (_encoderResolutionDivider == value) return;
            var settings = _encoderTuningSettings with { ResolutionDivider = value };
            try
            {
                _encoderTuningSettingsStore.Save(settings);
                _encoderTuningSettings = settings;
                InvalidateEncoderMotion();
                Volatile.Write(ref _encoderResolutionDivider, value);
                OnPropertyChanged();
                EncoderTuningSettingsError = string.Empty;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceError($"Unable to save encoder resolution divider: {exception}");
                EncoderTuningSettingsError = $"Nie można zapisać ustawień strojenia enkodera: {exception.Message}";
            }
        }
    }
    public int TuningEncoderDivider
    {
        get => _tuningEncoderDivider;
        set
        {
            if (value is < 1 or > 1000) throw new ArgumentOutOfRangeException(nameof(value));
            if (_tuningEncoderDivider == value) return;
            var settings = _encoderTuningSettings with { TuningResolutionDivider = value };
            try
            {
                _encoderTuningSettingsStore.Save(settings);
                _encoderTuningSettings = settings;
                ResetEncoderMotionAccumulator();
                Volatile.Write(ref _tuningEncoderDivider, value);
                OnPropertyChanged();
                EncoderTuningSettingsError = string.Empty;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceError($"Unable to save tuning encoder divider: {exception}");
                EncoderTuningSettingsError = $"Nie można zapisać ustawień strojenia enkodera: {exception.Message}";
            }
        }
    }
    public IReadOnlyList<EncoderModifierAssignmentViewModel> EncoderModifierAssignments { get; }
    public EncoderModifierAssignmentViewModel TuningOsdShortcutAssignment { get; }
    public EncoderModifierAssignmentViewModel PinOsdShortcutAssignment { get; }
    public EncoderModifierAssignmentViewModel CancelFramesShortcutAssignment { get; }
    public EncoderModifierAssignmentViewModel SendCallsignShortcutAssignment { get; }
    public EncoderModifierAssignmentViewModel HudPinShortcutAssignment { get; }
    internal EncoderModifiers HudPinShortcut => _encoderTuningSettings.HudPinShortcut;
    public EncoderModifierAssignmentViewModel RemovePinnedFrequencyShortcutAssignment { get; }
    internal EncoderModifiers TuningOsdShortcutModifiers => _tuningOsdShortcutModifiers;
    internal EncoderModifiers PinOsdShortcut => _encoderTuningSettings.PinOsdShortcut;
    internal EncoderModifiers CancelFramesShortcut => _encoderTuningSettings.CancelFramesShortcut;
    internal EncoderModifiers SendCallsignShortcut => _encoderTuningSettings.SendCallsignShortcut;
    internal EncoderModifiers RemovePinnedFrequencyShortcut => _encoderTuningSettings.RemovePinnedFrequencyShortcut;
    public string EncoderModifiersError
    {
        get => LanguageService.TranslateStatus(_encoderModifiersError);
        private set
        {
            if (SetProperty(ref _encoderModifiersError, value))
                OnPropertyChanged(nameof(HasEncoderModifiersError));
        }
    }
    public bool HasEncoderModifiersError => _encoderModifiersError.Length > 0;
    internal const double SwrWarningThreshold = 1.5;
    internal const double SwrCriticalThreshold = 2.0;
    private const long VfoSwapDetectionWindowMilliseconds = 1000;
    private static readonly IBrush TransmitIndicatorRedBrush = new ImmutableSolidColorBrush(Color.FromRgb(229, 57, 53));

    public string BuildInfo { get; } = CreateBuildInfo();

    private static readonly (int Raw, double Watts)[] PowerCalibration =
    {
        (57, 5),
        (72, 10),
        (85, 15),
        (97, 20),
        (104, 25),
        (113, 30)
    };

    private static readonly (int Raw, double Swr)[] SwrCalibration =
    {
        (3, 1.0),
        (22, 1.2),
        (65, 1.5),
        (113, 2.0),
        (175, 3.0),
        (220, 5.0)
    };

    private static string CreateBuildInfo()
    {
        var assembly = typeof(MainViewModel).Assembly;
        var configuration = assembly.GetCustomAttribute<AssemblyConfigurationAttribute>()?.Configuration
            ?? throw new InvalidOperationException("Build configuration metadata is missing.");
        var metadata = assembly.GetCustomAttributes<AssemblyMetadataAttribute>()
            .ToDictionary(attribute => attribute.Key, attribute => attribute.Value);
        if (!metadata.TryGetValue("BuildTimestampUtc", out var timestampValue) || string.IsNullOrEmpty(timestampValue))
        {
            throw new InvalidOperationException("Build timestamp metadata is missing.");
        }

        if (!metadata.TryGetValue("BuildNumber", out var buildNumber) || string.IsNullOrEmpty(buildNumber))
        {
            throw new InvalidOperationException("Build number metadata is missing.");
        }

        var buildTimestamp = DateTime.ParseExact(
            timestampValue,
            "yyyyMMddHHmmssfff",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

        return $"{configuration} | {buildTimestamp.ToLocalTime():yyyy-MM-dd HH:mm:ss} | {buildNumber}";
    }

    private readonly CatSerialConnection _cat;
    private readonly Func<int, int, int> _setAndReadFrequency;
    private readonly Func<int, int, char, int> _setAndReadFrequencyAndMode;
    private readonly Action<int, char> _setBandSelectionMode;
    private readonly Action<int, int> _setEncoderFrequency;
    private readonly Func<bool> _readApiSplit;
    private readonly Func<bool, bool> _setApiSplit;
    private readonly Func<(bool IsTransmitting, int Target, int Confirmed)> _toggleApiTransmitVfo;
    private readonly Action<int, int> _setAudioGain;
    private readonly Action<int> _setProcessorLevel;
    private Action<int, int> _setManualNotchFrequency = null!;
    private Action<int, bool> _setManualNotchEnabled = null!;
    private Action<int, int> _setReceiverFilterWidth = null!;
    private Action<int, int> _setIfShift = null!;
    private Func<int, string, int> _readReceiverFilterValue = null!;
    private Action<int, int> _setContourFrequency = null!;
    private Action<int, bool> _setContourEnabled = null!;
    private Func<int, bool> _readDigitalNotchEnabled = null!;
    private Func<int, int> _readAgcMode = null!;
    private Action<int, bool> _setDigitalNotchEnabled = null!;
    private Action<int, int> _setAgcMode = null!;
    private Action<int> _setAmcLevel = null!;
    private Action<bool> _setMicrophoneEqualizerEnabled = null!;
    private readonly RotaryEncoderConnection? _rotaryEncoder;
    private readonly ConnectionSettingsStore _connectionSettingsStore;
    private readonly CatLogSettingsStore _catLogSettingsStore;
    private readonly HfPowerWarningSettingsStore _hfPowerWarningSettingsStore;
    private readonly SwrAlarmSettingsStore _swrAlarmSettingsStore;
    private readonly Log4OmSettingsStore _log4OmSettingsStore;
    private readonly CloseAfterPowerOffSettingsStore _closeAfterPowerOffSettingsStore;
    private readonly LocalApiSettingsStore _localApiSettingsStore;
    private readonly OmniRigSettingsStore _omniRigSettingsStore;
    private readonly ArbitrationSettingsStore _arbitrationSettingsStore;
    public OmniRigClientManagementViewModel OmniRigClients { get; }
    public bool CanToggleOmniRigServer => !IsOmniRigServerEnabled || !OmniRigClients.HasBlockingClients;
    private LocalApiSettings _localApiSettings = new();
    private OmniRigSettings _omniRigSettings = new();
    private ArbitrationSettings _arbitrationSettings = new();
    private readonly RadioCommandArbiter _radioCommandArbiter = new();
    private readonly SemaphoreSlim _localApiLifecycle = new(1, 1);
    private readonly LocalApiRetry _localApiRetry = new();
    private int _localApiRetryGeneration;
    private long _localApiLastStartWarning;
    private LocalWebSocketServer? _localApiServer;
    private MainViewModelRadioApiController? _radioApiController;
    private string _localApiStatus = "Serwer wyłączony";
    private string _localApiSettingsError = string.Empty;
    private int _localApiClientCount;
    private Log4OmSettings? _savedLog4OmSettings;
    private int _hfPowerWarningLimit = 25;
    private string _hfPowerWarningSettingsError = string.Empty;
    private int _swrAlarmTimeoutSeconds = SwrAlarmSettingsStore.DefaultTimeoutSeconds;
    private string _swrAlarmSettingsError = string.Empty;
    private long _swrAlarmClearStartedAtTimestamp;
    private bool _isSwrAlarmConditionActive;
    private SwrAlarmLevel _activeSwrAlarmLevel;
    private (string Text, FrequencyColor Color, bool Blinking)? _displayedAlarm;
    private bool _catErrorAlertActive;
    private bool _catDisconnectAlertActive;
    private bool _sdrDataAlertActive;
    private bool _catDisconnectWasUserInitiated;
    private bool _hadCatConnection;
    private string _log4OmSettingsError = string.Empty;
    private string _closeAfterPowerOffSettingsError = string.Empty;
    private ConnectionSettings? _savedConnectionSettings;
    private Func<IReadOnlyList<ComPortOption>> _scanComPorts = () =>
        OperatingSystem.IsWindows() ? ComPortScanner.Scan() : throw new PlatformNotSupportedException();
    private bool _preferredCatPortPending;
    private bool _autoConnectRadio = true;
    private bool _autoConnectStarted;
    private bool _autoConnectSuspended;
    private CancellationTokenSource? _autoConnectCancellation;
    private Task? _autoConnectTask;
    private CancellationTokenSource? _connectCancellation;
    private TaskCompletionSource<bool>? _connectCompletion;
    private bool _automaticConnectionAttempt;
    private int _preferredCatPortIndex;
    private string _connectionSettingsError = string.Empty;
    private readonly Queue<string> _catLogLines = new();
    private string? _catLogFolder;
    private CancellationTokenSource? _confirmationMonitorCancellation;
    private Task? _confirmationMonitorTask;
    private readonly object _transmitMeterSync = new();
    private CancellationTokenSource? _transmitMeterRequestCancellation;
    private readonly Action<int, CancellationToken> _requestTransmitMeterReading;
    private long _transmitMeterGeneration;
    private readonly SemaphoreSlim _dLevelOperation = new(1, 1);
    private readonly SemaphoreSlim _catOperation = new(1, 1);
    private readonly CatOperationScheduler _catOperationScheduler;
    private readonly RadioCommandService _radioCommandService;
    private readonly RadioSession _radioSession;
    private readonly SemaphoreSlim _meterSelectionOperation = new(1, 1);
    private CancellationTokenSource? _catOperationsCancellation
    {
        get => _radioCommandService.Connection;
        set => _radioCommandService.Connection = value;
    }
    private bool _isCatTimeoutMessageDismissed;
    private bool _catDiagnosticRunning;
    private int? _encoderPowerPendingTarget;
    private CancellationTokenSource? _frequencyRefreshCancellation;
    private bool _frequencyRefreshDelayPending;
    private bool _frequencyNoiseRefreshPending;
    private bool _frequencyRfPowerRefreshPending;
    private int _frequencyReceiverLevelRefreshMask;
    private readonly int[] _receiverLevelVersions = new int[4];
    private int? _pendingProcessorLevel;
    private int? _sendingProcessorLevel;
    private bool _processorChangeRunning;
    private int _processorLevelVersion;
    private long _processorAdjustmentGeneration;
    private int? _pendingMicrophoneGain;
    private int? _sendingMicrophoneGain;
    private int _microphoneGainVersion;
    private int _microphoneGainAdjustmentGeneration;
    private bool _microphoneGainChangeRunning;
    private int _pendingMicrophoneGainSteps;
    private bool _microphoneGainRefreshPending;
    private int _microphoneGainRefreshGeneration;
    private int? _pendingAmcLevel;
    private int? _requestedAmcLevel;
    private bool _amcChangeRunning;
    private int _amcVersion;
    private int _microphoneEqualizerVersion;
    private bool _microphoneEqualizerChangeRunning;
    private bool? _expectedMicrophoneEqualizer;
    private long _amcConfirmationDeadline;
    private long _microphoneEqualizerConfirmationDeadline;
    private readonly int?[,] _clarStates = new int?[2, 2];
    private readonly int?[,] _clarPending = new int?[2, 2];
    private readonly int?[,] _clarRequested = new int?[2, 2];
    private readonly bool[,] _clarChangeRunning = new bool[2, 2];
    private readonly int[,] _clarVersions = new int[2, 2];
    private readonly long[,] _clarConfirmationDeadlines = new long[2, 2];
    private Action<int, int, int> _setClarifier = null!;
    private Task<bool>? _disconnectTask;
    private string? _catTimeoutMessage;
    private bool _isDisposed;
    private bool _isDisconnecting;
    private bool _powerOffRequested;
    private TaskCompletionSource<bool>? _meterDetectorReadCompletion;
    private bool _requestedPeakMeterDetector;
    private int? _mainMeterCode;
    private int? _subMeterCode;
    private readonly RadioTuningState _radioTuningState;
    // Keep existing view-model paths on the same tuning-state instance.
    private int? _mainFrequencyHz { get => _radioTuningState.MainFrequencyHz; set => _radioTuningState.MainFrequencyHz = value; }
    private int? _subFrequencyHz { get => _radioTuningState.SubFrequencyHz; set => _radioTuningState.SubFrequencyHz = value; }
    private bool _isSplit { get => _radioTuningState.IsSplit; set => _radioTuningState.IsSplit = value; }
    private bool _isInitializingSplit;
    private int _apiVfoSwapInProgressCount;
    private Action _swapMainSub = null!;
    private TaskCompletionSource<bool>? _apiVfoSwapCompletion;
    private List<string>? _apiVfoSwapFrames;
    private int _apiVfoSwapInformationMask;
    private int _apiVfoSwapRequireSent;
    private int _apiVfoSwapSent;
    private FrequencyChange? _activeFrequencyChange;
    private FrequencyChange? _pendingFrequencyChange;
    private readonly Dictionary<int, FrequencyChange> _pendingFrequencyChanges = new();
    private bool _frequencyChangeRunning;
    private long _encoderAdjustmentGeneration;
    private char? _mainModeCode { get => _radioTuningState.MainModeCode; set => _radioTuningState.MainModeCode = value; }
    private char? _subModeCode { get => _radioTuningState.SubModeCode; set => _radioTuningState.SubModeCode = value; }
    private ReceiverFilterCatState? _mainFilterState;
    private ReceiverFilterCatState? _subFilterState;
    private readonly bool?[] _dnfStates = new bool?[2];
    private readonly int?[] _agcModes = new int?[2];
    private readonly int[,] _dspStateVersions = new int[2, 2];
    private readonly int[] _dspContextVersions = new int[2];
    private readonly int?[,] _dspUnavailableContexts = new int?[2, 2];
    private readonly long[,] _dspRetryAfter = new long[2, 2];
    private int _dspSelectionVersion;
    private ReceiverFilterAdjustment? _pendingReceiverFilterAdjustment;
    private ReceiverFilterAdjustment? _sendingReceiverFilterAdjustment;
    private ReceiverFilterAdjustment? _receiverFilterAutoInfoGuard;
    private bool _receiverFilterAdjustmentRunning;
    private long _receiverFilterAdjustmentGeneration;
    private long _receiverFilterAutoInfoGuardUntil;
    private (bool Connected, int? Vfo, char? Mode, int? Nb, int? Dnr)? _dismissedNoiseWarning;
    private (bool Active, int? Vfo, int? Watts, int Limit)? _dismissedPowerWarning;
    private bool _startupTransmitVfoChecked;
    private bool _startupSubWarningPending;
    private bool _mainIsMemoryMode;
    private bool _subIsMemoryMode;
    private bool _mainIsMemoryTune;
    private bool _subIsMemoryTune;
    private bool _isApplyingRadioAudioGain;
    private double _mainVolumeBeforeMute;
    private double _subVolumeBeforeMute;
    private readonly Dictionary<int, int> _rfPowerLimits = new();
    private int? _rfPowerWatts;
    private bool _spa1Detected;
    private bool? _tunerEnabled;
    private int? _tunerAntenna;
    private readonly int?[] _tunerTypes = new int?[2];
    private bool _tunerInitialReadRequested;
    private bool _tunerInitializationCompleted;
    private CancellationTokenSource? _rfPowerChangeCancellation;
    private TaskCompletionSource<int>? _rfPowerReadCompletion;
    private (int Vfo, int Band, bool IsAm)? _rfPowerContext;
    private bool _isApplyingFuncKnobFromRadio;
    private int? _funcKnobCode;
    private bool _isApplyingTuningSpeedFromRadio;
    private PendingVfoSwap? _pendingVfoSwap;
    private PendingAudioGainUpdate? _pendingAudioGainUpdate;

    private sealed record ReceiverFilterAdjustment(
        int Vfo,
        char ModeCode,
        string Function,
        ReceiverFilterCatState Target,
        bool WriteValue,
        bool? NotchEnabledCommand,
        bool? ContourEnabledCommand,
        long Generation);

    private readonly record struct AudioGainState(
        double MainLevel,
        double SubLevel,
        bool MainMuted,
        bool SubMuted,
        double MainLevelBeforeMute,
        double SubLevelBeforeMute);
    private readonly record struct PendingVfoSwap(
        int FirstVfo,
        int FirstFrequencyHz,
        int ExpectedVfo,
        int ExpectedFrequencyHz,
        long StartedAtMilliseconds);
    private readonly record struct PendingAudioGainUpdate(AudioGainState State, int UpdatedVfoMask, long ReceivedAtMilliseconds);
    private sealed record FrequencyChange(int Vfo, int FrequencyHz, char? ModeCode, bool IsEncoder,
        RadioCommandOrigin Origin,
        long EncoderGeneration, CancellationTokenSource? Connection, PinnedFrequencyViewModel? PinnedFrequency,
        RadioCommandArbiter.FrequencyReservation? Reservation, RadioTuningSnapshot? SafetySnapshot)
    {
        public TaskCompletionSource<bool> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool IsBandSelection { get; init; }
    }

    [ObservableProperty]
    private ComPortOption? _selectedComPort;

    [ObservableProperty]
    private string _selectedBaudRate = "4800";

    public bool AutoConnectRadio
    {
        get => _autoConnectRadio;
        set
        {
            if (SetProperty(ref _autoConnectRadio, value))
            {
                SaveConnectionPreferences();
                if (!value)
                {
                    StopAutomaticConnection();
                    if (!IsConnected && !IsConnecting)
                        ConnectionStatus = AvailableComPorts.Count == 0 ? "OCZEKIWANIE NA RADIO"
                            : _catDisconnectAlertActive ? "BŁĄD CAT" : "NIEPOŁĄCZONY";
                    if (_catDisconnectAlertActive)
                        StartAutomaticConnection();
                }
                else if (_autoConnectStarted)
                {
                    _autoConnectSuspended = false;
                    StartAutomaticConnection();
                }
                ToggleConnectionCommand.NotifyCanExecuteChanged();
            }
        }
    }

    public int PreferredCatPortIndex
    {
        get => _preferredCatPortIndex;
        set
        {
            if (value is not (0 or 1) || !SetProperty(ref _preferredCatPortIndex, value))
                return;
            SaveConnectionPreferences();
            if (IsConnected || IsConnecting)
                _preferredCatPortPending = true;
            else
                SelectPreferredCatPort();
        }
    }

    public string ConnectionSettingsError
    {
        get => LanguageService.TranslateStatus(_connectionSettingsError);
        private set
        {
            if (SetProperty(ref _connectionSettingsError, value))
                OnPropertyChanged(nameof(HasConnectionSettingsError));
        }
    }
    public bool HasConnectionSettingsError => _connectionSettingsError.Length > 0;

    public bool IsConnected
    {
        get => _radioTuningState.IsConnected;
        set
        {
            if (_radioTuningState.IsConnected == value) return;
            OnPropertyChanging();
            _radioSession.SetConnected(value);
            OnIsConnectedChanged(value);
            OnPropertyChanged();
        }
    }

    internal bool IsCatDisconnecting => _isDisconnecting;

    [ObservableProperty]
    private bool _isAlwaysOnTop = true;

    [ObservableProperty]
    private bool _closeAfterPowerOff = true;

    [ObservableProperty]
    private bool _isLocalApiEnabled = true;

    [ObservableProperty]
    private string _localApiPort = "18765";

    [ObservableProperty]
    private bool _isOmniRigServerEnabled;
    private bool _updatingOmniRigHostState;

    [ObservableProperty]
    private bool _omniRigAutomaticStartup = true;

    [ObservableProperty]
    private bool _startMinimizedToSystemTray;

    [ObservableProperty]
    private bool _closeToSystemTray = true;

    [ObservableProperty]
    private bool _minimizeToSystemTray;

    [ObservableProperty]
    private bool _arbitrationEnabled;

    [ObservableProperty]
    private int _arbitrationCatPttWatchdogSeconds = 120;

    [ObservableProperty]
    private int _omniRigRig1ProfileIndex;

    [ObservableProperty]
    private int _omniRigRig2ProfileIndex;

    [ObservableProperty]
    private string _omniRigStatus = "Serwer wyłączony";

    [ObservableProperty]
    private string _omniRigRegistrationStatus = "Rejestracja nie zmodyfikowana";

    [ObservableProperty]
    private string _omniRigSettingsError = string.Empty;

    [ObservableProperty]
    private string _arbitrationSettingsError = string.Empty;

    [ObservableProperty]
    private int _selectedLanguageIndex;

    [ObservableProperty]
    private bool _isConnecting;

    private string _connectionStatus = "NIEPOŁĄCZONY";
    private string _statusMessage = string.Empty;
    private bool _isStatusMessageError;
    private string? _recoverableFrequencyCatError;
    private string? _rfPowerReadError;
    private int _rfPowerVersion;
    private string _catLogFileError = string.Empty;

    [ObservableProperty]
    private string _catLog = string.Empty;

    [ObservableProperty]
    private bool _isCatLogAutoScroll = true;

    [ObservableProperty]
    private string _log4OmHost = Log4OmSettingsStore.DefaultHost;

    [ObservableProperty]
    private string _log4OmPort = Log4OmSettingsStore.DefaultPort.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    private string _log4OmReceivePort = Log4OmSettingsStore.DefaultReceivePort.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    private bool _log4OmReceiveEnabled;

    [ObservableProperty]
    private string _log4OmDisplayTimeout = Log4OmSettingsStore.DefaultDisplayTimeoutSeconds.ToString(CultureInfo.InvariantCulture);

    [ObservableProperty]
    private string? _selectedFuncKnobOption;

    [ObservableProperty]
    private int _selectedTuningSpeed = -1;

    public IReadOnlyList<TuningSpeedOption> TuningSpeedOptions { get; } = new TuningSpeedOption[]
    {
        new("Wolne", "Slow"),
        new("Normalne", "Normal"),
        new("Szybkie", "Fast")
    };

    [ObservableProperty]
    private string _powerOutputReading = "-- W";

    [ObservableProperty]
    private double? _powerOutputMeterValue;

    [ObservableProperty]
    private string _swrReading = "--";

    private double _swrValue;

    [ObservableProperty]
    private string _alcReading = "-- %";

    [ObservableProperty]
    private int _alcPercent;

    [ObservableProperty]
    private double? _alcMeterValue;

    [ObservableProperty]
    private string _mainFrequencyDisplay = "--";

    [ObservableProperty]
    private string _subFrequencyDisplay = "--";

    [ObservableProperty]
    private string _mainModulationDisplay = "--";

    [ObservableProperty]
    private string _subModulationDisplay = "--";

    [ObservableProperty]
    private double _mainVolumeLevel;

    [ObservableProperty]
    private double _subVolumeLevel;

    [ObservableProperty]
    private bool _isMainVolumeMuted;

    [ObservableProperty]
    private bool _isSubVolumeMuted;

    [ObservableProperty]
    private int _sMeterRaw;

    [ObservableProperty]
    private string _sMeterReading = "--";

    [ObservableProperty]
    private int _subSMeterRaw;

    [ObservableProperty]
    private string _subSMeterReading = "--";

    [ObservableProperty]
    private decimal? _dLevel;

    [ObservableProperty]
    private bool _isDLevelUpdating;

    [ObservableProperty]
    private int? _noiseBlankerLevel;

    [ObservableProperty]
    private bool _isNoiseBlankerUpdating;

    [ObservableProperty]
    private int? _digitalNoiseReductionLevel;

    [ObservableProperty]
    private int? _processorLevel;

    [ObservableProperty]
    private int? _microphoneGainLevel;

    [ObservableProperty]
    private bool? _processorEnabled;

    [ObservableProperty]
    private int? _amcLevel;

    [ObservableProperty]
    private bool? _microphoneEqualizerEnabled;

    [ObservableProperty]
    private bool _isDigitalNoiseReductionUpdating;

    [ObservableProperty]
    private int? _mainRfGainLevel;

    [ObservableProperty]
    private int? _subRfGainLevel;

    [ObservableProperty]
    private int? _mainSquelchLevel;

    [ObservableProperty]
    private int? _subSquelchLevel;

    public bool IsTransmitting
    {
        get => _radioTuningState.IsTransmitting;
        set
        {
            if (_radioTuningState.IsTransmitting == value) return;
            OnPropertyChanging();
            _radioTuningState.IsTransmitting = value;
            OnIsTransmittingChanged(value);
            OnPropertyChanged();
        }
    }

    public int? TransmitVfo
    {
        get => _radioTuningState.TransmitVfo;
        set
        {
            if (_radioTuningState.TransmitVfo == value) return;
            OnPropertyChanging();
            _radioTuningState.TransmitVfo = value;
            OnTransmitVfoChanged(value);
            OnPropertyChanged();
        }
    }

    [ObservableProperty]
    private bool? _isPeakMeterDetector;

    [ObservableProperty]
    private bool _isMeterDetectorUpdating;

    public int SMeterSRangeValue => Math.Min(SMeterRaw, 125);
    public int SMeterOverRangeValue => Math.Max(SMeterRaw - 125, 0);
    public int SubSMeterSRangeValue => Math.Min(SubSMeterRaw, 125);
    public int SubSMeterOverRangeValue => Math.Max(SubSMeterRaw - 125, 0);
    public string DLevelReading => DLevel is decimal level
        ? $"{level.ToString("+0.0;-0.0;+0.0", CultureInfo.InvariantCulture)} dB"
        : "-- dB";
    public bool CanIncreaseDLevel => IsConnected && !IsDLevelUpdating && DLevel is < 30m;
    public bool CanDecreaseDLevel => IsConnected && !IsDLevelUpdating && DLevel is > -30m;
    public string NoiseBlankerLevelReading => NoiseBlankerLevel is 0
        ? "OFF"
        : NoiseBlankerLevel?.ToString(CultureInfo.InvariantCulture) ?? "--";
    public bool CanIncreaseNoiseBlankerLevel => IsConnected && !IsNoiseBlankerUpdating && NoiseBlankerLevel is < 10;
    public bool CanDecreaseNoiseBlankerLevel => IsConnected && !IsNoiseBlankerUpdating && NoiseBlankerLevel is > 0;
    public string DigitalNoiseReductionLevelReading => DigitalNoiseReductionLevel is 0
        ? "OFF"
        : DigitalNoiseReductionLevel?.ToString(CultureInfo.InvariantCulture) ?? "--";
    public bool CanIncreaseDigitalNoiseReductionLevel => IsConnected && !IsDigitalNoiseReductionUpdating && DigitalNoiseReductionLevel is < 10;
    public bool CanDecreaseDigitalNoiseReductionLevel => IsConnected && !IsDigitalNoiseReductionUpdating && DigitalNoiseReductionLevel is > 0;

    public ObservableCollection<string> BaudRates { get; } = new ObservableCollection<string> { "4800", "9600", "19200", "38400", "115200" };

    public ObservableCollection<ComPortOption> AvailableComPorts { get; } = new();
    public ObservableCollection<MeterOptionViewModel> MainMeters { get; }
    public ObservableCollection<MeterOptionViewModel> SubMeters { get; }
    public ObservableCollection<AudioInputDeviceOption> AudioInputDevices { get; }
    public ObservableCollection<PinnedFrequencyViewModel> MainPinnedFrequencies { get; } = new();
    public ObservableCollection<PinnedFrequencyViewModel> SubPinnedFrequencies { get; } = new();
    public PinnedFrequencyViewModel? MainSelectedPinnedFrequency =>
        MainPinnedFrequencies.FirstOrDefault(item => item.IsSelected);
    public PinnedFrequencyViewModel? SubSelectedPinnedFrequency =>
        SubPinnedFrequencies.FirstOrDefault(item => item.IsSelected);
    public ObservableCollection<string> FuncKnobOptions { get; } = new()
    {
        "D-LEVEL",
        "RF POWER",
        "MIC GAIN",
        "AMC LEVEL",
        "PROC LEVEL",
        "VOX GAIN",
        "MONI LEVEL",
        "CONTRAST",
        "DIMMER"
    };

    public event Action? CatLogOldestLineRemoved;
    public event Action<string>? CatLogLineAdded;

    public string ConnectionStatus
    {
        get => LanguageService.TranslateStatus(_connectionStatus);
        set
        {
            if (_connectionStatus == value)
            {
                return;
            }

            _connectionStatus = value;
            OnPropertyChanged();
        }
    }

    public string StatusMessage
    {
        get => LanguageService.TranslateStatus(VisibleCatTimeoutMessage ?? _statusMessage);
        set => SetStatusMessage(value, isError: false);
    }

    private string? VisibleCatTimeoutMessage => _isCatTimeoutMessageDismissed ? null : _catTimeoutMessage;

    public bool CanDismissStatusError => !string.IsNullOrEmpty(VisibleCatTimeoutMessage)
        || (_isStatusMessageError && !string.IsNullOrEmpty(_statusMessage));

    private void SetStatusMessage(string message, bool isError)
    {
        if (_recoverableFrequencyCatError != message)
            _recoverableFrequencyCatError = null;
        if (_statusMessage != message)
        {
            _statusMessage = message;
            OnPropertyChanged(nameof(StatusMessage));
            OnPropertyChanged(nameof(CanDismissStatusError));
        }

        if (_isStatusMessageError != isError)
        {
            _isStatusMessageError = isError;
            OnPropertyChanged(nameof(StatusMessageBrush));
            OnPropertyChanged(nameof(CanDismissStatusError));
        }

        var catError = isError
            && (message.Contains("CAT", StringComparison.OrdinalIgnoreCase)
                || message.Contains("Cat Error", StringComparison.OrdinalIgnoreCase));
        if (_catErrorAlertActive != catError)
        {
            _catErrorAlertActive = catError;
            RefreshDisplayAlarm();
        }
        else if (!isError && _catErrorAlertActive)
        {
            _catErrorAlertActive = false;
            RefreshDisplayAlarm();
        }
    }

    private void SetStatusError(string message) => SetStatusMessage(message, isError: true);

    public IBrush StatusMessageBrush => VisibleCatTimeoutMessage is null && !_isStatusMessageError
        ? new ImmutableSolidColorBrush(Color.FromRgb(195, 206, 202))
        : new ImmutableSolidColorBrush(Color.FromRgb(231, 76, 60));

    public void DismissStatusError()
    {
        if (!CanDismissStatusError)
        {
            return;
        }

        if (_isStatusMessageError)
        {
            SetStatusMessage(string.Empty, isError: false);
        }

        if (VisibleCatTimeoutMessage is not null)
        {
            _isCatTimeoutMessageDismissed = true;
            OnPropertyChanged(nameof(StatusMessage));
            OnPropertyChanged(nameof(StatusMessageBrush));
            OnPropertyChanged(nameof(CanDismissStatusError));
        }
    }

    public string CatLogFileError
    {
        get => LanguageService.TranslateStatus(_catLogFileError);
        set
        {
            if (_catLogFileError == value)
            {
                return;
            }

            _catLogFileError = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HasCatLogFileError));
        }
    }

    public string ConnectButtonText => IsConnecting
        ? LanguageService.TranslateStatus(_isDisconnecting ? "Rozłączanie..." : "Rozłącz")
        : IsConnected
            ? LanguageService.TranslateStatus("Rozłącz")
            : LanguageService.TranslateStatus("Połącz");
    public bool CanSelectComPort => !IsConnected && !IsConnecting;
    public bool CanSelectBaudRate => !IsConnected && !IsConnecting;
    public bool CanPowerOffRadio => IsConnected && !IsConnecting;
    public string CatLogAutoScrollButtonText => LanguageService.TranslateStatus(
        IsCatLogAutoScroll ? "AUTO-PRZEWIJANIE: WŁ." : "AUTO-PRZEWIJANIE: WYŁ.");
    public bool HasCatLogFileError => !string.IsNullOrEmpty(_catLogFileError);
    public string? CatLogFolder => _catLogFolder;
    public bool HasCatLogFolder => _catLogFolder is not null;
    public bool IsCatLogFolderUnset => _catLogFolder is null;
    public bool IsAverageMeterDetector => IsPeakMeterDetector == false;
    public bool IsPeakMeterDetectorSelected => IsPeakMeterDetector == true;
    public bool CanSelectMeterDetector => IsConnected && !IsMeterDetectorUpdating;
    public string MainSelectedMeterLabel => _mainMeterCode is int code
        ? MeterOptionViewModel.GetLabel(code)
        : "--";
    public string SubSelectedMeterLabel => _subMeterCode is int code
        ? MeterOptionViewModel.GetLabel(code)
        : "--";
    public bool CanTuneAntenna => IsConnected && !IsTransmitting
        && (TransmitVfo == 0 ? _mainFrequencyHz : TransmitVfo == 1 ? _subFrequencyHz : null) is > 0 and <= 30_000_000;
    public string TransmitAmateurBand => (IsConnected
        ? TransmitVfo == 0 ? _mainFrequencyHz : TransmitVfo == 1 ? _subFrequencyHz : null
        : null) switch
    {
        >= 135_700 and <= 137_800 => "2200 m",
        >= 472_000 and <= 479_000 => "630 m",
        >= 1_810_000 and <= 2_000_000 => "160 m",
        >= 3_500_000 and <= 3_800_000 => "80 m",
        >= 5_351_500 and <= 5_366_500 => "60 m",
        >= 7_000_000 and <= 7_200_000 => "40 m",
        >= 10_100_000 and <= 10_150_000 => "30 m",
        >= 14_000_000 and <= 14_350_000 => "20 m",
        >= 18_068_000 and <= 18_168_000 => "17 m",
        >= 21_000_000 and <= 21_450_000 => "15 m",
        >= 24_890_000 and <= 24_990_000 => "12 m",
        >= 28_000_000 and <= 29_700_000 => "10 m",
        >= 50_000_000 and <= 52_000_000 => "6 m",
        >= 70_000_000 and <= 70_500_000 => "4 m",
        >= 144_000_000 and <= 146_000_000 => "2 m",
        >= 430_000_000 and <= 440_000_000 => "70 cm",
        _ => "--"
    };
    public string RfPowerReading => _rfPowerWatts is int watts ? $"{watts} W" : "-- W";
    public int RfPowerBarValue => CanSetRfPower && _rfPowerWatts is int watts ? watts : 0;
    public int PowerOutputMeterMaximum => CanSetRfPower ? MaximumRfPower : 100;
    public string PowerOutputMeterMaximumReading => $"{PowerOutputMeterMaximum} W";
    public double? SwrMeterValue => _swrValue >= 1 ? _swrValue : null;
    public int? RfPowerWatts => _rfPowerWatts;
    public int? MainFrequencyHz => _mainFrequencyHz;
    public int? SubFrequencyHz => _subFrequencyHz;
    public char? MainModeCode => _mainModeCode;
    public char? SubModeCode => _subModeCode;
    internal bool IsSwrAlarmHeld => !_isSwrAlarmConditionActive && _activeSwrAlarmLevel != SwrAlarmLevel.None;
    internal bool IsSwrProgramAlarm => _activeSwrAlarmLevel == SwrAlarmLevel.Red;
    public string RfPowerOverLimitReading => _rfPowerWatts is int watts && watts > _hfPowerWarningLimit
        ? $"+{watts - _hfPowerWarningLimit} W"
        : string.Empty;
    public double HfPowerWarningLimit
    {
        get => _hfPowerWarningLimit;
        set
        {
            if (!double.IsFinite(value) || value < 5 || value > 100)
            {
                throw new ArgumentOutOfRangeException(nameof(value));
            }

            var watts = (int)Math.Round(value, MidpointRounding.AwayFromZero);
            if (_hfPowerWarningLimit == watts)
            {
                return;
            }

            _hfPowerWarningLimit = watts;
            OnPropertyChanged();
            OnPropertyChanged(nameof(HfPowerWarningLimitReading));
            RefreshPowerWarnings();
            OnPropertyChanged(nameof(RfPowerOverLimitReading));
            try
            {
                _hfPowerWarningSettingsStore.Save(watts);
                HfPowerWarningSettingsError = string.Empty;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceError($"Unable to save the HF power warning limit: {exception}");
                HfPowerWarningSettingsError = $"Nie można zapisać limitu ostrzegawczego mocy KF: {exception.Message}";
            }
        }
    }
    public string HfPowerWarningLimitReading => $"{_hfPowerWarningLimit} W";
    public IReadOnlyList<int> SwrAlarmTimeoutOptions { get; } =
        Enumerable.Range(SwrAlarmSettingsStore.MinimumTimeoutSeconds,
            SwrAlarmSettingsStore.MaximumTimeoutSeconds - SwrAlarmSettingsStore.MinimumTimeoutSeconds + 1).ToArray();
    public int SwrAlarmTimeoutSeconds
    {
        get => _swrAlarmTimeoutSeconds;
        set
        {
            if (value is < SwrAlarmSettingsStore.MinimumTimeoutSeconds or > SwrAlarmSettingsStore.MaximumTimeoutSeconds)
                throw new ArgumentOutOfRangeException(nameof(value));
            if (_swrAlarmTimeoutSeconds == value) return;

            _swrAlarmTimeoutSeconds = value;
            OnPropertyChanged();
            if (_swrAlarmClearTimer.IsEnabled) UpdateSwrAlarmClearTimer();
            try
            {
                _swrAlarmSettingsStore.Save(value);
                SwrAlarmSettingsError = string.Empty;
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceError($"Unable to save the SWR alarm settings: {exception}");
                SwrAlarmSettingsError = $"Nie można zapisać ustawień alarmu SWR: {exception.Message}";
            }
        }
    }
    public string SwrAlarmSettingsError
    {
        get => LanguageService.TranslateStatus(_swrAlarmSettingsError);
        private set
        {
            if (SetProperty(ref _swrAlarmSettingsError, value))
                OnPropertyChanged(nameof(HasSwrAlarmSettingsError));
        }
    }
    public bool HasSwrAlarmSettingsError => _swrAlarmSettingsError.Length > 0;
    public string HfPowerWarningSettingsError
    {
        get => LanguageService.TranslateStatus(_hfPowerWarningSettingsError);
        private set
        {
            if (SetProperty(ref _hfPowerWarningSettingsError, value))
            {
                OnPropertyChanged(nameof(HasHfPowerWarningSettingsError));
            }
        }
    }
    public bool HasHfPowerWarningSettingsError => _hfPowerWarningSettingsError.Length > 0;
    public string CloseAfterPowerOffSettingsError
    {
        get => LanguageService.TranslateStatus(_closeAfterPowerOffSettingsError);
        private set
        {
            if (SetProperty(ref _closeAfterPowerOffSettingsError, value))
            {
                OnPropertyChanged(nameof(HasCloseAfterPowerOffSettingsError));
            }
        }
    }
    public bool HasCloseAfterPowerOffSettingsError => _closeAfterPowerOffSettingsError.Length > 0;
    public string LocalApiStatus
    {
        get => LanguageService.TranslateStatus(_localApiStatus);
        private set
        {
            if (SetProperty(ref _localApiStatus, value))
            {
                OnPropertyChanged(nameof(LocalApiAddress));
            }
        }
    }
    public string LocalApiSettingsError
    {
        get => LanguageService.TranslateStatus(_localApiSettingsError);
        private set
        {
            if (SetProperty(ref _localApiSettingsError, value))
            {
                OnPropertyChanged(nameof(HasLocalApiSettingsError));
            }
        }
    }
    public bool HasLocalApiSettingsError => _localApiSettingsError.Length > 0;
    public int LocalApiClientCount
    {
        get => _localApiClientCount;
        private set => SetProperty(ref _localApiClientCount, value);
    }
    public string LocalApiAddress => $"ws://127.0.0.1:{_localApiSettings.Port}/radio";
    public string Log4OmSettingsError
    {
        get => LanguageService.TranslateStatus(_log4OmSettingsError);
        private set
        {
            if (SetProperty(ref _log4OmSettingsError, value))
            {
                OnPropertyChanged(nameof(HasLog4OmSettingsError));
            }
        }
    }
    public bool HasLog4OmSettingsError => _log4OmSettingsError.Length > 0;
    public bool IsRfPowerWarning => IsConnected
        && (TransmitVfo == 0 ? _mainModeCode : TransmitVfo == 1 ? _subModeCode : null) == 'C'
        && (TransmitVfo == 0 ? _mainFrequencyHz : TransmitVfo == 1 ? _subFrequencyHz : null) is > 0 and <= 30_000_000
        && _rfPowerWatts > _hfPowerWarningLimit;
    public bool IsMainNoiseWarning => IsConnected && TransmitVfo == 0 && _mainModeCode == 'C'
        && (NoiseBlankerLevel is > 0 || DigitalNoiseReductionLevel is > 0) && _dismissedNoiseWarning is null;
    public bool IsSubNoiseWarning => IsConnected && TransmitVfo == 1 && _subModeCode == 'C'
        && (NoiseBlankerLevel is > 0 || DigitalNoiseReductionLevel is > 0) && _dismissedNoiseWarning is null;
    private bool IsDataUNoiseAlarmActive => IsConnected
        && (TransmitVfo == 0 ? _mainModeCode : TransmitVfo == 1 ? _subModeCode : null) == 'C'
        && (NoiseBlankerLevel is > 0 || DigitalNoiseReductionLevel is > 0);
    public bool IsMainPowerWarning => IsRfPowerWarning && TransmitVfo == 0 && _dismissedPowerWarning is null;
    public bool IsSubPowerWarning => IsRfPowerWarning && TransmitVfo == 1 && _dismissedPowerWarning is null;
    public bool IsSubStartupWarning => IsConnected && TransmitVfo == 1 && _startupSubWarningPending;
    public AlertSettingsViewModel AlertSettings { get; }
    public bool IsTunerOffAlert => IsConnected && _spa1Detected && _tunerEnabled == false
        && _tunerAntenna is int antenna && _tunerTypes[antenna] is 0 or 1;
    public bool ShowTunerOffTrxAlert => IsTunerOffAlert && AlertSettings.TunerOff.Trx;
    public bool ShowTunerOffOsdAlert => IsTunerOffAlert && AlertSettings.TunerOff.Osd;
    public bool ShowMainNoiseWarning => AlertSettings.Noise.Trx && IsMainNoiseWarning;
    public bool ShowSubNoiseWarning => AlertSettings.Noise.Trx && IsSubNoiseWarning;
    public bool IsMainVfoWarning => ShowMainNoiseWarning || (AlertSettings.Power.Trx && IsMainPowerWarning);
    public bool IsSubVfoWarning => ShowSubNoiseWarning || (AlertSettings.Power.Trx && IsSubPowerWarning)
        || (AlertSettings.Sub.Trx && IsSubStartupWarning);
    public bool ShowMainPowerWarning => AlertSettings.Power.Trx && IsMainPowerWarning && !ShowMainNoiseWarning;
    public bool ShowSubPowerWarning => AlertSettings.Power.Trx && IsSubPowerWarning && !ShowSubNoiseWarning;
    public bool ShowSubStartupWarning => AlertSettings.Sub.Trx && IsSubStartupWarning && !ShowSubNoiseWarning
        && !(AlertSettings.Power.Trx && IsSubPowerWarning);
    public bool ShowSubStartupLcdAcknowledgement => IsSubStartupWarning && AlertSettings.Sub.Lcd && !AlertSettings.Sub.Trx;
    public bool IsOutOfHamBandAlert => GetConfirmedTransmitFrequencyHz() is long frequencyHz
        && !IaruRegion1BandPlan.IsAmateurFrequency(frequencyHz);
    public bool ShowMainOutOfHamBandWarning => AlertSettings.OutOfHamBand.Trx
        && IsOutOfHamBandAlert && GetConfirmedTransmitVfo() == 0;
    public bool ShowSubOutOfHamBandWarning => AlertSettings.OutOfHamBand.Trx
        && IsOutOfHamBandAlert && GetConfirmedTransmitVfo() == 1;
    public bool IsMainVfoAlertVisible => IsMainVfoWarning || ShowMainOutOfHamBandWarning;
    public bool IsSubVfoAlertVisible => IsSubVfoWarning || ShowSubOutOfHamBandWarning;
    public bool ShowSwrOsdAlert => AlertSettings.Swr.Osd;
    public bool IsRfPower5Selected => _rfPowerWatts == 5;
    public bool IsRfPower10Selected => _rfPowerWatts == 10;
    public bool IsRfPower15Selected => _rfPowerWatts == 15;
    public bool IsRfPower20Selected => _rfPowerWatts == 20;
    public bool IsRfPower25Selected => _rfPowerWatts == 25;
    public bool IsRfPower30Selected => _rfPowerWatts == 30;
    public bool IsRfPower50Selected => _rfPowerWatts == 50;
    public bool IsRfPower100Selected => _rfPowerWatts == 100;
    public int MaximumRfPower
    {
        get
        {
            if (_rfPowerContext is not { } context || !_rfPowerLimits.TryGetValue(context.Band, out var maximum))
            {
                return 5;
            }

            var amItem = context.Band is 8 or 9 ? 11 : 10;
            return context.IsAm && _rfPowerLimits.TryGetValue(amItem, out var amMaximum)
                ? Math.Min(maximum, amMaximum)
                : maximum;
        }
    }
    private int? GetRadioApiMaximumRfPower()
    {
        if (_rfPowerContext is not { } context || !_rfPowerLimits.TryGetValue(context.Band, out var maximum))
        {
            return null;
        }

        if (!context.IsAm)
        {
            return maximum;
        }

        var amItem = context.Band is 8 or 9 ? 11 : 10;
        return _rfPowerLimits.TryGetValue(amItem, out var amMaximum)
            ? Math.Min(maximum, amMaximum)
            : null;
    }

    public bool CanSetRfPower => IsConnected && _rfPowerWatts.HasValue && _rfPowerContext.HasValue
        && _rfPowerLimits.ContainsKey(_rfPowerContext.Value.Band)
        && (!_rfPowerContext.Value.IsAm || _rfPowerLimits.ContainsKey(_rfPowerContext.Value.Band is 8 or 9 ? 11 : 10));
    public bool CanPinMainFrequency => IsConnected && _mainFrequencyHz.HasValue && _mainModeCode.HasValue;
    public bool CanPinSubFrequency => IsConnected && _subFrequencyHz.HasValue && _subModeCode.HasValue;
    public string MainVfoModeLabel => _mainIsMemoryTune ? "MT" : _mainIsMemoryMode ? "MEM" : "VFO";
    public string SubVfoModeLabel => _subIsMemoryTune ? "MT" : _subIsMemoryMode ? "MEM" : "VFO";
    public bool IsMainFrequencyEditable => (!_mainIsMemoryMode || _mainIsMemoryTune) && !(IsTransmitting && TransmitVfo != 1);
    public bool IsSubFrequencyEditable => (!_subIsMemoryMode || _subIsMemoryTune) && !(IsTransmitting && TransmitVfo != 0);
    public string MainVfoStateText => TransmitVfo switch { 0 => "TRX", 1 => "RX", _ => string.Empty };
    public string SubVfoStateText => TransmitVfo switch { 0 => "RX", 1 => "TRX", _ => string.Empty };
    public bool IsMainVolumeMaxIconVisible => MainVolumeLevel > 0;
    public bool IsMainVolumeMutedIconVisible => MainVolumeLevel <= 0;
    public bool IsSubVolumeMaxIconVisible => SubVolumeLevel > 0;
    public bool IsSubVolumeMutedIconVisible => SubVolumeLevel <= 0;
    public IBrush MainVfoStateBrush => GetVfoStateBrush(TransmitVfo == 0);
    public IBrush SubVfoStateBrush => GetVfoStateBrush(TransmitVfo == 1);
    public bool IsMainVfoTransmitting => IsTransmitting && TransmitVfo == 0;
    public bool IsSubVfoTransmitting => IsTransmitting && TransmitVfo == 1;
    public IBrush MainFrequencyBrush => GetFrequencyBrush(IsTransmitting && TransmitVfo == 0, TransmitVfo == 1);
    public IBrush SubFrequencyBrush => GetFrequencyBrush(IsTransmitting && TransmitVfo == 1, TransmitVfo == 0);
    public double MainFrequencyFontSize => TransmitVfo == 0 ? 28 : 22;
    public double SubFrequencyFontSize => TransmitVfo == 1 ? 28 : 22;
    public IBrush ConnectionIndicatorBrush => IsConnected
        ? new SolidColorBrush(Color.FromRgb(182, 214, 108))
        : new SolidColorBrush(Color.FromRgb(239, 83, 80));
    public string TransmitStatusText => LanguageService.TranslateStatus(
        IsTransmitting ? "TX - NADAWANIE" : "RX - ODBIÓR");
    public IBrush TransmitStatusBrush => IsTransmitting
        ? TransmitIndicatorRedBrush
        : new SolidColorBrush(Color.FromRgb(40, 106, 154));
    public IBrush AlcIndicatorBrush => AlcPercent > 70
        ? new SolidColorBrush(Color.FromRgb(231, 76, 60))
        : AlcPercent > 50
            ? new SolidColorBrush(Color.FromRgb(213, 154, 66))
            : new SolidColorBrush(Color.FromRgb(233, 239, 237));
    public IBrush SwrIndicatorBrush => _swrValue > SwrCriticalThreshold
        ? new SolidColorBrush(Color.FromRgb(229, 57, 53))
        : _swrValue > SwrWarningThreshold
            ? new SolidColorBrush(Color.FromRgb(213, 154, 66))
            : new SolidColorBrush(Color.FromRgb(233, 239, 237));

    public MainViewModel()
        : this(CatLogSettingsStore.CreateDefault(), HfPowerWarningSettingsStore.CreateDefault(),
            Log4OmSettingsStore.CreateDefault(), CloseAfterPowerOffSettingsStore.CreateDefault(),
            CallsignSerialSettingsStore.CreateDefault(), null, EncoderTuningSettingsStore.CreateDefault(),
            null, LocalApiSettingsStore.CreateDefault(), startLocalApiServer: true)
    {
    }

    internal static MainViewModel CreateIsolatedComProbe(string settingsDirectory, ICatSerialTransport? transport = null) =>
        new(new CatLogSettingsStore(Path.Combine(settingsDirectory, "cat-log.json")),
            new HfPowerWarningSettingsStore(Path.Combine(settingsDirectory, "hf-warning.json")),
            new Log4OmSettingsStore(Path.Combine(settingsDirectory, "log4om.json")),
            new CloseAfterPowerOffSettingsStore(Path.Combine(settingsDirectory, "close.json")),
            new CallsignSerialSettingsStore(Path.Combine(settingsDirectory, "callsign.json")),
            null, new EncoderTuningSettingsStore(Path.Combine(settingsDirectory, "encoder.json")),
            null, new LocalApiSettingsStore(Path.Combine(settingsDirectory, "api.json")), false,
            new SwrAlarmSettingsStore(Path.Combine(settingsDirectory, "swr.json")),
            new SdrSpectrumSettingsStore(Path.Combine(settingsDirectory, "sdr.json")),
            new ConnectionSettingsStore(Path.Combine(settingsDirectory, "connection.json")), false,
            new AlertSettingsStore(Path.Combine(settingsDirectory, "alerts.json")),
            new OmniRigSettingsStore(Path.Combine(settingsDirectory, "omnirig.json")), new RadioTuningState(), transport,
            new OmniRigClientProfilesStore(Path.Combine(settingsDirectory, "omnirig-client-profiles.json")),
            new ArbitrationSettingsStore(Path.Combine(settingsDirectory, "arbitration.json")));

    internal void ConnectIsolatedCatProbe()
    {
        _radioSession.Begin();
        try
        {
            _cat.Connect("isolated-simulator", 4800);
            IsConnected = true;
        }
        catch
        {
            _radioSession.Cancel();
            _radioSession.End();
            _cat.Disconnect("connection attempt failed");
            throw;
        }
    }

    internal void DisconnectIsolatedCatProbe()
    {
        _cat.AutoInformationReceived -= OnAutoInformationReceived;
        _radioSession.Cancel();
        _radioSession.End();
        IsConnected = false;
        _cat.Disconnect("user initiated");
    }

    internal void AttachIsolatedAutoInformationProbe()
    {
        _cat.AutoInformationReceived -= OnAutoInformationReceived;
        _cat.AutoInformationReceived += OnAutoInformationReceived;
    }

    internal async Task ConnectIsolatedThroughApplicationAsync()
    {
        SelectedComPort = new ComPortOption("isolated-simulator", "Isolated simulator", false);
        SelectedBaudRate = "4800";
        await ConnectAsync();
        if (!IsConnected) throw new InvalidOperationException("The simulated application connection failed: " + StatusMessage);
    }

    internal async Task DisconnectIsolatedThroughApplicationAsync()
    {
        await BeginDisconnectAsync(userInitiated: true);
        if (IsConnected || _cat.IsPortOpen || !string.IsNullOrEmpty(StatusMessage))
            throw new InvalidOperationException("The simulated application disconnection failed: " + StatusMessage);
    }

    internal OmniRigComServer CreateOmniRigServer() =>
        _radioSession.CreateOmniRigServer(_radioCommandArbiter,
            _omniRigSettings.Rig1Profile, _omniRigSettings.Rig2Profile);

    internal bool IsOmniRigHostRequested => _omniRigSettings.Enabled;

    internal void SetOmniRigHostActive(bool active)
    {
        _updatingOmniRigHostState = true;
        try { IsOmniRigServerEnabled = active; }
        finally { _updatingOmniRigHostState = false; }
        OmniRigStatus = active ? "Serwer aktywny" : "Serwer wyłączony";
        if (active) OmniRigSettingsError = string.Empty;
    }

    internal void SaveOmniRigSettings() => SaveOmniRigConfiguration();

    internal void ReportOmniRigHostError(string message) =>
        OmniRigSettingsError = $"Nie można uruchomić serwera OmniRig: {message}";

    internal Guid[] GetOmniRigSessions() => _radioSession.GetOmniRigSessions();
    internal Guid[] GetBlockingOmniRigSessions() => _radioSession.GetBlockingOmniRigSessions();
    internal int GetOmniRigReservationCountForProbe() => _radioSession.GetOmniRigReservations().Length;
    internal int OmniRigActiveApplicationCount => _radioSession.GetOmniRigActiveApplicationCount();

    private void OnOmniRigActiveClientsChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_isDisposed)
            OnPropertyChanged(nameof(OmniRigActiveApplicationCount));
    });

    internal void UpdateOmniRigClientProfilesForProbe(OmniRigClientProfiles profiles)
    {
        _radioSession.UpdateOmniRigClientProfiles(profiles);
        OmniRigClients.UpdateProfiles(profiles);
    }

    internal OmniRigActiveClientItem SaveOmniRigClientTuneProfileForProbe(int processId, bool canTune)
    {
        OmniRigClients.Start();
        var activeClient = OmniRigClients.ActiveClients.FirstOrDefault(item => item.ProcessId == processId)
            ?? throw new InvalidOperationException($"Active OmniRig client PID {processId} was not found.");
        OmniRigClients.SelectedActiveClient = activeClient;
        OmniRigClients.ClientCanTune = canTune;
        OmniRigClients.SaveClientProfileCommand.Execute(null);
        if (OmniRigClients.ClientProfilesError.Length != 0)
            throw new InvalidOperationException(OmniRigClients.ClientProfilesError);
        return OmniRigClients.ActiveClients.First(item => item.ProcessId == processId);
    }

    internal bool ReleaseOmniRigCatPtt() => _radioSession.ReleaseCatPtt();

    internal bool IsOmniRigCatPttActive => _radioSession.IsCatPttActive;

    internal bool HasConfirmedReceiveState => _radioTuningState.Snapshot.ConfirmedIsTransmitting == false;

    internal bool TrySetOmniRigSessionPriority(Guid id, int? priority) =>
        _radioSession.TrySetOmniRigSessionPriority(id, priority);

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore)
        : this(catLogSettingsStore, HfPowerWarningSettingsStore.CreateDefault())
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore)
        : this(catLogSettingsStore, hfPowerWarningSettingsStore, Log4OmSettingsStore.CreateDefault())
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore,
        Log4OmSettingsStore log4OmSettingsStore)
        : this(catLogSettingsStore, hfPowerWarningSettingsStore, log4OmSettingsStore, CloseAfterPowerOffSettingsStore.CreateDefault())
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore,
        Log4OmSettingsStore log4OmSettingsStore, CloseAfterPowerOffSettingsStore closeAfterPowerOffSettingsStore)
        : this(catLogSettingsStore, hfPowerWarningSettingsStore, log4OmSettingsStore, closeAfterPowerOffSettingsStore,
            CallsignSerialSettingsStore.CreateDefault())
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore,
        Log4OmSettingsStore log4OmSettingsStore, CloseAfterPowerOffSettingsStore closeAfterPowerOffSettingsStore,
        CallsignSerialSettingsStore callsignSerialSettingsStore)
        : this(catLogSettingsStore, hfPowerWarningSettingsStore, log4OmSettingsStore, closeAfterPowerOffSettingsStore,
            callsignSerialSettingsStore, null)
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore,
        Log4OmSettingsStore log4OmSettingsStore, CloseAfterPowerOffSettingsStore closeAfterPowerOffSettingsStore,
        CallsignSerialSettingsStore callsignSerialSettingsStore, Func<int, int, int>? setAndReadFrequency)
        : this(catLogSettingsStore, hfPowerWarningSettingsStore, log4OmSettingsStore, closeAfterPowerOffSettingsStore,
            callsignSerialSettingsStore, setAndReadFrequency, EncoderTuningSettingsStore.CreateDefault())
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore,
        Log4OmSettingsStore log4OmSettingsStore, CloseAfterPowerOffSettingsStore closeAfterPowerOffSettingsStore,
        CallsignSerialSettingsStore callsignSerialSettingsStore, Func<int, int, int>? setAndReadFrequency,
        EncoderTuningSettingsStore encoderTuningSettingsStore)
        : this(catLogSettingsStore, hfPowerWarningSettingsStore, log4OmSettingsStore, closeAfterPowerOffSettingsStore,
            callsignSerialSettingsStore, setAndReadFrequency, encoderTuningSettingsStore, null)
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore,
        Log4OmSettingsStore log4OmSettingsStore, CloseAfterPowerOffSettingsStore closeAfterPowerOffSettingsStore,
        CallsignSerialSettingsStore callsignSerialSettingsStore, Func<int, int, int>? setAndReadFrequency,
        EncoderTuningSettingsStore encoderTuningSettingsStore, Action<int, int>? setAudioGain)
        : this(catLogSettingsStore, hfPowerWarningSettingsStore, log4OmSettingsStore, closeAfterPowerOffSettingsStore,
            callsignSerialSettingsStore, setAndReadFrequency, encoderTuningSettingsStore, setAudioGain,
            LocalApiSettingsStore.CreateDefault(), startLocalApiServer: false)
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore,
        Log4OmSettingsStore log4OmSettingsStore, CloseAfterPowerOffSettingsStore closeAfterPowerOffSettingsStore,
        CallsignSerialSettingsStore callsignSerialSettingsStore, Func<int, int, int>? setAndReadFrequency,
        EncoderTuningSettingsStore encoderTuningSettingsStore, Action<int, int>? setAudioGain,
        LocalApiSettingsStore localApiSettingsStore, bool startLocalApiServer,
        SwrAlarmSettingsStore? swrAlarmSettingsStore = null)
        : this(catLogSettingsStore, hfPowerWarningSettingsStore, log4OmSettingsStore, closeAfterPowerOffSettingsStore,
            callsignSerialSettingsStore, setAndReadFrequency, encoderTuningSettingsStore, setAudioGain,
            localApiSettingsStore, startLocalApiServer, swrAlarmSettingsStore, null, null, true)
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore,
        Log4OmSettingsStore log4OmSettingsStore, CloseAfterPowerOffSettingsStore closeAfterPowerOffSettingsStore,
        CallsignSerialSettingsStore callsignSerialSettingsStore, Func<int, int, int>? setAndReadFrequency,
        EncoderTuningSettingsStore encoderTuningSettingsStore, Action<int, int>? setAudioGain,
        LocalApiSettingsStore localApiSettingsStore, bool startLocalApiServer,
        SwrAlarmSettingsStore? swrAlarmSettingsStore, SdrSpectrumSettingsStore? sdrSpectrumSettingsStore,
        ConnectionSettingsStore? connectionSettingsStore, bool startEncoderMonitor,
        AlertSettingsStore? alertSettingsStore = null)
        : this(catLogSettingsStore, hfPowerWarningSettingsStore, log4OmSettingsStore, closeAfterPowerOffSettingsStore,
            callsignSerialSettingsStore, setAndReadFrequency, encoderTuningSettingsStore, setAudioGain,
            localApiSettingsStore, startLocalApiServer, swrAlarmSettingsStore, sdrSpectrumSettingsStore,
            connectionSettingsStore, startEncoderMonitor, alertSettingsStore, null, new RadioTuningState())
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore,
        Log4OmSettingsStore log4OmSettingsStore, CloseAfterPowerOffSettingsStore closeAfterPowerOffSettingsStore,
        CallsignSerialSettingsStore callsignSerialSettingsStore, Func<int, int, int>? setAndReadFrequency,
        EncoderTuningSettingsStore encoderTuningSettingsStore, Action<int, int>? setAudioGain,
        LocalApiSettingsStore localApiSettingsStore, bool startLocalApiServer,
        SwrAlarmSettingsStore? swrAlarmSettingsStore, SdrSpectrumSettingsStore? sdrSpectrumSettingsStore,
        ConnectionSettingsStore? connectionSettingsStore, bool startEncoderMonitor,
        AlertSettingsStore? alertSettingsStore, OmniRigSettingsStore? omniRigSettingsStore, RadioTuningState radioTuningState,
        ArbitrationSettingsStore? arbitrationSettingsStore = null)
        : this(catLogSettingsStore, hfPowerWarningSettingsStore, log4OmSettingsStore, closeAfterPowerOffSettingsStore,
            callsignSerialSettingsStore, setAndReadFrequency, encoderTuningSettingsStore, setAudioGain,
            localApiSettingsStore, startLocalApiServer, swrAlarmSettingsStore, sdrSpectrumSettingsStore,
            connectionSettingsStore, startEncoderMonitor, alertSettingsStore, omniRigSettingsStore, radioTuningState,
            null, null, arbitrationSettingsStore)
    {
    }

    internal MainViewModel(CatLogSettingsStore catLogSettingsStore, HfPowerWarningSettingsStore hfPowerWarningSettingsStore,
        Log4OmSettingsStore log4OmSettingsStore, CloseAfterPowerOffSettingsStore closeAfterPowerOffSettingsStore,
        CallsignSerialSettingsStore callsignSerialSettingsStore, Func<int, int, int>? setAndReadFrequency,
        EncoderTuningSettingsStore encoderTuningSettingsStore, Action<int, int>? setAudioGain,
        LocalApiSettingsStore localApiSettingsStore, bool startLocalApiServer,
        SwrAlarmSettingsStore? swrAlarmSettingsStore, SdrSpectrumSettingsStore? sdrSpectrumSettingsStore,
        ConnectionSettingsStore? connectionSettingsStore, bool startEncoderMonitor,
        AlertSettingsStore? alertSettingsStore, OmniRigSettingsStore? omniRigSettingsStore, RadioTuningState radioTuningState,
        ICatSerialTransport? isolatedTransport, OmniRigClientProfilesStore? clientProfilesStore = null,
        ArbitrationSettingsStore? arbitrationSettingsStore = null)
    {
        _cat = isolatedTransport is null ? new CatSerialConnection() :
            new CatSerialConnection(new CatDiagnosticsService(), (_, _) => isolatedTransport);
        _cat.Resynchronized += OnCatResynchronized;
        _radioTuningState = radioTuningState ?? throw new ArgumentNullException(nameof(radioTuningState));
        AlertSettings = new AlertSettingsViewModel(alertSettingsStore ?? AlertSettingsStore.CreateDefault());
        AlertSettings.PresentationChanged += OnAlertPresentationChanged;
        _sdrSpectrumSettingsStore = sdrSpectrumSettingsStore ?? SdrSpectrumSettingsStore.CreateDefault();
        _connectionSettingsStore = connectionSettingsStore ?? ConnectionSettingsStore.CreateDefault();
        _requestTransmitMeterReading = _cat.RequestTransmitMeterReading;
        _setAndReadFrequency = setAndReadFrequency ?? _cat.SetAndReadFrequency;
        _setAndReadFrequencyAndMode = _cat.SetAndReadFrequencyAndMode;
        _setBandSelectionMode = _cat.SetModeNoReadback;
        _setEncoderFrequency = _cat.SetFrequencyNoReadback;
        _readApiSplit = _cat.ReadSplitState;
        _setApiSplit = _cat.SetSplitState;
        _toggleApiTransmitVfo = _cat.ToggleTransmitVfo;
        _setAudioGain = setAudioGain ?? _cat.SetAudioGain;
        _swapMainSub = _cat.SwapMainSub;
        _setProcessorLevel = _cat.SetProcessorLevel;
        _setManualNotchFrequency = _cat.SetManualNotchFrequency;
        _setManualNotchEnabled = _cat.SetManualNotchEnabled;
        _setReceiverFilterWidth = _cat.SetReceiverFilterWidth;
        _setIfShift = _cat.SetIfShift;
        _readReceiverFilterValue = _cat.ReadReceiverFilterValue;
        _setContourFrequency = _cat.SetContourFrequency;
        _setContourEnabled = _cat.SetContourEnabled;
        _readDigitalNotchEnabled = _cat.ReadDigitalNotchEnabled;
        _readAgcMode = _cat.ReadAgcMode;
        _setDigitalNotchEnabled = _cat.SetDigitalNotchEnabled;
        _setAgcMode = _cat.SetAgcMode;
        _setClarifier = _cat.SetClarifier;
        _setAmcLevel = _cat.SetAmcLevel;
        _setMicrophoneEqualizerEnabled = _cat.SetMicrophoneEqualizerEnabled;
        _catLogSettingsStore = catLogSettingsStore;
        _hfPowerWarningSettingsStore = hfPowerWarningSettingsStore;
        _log4OmSettingsStore = log4OmSettingsStore;
        _closeAfterPowerOffSettingsStore = closeAfterPowerOffSettingsStore;
        _callsignSerialSettingsStore = callsignSerialSettingsStore;
        _encoderTuningSettingsStore = encoderTuningSettingsStore;
        _swrAlarmSettingsStore = swrAlarmSettingsStore ?? SwrAlarmSettingsStore.CreateDefault();
        _localApiSettingsStore = localApiSettingsStore;
        Presets = new RadioPresetStore(localApiSettingsStore.PresetsPath);
        _omniRigSettingsStore = omniRigSettingsStore ?? OmniRigSettingsStore.CreateDefault();
        _arbitrationSettingsStore = arbitrationSettingsStore ?? ArbitrationSettingsStore.CreateDefault();
        clientProfilesStore ??= OmniRigClientProfilesStore.CreateDefault();
        OmniRigClientProfiles clientProfiles;
        var clientProfilesError = "";
        try { clientProfiles = clientProfilesStore.Load(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or JsonException or InvalidDataException)
        {
            Trace.TraceError($"Unable to read OmniRig client profiles: {exception}");
            clientProfiles = OmniRigClientProfiles.Default;
            clientProfilesError = exception.Message;
        }
        _radioSession = new RadioSession(_radioTuningState, _cat, _catOperation, HandleCatTimeout,
            _radioCommandArbiter, () => IsOmniRigServerEnabled, () => ArbitrationCatPttWatchdogSeconds, clientProfiles);
        _radioSession.OmniRigActiveClientsChanged += OnOmniRigActiveClientsChanged;
        OmniRigClients = new OmniRigClientManagementViewModel(_radioSession, clientProfilesStore,
            clientProfiles, clientProfilesError);
        OmniRigClients.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(OmniRigClientManagementViewModel.HasBlockingClients))
                OnPropertyChanged(nameof(CanToggleOmniRigServer));
        };
        _catOperationScheduler = _radioSession.Scheduler;
        _radioCommandService = _radioSession.Commands;
        _swrAlarmClearTimer.Tick += OnSwrAlarmClearTimerTick;
        _statusPanelSMeterTimer.Tick += OnStatusPanelSMeterTimerTick;
        _waterfallBrightnessSaveTimer.Tick += OnWaterfallBrightnessSaveTimerTick;
        _radioApiController = new MainViewModelRadioApiController(this);
        _selectedLanguageIndex = LanguageService.LoadPreferredLanguageIndex();
        LanguageService.SetLanguage(_selectedLanguageIndex, savePreference: false);
        try
        {
            _encoderTuningSettings = _encoderTuningSettingsStore.Load();
            _isAlwaysOnTop = _encoderTuningSettings.IsAlwaysOnTop;
            _encoderResolutionDivider = _encoderTuningSettings.ResolutionDivider;
            _tuningEncoderDivider = _encoderTuningSettings.TuningResolutionDivider;
            _encoderCatSendIntervalMilliseconds = _encoderTuningSettings.CatTuningIntervalMilliseconds;
            _encoderShiftStepHz = _encoderTuningSettings.ShiftHz.ToString(CultureInfo.InvariantCulture);
            _encoderNormalStepHz = _encoderTuningSettings.NormalHz.ToString(CultureInfo.InvariantCulture);
            _encoderAltStepHz = _encoderTuningSettings.AltHz.ToString(CultureInfo.InvariantCulture);
            _encoderControlStepHz = _encoderTuningSettings.ControlHz.ToString(CultureInfo.InvariantCulture);
            _disableEncoderTuningForDataU = _encoderTuningSettings.DisableEncoderTuningForDataU;
            _encoderOsdEnabled = _encoderTuningSettings.EncoderOsdEnabled;
            _gamingColorScheme = _encoderTuningSettings.GamingColorScheme;
            _gamingIdleOpacity = _encoderTuningSettings.GamingIdleOpacity;
            _gamingActiveOpacity = _encoderTuningSettings.GamingActiveOpacity;
            _gamingGlowIntensity = _encoderTuningSettings.GamingGlowIntensity;
            _gamingOsdMode = _encoderTuningSettings.GamingOsdMode is 1 or 2 ? _encoderTuningSettings.GamingOsdMode : 0;
            _hamBandPanoramaEnabled = _encoderTuningSettings.HamBandPanoramaEnabled;
            _bandSelectionOsdVisible = _encoderTuningSettings.BandSelectionOsdVisible;
            if (_encoderTuningSettings.BandLastFrequencies is { } savedBandFrequencies)
                foreach (var item in savedBandFrequencies)
                    if (SdrConnectBandPlan.Find(item.Value) is { } band && band.Name == item.Key)
                        _bandLastFrequencies[item.Key] = item.Value;
            _tuningSpectrumEnabled = _encoderTuningSettings.TuningSpectrumEnabled;
            _escapeHidesOsd = _encoderTuningSettings.EscapeHidesOsd;
            _ssbDetectionListEnabled = _encoderTuningSettings.SsbDetectionListEnabled;
            _ssbDetectionOsdSortOrderIndex = (int)_encoderTuningSettings.SsbDetectionOsdSortOrder;
            _ssbDetectionOsdLimitEnabled = _encoderTuningSettings.SsbDetectionOsdLimitEnabled;
            _ssbDetectionOsdMaximumItems = _encoderTuningSettings.SsbDetectionOsdMaximumItems;
            _ssbDetectionOsdBandPlanFilterIndex = (int)_encoderTuningSettings.SsbDetectionOsdBandPlanFilter;
            _ssbDetectionOsdHamBandsOnly = _encoderTuningSettings.SsbDetectionOsdHamBandsOnly;
            _ssbDetectionConfidenceFilterEnabled = _encoderTuningSettings.SsbDetectionConfidenceFilterEnabled;
            _ssbDetectionMinimumConfidencePercent = _encoderTuningSettings.SsbDetectionMinimumConfidencePercent;
            _ssbAcquisitionShowOsd = _encoderTuningSettings.SsbAcquisitionShowOsd;
            _ssbAcquisitionOutputFolder = _encoderTuningSettings.SsbAcquisitionOutputFolder;
            _ssbAcquisitionStartAutomatically = _encoderTuningSettings.SsbAcquisitionStartAutomatically;
            _ssbAcquisitionMaximumSessionMinutes = _encoderTuningSettings.SsbAcquisitionMaximumSessionMinutes;
            _ssbAcquisitionMaximumSessionGigabytes = _encoderTuningSettings.SsbAcquisitionMaximumSessionGigabytes;
            _ssbAcquisitionBeforeEventSeconds = _encoderTuningSettings.SsbAcquisitionBeforeEventSeconds;
            _ssbAcquisitionAfterEventSeconds = _encoderTuningSettings.SsbAcquisitionAfterEventSeconds;
            _ssbAcquisitionCompressData = _encoderTuningSettings.SsbAcquisitionCompressData;
            _ssbAcquisitionNewBasicDetections = _encoderTuningSettings.SsbAcquisitionNewBasicDetections;
            _ssbAcquisitionContextualDetections = _encoderTuningSettings.SsbAcquisitionContextualDetections;
            _ssbAcquisitionTemporalDetections = _encoderTuningSettings.SsbAcquisitionTemporalDetections;
            _ssbAcquisitionClassifierDisagreements = _encoderTuningSettings.SsbAcquisitionClassifierDisagreements;
            _ssbAcquisitionNearAcceptanceThreshold = _encoderTuningSettings.SsbAcquisitionNearAcceptanceThreshold;
            _ssbAcquisitionNmsConflicts = _encoderTuningSettings.SsbAcquisitionNmsConflicts;
            _ssbAcquisitionStabilizationBlocks = _encoderTuningSettings.SsbAcquisitionStabilizationBlocks;
            _ssbAcquisitionRelocations = _encoderTuningSettings.SsbAcquisitionRelocations;
            _ssbAcquisitionCandidateClusters = _encoderTuningSettings.SsbAcquisitionCandidateClusters;
            _ssbAcquisitionRandomSpectrumSamples = _encoderTuningSettings.SsbAcquisitionRandomSpectrumSamples;
            _tuningOsdShortcutModifiers = _encoderTuningSettings.TuningOsdShortcutModifiers;
            _audioInputDeviceId = _encoderTuningSettings.AudioInputDeviceId;
            _audioChannel = _encoderTuningSettings.AudioChannel;
            _spectrumGainMode = _encoderTuningSettings.SpectrumGainMode;
            _manualSpectrumGainDb = _encoderTuningSettings.ManualSpectrumGainDb;
            _autoSpectrumMaxGainDb = _encoderTuningSettings.AutoSpectrumMaxGainDb;
            _sdrSpectrumSettings = _sdrSpectrumSettingsStore.Load();
            foreach (var (savedBand, brightnessDb) in _sdrSpectrumSettings.WaterfallBrightnessByBand)
                if (SdrConnectBandPlan.Find(savedBand) is { } knownBand
                    && double.IsFinite(brightnessDb) && brightnessDb is >= -40 and <= 40)
                    _waterfallBrightnessByBand[knownBand.Name] = brightnessDb;
            _sdrSpectrumEnabled = _sdrSpectrumSettings.Enabled;
            _sdrListenAddress = _sdrSpectrumSettings.ListenAddress;
            _sdrUdpPort = _sdrSpectrumSettings.Port;
            _sdrDataTimeoutMilliseconds = _sdrSpectrumSettings.DataTimeoutMilliseconds;
            _sdrViewWidthHz = _sdrSpectrumSettings.ViewWidthHz;
            _sdrAbsoluteFrequencyScale = _sdrSpectrumSettings.AbsoluteFrequencyScale;
            _sdrSuspendOnCatDisconnect = _sdrSpectrumSettings.SuspendOnCatDisconnect;
            _sdrSuspensionDelaySeconds = _sdrSpectrumSettings.SuspensionDelaySeconds;
            _sdrReleaseConnectOnSuspend = _sdrSpectrumSettings.ReleaseSdrConnectOnSuspend;
            _sdrKeepRx2OnSuspend = _sdrSpectrumSettings.KeepRx2OnSuspend;
            _sdrConnectEnabled = _sdrSpectrumSettings.ActiveSource == SdrDataSource.SdrConnect;
            _sdrConnectExecutablePath = _sdrSpectrumSettings.SdrConnect.ExecutablePath;
            _sdrConnectHost = _sdrSpectrumSettings.SdrConnect.Host;
            _sdrConnectPort = _sdrSpectrumSettings.SdrConnect.Port;
            _sdrConnectAutoStart = _sdrSpectrumSettings.SdrConnect.AutoStart;
            _sdrConnectStopOnExit = _sdrSpectrumSettings.SdrConnect.StopOnExit;
            _sdrConnectAutoReconnect = _sdrSpectrumSettings.SdrConnect.AutoReconnect;
            _sdrConnectFftSize = _sdrSpectrumSettings.SdrConnect.FftSize;
            _sdrConnectFftFramesPerSecond = _sdrSpectrumSettings.SdrConnect.FftFramesPerSecond;
            SavedSdrConnectAudioMuted = _sdrSpectrumSettings.SdrConnect.AudioMuted;
            SavedSdrConnectAudioVolumePercent = _sdrSpectrumSettings.SdrConnect.AudioVolumePercent;
            _sdrConnectRx2AudioDeviceId = _sdrSpectrumSettings.SdrConnect.Rx2AudioDeviceId;
            _sdrConnectRx2VolumePercent = _sdrSpectrumSettings.SdrConnect.Rx2VolumePercent;
            _sdrConnectHfAntenna = string.IsNullOrEmpty(_sdrSpectrumSettings.SdrConnect.HfAntenna)
                ? NoSdrConnectAntennaPreset : _sdrSpectrumSettings.SdrConnect.HfAntenna;
            _sdrConnectSixMeterAntenna = string.IsNullOrEmpty(_sdrSpectrumSettings.SdrConnect.SixMeterAntenna)
                ? NoSdrConnectAntennaPreset : _sdrSpectrumSettings.SdrConnect.SixMeterAntenna;
            _sdrConnectVhfUhfAntenna = string.IsNullOrEmpty(_sdrSpectrumSettings.SdrConnect.VhfUhfAntenna)
                ? NoSdrConnectAntennaPreset : _sdrSpectrumSettings.SdrConnect.VhfUhfAntenna;
            UpdateSdrConnectAntennas([]);
            RefreshSdrConnectRx2AudioOutputs();
            _sdrConnectAutoCalibration = _sdrSpectrumSettings.SdrConnectWaterfall.Automatic;
            _sdrConnectDynamicRangeDb = _sdrSpectrumSettings.SdrConnectWaterfall.DynamicRangeDb;
            _sdrConnectGamma = _sdrSpectrumSettings.SdrConnectWaterfall.Gamma;
            _sdrConnectPanoramaWaterfallSpeed = _sdrSpectrumSettings.SdrConnectWaterfall.PanoramaLinesPerSecond;
            _sdrConnectTuningWaterfallSpeed = _sdrSpectrumSettings.SdrConnectWaterfall.TuningLinesPerSecond;
            _sdrConnectFrequencySmoothingPercent = _sdrSpectrumSettings.SdrConnectWaterfall.FrequencySmoothingPercent;
            _sdrConnectTemporalSmoothingPercent = _sdrSpectrumSettings.SdrConnectWaterfall.TemporalSmoothingPercent;
            _sdrSsbDetectionEnabled = _sdrSpectrumSettings.SsbDetectionEnabled;
            _sdrSsbDetectionShadowsEnabled = _sdrSpectrumSettings.SsbDetectionShadowsEnabled;
            _sdrSsbAdjacentEmissionDetectionEnabled = _sdrSpectrumSettings.SsbAdjacentEmissionDetectionEnabled;
            _sdrSsbContinuousNarrowbandRejection = _sdrSpectrumSettings.SsbContinuousNarrowbandRejection;
            _sdrSsbNarrowbandMinimumProminenceDb = _sdrSpectrumSettings.SsbContinuousNarrowbandMinimumProminenceDb;
            _sdrSsbNarrowbandMinimumPresencePercent = _sdrSpectrumSettings.SsbContinuousNarrowbandMinimumPresencePercent;
            _sdrSsbNarrowbandReleaseSeconds = _sdrSpectrumSettings.SsbContinuousNarrowbandReleaseSeconds;
            _sdrSsbStationaryEmissionRejection = _sdrSpectrumSettings.SsbStationaryEmissionRejection;
            _sdrSsbStationaryEmissionAlgorithmIndex = (int)_sdrSpectrumSettings.SsbStationaryEmissionAlgorithm;
            _sdrSsbStationaryEmissionMaximumSpreadDb = _sdrSpectrumSettings.SsbStationaryEmissionMaximumSpreadDb;
            _sdrSsbStationaryEmissionMinimumDurationSeconds = _sdrSpectrumSettings.SsbStationaryEmissionMinimumDurationSeconds;
            _sdrSsbLimitToIaruRegion1SsbRanges = _sdrSpectrumSettings.SsbLimitToIaruRegion1SsbRanges;
            _sdrSsbExperimentalSensitivityEnabled = _sdrSpectrumSettings.SsbExperimentalSensitivityEnabled;
            _sdrSsbLevelExponent = _sdrSpectrumSettings.SsbLevelExponent;
            _sdrSsbMinimumMatchScore = _sdrSpectrumSettings.SsbMinimumMatchScore;
            _ssbHarmonic = _sdrSpectrumSettings.SsbHarmonic;
            _ssbHceAudioEnabled = _sdrSpectrumSettings.SsbHceAudioEnabled;
            _ssbHceAgreementHz = NormalizeAgreement(_sdrSpectrumSettings.SsbHceAgreementHz);
            _sdrSsbTemporalModeIndex = (int)_sdrSpectrumSettings.SsbTemporal.Mode;
            _sdrSsbTemporalCombinationIndex = (int)_sdrSpectrumSettings.SsbTemporal.Combination;
            _sdrSsbTemporalMatchToleranceHz = _sdrSpectrumSettings.SsbTemporal.MatchToleranceHz;
            _sdrSsbTemporalCombinedCarrierIndex = (int)_sdrSpectrumSettings.SsbTemporal.CombinedCarrier;
            _sdrSsbTemporalHistorySeconds = _sdrSpectrumSettings.SsbTemporal.HistorySeconds;
            _sdrSsbTemporalWindowMilliseconds = _sdrSpectrumSettings.SsbTemporal.WindowMilliseconds;
            _sdrSsbTemporalOverlapPercent = _sdrSpectrumSettings.SsbTemporal.OverlapPercent;
            _sdrSsbTemporalSampleRateHz = _sdrSpectrumSettings.SsbTemporal.SampleRateHz;
            _sdrSsbTemporalAggregationIndex = (int)_sdrSpectrumSettings.SsbTemporal.Aggregation;
            _sdrSsbTemporalResolutionIndex = (int)_sdrSpectrumSettings.SsbTemporal.Resolution;
            _sdrSsbTemporalFrequencyToleranceHz = _sdrSpectrumSettings.SsbTemporal.FrequencyToleranceHz;
            _sdrSsbTemporalMinimumConfirmations = _sdrSpectrumSettings.SsbTemporal.MinimumIndependentConfirmations;
            _sdrSsbTemporalMinimumConfidence = _sdrSpectrumSettings.SsbTemporal.MinimumConfidence;
            _sdrSsbDetectionSensitivity = _sdrSpectrumSettings.SsbDetectionSensitivity;
            _sdrSsbAggregationIndex = (int)_sdrSpectrumSettings.SsbAggregation;
            _sdrSsbHistorySeconds = _sdrSpectrumSettings.SsbHistorySeconds;
            _sdrSsbHoldSeconds = _sdrSpectrumSettings.SsbHoldSeconds;
            _sdrSsbDiagnosticsEnabled = _sdrSpectrumSettings.SsbDiagnosticsEnabled;
            SdrSsbLayers.Load(_sdrSpectrumSettings.SsbDiagnosticLayers);
            SdrSsbLayers.Changed += () =>
            {
                SaveSdrSpectrumSettings();
                OnPropertyChanged(nameof(SdrSsbLayers));
            };
            _sdrSsbMinimumBandwidthHz = _sdrSpectrumSettings.SsbMinimumBandwidthHz;
            _sdrSsbMaximumBandwidthHz = _sdrSpectrumSettings.SsbMaximumBandwidthHz;
            _sdrSsbSmoothingHz = _sdrSpectrumSettings.SsbSmoothingHz;
            _sdrSsbMinimumEdgeProminenceDb = _sdrSpectrumSettings.SsbMinimumEdgeProminenceDb;
            _sdrSsbRequiredAsymmetryDb = _sdrSpectrumSettings.SsbRequiredAsymmetryDb;
            _sdrSsbLeakageTolerancePercent = _sdrSpectrumSettings.SsbLeakageTolerancePercent;
            _sdrSsbSensitivityPresetIndex = RecognizeSsbSensitivityPreset();
            _sdrSsbTemporalPresetIndex = RecognizeSsbTemporalPreset();
            _sdrSsbCarrierOffsetHz = _sdrSpectrumSettings.SsbCarrierOffsetHz;
            _sdrSsbFrequencyRasterHz = _sdrSpectrumSettings.SsbFrequencyRasterHz;
            _sdrSsbFrequencyRasterIndex = Array.IndexOf(new[] { 50, 100, 200, 500, 1000 }, _sdrSsbFrequencyRasterHz);
            _sdrSsbSuppressionEnabled = _sdrSpectrumSettings.SsbSuppressionEnabled;
            _sdrSsbDirectionalTrackingModeIndex = (int)(_sdrSpectrumSettings.SsbDirectionalTrackingMode
                ?? (_sdrSpectrumSettings.SsbDirectionalTrackingEnabled
                    ? SsbDirectionalTrackingMode.EdgeShape : SsbDirectionalTrackingMode.Disabled));
            _sdrSsbDirectionalTrackingStrength = _sdrSpectrumSettings.SsbDirectionalTrackingStrength;
            _sdrSsbDirectionalTrackingEnergyAdaptation = _sdrSpectrumSettings.SsbDirectionalTrackingEnergyAdaptation;
            _sdrSsbDirectionalTrackingEnergyThresholdDb = _sdrSpectrumSettings.SsbDirectionalTrackingEnergyThresholdDb;
            _sdrSsbMinimumSeparationHz = _sdrSpectrumSettings.SsbMinimumSeparationHz;
            _sdrSsbDiagnosticViewIndex = (int)_sdrSpectrumSettings.SsbDiagnosticView;
            _tuningOsdDurationSeconds = _encoderTuningSettings.TuningOsdDurationSeconds;
            _ssbDetectionStartupDelaySeconds = _encoderTuningSettings.SsbDetectionStartupDelaySeconds;
            _rfPassbandHighlightIntensity = _encoderTuningSettings.RfPassbandHighlightIntensity;
            _bandPanoramaWaterfallSpeed = _encoderTuningSettings.BandPanoramaWaterfallSpeed;
            _tuningOverlayWaterfallSpeed = _encoderTuningSettings.TuningOverlayWaterfallSpeed;
            _rfPassbandBoundaryLinesEnabled = _encoderTuningSettings.RfPassbandBoundaryLinesEnabled;
            _rfPassbandColorScheme = _encoderTuningSettings.RfPassbandColorScheme;
            _transmitOsdEnabled = _encoderTuningSettings.TransmitOsdEnabled;
            _transmitOsdPostTxMilliseconds = _encoderTuningSettings.TransmitOsdPostTxMilliseconds;
            _transmitPeakHoldMilliseconds = _encoderTuningSettings.TransmitPeakHoldMilliseconds;
            _transmitTimerEnabled = _encoderTuningSettings.TransmitTimerEnabled;
            _transmitHiSwrBorderEnabled = _encoderTuningSettings.TransmitHiSwrBorderEnabled;
            _encoderOverrideTimeoutSeconds = _encoderTuningSettings.EncoderOverrideTimeoutSeconds;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or JsonException)
        {
            Trace.TraceError($"Unable to read encoder tuning settings: {exception}");
            EncoderTuningSettingsError = $"Nie można odczytać ustawień strojenia enkodera: {exception.Message}";
        }
        var defaultEncoderTuningSettings = new EncoderTuningSettings();
        EncoderModifierAssignments = new[]
        {
            new EncoderModifierAssignmentViewModel("Strojenie szybkie", "Fast tuning", _encoderTuningSettings.FastModifiers,
                defaultEncoderTuningSettings.FastModifiers,
                value => AssignEncoderModifiers(EncoderAction.Fast, value),
                () => SaveEncoderModifiers(EncoderAction.Fast, EncoderModifiers.None)),
            new EncoderModifierAssignmentViewModel("Strojenie wolne", "Slow tuning", _encoderTuningSettings.SlowModifiers,
                defaultEncoderTuningSettings.SlowModifiers,
                value => AssignEncoderModifiers(EncoderAction.Slow, value),
                () => SaveEncoderModifiers(EncoderAction.Slow, EncoderModifiers.None)),
            new EncoderModifierAssignmentViewModel("Strojenie precyzyjne", "Fine tuning", _encoderTuningSettings.FineModifiers,
                defaultEncoderTuningSettings.FineModifiers,
                value => AssignEncoderModifiers(EncoderAction.Fine, value),
                () => SaveEncoderModifiers(EncoderAction.Fine, EncoderModifiers.None)),
            new EncoderModifierAssignmentViewModel("Głośność MAIN", "MAIN volume", _encoderTuningSettings.MainVolumeModifiers,
                defaultEncoderTuningSettings.MainVolumeModifiers,
                value => AssignEncoderModifiers(EncoderAction.MainVolume, value),
                () => SaveEncoderModifiers(EncoderAction.MainVolume, EncoderModifiers.None)),
            new EncoderModifierAssignmentViewModel("Głośność SUB", "SUB volume", _encoderTuningSettings.SubVolumeModifiers,
                defaultEncoderTuningSettings.SubVolumeModifiers,
                value => AssignEncoderModifiers(EncoderAction.SubVolume, value),
                () => SaveEncoderModifiers(EncoderAction.SubVolume, EncoderModifiers.None)),
            new EncoderModifierAssignmentViewModel("SSB SEEK / Strojenie po transmisjach", "SSB SEEK / Tune to SSB transmissions",
                _encoderTuningSettings.SsbSeekModifiers, defaultEncoderTuningSettings.SsbSeekModifiers,
                value => AssignEncoderModifiers(EncoderAction.SsbSeek, value),
                () => SaveEncoderModifiers(EncoderAction.SsbSeek, EncoderModifiers.None)),
            new EncoderModifierAssignmentViewModel("Zmiana pasma", "Band selection",
                _encoderTuningSettings.BandSelectModifiers, defaultEncoderTuningSettings.BandSelectModifiers,
                value => AssignEncoderModifiers(EncoderAction.BandSelect, value),
                () => SaveEncoderModifiers(EncoderAction.BandSelect, EncoderModifiers.None))
        };
        if (HasEncoderModifierConflict(_tuningOsdShortcutModifiers))
        {
            Trace.TraceError("The tuning OSD shortcut conflicts with an encoder modifier assignment and was disabled.");
            _tuningOsdShortcutModifiers = EncoderModifiers.None;
            _encoderTuningSettings = _encoderTuningSettings with
            {
                TuningOsdShortcutModifiers = EncoderModifiers.None
            };
            EncoderModifiersError = "Skrót OSD kolidował z przypisaniem enkodera i został wyłączony.";
        }
        if (HasEncoderModifierConflict(_encoderTuningSettings.PinOsdShortcut))
        {
            Trace.TraceError("The pin OSD shortcut conflicts with an encoder modifier assignment and was disabled.");
            _encoderTuningSettings = _encoderTuningSettings with { PinOsdShortcut = EncoderModifiers.None };
            EncoderModifiersError = "Skrót przypinania kolidował z przypisaniem enkodera i został wyłączony.";
        }
        if (_encoderTuningSettings.CancelFramesShortcut != EncoderModifiers.None
            && (_encoderTuningSettings.CancelFramesShortcut == _tuningOsdShortcutModifiers
                || _encoderTuningSettings.CancelFramesShortcut == _encoderTuningSettings.PinOsdShortcut
                || HasEncoderModifierConflict(_encoderTuningSettings.CancelFramesShortcut)))
        {
            Trace.TraceError("The cancel-frames shortcut conflicts with another assignment and was disabled.");
            _encoderTuningSettings = _encoderTuningSettings with { CancelFramesShortcut = EncoderModifiers.None };
            EncoderModifiersError = "Skrót anulowania ramek kolidował z innym przypisaniem i został wyłączony.";
        }
        if (_encoderTuningSettings.RemovePinnedFrequencyShortcut != EncoderModifiers.None
            && (_encoderTuningSettings.RemovePinnedFrequencyShortcut == _tuningOsdShortcutModifiers
                || _encoderTuningSettings.RemovePinnedFrequencyShortcut == _encoderTuningSettings.PinOsdShortcut
                || _encoderTuningSettings.RemovePinnedFrequencyShortcut == _encoderTuningSettings.CancelFramesShortcut
                || _encoderTuningSettings.RemovePinnedFrequencyShortcut == _encoderTuningSettings.SendCallsignShortcut
                || HasEncoderModifierConflict(_encoderTuningSettings.RemovePinnedFrequencyShortcut)))
        {
            Trace.TraceError("The remove-pinned-frequency shortcut conflicts with another assignment and was disabled.");
            _encoderTuningSettings = _encoderTuningSettings with { RemovePinnedFrequencyShortcut = EncoderModifiers.None };
            EncoderModifiersError = "Skrót usuwania przypiętej częstotliwości kolidował z innym przypisaniem i został wyłączony.";
        }
        if (HasEncoderModifierConflict(_encoderTuningSettings.SendCallsignShortcut))
        {
            Trace.TraceError("The callsign shortcut conflicts with an encoder modifier assignment and was disabled.");
            _encoderTuningSettings = _encoderTuningSettings with { SendCallsignShortcut = EncoderModifiers.None };
            EncoderModifiersError = "Skrót wysyłania znaku kolidował z przypisaniem enkodera i został wyłączony.";
        }
        TuningOsdShortcutAssignment = new EncoderModifierAssignmentViewModel(
            "Skrót wyświetlania ramki strojenia",
            "Show tuning frame shortcut",
            _tuningOsdShortcutModifiers,
            defaultEncoderTuningSettings.TuningOsdShortcutModifiers,
            AssignTuningOsdShortcut,
            () => AssignTuningOsdShortcut(EncoderModifiers.None), isShortcut: true);
        PinOsdShortcutAssignment = new EncoderModifierAssignmentViewModel(
            "Skrót przypinania częstotliwości", "Pin frequency shortcut",
            _encoderTuningSettings.PinOsdShortcut, defaultEncoderTuningSettings.PinOsdShortcut,
            AssignPinOsdShortcut, () => AssignPinOsdShortcut(EncoderModifiers.None), isShortcut: true);
        CancelFramesShortcutAssignment = new EncoderModifierAssignmentViewModel(
            "Dodatkowy skrót anulowania ramek", "Additional frame-cancel shortcut",
            _encoderTuningSettings.CancelFramesShortcut, defaultEncoderTuningSettings.CancelFramesShortcut,
            AssignCancelFramesShortcut, () => AssignCancelFramesShortcut(EncoderModifiers.None), isShortcut: true);
        SendCallsignShortcutAssignment = new EncoderModifierAssignmentViewModel(
            "Wyślij wybrany znak do Log4OM 2", "Send selected callsign to Log4OM 2",
            _encoderTuningSettings.SendCallsignShortcut, defaultEncoderTuningSettings.SendCallsignShortcut,
            AssignSendCallsignShortcut, () => AssignSendCallsignShortcut(EncoderModifiers.None), isShortcut: true);
        RemovePinnedFrequencyShortcutAssignment = new EncoderModifierAssignmentViewModel(
            "Usuń przypiętą częstotliwość", "Remove pinned frequency",
            _encoderTuningSettings.RemovePinnedFrequencyShortcut, defaultEncoderTuningSettings.RemovePinnedFrequencyShortcut,
            AssignRemovePinnedFrequencyShortcut, () => AssignRemovePinnedFrequencyShortcut(EncoderModifiers.None), isShortcut: true);
        HudPinShortcutAssignment = new EncoderModifierAssignmentViewModel(
            "Przypnij/odepnij OSD", "Pin/unpin OSD",
            _encoderTuningSettings.HudPinShortcut, defaultEncoderTuningSettings.HudPinShortcut,
            AssignHudPinShortcut, () => AssignHudPinShortcut(EncoderModifiers.None), isShortcut: true);
        try
        {
            _closeAfterPowerOff = _closeAfterPowerOffSettingsStore.Load();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to read the close-after-power-off setting: {exception}");
            CloseAfterPowerOffSettingsError = $"Nie można odczytać ustawienia zamykania po wyłączeniu FTX-1: {exception.Message}";
        }
        try
        {
            _hfPowerWarningLimit = _hfPowerWarningSettingsStore.Load();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to read the HF power warning limit: {exception}");
            HfPowerWarningSettingsError = $"Nie można odczytać limitu ostrzegawczego mocy KF: {exception.Message}";
        }
        try
        {
            _swrAlarmTimeoutSeconds = _swrAlarmSettingsStore.Load();
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
            or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to read the SWR alarm settings: {exception}");
            SwrAlarmSettingsError = $"Nie można odczytać ustawień alarmu SWR: {exception.Message}";
        }
        try
        {
            var settings = _log4OmSettingsStore.Load();
            _savedLog4OmSettings = settings;
            if (settings is not null)
            {
                _log4OmHost = settings.Host;
                _log4OmPort = settings.Port == 0 ? string.Empty : settings.Port.ToString(CultureInfo.InvariantCulture);
                _log4OmReceivePort = settings.ReceivePort.ToString(CultureInfo.InvariantCulture);
                _log4OmReceiveEnabled = settings.ReceiveEnabled;
                _log4OmDisplayTimeout = settings.DisplayTimeoutSeconds.ToString(CultureInfo.InvariantCulture);
            }
            else
            {
                _log4OmHost = string.Empty;
                _log4OmPort = string.Empty;
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or JsonException)
        {
            Trace.TraceError($"Unable to read Log4OM settings: {exception}");
            Log4OmSettingsError = $"Nie można odczytać ustawień Log4OM 2: {exception.Message}";
        }
        try
        {
            _localApiSettings = _localApiSettingsStore.Load();
            _isLocalApiEnabled = _localApiSettings.Enabled;
            _localApiPort = _localApiSettings.Port.ToString(CultureInfo.InvariantCulture);
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
            or UnauthorizedAccessException or SecurityException or JsonException)
        {
            Trace.TraceError($"Unable to read local radio API settings: {exception}");
            LocalApiSettingsError = $"Nie można odczytać ustawień lokalnego API: {exception.Message}";
        }
        var omniRigSettingsLoaded = false;
        var legacyOmniRigArbitrationSettingsFound = false;
        var legacyArbitrationSettings = new ArbitrationSettings();
        try
        {
            var loadedSettings = _omniRigSettingsStore.LoadConfiguration();
            _omniRigSettings = loadedSettings.Settings;
            legacyArbitrationSettings = loadedSettings.LegacyArbitrationSettings;
            legacyOmniRigArbitrationSettingsFound = loadedSettings.HasLegacyArbitrationSettings;
            omniRigSettingsLoaded = true;
            _omniRigAutomaticStartup = _omniRigSettings.AutomaticStartup;
            _startMinimizedToSystemTray = _omniRigSettings.StartMinimized;
            _closeToSystemTray = _omniRigSettings.CloseToSystemTray;
            _minimizeToSystemTray = _omniRigSettings.KeepInSystemTray;
            _omniRigRig1ProfileIndex = (int)_omniRigSettings.Rig1Profile;
            _omniRigRig2ProfileIndex = (int)_omniRigSettings.Rig2Profile;
            if (_omniRigSettings.Enabled)
                OmniRigStatus = "Oczekiwanie na host COM";
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
            or UnauthorizedAccessException or SecurityException or JsonException)
        {
            Trace.TraceError($"Unable to read OmniRig server settings: {exception}");
            OmniRigSettingsError = $"Nie można odczytać ustawień OmniRig: {exception.Message}";
        }
        var arbitrationSettingsLoaded = false;
        try
        {
            _arbitrationSettings = _arbitrationSettingsStore.LoadOrMigrate(
                omniRigSettingsLoaded && legacyOmniRigArbitrationSettingsFound
                    ? legacyArbitrationSettings : null);
            _arbitrationEnabled = _arbitrationSettings.Enabled;
            _arbitrationCatPttWatchdogSeconds = Math.Clamp(_arbitrationSettings.CatPttWatchdogSeconds, 10, 900);
            _radioCommandArbiter.SetDefaultPriorities(
                _arbitrationSettings.Rig1Priority, _arbitrationSettings.Rig2Priority);
            _radioCommandArbiter.ArbitrationEnabled = _arbitrationSettings.Enabled;
            arbitrationSettingsLoaded = true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException
            or UnauthorizedAccessException or SecurityException or JsonException)
        {
            Trace.TraceError($"Unable to read arbitration settings: {exception}");
            ArbitrationSettingsError = $"Nie można odczytać ustawień arbitrażu: {exception.Message}";
        }
        if (arbitrationSettingsLoaded && legacyOmniRigArbitrationSettingsFound)
        {
            try
            {
                _omniRigSettingsStore.Save(_omniRigSettings);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceError($"Unable to remove migrated arbitration settings from the OmniRig configuration: {exception}");
                OmniRigSettingsError = $"Nie można zaktualizować ustawień OmniRig po migracji: {exception.Message}";
            }
        }
        try
        {
            _catLogFolder = _catLogSettingsStore.Load();
            if (_catLogFolder is not null)
            {
                ValidateCatLogFolder(_catLogFolder);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            _cat.Diagnostics.Record("continuous_log_folder.load_failed", reason: exception.Message, critical: true);
            CatLogFileError = $"Nie można odczytać ustawienia folderu logów CAT: {exception.Message}";
        }
        _cat.SetContinuousLogFolder(_catLogFolder);
        _cat.Diagnostics.StorageError += OnCatDiagnosticsStorageError;
        MainMeters = CreateMeterOptions(0);
        SubMeters = CreateMeterOptions(1);
        AudioInputDevices = new ObservableCollection<AudioInputDeviceOption>(
            new[] { new AudioInputDeviceOption(string.Empty, LanguageService.TranslateStatus("Brak urządzenia")) }
            .Concat(AudioSpectrumService.EnumerateDevices()));
        SelectedFuncKnobOption = null;
        try
        {
            _savedConnectionSettings = _connectionSettingsStore.Load();
            if (_savedConnectionSettings is not null
                && !BaudRates.Contains(_savedConnectionSettings.BaudRate.ToString(CultureInfo.InvariantCulture)))
            {
                throw new InvalidDataException("Unsupported saved baud rate.");
            }
            if (_savedConnectionSettings is { } settings)
            {
                _autoConnectRadio = settings.AutoConnect;
                _preferredCatPortIndex = settings.PreferStandardPort ? 1 : 0;
                SelectedBaudRate = settings.BaudRate.ToString(CultureInfo.InvariantCulture);
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or UnauthorizedAccessException or SecurityException or JsonException)
        {
            Trace.TraceError($"Unable to read the saved connection settings: {exception}");
            ConnectionSettingsError = $"Nie można odczytać ustawień połączenia: {exception.Message}";
            _savedConnectionSettings = null;
        }
        RefreshInitialComPorts();
        InitializeCallsignSerial();
        ApplyLog4OmReceiver();
        _encoderDialTimer.Tick += (_, _) => RefreshEncoderDial(IsGlobalKeyPressed);
        _encoderOverrideTimer.Tick += (_, _) => ExpireEncoderOverrideIfNeeded();
        if (startEncoderMonitor)
        {
            IsEncoderConnecting = true;
            _rotaryEncoder = new RotaryEncoderConnection(motion =>
            {
                var altPressed = IsGlobalKeyPressed(AltVirtualKey);
                var controlPressed = IsGlobalKeyPressed(ControlVirtualKey);
                var shiftPressed = IsGlobalKeyPressed(ShiftVirtualKey);
                var windowsPressed = IsGlobalKeyPressed(LeftWindowsVirtualKey) || IsGlobalKeyPressed(RightWindowsVirtualKey);
                var otherKeyPressed = (altPressed || controlPressed || shiftPressed || windowsPressed)
                    && HasOtherEncoderKeysPressed(IsGlobalKeyPressed);
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_isDisposed)
                        OnEncoderInputAtTimestamp(motion.RawDelta, motion.Multiplier, motion.Timestamp,
                            altPressed, controlPressed, shiftPressed, otherKeyPressed, windowsPressed);
                });
            }, available => Dispatcher.UIThread.Post(() => SetEncoderAvailability(available)),
            state => Dispatcher.UIThread.Post(() => SetEncoderConnectionState(state)));
        }
        if (startLocalApiServer && _localApiSettings.Enabled)
        {
            _ = ReconfigureLocalApiAsync();
        }
    }

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        LanguageService.SetLanguage(value, savePreference: true);
        foreach (var color in CallsignColors) color.NotifyLanguageChanged();
        _defaultFrequencyColor.NotifyLanguageChanged();
        foreach (var option in TuningSpeedOptions) option.NotifyLanguageChanged();
        OnPropertyChanged(nameof(ConnectionStatus));
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(ConnectionSettingsError));
        OnPropertyChanged(nameof(CatLogFileError));
        OnPropertyChanged(nameof(HfPowerWarningSettingsError));
        OnPropertyChanged(nameof(SwrAlarmSettingsError));
        OnPropertyChanged(nameof(Log4OmSettingsError));
        OnPropertyChanged(nameof(Log4OmReceiverError));
        OnPropertyChanged(nameof(CloseAfterPowerOffSettingsError));
        OnPropertyChanged(nameof(LocalApiStatus));
        OnPropertyChanged(nameof(LocalApiSettingsError));
        OnPropertyChanged(nameof(EncoderTuningSettingsError));
        OnPropertyChanged(nameof(EncoderModifiersError));
        foreach (var assignment in EncoderModifierAssignments) assignment.NotifyLanguageChanged();
        TuningOsdShortcutAssignment.NotifyLanguageChanged();
        PinOsdShortcutAssignment.NotifyLanguageChanged();
        CancelFramesShortcutAssignment.NotifyLanguageChanged();
        SendCallsignShortcutAssignment.NotifyLanguageChanged();
        HudPinShortcutAssignment.NotifyLanguageChanged();
        RemovePinnedFrequencyShortcutAssignment.NotifyLanguageChanged();
        OnPropertyChanged(nameof(EncoderDialText));
        OnPropertyChanged(nameof(CallsignSerialSettingsError));
        OnPropertyChanged(nameof(CallsignSerialConnectionError));
        OnPropertyChanged(nameof(SdrSsbCaptureStatus));
        OnPropertyChanged(nameof(ConnectButtonText));
        OnPropertyChanged(nameof(CatLogAutoScrollButtonText));
        OnPropertyChanged(nameof(TransmitStatusText));
        foreach (var frequency in MainPinnedFrequencies.Concat(SubPinnedFrequencies))
        {
            frequency.NotifyLanguageChanged();
        }
    }

    partial void OnIsCatLogAutoScrollChanged(bool value) =>
        OnPropertyChanged(nameof(CatLogAutoScrollButtonText));

    partial void OnEncoderOverrideTimeoutSecondsChanged(int value)
    {
        if (value is < 1 or > 10) return;
        var settings = _encoderTuningSettings with { EncoderOverrideTimeoutSeconds = value };
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            _encoderTuningSettings = settings;
            EncoderTuningSettingsError = string.Empty;
            PublishRadioApiStateChanged();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save encoder override timeout: {exception}");
            EncoderTuningSettingsError = $"Nie można zapisać czasu przydzielenia enkodera: {exception.Message}";
        }
    }

    partial void OnDisableEncoderTuningForDataUChanged(bool value)
    {
        InvalidateEncoderMotion();
        var settings = _encoderTuningSettings with { DisableEncoderTuningForDataU = value };
        _encoderTuningSettings = settings;
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            EncoderTuningSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save DATA-U encoder tuning setting: {exception}");
            EncoderTuningSettingsError = $"Nie można zapisać ustawień strojenia enkodera: {exception.Message}";
        }
        RefreshFilterOverrideOsd();
    }

    partial void OnEncoderOsdEnabledChanged(bool value) =>
        SaveEncoderOsdSettings(_encoderTuningSettings with { EncoderOsdEnabled = value });

    partial void OnEscapeHidesOsdChanged(bool value) =>
        SaveEncoderOsdSettings(_encoderTuningSettings with { EscapeHidesOsd = value });

    private void SaveEncoderOsdSettings(EncoderTuningSettings settings)
    {
        _encoderTuningSettings = settings;
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            EncoderTuningSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save encoder OSD setting: {exception}");
            EncoderTuningSettingsError = $"Nie można zapisać ustawienia OSD enkodera: {exception.Message}";
        }
    }

    partial void OnTuningSpectrumEnabledChanged(bool value)
    {
        var settings = _encoderTuningSettings with { TuningSpectrumEnabled = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnHamBandPanoramaEnabledChanged(bool value)
    {
        var settings = _encoderTuningSettings with { HamBandPanoramaEnabled = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnBandSelectionOsdVisibleChanged(bool value)
    {
        var settings = _encoderTuningSettings with { BandSelectionOsdVisible = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnSsbDetectionListEnabledChanged(bool value)
    {
        var settings = _encoderTuningSettings with { SsbDetectionListEnabled = value };
        _encoderTuningSettings = settings;
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            EncoderTuningSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save SSB detection list setting: {exception}");
            EncoderTuningSettingsError = $"Nie można zapisać ustawienia listy detekcji SSB: {exception.Message}";
        }
    }

    partial void OnSsbDetectionOsdSortOrderIndexChanged(int value)
    {
        if (value is < 0 or > 2)
        {
            _ssbDetectionOsdSortOrderIndex = (int)_encoderTuningSettings.SsbDetectionOsdSortOrder;
            OnPropertyChanged(nameof(SsbDetectionOsdSortOrderIndex));
            EncoderTuningSettingsError = "Nieprawidłowa kolejność sortowania listy detekcji SSB.";
            return;
        }
        SaveSsbDetectionOsdSettings();
    }

    partial void OnSsbDetectionOsdLimitEnabledChanged(bool value) =>
        SaveSsbDetectionOsdSettings();

    partial void OnSsbDetectionOsdMaximumItemsChanged(int value)
    {
        if (value is < 1 or > 100)
        {
            SsbDetectionOsdMaximumItems = Math.Clamp(value, 1, 100);
            return;
        }
        SaveSsbDetectionOsdSettings();
    }

    partial void OnSsbDetectionOsdBandPlanFilterIndexChanged(int value)
    {
        if (value is < 0 or > 2)
        {
            _ssbDetectionOsdBandPlanFilterIndex = (int)_encoderTuningSettings.SsbDetectionOsdBandPlanFilter;
            OnPropertyChanged(nameof(SsbDetectionOsdBandPlanFilterIndex));
            EncoderTuningSettingsError = "Nieprawidłowy poziom filtrowania bandplanu listy detekcji SSB.";
            return;
        }
        SaveSsbDetectionOsdSettings();
    }

    partial void OnSsbDetectionOsdHamBandsOnlyChanged(bool value) =>
        SaveSsbDetectionOsdSettings();

    partial void OnSsbDetectionConfidenceFilterEnabledChanged(bool value) =>
        SaveSsbDetectionOsdSettings();

    partial void OnSsbDetectionMinimumConfidencePercentChanged(int value)
    {
        if (value is < 0 or > 100)
        {
            SsbDetectionMinimumConfidencePercent = Math.Clamp(value, 0, 100);
            return;
        }
        SaveSsbDetectionOsdSettings();
    }

    private void SaveSsbDetectionOsdSettings()
    {
        var settings = _encoderTuningSettings with
        {
            SsbDetectionOsdSortOrder = (SsbDetectionOsdSortOrder)SsbDetectionOsdSortOrderIndex,
            SsbDetectionOsdLimitEnabled = SsbDetectionOsdLimitEnabled,
            SsbDetectionOsdMaximumItems = SsbDetectionOsdMaximumItems,
            SsbDetectionOsdBandPlanFilter = (SsbDetectionBandPlanFilter)SsbDetectionOsdBandPlanFilterIndex,
            SsbDetectionOsdHamBandsOnly = SsbDetectionOsdHamBandsOnly,
            SsbDetectionConfidenceFilterEnabled = SsbDetectionConfidenceFilterEnabled,
            SsbDetectionMinimumConfidencePercent = SsbDetectionMinimumConfidencePercent
        };
        _encoderTuningSettings = settings;
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            EncoderTuningSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save SSB detection list presentation settings: {exception}");
            EncoderTuningSettingsError = $"Nie można zapisać ustawień listy detekcji SSB: {exception.Message}";
        }
    }

    partial void OnSsbAcquisitionShowOsdChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionOutputFolderChanged(string? value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionStartAutomaticallyChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionMaximumSessionMinutesChanged(int value)
    {
        if (value is not (0 or 15 or 30 or 60 or 120))
        {
            _ssbAcquisitionMaximumSessionMinutes = 60;
            OnPropertyChanged(nameof(SsbAcquisitionMaximumSessionMinutes));
        }
        SaveSsbAcquisitionSettings();
    }
    partial void OnSsbAcquisitionMaximumSessionGigabytesChanged(int value)
    {
        if (value is not (1 or 2 or 5 or 10 or 20 or 50))
        {
            _ssbAcquisitionMaximumSessionGigabytes = 5;
            OnPropertyChanged(nameof(SsbAcquisitionMaximumSessionGigabytes));
        }
        SaveSsbAcquisitionSettings();
    }
    partial void OnSsbAcquisitionBeforeEventSecondsChanged(int value)
    {
        if (value is < 5 or > 30)
        {
            _ssbAcquisitionBeforeEventSeconds = Math.Clamp(value, 5, 30);
            OnPropertyChanged(nameof(SsbAcquisitionBeforeEventSeconds));
        }
        SaveSsbAcquisitionSettings();
    }
    partial void OnSsbAcquisitionAfterEventSecondsChanged(int value)
    {
        if (value is < 0 or > 15)
        {
            _ssbAcquisitionAfterEventSeconds = Math.Clamp(value, 0, 15);
            OnPropertyChanged(nameof(SsbAcquisitionAfterEventSeconds));
        }
        SaveSsbAcquisitionSettings();
    }
    partial void OnSsbAcquisitionCompressDataChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionNewBasicDetectionsChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionContextualDetectionsChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionTemporalDetectionsChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionClassifierDisagreementsChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionNearAcceptanceThresholdChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionNmsConflictsChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionStabilizationBlocksChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionRelocationsChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionCandidateClustersChanged(bool value) => SaveSsbAcquisitionSettings();
    partial void OnSsbAcquisitionRandomSpectrumSamplesChanged(bool value) => SaveSsbAcquisitionSettings();

    internal void SaveSsbAcquisitionSettings()
    {
        var settings = _encoderTuningSettings with
        {
            SsbAcquisitionShowOsd = SsbAcquisitionShowOsd,
            SsbAcquisitionOutputFolder = SsbAcquisitionOutputFolder,
            SsbAcquisitionStartAutomatically = SsbAcquisitionStartAutomatically,
            SsbAcquisitionMaximumSessionMinutes = SsbAcquisitionMaximumSessionMinutes,
            SsbAcquisitionMaximumSessionGigabytes = SsbAcquisitionMaximumSessionGigabytes,
            SsbAcquisitionBeforeEventSeconds = SsbAcquisitionBeforeEventSeconds,
            SsbAcquisitionAfterEventSeconds = SsbAcquisitionAfterEventSeconds,
            SsbAcquisitionCompressData = SsbAcquisitionCompressData,
            SsbAcquisitionNewBasicDetections = SsbAcquisitionNewBasicDetections,
            SsbAcquisitionContextualDetections = SsbAcquisitionContextualDetections,
            SsbAcquisitionTemporalDetections = SsbAcquisitionTemporalDetections,
            SsbAcquisitionClassifierDisagreements = SsbAcquisitionClassifierDisagreements,
            SsbAcquisitionNearAcceptanceThreshold = SsbAcquisitionNearAcceptanceThreshold,
            SsbAcquisitionNmsConflicts = SsbAcquisitionNmsConflicts,
            SsbAcquisitionStabilizationBlocks = SsbAcquisitionStabilizationBlocks,
            SsbAcquisitionRelocations = SsbAcquisitionRelocations,
            SsbAcquisitionCandidateClusters = SsbAcquisitionCandidateClusters,
            SsbAcquisitionRandomSpectrumSamples = SsbAcquisitionRandomSpectrumSamples
        };
        _encoderTuningSettings = settings;
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            EncoderTuningSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save SSB acquisition settings: {exception}");
            EncoderTuningSettingsError = $"Nie można zapisać ustawień akwizycji SSB: {exception.Message}";
        }
    }

    partial void OnSdrSpectrumEnabledChanged(bool value)
    {
        if (value)
            SdrConnectEnabled = false;
        OnPropertyChanged(nameof(IsAnySdrEnabled));
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrConnectEnabledChanged(bool value)
    {
        if (value)
            SdrSpectrumEnabled = false;
        OnPropertyChanged(nameof(IsAnySdrEnabled));
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrConnectExecutablePathChanged(string value) => SaveSdrSpectrumSettings();
    partial void OnSdrConnectHostChanged(string value) => SaveSdrSpectrumSettings();
    partial void OnSdrConnectPortChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrConnectAutoStartChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrConnectStopOnExitChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrConnectAutoReconnectChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSuspendOnCatDisconnectChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSuspensionDelaySecondsChanging(int value)
    {
        if (value is < 0 or > 300)
            throw new ArgumentOutOfRangeException(nameof(value));
    }
    partial void OnSdrSuspensionDelaySecondsChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrReleaseConnectOnSuspendChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrKeepRx2OnSuspendChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrConnectFftSizeChanged(int value)
    {
        OnPropertyChanged(nameof(SdrConnectFftSizeIndex));
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrConnectFftFramesPerSecondChanged(int value)
    {
        OnPropertyChanged(nameof(SdrConnectFftFramesPerSecondIndex));
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrConnectRx2AudioDeviceIdChanged(string value)
    {
        OnPropertyChanged(nameof(SelectedSdrConnectRx2AudioOutput));
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrConnectRx2VolumePercentChanging(int value)
    {
        if (value is < 0 or > 100)
            throw new ArgumentOutOfRangeException(nameof(value));
    }
    partial void OnSdrConnectRx2VolumePercentChanged(int value) => SaveSdrSpectrumSettings();

    [RelayCommand]
    private void RefreshSdrConnectRx2AudioOutputs()
    {
        var savedId = SdrConnectRx2AudioDeviceId;
        var devices = SdrConnectRx2Receiver.EnumerateAudioOutputs();
        SdrConnectRx2AudioOutputs.Clear();
        foreach (var device in devices)
            SdrConnectRx2AudioOutputs.Add(device);
        if (!string.IsNullOrEmpty(savedId)
            && !SdrConnectRx2AudioOutputs.Any(device => device.Id == savedId))
            SdrConnectRx2AudioOutputs.Add(new SdrConnectAudioOutputOption(savedId,
                $"{(LanguageService.IsEnglish ? "Unavailable saved device" : "Zapisane urządzenie niedostępne")} ({savedId})"));
        OnPropertyChanged(nameof(SelectedSdrConnectRx2AudioOutput));
        SdrConnectRx2AudioOutputsRefreshed?.Invoke();
    }
    partial void OnSdrConnectAutoCalibrationChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnWaterfallBrightnessDbChanging(double value)
    {
        if (!double.IsFinite(value) || value is < -40 or > 40)
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    partial void OnWaterfallBrightnessDbChanged(double value)
    {
        if (_applyingBandWaterfallBrightness
            || SdrConnectBandPlan.Find(ActiveSdrBand) is not { } band)
            return;
        _waterfallBrightnessByBand[band.Name] = value;
        _waterfallBrightnessSavePending = true;
        _waterfallBrightnessSaveTimer.Stop();
        _waterfallBrightnessSaveTimer.Start();
    }

    partial void OnActiveSdrBandChanged(string value)
    {
        var brightnessDb = SdrConnectBandPlan.Find(value) is { } band
            ? _waterfallBrightnessByBand.GetValueOrDefault(band.Name)
            : 0;
        _applyingBandWaterfallBrightness = true;
        try
        {
            WaterfallBrightnessDb = brightnessDb;
        }
        finally
        {
            _applyingBandWaterfallBrightness = false;
        }
    }

    private void OnWaterfallBrightnessSaveTimerTick(object? sender, EventArgs e)
    {
        _waterfallBrightnessSaveTimer.Stop();
        if (!_waterfallBrightnessSavePending)
            return;
        _waterfallBrightnessSavePending = false;
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrConnectDynamicRangeDbChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrConnectGammaChanged(double value) => SaveSdrSpectrumSettings();
    partial void OnSdrConnectPanoramaWaterfallSpeedChanging(int value)
    {
        if (value is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(value));
    }
    partial void OnSdrConnectPanoramaWaterfallSpeedChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrConnectTuningWaterfallSpeedChanging(int value)
    {
        if (value is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(value));
    }
    partial void OnSdrConnectTuningWaterfallSpeedChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrConnectFrequencySmoothingPercentChanging(int value)
    {
        if (value is < 0 or > 30) throw new ArgumentOutOfRangeException(nameof(value));
    }
    partial void OnSdrConnectFrequencySmoothingPercentChanged(int value)
    {
        SaveSdrSpectrumSettings();
        UpdateCallsignSerial();
    }
    partial void OnSdrConnectTemporalSmoothingPercentChanging(int value)
    {
        if (value is < 0 or > 80) throw new ArgumentOutOfRangeException(nameof(value));
    }
    partial void OnSdrConnectTemporalSmoothingPercentChanged(int value)
    {
        SaveSdrSpectrumSettings();
        UpdateCallsignSerial();
    }
    partial void OnSdrListenAddressChanged(string value) => SaveSdrSpectrumSettings();
    partial void OnSdrUdpPortChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrDataTimeoutMillisecondsChanged(int value)
    {
        SaveSdrSpectrumSettings();
        UpdateCallsignSerial();
    }
    partial void OnSdrViewWidthHzChanged(int value)
    {
        OnPropertyChanged(nameof(SdrViewWidthIndex));
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrAbsoluteFrequencyScaleChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbDetectionEnabledChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbDetectionShadowsEnabledChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbAdjacentEmissionDetectionEnabledChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbContinuousNarrowbandRejectionChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbNarrowbandMinimumProminenceDbChanged(double value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbNarrowbandMinimumPresencePercentChanged(double value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbNarrowbandReleaseSecondsChanged(double value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbStationaryEmissionRejectionChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbStationaryEmissionAlgorithmIndexChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbStationaryEmissionMaximumSpreadDbChanged(double value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbStationaryEmissionMinimumDurationSecondsChanged(double value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbLimitToIaruRegion1SsbRangesChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbDetectionSensitivityChanged(int value)
    {
        if (!_applyingSsbSensitivityPreset)
            SaveSdrSpectrumSettings();
        NotifySsbEffectiveThresholdChanged();
        RecognizeSsbSensitivityPresetFromValues();
    }
    partial void OnSdrSsbTemporalModeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SdrSsbTemporalEnabled));
        OnPropertyChanged(nameof(SdrSsbTemporalCombinationEnabled));
        OnPropertyChanged(nameof(SdrSsbTemporalAndEnabled));
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrSsbTemporalCombinationIndexChanged(int value)
    {
        OnPropertyChanged(nameof(SdrSsbTemporalAndEnabled));
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrSsbTemporalMatchToleranceHzChanged(int value)
    {
        var normalized = (int)(Math.Round(Math.Clamp(value, 0, 1000) / 50d,
            MidpointRounding.AwayFromZero) * 50);
        if (value != normalized)
        {
            SdrSsbTemporalMatchToleranceHz = normalized;
            return;
        }
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrSsbTemporalCombinedCarrierIndexChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbTemporalHistorySecondsChanged(double value)
    {
        OnPropertyChanged(nameof(SdrSsbTemporalDependenciesInvalid));
        if (!_applyingSsbTemporalPreset) SaveSdrSpectrumSettings();
        RecognizeSsbTemporalPresetFromValues();
    }
    partial void OnSdrSsbTemporalWindowMillisecondsChanged(int value)
    {
        OnPropertyChanged(nameof(SdrSsbTemporalDependenciesInvalid));
        if (!_applyingSsbTemporalPreset) SaveSdrSpectrumSettings();
        RecognizeSsbTemporalPresetFromValues();
    }
    partial void OnSdrSsbTemporalOverlapPercentChanged(int value)
    {
        OnPropertyChanged(nameof(SdrSsbTemporalDependenciesInvalid));
        if (!_applyingSsbTemporalPreset) SaveSdrSpectrumSettings();
        RecognizeSsbTemporalPresetFromValues();
    }
    partial void OnSdrSsbTemporalSampleRateHzChanged(int value)
    {
        OnPropertyChanged(nameof(SdrSsbTemporalDependenciesInvalid));
        if (!_applyingSsbTemporalPreset) SaveSdrSpectrumSettings();
        RecognizeSsbTemporalPresetFromValues();
    }
    partial void OnSdrSsbTemporalAggregationIndexChanged(int value)
    {
        if (!_applyingSsbTemporalPreset) SaveSdrSpectrumSettings();
        RecognizeSsbTemporalPresetFromValues();
    }
    partial void OnSdrSsbTemporalResolutionIndexChanged(int value)
    {
        if (!_applyingSsbTemporalPreset) SaveSdrSpectrumSettings();
        RecognizeSsbTemporalPresetFromValues();
    }
    partial void OnSdrSsbTemporalFrequencyToleranceHzChanged(double value)
    {
        if (!_applyingSsbTemporalPreset) SaveSdrSpectrumSettings();
        RecognizeSsbTemporalPresetFromValues();
    }
    partial void OnSdrSsbTemporalMinimumConfirmationsChanged(int value)
    {
        OnPropertyChanged(nameof(SdrSsbTemporalDependenciesInvalid));
        if (!_applyingSsbTemporalPreset) SaveSdrSpectrumSettings();
        RecognizeSsbTemporalPresetFromValues();
    }
    partial void OnSdrSsbTemporalMinimumConfidenceChanged(double value)
    {
        OnPropertyChanged(nameof(SdrSsbTemporalDependenciesInvalid));
        if (!_applyingSsbTemporalPreset) SaveSdrSpectrumSettings();
        RecognizeSsbTemporalPresetFromValues();
    }
    partial void OnSdrSsbExperimentalSensitivityEnabledChanged(bool value)
    {
        if (!_applyingSsbSensitivityPreset)
            SaveSdrSpectrumSettings();
        NotifySsbEffectiveThresholdChanged();
        RecognizeSsbSensitivityPresetFromValues();
    }
    partial void OnSdrSsbLevelExponentChanged(double value)
    {
        if (!_applyingSsbSensitivityPreset)
            SaveSdrSpectrumSettings();
        RecognizeSsbSensitivityPresetFromValues();
    }
    partial void OnSdrSsbMinimumMatchScoreChanged(double value)
    {
        if (!_applyingSsbSensitivityPreset)
            SaveSdrSpectrumSettings();
        NotifySsbEffectiveThresholdChanged();
        RecognizeSsbSensitivityPresetFromValues();
    }
    partial void OnSdrSsbAggregationIndexChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbHistorySecondsChanged(double value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbHoldSecondsChanged(double value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbDiagnosticsEnabledChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbMinimumBandwidthHzChanged(double value)
    {
        if (value > SdrSsbMaximumBandwidthHz)
            SdrSsbMaximumBandwidthHz = value;
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrSsbMaximumBandwidthHzChanged(double value)
    {
        if (value < SdrSsbMinimumBandwidthHz)
            SdrSsbMinimumBandwidthHz = value;
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrSsbSmoothingHzChanged(double value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbMinimumEdgeProminenceDbChanged(double value)
    {
        if (!_applyingSsbSensitivityPreset)
            SaveSdrSpectrumSettings();
        RecognizeSsbSensitivityPresetFromValues();
    }
    partial void OnSdrSsbRequiredAsymmetryDbChanged(double value)
    {
        if (!_applyingSsbSensitivityPreset)
            SaveSdrSpectrumSettings();
        RecognizeSsbSensitivityPresetFromValues();
    }
    partial void OnSdrSsbLeakageTolerancePercentChanged(double value)
    {
        if (!_applyingSsbSensitivityPreset)
            SaveSdrSpectrumSettings();
        RecognizeSsbSensitivityPresetFromValues();
    }
    partial void OnSdrSsbCarrierOffsetHzChanged(double value)
    {
        if (!double.IsFinite(value) || value is < -1000 or > 1000)
        {
            SdrSsbCarrierOffsetHz = 0;
            return;
        }
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrSsbFrequencyRasterHzChanged(int value)
    {
        var index = Array.IndexOf(new[] { 50, 100, 200, 500, 1000 }, value);
        if (index >= 0 && SdrSsbFrequencyRasterIndex != index)
            SdrSsbFrequencyRasterIndex = index;
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrSsbFrequencyRasterIndexChanged(int value)
    {
        var rasters = new[] { 50, 100, 200, 500, 1000 };
        if (value >= 0 && value < rasters.Length)
            SdrSsbFrequencyRasterHz = rasters[value];
    }
    partial void OnSdrSsbSuppressionEnabledChanged(bool value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbDirectionalTrackingStrengthChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbDirectionalTrackingEnergyAdaptationChanged(int value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbDirectionalTrackingEnergyThresholdDbChanged(double value) => SaveSdrSpectrumSettings();
    partial void OnSdrSsbMinimumSeparationHzChanged(int value)
    {
        OnPropertyChanged(nameof(SdrSsbMinimumSeparationIndex));
        SaveSdrSpectrumSettings();
    }
    partial void OnSdrSsbDiagnosticViewIndexChanged(int value) => SaveSdrSpectrumSettings();

    public double SdrSsbEffectiveBasicMatchScoreThreshold =>
        SsbSignalDetector.EffectiveMatchScoreThreshold(new SsbDetectorOptions(
            ExperimentalSensitivityEnabled: SdrSsbExperimentalSensitivityEnabled,
            MinimumMatchScore: SdrSsbMinimumMatchScore), SdrSsbDetectionSensitivity, contextual: false);

    public double SdrSsbEffectiveContextualMatchScoreThreshold =>
        SsbSignalDetector.EffectiveMatchScoreThreshold(new SsbDetectorOptions(
            ExperimentalSensitivityEnabled: SdrSsbExperimentalSensitivityEnabled,
            MinimumMatchScore: SdrSsbMinimumMatchScore), SdrSsbDetectionSensitivity, contextual: true);

    public bool SdrSsbTemporalDependenciesInvalid =>
        !SsbSignalDetector.HasValidTemporalDependencies(GetSsbTemporalOptions());
    public bool SdrSsbTemporalEnabled => SdrSsbTemporalModeIndex != (int)SsbTemporalMode.Disabled;
    public bool SdrSsbTemporalCombinationEnabled => SdrSsbTemporalModeIndex == (int)SsbTemporalMode.AdditionalDetections;
    public bool SdrSsbTemporalAndEnabled => SdrSsbTemporalCombinationEnabled
        && SdrSsbTemporalCombinationIndex == (int)SsbDetectionCombination.And;

    private bool _applyingSsbSensitivityPreset;
    private bool _applyingSsbTemporalPreset;
    private int _sdrSsbSensitivityPresetIndex = 4;
    private int _sdrSsbTemporalPresetIndex = 4;

    public int SdrSsbSensitivityPresetIndex
    {
        get => _sdrSsbSensitivityPresetIndex;
        set
        {
            if (_applyingSsbSensitivityPreset)
                return;
            if (value is >= 0 and <= 3)
                ApplySsbSensitivityPreset(value);
            else
                SetSsbSensitivityPresetIndex(4);
        }
    }

    public int SdrSsbTemporalPresetIndex
    {
        get => _sdrSsbTemporalPresetIndex;
        set
        {
            if (_applyingSsbTemporalPreset)
                return;
            if (value is >= 0 and <= 3)
                ApplySsbTemporalPreset(value);
            else
                SetSsbTemporalPresetIndex(4);
        }
    }

    private void NotifySsbEffectiveThresholdChanged()
    {
        OnPropertyChanged(nameof(SdrSsbEffectiveBasicMatchScoreThreshold));
        OnPropertyChanged(nameof(SdrSsbEffectiveContextualMatchScoreThreshold));
    }

    public string SdrSsbSensitivityPresetDescription => _sdrSsbSensitivityPresetIndex switch
    {
        0 => LanguageService.IsEnglish
            ? "Selective: fewer weak detections and stricter edge/shape thresholds. Experimental sensitivity stays off."
            : "Selektywny: mniej słabych detekcji i bardziej restrykcyjne progi krawędzi i kształtu. Czułość eksperymentalna jest wyłączona.",
        1 => LanguageService.IsEnglish
            ? "Balanced: the project defaults for this sensitivity group; a general starting point."
            : "Zrównoważony: obecne domyślne wartości projektu dla tej grupy; ogólny punkt startowy.",
        2 => LanguageService.IsEnglish
            ? "High sensitivity: relaxes acceptance thresholds and may increase false detections."
            : "Wysoka czułość: łagodzi kryteria akceptacji i może zwiększyć liczbę fałszywych detekcji.",
        3 => LanguageService.IsEnglish
            ? "Weak-signal DX: experimental sensitivity is enabled with lower match threshold. Verify weak and false detections."
            : "Słabe sygnały (DX): eksperymentalna czułość jest włączona z niższym progiem dopasowania. Weryfikuj słabe i fałszywe detekcje.",
        _ => LanguageService.IsEnglish
            ? "Custom: values do not match a factory preset. Manual changes are preserved."
            : "Własny: wartości nie odpowiadają żadnemu presetowi fabrycznemu. Ręczne zmiany zostają zachowane."
    };

    public string SdrSsbTemporalPresetDescription => _sdrSsbTemporalPresetIndex switch
    {
        0 => LanguageService.IsEnglish
            ? "Selective: longer history and stricter confirmation; module mode is unchanged."
            : "Selektywny: dłuższa historia i bardziej restrykcyjne potwierdzenia; tryb modułu nie ulega zmianie.",
        1 => LanguageService.IsEnglish
            ? "Balanced: the project defaults for temporal grouping and acceptance; module mode is unchanged."
            : "Zrównoważony: domyślne wartości projektu dla grupowania i akceptacji czasowej; tryb modułu nie ulega zmianie.",
        2 => LanguageService.IsEnglish
            ? "Weak and intermittent: longer history and lower confidence threshold; shared basic sensitivity still applies."
            : "Słabe i przerywane: dłuższa historia i niższa pewność; nadal obowiązuje wspólna czułość klasyfikacji podstawowej.",
        3 => LanguageService.IsEnglish
            ? "Experimental: fewer confirmations and minimum confidence. Start in diagnostics-only mode; false detections may increase."
            : "Eksperymentalny: mniej potwierdzeń i najniższa pewność. Rozpocznij test w trybie samej diagnostyki; liczba fałszywych detekcji może wzrosnąć.",
        _ => LanguageService.IsEnglish
            ? "Custom: values do not match a factory preset. Module mode is unchanged."
            : "Własny: wartości nie odpowiadają żadnemu presetowi fabrycznemu. Tryb modułu nie ulega zmianie."
    };

    private int RecognizeSsbSensitivityPreset()
    {
        return SsbPresetCatalog.RecognizeSensitivity(
            SdrSsbDetectionSensitivity,
            SdrSsbMinimumEdgeProminenceDb,
            SdrSsbRequiredAsymmetryDb,
            SdrSsbLeakageTolerancePercent,
            SdrSsbExperimentalSensitivityEnabled,
            SdrSsbLevelExponent,
            SdrSsbMinimumMatchScore);
    }

    private void SetSsbSensitivityPresetIndex(int index)
    {
        if (_sdrSsbSensitivityPresetIndex == index)
            return;
        _sdrSsbSensitivityPresetIndex = index;
        OnPropertyChanged(nameof(SdrSsbSensitivityPresetIndex));
        OnPropertyChanged(nameof(SdrSsbSensitivityPresetDescription));
    }

    private void RecognizeSsbSensitivityPresetFromValues()
    {
        if (!_applyingSsbSensitivityPreset)
            SetSsbSensitivityPresetIndex(RecognizeSsbSensitivityPreset());
    }

    private void ApplySsbSensitivityPreset(int preset)
    {
        _applyingSsbSensitivityPreset = true;
        try
        {
            if (preset is < 0 or >= 4)
                return;
            var values = SsbPresetCatalog.Sensitivity[preset];
            SdrSsbDetectionSensitivity = values.DetectionSensitivity;
            SdrSsbMinimumEdgeProminenceDb = values.MinimumEdgeProminenceDb;
            SdrSsbRequiredAsymmetryDb = values.RequiredAsymmetryDb;
            SdrSsbLeakageTolerancePercent = values.LeakageTolerancePercent;
            SdrSsbExperimentalSensitivityEnabled = values.ExperimentalSensitivityEnabled;
            SdrSsbLevelExponent = values.LevelExponent;
            SdrSsbMinimumMatchScore = values.MinimumMatchScore;
        }
        finally
        {
            _applyingSsbSensitivityPreset = false;
        }
        SetSsbSensitivityPresetIndex(preset);
        NotifySsbEffectiveThresholdChanged();
        SaveSdrSpectrumSettings();
    }

    private int RecognizeSsbTemporalPreset()
    {
        return SsbPresetCatalog.RecognizeTemporal(
            SdrSsbTemporalHistorySeconds,
            SdrSsbTemporalWindowMilliseconds,
            SdrSsbTemporalOverlapPercent,
            SdrSsbTemporalSampleRateHz,
            SdrSsbTemporalAggregationIndex,
            SdrSsbTemporalResolutionIndex,
            SdrSsbTemporalFrequencyToleranceHz,
            SdrSsbTemporalMinimumConfirmations,
            SdrSsbTemporalMinimumConfidence);
    }

    private void SetSsbTemporalPresetIndex(int index)
    {
        if (_sdrSsbTemporalPresetIndex == index)
            return;
        _sdrSsbTemporalPresetIndex = index;
        OnPropertyChanged(nameof(SdrSsbTemporalPresetIndex));
        OnPropertyChanged(nameof(SdrSsbTemporalPresetDescription));
    }

    private void RecognizeSsbTemporalPresetFromValues()
    {
        if (!_applyingSsbTemporalPreset)
            SetSsbTemporalPresetIndex(RecognizeSsbTemporalPreset());
    }

    private void ApplySsbTemporalPreset(int preset)
    {
        _applyingSsbTemporalPreset = true;
        try
        {
            if (preset is < 0 or >= 4)
                return;
            var values = SsbPresetCatalog.Temporal[preset];
            SdrSsbTemporalHistorySeconds = values.HistorySeconds;
            SdrSsbTemporalWindowMilliseconds = values.WindowMilliseconds;
            SdrSsbTemporalOverlapPercent = values.OverlapPercent;
            SdrSsbTemporalSampleRateHz = values.SampleRateHz;
            SdrSsbTemporalAggregationIndex = (int)values.Aggregation;
            SdrSsbTemporalResolutionIndex = values.ResolutionIndex;
            SdrSsbTemporalFrequencyToleranceHz = values.FrequencyToleranceHz;
            SdrSsbTemporalMinimumConfirmations = values.MinimumIndependentConfirmations;
            SdrSsbTemporalMinimumConfidence = values.MinimumConfidence;
        }
        finally
        {
            _applyingSsbTemporalPreset = false;
        }
        SetSsbTemporalPresetIndex(preset);
        SaveSdrSpectrumSettings();
    }

    internal void ResetSsbExperimentalSensitivitySettings()
    {
        SdrSsbExperimentalSensitivityEnabled = false;
        SdrSsbLevelExponent = 1;
        SdrSsbMinimumMatchScore = 0.18;
    }

    internal void ResetSsbTemporalSettings()
    {
        SdrSsbTemporalModeIndex = (int)SsbTemporalMode.Disabled;
        SdrSsbTemporalCombinationIndex = (int)SsbDetectionCombination.Or;
        SdrSsbTemporalMatchToleranceHz = 500;
        SdrSsbTemporalCombinedCarrierIndex = (int)SsbCombinedCarrier.EdgeShape;
        SdrSsbTemporalHistorySeconds = 5;
        SdrSsbTemporalWindowMilliseconds = 500;
        SdrSsbTemporalOverlapPercent = 50;
        SdrSsbTemporalSampleRateHz = 20;
        SdrSsbTemporalAggregationIndex = (int)SsbAggregationMethod.Percentile75;
        SdrSsbTemporalResolutionIndex = (int)SsbTemporalResolution.Hz100;
        SdrSsbTemporalFrequencyToleranceHz = 200;
        SdrSsbTemporalMinimumConfirmations = 3;
        SdrSsbTemporalMinimumConfidence = 0.65;
    }

    internal void ResetSsbDetectorSettings()
    {
        SdrSsbDetectionShadowsEnabled = true;
        SdrSsbDetectionSensitivity = 50;
        ResetSsbExperimentalSensitivitySettings();
        SdrSsbAggregationIndex = (int)SsbAggregationMethod.Percentile75;
        SdrSsbHistorySeconds = 3;
        SdrSsbHoldSeconds = 5;
        SdrSsbMinimumBandwidthHz = 2500;
        SdrSsbMaximumBandwidthHz = 3500;
        SdrSsbSmoothingHz = 200;
        SdrSsbMinimumEdgeProminenceDb = 3;
        SdrSsbRequiredAsymmetryDb = 2;
        SdrSsbLeakageTolerancePercent = 60;
        SdrSsbCarrierOffsetHz = 0;
        SdrSsbFrequencyRasterHz = 100;
        SdrSsbFrequencyRasterIndex = 1;
        SdrSsbSuppressionEnabled = true;
        SdrSsbAdjacentEmissionDetectionEnabled = false;
        SdrSsbContinuousNarrowbandRejection = false;
        SdrSsbNarrowbandMinimumProminenceDb = 6;
        SdrSsbNarrowbandMinimumPresencePercent = 90;
        SdrSsbNarrowbandReleaseSeconds = 1;
        SdrSsbStationaryEmissionRejection = false;
        SdrSsbStationaryEmissionAlgorithmIndex = (int)SsbStationaryEmissionAlgorithm.MinimumMaximum;
        SdrSsbStationaryEmissionMaximumSpreadDb = 2;
        SdrSsbStationaryEmissionMinimumDurationSeconds = 4;
        SdrSsbLimitToIaruRegion1SsbRanges = false;
        SdrSsbDirectionalTrackingModeIndex = (int)SsbDirectionalTrackingMode.EdgeShape;
        SdrSsbDirectionalTrackingStrength = 50;
        SdrSsbDirectionalTrackingEnergyAdaptation = 0;
        SdrSsbDirectionalTrackingEnergyThresholdDb = 10;
        SdrSsbMinimumSeparationHz = 0;
        SdrSsbDiagnosticViewIndex = (int)SsbDiagnosticView.MatchScore;
        ResetSsbTemporalSettings();
    }

    private void SaveSdrSpectrumSettings()
    {
        var settings = new SdrSpectrumSettings(
            SdrSpectrumEnabled,
            SdrListenAddress,
            SdrUdpPort,
            SdrDataTimeoutMilliseconds,
            SdrViewWidthHz,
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
            SdrAbsoluteFrequencyScale)
        {
            SuspendOnCatDisconnect = SdrSuspendOnCatDisconnect,
            SuspensionDelaySeconds = SdrSuspensionDelaySeconds,
            ReleaseSdrConnectOnSuspend = SdrReleaseConnectOnSuspend,
            KeepRx2OnSuspend = SdrKeepRx2OnSuspend,
            ActiveSource = SdrConnectEnabled ? SdrDataSource.SdrConnect
                : SdrSpectrumEnabled ? SdrDataSource.SdRuno : SdrDataSource.None,
            SdrConnect = new SdrConnectSettings(
                SdrConnectEnabled,
                SdrConnectExecutablePath,
                SdrConnectHost,
                SdrConnectPort,
                SdrConnectAutoStart,
                SdrConnectStopOnExit,
                SdrConnectAutoReconnect,
                FftSize: SdrConnectFftSize,
                FftFramesPerSecond: SdrConnectFftFramesPerSecond,
                Rx2AudioDeviceId: SdrConnectRx2AudioDeviceId,
                Rx2VolumePercent: SdrConnectRx2VolumePercent,
                AudioMuted: SavedSdrConnectAudioMuted,
                AudioVolumePercent: SavedSdrConnectAudioVolumePercent,
                HfAntenna: SdrConnectHfAntenna == NoSdrConnectAntennaPreset ? "" : SdrConnectHfAntenna,
                SixMeterAntenna: SdrConnectSixMeterAntenna == NoSdrConnectAntennaPreset ? "" : SdrConnectSixMeterAntenna,
                VhfUhfAntenna: SdrConnectVhfUhfAntenna == NoSdrConnectAntennaPreset ? "" : SdrConnectVhfUhfAntenna),
            SdrConnectWaterfall = new SdrConnectWaterfallSettings(SdrConnectAutoCalibration,
                SdrConnectDynamicRangeDb, SdrConnectGamma,
                SdrConnectPanoramaWaterfallSpeed, SdrConnectTuningWaterfallSpeed)
            {
                FrequencySmoothingPercent = SdrConnectFrequencySmoothingPercent,
                TemporalSmoothingPercent = SdrConnectTemporalSmoothingPercent
            },
            WaterfallBrightnessByBand = new Dictionary<string, double>(_waterfallBrightnessByBand),
            SsbDetectionEnabled = SdrSsbDetectionEnabled,
            SsbAdjacentEmissionDetectionEnabled = SdrSsbAdjacentEmissionDetectionEnabled,
            SsbContinuousNarrowbandRejection = SdrSsbContinuousNarrowbandRejection,
            SsbContinuousNarrowbandMinimumProminenceDb = SdrSsbNarrowbandMinimumProminenceDb,
            SsbContinuousNarrowbandMinimumPresencePercent = SdrSsbNarrowbandMinimumPresencePercent,
            SsbContinuousNarrowbandReleaseSeconds = SdrSsbNarrowbandReleaseSeconds,
            SsbStationaryEmissionRejection = SdrSsbStationaryEmissionRejection,
            SsbStationaryEmissionAlgorithm = (SsbStationaryEmissionAlgorithm)SdrSsbStationaryEmissionAlgorithmIndex,
            SsbStationaryEmissionMaximumSpreadDb = SdrSsbStationaryEmissionMaximumSpreadDb,
            SsbStationaryEmissionMinimumDurationSeconds = SdrSsbStationaryEmissionMinimumDurationSeconds,
            SsbLimitToIaruRegion1SsbRanges = SdrSsbLimitToIaruRegion1SsbRanges,
            SsbExperimentalSensitivityEnabled = SdrSsbExperimentalSensitivityEnabled,
            SsbLevelExponent = SdrSsbLevelExponent,
            SsbMinimumMatchScore = SdrSsbMinimumMatchScore,
            SsbTemporal = GetSsbTemporalOptions(),
            SsbHarmonic = SsbHarmonicSettings,
            SsbHceAudioEnabled = SsbHceAudioEnabled,
            SsbHceAgreementHz = SsbHceAgreementHz,
            SsbDetectionSensitivity = SdrSsbDetectionSensitivity,
            SsbDetectionShadowsEnabled = SdrSsbDetectionShadowsEnabled,
            SsbAggregation = (SsbAggregationMethod)SdrSsbAggregationIndex,
            SsbHistorySeconds = SdrSsbHistorySeconds,
            SsbHoldSeconds = SdrSsbHoldSeconds,
            SsbDiagnosticsEnabled = SdrSsbDiagnosticsEnabled,
            SsbDiagnosticLayers = SdrSsbLayers.Layers,
            SsbMinimumBandwidthHz = SdrSsbMinimumBandwidthHz,
            SsbMaximumBandwidthHz = SdrSsbMaximumBandwidthHz,
            SsbSmoothingHz = SdrSsbSmoothingHz,
            SsbMinimumEdgeProminenceDb = SdrSsbMinimumEdgeProminenceDb,
            SsbRequiredAsymmetryDb = SdrSsbRequiredAsymmetryDb,
            SsbLeakageTolerancePercent = SdrSsbLeakageTolerancePercent,
            SsbCarrierOffsetHz = SdrSsbCarrierOffsetHz,
            SsbFrequencyRasterHz = SdrSsbFrequencyRasterHz,
            SsbSuppressionEnabled = SdrSsbSuppressionEnabled,
            SsbDirectionalTrackingMode = (SsbDirectionalTrackingMode)SdrSsbDirectionalTrackingModeIndex,
            SsbDirectionalTrackingEnabled = (SsbDirectionalTrackingMode)SdrSsbDirectionalTrackingModeIndex
                is SsbDirectionalTrackingMode.EdgeShape or SsbDirectionalTrackingMode.Both,
            SsbDirectionalTrackingStrength = SdrSsbDirectionalTrackingStrength,
            SsbDirectionalTrackingEnergyAdaptation = SdrSsbDirectionalTrackingEnergyAdaptation,
            SsbDirectionalTrackingEnergyThresholdDb = SdrSsbDirectionalTrackingEnergyThresholdDb,
            SsbMinimumSeparationHz = SdrSsbMinimumSeparationHz,
            SsbDiagnosticView = (SsbDiagnosticView)SdrSsbDiagnosticViewIndex
        };
        if (!SdrSpectrumSettingsStore.IsValid(settings))
            return;
        try
        {
            _sdrSpectrumSettingsStore.Save(settings);
            _sdrSpectrumSettings = settings;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save SDR spectrum settings: {exception}");
        }
    }

    private SsbTemporalOptions GetSsbTemporalOptions() => new(
        (SsbTemporalMode)SdrSsbTemporalModeIndex,
        SdrSsbTemporalHistorySeconds,
        SdrSsbTemporalWindowMilliseconds,
        SdrSsbTemporalOverlapPercent,
        SdrSsbTemporalSampleRateHz,
        (SsbAggregationMethod)SdrSsbTemporalAggregationIndex,
        SdrSsbTemporalFrequencyToleranceHz,
        SdrSsbTemporalMinimumConfirmations,
        SdrSsbTemporalMinimumConfidence)
        {
            Resolution = (SsbTemporalResolution)SdrSsbTemporalResolutionIndex,
            Combination = (SsbDetectionCombination)SdrSsbTemporalCombinationIndex,
            MatchToleranceHz = SdrSsbTemporalMatchToleranceHz,
            CombinedCarrier = (SsbCombinedCarrier)SdrSsbTemporalCombinedCarrierIndex
        };

    partial void OnSpectrumGainModeChanged(SpectrumGainMode value)
    {
        OnPropertyChanged(nameof(IsManualSpectrumGainEnabled));
        OnPropertyChanged(nameof(IsAutoSpectrumMaxGainEnabled));
        var settings = _encoderTuningSettings with { SpectrumGainMode = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnManualSpectrumGainDbChanged(int value)
    {
        OnPropertyChanged(nameof(ManualSpectrumGainLabel));
        var settings = _encoderTuningSettings with { ManualSpectrumGainDb = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnAutoSpectrumMaxGainDbChanged(int value)
    {
        OnPropertyChanged(nameof(AutoSpectrumMaxGainLabel));
        var settings = _encoderTuningSettings with { AutoSpectrumMaxGainDb = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnAudioInputDeviceIdChanged(string? value)
    {
        var settings = _encoderTuningSettings with { AudioInputDeviceId = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnAudioChannelChanged(int value)
    {
        value = Math.Clamp(value, 0, 1);
        if (value != AudioChannel)
        {
            AudioChannel = value;
            return;
        }
        var settings = _encoderTuningSettings with { AudioChannel = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
        OnPropertyChanged(nameof(IsLeftAudioChannelSelected));
        OnPropertyChanged(nameof(IsRightAudioChannelSelected));
    }

    public bool IsLeftAudioChannelSelected => AudioChannel == 0;
    public bool IsRightAudioChannelSelected => AudioChannel == 1;

    [RelayCommand]
    private void SelectLeftAudioChannel() => AudioChannel = 0;

    [RelayCommand]
    private void SelectRightAudioChannel() => AudioChannel = 1;

    internal void SetAvailableAudioChannels(int channels)
    {
        IsAudioChannelSelectionEnabled = channels > 1;
        OnPropertyChanged(nameof(IsAudioChannelSelectionEnabled));
    }

    partial void OnTuningOsdDurationSecondsChanged(int value)
    {
        if (value is < 1 or > 60)
            throw new ArgumentOutOfRangeException(nameof(value));
        var settings = _encoderTuningSettings with { TuningOsdDurationSeconds = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnSsbDetectionStartupDelaySecondsChanging(int value)
    {
        if (value is < 0 or > 10)
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    partial void OnSsbDetectionStartupDelaySecondsChanged(int value)
    {
        var settings = _encoderTuningSettings with { SsbDetectionStartupDelaySeconds = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnTransmitOsdEnabledChanged(bool value)
    {
        var settings = _encoderTuningSettings with { TransmitOsdEnabled = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnTransmitOsdPostTxMillisecondsChanged(int value)
    {
        if (value is < 0 or > 5000)
            throw new ArgumentOutOfRangeException(nameof(value));
        var settings = _encoderTuningSettings with { TransmitOsdPostTxMilliseconds = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnTransmitPeakHoldMillisecondsChanged(int value)
    {
        if (value is < 0 or > 5000)
            throw new ArgumentOutOfRangeException(nameof(value));
        var settings = _encoderTuningSettings with { TransmitPeakHoldMilliseconds = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnTransmitTimerEnabledChanged(bool value)
    {
        var settings = _encoderTuningSettings with { TransmitTimerEnabled = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnTransmitHiSwrBorderEnabledChanged(bool value)
    {
        var settings = _encoderTuningSettings with { TransmitHiSwrBorderEnabled = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnRfPassbandHighlightIntensityChanging(int value)
    {
        if (value is < 0 or > 100 || value % 5 != 0)
            throw new ArgumentOutOfRangeException(nameof(value));
    }

    partial void OnBandPanoramaWaterfallSpeedChanging(int value)
    {
        if (value is < 1 or > 40) throw new ArgumentOutOfRangeException(nameof(value));
    }

    partial void OnBandPanoramaWaterfallSpeedChanged(int value)
    {
        var settings = _encoderTuningSettings with { BandPanoramaWaterfallSpeed = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnTuningOverlayWaterfallSpeedChanging(int value)
    {
        if (value is < 1 or > 40) throw new ArgumentOutOfRangeException(nameof(value));
    }

    partial void OnTuningOverlayWaterfallSpeedChanged(int value)
    {
        var settings = _encoderTuningSettings with { TuningOverlayWaterfallSpeed = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    partial void OnRfPassbandHighlightIntensityChanged(int value)
    {
        OnPropertyChanged(nameof(RfPassbandHighlightIntensityLabel));
        var settings = _encoderTuningSettings with { RfPassbandHighlightIntensity = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
        UpdateCallsignSerial();
    }

    partial void OnRfPassbandBoundaryLinesEnabledChanged(bool value)
    {
        var settings = _encoderTuningSettings with { RfPassbandBoundaryLinesEnabled = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
        UpdateCallsignSerial();
    }

    partial void OnRfPassbandColorSchemeChanged(RfPassbandColorScheme value)
    {
        var settings = _encoderTuningSettings with { RfPassbandColorScheme = value };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    private void SaveTuningSpectrumSettings(EncoderTuningSettings settings)
    {
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            EncoderTuningSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save tuning spectrum settings: {exception}");
            EncoderTuningSettingsError = $"Nie można zapisać ustawień widma strojenia: {exception.Message}";
        }
    }

    [RelayCommand]
    private void SaveEncoderTuningSettings()
    {
        if (!int.TryParse(EncoderShiftStepHz, NumberStyles.None, CultureInfo.InvariantCulture, out var shift)
            || !int.TryParse(EncoderNormalStepHz, NumberStyles.None, CultureInfo.InvariantCulture, out var normal)
            || !int.TryParse(EncoderAltStepHz, NumberStyles.None, CultureInfo.InvariantCulture, out var alt)
            || !int.TryParse(EncoderControlStepHz, NumberStyles.None, CultureInfo.InvariantCulture, out var control)
            || !EncoderTuningSettingsStore.IsValid(_encoderTuningSettings with
            {
                NormalHz = normal,
                ControlHz = control,
                AltHz = alt,
                ShiftHz = shift,
                EncoderOverrideTimeoutSeconds = EncoderOverrideTimeoutSeconds
            }))
        {
            EncoderTuningSettingsError = "Podaj kroki strojenia od 1 do 100000 Hz.";
            return;
        }

        var settings = _encoderTuningSettings with
        {
            NormalHz = normal,
            ControlHz = control,
            AltHz = alt,
            ShiftHz = shift,
            EncoderOverrideTimeoutSeconds = EncoderOverrideTimeoutSeconds
        };
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            _encoderTuningSettings = settings;
            EncoderTuningSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save encoder tuning settings: {exception}");
            EncoderTuningSettingsError = $"Nie można zapisać ustawień strojenia enkodera: {exception.Message}";
        }
    }

    private bool AssignEncoderModifiers(EncoderAction action, EncoderModifiers modifiers)
    {
        if (modifiers == EncoderModifiers.None)
        {
            EncoderModifiersError = "Wybierz co najmniej jeden modyfikator.";
            return false;
        }
        if (modifiers == _tuningOsdShortcutModifiers || modifiers == PinOsdShortcut
            || modifiers == CancelFramesShortcut || modifiers == SendCallsignShortcut
            || modifiers == RemovePinnedFrequencyShortcut || modifiers == HudPinShortcut)
        {
            EncoderModifiersError = "Ta kombinacja jest używana przez skrót wyświetlania OSD.";
            return false;
        }
        return SaveEncoderModifiers(action, modifiers);
    }

    private bool AssignTuningOsdShortcut(EncoderModifiers modifiers)
    {
        if (modifiers != EncoderModifiers.None
            && (modifiers == PinOsdShortcut || modifiers == CancelFramesShortcut || modifiers == SendCallsignShortcut
                || modifiers == RemovePinnedFrequencyShortcut || modifiers == HudPinShortcut))
        {
            EncoderModifiersError = "Ta kombinacja jest już przypisana do innej funkcji.";
            return false;
        }
        if (modifiers != EncoderModifiers.None && HasEncoderModifierConflict(modifiers))
        {
            EncoderModifiersError = "Ta kombinacja jest już przypisana do funkcji enkodera.";
            return false;
        }

        var settings = _encoderTuningSettings with { TuningOsdShortcutModifiers = modifiers };
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            _encoderTuningSettings = settings;
            _tuningOsdShortcutModifiers = modifiers;
            OnPropertyChanged(nameof(TuningOsdShortcutModifiers));
            EncoderModifiersError = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save tuning OSD shortcut: {exception}");
            EncoderModifiersError = $"Nie można zapisać skrótu OSD: {exception.Message}";
            return false;
        }
    }

    private bool AssignPinOsdShortcut(EncoderModifiers shortcut)
    {
        if (shortcut != EncoderModifiers.None
            && (shortcut == _tuningOsdShortcutModifiers || shortcut == CancelFramesShortcut || shortcut == SendCallsignShortcut
                || shortcut == RemovePinnedFrequencyShortcut
                || shortcut == HudPinShortcut || HasEncoderModifierConflict(shortcut)))
        {
            EncoderModifiersError = "Ta kombinacja jest już przypisana do innej funkcji.";
            return false;
        }
        var settings = _encoderTuningSettings with { PinOsdShortcut = shortcut };
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            _encoderTuningSettings = settings;
            OnPropertyChanged(nameof(PinOsdShortcut));
            EncoderModifiersError = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save pin OSD shortcut: {exception}");
            EncoderModifiersError = $"Nie można zapisać skrótu OSD: {exception.Message}";
            return false;
        }
    }

    private bool AssignCancelFramesShortcut(EncoderModifiers shortcut)
    {
        if (shortcut != EncoderModifiers.None
            && (shortcut == _tuningOsdShortcutModifiers || shortcut == PinOsdShortcut || shortcut == SendCallsignShortcut
                || shortcut == RemovePinnedFrequencyShortcut
                || shortcut == HudPinShortcut || HasEncoderModifierConflict(shortcut)))
        {
            EncoderModifiersError = "Ta kombinacja jest już przypisana do innej funkcji.";
            return false;
        }
        var settings = _encoderTuningSettings with { CancelFramesShortcut = shortcut };
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            _encoderTuningSettings = settings;
            OnPropertyChanged(nameof(CancelFramesShortcut));
            EncoderModifiersError = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save frame-cancel shortcut: {exception}");
            EncoderModifiersError = $"Nie można zapisać skrótu anulowania ramek: {exception.Message}";
            return false;
        }
    }

    private bool AssignSendCallsignShortcut(EncoderModifiers shortcut)
    {
        if (shortcut != EncoderModifiers.None
            && (shortcut == _tuningOsdShortcutModifiers || shortcut == PinOsdShortcut
                || shortcut == CancelFramesShortcut || shortcut == RemovePinnedFrequencyShortcut
                || shortcut == HudPinShortcut || HasEncoderModifierConflict(shortcut)))
        {
            EncoderModifiersError = "Ta kombinacja jest już przypisana do innej funkcji.";
            return false;
        }

        var settings = _encoderTuningSettings with { SendCallsignShortcut = shortcut };
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            _encoderTuningSettings = settings;
            OnPropertyChanged(nameof(SendCallsignShortcut));
            EncoderModifiersError = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save callsign shortcut: {exception}");
            EncoderModifiersError = $"Nie można zapisać skrótu wysyłania znaku: {exception.Message}";
            return false;
        }
    }

    private bool AssignRemovePinnedFrequencyShortcut(EncoderModifiers shortcut)
    {
        if (shortcut != EncoderModifiers.None
            && (shortcut == _tuningOsdShortcutModifiers || shortcut == PinOsdShortcut
                || shortcut == CancelFramesShortcut || shortcut == SendCallsignShortcut
                || shortcut == HudPinShortcut || HasEncoderModifierConflict(shortcut)))
        {
            EncoderModifiersError = "Ta kombinacja jest już przypisana do innej funkcji.";
            return false;
        }
        var settings = _encoderTuningSettings with { RemovePinnedFrequencyShortcut = shortcut };
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            _encoderTuningSettings = settings;
            OnPropertyChanged(nameof(RemovePinnedFrequencyShortcut));
            EncoderModifiersError = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save remove-pinned-frequency shortcut: {exception}");
            EncoderModifiersError = $"Nie można zapisać skrótu usuwania przypiętej częstotliwości: {exception.Message}";
            return false;
        }
    }

    private bool AssignHudPinShortcut(EncoderModifiers shortcut)
    {
        if (shortcut != EncoderModifiers.None
            && (shortcut == _tuningOsdShortcutModifiers || shortcut == PinOsdShortcut
                || shortcut == CancelFramesShortcut || shortcut == SendCallsignShortcut
                || shortcut == RemovePinnedFrequencyShortcut || HasEncoderModifierConflict(shortcut)))
        {
            EncoderModifiersError = "Ta kombinacja jest już przypisana do innej funkcji.";
            return false;
        }
        var settings = _encoderTuningSettings with { HudPinShortcut = shortcut };
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            _encoderTuningSettings = settings;
            OnPropertyChanged(nameof(HudPinShortcut));
            EncoderModifiersError = string.Empty;
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save HUD pin shortcut: {exception}");
            EncoderModifiersError = $"Nie można zapisać skrótu przypinania OSD: {exception.Message}";
            return false;
        }
    }

    private bool HasEncoderModifierConflict(EncoderModifiers modifiers) =>
        modifiers != EncoderModifiers.None
        && (modifiers == _encoderTuningSettings.FastModifiers
            || modifiers == _encoderTuningSettings.SlowModifiers
            || modifiers == _encoderTuningSettings.FineModifiers
            || modifiers == _encoderTuningSettings.MainVolumeModifiers
            || modifiers == _encoderTuningSettings.SubVolumeModifiers
            || modifiers == _encoderTuningSettings.SsbSeekModifiers
            || modifiers == _encoderTuningSettings.BandSelectModifiers);

    private bool SaveEncoderModifiers(EncoderAction action, EncoderModifiers modifiers)
    {
        var settings = action switch
        {
            EncoderAction.Fast => _encoderTuningSettings with { FastModifiers = modifiers },
            EncoderAction.Slow => _encoderTuningSettings with { SlowModifiers = modifiers },
            EncoderAction.Fine => _encoderTuningSettings with { FineModifiers = modifiers },
            EncoderAction.MainVolume => _encoderTuningSettings with { MainVolumeModifiers = modifiers },
            EncoderAction.SubVolume => _encoderTuningSettings with { SubVolumeModifiers = modifiers },
            EncoderAction.BandSelect => _encoderTuningSettings with { BandSelectModifiers = modifiers },
            EncoderAction.SsbSeek => _encoderTuningSettings with { SsbSeekModifiers = modifiers },
            _ => throw new ArgumentOutOfRangeException(nameof(action))
        };
        if (!EncoderTuningSettingsStore.IsValid(settings))
        {
            EncoderModifiersError = "Ta kombinacja jest już przypisana do innej funkcji.";
            return false;
        }
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            _encoderTuningSettings = settings;
            EncoderModifiersError = string.Empty;
            if (IsEncoderAvailable) RefreshEncoderDial(IsGlobalKeyPressed);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save encoder modifier settings: {exception}");
            EncoderModifiersError = $"Nie można zapisać ustawień strojenia enkodera: {exception.Message}";
            return false;
        }
    }

    partial void OnCloseAfterPowerOffChanged(bool value)
    {
        try
        {
            _closeAfterPowerOffSettingsStore.Save(value);
            CloseAfterPowerOffSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save the close-after-power-off setting: {exception}");
            CloseAfterPowerOffSettingsError = $"Nie można zapisać ustawienia zamykania po wyłączeniu FTX-1: {exception.Message}";
        }
    }

    partial void OnIsAlwaysOnTopChanged(bool value)
    {
        var settings = _encoderTuningSettings with { IsAlwaysOnTop = value };
        _encoderTuningSettings = settings;
        try
        {
            _encoderTuningSettingsStore.Save(settings);
            EncoderTuningSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save the always-on-top setting: {exception}");
            EncoderTuningSettingsError = LanguageService.IsEnglish
                ? $"Unable to save the always-on-top setting: {exception.Message}"
                : $"Nie można zapisać ustawienia „Zawsze na wierzchu”: {exception.Message}";
        }
    }

    partial void OnIsLocalApiEnabledChanged(bool value)
    {
        _localApiSettings = _localApiSettings with { Enabled = value };
        SaveLocalApiSettingsToDisk();
        _ = ReconfigureLocalApiAsync();
    }

    [RelayCommand]
    private void SaveLocalApiConfiguration()
    {
        if (!int.TryParse(LocalApiPort?.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            LocalApiSettingsError = "Podaj poprawny port lokalnego API od 1 do 65535.";
            return;
        }

        _localApiSettings = _localApiSettings with { Port = port, Enabled = IsLocalApiEnabled };
        LocalApiPort = port.ToString(CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(LocalApiAddress));
        SaveLocalApiSettingsToDisk();
        _ = ReconfigureLocalApiAsync();
    }

    private void SaveLocalApiSettingsToDisk()
    {
        try
        {
            _localApiSettingsStore.Save(_localApiSettings);
            LocalApiSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save local radio API settings: {exception}");
            LocalApiSettingsError = $"Nie można zapisać ustawień lokalnego API: {exception.Message}";
        }
    }

    partial void OnIsOmniRigServerEnabledChanged(bool value)
    {
        OnPropertyChanged(nameof(CanToggleOmniRigServer));
        _radioCommandService.InvalidateFrequencyReservations();
        if (_updatingOmniRigHostState)
        {
            OmniRigStatus = value ? "Serwer aktywny" : "Serwer wyłączony";
            if (value) OmniRigSettingsError = string.Empty;
            return;
        }
        if (!OperatingSystem.IsWindows())
        {
            IsOmniRigServerEnabled = false;
            OmniRigSettingsError = "Serwer COM jest dostępny wyłącznie w systemie Windows.";
            return;
        }
        if (OmniRigServerActivationRequested is null)
        {
            IsOmniRigServerEnabled = false;
            OmniRigSettingsError = "Nie można uruchomić cyklu życia hosta COM.";
            return;
        }
        OmniRigServerActivationRequested.Invoke(value);
    }

    partial void OnOmniRigAutomaticStartupChanged(bool value) => SaveOmniRigConfiguration();
    partial void OnStartMinimizedToSystemTrayChanged(bool value) => SaveOmniRigConfiguration();
    partial void OnCloseToSystemTrayChanged(bool value) => SaveOmniRigConfiguration();
    partial void OnMinimizeToSystemTrayChanged(bool value) => SaveOmniRigConfiguration();
    partial void OnArbitrationEnabledChanged(bool value)
    {
        _radioCommandService.InvalidateFrequencyReservations();
        _radioCommandArbiter.ArbitrationEnabled = value;
        SaveArbitrationSettings();
    }
    partial void OnArbitrationCatPttWatchdogSecondsChanged(int value)
    {
        if (value is < 10 or > 900)
        {
            ArbitrationSettingsError = "Watchdog CAT PTT musi mieć wartość od 10 do 900 sekund.";
            ArbitrationCatPttWatchdogSeconds = Math.Clamp(value, 10, 900);
            return;
        }
        SaveArbitrationSettings();
    }
    partial void OnOmniRigRig1ProfileIndexChanged(int value) => SaveOmniRigConfiguration();
    partial void OnOmniRigRig2ProfileIndexChanged(int value) => SaveOmniRigConfiguration();

    [RelayCommand]
    private void SaveOmniRigConfiguration()
    {
        _omniRigSettings = new OmniRigSettings(
            IsOmniRigServerEnabled,
            OmniRigAutomaticStartup,
            StartMinimizedToSystemTray,
            MinimizeToSystemTray,
            (OmniRigRigProfile)Math.Clamp(OmniRigRig1ProfileIndex, 0, 3),
            (OmniRigRigProfile)Math.Clamp(OmniRigRig2ProfileIndex, 0, 3),
            _omniRigSettings.RegistrationBackupPath,
            CloseToSystemTray);
        try
        {
            _omniRigSettingsStore.Save(_omniRigSettings);
            OmniRigSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save OmniRig server settings: {exception}");
            OmniRigSettingsError = $"Nie można zapisać ustawień OmniRig: {exception.Message}";
        }
    }

    private void SaveArbitrationSettings()
    {
        _arbitrationSettings = _arbitrationSettings with
        {
            Enabled = ArbitrationEnabled,
            CatPttWatchdogSeconds = ArbitrationCatPttWatchdogSeconds
        };
        try
        {
            _arbitrationSettingsStore.Save(_arbitrationSettings);
            ArbitrationSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or JsonException)
        {
            Trace.TraceError($"Unable to save arbitration settings: {exception}");
            ArbitrationSettingsError = $"Nie można zapisać ustawień arbitrażu: {exception.Message}";
        }
    }

    [RelayCommand]
    private void InstallOmniRigServer()
    {
        if (IsOmniRigServerEnabled)
            OmniRigServerActivationRequested?.Invoke(true);
        else
            IsOmniRigServerEnabled = true;
    }

    [RelayCommand]
    private void RestoreOmniRigRegistration()
    {
        if (IsOmniRigServerEnabled)
            IsOmniRigServerEnabled = false;
        else
            OmniRigServerActivationRequested?.Invoke(false);
    }

    internal void ReportOmniRigRegistrationStatus(string message) => OmniRigRegistrationStatus = message;

    internal void ReportOmniRigToggleError(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            OmniRigSettingsError = string.Empty;
            return;
        }
        Trace.TraceError($"Unable to change OmniRig server state: {message}");
        OmniRigSettingsError = message;
    }

    private async Task ReconfigureLocalApiAsync()
    {
        var generation = Interlocked.Increment(ref _localApiRetryGeneration);
        _localApiRetry.Cancel();
        await _localApiLifecycle.WaitAsync();
        try
        {
            var previousServer = _localApiServer;
            _localApiServer = null;
            if (previousServer is not null)
            {
                previousServer.ClientCountChanged -= OnLocalApiClientCountChanged;
                await previousServer.StopAsync();
            }

            LocalApiClientCount = 0;
            if (_isDisposed || !_localApiSettings.Enabled)
            {
                LocalApiStatus = "Serwer wyłączony";
                return;
            }

            LocalApiStatus = "Uruchamianie serwera";
            var server = new LocalWebSocketServer(_radioApiController!, _localApiSettings.Port);
            server.ClientCountChanged += OnLocalApiClientCountChanged;
            try
            {
                server.Start();
                _localApiServer = server;
                LocalApiStatus = "Serwer uruchomiony";
                LocalApiSettingsError = string.Empty;
            }
            catch (Exception exception) when (exception is HttpListenerException or IOException
                or UnauthorizedAccessException or InvalidOperationException or PlatformNotSupportedException)
            {
                server.ClientCountChanged -= OnLocalApiClientCountChanged;
                await server.StopAsync();
                if (_localApiLastStartWarning == 0
                    || Stopwatch.GetElapsedTime(_localApiLastStartWarning) >= TimeSpan.FromSeconds(30))
                {
                    Trace.TraceError($"Unable to start local radio API at {server.Address}: {exception}");
                    _localApiLastStartWarning = Stopwatch.GetTimestamp();
                }
                LocalApiStatus = "Błąd serwera";
                LocalApiSettingsError = $"Nie można uruchomić lokalnego API: {exception.Message}";
                if (exception is HttpListenerException && !_isDisposed && _localApiSettings.Enabled
                    && generation == Volatile.Read(ref _localApiRetryGeneration))
                {
                    _localApiRetry.Schedule(cancellation => Dispatcher.UIThread.Post(() =>
                    {
                        if (!cancellation.IsCancellationRequested && !_isDisposed
                            && generation == Volatile.Read(ref _localApiRetryGeneration))
                            _ = ReconfigureLocalApiAsync();
                    }));
                }
            }
        }
        finally
        {
            _localApiLifecycle.Release();
        }
    }

    private void OnLocalApiClientCountChanged(int count)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed)
            {
                LocalApiClientCount = count;
            }
        });
    }

    [RelayCommand]
    private void SaveLog4OmSettings()
    {
        var host = (Log4OmHost ?? string.Empty).Trim();
        var portText = (Log4OmPort ?? string.Empty).Trim();
        var receivePortText = (Log4OmReceivePort ?? string.Empty).Trim();
        if (!int.TryParse(receivePortText, NumberStyles.None, CultureInfo.InvariantCulture, out var receivePort)
            || receivePort is < 1 or > 65535)
        {
            Log4OmSettingsError = "Podaj poprawny port odbierania UDP od 1 do 65535.";
            return;
        }
        if (!int.TryParse((Log4OmDisplayTimeout ?? string.Empty).Trim(), NumberStyles.None,
                CultureInfo.InvariantCulture, out var displayTimeout)
            || displayTimeout is < 1 or > Log4OmSettingsStore.MaximumDisplayTimeoutSeconds)
        {
            Log4OmSettingsError = "Podaj czas wyświetlania Log4OM 2 od 1 do 86400 sekund.";
            return;
        }
        var port = 0;
        if (host.Length != 0 || portText.Length != 0)
        {
            if (host.Length == 0
                || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out port)
                || port is < 1 or > 65535
                || !Log4OmSettingsStore.IsValid(new Log4OmSettings(host, port)))
            {
                Log4OmSettingsError = "Podaj poprawny host i port od 1 do 65535 albo pozostaw oba pola puste.";
                return;
            }
        }

        var settings = new Log4OmSettings(host, port, receivePort, Log4OmReceiveEnabled, displayTimeout);
        try
        {
            _log4OmSettingsStore.Save(settings);
            _savedLog4OmSettings = settings;
            Log4OmHost = host;
            Log4OmPort = port == 0 ? string.Empty : port.ToString(CultureInfo.InvariantCulture);
            Log4OmReceivePort = receivePort.ToString(CultureInfo.InvariantCulture);
            Log4OmDisplayTimeout = displayTimeout.ToString(CultureInfo.InvariantCulture);
            Log4OmSettingsError = string.Empty;
            ApplyLog4OmReceiver();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save Log4OM settings: {exception}");
            Log4OmSettingsError = $"Nie można zapisać ustawień Log4OM 2: {exception.Message}";
        }
    }

    public Task SendCallsignToLog4OmAsync(string callsign)
    {
        if (_savedLog4OmSettings is not { Port: > 0 } settings)
        {
            throw new InvalidOperationException("Log4OM host and port are not configured.");
        }

        return Log4OmRemoteControl.SetCallsignAsync(settings, callsign);
    }

    public void SetCatLogFolder(string? folder)
    {
        try
        {
            if (folder is not null && !Path.IsPathFullyQualified(folder))
            {
                throw new ArgumentException("Folder musi mieć pełną ścieżkę.");
            }
            _catLogSettingsStore.Save(folder);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            _cat.Diagnostics.Record("continuous_log_folder.save_failed", reason: exception.Message, critical: true);
            CatLogFileError = $"Nie można zapisać ustawienia folderu logów CAT: {exception.Message}";
            return;
        }

        _cat.SetContinuousLogFolder(folder);
        _catLogFolder = folder;
        CatLogFileError = string.Empty;
        if (folder is not null)
        {
            ValidateCatLogFolder(folder);
        }

        OnPropertyChanged(nameof(CatLogFolder));
        OnPropertyChanged(nameof(HasCatLogFolder));
        OnPropertyChanged(nameof(IsCatLogFolderUnset));
    }

    private void ValidateCatLogFolder(string directory)
    {
        try
        {
            if (!Directory.Exists(directory))
                throw new DirectoryNotFoundException($"Folder logów CAT nie istnieje lub jest niedostępny: {directory}");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException or ArgumentException or NotSupportedException)
        {
            _cat.Diagnostics.Record("continuous_log_folder.unavailable", reason: exception.Message, critical: true);
            CatLogFileError = $"Nie można utworzyć pliku logu CAT: {exception.Message}";
        }
    }

    [RelayCommand]
    private void ToggleMainVolumeMute() => ToggleVolumeMute(isMainVfo: true);

    [RelayCommand]
    private void ToggleSubVolumeMute() => ToggleVolumeMute(isMainVfo: false);

    private void ToggleVolumeMute(bool isMainVfo)
    {
        if (!IsConnected)
        {
            return;
        }

        var currentLevel = isMainVfo ? MainVolumeLevel : SubVolumeLevel;
        var previousLevel = isMainVfo ? _mainVolumeBeforeMute : _subVolumeBeforeMute;
        var isMuted = isMainVfo ? IsMainVolumeMuted : IsSubVolumeMuted;

        if (isMuted)
        {
            if (previousLevel <= 0)
            {
                return;
            }

            if (isMainVfo)
            {
                IsMainVolumeMuted = false;
                SetVolumeLevelFromUser(0, previousLevel);
            }
            else
            {
                IsSubVolumeMuted = false;
                SetVolumeLevelFromUser(1, previousLevel);
            }

            return;
        }

        if (currentLevel > 0)
        {
            if (isMainVfo)
            {
                _mainVolumeBeforeMute = currentLevel;
                IsMainVolumeMuted = true;
                SetVolumeLevelFromUser(0, 0);
            }
            else
            {
                _subVolumeBeforeMute = currentLevel;
                IsSubVolumeMuted = true;
                SetVolumeLevelFromUser(1, 0);
            }
        }
    }

    public void SetVolumeLevelFromUser(int vfo, double level)
    {
        if (vfo is not (0 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(vfo), "VFO must be 0 (MAIN) or 1 (SUB).");
        }

        if (!IsConnected)
        {
            return;
        }

        var normalizedLevel = Math.Clamp(level, 0, 255);
        var currentLevel = vfo == 0 ? MainVolumeLevel : SubVolumeLevel;
        if (currentLevel == normalizedLevel)
        {
            return;
        }

        if (vfo == 0)
        {
            MainVolumeLevel = normalizedLevel;
        }
        else
        {
            SubVolumeLevel = normalizedLevel;
        }

        SendAudioGain(vfo, normalizedLevel);
    }

    [RelayCommand(CanExecute = nameof(CanToggleConnection), AllowConcurrentExecutions = true)]
    private async Task ToggleConnectionAsync()
    {
        if (IsConnecting && !_isDisconnecting)
        {
            _autoConnectSuspended = true;
            StopAutomaticConnection();
            _connectCancellation?.Cancel();
            if (_connectCompletion is { } completion)
                await completion.Task;
            return;
        }
        if (IsConnected)
        {
            _autoConnectSuspended = true;
            StopAutomaticConnection();
            await BeginDisconnectAsync(userInitiated: true);
            return;
        }

        _autoConnectSuspended = false;
        if (SelectedComPort is null && AutoConnectRadio)
        {
            await TryConnectOnStartupAsync();
            return;
        }
        await ConnectAsync();
        StartAutomaticConnection();
    }

    [RelayCommand(CanExecute = nameof(CanPowerOffRadio))]
    private async Task PowerOffRadioAsync()
    {
        if (!CanPowerOffRadio)
        {
            return;
        }

        _powerOffRequested = true;
        if (await BeginDisconnectAsync(userInitiated: true) && CloseAfterPowerOff)
        {
            CloseRequested?.Invoke();
        }
    }

    [RelayCommand(CanExecute = nameof(CanPowerOffRadio))]
    private async Task PowerOffRadioAndWaitAsync()
    {
        if (!CanPowerOffRadio)
            return;

        _powerOffRequested = true;
        if (await BeginDisconnectAsync(userInitiated: true))
        {
            _autoConnectSuspended = false;
            ConnectionStatus = "OCZEKIWANIE NA RADIO";
            if (AutoConnectRadio)
            {
                _autoConnectStarted = true;
                StartAutomaticConnection();
            }
        }
    }

    public event Action? CloseRequested;

    private Task<bool> BeginDisconnectAsync(bool userInitiated = false)
    {
        _callsignSerial.SetSuspended(true);
        if (userInitiated)
        {
            _autoConnectSuspended = true;
            StopAutomaticConnection();
        }
        if (_disconnectTask is not null)
        {
            return _disconnectTask;
        }

        _catDisconnectWasUserInitiated = userInitiated;
        _isDisconnecting = true;
        OnPropertyChanged(nameof(IsCatDisconnecting));
        IsConnecting = true;
        _disconnectTask = DisconnectAsync();
        return _disconnectTask;
    }

    private async Task<bool> DisconnectAsync()
    {
        var disconnectErrors = new List<string>();
        var powerOffSent = false;
        try
        {
            try
            {
                CancelFrequencyRefresh();
                if (!await Task.Run(_radioSession.ReleaseCatPttForDisconnect))
                    throw new InvalidOperationException("CAT PTT could not be released before disconnect.");
            }
            catch (Exception exception)
            {
                _cat.Diagnostics.Record("operation.shutdown_error", reason: exception.Message, critical: true);
                disconnectErrors.Add(exception.Message);
            }

            try
            {
                _radioSession.Cancel();
                await StopConfirmationMonitorAsync();
                await _catOperation.WaitAsync();
                _catOperation.Release();
            }
            catch (Exception exception)
            {
                _cat.Diagnostics.Record("operation.shutdown_error", reason: exception.Message, critical: true);
                disconnectErrors.Add(exception.Message);
            }

            _radioSession.End();
            _cat.AutoInformationReceived -= OnAutoInformationReceived;
            _cat.TransmitMeterReceived -= OnTransmitMeterReceived;
            _cat.AutoInformationError -= OnAutoInformationError;
            if (_powerOffRequested && disconnectErrors.Count == 0)
            {
                try
                {
                    await Task.Run(_cat.PowerOff);
                    powerOffSent = true;
                    _callsignSerial.SetSuspended(true);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                    or InvalidOperationException or TimeoutException or System.ComponentModel.Win32Exception)
                {
                    Trace.TraceError($"Unable to send the FTX-1 power-off command: {exception}");
                    disconnectErrors.Add(exception.Message);
                }
            }
            try
            {
                var disconnectReason = _catDisconnectWasUserInitiated
                    ? "user initiated"
                    : _catTimeoutMessage is not null
                        ? _catTimeoutMessage
                        : "application disconnect";
                await Task.Run(() => _cat.Disconnect(disconnectReason));
            }
            catch (Exception exception) when (powerOffSent && exception is (IOException or UnauthorizedAccessException
                or InvalidOperationException or System.ComponentModel.Win32Exception))
            {
                _cat.Diagnostics.Record("connection.disconnected",
                    reason: $"CAT port closed after the power-off command: {exception.Message}");
            }
            catch (Exception exception)
            {
                _cat.Diagnostics.Record("transport.error", reason: $"Unable to close the CAT port: {exception.Message}", critical: true);
                disconnectErrors.Add(exception.Message);
            }

            _cat.CatFrameLogged -= OnCatFrameLogged;
            ClearRadioReadings();
            IsConnected = false;
            var portsScanned = await RefreshInitialComPortsAsync();
            var radioAbsent = portsScanned && AvailableComPorts.Count == 0;
            if (_hadCatConnection && !_catDisconnectWasUserInitiated && !radioAbsent)
            {
                _catDisconnectAlertActive = true;
                RefreshDisplayAlarm();
            }
            if (radioAbsent)
            {
                _catDisconnectAlertActive = false;
                if (_catErrorAlertActive)
                    SetStatusMessage(string.Empty, isError: false);
                RefreshDisplayAlarm();
                SetCatTimeoutMessage(null);
                ConnectionStatus = "OCZEKIWANIE NA RADIO";
                if (disconnectErrors.Count > 0)
                    SetStatusError((_powerOffRequested
                        ? "Nie udało się wyłączyć FTX-1: "
                        : "Nie udało się prawidłowo rozłączyć: ") + string.Join(" ", disconnectErrors));
            }
            else if (_catTimeoutMessage is not null)
            {
                ConnectionStatus = "BŁĄD CAT";
                if (disconnectErrors.Count > 0)
                {
                    SetCatTimeoutMessage($"{_catTimeoutMessage} Błąd zamykania portu: {string.Join(" ", disconnectErrors)}");
                }
            }
            else
            {
                ConnectionStatus = _hadCatConnection && !_catDisconnectWasUserInitiated
                    ? "BŁĄD CAT" : "NIEPOŁĄCZONY";
                SetStatusMessage(disconnectErrors.Count == 0
                    ? powerOffSent ? "Wysłano polecenie wyłączenia FTX-1." : string.Empty
                    : _powerOffRequested
                        ? $"Nie udało się wyłączyć FTX-1: {string.Join(" ", disconnectErrors)}"
                        : $"Nie udało się prawidłowo rozłączyć: {string.Join(" ", disconnectErrors)}",
                    isError: disconnectErrors.Count > 0);
            }
            if (_preferredCatPortPending)
            {
                _preferredCatPortPending = false;
                SelectPreferredCatPort();
            }
            return powerOffSent && disconnectErrors.Count == 0 && _catTimeoutMessage is null;
        }
        finally
        {
            _powerOffRequested = false;
            _isDisconnecting = false;
            OnPropertyChanged(nameof(IsCatDisconnecting));
            IsConnecting = false;
            if (_catDisconnectAlertActive)
                StartAutomaticConnection();
        }
    }

    private void SetCatTimeoutMessage(string? message)
    {
        if (_catTimeoutMessage != message || message is null)
        {
            _isCatTimeoutMessageDismissed = false;
        }
        _catTimeoutMessage = message;
        OnPropertyChanged(nameof(StatusMessage));
        OnPropertyChanged(nameof(StatusMessageBrush));
        OnPropertyChanged(nameof(CanDismissStatusError));
    }

    private async Task DiagnoseCatConnectionAsync(CancellationToken operationCancellation)
    {
        if (_catDiagnosticRunning)
        {
            return;
        }

        _catDiagnosticRunning = true;
        _cat.Diagnostics.Record("recovery.diagnostic_started", expectedResponse: "ID0840",
            reason: "Three consecutive CAT query timeouts; queued a controlled radio identification query.",
            critical: true);
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(1), operationCancellation);
            if (!_isDisposed && IsConnected && !operationCancellation.IsCancellationRequested)
            {
                await RunCatAsync(_cat.VerifyRadioIdentification, operationCancellation);
                _cat.Diagnostics.Record("recovery.diagnostic_succeeded", frame: "ID0840;",
                    expectedResponse: "ID0840", matchResult: "matched");
                SetStatusMessage("Połączenie CAT zostało potwierdzone po ponownym testowym zapytaniu.", isError: false);
                return;
            }
        }
        catch (TimeoutException)
        {
            _cat.Diagnostics.Record("recovery.failed", expectedResponse: "ID0840",
                reason: "The controlled radio identification query timed out.", critical: true);
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(5), operationCancellation);
            }
            catch (OperationCanceledException) when (operationCancellation.IsCancellationRequested)
            {
                return;
            }
            var snapshot = _cat.GetCommunicationSnapshot();
            var silentSince = snapshot.LastValidMessageUtc == default
                ? TimeSpan.MaxValue
                : DateTimeOffset.UtcNow - snapshot.LastValidMessageUtc;
            if (!_cat.IsPortOpen || snapshot.ConsecutiveTimeoutCount >= 3 && silentSince >= TimeSpan.FromSeconds(5))
            {
                SetCatTimeoutMessage("Utracono połączenie z radiem: wielokrotne timeouty CAT i brak poprawnych komunikatów.");
                await BeginDisconnectAsync();
            }
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException)
        {
            _cat.Diagnostics.Record("recovery.failed", expectedResponse: "ID0840",
                reason: $"The controlled diagnostic query failed: {exception.Message}", critical: true);
            if (!_cat.IsPortOpen)
            {
                SetCatTimeoutMessage($"Utracono połączenie z radiem: {_cat.GetCommunicationSnapshot().PortErrorCount} błędów portu szeregowego.");
                await BeginDisconnectAsync();
            }
        }
        catch (OperationCanceledException) when (operationCancellation.IsCancellationRequested) { }
        finally
        {
            _catDiagnosticRunning = false;
        }
    }

    public async Task TryConnectOnStartupAsync()
    {
        _autoConnectStarted = true;
        if (!AutoConnectRadio || _autoConnectSuspended || IsConnected || IsConnecting || _isDisposed)
        {
            return;
        }

        if (!await RefreshInitialComPortsAsync())
        {
            StartAutomaticConnection();
            return;
        }
        if (!AutoConnectRadio || _autoConnectSuspended || _isDisposed || IsConnected || IsConnecting)
            return;
        if (SelectedComPort is not null)
        {
            await ConnectAsync(retryOnStartup: true);
        }
        if (!IsConnected && !_isDisposed && AutoConnectRadio && !_autoConnectSuspended)
            ConnectionStatus = AvailableComPorts.Count == 0 ? "OCZEKIWANIE NA RADIO"
                : _hadCatConnection ? "BŁĄD CAT" : ConnectionStatus;
        StartAutomaticConnection();
    }

    private void StartAutomaticConnection()
    {
        var shouldRetry = AutoConnectRadio && !_autoConnectSuspended;
        if (!_autoConnectStarted || (!shouldRetry && !_catDisconnectAlertActive) || _isDisposed
            || _autoConnectTask is { IsCompleted: false } && _autoConnectCancellation is { IsCancellationRequested: false })
            return;

        var cancellation = new CancellationTokenSource();
        _autoConnectCancellation = cancellation;
        _autoConnectTask = MonitorAutomaticConnectionAsync(cancellation);
    }

    private void StopAutomaticConnection()
    {
        _autoConnectCancellation?.Cancel();
        if (_automaticConnectionAttempt)
            _connectCancellation?.Cancel();
    }

    private async Task MonitorAutomaticConnectionAsync(CancellationTokenSource cancellation)
    {
        try
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(3), cancellation.Token);
                if (_isDisposed || ((!AutoConnectRadio || _autoConnectSuspended) && !_catDisconnectAlertActive))
                    break;
                if (IsConnecting)
                    continue;
                if (IsConnected)
                {
                    if (!AutoConnectRadio || _autoConnectSuspended)
                        break;
                    var snapshot = _cat.GetCommunicationSnapshot();
                    if (!_cat.IsPortOpen)
                    {
                        SetCatTimeoutMessage("Utracono połączenie z radiem: port CAT jest niedostępny.");
                        await BeginDisconnectAsync();
                    }
                    else if (snapshot.LastValidMessageUtc != default
                        && DateTimeOffset.UtcNow - snapshot.LastValidMessageUtc >= TimeSpan.FromSeconds(10))
                    {
                        try
                        {
                            await RunCatAsync(_cat.VerifyRadioIdentification, cancellation.Token);
                        }
                        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { break; }
                        catch (OperationCanceledException) when (_isDisposed || _isDisconnecting || !IsConnected) { }
                        catch (Exception exception) when (exception is IOException or TimeoutException
                            or InvalidOperationException or UnauthorizedAccessException or InvalidDataException
                            or System.ComponentModel.Win32Exception or UnsupportedRadioException)
                        {
                            if ((!_cat.IsPortOpen || exception is UnsupportedRadioException) && IsConnected)
                            {
                                SetCatTimeoutMessage($"Utracono połączenie z radiem: {exception.Message}");
                                await BeginDisconnectAsync();
                            }
                        }
                    }
                    continue;
                }
                if (!await RefreshInitialComPortsAsync())
                    continue;
                cancellation.Token.ThrowIfCancellationRequested();
                if (SelectedComPort is not null && AutoConnectRadio && !_autoConnectSuspended)
                    await ConnectAsync(retryOnStartup: true);
                if (!IsConnected && !IsConnecting)
                {
                    if (AvailableComPorts.Count == 0)
                    {
                        _catDisconnectAlertActive = false;
                        if (_catErrorAlertActive)
                            SetStatusMessage(string.Empty, isError: false);
                        RefreshDisplayAlarm();
                        SetCatTimeoutMessage(null);
                        ConnectionStatus = "OCZEKIWANIE NA RADIO";
                    }
                    else if (_hadCatConnection || SelectedComPort is not null)
                        ConnectionStatus = "BŁĄD CAT";
                }
            }
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        finally
        {
            if (ReferenceEquals(_autoConnectCancellation, cancellation))
                _autoConnectCancellation = null;
            cancellation.Dispose();
        }
    }

    private void RefreshInitialComPorts()
    {
        RefreshComPorts(preferConfiguredPort: true);
    }

    private async Task<bool> RefreshInitialComPortsAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            RefreshInitialComPorts();
            return false;
        }
        try
        {
            var ports = await Task.Run(_scanComPorts);
            if (!_isDisposed)
                ApplyScannedComPorts(ports, preferConfiguredPort: true);
            return !_isDisposed;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException
            or PlatformNotSupportedException or System.ComponentModel.Win32Exception)
        {
            ReportComPortScanError(exception);
            return false;
        }
    }

    public void RefreshComPorts() => RefreshComPorts(preferConfiguredPort: false);

    private void RefreshComPorts(bool preferConfiguredPort)
    {
        var previouslySelectedPort = SelectedComPort?.PortName;
        if (!OperatingSystem.IsWindows())
        {
            AvailableComPorts.Clear();
            SelectedComPort = null;
            SetStatusError("Skanowanie portów CAT jest dostępne tylko w systemie Windows.");
            return;
        }

        try
        {
            ApplyScannedComPorts(_scanComPorts(), preferConfiguredPort, previouslySelectedPort);
        }

        catch (Exception exception) when (
            exception is IOException
                or UnauthorizedAccessException
                or SecurityException
                or PlatformNotSupportedException
                or System.ComponentModel.Win32Exception)
        {
            ReportComPortScanError(exception);
        }
    }

    private void ApplyScannedComPorts(IReadOnlyList<ComPortOption> scannedPorts, bool preferConfiguredPort,
        string? previouslySelectedPort = null)
    {
        AvailableComPorts.Clear();
        foreach (var port in scannedPorts)
            AvailableComPorts.Add(port);
        var previous = preferConfiguredPort ? null : AvailableComPorts.FirstOrDefault(port =>
            string.Equals(port.PortName, previouslySelectedPort, StringComparison.OrdinalIgnoreCase));
        if (previous is not null)
            SelectedComPort = previous;
        else
            SelectPreferredCatPort();
        if (!IsConnected && !IsConnecting && AvailableComPorts.Count == 0)
        {
            var hadCatError = _catDisconnectAlertActive || _catErrorAlertActive || _catTimeoutMessage is not null;
            _catDisconnectAlertActive = false;
            if (_catErrorAlertActive)
                SetStatusMessage(string.Empty, isError: false);
            if (_catTimeoutMessage is not null)
                SetCatTimeoutMessage(null);
            if (hadCatError)
                RefreshDisplayAlarm();
            ConnectionStatus = "OCZEKIWANIE NA RADIO";
        }
    }

    private void ReportComPortScanError(Exception exception)
    {
        Trace.TraceError($"Unable to scan CAT COM ports: {exception}");
        AvailableComPorts.Clear();
        SelectedComPort = null;
        SetStatusError($"Nie udało się zeskanować portów COM: {exception.Message}");
    }

    private void SelectPreferredCatPort()
    {
        var candidates = AvailableComPorts.Where(port => port.IsStandard == (PreferredCatPortIndex == 1)).ToArray();
        SelectedComPort = candidates.Length == 1 ? candidates[0] : null;
        if (AvailableComPorts.Count == 0)
        {
            if (_statusMessage is "Nie wykryto preferowanego portu CAT Standard."
                or "Nie wykryto preferowanego portu CAT Enhanced."
                or "Wykryto kilka pasujących portów CAT. Wybierz port ręcznie.")
                SetStatusMessage(string.Empty, isError: false);
        }
        else if (SelectedComPort is null)
            SetStatusError(candidates.Length > 1
                ? "Wykryto kilka pasujących portów CAT. Wybierz port ręcznie."
                : PreferredCatPortIndex == 1
                ? "Nie wykryto preferowanego portu CAT Standard."
                : "Nie wykryto preferowanego portu CAT Enhanced.");
        else if (_statusMessage is "Nie wykryto preferowanego portu CAT Standard."
                 or "Nie wykryto preferowanego portu CAT Enhanced."
                 or "Wykryto kilka pasujących portów CAT. Wybierz port ręcznie.")
            SetStatusMessage(string.Empty, isError: false);
    }

    private void SaveConnectionPreferences()
    {
        var settings = (_savedConnectionSettings ?? new ConnectionSettings()) with
        {
            AutoConnect = AutoConnectRadio,
            PreferStandardPort = PreferredCatPortIndex == 1
        };
        try
        {
            _connectionSettingsStore.Save(settings);
            _savedConnectionSettings = settings;
            ConnectionSettingsError = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save connection settings: {exception}");
            ConnectionSettingsError = $"Nie można zapisać ustawień połączenia: {exception.Message}";
        }
    }

    private async Task ConnectAsync(bool retryOnStartup = false)
    {
        if (_isDisposed || IsConnecting)
            return;
        if (SelectedComPort is not ComPortOption selectedComPort)
        {
            StatusMessage = "Wybierz wykryty port COM Silicon Labs.";
            return;
        }

        _disconnectTask = null;
        using var connectCancellation = new CancellationTokenSource();
        _connectCancellation = connectCancellation;
        _connectCompletion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _automaticConnectionAttempt = retryOnStartup;
        var cancellationToken = connectCancellation.Token;
        SetCatTimeoutMessage(null);
        IsConnecting = true;
        try
        {
            if (retryOnStartup)
            {
                await Task.Delay(500, cancellationToken);
            }

            {
                ConnectionStatus = "ŁĄCZENIE";
                StatusMessage = string.Empty;
                _cat.Diagnostics.Record("connection.attempt",
                    reason: retryOnStartup ? "Automatic connection attempt." : "Manual connection attempt.");
                _cat.CatFrameLogged -= OnCatFrameLogged;
                _cat.CatFrameLogged += OnCatFrameLogged;

                try
                {
                    var portName = selectedComPort.PortName;
                    var baudRate = int.Parse(SelectedBaudRate);
                    using var diagnosticOperation = _cat.Diagnostics.BeginOperation(
                        "ConnectAsync", 0, DateTimeOffset.UtcNow, 0);
                    await Task.Run(() => _cat.Connect(portName, baudRate), cancellationToken);
                    await WaitForRadioReadinessAsync(cancellationToken);
                    cancellationToken.ThrowIfCancellationRequested();
                    _radioSession.Begin();
                    var connectionReadings = await Task.Run(() =>
                    {
                        var rejectedReadRetries = new List<Action<CancellationTokenSource>>();
                        void DeferRejectedRead<T>(string parameter, long rejectedAt, Func<T> read,
                            Func<bool> isUnknown, Action<T> apply, Action<Exception> reportFailure)
                        {
                            rejectedReadRetries.Add(connection => ScheduleInitialCatReadRetry(
                                connection, rejectedAt, parameter, read, isUnknown, apply, reportFailure));
                        }

                        var meters = _cat.ReadMeters();
                        cancellationToken.ThrowIfCancellationRequested();
                        var readings = _cat.ReadRadioState();
                        if (readings.MainFrequencyHz <= 0 || readings.SubFrequencyHz <= 0)
                            throw new InvalidDataException("Częstotliwości VFO radia nie są zainicjalizowane.");
                        cancellationToken.ThrowIfCancellationRequested();
                        var transmitVfo = _cat.ReadTransmitVfo();
                        cancellationToken.ThrowIfCancellationRequested();
                        var vfoModes = _cat.ReadVfoModes();
                        cancellationToken.ThrowIfCancellationRequested();
                        var vfoMemoryModes = _cat.ReadVfoMemoryModes();
                        cancellationToken.ThrowIfCancellationRequested();
                        var audioGains = _cat.ReadAudioGains();
                        cancellationToken.ThrowIfCancellationRequested();
                        bool? isPeakMeterDetector = null;
                        string? meterDetectorError = null;
                        var meterDetectorRejectedAt = (long?)null;
                        (int Watts, Dictionary<int, int> Limits, string? Warning)? rfPowerSettings = null;
                        string? rfPowerError = null;
                        var rfPowerRejectedAt = (long?)null;
                        int? funcKnobCode = null;
                        string? funcKnobError = null;
                        var funcKnobRejectedAt = (long?)null;
                        int? tuningSpeedCode = null;
                        string? tuningSpeedError = null;
                        var tuningSpeedRejectedAt = (long?)null;
                        ReceiverFilterCatState? mainFilterState = null;
                        ReceiverFilterCatState? subFilterState = null;
                        var mainFilterRejectedAt = (long?)null;
                        var subFilterRejectedAt = (long?)null;
                        int? microphoneGainLevel = null;
                        string? microphoneGainError = null;
                        var microphoneGainRejectedAt = (long?)null;
                        try
                        {
                            isPeakMeterDetector = _cat.ReadPeakMeterDetector(classifyRejected: true);
                        }
                        catch (CatCommandRejectedException)
                        {
                            meterDetectorRejectedAt = Stopwatch.GetTimestamp();
                        }
                        catch (Exception exception) when (exception is InvalidDataException)
                        {
                            meterDetectorError = exception.Message;
                        }
                        cancellationToken.ThrowIfCancellationRequested();

                        try
                        {
                            rfPowerSettings = _cat.ReadRfPowerSettings(classifyRejected: true);
                        }
                        catch (CatCommandRejectedException)
                        {
                            rfPowerRejectedAt = Stopwatch.GetTimestamp();
                        }
                        catch (Exception exception) when (exception is InvalidDataException)
                        {
                            rfPowerError = exception.Message;
                        }
                        cancellationToken.ThrowIfCancellationRequested();

                        try
                        {
                            funcKnobCode = _cat.ReadFuncKnobFunction(classifyRejected: true);
                        }
                        catch (CatCommandRejectedException)
                        {
                            funcKnobRejectedAt = Stopwatch.GetTimestamp();
                        }
                        catch (Exception exception) when (exception is InvalidDataException)
                        {
                            funcKnobError = exception.Message;
                        }
                        cancellationToken.ThrowIfCancellationRequested();

                        try
                        {
                            tuningSpeedCode = _cat.ReadTuningSpeed(classifyRejected: true);
                        }
                        catch (CatCommandRejectedException)
                        {
                            tuningSpeedRejectedAt = Stopwatch.GetTimestamp();
                        }
                        catch (Exception exception) when (exception is InvalidDataException)
                        {
                            tuningSpeedError = exception.Message;
                        }
                        cancellationToken.ThrowIfCancellationRequested();

                        try { mainFilterState = _cat.ReadReceiverFilterState(0, classifyRejected: true); }
                        catch (CatCommandRejectedException)
                        {
                            mainFilterRejectedAt = Stopwatch.GetTimestamp();
                        }
                        catch (Exception exception) when (exception is InvalidDataException or IOException or TimeoutException)
                        { }
                        cancellationToken.ThrowIfCancellationRequested();
                        try { subFilterState = _cat.ReadReceiverFilterState(1, classifyRejected: true); }
                        catch (CatCommandRejectedException)
                        {
                            subFilterRejectedAt = Stopwatch.GetTimestamp();
                        }
                        catch (Exception exception) when (exception is InvalidDataException or IOException or TimeoutException)
                        { }
                        cancellationToken.ThrowIfCancellationRequested();
                        try { microphoneGainLevel = _cat.ReadMicrophoneGain(classifyRejected: true); }
                        catch (CatCommandRejectedException)
                        {
                            microphoneGainRejectedAt = Stopwatch.GetTimestamp();
                        }
                        catch (Exception exception) when (exception is InvalidDataException or IOException or TimeoutException
                            or UnauthorizedAccessException or InvalidOperationException or System.ComponentModel.Win32Exception)
                        {
                            microphoneGainError = exception.Message;
                        }

                        if (meterDetectorRejectedAt is long meterRejectedAt)
                        {
                            DeferRejectedRead("AVG/PEAK", meterRejectedAt,
                                () => _cat.ReadPeakMeterDetector(classifyRejected: true),
                                () => IsPeakMeterDetector is null && !IsMeterDetectorUpdating,
                                value => IsPeakMeterDetector = value,
                                exception => SetInitialCatReadError($"Nie udało się odczytać AVG/PEAK: {exception.Message}"));
                        }
                        if (rfPowerRejectedAt is long powerRejectedAt)
                        {
                            var powerVersion = _rfPowerVersion;
                            DeferRejectedRead<(int Watts, Dictionary<int, int> Limits, string? Warning)>(
                                "SPA-1 power", powerRejectedAt,
                                () => _cat.ReadRfPowerSettings(classifyRejected: true),
                                () => _rfPowerWatts is null && powerVersion == _rfPowerVersion,
                                settings =>
                                {
                                    foreach (var (item, limit) in settings.Limits)
                                        _rfPowerLimits[item] = limit;
                                    if (powerVersion == _rfPowerVersion)
                                        ApplyRfPowerFromRadio(settings.Watts);
                                    else
                                        RefreshRfPowerControls();
                                    if (settings.Warning is not null)
                                        SetInitialCatReadError($"Nie udało się odczytać niektórych limitów mocy: {settings.Warning}");
                                },
                                exception =>
                                {
                                    _rfPowerReadError = $"Nie udało się odczytać mocy SPA-1: {exception.Message}";
                                    SetInitialCatReadError(_rfPowerReadError);
                                });
                        }
                        if (funcKnobRejectedAt is long funcRejectedAt)
                        {
                            DeferRejectedRead("FUNC", funcRejectedAt,
                                () => _cat.ReadFuncKnobFunction(classifyRejected: true),
                                () => SelectedFuncKnobOption is null,
                                value =>
                                {
                                    if (value is int functionCode)
                                        ApplyFuncKnobFromRadio(functionCode);
                                },
                                exception => SetInitialCatReadError($"Nie udało się odczytać funkcji pokrętła FUNC: {exception.Message}"));
                        }
                        if (tuningSpeedRejectedAt is long tuningRejectedAt)
                        {
                            DeferRejectedRead("tuning speed", tuningRejectedAt,
                                () => _cat.ReadTuningSpeed(classifyRejected: true),
                                () => SelectedTuningSpeed == -1,
                                ApplyTuningSpeedFromRadio,
                                exception => SetInitialCatReadError($"Nie udało się odczytać szybkości strojenia: {exception.Message}"));
                        }
                        if (mainFilterRejectedAt is long mainFilterTime)
                        {
                            DeferRejectedRead("MAIN filter", mainFilterTime,
                                () => _cat.ReadReceiverFilterState(0, classifyRejected: true),
                                () => _mainFilterState is null,
                                value => SetReceiverFilterState(0, value),
                                exception => SetInitialCatReadError($"Nie udało się odczytać filtra MAIN: {exception.Message}"));
                        }
                        if (subFilterRejectedAt is long subFilterTime)
                        {
                            DeferRejectedRead("SUB filter", subFilterTime,
                                () => _cat.ReadReceiverFilterState(1, classifyRejected: true),
                                () => _subFilterState is null,
                                value => SetReceiverFilterState(1, value),
                                exception => SetInitialCatReadError($"Nie udało się odczytać filtra SUB: {exception.Message}"));
                        }
                        if (microphoneGainRejectedAt is long microphoneGainTime)
                        {
                            var microphoneGainVersion = _microphoneGainVersion;
                            DeferRejectedRead("MIC GAIN", microphoneGainTime,
                                () => _cat.ReadMicrophoneGain(classifyRejected: true),
                                () => MicrophoneGainLevel is null && microphoneGainVersion == _microphoneGainVersion,
                                value =>
                                {
                                    _microphoneGainVersion++;
                                    MicrophoneGainLevel = value;
                                },
                                exception => SetInitialCatReadError($"Nie udało się odczytać MIC GAIN: {exception.Message}"));
                        }

                        return (meters, readings, transmitVfo, vfoModes, vfoMemoryModes, audioGains,
                            isPeakMeterDetector, meterDetectorError, rfPowerSettings, rfPowerError, funcKnobCode,
                            funcKnobError, tuningSpeedCode, tuningSpeedError, mainFilterState, subFilterState,
                            microphoneGainLevel, microphoneGainError, rejectedReadRetries);
                    });
                    cancellationToken.ThrowIfCancellationRequested();
                    _mainMeterCode = connectionReadings.meters.Main;
                    _subMeterCode = connectionReadings.meters.Sub;
                    UpdateMeterSelection(MainMeters, _mainMeterCode);
                    UpdateMeterSelection(SubMeters, _subMeterCode);
                    OnPropertyChanged(nameof(MainSelectedMeterLabel));
                    OnPropertyChanged(nameof(SubSelectedMeterLabel));
                    ApplyRadioReadings(
                        connectionReadings.readings,
                        connectionReadings.transmitVfo,
                        connectionReadings.vfoModes,
                        connectionReadings.vfoMemoryModes,
                        connectionReadings.audioGains);
                    IsPeakMeterDetector = connectionReadings.isPeakMeterDetector;
                    _rfPowerLimits.Clear();
                    _rfPowerWatts = null;
                    if (connectionReadings.rfPowerSettings is { } powerSettings)
                    {
                        foreach (var (item, limit) in powerSettings.Limits)
                        {
                            _rfPowerLimits.Add(item, limit);
                        }

                        ApplyRfPowerFromRadio(powerSettings.Watts);
                    }
                    if (connectionReadings.funcKnobCode is int funcKnobCode)
                    {
                        ApplyFuncKnobFromRadio(funcKnobCode);
                    }
                    else
                    {
                        SelectedFuncKnobOption = null;
                    }
                    if (connectionReadings.tuningSpeedCode is int tuningSpeedCode)
                    {
                        ApplyTuningSpeedFromRadio(tuningSpeedCode);
                    }
                    else
                    {
                        SelectedTuningSpeed = -1;
                    }
                    _mainFilterState = connectionReadings.mainFilterState;
                    _subFilterState = connectionReadings.subFilterState;
                    MicrophoneGainLevel = connectionReadings.microphoneGainLevel;
                    _cat.AutoInformationReceived += OnAutoInformationReceived;
                    _cat.TransmitMeterReceived += OnTransmitMeterReceived;
                    _cat.AutoInformationError += OnAutoInformationError;
                    _isInitializingSplit = true;
                    await RunCatAsync(_cat.EnableAutoInformation, cancellationToken);
                    await WaitForAutoInformationActivationAsync(_catOperationsCancellation!.Token);
                    await RunCatAsync(_cat.RequestInitialSplitState);
                    cancellationToken.ThrowIfCancellationRequested();
                    _catDisconnectAlertActive = false;
                    _catErrorAlertActive = false;
                    RefreshDisplayAlarm();
                    IsConnected = true;
                    _isInitializingSplit = false;
                    InitializeStartupTransmitVfoWarning();
                    _hadCatConnection = true;
                    ConnectionStatus = "POŁĄCZONY";
                    var connectionErrors = new List<string>();
                    if (connectionReadings.meterDetectorError is not null)
                    {
                        connectionErrors.Add($"Nie udało się odczytać AVG/PEAK: {connectionReadings.meterDetectorError}");
                    }
                    if (connectionReadings.rfPowerError is not null)
                    {
                        _rfPowerReadError = $"Nie udało się odczytać mocy SPA-1: {connectionReadings.rfPowerError}";
                        connectionErrors.Add(_rfPowerReadError);
                    }
                    if (connectionReadings.funcKnobError is not null)
                    {
                        connectionErrors.Add($"Nie udało się odczytać funkcji pokrętła FUNC: {connectionReadings.funcKnobError}");
                    }
                    if (connectionReadings.tuningSpeedError is not null)
                    {
                        connectionErrors.Add($"Nie udało się odczytać szybkości strojenia: {connectionReadings.tuningSpeedError}");
                    }
                    if (connectionReadings.microphoneGainError is not null)
                    {
                        connectionErrors.Add($"Nie udało się odczytać MIC GAIN: {connectionReadings.microphoneGainError}");
                    }
                    if (connectionReadings.rfPowerSettings?.Warning is string powerWarning)
                    {
                        connectionErrors.Add($"Nie udało się odczytać niektórych limitów mocy: {powerWarning}");
                    }
                    var hasConnectionErrors = connectionErrors.Count > 0;
                    SetStatusMessage(string.Join(" ", connectionErrors), isError: hasConnectionErrors);
                    foreach (var scheduleRetry in connectionReadings.rejectedReadRetries)
                        scheduleRetry(_catOperationsCancellation!);
                    if (_rfPowerReadError is not null)
                        _ = RetryInitialRfPowerAsync(_catOperationsCancellation!);
                    BeginInitialTunerStateRead();
                    StartConfirmationMonitor();
                    _ = RequestDLevelForCurrentFrequencyAsync();
                    _ = RequestNoiseControlLevelsForCurrentFrequencyAsync();
                    _ = RefreshReceiverLevelsAsync(3);
                    _ = RequestProcessorStateAsync();
                    _ = RequestInitialAmcAndMicrophoneEqualizerAsync();
                    _ = RequestInitialClarifierAsync();
                    _ = RefreshDspStatesAsync(3);
                    try
                    {
                        var settings = new ConnectionSettings(portName, baudRate, AutoConnectRadio, PreferredCatPortIndex == 1);
                        _connectionSettingsStore.Save(settings);
                        _savedConnectionSettings = settings;
                    }
                    catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
                    {
                        Trace.TraceError($"Unable to save the connection settings: {exception}");
                        SetStatusError(string.Join(" ", new[] { _statusMessage, $"Nie udało się zapisać ustawień połączenia: {exception.Message}" }
                            .Where(message => !string.IsNullOrEmpty(message))));
                    }
                    return;
                }
                catch (Exception exception)
                {
                    _isInitializingSplit = false;
                    _radioSession.Cancel();
                    _radioSession.End();
                    _cat.AutoInformationReceived -= OnAutoInformationReceived;
                    _cat.TransmitMeterReceived -= OnTransmitMeterReceived;
                    _cat.AutoInformationError -= OnAutoInformationError;
                    var errorMessage = exception.Message;
                    try
                    {
                        await Task.Run(() => _cat.Disconnect("connection attempt failed"));
                    }
                    catch (Exception disconnectException)
                    {
                        errorMessage += $" Błąd zamykania portu: {disconnectException.Message}";
                    }

                    _cat.CatFrameLogged -= OnCatFrameLogged;
                    ClearRadioReadings();
                    IsConnected = false;
                    if (_preferredCatPortPending)
                    {
                        _preferredCatPortPending = false;
                        SelectPreferredCatPort();
                    }

                    if (exception is OperationCanceledException && cancellationToken.IsCancellationRequested)
                        return;

                    if (exception is TimeoutException)
                    {
                        ConnectionStatus = "BŁĄD POŁĄCZENIA";
                        SetCatTimeoutMessage($"Utracono połączenie z radiem: {errorMessage}");
                        return;
                    }

                    if (exception is UnsupportedRadioException)
                    {
                        ConnectionStatus = "BŁĄD POŁĄCZENIA";
                        SetStatusError(errorMessage);
                        return;
                    }

                    ConnectionStatus = "BŁĄD POŁĄCZENIA";
                    SetStatusError(errorMessage);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        finally
        {
            IsConnecting = false;
            if (cancellationToken.IsCancellationRequested && !IsConnected)
                ConnectionStatus = "NIEPOŁĄCZONY";
            _automaticConnectionAttempt = false;
            _connectCancellation = null;
            _connectCompletion?.TrySetResult(true);
            _connectCompletion = null;
        }
    }

    private bool CanToggleConnection() => IsConnecting ? !_isDisconnecting
        : IsConnected || SelectedComPort is not null || AutoConnectRadio && _autoConnectSuspended;

    private async Task WaitForRadioReadinessAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!_cat.IsPortOpen)
                throw new IOException("Port CAT jest niedostępny.");
            try
            {
                var ready = await Task.Run(() =>
                {
                    _cat.VerifyRadioIdentification();
                    cancellationToken.ThrowIfCancellationRequested();
                    return _cat.HasInitializedVfoFrequencies();
                }, cancellationToken);
                if (ready) return;
            }
            catch (Exception exception) when (exception is TimeoutException or InvalidDataException)
            {
                if (!_cat.IsPortOpen) throw;
                _cat.Diagnostics.Record("connection.radio_not_ready", reason: exception.Message);
            }
            ConnectionStatus = "Oczekiwanie na gotowość radia…";
            await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);
        }
    }

    private async Task RetryInitialRfPowerAsync(CancellationTokenSource connection)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                await Task.Delay(TimeSpan.FromSeconds(2), connection.Token);
                if (!ReferenceEquals(connection, _catOperationsCancellation) || !IsConnected)
                    return;
                var version = _rfPowerVersion;
                var settings = await RunCatAsync(_cat.ReadRfPowerSettings, connection.Token);
                if (!ReferenceEquals(connection, _catOperationsCancellation) || !IsConnected)
                    return;
                foreach (var (item, limit) in settings.Limits)
                    _rfPowerLimits[item] = limit;
                if (version == _rfPowerVersion)
                    ApplyRfPowerFromRadio(settings.Watts);
                else
                    RefreshRfPowerControls();
                if (settings.Warning is not null)
                    SetStatusError($"Nie udało się odczytać niektórych limitów mocy: {settings.Warning}");
                return;
            }
            catch (OperationCanceledException) when (connection.IsCancellationRequested) { return; }
            catch (Exception exception) when (exception is InvalidDataException or IOException or TimeoutException
                or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
            {
                _cat.Diagnostics.Record("connection.rf_power_retry_failed", reason: exception.Message);
            }
        }
    }

    private void ScheduleInitialCatReadRetry<T>(CancellationTokenSource connection, long rejectedAt,
        string parameter, Func<T> read, Func<bool> isUnknown, Action<T> apply, Action<Exception> reportFailure)
    {
        var cancellationToken = connection.Token;
        _ = RetryInitialCatReadAsync(connection, cancellationToken, rejectedAt, parameter,
            read, isUnknown, apply, reportFailure);
    }

    private void SetInitialCatReadError(string message)
    {
        var combinedMessage = string.IsNullOrWhiteSpace(_statusMessage)
            ? message
            : _statusMessage.Contains(message, StringComparison.Ordinal)
                ? _statusMessage
                : $"{_statusMessage} {message}";
        SetStatusError(combinedMessage);
    }

    private async Task RetryInitialCatReadAsync<T>(CancellationTokenSource connection,
        CancellationToken cancellationToken, long rejectedAt, string parameter, Func<T> read,
        Func<bool> isUnknown, Action<T> apply, Action<Exception> reportFailure)
    {
        bool CanRetry() => !_isDisposed && IsConnected && !cancellationToken.IsCancellationRequested
            && ReferenceEquals(connection, _catOperationsCancellation) && isUnknown();

        try
        {
            var remainingDelay = TimeSpan.FromSeconds(5) - Stopwatch.GetElapsedTime(rejectedAt);
            if (remainingDelay > TimeSpan.Zero)
                await Task.Delay(remainingDelay, cancellationToken);
            if (!CanRetry())
                return;

            var value = await RunCatAsync(read, cancellationToken, CanRetry,
                source: $"InitialReadRetry:{parameter}");
            if (!CanRetry())
                return;

            apply(value);
            _cat.Diagnostics.Record("connection.initial_read_retry_succeeded", reason: parameter);
        }
        catch (OperationCanceledException) when (!CanRetry()) { }
        catch (CatCommandRejectedException) when (parameter == "FUNC") { }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (!CanRetry())
                return;

            _cat.Diagnostics.Record("connection.initial_read_retry_failed",
                reason: $"{parameter}: {exception.Message}", critical: true);
            reportFailure(exception);
        }
    }

    private void BeginInitialTunerStateRead()
    {
        if (!IsConnected || !_spa1Detected || _tunerInitialReadRequested || _catOperationsCancellation is not { } connection)
            return;
        _tunerInitialReadRequested = true;
        _ = RequestInitialTunerStateAsync(connection);
    }

    private async Task RequestInitialTunerStateAsync(CancellationTokenSource connection)
    {
        try
        {
            await RunCatAsync(_cat.RequestInitialTunerState, connection.Token);
            if (ReferenceEquals(connection, _catOperationsCancellation))
                _tunerInitializationCompleted = true;
        }
        catch (OperationCanceledException) when (connection.IsCancellationRequested || !IsConnected) { }
        catch (Exception exception) when (exception is InvalidDataException or IOException or TimeoutException
            or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceError($"Unable to read the initial tuner state: {exception}");
            if (ReferenceEquals(connection, _catOperationsCancellation) && IsConnected)
                SetStatusError($"Nie udało się odczytać stanu tunera: {exception.Message}");
        }
    }

    private async Task RefreshTunerStateAsync(CancellationTokenSource connection)
    {
        try
        {
            await RunCatAsync(_cat.RequestTunerState, connection.Token);
        }
        catch (OperationCanceledException) when (connection.IsCancellationRequested || !IsConnected) { }
        catch (Exception exception) when (exception is InvalidDataException or IOException or TimeoutException
            or InvalidOperationException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceError($"Unable to refresh the tuner state: {exception}");
            if (ReferenceEquals(connection, _catOperationsCancellation) && IsConnected)
                SetStatusError($"Nie udało się odczytać stanu tunera: {exception.Message}");
        }
    }

    private Task RunCatAsync(Action action, CancellationToken cancellationToken = default,
        [CallerMemberName] string source = "") =>
        RunCatAsync(() =>
        {
            action();
            return true;
        }, cancellationToken, source: source);

    private Task<T> RunCatAsync<T>(Func<T> action, CancellationToken cancellationToken = default,
        Func<bool>? canExecute = null, [CallerMemberName] string source = "") =>
        RunCatTaskAsync(() => Task.FromResult(action()), cancellationToken, canExecute, source);

    private static async Task WaitForFilterCommandSpacingAsync(CancellationToken cancellationToken)
    {
        var start = Stopwatch.GetTimestamp();
        await Task.Delay(50, cancellationToken);
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(50))
            await Task.Delay(1, cancellationToken);
    }

    private static async Task WaitForAutoInformationActivationAsync(CancellationToken cancellationToken)
    {
        // FTX-1 drops the next CAT command if it arrives immediately after AI1.
        var start = Stopwatch.GetTimestamp();
        await Task.Delay(5, cancellationToken);
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromMilliseconds(5))
            await Task.Delay(1, cancellationToken);
    }

    private async Task<T> RunCatTaskAsync<T>(Func<Task<T>> action, CancellationToken cancellationToken = default,
        Func<bool>? canExecute = null, [CallerMemberName] string source = "")
    {
        return await _radioCommandService.RunAsync(action, cancellationToken, canExecute, source);
    }

    private async Task<bool> TryRunCatAsync(Action action, CancellationToken cancellationToken,
        [CallerMemberName] string source = "")
    {
        return await _radioCommandService.TryRunAsync(action, cancellationToken, source);
    }

    private void HandleCatTimeout(TimeoutException exception, CancellationTokenSource cancellation)
    {
        var snapshot = _cat.GetCommunicationSnapshot();
        if (!_isDisposed && !_powerOffRequested && snapshot.ConsecutiveTimeoutCount >= 3
            && ReferenceEquals(_catOperationsCancellation, cancellation) && IsConnected)
        {
            _cat.Diagnostics.Record("recovery.diagnostic_scheduled", reason:
                $"Consecutive timeouts={snapshot.ConsecutiveTimeoutCount}; scheduling an ID query after the current operation.",
                critical: true);
            _ = DiagnoseCatConnectionAsync(cancellation.Token);
        }
    }

    private void OnCatResynchronized()
    {
        var connection = _catOperationsCancellation;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed && IsConnected && connection is not null
                && ReferenceEquals(connection, _catOperationsCancellation)
                && _cat.GetCommunicationSnapshot().ConsecutiveTimeoutCount == 0)
                ClearRecoverableFrequencyCatError();
        });
    }

    private void ClearRecoverableFrequencyCatError()
    {
        if (_recoverableFrequencyCatError is not null
            && _statusMessage == _recoverableFrequencyCatError)
            SetStatusMessage(string.Empty, isError: false);
    }

    private void StartConfirmationMonitor()
    {
        _confirmationMonitorCancellation = new CancellationTokenSource();
        _confirmationMonitorTask = MonitorSettingConfirmationsAsync(_confirmationMonitorCancellation.Token);
    }

    [RelayCommand]
    private Task IncreaseDLevelAsync() => ChangeDLevelAsync(0.5m);

    private async Task RequestProcessorStateAsync()
    {
        var connection = _catOperationsCancellation;
        if (connection is null) return;
        foreach (var request in new Action[] { _cat.RequestProcessorEnabled, _cat.RequestProcessorLevel })
        {
            try
            {
                await RunCatAsync(request);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
                or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                if (ReferenceEquals(connection, _catOperationsCancellation))
                    SetStatusError($"Nie udało się odczytać stanu PROC: {exception.Message}");
            }
        }
    }

    private async Task RequestInitialAmcAndMicrophoneEqualizerAsync()
    {
        var connection = _catOperationsCancellation;
        if (connection is null) return;
        foreach (var (request, name) in new (Action Request, string Name)[]
        {
            (_cat.RequestAmcLevel, "AMC LEVEL"),
            (_cat.RequestMicrophoneEqualizerEnabled, "MIC EQ")
        })
        {
            try { await RunCatAsync(request); }
            catch (OperationCanceledException) { return; }
            catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
                or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                if (ReferenceEquals(connection, _catOperationsCancellation))
                    SetStatusError($"Nie udało się odczytać {name}: {exception.Message}");
            }
        }
    }

    private async Task RequestInitialClarifierAsync()
    {
        var connection = _catOperationsCancellation;
        if (connection is null) return;
        for (var vfo = 0; vfo < 2; vfo++)
        for (var kind = 0; kind < 2; kind++)
        {
            var receiver = vfo;
            var setting = kind;
            try
            {
                await RunCatAsync(() => _cat.RequestClarifier(receiver, setting), connection.Token);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
                or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                if (ReferenceEquals(connection, _catOperationsCancellation))
                    SetStatusError($"Nie udało się odczytać CLAR {(setting == 0 ? "MODE" : "OFFSET")} {(receiver == 0 ? "MAIN" : "SUB")}: {exception.Message}");
            }
        }
    }

    private string? GetActiveClarMode() =>
        IsConnected && TransmitVfo is 0 or 1 ? _clarStates[TransmitVfo.Value, 0] switch
        {
            0 => "OFF", 1 => "RX", 2 => "TX", 3 => "RX/TX", _ => null
        } : null;

    private int? GetActiveClarOffset() =>
        IsConnected && TransmitVfo is 0 or 1 ? _clarStates[TransmitVfo.Value, 1] : null;

    private void ApplyClarifierState(int vfo, int kind, int value)
    {
        _clarVersions[vfo, kind]++;
        _clarStates[vfo, kind] = value;
        if (_clarRequested[vfo, kind] == value)
        {
            _clarRequested[vfo, kind] = null;
            Volatile.Write(ref _clarConfirmationDeadlines[vfo, kind], 0);
        }
        PublishRadioApiStateChanged();
        if (TransmitVfo == vfo) RefreshClarifierOsd();
    }

    private void RefreshClarifierOsd()
    {
        var function = GetActiveEncoderOverrideFunction();
        if (EncoderOsdEnabled && function is "clar.mode" or "clar.offset")
            EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(
                EncoderAction.Normal, function, 0, DLevel, _encoderOsdSequence, refreshOnly: true));
    }

    private void AdjustClarifier(int kind, int steps)
    {
        if (steps == 0 || !IsConnected || TransmitVfo is not (0 or 1)) return;
        var vfo = TransmitVfo.Value;
        if (_clarStates[vfo, kind] is not int confirmed) return;
        var current = _clarPending[vfo, kind] ?? _clarRequested[vfo, kind] ?? confirmed;
        if (kind == 1 && (current > 9990 && steps > 0 || current < -9990 && steps < 0)) return;
        var target = kind == 0
            ? (int)Math.Clamp((long)current + steps, 0, 3)
            : (int)Math.Clamp((long)current + (long)steps * 10, -9990, 9990);
        if (target == current) return;
        _clarPending[vfo, kind] = target;
        if (!_clarChangeRunning[vfo, kind]) _ = SendClarifierChangesAsync(vfo, kind);
    }

    private async Task SendClarifierChangesAsync(int vfo, int kind)
    {
        _clarChangeRunning[vfo, kind] = true;
        var connection = _catOperationsCancellation;
        int? previousRequested = null;
        long previousDeadline = 0;
        try
        {
            while (_clarPending[vfo, kind] is not null && connection is not null)
            {
                await Task.Yield();
                connection.Token.ThrowIfCancellationRequested();
                if (!ReferenceEquals(connection, _catOperationsCancellation) || !IsConnected || TransmitVfo != vfo
                    || _clarStates[vfo, kind] is null || _clarPending[vfo, kind] is not int target)
                    break;
                _clarPending[vfo, kind] = null;
                if (target == (_clarRequested[vfo, kind] ?? _clarStates[vfo, kind])) continue;
                var version = _clarVersions[vfo, kind];
                previousRequested = _clarRequested[vfo, kind];
                previousDeadline = _clarConfirmationDeadlines[vfo, kind];
                _clarRequested[vfo, kind] = target;
                Volatile.Write(ref _clarConfirmationDeadlines[vfo, kind], 0);
                await RunCatAsync(() =>
                {
                    if (!ReferenceEquals(connection, _catOperationsCancellation) || !IsConnected || TransmitVfo != vfo)
                        throw new OperationCanceledException("Receiver context changed before CLAR SET.");
                    _setClarifier(vfo, kind, target);
                    return true;
                }, connection.Token, canExecute: () =>
                    ReferenceEquals(connection, _catOperationsCancellation) && IsConnected && TransmitVfo == vfo);
                if (!ReferenceEquals(connection, _catOperationsCancellation)) return;
                if (_clarRequested[vfo, kind] == target)
                {
                    if (version == _clarVersions[vfo, kind] || _clarStates[vfo, kind] != target)
                        Volatile.Write(ref _clarConfirmationDeadlines[vfo, kind], Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency);
                    else
                        _clarRequested[vfo, kind] = null;
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                _clarRequested[vfo, kind] = _clarStates[vfo, kind] == previousRequested ? null : previousRequested;
                Volatile.Write(ref _clarConfirmationDeadlines[vfo, kind],
                    _clarRequested[vfo, kind] is null ? 0 : previousDeadline);
            }
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                _clarStates[vfo, kind] = null;
                _clarRequested[vfo, kind] = null;
                Volatile.Write(ref _clarConfirmationDeadlines[vfo, kind], 0);
                SetStatusError($"Nie udało się ustawić CLAR {(kind == 0 ? "MODE" : "OFFSET")}: {exception.Message}");
                CancelEncoderOverrideIfUnavailable();
                PublishRadioApiStateChanged();
            }
        }
        finally
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                _clarPending[vfo, kind] = null;
                _clarChangeRunning[vfo, kind] = false;
            }
        }
    }
    private void AdjustAmcLevel(int steps)
    {
        if (!IsConnected || AmcLevel is not (>= 1 and <= 100) || steps == 0) return;
        var current = _pendingAmcLevel ?? _requestedAmcLevel ?? AmcLevel.Value;
        var target = (int)Math.Clamp((long)current + steps, 1, 100);
        if (target == current) return;
        _pendingAmcLevel = target;
        if (!_amcChangeRunning) _ = SendAmcChangesAsync();
    }

    private async Task SendAmcChangesAsync()
    {
        _amcChangeRunning = true;
        var connection = _catOperationsCancellation;
        try
        {
            while (_pendingAmcLevel is not null && connection is not null)
            {
                await Task.Delay(40, connection.Token);
                if (!ReferenceEquals(connection, _catOperationsCancellation) || !IsConnected
                    || AmcLevel is not (>= 1 and <= 100) || _pendingAmcLevel is not int target)
                    break;
                _pendingAmcLevel = null;
                if (target == (_requestedAmcLevel ?? AmcLevel)) continue;
                _requestedAmcLevel = target;
                var version = _amcVersion;
                var written = await RunCatAsync(() =>
                {
                    if (version != _amcVersion && AmcLevel == target) return false;
                    _setAmcLevel(target);
                    return true;
                }, canExecute: () => ReferenceEquals(connection, _catOperationsCancellation)
                    && IsConnected && AmcLevel is >= 1 and <= 100);
                if (!ReferenceEquals(connection, _catOperationsCancellation)) return;
                if (!written)
                {
                    if (_requestedAmcLevel == target) _requestedAmcLevel = null;
                    continue;
                }
                if (version == _amcVersion || AmcLevel != target)
                    Volatile.Write(ref _amcConfirmationDeadline, Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency);
                else
                    _requestedAmcLevel = null;
            }
        }
        catch (OperationCanceledException)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
                _requestedAmcLevel = null;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                _requestedAmcLevel = null;
                AmcLevel = null;
                SetStatusError($"Nie udało się ustawić AMC LEVEL: {exception.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                _pendingAmcLevel = null;
                _amcChangeRunning = false;
            }
        }
    }

    private RadioApiCommandStart StartToggleMicrophoneEqualizerFromApi()
    {
        if (!IsConnected || _catOperationsCancellation is null)
            return new(false, "radio_disconnected", "The radio is not connected.");
        if (MicrophoneEqualizerEnabled is not bool enabled)
            return new(false, "function_unavailable", "MIC EQ state has not been synchronized.");
        if (_microphoneEqualizerChangeRunning || _expectedMicrophoneEqualizer is not null)
            return new(false, "radio_busy", "Waiting for MIC EQ Auto Information.");
        _microphoneEqualizerChangeRunning = true;
        return new(true, Completion: ToggleMicrophoneEqualizerAsync(!enabled));
    }

    private async Task<RadioApiCommandOutcome> ToggleMicrophoneEqualizerAsync(bool target)
    {
        var connection = _catOperationsCancellation;
        var version = _microphoneEqualizerVersion;
        try
        {
            await RunCatAsync(() =>
            {
                _setMicrophoneEqualizerEnabled(target);
                return true;
            }, canExecute: () => ReferenceEquals(connection, _catOperationsCancellation)
                && IsConnected && _microphoneEqualizerVersion == version
                && MicrophoneEqualizerEnabled == !target);
            if (!ReferenceEquals(connection, _catOperationsCancellation))
                return new(false, ErrorCode: "radio_disconnected", ErrorMessage: "The radio disconnected.");
            if (version == _microphoneEqualizerVersion || MicrophoneEqualizerEnabled != target)
            {
                _expectedMicrophoneEqualizer = target;
                Volatile.Write(ref _microphoneEqualizerConfirmationDeadline, Stopwatch.GetTimestamp() + 3 * Stopwatch.Frequency);
            }
            return new(true);
        }
        catch (OperationCanceledException)
        {
            return new(false, ErrorCode: IsConnected ? "radio_busy" : "radio_disconnected",
                ErrorMessage: "MIC EQ state changed before the CAT operation could execute.");
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                MicrophoneEqualizerEnabled = null;
                SetStatusError($"Nie udało się ustawić MIC EQ: {exception.Message}");
            }
            return new(false, ErrorCode: "radio_communication_error", ErrorMessage: exception.Message);
        }
        finally
        {
            if (ReferenceEquals(connection, _catOperationsCancellation)) _microphoneEqualizerChangeRunning = false;
        }
    }

    private void CheckNewSettingConfirmations()
    {
        var now = Stopwatch.GetTimestamp();
        for (var vfo = 0; vfo < 2; vfo++)
        for (var kind = 0; kind < 2; kind++)
        {
            if (_clarConfirmationDeadlines[vfo, kind] == 0 || now < _clarConfirmationDeadlines[vfo, kind]) continue;
            Volatile.Write(ref _clarConfirmationDeadlines[vfo, kind], 0);
            _clarPending[vfo, kind] = null;
            _clarRequested[vfo, kind] = null;
            _clarStates[vfo, kind] = null;
            _cat.Diagnostics.Record("autoinformation.missing", frame: $"CF{vfo}0{kind}",
                reason: "No CLAR AI confirmation after SET.", critical: true);
            SetStatusError($"Brak potwierdzenia Auto Information CLAR {(kind == 0 ? "MODE" : "OFFSET")} {(vfo == 0 ? "MAIN" : "SUB")} po SET.");
            CancelEncoderOverrideIfUnavailable();
            PublishRadioApiStateChanged();
            if (TransmitVfo == vfo) RefreshClarifierOsd();
        }
        if (_amcConfirmationDeadline != 0 && now >= _amcConfirmationDeadline)
        {
            Volatile.Write(ref _amcConfirmationDeadline, 0);
            _requestedAmcLevel = null;
            AmcLevel = null;
            _cat.Diagnostics.Record("autoinformation.missing", frame: "AO", reason: "No AMC LEVEL AI confirmation after SET.", critical: true);
            SetStatusError("Brak potwierdzenia Auto Information AMC LEVEL po SET.");
        }
        if (_microphoneEqualizerConfirmationDeadline != 0 && now >= _microphoneEqualizerConfirmationDeadline)
        {
            Volatile.Write(ref _microphoneEqualizerConfirmationDeadline, 0);
            _expectedMicrophoneEqualizer = null;
            MicrophoneEqualizerEnabled = null;
            _cat.Diagnostics.Record("autoinformation.missing", frame: "PR1", reason: "No MIC EQ AI confirmation after SET.", critical: true);
            SetStatusError("Brak potwierdzenia Auto Information MIC EQ po SET.");
        }
    }

    private bool CanAdjustProcessorLevel => IsConnected && ProcessorLevel is >= 0 and <= 100
        && (TransmitVfo == 0 ? _mainModeCode : TransmitVfo == 1 ? _subModeCode : null) is '1' or '2';

    private bool CanAdjustMicrophoneGain => IsConnected && MicrophoneGainLevel is >= 0 and <= 100;

    private void AdjustMicrophoneGain(int steps)
    {
        if (!CanAdjustMicrophoneGain || steps == 0) return;
        if (_microphoneGainRefreshPending)
        {
            _pendingMicrophoneGainSteps = (int)Math.Clamp(
                (long)_pendingMicrophoneGainSteps + Math.Sign(steps), -100L, 100L);
            return;
        }

        QueueMicrophoneGainChange(Math.Sign(steps));
    }

    private void QueueMicrophoneGainChange(int steps)
    {
        if (!CanAdjustMicrophoneGain || steps == 0) return;
        var current = _pendingMicrophoneGain ?? _sendingMicrophoneGain ?? MicrophoneGainLevel!.Value;
        var target = Math.Clamp(current + steps, 0, 100);
        if (target == current) return;
        _pendingMicrophoneGain = target;
        if (!_microphoneGainChangeRunning) _ = SendMicrophoneGainChangesAsync();
    }

    private async Task SendMicrophoneGainChangesAsync()
    {
        _microphoneGainChangeRunning = true;
        var connection = _catOperationsCancellation;
        var lastWriteVersion = _microphoneGainVersion;
        try
        {
            while (_pendingMicrophoneGain is not null && connection is not null)
            {
                await Task.Delay(40, connection.Token);
                if (!ReferenceEquals(connection, _catOperationsCancellation) || !CanAdjustMicrophoneGain
                    || _pendingMicrophoneGain is null)
                    break;
                var target = _pendingMicrophoneGain.Value;
                _pendingMicrophoneGain = null;
                _sendingMicrophoneGain = target;
                var version = _microphoneGainVersion;
                lastWriteVersion = version;
                var generation = _microphoneGainAdjustmentGeneration;
                try
                {
                    await RunCatAsync(() =>
                    {
                        _cat.SetMicrophoneGain(target);
                        return true;
                    }, canExecute: () =>
                        ReferenceEquals(connection, _catOperationsCancellation)
                        && generation == _microphoneGainAdjustmentGeneration && CanAdjustMicrophoneGain);
                }
                catch (OperationCanceledException) when (ReferenceEquals(connection, _catOperationsCancellation)
                    && !connection.IsCancellationRequested && generation != _microphoneGainAdjustmentGeneration)
                {
                    _sendingMicrophoneGain = null;
                    continue;
                }
                if (!ReferenceEquals(connection, _catOperationsCancellation)) return;
                if (generation == _microphoneGainAdjustmentGeneration && version == _microphoneGainVersion)
                    MicrophoneGainLevel = target;
                _sendingMicrophoneGain = null;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                if (lastWriteVersion == _microphoneGainVersion) MicrophoneGainLevel = null;
                SetStatusError($"Nie udało się ustawić MIC GAIN: {exception.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                CancelPendingMicrophoneGainAdjustment();
                _sendingMicrophoneGain = null;
                _microphoneGainChangeRunning = false;
            }
        }
    }

    private void StartMicrophoneGainRefresh()
    {
        var connection = _catOperationsCancellation;
        if (connection is null) return;

        CancelPendingMicrophoneGainAdjustment();
        _microphoneGainRefreshPending = true;
        _pendingMicrophoneGainSteps = 0;
        var generation = ++_microphoneGainRefreshGeneration;
        _ = RefreshMicrophoneGainAsync(connection, generation);
    }

    private async Task RefreshMicrophoneGainAsync(CancellationTokenSource connection, int generation)
    {
        try
        {
            var level = await RunCatAsync(_cat.ReadMicrophoneGain);
            if (generation != _microphoneGainRefreshGeneration
                || !ReferenceEquals(connection, _catOperationsCancellation) || !IsConnected)
                return;

            _microphoneGainVersion++;
            MicrophoneGainLevel = level;
            _microphoneGainRefreshPending = false;
            var pendingSteps = _pendingMicrophoneGainSteps;
            _pendingMicrophoneGainSteps = 0;
            if (pendingSteps != 0)
                QueueMicrophoneGainChange(pendingSteps);
        }
        catch (OperationCanceledException)
        {
            if (generation == _microphoneGainRefreshGeneration)
            {
                _microphoneGainRefreshPending = false;
                _pendingMicrophoneGainSteps = 0;
            }
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (generation == _microphoneGainRefreshGeneration
                && ReferenceEquals(connection, _catOperationsCancellation))
            {
                _microphoneGainRefreshPending = false;
                _pendingMicrophoneGainSteps = 0;
                MicrophoneGainLevel = null;
                SetStatusError($"Nie udało się odczytać MIC GAIN: {exception.Message}");
            }
        }
    }

    private void CancelPendingMicrophoneGainRefresh()
    {
        _microphoneGainRefreshGeneration++;
        _microphoneGainRefreshPending = false;
        _pendingMicrophoneGainSteps = 0;
    }

    private void CancelPendingMicrophoneGainAdjustment()
    {
        _pendingMicrophoneGain = null;
        _sendingMicrophoneGain = null;
        _microphoneGainAdjustmentGeneration++;
    }

    private void AdjustProcessorLevel(int steps)
    {
        if (!CanAdjustProcessorLevel || steps == 0) return;
        var current = _pendingProcessorLevel ?? _sendingProcessorLevel ?? ProcessorLevel!.Value;
        var target = Math.Clamp(current + Math.Sign(steps), 0, 100);
        if (target == current) return;
        _pendingProcessorLevel = target;
        if (!_processorChangeRunning) _ = SendProcessorLevelChangesAsync();
    }

    private void CancelPendingProcessorAdjustment()
    {
        _pendingProcessorLevel = null;
        _sendingProcessorLevel = null;
        _processorAdjustmentGeneration++;
    }

    private void CancelPendingReceiverFilterAdjustment()
    {
        _pendingReceiverFilterAdjustment = null;
        _receiverFilterAutoInfoGuard = null;
        _receiverFilterAutoInfoGuardUntil = 0;
        _receiverFilterAdjustmentGeneration++;
    }

    private async Task SendProcessorLevelChangesAsync()
    {
        _processorChangeRunning = true;
        var connection = _catOperationsCancellation;
        var lastWriteVersion = _processorLevelVersion;
        try
        {
            while (_pendingProcessorLevel is not null && connection is not null)
            {
                await Task.Delay(40, connection.Token);
                if (!ReferenceEquals(connection, _catOperationsCancellation) || !CanAdjustProcessorLevel
                    || _pendingProcessorLevel is null)
                    break;
                var target = _pendingProcessorLevel.Value;
                _pendingProcessorLevel = null;
                _sendingProcessorLevel = target;
                var version = _processorLevelVersion;
                lastWriteVersion = version;
                var generation = _processorAdjustmentGeneration;
                try
                {
                    await RunCatAsync(() => { _setProcessorLevel(target); return true; }, canExecute: () =>
                        ReferenceEquals(connection, _catOperationsCancellation)
                        && generation == _processorAdjustmentGeneration && CanAdjustProcessorLevel);
                }
                catch (OperationCanceledException) when (ReferenceEquals(connection, _catOperationsCancellation)
                    && !connection.IsCancellationRequested && generation != _processorAdjustmentGeneration)
                {
                    _sendingProcessorLevel = null;
                    continue;
                }
                if (!ReferenceEquals(connection, _catOperationsCancellation)) return;
                if (generation == _processorAdjustmentGeneration && version == _processorLevelVersion)
                    ProcessorLevel = target;
                _sendingProcessorLevel = null;
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                if (lastWriteVersion == _processorLevelVersion) ProcessorLevel = null;
                SetStatusError($"Nie udało się ustawić poziomu PROC: {exception.Message}");
            }
        }
        finally
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                CancelPendingProcessorAdjustment();
                _sendingProcessorLevel = null;
                _processorChangeRunning = false;
            }
        }
    }

    [RelayCommand]
    private Task DecreaseDLevelAsync() => ChangeDLevelAsync(-0.5m);

    private async Task ChangeDLevelAsync(decimal step)
    {
        if (!IsConnected || DLevel is null
            || (step > 0 ? !CanIncreaseDLevel : !CanDecreaseDLevel))
        {
            return;
        }

        IsDLevelUpdating = true;
        try
        {
            await _dLevelOperation.WaitAsync();
            try
            {
                if (!IsConnected || DLevel is not decimal latest
                    || (step > 0 ? latest >= 30m : latest <= -30m))
                {
                    return;
                }

                var requested = Math.Clamp(latest + step, -30m, 30m);
                DLevel = requested;
                await RunCatAsync(() => _cat.SetDLevel(requested));
                DLevel = requested;
            }
            finally
            {
                _dLevelOperation.Release();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            DLevel = null;
            SetStatusError($"Nie udało się ustawić D-LEVEL: {exception.Message}");
        }
        finally
        {
            IsDLevelUpdating = false;
        }
    }

    private async Task RequestDLevelForCurrentFrequencyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await RunCatAsync(_cat.RequestDLevel, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            DLevel = null;
            SetStatusError($"Nie udało się odczytać D-LEVEL: {exception.Message}");
        }
    }

    [RelayCommand]
    private Task IncreaseNoiseBlankerLevelAsync() => ChangeNoiseBlankerLevelAsync(1);

    [RelayCommand]
    private Task DecreaseNoiseBlankerLevelAsync() => ChangeNoiseBlankerLevelAsync(-1);

    private async Task ChangeNoiseBlankerLevelAsync(int step)
    {
        if (!IsConnected || NoiseBlankerLevel is not int level
            || (step > 0 ? !CanIncreaseNoiseBlankerLevel : !CanDecreaseNoiseBlankerLevel))
        {
            return;
        }

        IsNoiseBlankerUpdating = true;
        try
        {
            var requested = Math.Clamp(level + step, 0, 10);
            _confirmedNoiseBlankerLevel = null;
            NoiseBlankerLevel = requested;
            await RunCatAsync(() => _cat.SetNoiseBlankerLevel(requested));
            NoiseBlankerLevel = requested;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            NoiseBlankerLevel = null;
            SetStatusError($"Nie udało się ustawić poziomu NB: {exception.Message}");
        }
        finally
        {
            IsNoiseBlankerUpdating = false;
        }

    }

    [RelayCommand]
    private Task IncreaseDigitalNoiseReductionLevelAsync() => ChangeDigitalNoiseReductionLevelAsync(1);

    [RelayCommand]
    private Task DecreaseDigitalNoiseReductionLevelAsync() => ChangeDigitalNoiseReductionLevelAsync(-1);

    private async Task ChangeDigitalNoiseReductionLevelAsync(int step)
    {
        if (!IsConnected || DigitalNoiseReductionLevel is not int level
            || (step > 0 ? !CanIncreaseDigitalNoiseReductionLevel : !CanDecreaseDigitalNoiseReductionLevel))
        {
            return;
        }

        IsDigitalNoiseReductionUpdating = true;
        try
        {
            var requested = Math.Clamp(level + step, 0, 10);
            _confirmedDigitalNoiseReductionLevel = null;
            DigitalNoiseReductionLevel = requested;
            await RunCatAsync(() => _cat.SetDigitalNoiseReductionLevel(requested));
            DigitalNoiseReductionLevel = requested;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            DigitalNoiseReductionLevel = null;
            SetStatusError($"Nie udało się ustawić poziomu DNR: {exception.Message}");
        }
        finally
        {
            IsDigitalNoiseReductionUpdating = false;
        }

    }

    private async Task RequestNoiseControlLevelsForCurrentFrequencyAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            await RunCatAsync(_cat.RequestNoiseBlankerLevel, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            NoiseBlankerLevel = null;
            SetStatusError($"Nie udało się odczytać poziomu NB: {exception.Message}");
        }

        try
        {
            await RunCatAsync(_cat.RequestDigitalNoiseReductionLevel, cancellationToken);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            DigitalNoiseReductionLevel = null;
            SetStatusError($"Nie udało się odczytać poziomu DNR: {exception.Message}");
        }
    }

    private async Task RefreshReceiverLevelsAsync(int vfoMask, CancellationToken cancellationToken = default)
    {
        var connection = _catOperationsCancellation;
        if (connection is null) return;

        foreach (var (command, vfo) in new[] { ("RG", 0), ("SQ", 0), ("RG", 1), ("SQ", 1) })
        {
            if ((vfoMask & (1 << vfo)) == 0) continue;
            var index = vfo * 2 + (command == "SQ" ? 1 : 0);
            var version = _receiverLevelVersions[index];
            try
            {
                var level = await RunCatAsync(() => _cat.ReadReceiverLevel(command, vfo), cancellationToken);
                if (!cancellationToken.IsCancellationRequested && IsConnected
                    && ReferenceEquals(connection, _catOperationsCancellation)
                    && version == _receiverLevelVersions[index])
                {
                    ApplyReceiverLevel(command, vfo, level);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
                or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
            {
                if (ReferenceEquals(connection, _catOperationsCancellation) && !cancellationToken.IsCancellationRequested)
                {
                    if (version == _receiverLevelVersions[index]) ApplyReceiverLevel(command, vfo, null);
                    SetStatusError($"Nie udało się odczytać {command}{vfo}: {exception.Message}");
                }
            }
        }
    }

    private void ApplyReceiverLevel(string command, int vfo, int? level)
    {
        var index = vfo * 2 + (command == "SQ" ? 1 : 0);
        var current = (command, vfo) switch
        {
            ("RG", 0) => MainRfGainLevel,
            ("RG", 1) => SubRfGainLevel,
            ("SQ", 0) => MainSquelchLevel,
            ("SQ", 1) => SubSquelchLevel,
            _ => throw new ArgumentOutOfRangeException(nameof(command))
        };
        // Even an unchanged CAT observation must supersede an older in-flight read.
        if (current == level) _receiverLevelVersions[index]++;
        switch (command, vfo)
        {
            case ("RG", 0): MainRfGainLevel = level; break;
            case ("RG", 1): SubRfGainLevel = level; break;
            case ("SQ", 0): MainSquelchLevel = level; break;
            case ("SQ", 1): SubSquelchLevel = level; break;
        }
    }

    private async Task MonitorSettingConfirmationsAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Volatile.Read(ref _amcConfirmationDeadline) != 0
                    || Volatile.Read(ref _microphoneEqualizerConfirmationDeadline) != 0
                    || Volatile.Read(ref _clarConfirmationDeadlines[0, 0]) != 0
                    || Volatile.Read(ref _clarConfirmationDeadlines[0, 1]) != 0
                    || Volatile.Read(ref _clarConfirmationDeadlines[1, 0]) != 0
                    || Volatile.Read(ref _clarConfirmationDeadlines[1, 1]) != 0)
                    Dispatcher.UIThread.Post(CheckNewSettingConfirmations);
                CancellationTokenSource? requestCancellation = null;
                lock (_transmitMeterSync)
                {
                    if (IsTransmitting)
                    {
                        requestCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                        _transmitMeterRequestCancellation = requestCancellation;
                    }
                }
                if (requestCancellation is not null)
                {
                    using (requestCancellation)
                    {
                        try
                        {
                            foreach (var meterCode in new[] { 4, 5, 6 })
                            {
                                requestCancellation.Token.ThrowIfCancellationRequested();
                                try
                                {
                                    if (!await TryRunCatAsync(
                                        () => _requestTransmitMeterReading(meterCode, requestCancellation.Token),
                                        requestCancellation.Token))
                                        break;
                                }
                                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                                {
                                    break;
                                }
                                catch (Exception exception) when (exception is IOException or TimeoutException
                                    or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
                                {
                                    _cat.Diagnostics.Record("poll.failed", source: nameof(MonitorSettingConfirmationsAsync),
                                        reason: $"Transmit meter {meterCode} poll failed: {exception.Message}", critical: true);
                                    break;
                                }
                            }
                        }
                        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                        {
                        }
                        finally
                        {
                            lock (_transmitMeterSync)
                            {
                                if (ReferenceEquals(_transmitMeterRequestCancellation, requestCancellation))
                                    _transmitMeterRequestCancellation = null;
                            }
                        }
                    }
                }
                await Task.Delay(500, cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested
            || _catOperationsCancellation?.IsCancellationRequested == true)
        {
        }
        catch (Exception) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception exception)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (IsConnected)
                {
                    SetStatusError($"Błąd monitorowania potwierdzeń CAT: {exception.Message}");
                }
            });
        }
    }

    private async Task StopConfirmationMonitorAsync()
    {
        var cancellation = _confirmationMonitorCancellation;
        if (cancellation is null)
        {
            return;
        }

        _confirmationMonitorCancellation = null;
        cancellation.Cancel();
        if (_confirmationMonitorTask is not null)
        {
            await _confirmationMonitorTask;
        }

        cancellation.Dispose();
        _confirmationMonitorTask = null;
    }

    private static string? GetFuncKnobOptionName(int functionCode) => functionCode switch
    {
        0x01 => "D-LEVEL",
        0x04 => "CONTRAST",
        0x05 => "DIMMER",
        0x07 => "MIC GAIN",
        0x08 => "PROC LEVEL",
        0x09 => "AMC LEVEL",
        0x0A => "VOX GAIN",
        0x0D => "RF POWER",
        0x0E => "MONI LEVEL",
        _ => null
    };

    private void ApplyFuncKnobFromRadio(int functionCode)
    {
        _funcKnobCode = functionCode;
        var optionName = GetFuncKnobOptionName(functionCode);
        if (optionName is not null)
        {
            _isApplyingFuncKnobFromRadio = true;
            try
            {
                SelectedFuncKnobOption = optionName;
            }
            finally
            {
                _isApplyingFuncKnobFromRadio = false;
            }
        }
        else
        {
            _isApplyingFuncKnobFromRadio = true;
            try
            {
                var unknownOption = $"INNA ({functionCode:X})";
                if (!FuncKnobOptions.Contains(unknownOption))
                {
                    FuncKnobOptions.Add(unknownOption);
                }
                SelectedFuncKnobOption = unknownOption;
            }
            finally
            {
                _isApplyingFuncKnobFromRadio = false;
            }
        }
    }

    private void ApplyTuningSpeedFromRadio(int speedCode)
    {
        _isApplyingTuningSpeedFromRadio = true;
        try
        {
            SelectedTuningSpeed = speedCode switch
            {
                0 => 1,
                1 => 0,
                2 => 2,
                _ => throw new ArgumentOutOfRangeException(nameof(speedCode))
            };
        }
        finally
        {
            _isApplyingTuningSpeedFromRadio = false;
        }
    }

    private async void SetTuningSpeed(int selectedSpeed)
    {
        if (_isApplyingTuningSpeedFromRadio || !IsConnected || selectedSpeed is < 0 or > 2)
        {
            return;
        }

        var speedCode = selectedSpeed switch
        {
            0 => 1,
            1 => 0,
            2 => 2,
            _ => throw new ArgumentOutOfRangeException(nameof(selectedSpeed))
        };

        try
        {
            await RunCatAsync(() => _cat.SetTuningSpeed(speedCode));
            StatusMessage = string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatusError($"Nie udało się ustawić szybkości strojenia: {exception.Message}");
        }
    }

    private async void SetFuncKnobOption(string? optionName)
    {
        if (_isApplyingFuncKnobFromRadio || !IsConnected || optionName is null)
        {
            return;
        }

        var functionCode = optionName switch
        {
            "D-LEVEL" => 0x01,
            "CONTRAST" => 0x04,
            "DIMMER" => 0x05,
            "MIC GAIN" => 0x07,
            "PROC LEVEL" => 0x08,
            "AMC LEVEL" => 0x09,
            "VOX GAIN" => 0x0A,
            "RF POWER" => 0x0D,
            "MONI LEVEL" => 0x0E,
            _ => (int?)null
        };

        if (functionCode is not int code)
        {
            return;
        }

        try
        {
            await RunCatAsync(() => _cat.SetFuncKnobFunction(code));
            _funcKnobCode = code;
            StatusMessage = string.Empty;
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatusError($"Nie udało się ustawić funkcji pokrętła FUNC: {exception.Message}");
        }
    }

    private void ApplyRadioReadings(
        (int MainFrequencyHz, int SubFrequencyHz, bool IsTransmitting) readings,
        int transmitVfo,
        (char Main, char Sub) vfoModes,
        (bool Main, bool Sub) vfoMemoryModes,
        (int Main, int Sub) audioGains)
    {
        var mainMode = GetModeDisplay(vfoModes.Main)
            ?? throw new InvalidDataException($"Nieobsługiwany kod CAT MD0: {vfoModes.Main}.");
        var subMode = GetModeDisplay(vfoModes.Sub)
            ?? throw new InvalidDataException($"Nieobsługiwany kod CAT MD1: {vfoModes.Sub}.");

        UpdateFrequency(0, readings.MainFrequencyHz);
        UpdateFrequency(1, readings.SubFrequencyHz);
        UpdateMode(0, vfoModes.Main, mainMode);
        UpdateMode(1, vfoModes.Sub, subMode);
        UpdateVfoMemoryMode(0, vfoMemoryModes.Main);
        UpdateVfoMemoryMode(1, vfoMemoryModes.Sub);
        SetAudioGainFromRadio(0, audioGains.Main);
        SetAudioGainFromRadio(1, audioGains.Sub);
        IsTransmitting = readings.IsTransmitting;
        TransmitVfo = transmitVfo;
        ClearTransmitMeterReadings();
        ClearSMeterReading();
    }

    private void OnAutoInformationReceived(string message)
    {
        var connection = _catOperationsCancellation;
        var afterSwapSend = Volatile.Read(ref _apiVfoSwapSent) != 0;
        Dispatcher.UIThread.Post(() =>
        {
            if (!ReferenceEquals(connection, _catOperationsCancellation))
            {
                RecordMeterDrop(message, "connection changed before UI dispatch");
                return;
            }
            if (Volatile.Read(ref _apiVfoSwapInProgressCount) > 0 && IsVfoStateAutoInformation(message)
                && (Volatile.Read(ref _apiVfoSwapRequireSent) == 0 || afterSwapSend))
            {
                _apiVfoSwapFrames!.Add(message);
                if (TryParseVfoInformation(message, out var vfo, out _, out _, out _))
                {
                    _apiVfoSwapInformationMask |= 1 << vfo;
                    if (_apiVfoSwapInformationMask == 3)
                        _apiVfoSwapCompletion!.TrySetResult(true);
                }
                return;
            }

            if ((IsConnected || _isInitializingSplit && message.StartsWith("ST", StringComparison.OrdinalIgnoreCase))
                && !_powerOffRequested)
            {
                ApplyAutoInformation(message);
            }
            else
            {
                RecordMeterDrop(message, _powerOffRequested ? "power off requested" : "not connected");
            }
        });
    }

    private void OnTransmitMeterReceived(string message, CancellationToken cancellationToken)
    {
        var connection = _catOperationsCancellation;
        var generation = Interlocked.Read(ref _transmitMeterGeneration);
        Dispatcher.UIThread.Post(() =>
        {
            if (cancellationToken.IsCancellationRequested
                || generation != Interlocked.Read(ref _transmitMeterGeneration))
            {
                RecordMeterDrop(message, "transmit poll cancelled");
                return;
            }
            if (!ReferenceEquals(connection, _catOperationsCancellation) || !IsConnected || _powerOffRequested || !IsTransmitting)
            {
                RecordMeterDrop(message, "transmit session or connection ended");
                return;
            }
            ApplyAutoInformation(message);
        });
    }

    private void RecordMeterDrop(string message, string reason)
    {
        if (_meterDiagnosticsEnabled && message.StartsWith("RM", StringComparison.OrdinalIgnoreCase))
            _cat.Diagnostics.Record("meter.dropped", frame: $"{message};", source: "viewmodel",
                reason: $"state={(IsTransmitting ? "TX" : "RX")} reason={reason}", inheritOperationContext: false);
    }

    private static bool IsVfoStateAutoInformation(string message) =>
        message.StartsWith("IF", StringComparison.OrdinalIgnoreCase)
        || message.StartsWith("OI", StringComparison.OrdinalIgnoreCase)
        || message.StartsWith("FA", StringComparison.OrdinalIgnoreCase)
        || message.StartsWith("FB", StringComparison.OrdinalIgnoreCase)
        || message.StartsWith("MD", StringComparison.OrdinalIgnoreCase)
        || message.StartsWith("VM", StringComparison.OrdinalIgnoreCase)
        || message.StartsWith("AG", StringComparison.OrdinalIgnoreCase);

    private void OnAutoInformationError(Exception exception)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (IsConnected && !_powerOffRequested)
            {
                SetStatusError($"Błąd odbioru Auto Information CAT: {exception.Message}");
            }
        });
    }

    private void OnCatFrameLogged(string frame)
    {
        var singleLineFrame = frame.Replace("\r", "\\r").Replace("\n", "\\n");
        var line = $"{DateTime.Now:HH:mm:ss.fff} {DescribeCatFrame(singleLineFrame)}";
        Dispatcher.UIThread.Post(() =>
        {
            _catLogLines.Enqueue(line);
            while (_catLogLines.Count > MaximumCatLogLines)
            {
                _catLogLines.Dequeue();
                CatLogOldestLineRemoved?.Invoke();
            }

            CatLogLineAdded?.Invoke(line);
            CatLog = string.Join(Environment.NewLine, _catLogLines);
        });
    }

    private void OnCatDiagnosticsStorageError(Exception exception)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_isDisposed)
            {
                CatLogFileError = $"Nie można zapisać diagnostyki CAT; komunikacja radiowa jest niezależna od zapisu: {exception.Message}";
            }
        });
    }

    private static string DescribeCatFrame(string frame)
    {
        const string receivePrefix = "[RX] ";
        if (!frame.StartsWith(receivePrefix, StringComparison.Ordinal))
        {
            return frame;
        }

        var message = frame.Substring(receivePrefix.Length).TrimEnd(';');
        if (message.StartsWith("UNAVAILABLE command=", StringComparison.Ordinal))
            return $"{frame} — {Localize("ustawienie niedostępne w bieżącej konfiguracji", "setting unavailable in the current configuration")}";
        if (message.Equals("TX", StringComparison.OrdinalIgnoreCase))
        {
            return $"{frame} — {Localize("zdarzenie rozpoczęcia nadawania", "transmit start event")}";
        }

        if (TryParseTransmitStatus(message, out var isTransmitting))
        {
            return $"{frame} — {Localize($"stan nadawania: {(isTransmitting ? "aktywne" : "nieaktywne")}",
                $"transmit state: {(isTransmitting ? "active" : "inactive")}")}";
        }

        if (message.Equals("RX", StringComparison.OrdinalIgnoreCase))
        {
            return $"{frame} — {Localize("zdarzenie powrotu do odbioru", "return to receive event")}";
        }

        if (message.StartsWith("RI", StringComparison.OrdinalIgnoreCase)
            && message.Length == 10 && message[5] is '0' or '1' or '2')
        {
            return $"{frame} — {Localize("status radia, TX", "radio status, TX")}: {(message[5] == '1' ? Localize("aktywne", "active") : Localize("nieaktywne", "inactive"))}";
        }

        if (TryParseTransmitVfo(message, out var transmitVfo))
        {
            return $"{frame} — {Localize("VFO nadawcze", "transmit VFO")}: {(transmitVfo == 0 ? "MAIN" : "SUB")}";
        }

        if (message.Length == 3
            && message.StartsWith("BI", StringComparison.OrdinalIgnoreCase)
            && message[2] is '0' or '1')
        {
            return $"{frame} — {Localize($"stan informacji pasma CAT: {message[2]}",
                $"CAT band information state: {message[2]}")}";
        }

        if (TryParseVfoMode(message, out var modeVfo, out var modeDisplay))
        {
            return $"{frame} — {Localize("tryb", "mode")} {(modeVfo == 0 ? "MAIN" : "SUB")}: {modeDisplay}";
        }

        if (TryParseVfoAudioGain(message, out var audioGainVfo, out var audioGain))
        {
            return $"{frame} — {Localize("głośność", "volume")} {(audioGainVfo == 0 ? "MAIN" : "SUB")}: {FormatAudioGainDisplay(audioGain)} (CAT: {audioGain}/255)";
        }

        if (TryParseVfoInformation(message, out var informationVfo, out var informationFrequency, out var informationMode, out var source))
        {
            var memoryDisplay = source switch
            {
                VfoSource.Vfo => "VFO",
                VfoSource.Memory => "MEM",
                VfoSource.MemoryTune => "MT",
                _ => "CAT P"
            };
            return $"{frame} — {Localize("stan VFO", "VFO state")} {(informationVfo == 0 ? "MAIN" : "SUB")}: {FormatFrequency(informationFrequency)}, {GetModeDisplay(informationMode)}, {memoryDisplay}";
        }

        if (CatSerialConnection.TryParseMeterDetector(message, out var isPeak))
        {
            return $"{frame} — {Localize("detektor miernika", "meter detector")}: {(isPeak ? "PEAK" : "AVG")}";
        }

        if (CatSerialConnection.TryParseRfPower(message, out var rfPower))
        {
            return $"{frame} — {Localize("ustawiona moc RF", "RF power set to")}: {rfPower} W";
        }

        if (CatSerialConnection.TryParseRfPowerLimit(message, out var powerLimitItem, out var maximumRfPower))
        {
            return $"{frame} — {Localize("limit mocy RF, pozycja CAT", "RF power limit, CAT item")} {powerLimitItem}: {maximumRfPower} W";
        }

        if (CatSerialConnection.TryParseFuncKnobFunction(message, out var funcKnobCode))
        {
            var function = GetFuncKnobOptionName(funcKnobCode)
                ?? $"{Localize("inna", "other")} ({char.ToUpperInvariant(message[3])})";
            return $"{frame} — {Localize("funkcja pokrętła FUNC", "FUNC knob function")}: {function}";
        }

        if (CatSerialConnection.TryParseTuningSpeed(message, out var tuningSpeedCode))
        {
            var tuningSpeed = tuningSpeedCode switch
            {
                0 => Localize("normalne", "normal"),
                1 => Localize("wolne", "slow"),
                _ => Localize("szybkie", "fast")
            };
            return $"{frame} — {Localize("szybkość strojenia", "dial tuning speed")}: {tuningSpeed}";
        }

        if (CatSerialConnection.TryParseDLevel(message, out var dLevel))
        {
            return $"{frame} — D-LEVEL: {dLevel:+0.0;-0.0;+0.0} dB";
        }

        if (CatSerialConnection.TryParseAmcLevel(message, out var amcLevel))
            return $"{frame} — AMC LEVEL: {amcLevel}";

        if (CatSerialConnection.TryParseMicrophoneEqualizerEnabled(message, out var microphoneEqualizer))
            return $"{frame} — MIC EQ: {(microphoneEqualizer ? "ON" : "OFF")}";

        if (CatSerialConnection.TryParseProcessorLevel(message, out var processorLevel))
        {
            return $"{frame} — {Localize("poziom PROC", "PROC level")}: {processorLevel}";
        }

        if (CatSerialConnection.TryParseProcessorEnabled(message, out var processorEnabled))
        {
            var state = processorEnabled ? Localize("włączony", "on") : Localize("wyłączony", "off");
            return $"{frame} — {Localize("stan PROC", "PROC state")}: {state}";
        }

        if (CatSerialConnection.TryParseNoiseControlLevel(message, "NL", out var noiseBlankerLevel))
        {
            return $"{frame} — {Localize("poziom NB", "NB level")}: {noiseBlankerLevel}";
        }

        if (CatSerialConnection.TryParseNoiseControlLevel(message, "RL", out var digitalNoiseReductionLevel))
        {
            return $"{frame} — {Localize("poziom DNR", "DNR level")}: {digitalNoiseReductionLevel}";
        }

        if ((message.StartsWith("FA", StringComparison.OrdinalIgnoreCase)
                || message.StartsWith("FB", StringComparison.OrdinalIgnoreCase))
            && message.Length == 11
            && int.TryParse(message.AsSpan(2, 9), out var frequency))
        {
            var vfo = message.StartsWith("FA", StringComparison.OrdinalIgnoreCase) ? "MAIN" : "SUB";
            return $"{frame} — {Localize("częstotliwość VFO", "VFO frequency")} {vfo}: {FormatFrequency(frequency)}";
        }

        if (CatSerialConnection.TryParseMeterReading(
            message,
            out var meterCode,
            out var value,
            out var additionalValue))
        {
            return meterCode switch
            {
                4 => $"{frame} — ALC: {ConvertAlcReading(value)}% {Localize($"(wartość CAT: {value}, dodatkowa: {additionalValue})", $"(CAT value: {value}, additional: {additionalValue})")}",
                5 => $"{frame} — {Localize("moc PO", "PO power")}: {Math.Round(ConvertPowerReading(value), MidpointRounding.AwayFromZero):0} W {Localize($"(wartość CAT: {value}, dodatkowa: {additionalValue})", $"(CAT value: {value}, additional: {additionalValue})")}",
                6 => $"{frame} — SWR: {ConvertSwrReading(value):0.0}:1 {Localize($"(wartość CAT: {value}, dodatkowa: {additionalValue})", $"(CAT value: {value}, additional: {additionalValue})")}",
                1 or 2 => $"{frame} — {Localize("S-metr", "S-meter")} {(meterCode == 1 ? "MAIN" : "SUB")}: P2={value} ({FormatSMeterValue(value)}; {Localize("dodatkowa", "additional")}: {additionalValue})",
                _ => $"{frame} — {Localize($"odczyt miernika CAT, kod: {meterCode}, wartość: {value}, dodatkowa: {additionalValue}", $"CAT meter reading, code: {meterCode}, value: {value}, additional: {additionalValue}")}"
            };
        }

        if (message.StartsWith("MS", StringComparison.OrdinalIgnoreCase)
            && message.Length == 4
            && int.TryParse(message.AsSpan(2, 1), out var mainMeter)
            && int.TryParse(message.AsSpan(3, 1), out var subMeter)
            && mainMeter is >= 0 and <= 5 && subMeter is >= 0 and <= 5)
        {
            return $"{frame} — {Localize("wybrane mierniki", "selected meters")}: MAIN {MeterOptionViewModel.GetLabel(mainMeter)}, SUB {MeterOptionViewModel.GetLabel(subMeter)}";
        }

        if (TryDescribeAdditionalCatFrame(message, out var description))
        {
            return $"{frame} — {description}";
        }

        return $"{frame} — {Localize("nierozpoznana ramka CAT", "unrecognized CAT frame")}";
    }

    private static bool TryDescribeAdditionalCatFrame(string message, out string description)
    {
        description = string.Empty;

        if (CatSerialConnection.TryParseSplitState(message, out var isSplit))
        {
            description = Localize(
                $"SPLIT: {(isSplit ? "włączony" : "wyłączony")}",
                $"SPLIT: {(isSplit ? "on" : "off")}");
            return true;
        }

        if (message.StartsWith("EX06", StringComparison.OrdinalIgnoreCase)
            && message.Length > 8
            && int.TryParse(message.AsSpan(4, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var group)
            && group is >= 2 and <= 5
            && int.TryParse(message.AsSpan(6, 2), NumberStyles.None, CultureInfo.InvariantCulture, out var parameter))
        {
            description = Localize(
                $"ustawienie rozszerzone CAT — grupa {group:D2}, parametr {parameter:D2}: {message[8..]}",
                $"extended CAT setting — group {group:D2}, parameter {parameter:D2}: {message[8..]}");
            return true;
        }

        if (message.Equals("FR00", StringComparison.OrdinalIgnoreCase)
            || message.Equals("FR01", StringComparison.OrdinalIgnoreCase))
        {
            description = Localize(
                $"tryb odbioru: {(message[3] == '0' ? "podwójny" : "pojedynczy")}",
                $"receive mode: {(message[3] == '0' ? "dual" : "single")}");
            return true;
        }

        if (message.StartsWith("GT", StringComparison.OrdinalIgnoreCase)
            && message.Length == 4
            && int.TryParse(message.AsSpan(2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            description = Localize($"ustawienie AGC (GT): {message[2..]}", $"AGC setting (GT): {message[2..]}");
            return true;
        }

        if (message.StartsWith("IS", StringComparison.OrdinalIgnoreCase)
            && message.Length == 9
            && message[4] == '-'
            && int.TryParse(message.AsSpan(2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out _)
            && int.TryParse(message.AsSpan(5, 4), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            description = Localize($"przesunięcie IF (IS): {message[2..]}", $"IF shift (IS): {message[2..]}");
            return true;
        }

        if (message.StartsWith("KP", StringComparison.OrdinalIgnoreCase)
            && message.Length == 4
            && int.TryParse(message.AsSpan(2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            description = Localize($"ton klucza CW (KP): {message[2..]} (wartość CAT)", $"CW key tone (KP): {message[2..]} (CAT value)");
            return true;
        }

        if (message.StartsWith("KS", StringComparison.OrdinalIgnoreCase)
            && message.Length == 5
            && int.TryParse(message.AsSpan(2, 3), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            description = Localize($"szybkość klucza CW (KS): {message[2..]} WPM", $"CW key speed (KS): {message[2..]} WPM");
            return true;
        }

        if (CatSerialConnection.TryParseMicrophoneGain(message, out var microphoneGain))
        {
            description = Localize($"wzmocnienie mikrofonu (MG): {microphoneGain}", $"microphone gain (MG): {microphoneGain}");
            return true;
        }

        if (message.StartsWith("PA", StringComparison.OrdinalIgnoreCase)
            && message.Length == 4
            && message[2] is >= '0' and <= '2'
            && message[3] is '0' or '1')
        {
            description = Localize(
                $"przedwzmacniacz RF (PA), parametr {message[2]}: {message[3]}",
                $"RF preamplifier (PA), parameter {message[2]}: {message[3]}");
            return true;
        }

        if (message.StartsWith("RG", StringComparison.OrdinalIgnoreCase)
            && message.Length == 6
            && message[2] == '0'
            && int.TryParse(message.AsSpan(3, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var rfGain))
        {
            description = Localize($"wzmocnienie RF (RG): {rfGain}", $"RF gain (RG): {rfGain}");
            return true;
        }

        if (message.StartsWith("SD", StringComparison.OrdinalIgnoreCase)
            && message.Length == 4
            && int.TryParse(message.AsSpan(2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            description = Localize($"opóźnienie CW Break-in (SD): {message[2..]}", $"CW break-in delay (SD): {message[2..]}");
            return true;
        }

        if (message.StartsWith("SH", StringComparison.OrdinalIgnoreCase)
            && message.Length == 6
            && int.TryParse(message.AsSpan(2, 4), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            description = Localize($"szerokość filtru (SH): {message[2..]}", $"filter width (SH): {message[2..]}");
            return true;
        }

        if (message.StartsWith("SQ", StringComparison.OrdinalIgnoreCase)
            && message.Length == 6
            && int.TryParse(message.AsSpan(2, 4), NumberStyles.None, CultureInfo.InvariantCulture, out var squelchLevel))
        {
            description = Localize($"poziom squelch (SQ): {squelchLevel}", $"squelch level (SQ): {squelchLevel}");
            return true;
        }

        if (message.StartsWith("SS", StringComparison.OrdinalIgnoreCase)
            && message.Length is 8 or 9)
        {
            description = Localize($"ustawienia Spectrum Scope (SS): {message[2..]}", $"Spectrum Scope settings (SS): {message[2..]}");
            return true;
        }

        if (message.StartsWith("VD", StringComparison.OrdinalIgnoreCase)
            && message.Length == 4
            && int.TryParse(message.AsSpan(2, 2), NumberStyles.None, CultureInfo.InvariantCulture, out _))
        {
            description = Localize($"opóźnienie VOX/DATA (VD): {message[2..]}", $"VOX/DATA delay (VD): {message[2..]}");
            return true;
        }

        if (message.StartsWith("VG", StringComparison.OrdinalIgnoreCase)
            && message.Length == 5
            && int.TryParse(message.AsSpan(2, 3), NumberStyles.None, CultureInfo.InvariantCulture, out var voxGain))
        {
            description = Localize($"czułość VOX (VG): {voxGain}", $"VOX gain (VG): {voxGain}");
            return true;
        }

        if (message.StartsWith("FD", StringComparison.OrdinalIgnoreCase)
            && message.Length == 14
            && int.TryParse(message.AsSpan(2, 12), NumberStyles.None, CultureInfo.InvariantCulture, out var frequency))
        {
            description = Localize($"częstotliwość VFO (FD): {FormatFrequency(frequency)}", $"VFO frequency (FD): {FormatFrequency(frequency)}");
            return true;
        }

        return false;
    }

    private void ApplyAutoInformation(string message)
    {
        try
        {
            if (message.StartsWith("AC", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseTunerState(message, out var enabled))
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT tunera: {message};");
                _tunerEnabled = enabled;
                RefreshTunerAlert();
                return;
            }

            if (message.StartsWith("EX030701", StringComparison.OrdinalIgnoreCase)
                || message.StartsWith("EX030702", StringComparison.OrdinalIgnoreCase)
                || message.StartsWith("EX030704", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseTunerConfiguration(message, out var item, out var value))
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT ustawienia tunera: {message};");
                var contextChanged = item == 4
                    ? _tunerAntenna is int previousAntenna && previousAntenna != value
                    : _tunerAntenna == item - 1 && _tunerTypes[item - 1] is int previousType && previousType != value;
                if (item == 4)
                    _tunerAntenna = value;
                else
                    _tunerTypes[item - 1] = value;
                if (contextChanged)
                {
                    _tunerEnabled = null;
                    if (_tunerInitializationCompleted && _catOperationsCancellation is { } connection)
                        _ = RefreshTunerStateAsync(connection);
                }
                RefreshTunerAlert();
                return;
            }

            if (message.StartsWith("CF", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseClarifier(message, out var clarVfo, out var clarKind, out var clarValue))
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT CLAR: {message};");
                ApplyClarifierState(clarVfo, clarKind, clarValue);
                return;
            }

            if (message.StartsWith("SF", StringComparison.OrdinalIgnoreCase)
                && CatSerialConnection.TryParseFuncKnobFunction(message, out var funcKnobCode))
            {
                ApplyFuncKnobFromRadio(funcKnobCode);
                return;
            }

            if (message.StartsWith("BC", StringComparison.OrdinalIgnoreCase)
                || message.StartsWith("GT", StringComparison.OrdinalIgnoreCase))
            {
                if (message.Length != 4 || message[2] is not ('0' or '1'))
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT: {message};");
                var vfo = message[2] - '0';
                if (message.StartsWith("BC", StringComparison.OrdinalIgnoreCase))
                {
                    if (!CatSerialConnection.TryParseDigitalNotch(message, vfo, out var enabled))
                        throw new InvalidDataException($"Nieoczekiwana ramka CAT DNF: {message};");
                    ApplyDnfState(vfo, enabled);
                }
                else
                {
                    if (!CatSerialConnection.TryParseAgcMode(message, vfo, out var mode))
                        throw new InvalidDataException($"Nieoczekiwana ramka CAT AGC: {message};");
                    ApplyAgcState(vfo, mode);
                }
                return;
            }

            if (message.StartsWith("FN", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseTuningSpeed(message, out var speedCode))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT szybkości strojenia: {message};");
                }

                ApplyTuningSpeedFromRadio(speedCode);
                return;
            }

            if (message.StartsWith("SS04", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseDLevel(message, out var level))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT D-LEVEL: {message};");
                }

                DLevel = level;
                return;
            }

            if (message.StartsWith("MG", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseMicrophoneGain(message, out var level))
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT MIC GAIN: {message};");
                _microphoneGainVersion++;
                MicrophoneGainLevel = level;
                return;
            }

            if (message.StartsWith("AO", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseAmcLevel(message, out var level))
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT AMC LEVEL: {message};");
                _amcVersion++;
                if (_requestedAmcLevel == level)
                {
                    _requestedAmcLevel = null;
                    Volatile.Write(ref _amcConfirmationDeadline, 0);
                }
                AmcLevel = level;
                return;
            }

            if (message.StartsWith("PR1", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseMicrophoneEqualizerEnabled(message, out var enabled))
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT MIC EQ: {message};");
                _microphoneEqualizerVersion++;
                if (_expectedMicrophoneEqualizer == enabled)
                {
                    _expectedMicrophoneEqualizer = null;
                    Volatile.Write(ref _microphoneEqualizerConfirmationDeadline, 0);
                }
                MicrophoneEqualizerEnabled = enabled;
                return;
            }

            if (message.StartsWith("PL", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseProcessorLevel(message, out var level))
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT poziomu PROC: {message};");
                _processorLevelVersion++;
                ProcessorLevel = level;
                return;
            }

            if (message.StartsWith("PR0", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseProcessorEnabled(message, out var enabled))
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT stanu PROC: {message};");
                ProcessorEnabled = enabled;
                return;
            }

            if (message.StartsWith("NL", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseNoiseControlLevel(message, "NL", out var level))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT poziomu NB: {message};");
                }

                _confirmedNoiseBlankerLevel = level;
                NoiseBlankerLevel = level;
                return;
            }

            if (message.StartsWith("RL0", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseNoiseControlLevel(message, "RL", out var level))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT poziomu DNR: {message};");
                }

                _confirmedDigitalNoiseReductionLevel = level;
                DigitalNoiseReductionLevel = level;
                return;
            }

            if (message.Equals("TX", StringComparison.OrdinalIgnoreCase))
            {
                SetTransmitState(true);
                return;
            }

            if (message.Equals("RX", StringComparison.OrdinalIgnoreCase))
            {
                SetTransmitState(false);
                return;
            }

            if (message.StartsWith("ST", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseSplitState(message, out var isSplit))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT SPLIT: {message};");
                }

                ApplySplitFromRadio(isSplit);
                return;
            }

            if (TryParseTransmitStatus(message, out var isTransmitting))
            {
                SetTransmitState(isTransmitting);
                return;
            }

            if (message.Length == 3
                && message.StartsWith("BI", StringComparison.OrdinalIgnoreCase)
                && message[2] is '0' or '1')
            {
                return;
            }

            if (message.StartsWith("AG", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseVfoAudioGain(message, out var vfo, out var audioGain))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT AG: {message};");
                }

                RememberAudioGainStateBeforeRadioUpdate(vfo);
                SetAudioGainFromRadio(vfo, audioGain);
                return;
            }

            if (message.StartsWith("RG", StringComparison.OrdinalIgnoreCase)
                || message.StartsWith("SQ", StringComparison.OrdinalIgnoreCase))
            {
                var command = message[..2].ToUpperInvariant();
                if (!CatSerialConnection.TryParseReceiverLevel(message, command, out var vfo, out var level))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT {command}: {message};");
                }
                ApplyReceiverLevel(command, vfo, level);
                return;
            }

            if (message.StartsWith("PC", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseRfPower(message, out var watts))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT mocy SPA-1: {message};");
                }

                ApplyRfPowerFromRadio(watts);
                _rfPowerReadCompletion?.TrySetResult(watts);
                return;
            }

            if (message.StartsWith("EX0307", StringComparison.OrdinalIgnoreCase)
                && message.Length >= 8
                && int.TryParse(message.AsSpan(6, 2), out var powerLimitItem)
                && powerLimitItem is >= 5 and <= 11)
            {
                if (!CatSerialConnection.TryParseRfPowerLimit(message, out var item, out var watts))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT limitu mocy: {message};");
                }

                _rfPowerLimits[item] = watts;
                RefreshRfPowerControls();
                return;
            }

            if (message.StartsWith("EX030513", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseMeterDetector(message, out var isPeak))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT detektora miernika: {message};");
                }

                if (IsConnected)
                {
                    IsPeakMeterDetector = isPeak;
                    if (isPeak == _requestedPeakMeterDetector)
                    {
                        _meterDetectorReadCompletion?.TrySetResult(isPeak);
                    }
                }

                return;
            }

            if (message.StartsWith("SH", StringComparison.OrdinalIgnoreCase)
                && (message.Length == 6))
            {
                var vfo = message[2] == '1' ? 1 : 0;
                if (CatSerialConnection.TryParseWidth(message, vfo, out var widthCode))
                {
                    if (!IgnoreStaleReceiverFilterAutoInformation(vfo, "filter.width", widthCode: widthCode))
                    {
                        var current = vfo == 0 ? _mainFilterState : _subFilterState;
                        SetReceiverFilterState(vfo,
                            (current ?? new ReceiverFilterCatState(0, 0, false, null, false, null))
                            with { WidthCode = widthCode });
                    }
                }
                return;
            }

            if (message.StartsWith("IS", StringComparison.OrdinalIgnoreCase)
                && CatSerialConnection.TryParseIfShift(message, message[2] == '1' ? 1 : 0, out var shiftHz))
            {
                var vfo = message[2] == '1' ? 1 : 0;
                if (!IgnoreStaleReceiverFilterAutoInformation(vfo, "filter.shift", shiftHz: shiftHz))
                {
                    var current = vfo == 0 ? _mainFilterState : _subFilterState;
                    SetReceiverFilterState(vfo,
                        (current ?? new ReceiverFilterCatState(0, 0, false, null, false, null))
                        with { ShiftHz = shiftHz });
                }
                return;
            }

            if (message.StartsWith("BP", StringComparison.OrdinalIgnoreCase) && message.Length == 7)
            {
                var vfo = message[2] == '1' ? 1 : 0;
                if (message[3] == '0'
                    && CatSerialConnection.TryParseManualNotch(message, vfo, out var enabled, out _))
                {
                    if (!IgnoreStaleReceiverFilterAutoInformation(vfo, "filter.notch", enabled: enabled))
                    {
                        var current = vfo == 0 ? _mainFilterState : _subFilterState;
                        SetReceiverFilterState(vfo,
                            (current ?? new ReceiverFilterCatState(0, 0, false, null, false, null))
                            with { NotchEnabled = enabled });
                    }
                }
                else if (message[3] == '1'
                    && CatSerialConnection.TryParseManualNotchFrequency(message, vfo, out var notchHz))
                {
                    if (!IgnoreStaleReceiverFilterAutoInformation(vfo, "filter.notch", frequencyHz: notchHz))
                    {
                        var current = vfo == 0 ? _mainFilterState : _subFilterState;
                        SetReceiverFilterState(vfo,
                            (current ?? new ReceiverFilterCatState(0, 0, false, null, false, null))
                            with { NotchHz = notchHz });
                    }
                }
                return;
            }

            if (message.StartsWith("CO", StringComparison.OrdinalIgnoreCase) && message.Length == 8)
            {
                var vfo = message[2] == '1' ? 1 : 0;
                if (message[3] == '0'
                    && CatSerialConnection.TryParseContour(message, vfo, out var enabled, out _))
                {
                    if (!IgnoreStaleReceiverFilterAutoInformation(vfo, "filter.contour", enabled: enabled))
                    {
                        var current = vfo == 0 ? _mainFilterState : _subFilterState;
                        SetReceiverFilterState(vfo,
                            (current ?? new ReceiverFilterCatState(0, 0, false, null, false, null))
                            with { ContourEnabled = enabled });
                    }
                }
                else if (message[3] == '1'
                    && CatSerialConnection.TryParseContourFrequency(message, vfo, out var contourHz))
                {
                    if (!IgnoreStaleReceiverFilterAutoInformation(vfo, "filter.contour", frequencyHz: contourHz))
                    {
                        var current = vfo == 0 ? _mainFilterState : _subFilterState;
                        SetReceiverFilterState(vfo,
                            (current ?? new ReceiverFilterCatState(0, 0, false, null, false, null))
                            with { ContourFrequencyHz = contourHz });
                    }
                }
                return;
            }

            if (message.StartsWith("MD", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseVfoMode(message, out var vfo, out var modeDisplay))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT MD: {message};");
                }

                UpdateMode(vfo, message[3], modeDisplay);

                return;
            }

            if (message.StartsWith("VM", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseVfoMemoryMode(message, out var vfo, out var isMemory))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT trybu VFO/Memory: {message};");
                }

                UpdateVfoMemoryMode(vfo, isMemory);
                return;
            }

            if (message.StartsWith("IF", StringComparison.OrdinalIgnoreCase)
                || message.StartsWith("OI", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseVfoInformation(message, out var vfo, out var frequency, out var modeCode, out var source)
                    || frequency <= 0)
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT informacji VFO: {message};");
                }

                var vfoSwapDetected = DetectVfoSwap(vfo, frequency);
                if (vfoSwapDetected)
                {
                    ApplyVfoSwap();
                }
                if (!IsActiveEncoderFrequencyChange(vfo, frequency))
                {
                    UpdateFrequency(vfo, frequency);
                }
                if (GetModeDisplay(modeCode) is string modeDisplay)
                {
                    UpdateMode(vfo, modeCode, modeDisplay);
                }
                if (source is VfoSource vfoSource)
                {
                    UpdateVfoMemoryMode(vfo, vfoSource != VfoSource.Vfo, vfoSource == VfoSource.MemoryTune);
                }
                if (vfoSwapDetected)
                {
                    RefreshPinnedFrequencySelections();
                }

                return;
            }

            if (message.StartsWith("FT", StringComparison.OrdinalIgnoreCase))
            {
                if (!TryParseTransmitVfo(message, out var transmitVfo))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT FT: {message};");
                }

                TransmitVfo = transmitVfo;
                RefreshOutOfHamBandAlert();
                return;
            }

            if (message.StartsWith("RI", StringComparison.OrdinalIgnoreCase))
            {
                if (message.Length != 10 || !message.StartsWith("RI0", StringComparison.OrdinalIgnoreCase)
                    || !int.TryParse(message.AsSpan(3, 7), out _)
                    || message[5] is not ('0' or '1' or '2'))
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT RI: {message};");
                }

                SetTransmitState(message[5] == '1');
                return;
            }

            if (message.StartsWith("FA", StringComparison.OrdinalIgnoreCase)
                || message.StartsWith("FB", StringComparison.OrdinalIgnoreCase))
            {
                if (message.Length != 11
                    || !int.TryParse(message.AsSpan(2, 9), NumberStyles.None, CultureInfo.InvariantCulture, out var frequency)
                    || frequency <= 0)
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT częstotliwości: {message};");
                }

                var vfo = message.StartsWith("FA", StringComparison.OrdinalIgnoreCase) ? 0 : 1;
                var vfoSwapDetected = DetectVfoSwap(vfo, frequency);
                if (vfoSwapDetected)
                {
                    ApplyVfoSwap();
                }
                if (!IsActiveEncoderFrequencyChange(vfo, frequency))
                {
                    UpdateFrequency(vfo, frequency);
                }
                if (vfoSwapDetected)
                {
                    RefreshPinnedFrequencySelections();
                }

                return;
            }

            if (message.StartsWith("RM", StringComparison.OrdinalIgnoreCase))
            {
                if (!CatSerialConnection.TryParseMeterReading(
                    message,
                    out var meterCode,
                    out var value,
                    out var additionalValue))
                {
                    if (_meterDiagnosticsEnabled)
                    {
                        var reason = message.Length != 9 ? "invalid length"
                            : !int.TryParse(message.AsSpan(2, 1), NumberStyles.None, CultureInfo.InvariantCulture, out _)
                                || !int.TryParse(message.AsSpan(3, 3), NumberStyles.None, CultureInfo.InvariantCulture, out _)
                                || !int.TryParse(message.AsSpan(6, 3), NumberStyles.None, CultureInfo.InvariantCulture, out _)
                                ? "non-numeric field" : "value out of range";
                        _cat.Diagnostics.Record("meter.invalid", frame: $"{message};", source: "viewmodel",
                            reason: $"state={(IsTransmitting ? "TX" : "RX")} code={(message.Length > 2 ? message[2].ToString() : "?")} reason={reason}",
                            inheritOperationContext: false);
                    }
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT miernika: {message};");
                }

                string? diagnosticOutput = null;
                if (IsTransmitting && meterCode == 5)
                {
                    UpdatePowerReading(value);
                    if (_meterDiagnosticsEnabled) diagnosticOutput = PowerOutputReading;
                }
                else if (IsTransmitting && meterCode == 6)
                {
                    UpdateSwrReading(value);
                    if (_meterDiagnosticsEnabled) diagnosticOutput = SwrReading;
                }
                else if (IsTransmitting && meterCode == 4)
                {
                    UpdateAlcReading(value);
                    if (_meterDiagnosticsEnabled) diagnosticOutput = AlcReading;
                }
                else if (!IsTransmitting && meterCode == 1)
                {
                    UpdateSMeterReading(value);
                    ObserveStatusPanelSMeter(0, value);
                    if (_meterDiagnosticsEnabled) diagnosticOutput = SMeterReading;
                }
                else if (!IsTransmitting && meterCode == 2)
                {
                    SubSMeterRaw = value;
                    SubSMeterReading = FormatSMeterValue(value);
                    ObserveStatusPanelSMeter(1, value);
                    if (_meterDiagnosticsEnabled) diagnosticOutput = SubSMeterReading;
                }

                if (_meterDiagnosticsEnabled)
                {
                    var decision = diagnosticOutput is null
                        ? meterCode is 1 or 2 or 4 or 5 or 6 ? "wrong RX/TX state" : "unhandled meter code"
                        : $"output={diagnosticOutput}";
                    _cat.Diagnostics.Record(diagnosticOutput is null ? "meter.ignored" : "meter.applied",
                        frame: $"{message};", source: "viewmodel",
                        reason: $"state={(IsTransmitting ? "TX" : "RX")} code={meterCode} value={value} additional={additionalValue} {decision}",
                        inheritOperationContext: false);
                }

                return;
            }

            if (message.StartsWith("MS", StringComparison.OrdinalIgnoreCase))
            {
                if (message.Length != 4
                    || !int.TryParse(message.AsSpan(2, 1), out var mainMeter)
                    || !int.TryParse(message.AsSpan(3, 1), out var subMeter)
                    || mainMeter is < 0 or > 6 || subMeter is < 0 or > 6)
                {
                    throw new InvalidDataException($"Nieoczekiwana ramka CAT ustawień mierników: {message};");
                }

                _mainMeterCode = mainMeter;
                _subMeterCode = subMeter;
                UpdateMeterSelection(MainMeters, _mainMeterCode);
                UpdateMeterSelection(SubMeters, _subMeterCode);
                OnPropertyChanged(nameof(MainSelectedMeterLabel));
                OnPropertyChanged(nameof(SubSelectedMeterLabel));
            }
        }
        catch (InvalidDataException exception)
        {
            var error = $"Błąd danych Auto Information CAT: {exception.Message}";
            if (message.StartsWith("PC", StringComparison.OrdinalIgnoreCase))
                _rfPowerReadError = error;
            SetStatusError(error);
        }
    }

    private void ClearTransmitMeterReadings()
    {
        PowerOutputReading = "-- W";
        PowerOutputMeterValue = null;
        SwrReading = "--";
        _swrValue = 0;
        UpdateSwrAlarm(_swrValue);
        OnPropertyChanged(nameof(SwrIndicatorBrush));
        OnPropertyChanged(nameof(SwrMeterValue));
        AlcReading = "-- %";
        AlcPercent = 0;
        AlcMeterValue = null;
    }

    private void UpdateSwrReading(int raw)
    {
        _swrValue = ConvertSwrReading(raw);
        SwrReading = $"{_swrValue:0.0}:1";
        UpdateSwrAlarm(_swrValue);
        OnPropertyChanged(nameof(SwrIndicatorBrush));
        OnPropertyChanged(nameof(SwrMeterValue));
    }

    private void UpdateSwrAlarm(double swr)
    {
        var level = swr > SwrAlarmCriticalThreshold
            ? SwrAlarmLevel.Red
            : swr > SwrWarningThreshold ? SwrAlarmLevel.Orange : SwrAlarmLevel.None;
        if (level == SwrAlarmLevel.None)
        {
            if (!_isSwrAlarmConditionActive) return;
            _isSwrAlarmConditionActive = false;
            _swrAlarmClearStartedAtTimestamp = Stopwatch.GetTimestamp();
            _swrAlarmClearTimer.Interval = TimeSpan.FromSeconds(_swrAlarmTimeoutSeconds);
            _swrAlarmClearTimer.Start();
            RefreshDisplayAlarm();
            return;
        }

        _swrAlarmClearTimer.Stop();
        var wasActive = _isSwrAlarmConditionActive;
        _isSwrAlarmConditionActive = true;
        if (_activeSwrAlarmLevel == level)
        {
            if (!wasActive) RefreshDisplayAlarm();
            return;
        }
        _activeSwrAlarmLevel = level;
        OnPropertyChanged(nameof(IsSwrProgramAlarm));
        RefreshDisplayAlarm();
    }

    private void RefreshDisplayAlarm()
    {
        var orange = new FrequencyColor(0xFF, 0xA5, 0x00);
        var red = new FrequencyColor(0xFF, 0x40, 0x40);
        (string Text, FrequencyColor Color, bool Blinking)? alarm = null;
        var candidates = new (bool Active, AlertOptionViewModel Option, string Text, bool High, bool Blinking)[]
        {
            (IsTunerOffAlert, AlertSettings.TunerOff, "TUNER OFF", AlertSettings.TunerOff.Priority == 1, false),
            (_catDisconnectAlertActive, AlertSettings.CatDisconnect, "CAT Disconnect", AlertSettings.CatDisconnect.Priority == 1, true),
            (_catErrorAlertActive, AlertSettings.CatError, "CAT Error", AlertSettings.CatError.Priority == 1, false),
            (_activeSwrAlarmLevel == SwrAlarmLevel.Red, AlertSettings.Swr, "HI-SWR", true, true),
            (_activeSwrAlarmLevel == SwrAlarmLevel.Orange && _isSwrAlarmConditionActive, AlertSettings.Swr, "HI-SWR", false, false),
            (IsRfPowerWarning, AlertSettings.Power, "DATA-U TX Power", AlertSettings.Power.Priority == 1, false),
            (IsDataUNoiseAlarmActive, AlertSettings.Noise, " Digi NB DNR", AlertSettings.Noise.Priority == 1, false),
            (_activeSwrAlarmLevel == SwrAlarmLevel.Orange && !_isSwrAlarmConditionActive, AlertSettings.Swr, "HI-SWR", false, false),
            (IsSubStartupWarning, AlertSettings.Sub, "TRX ON SUB", AlertSettings.Sub.Priority == 1, false),
            (_sdrDataAlertActive, AlertSettings.Sdr, "NO SDR DATA", AlertSettings.Sdr.Priority == 1, false),
            (IsOutOfHamBandAlert, AlertSettings.OutOfHamBand, "OUT OF HAM BAND", false, false)
        };
        foreach (var high in new[] { true, false })
        {
            foreach (var candidate in candidates)
            {
                if (!candidate.Active || !candidate.Option.Lcd || candidate.High != high) continue;
                alarm = (candidate.Text, high ? red : orange, candidate.Blinking);
                break;
            }
            if (alarm is not null) break;
        }

        if (_displayedAlarm == alarm) return;
        _displayedAlarm = alarm;
        if (alarm is { } current)
        {
            _callsignSerial.SetAlert(current.Text, current.Color, current.Blinking);
        }
        else
        {
            _callsignSerial.ClearAlert();
        }
    }

    internal bool SdrDataAlertActive => _sdrDataAlertActive;

    internal void SetSdrDataAlert(bool active)
    {
        if (_sdrDataAlertActive == active) return;
        _sdrDataAlertActive = active;
        RefreshDisplayAlarm();
    }

    private void UpdateSwrAlarmClearTimer()
    {
        var remaining = TimeSpan.FromSeconds(_swrAlarmTimeoutSeconds)
            - Stopwatch.GetElapsedTime(_swrAlarmClearStartedAtTimestamp);
        _swrAlarmClearTimer.Stop();
        if (remaining <= TimeSpan.Zero)
        {
            ClearSwrAlarm();
            return;
        }

        _swrAlarmClearTimer.Interval = remaining;
        _swrAlarmClearTimer.Start();
    }

    private void OnSwrAlarmClearTimerTick(object? sender, EventArgs e)
    {
        _swrAlarmClearTimer.Stop();
        if (!_isSwrAlarmConditionActive) ClearSwrAlarm();
    }

    private void ClearSwrAlarm()
    {
        _swrAlarmClearTimer.Stop();
        if (_isSwrAlarmConditionActive || _activeSwrAlarmLevel == SwrAlarmLevel.None) return;
        _activeSwrAlarmLevel = SwrAlarmLevel.None;
        OnPropertyChanged(nameof(IsSwrProgramAlarm));
        RefreshDisplayAlarm();
    }

    private void SetTransmitState(bool isTransmitting)
    {
        var previousState = IsTransmitting;
        IsTransmitting = isTransmitting;
        if (isTransmitting)
        {
            ClearSMeterReading();
        }
        else
        {
            ClearTransmitMeterReadings();
        }
        if (_meterDiagnosticsEnabled)
            _cat.Diagnostics.Record("meter.tx_state", source: "viewmodel",
                reason: $"previous={(previousState ? "TX" : "RX")} state={(isTransmitting ? "TX" : "RX")}",
                inheritOperationContext: false);
    }

    private void UpdatePowerReading(int raw)
    {
        var watts = ConvertPowerReading(raw);
        PowerOutputReading = $"{Math.Round(watts, MidpointRounding.AwayFromZero):0} W";
        PowerOutputMeterValue = watts;
    }

    private void UpdateAlcReading(int raw)
    {
        AlcPercent = ConvertAlcReading(raw);
        AlcReading = $"{AlcPercent}%";
        AlcMeterValue = AlcPercent;
    }

    private void ClearRadioReadings()
    {
        _spa1Detected = false;
        _tunerEnabled = null;
        _tunerAntenna = null;
        _tunerTypes[0] = null;
        _tunerTypes[1] = null;
        _tunerInitialReadRequested = false;
        _tunerInitializationCompleted = false;
        RefreshTunerAlert();
        _rfPowerReadError = null;
        _radioTuningState.ClearConfirmations();
        CancelFrequencyRefresh();
        CancelPendingReceiverFilterAdjustment();
        _meterDetectorReadCompletion?.TrySetCanceled();
        _meterDetectorReadCompletion = null;
        CancelRfPowerChange();
        _rfPowerLimits.Clear();
        _rfPowerWatts = null;
        _rfPowerContext = null;
        RefreshRfPowerControls();
        DLevel = null;
        NoiseBlankerLevel = null;
        DigitalNoiseReductionLevel = null;
        ProcessorLevel = null;
        CancelPendingMicrophoneGainRefresh();
        CancelPendingMicrophoneGainAdjustment();
        _microphoneGainChangeRunning = false;
        MicrophoneGainLevel = null;
        ProcessorEnabled = null;
        _pendingAmcLevel = null;
        _requestedAmcLevel = null;
        _amcChangeRunning = false;
        _microphoneEqualizerChangeRunning = false;
        _expectedMicrophoneEqualizer = null;
        Volatile.Write(ref _amcConfirmationDeadline, 0);
        Volatile.Write(ref _microphoneEqualizerConfirmationDeadline, 0);
        AmcLevel = null;
        MicrophoneEqualizerEnabled = null;
        _mainFilterState = null;
        _subFilterState = null;
        for (var vfo = 0; vfo < 2; vfo++)
        {
            _dnfStates[vfo] = null;
            _agcModes[vfo] = null;
            for (var kind = 0; kind < 2; kind++)
            {
                _clarStates[vfo, kind] = null;
                _clarPending[vfo, kind] = null;
                _clarRequested[vfo, kind] = null;
                _clarChangeRunning[vfo, kind] = false;
                Volatile.Write(ref _clarConfirmationDeadlines[vfo, kind], 0);
                _clarVersions[vfo, kind]++;
                _dspUnavailableContexts[vfo, kind] = null;
                _dspRetryAfter[vfo, kind] = 0;
            }
            Interlocked.Increment(ref _dspContextVersions[vfo]);
            _dspStateVersions[vfo, 0]++;
            _dspStateVersions[vfo, 1]++;
        }
        _pendingProcessorLevel = null;
        _sendingProcessorLevel = null;
        _processorChangeRunning = false;
        SelectedTuningSpeed = -1;
        IsPeakMeterDetector = null;
        MainFrequencyDisplay = "--";
        SubFrequencyDisplay = "--";
        _mainFrequencyHz = null;
        _subFrequencyHz = null;
        ClearPendingFrequencyChange();
        _mainModeCode = null;
        _subModeCode = null;
        UpdateVfoMemoryMode(0, false);
        UpdateVfoMemoryMode(1, false);
        _pendingVfoSwap = null;
        _pendingAudioGainUpdate = null;
        OnPropertyChanged(nameof(CanPinMainFrequency));
        OnPropertyChanged(nameof(CanPinSubFrequency));
        MainModulationDisplay = "--";
        SubModulationDisplay = "--";
        SetAudioGainFromRadio(0, 0);
        SetAudioGainFromRadio(1, 0);
        TransmitVfo = null;
        IsTransmitting = false;
        ClearTransmitMeterReadings();
        ClearSMeterReading();
    }

    private void ClearSMeterReading()
    {
        ClearStatusPanelSMeter();
        SMeterRaw = 0;
        SMeterReading = "--";
        SubSMeterRaw = 0;
        SubSMeterReading = "--";
    }

    private void UpdateSMeterReading(int raw)
    {
        SMeterRaw = raw;
        SMeterReading = FormatSMeterValue(raw);
    }

    private static string FormatFrequency(int frequencyHz) =>
        $"{frequencyHz / 1_000_000}.{frequencyHz % 1_000_000 / 1000:000} {frequencyHz % 1000:000} MHz";

    internal long? GetReceiveFrequencyHz()
    {
        if (!IsConnected)
            return null;
        return GetReceiveVfo() switch
        {
            0 => _mainFrequencyHz,
            1 => _subFrequencyHz,
            _ => null
        };
    }

    internal long? GetConfirmedReceiveFrequencyHz()
    {
        if (!IsConnected)
            return null;
        var snapshot = _radioTuningState.Snapshot;
        return snapshot.ConfirmedReceiveVfo switch
        {
            0 => snapshot.ConfirmedMainFrequencyHz,
            1 => snapshot.ConfirmedSubFrequencyHz,
            _ => null
        };
    }

    private int? GetConfirmedTransmitVfo()
    {
        if (!IsConnected)
            return null;
        return _radioTuningState.Snapshot.ConfirmedTransmitVfo;
    }

    internal long? GetConfirmedTransmitFrequencyHz()
    {
        if (!IsConnected)
            return null;
        var snapshot = _radioTuningState.Snapshot;
        return snapshot.ConfirmedTransmitVfo switch
        {
            0 => snapshot.ConfirmedMainFrequencyHz,
            1 => snapshot.ConfirmedSubFrequencyHz,
            _ => null
        };
    }

    private void RefreshOutOfHamBandAlert()
    {
        OnPropertyChanged(nameof(IsOutOfHamBandAlert));
        OnPropertyChanged(nameof(ShowMainOutOfHamBandWarning));
        OnPropertyChanged(nameof(ShowSubOutOfHamBandWarning));
        OnPropertyChanged(nameof(IsMainVfoAlertVisible));
        OnPropertyChanged(nameof(IsSubVfoAlertVisible));
        RefreshDisplayAlarm();
    }

    internal int? GetReceiveVfo()
    {
        return _radioTuningState.Snapshot.ReceiveVfo;
    }

    internal char? GetReceiveModeCode()
    {
        return GetReceiveVfo() switch
        {
            0 => _mainModeCode,
            1 => _subModeCode,
            _ => null
        };
    }

    private void UpdateFrequency(int vfo, int frequencyHz) => UpdateFrequencyCore(vfo, frequencyHz, true);

    private void UpdateFrequencyUnconfirmed(int vfo, int frequencyHz) => UpdateFrequencyCore(vfo, frequencyHz, false);

    private void UpdateFrequencyCore(int vfo, int frequencyHz, bool confirmed)
    {
        var previousFrequency = vfo == 0 ? _mainFrequencyHz : _subFrequencyHz;
        var frequencyChanged = previousFrequency != frequencyHz;
        if (frequencyChanged)
        {
            DLevel = null;
        }

        if (frequencyChanged && vfo == 0)
        {
            NoiseBlankerLevel = null;
            DigitalNoiseReductionLevel = null;
        }

        if (vfo == 0)
        {
            if (confirmed) _mainFrequencyHz = frequencyHz;
            else _radioTuningState.SetUnconfirmedFrequency(vfo, frequencyHz);
            OnPropertyChanged(nameof(MainFrequencyHz));
            MainFrequencyDisplay = FormatFrequency(frequencyHz);
            UpdatePinnedFrequencySelection(MainPinnedFrequencies, IsConnected ? frequencyHz : null, _mainModeCode);
            OnPropertyChanged(nameof(CanPinMainFrequency));
        }
        else
        {
            if (confirmed) _subFrequencyHz = frequencyHz;
            else _radioTuningState.SetUnconfirmedFrequency(vfo, frequencyHz);
            OnPropertyChanged(nameof(SubFrequencyHz));
            SubFrequencyDisplay = FormatFrequency(frequencyHz);
            UpdatePinnedFrequencySelection(SubPinnedFrequencies, IsConnected ? frequencyHz : null, _subModeCode);
            OnPropertyChanged(nameof(CanPinSubFrequency));
        }

        RefreshOutOfHamBandAlert();
        if (frequencyChanged && IsConnected)
        {
            Interlocked.Increment(ref _dspContextVersions[vfo]);
            if (TransmitVfo != vfo && _agcModes[vfo] is not null)
                ApplyAgcState(vfo, null);
            ScheduleFrequencyRefresh(vfo);
        }
        if (frequencyChanged && TransmitVfo == vfo)
        {
            OnPropertyChanged(nameof(TransmitAmateurBand));
            RefreshAntennaTuning();
        }
        UpdateRfPowerContext();
        PublishRadioApiStateChanged();
        RefreshFilterOverrideOsd();
        if (frequencyChanged && previousFrequency.HasValue)
            PublishFrequencyTuningOsd(vfo, frequencyHz);
    }

    private void PublishFrequencyTuningOsd(int vfo, int frequencyHz)
    {
        if (_isDisposed || !IsConnected || !EncoderOsdEnabled || !TuningSpectrumEnabled || TransmitVfo != vfo
            || GetActiveEncoderOverrideFunction() is not null
            || (_activeFrequencyChange is { IsEncoder: true } active && active.Vfo == vfo)
            || (_pendingFrequencyChanges.TryGetValue(vfo, out var pending) && pending.IsEncoder))
        {
            return;
        }

        var sequence = ++_encoderOsdSequence;
        var content = CreateEncoderOsdContent(EncoderAction.Normal, null, 0, DLevel, sequence);
        EncoderFunctionUsed?.Invoke(content with
        {
            Value = EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Frequency, frequencyHz)
        });
    }

    private void ScheduleFrequencyRefresh(int vfo)
    {
        _frequencyNoiseRefreshPending |= vfo == 0;
        _frequencyReceiverLevelRefreshMask |= 1 << vfo;
        _receiverLevelVersions[vfo * 2]++;
        _receiverLevelVersions[vfo * 2 + 1]++;
        var previousCancellation = _frequencyRefreshCancellation;
        var cancellation = new CancellationTokenSource();
        _frequencyRefreshCancellation = cancellation;
        _frequencyRefreshDelayPending = true;
        previousCancellation?.Cancel();
        _ = RefreshFrequencyReadingsAsync(cancellation);
    }

    private async Task RefreshFrequencyReadingsAsync(CancellationTokenSource cancellation)
    {
        try
        {
            await Task.Delay(FrequencyRefreshDelayMilliseconds, cancellation.Token);
            if (cancellation.IsCancellationRequested || !ReferenceEquals(_frequencyRefreshCancellation, cancellation)
                || !IsConnected || _isDisconnecting || _isDisposed)
            {
                return;
            }

            _frequencyRefreshDelayPending = false;
            var requests = new List<Task> { RequestDLevelForCurrentFrequencyAsync(cancellation.Token) };
            if (_frequencyReceiverLevelRefreshMask != 0)
            {
                requests.Add(RefreshReceiverLevelsAsync(_frequencyReceiverLevelRefreshMask, cancellation.Token));
                requests.Add(RefreshDspStatesAsync(_frequencyReceiverLevelRefreshMask, cancellation.Token));
            }
            if (_frequencyNoiseRefreshPending)
            {
                requests.Add(RequestNoiseControlLevelsForCurrentFrequencyAsync(cancellation.Token));
            }
            if (_frequencyRfPowerRefreshPending
                && (_rfPowerChangeCancellation is null || _rfPowerChangeCancellation.IsCancellationRequested))
            {
                CancelRfPowerChange();
                var rfCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
                _rfPowerChangeCancellation = rfCancellation;
                requests.Add(ReadRfPowerForContextAsync(rfCancellation));
            }

            await Task.WhenAll(requests);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
        }
        finally
        {
            if (ReferenceEquals(_frequencyRefreshCancellation, cancellation))
            {
                _frequencyRefreshCancellation = null;
                _frequencyRefreshDelayPending = false;
                _frequencyNoiseRefreshPending = false;
                _frequencyRfPowerRefreshPending = false;
                _frequencyReceiverLevelRefreshMask = 0;
            }

            cancellation.Dispose();
        }
    }

    private void CancelFrequencyRefresh()
    {
        var cancellation = _frequencyRefreshCancellation;
        _frequencyRefreshCancellation = null;
        _frequencyRefreshDelayPending = false;
        _frequencyNoiseRefreshPending = false;
        _frequencyRfPowerRefreshPending = false;
        _frequencyReceiverLevelRefreshMask = 0;
        cancellation?.Cancel();
    }

    private void UpdateMode(int vfo, char modeCode, string modeDisplay) => UpdateModeCore(vfo, modeCode, modeDisplay, true);

    private void UpdateModeUnconfirmed(int vfo, char modeCode, string modeDisplay) => UpdateModeCore(vfo, modeCode, modeDisplay, false);

    private void UpdateModeCore(int vfo, char modeCode, string modeDisplay, bool confirmed)
    {
        modeCode = char.ToUpperInvariant(modeCode);
        var modeChanged = (vfo == 0 ? _mainModeCode : _subModeCode) != modeCode;
        if (vfo == 0)
        {
            if (confirmed) _mainModeCode = modeCode;
            else _radioTuningState.SetUnconfirmedMode(vfo, modeCode);
            OnPropertyChanged(nameof(MainModeCode));
            MainModulationDisplay = modeDisplay;
            UpdatePinnedFrequencySelection(MainPinnedFrequencies, IsConnected ? _mainFrequencyHz : null, modeCode);
            OnPropertyChanged(nameof(CanPinMainFrequency));
        }
        else
        {
            if (confirmed) _subModeCode = modeCode;
            else _radioTuningState.SetUnconfirmedMode(vfo, modeCode);
            OnPropertyChanged(nameof(SubModeCode));
            SubModulationDisplay = modeDisplay;
            UpdatePinnedFrequencySelection(SubPinnedFrequencies, IsConnected ? _subFrequencyHz : null, modeCode);
            OnPropertyChanged(nameof(CanPinSubFrequency));
        }

        RefreshNoiseWarnings();
        if (modeChanged && IsConnected)
        {
            Interlocked.Increment(ref _dspContextVersions[vfo]);
            if (TransmitVfo != vfo && _agcModes[vfo] is not null)
                ApplyAgcState(vfo, null);
            ScheduleFrequencyRefresh(vfo);
        }
        if (modeChanged && TransmitVfo == vfo) CancelPendingReceiverFilterAdjustment();
        if (!CanAdjustProcessorLevel) CancelPendingProcessorAdjustment();
        CancelEncoderOverrideIfUnavailable();
        UpdateRfPowerContext();
        PublishRadioApiStateChanged();
        RefreshFilterOverrideOsd();
    }

    private void UpdateVfoMemoryMode(int vfo, bool isMemory, bool isMemoryTune = false)
    {
        if (isMemory && !isMemoryTune && TransmitVfo == vfo)
        {
            InvalidateEncoderMotion();
        }
        if (vfo == 0)
        {
            if (_mainIsMemoryMode == isMemory && _mainIsMemoryTune == isMemoryTune)
            {
                return;
            }

            _mainIsMemoryMode = isMemory;
            _mainIsMemoryTune = isMemoryTune;
            OnPropertyChanged(nameof(MainVfoModeLabel));
            OnPropertyChanged(nameof(IsMainFrequencyEditable));
        }
        else
        {
            if (_subIsMemoryMode == isMemory && _subIsMemoryTune == isMemoryTune)
            {
                return;
            }

            _subIsMemoryMode = isMemory;
            _subIsMemoryTune = isMemoryTune;
            OnPropertyChanged(nameof(SubVfoModeLabel));
            OnPropertyChanged(nameof(IsSubFrequencyEditable));
        }

        if (IsConnected) ScheduleFrequencyRefresh(vfo);
        PublishRadioApiStateChanged();
    }

    [RelayCommand]
    private void PinMainFrequency() => PinFrequency(0, _mainFrequencyHz, _mainModeCode, MainPinnedFrequencies);

    [RelayCommand]
    private void PinSubFrequency() => PinFrequency(1, _subFrequencyHz, _subModeCode, SubPinnedFrequencies);

    internal sealed record PinOsdSnapshot(int Vfo, int FrequencyHz, char ModeCode, string Mode,
        string Band, CancellationTokenSource? Connection);

    internal PinOsdSnapshot? CapturePinOsdSnapshot()
    {
        if (!IsConnected || TransmitVfo is not (0 or 1)) return null;
        var vfo = TransmitVfo.Value;
        var frequency = vfo == 0 ? _mainFrequencyHz : _subFrequencyHz;
        var mode = vfo == 0 ? _mainModeCode : _subModeCode;
        if (frequency is not > 0 || mode is not char modeCode || GetModeDisplay(modeCode) is not string display)
            return null;
        return new(vfo, frequency.Value, modeCode, display, TransmitAmateurBand, _catOperationsCancellation);
    }

    internal bool TryPinOsdFrequency(PinOsdSnapshot snapshot, string callSign)
    {
        if (!IsConnected || !ReferenceEquals(snapshot.Connection, _catOperationsCancellation))
            return false;
        PinFrequency(snapshot.Vfo, snapshot.FrequencyHz, snapshot.ModeCode, GetPinnedFrequencies(snapshot.Vfo),
            callSign, selectCurrentFrequency: true);
        return true;
    }

    private void PinFrequency(int vfo, int? frequencyHz, char? modeCode, ObservableCollection<PinnedFrequencyViewModel> frequencies,
        string? callSignOverride = null, bool selectCurrentFrequency = false)
    {
        if (!IsConnected || frequencyHz is not int frequency || modeCode is not char mode
            || GetModeDisplay(mode) is not string modeDisplay)
        {
            return;
        }

        var existing = frequencies.FirstOrDefault(item => item.FrequencyHz == frequency);
        var callSign = callSignOverride ?? existing?.CallSign ?? string.Empty;
        if (existing is not null)
        {
            frequencies.Remove(existing);
        }

        frequencies.Insert(0, CreatePinnedFrequency(vfo, frequency, mode, modeDisplay, frequencies, callSign));
        if (frequencies.Count > MaximumPinnedFrequencies)
        {
            frequencies.RemoveAt(frequencies.Count - 1);
        }

        UpdatePinnedFrequencySelection(frequencies,
            selectCurrentFrequency ? vfo == 0 ? _mainFrequencyHz : _subFrequencyHz : frequency,
            selectCurrentFrequency ? vfo == 0 ? _mainModeCode : _subModeCode : mode);
    }

    private PinnedFrequencyViewModel CreatePinnedFrequency(
        int vfo,
        int frequencyHz,
        char modeCode,
        string modeDisplay,
        ObservableCollection<PinnedFrequencyViewModel> frequencies,
        string callSign = "") =>
        new(
            frequencyHz,
            modeCode,
            modeDisplay,
            () => SelectPinnedFrequency(vfo, frequencyHz, modeCode),
            item => RemovePinnedFrequency(frequencies, item),
            callSign);

    private void RemovePinnedFrequency(
        ObservableCollection<PinnedFrequencyViewModel> frequencies,
        PinnedFrequencyViewModel item)
    {
        if (frequencies.Remove(item))
        {
            OnPropertyChanged(ReferenceEquals(frequencies, MainPinnedFrequencies)
                ? nameof(MainSelectedPinnedFrequency)
                : nameof(SubSelectedPinnedFrequency));
        }
    }

    internal void RemoveCurrentPinnedFrequency()
    {
        if (!IsConnected || TransmitVfo is not int vfo || vfo is not (0 or 1))
            return;

        var frequencyHz = vfo == 0 ? _mainFrequencyHz : _subFrequencyHz;
        if (frequencyHz is not int frequency)
            return;

        var frequencies = GetPinnedFrequencies(vfo);
        var pinned = frequencies
            .Where(item => item.FrequencyHz == frequency)
            .MinBy(item => Math.Abs((long)item.FrequencyHz - frequency));
        if (pinned is not null)
            RemovePinnedFrequency(frequencies, pinned);
    }

    private void SwapPinnedFrequencyCollections()
    {
        var mainFrequencies = MainPinnedFrequencies.ToArray();
        var subFrequencies = SubPinnedFrequencies.ToArray();
        MainPinnedFrequencies.Clear();
        SubPinnedFrequencies.Clear();

        foreach (var frequency in subFrequencies)
        {
            MainPinnedFrequencies.Add(CreatePinnedFrequency(
                0, frequency.FrequencyHz, frequency.ModeCode, frequency.ModeDisplay, MainPinnedFrequencies, frequency.CallSign));
        }

        foreach (var frequency in mainFrequencies)
        {
            SubPinnedFrequencies.Add(CreatePinnedFrequency(
                1, frequency.FrequencyHz, frequency.ModeCode, frequency.ModeDisplay, SubPinnedFrequencies, frequency.CallSign));
        }

        OnPropertyChanged(nameof(MainSelectedPinnedFrequency));
        OnPropertyChanged(nameof(SubSelectedPinnedFrequency));
    }

    private void ApplyVfoSwap(bool refreshFrequencies = true)
    {
        var mainIsMemoryMode = _mainIsMemoryMode;
        var mainIsMemoryTune = _mainIsMemoryTune;
        UpdateVfoMemoryMode(0, _subIsMemoryMode, _subIsMemoryTune);
        UpdateVfoMemoryMode(1, mainIsMemoryMode, mainIsMemoryTune);
        SwapPinnedFrequencyCollections();
        if (!ApplyRadioReportedAudioGainSwap())
        {
            SwapAudioGainStateForVfoSwap();
        }

        _pendingAudioGainUpdate = null;
        if (IsConnected && refreshFrequencies)
        {
            ScheduleFrequencyRefresh(0);
            ScheduleFrequencyRefresh(1);
        }
    }

    private void SwapAudioGainStateForVfoSwap()
    {
        RestoreAudioGainState(new AudioGainState(
            SubVolumeLevel,
            MainVolumeLevel,
            IsSubVolumeMuted,
            IsMainVolumeMuted,
            _subVolumeBeforeMute,
            _mainVolumeBeforeMute));
    }

    private void RememberAudioGainStateBeforeRadioUpdate(int vfo)
    {
        var now = Environment.TickCount64;
        if (_pendingAudioGainUpdate is PendingAudioGainUpdate pending
            && now - pending.ReceivedAtMilliseconds <= VfoSwapDetectionWindowMilliseconds)
        {
            _pendingAudioGainUpdate = pending with { UpdatedVfoMask = pending.UpdatedVfoMask | (1 << vfo) };
            return;
        }

        _pendingAudioGainUpdate = new PendingAudioGainUpdate(
            CaptureAudioGainState(),
            1 << vfo,
            now);
    }

    private AudioGainState CaptureAudioGainState() =>
        new(
            MainVolumeLevel,
            SubVolumeLevel,
            IsMainVolumeMuted,
            IsSubVolumeMuted,
            _mainVolumeBeforeMute,
            _subVolumeBeforeMute);

    private bool ApplyRadioReportedAudioGainSwap()
    {
        if (_pendingAudioGainUpdate is not PendingAudioGainUpdate pending)
        {
            return false;
        }

        if (Environment.TickCount64 - pending.ReceivedAtMilliseconds > VfoSwapDetectionWindowMilliseconds)
        {
            return false;
        }

        var current = CaptureAudioGainState();
        var swapped = SwapAudioGainState(pending.State);
        var mainWasReported = (pending.UpdatedVfoMask & 1) != 0;
        var subWasReported = (pending.UpdatedVfoMask & 2) != 0;
        var mainMatchesSwapped = mainWasReported
            && ToCatAudioGain(current.MainLevel) == ToCatAudioGain(swapped.MainLevel)
            && current.MainMuted == swapped.MainMuted;
        var subMatchesSwapped = subWasReported
            && ToCatAudioGain(current.SubLevel) == ToCatAudioGain(swapped.SubLevel)
            && current.SubMuted == swapped.SubMuted;
        if ((!mainWasReported || mainMatchesSwapped)
            && (!subWasReported || subMatchesSwapped)
            && (mainMatchesSwapped || subMatchesSwapped))
        {
            RestoreAudioGainState(swapped with
            {
                MainLevel = mainMatchesSwapped ? current.MainLevel : swapped.MainLevel,
                SubLevel = subMatchesSwapped ? current.SubLevel : swapped.SubLevel
            });
            return true;
        }

        return false;
    }

    private static AudioGainState SwapAudioGainState(AudioGainState state) =>
        new(
            state.SubLevel,
            state.MainLevel,
            state.SubMuted,
            state.MainMuted,
            state.SubLevelBeforeMute,
            state.MainLevelBeforeMute);

    private static int ToCatAudioGain(double level) =>
        Math.Clamp((int)Math.Round(level, MidpointRounding.AwayFromZero), 0, 255);

    private void RestoreAudioGainState(AudioGainState state)
    {
        _mainVolumeBeforeMute = state.MainLevelBeforeMute;
        _subVolumeBeforeMute = state.SubLevelBeforeMute;
        _isApplyingRadioAudioGain = true;
        try
        {
            MainVolumeLevel = state.MainLevel;
            SubVolumeLevel = state.SubLevel;
            IsMainVolumeMuted = state.MainMuted;
            IsSubVolumeMuted = state.SubMuted;
        }
        finally
        {
            _isApplyingRadioAudioGain = false;
        }
    }

    private bool DetectVfoSwap(int vfo, int frequencyHz)
    {
        if (Volatile.Read(ref _apiVfoSwapInProgressCount) > 0)
            return false;

        var now = Environment.TickCount64;
        if (_pendingVfoSwap is PendingVfoSwap pending)
        {
            if (now - pending.StartedAtMilliseconds <= VfoSwapDetectionWindowMilliseconds)
            {
                if (vfo == pending.ExpectedVfo && frequencyHz == pending.ExpectedFrequencyHz)
                {
                    _pendingVfoSwap = null;
                    return true;
                }

                if (vfo == pending.FirstVfo && frequencyHz == pending.FirstFrequencyHz)
                {
                    return false;
                }
            }

            _pendingVfoSwap = null;
        }

        if (_mainFrequencyHz is not int mainFrequency
            || _subFrequencyHz is not int subFrequency)
        {
            return false;
        }

        var current = vfo == 0
            ? mainFrequency
            : subFrequency;
        var other = vfo == 0
            ? subFrequency
            : mainFrequency;

        if (frequencyHz != other || frequencyHz == current)
        {
            return false;
        }

        _pendingVfoSwap = new PendingVfoSwap(vfo, frequencyHz, 1 - vfo, current, now);
        return false;
    }

    private void RefreshPinnedFrequencySelections()
    {
        UpdatePinnedFrequencySelection(MainPinnedFrequencies, IsConnected ? _mainFrequencyHz : null, _mainModeCode);
        UpdatePinnedFrequencySelection(SubPinnedFrequencies, IsConnected ? _subFrequencyHz : null, _subModeCode);
    }

    private void UpdatePinnedFrequencySelection(ObservableCollection<PinnedFrequencyViewModel> frequencies, int? frequencyHz, char? modeCode)
    {
        foreach (var item in frequencies)
        {
            item.IsSelected = item.FrequencyHz == frequencyHz && item.ModeCode == modeCode;
        }
        OnPropertyChanged(ReferenceEquals(frequencies, MainPinnedFrequencies)
            ? nameof(MainSelectedPinnedFrequency)
            : nameof(SubSelectedPinnedFrequency));
        UpdateCallsignSerial();
    }

    public Task SetFrequencyFromUserAsync(int vfo, int frequencyHz) =>
        QueueFrequencyChange(vfo, frequencyHz);

    internal bool IsBandSelecting => _encoderDialAction == EncoderAction.BandSelect;
    internal string? EncoderBandTarget { get; private set; }

    private async Task StepEncoderBandAsync(int delta)
    {
        if (_isDisposed || !IsConnected || IsTransmitting || GetReceiveVfo() is not int vfo) return;
        // UI-thread single writer: accumulate against intent, never a delayed CAT echo.
        var connection = _catOperationsCancellation;
        var busy = EncoderBandTarget != null;
        EncoderBandTarget = SdrConnectBandPlan.Step(EncoderBandTarget ?? ActiveSdrBand, delta);
        OnPropertyChanged(nameof(EncoderBandTarget));
        if (busy) return;
        try
        {
            while (!_isDisposed && IsConnected && !IsTransmitting && GetReceiveVfo() == vfo
                && connection == _catOperationsCancellation)
            {
                var target = EncoderBandTarget;
                await SelectSdrBandAsync(target);
                if (target == EncoderBandTarget) break;
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or OperationCanceledException or IOException or TimeoutException)
        {
            Trace.TraceError($"Encoder band selection failed: {ex}");
        }
        finally
        {
            EncoderBandTarget = null;
            OnPropertyChanged(nameof(EncoderBandTarget));
        }
    }

    public Task SelectSdrBandAsync(string bandName)
    {
        if (IsTransmitting || !IsConnected || GetReceiveVfo() is not int vfo)
            return Task.FromException(new InvalidOperationException("Radio nie jest gotowe do zmiany pasma."));
        var band = SdrConnectBandPlan.Find(bandName);
        if (band is not { } selected)
            return Task.FromException(new ArgumentOutOfRangeException(nameof(bandName)));
        ObserveBandFrequency();
        var frequency = _bandLastFrequencies.GetValueOrDefault(selected.Name, (int)selected.DefaultFrequencyHz);
        var mode = selected.DefaultMode == SdrConnectMode.Lsb ? '1' : '2';
        return QueueFrequencyChange(vfo, frequency, modeCode: mode, isBandSelection: true);
    }

    internal void ObserveBandFrequency()
    {
        var frequency = GetReceiveFrequencyHz();
        var band = frequency is long value ? SdrConnectBandPlan.Find(value) : null;
        if (_lastObservedBand != band?.Name && _lastObservedBand is not null)
            SaveBandFrequencies();
        _lastObservedBand = band?.Name;
        ActiveSdrBand = band?.Name ?? "";
        if (band is { } current && frequency is long hz)
            _bandLastFrequencies[current.Name] = (int)hz;
    }

    private void SaveBandFrequencies()
    {
        var settings = _encoderTuningSettings with { BandLastFrequencies = new Dictionary<string, int>(_bandLastFrequencies) };
        _encoderTuningSettings = settings;
        SaveTuningSpectrumSettings(settings);
    }

    internal bool TryTuneSsbDetectionFrequency(long frequencyHz, char modeCode)
    {
        if (frequencyHz is < 0 or > 999_999_999 || modeCode is not ('1' or '2')
            || IsTransmitting || !IsAnySdrEnabled || !SdrSsbDetectionEnabled
            || GetReceiveModeCode() != modeCode || TransmitVfo is not int vfo
            || !CanTuneEncoderVfo(vfo))
            return false;
        if (GetRequestedFrequency(vfo) == frequencyHz && !_radioCommandService.ArbitrationActive)
            return true;
        var request = QueueFrequencyChange(vfo, (int)frequencyHz, origin: RadioCommandOrigin.SsbDetector);
        if (!request.IsFaulted) return true;
        _ = request.Exception;
        return false;
    }

    private Task QueueFrequencyChange(int vfo, int frequencyHz, char? modeCode = null, bool isEncoder = false,
        PinnedFrequencyViewModel? pinnedFrequency = null, RadioCommandOrigin origin = RadioCommandOrigin.Gui,
        bool isBandSelection = false)
    {
        if (IsTransmitting && (TransmitVfo is null || TransmitVfo == vfo))
        {
            return Task.CompletedTask;
        }

        if (!IsConnected)
        {
            SetStatusError("Nie udało się ustawić częstotliwości: radio nie jest połączone.");
            return Task.CompletedTask;
        }

        var commandOrigin = isEncoder ? RadioCommandOrigin.Encoder : origin;
        if (!_radioCommandService.TryReserveFrequency(vfo, frequencyHz, modeCode, commandOrigin.ToString(),
                out var ticket, out var reason))
            return Task.FromException(new InvalidOperationException($"Frequency request rejected: {reason}."));
        var connection = _catOperationsCancellation;
        RadioTuningSnapshot? safetySnapshot = null;
        if (ticket is not null)
        {
            if (!TryGetSafeFrequencyState(vfo, connection, null, out var snapshot, out reason))
            {
                _radioCommandService.CompleteFrequency(ticket, false);
                _cat.Diagnostics.Record("arbitration.rejected", source: commandOrigin.ToString(),
                    frame: $"VFO{vfo} {frequencyHz}", reason: reason);
                return Task.FromException(new InvalidOperationException($"Frequency request rejected: {reason}."));
            }
            safetySnapshot = snapshot;
        }
        var change = new FrequencyChange(vfo, frequencyHz, modeCode, isEncoder,
            commandOrigin, _encoderAdjustmentGeneration, connection, pinnedFrequency, ticket, safetySnapshot)
        {
            IsBandSelection = isBandSelection
        };
        _radioCommandService.TrackFrequencyRequest(vfo, change);
        if (_pendingFrequencyChanges.TryGetValue(vfo, out var replaced))
        {
            _cat.Diagnostics.Record("frequency.command_coalesced", source: change.Origin.ToString(),
                frame: $"{(vfo == 0 ? "MAIN" : "SUB")} {replaced.FrequencyHz} -> {frequencyHz}",
                reason: "Replaced a pending frequency target for the same VFO.");
            if (replaced.Reservation is null) replaced.Completion.TrySetResult(false);
            else replaced.Completion.TrySetException(new InvalidOperationException("Frequency request was superseded."));
            _radioCommandService.CompleteFrequency(replaced.Reservation, false);
            _radioCommandService.CompleteFrequencyRequest(vfo, replaced);
        }
        _pendingFrequencyChanges[vfo] = change;
        _pendingFrequencyChange = change;
        if (!_frequencyChangeRunning)
        {
            _ = ProcessFrequencyChangesAsync();
        }
        return change.Completion.Task;
    }

    private void ClearPendingFrequencyChange()
    {
        var pending = _pendingFrequencyChanges.Values.ToArray();
        _pendingFrequencyChanges.Clear();
        _pendingFrequencyChange = null;
        foreach (var change in pending)
        {
            _radioCommandService.CompleteFrequencyRequest(change.Vfo, change);
            _radioCommandService.CompleteFrequency(change.Reservation, false);
            if (change.Reservation is null) change.Completion.TrySetResult(false);
            else change.Completion.TrySetException(new InvalidOperationException("Frequency request was cancelled."));
        }
    }

    private async Task ProcessFrequencyChangesAsync()
    {
        _frequencyChangeRunning = true;
        try
        {
            while (_pendingFrequencyChanges.Count > 0)
            {
                FrequencyChange? change = null;
                if (_pendingFrequencyChange is { } latest
                    && _pendingFrequencyChanges.TryGetValue(latest.Vfo, out var mirrored)
                    && ReferenceEquals(mirrored, latest))
                {
                    change = latest;
                }
                else
                {
                    change = _pendingFrequencyChanges.Values.FirstOrDefault();
                }

                if (change is null)
                {
                    break;
                }
                _pendingFrequencyChanges.Remove(change.Vfo);
                _pendingFrequencyChange = null;
                _activeFrequencyChange = change;
                var confirmed = false;
                try
                {
                    confirmed = await ExecuteFrequencyChangeAsync(change);
                    if (!confirmed)
                    {
                        ClearPendingFrequencyChange();
                    }
                }
                finally
                {
                    _radioCommandService.CompleteFrequencyRequest(change.Vfo, change);
                    _radioCommandService.CompleteFrequency(change.Reservation, confirmed);
                    _activeFrequencyChange = null;
                    if (!confirmed && change.Reservation is not null)
                        change.Completion.TrySetException(new InvalidOperationException("Frequency request was not confirmed."));
                    else
                        change.Completion.TrySetResult(confirmed);
                }
            }
        }
        finally
        {
            _frequencyChangeRunning = false;
        }
    }

    private async Task<bool> ExecuteFrequencyChangeAsync(FrequencyChange change)
    {
        var connection = change.Connection;
        var resynchronizationsAtStart = _cat.GetCommunicationSnapshot().Resynchronizations;
        var modeConfirmation = change.Reservation is not null && change.ModeCode is not null
            ? new TaskCompletionSource<char>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        var modeArmed = 0;
        void ObserveMode(string frame)
        {
            if (Volatile.Read(ref modeArmed) == 0) return;
            if (RadioCatParser.TryParseVfoMode(frame, out var vfo, out _) && vfo == change.Vfo)
                modeConfirmation!.TrySetResult(char.ToUpperInvariant(frame[3]));
            else if (RadioCatParser.TryParseVfoInformation(frame, out vfo, out _, out var mode, out _)
                && vfo == change.Vfo)
                modeConfirmation!.TrySetResult(char.ToUpperInvariant(mode));
        }
        if (modeConfirmation is not null) _cat.RadioStateFrameReceived += ObserveMode;
        bool IsSafe()
        {
            if (change.Reservation is null) return true;
            if (TryGetSafeFrequencyState(change.Vfo, connection, change.SafetySnapshot, out _, out var reason))
                return true;
            _cat.Diagnostics.Record("arbitration.rejected", source: change.Origin.ToString(),
                frame: $"VFO{change.Vfo} {change.FrequencyHz}", reason: reason);
            return false;
        }
        void RejectInterruptedReservation()
        {
            if (change.Reservation is null) return;
            const string reason = "Frequency request was interrupted by a connection change.";
            _radioCommandService.CompleteFrequency(change.Reservation, false);
            _cat.Diagnostics.Record("arbitration.rejected", source: change.Origin.ToString(), reason: reason);
            change.Completion.TrySetException(new InvalidOperationException(reason));
        }
        bool CanContinue() => !_isDisposed && IsConnected && ReferenceEquals(_catOperationsCancellation, connection)
            && IsSafe()
            && (change.Origin != RadioCommandOrigin.Preset || (connection is not null && CanApplyPreset(connection)
                && (change.Vfo == 0 ? IsMainFrequencyEditable : IsSubFrequencyEditable)))
            && !(IsTransmitting && (TransmitVfo is null || TransmitVfo == change.Vfo))
            && (change.PinnedFrequency is null
                || (change.EncoderGeneration == _encoderAdjustmentGeneration && CanTuneEncoderVfo(change.Vfo)
                    && GetPinnedFrequencies(change.Vfo).Contains(change.PinnedFrequency)))
            && (!change.IsEncoder || (change.EncoderGeneration == _encoderAdjustmentGeneration && CanTuneEncoderVfo(change.Vfo)));
        bool CanExecute() => CanContinue() && _radioCommandService.IsFrequencyCurrent(change.Reservation);
        bool CanConfirmMode() => CanContinue() && change.Reservation is not null
            && _radioCommandService.IsFrequencyRunning(change.Reservation);
        var confirmingMode = false;
        try
        {
            int actualFrequency;
            int ExecuteFrequency()
            {
                var result = 0;
                if (!_cat.RunSynchronized(() =>
                {
                    if (!CanExecute()) return false;
                    _cat.EnsureReadyForCommand("frequency request");
                    if (!CanExecute() || !_radioCommandService.TryStartFrequency(change.Reservation)) return false;
                    var snapshot = connection is null ? null : _radioTuningState.SnapshotForConnection(connection);
                    var confirmed = change.Vfo == 0 ? snapshot?.ConfirmedMainFrequencyHz : snapshot?.ConfirmedSubFrequencyHz;
                    if (change.ModeCode is null && _radioCommandService.IsFrequencyConfirmed(
                            change.Vfo, change.FrequencyHz, confirmed, change.Origin.ToString(), change))
                    {
                        result = change.FrequencyHz;
                        return true;
                    }
                    if (modeConfirmation is not null && !change.IsBandSelection) Volatile.Write(ref modeArmed, 1);
                    if (change.IsEncoder)
                    {
                        _setEncoderFrequency(change.Vfo, change.FrequencyHz);
                        _lastEncoderCatSendTimestamp = Stopwatch.GetTimestamp();
                        result = change.FrequencyHz;
                    }
                    else if (change.IsBandSelection && change.ModeCode is char bandMode)
                    {
                        result = _setAndReadFrequency(change.Vfo, change.FrequencyHz);
                        if (result == change.FrequencyHz)
                        {
                            if (connection is null || connection.IsCancellationRequested || !CanContinue())
                                throw new OperationCanceledException("Band selection became inapplicable before mode change.");
                            if (modeConfirmation is not null) Volatile.Write(ref modeArmed, 1);
                            _setBandSelectionMode(change.Vfo, bandMode);
                        }
                    }
                    else
                        result = change.ModeCode is char mode
                            ? _setAndReadFrequencyAndMode(change.Vfo, change.FrequencyHz, mode)
                            : _setAndReadFrequency(change.Vfo, change.FrequencyHz);
                    return true;
                })) throw new OperationCanceledException("Frequency request became inapplicable before CAT execution.");
                return result;
            }
            if (change.IsEncoder)
            {
                var elapsedMilliseconds = (Stopwatch.GetTimestamp() - _lastEncoderCatSendTimestamp)
                    * 1000 / Stopwatch.Frequency;
                var remainingMilliseconds = _encoderCatSendIntervalMilliseconds - (int)elapsedMilliseconds;
                if (_lastEncoderCatSendTimestamp != 0 && remainingMilliseconds > 0)
                {
                    await Task.Delay(remainingMilliseconds);
                }
                actualFrequency = await RunCatAsync(ExecuteFrequency, canExecute: CanExecute, source: change.Origin.ToString());
            }
            else
            {
                actualFrequency = await RunCatAsync(ExecuteFrequency, canExecute: CanExecute, source: change.Origin.ToString());
            }
            if (!IsConnected || !ReferenceEquals(_catOperationsCancellation, connection))
            {
                RejectInterruptedReservation();
                return true;
            }

            if (change.IsEncoder) UpdateFrequencyUnconfirmed(change.Vfo, actualFrequency);
            else UpdateFrequency(change.Vfo, actualFrequency);
            if (actualFrequency != change.FrequencyHz)
            {
                SetStatusError($"Radio ustawiło częstotliwość {(change.Vfo == 0 ? "MAIN" : "SUB")} {FormatFrequency(actualFrequency)} zamiast żądanej {FormatFrequency(change.FrequencyHz)}.");
                return false;
            }
            if (modeConfirmation is not null)
            {
                confirmingMode = true;
                char confirmedMode;
                try
                {
                    confirmedMode = await modeConfirmation.Task.WaitAsync(TimeSpan.FromSeconds(2), connection!.Token);
                }
                catch (TimeoutException)
                {
                    _cat.Diagnostics.Record("frequency.mode_confirmation_timeout",
                        source: change.Origin.ToString(),
                        frame: $"VFO{change.Vfo} mode={change.ModeCode}",
                        expectedResponse: $"MD{change.Vfo}{change.ModeCode};",
                        reason: "No CAT Auto Information mode confirmation arrived within 2 seconds; reading the current mode.");
                    try
                    {
                        confirmedMode = await RunCatAsync(() => _cat.ReadVfoMode(change.Vfo),
                            connection!.Token, CanConfirmMode, source: change.Origin.ToString());
                    }
                    catch (Exception exception) when (exception is IOException or InvalidDataException
                        or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
                    {
                        _cat.Diagnostics.Record("frequency.mode_confirmation_read_failed",
                            source: change.Origin.ToString(), frame: $"MD{change.Vfo};",
                            reason: exception.Message, critical: true);
                        throw;
                    }
                    if (!CanConfirmMode())
                        throw new OperationCanceledException("Mode confirmation became inapplicable.");
                    confirmedMode = char.ToUpperInvariant(confirmedMode);
                    _cat.Diagnostics.Record("frequency.mode_confirmation_read",
                        source: change.Origin.ToString(), frame: $"MD{change.Vfo}{confirmedMode};",
                        expectedResponse: $"MD{change.Vfo}{change.ModeCode};",
                        reason: confirmedMode == char.ToUpperInvariant(change.ModeCode!.Value)
                            ? "Direct mode read matched the requested mode."
                            : "Direct mode read did not match the requested mode.",
                        critical: confirmedMode != char.ToUpperInvariant(change.ModeCode.Value));
                }
                if (!IsConnected || !ReferenceEquals(_catOperationsCancellation, connection))
                {
                    RejectInterruptedReservation();
                    return true;
                }
                if (confirmedMode != char.ToUpperInvariant(change.ModeCode!.Value))
                    throw new InvalidDataException("The radio confirmed a different VFO mode.");
                if (!CanConfirmMode())
                    throw new OperationCanceledException("Mode confirmation became inapplicable.");
            }
            if (change.ModeCode is char modeCode && GetModeDisplay(modeCode) is string modeDisplay)
            {
                UpdateModeUnconfirmed(change.Vfo, modeCode, modeDisplay);
            }
            ClearRecoverableFrequencyCatError();
            return true;
        }
        catch (OperationCanceledException exception)
        {
            _radioCommandService.CompleteFrequency(change.Reservation, false);
            if (change.Reservation is not null)
                change.Completion.TrySetException(new InvalidOperationException(
                    "Frequency request was rejected before CAT execution.", exception));
            return true;
        }
        catch (Exception exception) when (exception is IOException or InvalidDataException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            if (_isDisposed || !ReferenceEquals(_catOperationsCancellation, connection))
            {
                RejectInterruptedReservation();
                return true;
            }
            var message = confirmingMode
                ? $"Nie udało się potwierdzić modulacji {(change.Vfo == 0 ? "MAIN" : "SUB")}: {exception.Message}"
                : $"Nie udało się ustawić częstotliwości {(change.Vfo == 0 ? "MAIN" : "SUB")}: {exception.Message}";
            var communication = _cat.GetCommunicationSnapshot();
            if (confirmingMode || exception is not TimeoutException || communication.ConsecutiveTimeoutCount != 0
                || communication.Resynchronizations == resynchronizationsAtStart)
            {
                SetStatusError(message);
                if (exception is TimeoutException) _recoverableFrequencyCatError = message;
            }
            return false;
        }
        finally
        {
            if (modeConfirmation is not null) _cat.RadioStateFrameReceived -= ObserveMode;
        }
    }

    private bool TryGetSafeFrequencyState(int vfo, CancellationTokenSource? connection,
        RadioTuningSnapshot? expected, out RadioTuningSnapshot snapshot, out string reason)
    {
        snapshot = default;
        if (connection is null || connection.IsCancellationRequested
            || !ReferenceEquals(connection, _catOperationsCancellation)
            || _radioTuningState.SnapshotForConnection(connection) is not { } current)
            reason = "connection changed or is unknown";
        else if (current.ConfirmedIsTransmitting is not bool transmitting)
            reason = "transmit state is unknown";
        else if (transmitting && (current.ConfirmedTransmitVfo is not int transmitVfo || transmitVfo == vfo))
            reason = "frequency belongs to the active or unknown transmit VFO";
        else if (expected is { } previous && (current.TransmitRevision != previous.TransmitRevision
            || current.RoutingRevision != previous.RoutingRevision))
            reason = "transmit state or routing changed";
        else
        {
            snapshot = current;
            reason = "";
            return true;
        }
        return false;
    }

    private int? GetRequestedFrequency(int vfo) =>
        _pendingFrequencyChanges.TryGetValue(vfo, out var pending) && pending is not null
            && (!pending.IsEncoder || pending.EncoderGeneration == _encoderAdjustmentGeneration)
            && ReferenceEquals(pending.Connection, _catOperationsCancellation) ? pending.FrequencyHz
        : _activeFrequencyChange is { } active && active.Vfo == vfo
            && (!active.IsEncoder || active.EncoderGeneration == _encoderAdjustmentGeneration)
            && ReferenceEquals(active.Connection, _catOperationsCancellation) ? active.FrequencyHz
        : vfo == 0 ? _mainFrequencyHz : _subFrequencyHz;

    internal (int? Vfo, int? ConfirmedHz, int? RequestedHz) GetSdrDiagnosticFrequency()
    {
        var vfo = TransmitVfo;
        return (vfo, vfo == 0 ? _mainFrequencyHz : vfo == 1 ? _subFrequencyHz : null,
            vfo is 0 or 1 ? GetRequestedFrequency(vfo.Value) : null);
    }

    private bool IsActiveEncoderFrequencyChange(int vfo, int receivedFrequency)
    {
        if (_pendingFrequencyChange is { IsEncoder: true, Vfo: var pendingVfo, FrequencyHz: var pendingFrequency }
            && pendingVfo == vfo)
        {
            return receivedFrequency != pendingFrequency;
        }

        return _activeFrequencyChange is { IsEncoder: true, Vfo: var activeVfo, FrequencyHz: var activeFrequency }
            && activeVfo == vfo
            && receivedFrequency != activeFrequency;
    }

    private bool CanTuneEncoderVfo(int vfo) =>
        !_isDisposed && IsConnected && TransmitVfo == vfo
        && (!DisableEncoderTuningForDataU || (vfo == 0 ? _mainModeCode : _subModeCode) != 'C')
        && (vfo == 0 ? IsMainFrequencyEditable && !HasMainVfoWarning
                     : IsSubFrequencyEditable && !HasSubVfoWarning)
        && (vfo == 0 ? _mainFrequencyHz : _subFrequencyHz).HasValue;

    private void InvalidateEncoderMotion()
    {
        ResetEncoderMotionAccumulator();
        _encoderAdjustmentGeneration++;
        if (_pendingFrequencyChange is { } pending && (pending.IsEncoder || pending.PinnedFrequency is not null))
        {
            ClearPendingFrequencyChange();
        }
    }

    private void ResetEncoderMotionAccumulator()
    {
        _encoderMotionRemainder = 0;
        _lastEncoderMotionTimestamp = null;
        _encoderMotionAction = null;
        _encoderMotionOverrideFunction = null;
    }

    internal static bool IsGlobalKeyPressed(int virtualKey) =>
        EncoderKeyboardStateTracker.IsPressed(virtualKey);

    private static bool HasOtherEncoderKeysPressed(Func<int, bool> isPressed)
    {
        for (var key = 0x08; key <= 0xFE; key++)
        {
            if (key is AltVirtualKey or ControlVirtualKey or ShiftVirtualKey
                or LeftWindowsVirtualKey or RightWindowsVirtualKey or >= 0xA0 and <= 0xA5)
                continue;
            if (isPressed(key)) return true;
        }
        return false;
    }

    internal static EncoderModifiers ReadEncoderModifiers(Func<int, bool> isPressed)
    {
        var modifiers = EncoderModifiers.None;
        if (isPressed(AltVirtualKey)) modifiers |= EncoderModifiers.Alt;
        if (isPressed(ControlVirtualKey)) modifiers |= EncoderModifiers.Control;
        if (isPressed(ShiftVirtualKey)) modifiers |= EncoderModifiers.Shift;
        if (isPressed(LeftWindowsVirtualKey) || isPressed(RightWindowsVirtualKey)) modifiers |= EncoderModifiers.Windows;
        return modifiers;
    }

    private EncoderAction GetEncoderAction(EncoderModifiers modifiers, bool otherKeyPressed)
    {
        if (otherKeyPressed && modifiers != EncoderModifiers.None)
            return EncoderAction.Disabled;
        if (modifiers == EncoderModifiers.None) return EncoderAction.Normal;
        if (modifiers == _encoderTuningSettings.SlowModifiers) return EncoderAction.Slow;
        if (modifiers == _encoderTuningSettings.FineModifiers) return EncoderAction.Fine;
        if (modifiers == _encoderTuningSettings.FastModifiers) return EncoderAction.Fast;
        if (modifiers == _encoderTuningSettings.BandSelectModifiers) return EncoderAction.BandSelect;
        if (modifiers == _encoderTuningSettings.SsbSeekModifiers) return EncoderAction.SsbSeek;
        if (modifiers == _encoderTuningSettings.MainVolumeModifiers) return EncoderAction.MainVolume;
        if (modifiers == _encoderTuningSettings.SubVolumeModifiers) return EncoderAction.SubVolume;
        return EncoderAction.Disabled;
    }

    private static EncoderModifiers MakeEncoderModifiers(bool alt, bool control, bool shift, bool windows) =>
        (alt ? EncoderModifiers.Alt : EncoderModifiers.None)
        | (control ? EncoderModifiers.Control : EncoderModifiers.None)
        | (shift ? EncoderModifiers.Shift : EncoderModifiers.None)
        | (windows ? EncoderModifiers.Windows : EncoderModifiers.None);

    private int GetEncoderStepHz(bool altPressed, bool controlPressed, bool shiftPressed, bool windowsPressed) =>
        GetEncoderStepForAction(GetEncoderAction(MakeEncoderModifiers(altPressed, controlPressed, shiftPressed, windowsPressed), false));

    private int GetEncoderStepForAction(EncoderAction action) =>
        action switch
        {
            EncoderAction.Normal => _encoderTuningSettings.NormalHz,
            EncoderAction.Slow => _encoderTuningSettings.ControlHz,
            EncoderAction.Fine => _encoderTuningSettings.AltHz,
            EncoderAction.Fast => _encoderTuningSettings.ShiftHz,
            _ => 0
        };

    private void OnEncoderInput(int steps, bool altPressed, bool controlPressed, bool shiftPressed, bool otherKeyPressed, bool windowsPressed)
        => OnEncoderInputAtTimestamp(steps, 1, Stopwatch.GetTimestamp(), altPressed, controlPressed, shiftPressed, otherKeyPressed, windowsPressed);

    private void OnEncoderInputAtTimestamp(int rawDelta, int multiplier, long timestamp, bool altPressed, bool controlPressed,
        bool shiftPressed, bool otherKeyPressed, bool windowsPressed)
    {
        if (rawDelta == 0) return;
        EncoderKeyboardStateTracker.NotifyEncoderActivity();
        var dLevelBeforeInput = DLevel;
        UpdateEncoderDial(
            MakeEncoderModifiers(altPressed, controlPressed, shiftPressed, windowsPressed),
            otherKeyPressed);
        var action = _encoderDialAction;
        var overrideFunction = action == EncoderAction.Normal ? GetActiveEncoderOverrideFunction() : null;
        var effectiveSteps = ApplyEncoderDividerAtTimestamp(rawDelta,
            action == EncoderAction.BandSelect ? 1 : multiplier, action, overrideFunction, timestamp);
        if (action != EncoderAction.Disabled) EncoderPulse?.Invoke();
        if (effectiveSteps == 0)
        {
            if (overrideFunction is not null) ResetEncoderOverrideTimer();
            return;
        }
        if (action == EncoderAction.BandSelect)
        {
            RequestTuningOsd();
            _ = StepEncoderBandAsync(effectiveSteps);
            return;
        }
        Task? valueChange = null;
        if (action == EncoderAction.MainVolume)
            AdjustEncoderVolume(0, effectiveSteps);
        else if (action == EncoderAction.SubVolume)
            AdjustEncoderVolume(1, effectiveSteps);
        else if (action == EncoderAction.SsbSeek)
            valueChange = OnSsbSeekMotion(effectiveSteps);
        else if (action != EncoderAction.Disabled)
        {
            if (action != EncoderAction.Normal
                || !TryHandleEncoderOverrideWithFunction(effectiveSteps, out overrideFunction, out valueChange))
                valueChange = OnEncoderMotion(effectiveSteps, GetEncoderStepForAction(action));
        }
        if (action != EncoderAction.Disabled && EncoderOsdEnabled)
        {
            var sequence = ++_encoderOsdSequence;
            EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(action, overrideFunction, effectiveSteps,
                dLevelBeforeInput, sequence));
            if (valueChange is not null)
                _ = RefreshEncoderOsdAfterActionAsync(valueChange, action, overrideFunction, sequence);
        }
    }

    private string? GetActiveEncoderOverrideFunction()
    {
        lock (_encoderOverrideGate)
            return _encoderOverrideFunction;
    }

    private int ApplyEncoderDivider(int steps, EncoderAction action, string? overrideFunction)
        => ApplyEncoderDividerAtTimestamp(steps, 1, action, overrideFunction, Stopwatch.GetTimestamp());

    private int ApplyEncoderDividerAtTimestamp(int rawDelta, int multiplier, EncoderAction action, string? overrideFunction, long timestamp)
    {
        if (rawDelta == 0) return 0;
        if (action == EncoderAction.Disabled)
        {
            ResetEncoderMotionAccumulator();
            return 0;
        }
        if (_encoderTuningSettings.EncoderAutoCenterEnabled && _lastEncoderMotionTimestamp is long last
            && timestamp > last
            && (timestamp - last) / (double)Stopwatch.Frequency * 1000 > _encoderTuningSettings.EncoderIdleTimeoutMilliseconds)
            _encoderMotionRemainder = 0;
        _lastEncoderMotionTimestamp = timestamp;

        if (_encoderMotionAction != action
            || !string.Equals(_encoderMotionOverrideFunction, overrideFunction, StringComparison.Ordinal))
        {
            _encoderMotionRemainder = 0;
            _encoderMotionAction = action;
            _encoderMotionOverrideFunction = overrideFunction;
        }

        var divider = action != EncoderAction.BandSelect && IsTuningFunction(action, overrideFunction)
            ? TuningEncoderDivider
            : EncoderResolutionDivider;
        var accumulatedPulses = _encoderMotionRemainder + (long)rawDelta * multiplier;
        var effectiveSteps = accumulatedPulses / divider;
        _encoderMotionRemainder = accumulatedPulses % divider;
        return (int)Math.Clamp(effectiveSteps, int.MinValue, int.MaxValue);
    }

    private static bool IsTuningFunction(EncoderAction action, string? overrideFunction) =>
        overrideFunction is "filter.notch" or "filter.contour"
        || (overrideFunction is null
            && action is EncoderAction.Normal or EncoderAction.Slow or EncoderAction.Fine
                or EncoderAction.Fast or EncoderAction.SsbSeek or EncoderAction.BandSelect);

    private async Task RefreshEncoderOsdAfterActionAsync(Task valueChange, EncoderAction action,
        string? overrideFunction, long sequence)
    {
        try
        {
            await valueChange;
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException
            or TimeoutException or InvalidOperationException or UnauthorizedAccessException
            or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            Trace.TraceError($"Unable to refresh encoder OSD after an encoder action: {exception}");
        }

        if (!_isDisposed && EncoderOsdEnabled && sequence == _encoderOsdSequence)
        {
            EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(action, overrideFunction, 0,
                DLevel, sequence, refreshOnly: true));
        }
    }

    private EncoderOsdContent CreateEncoderOsdContent(EncoderAction action, string? overrideFunction,
        int steps, decimal? dLevelBeforeInput, long sequence, bool refreshOnly = false)
    {
        var functionName = GetEncoderActionDisplayName(action, overrideFunction);
        var isFilterOverride = IsFilterOverrideFunction(overrideFunction);
        var function = overrideFunction ?? action switch
        {
            EncoderAction.MainVolume => "main.volume",
            EncoderAction.SubVolume => "sub.volume",
            EncoderAction.SsbSeek => "ssb.seek",
            _ => "encoder.tuning"
        };
        var value = function switch
        {
            "encoder.tuning" or "ssb.seek" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Frequency,
                TransmitVfo is int vfo ? GetRequestedFrequency(vfo) : null),
            "filter.width" or "filter.shift" or "filter.notch" or "filter.contour" =>
                EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Frequency,
                    TransmitVfo is int filterVfo ? GetRequestedFrequency(filterVfo) : null),
            "tx.power" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Power,
                _encoderPowerPendingTarget ?? _rfPowerWatts),
            "main.volume" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Percentage, MainVolumeLevel),
            "sub.volume" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Percentage, SubVolumeLevel),
            "main.rfGain" => FormatReceiverOsdPercentage(MainRfGainLevel, function),
            "sub.rfGain" => FormatReceiverOsdPercentage(SubRfGainLevel, function),
            "main.squelch" => FormatReceiverOsdPercentage(MainSquelchLevel, function),
            "sub.squelch" => FormatReceiverOsdPercentage(SubSquelchLevel, function),
            "nb.level" => FormatEncoderLevel(EncoderOsdValueKind.Level,
                NoiseBlankerLevel),
            "dnr.level" => FormatEncoderLevel(EncoderOsdValueKind.Level,
                DigitalNoiseReductionLevel),
            "dLevel" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Decibels,
                GetAdjustedDLevel(dLevelBeforeInput, steps)),
            "proc.level" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Level,
                _pendingProcessorLevel ?? _sendingProcessorLevel ?? ProcessorLevel),
            "mic.gain" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Percentage,
                _pendingMicrophoneGain ?? _sendingMicrophoneGain ?? MicrophoneGainLevel,
                new RadioValuePresentation(0, 100, "percent", "%", "ascending")),
            "amc.level" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Level,
                _pendingAmcLevel ?? _requestedAmcLevel ?? AmcLevel),
            "agc.mode" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Level, GetActiveAgcMode()),
            "clar.mode" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Level, GetActiveClarMode()),
            "clar.offset" => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Offset, GetActiveClarOffset()),
            "pinnedFrequency.select" => FormatEncoderPinnedFrequency(),
            _ => EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Level, null)
        };
        var isTuning = isFilterOverride || overrideFunction is null
            && action is EncoderAction.Normal or EncoderAction.Slow or EncoderAction.Fine
                or EncoderAction.Fast or EncoderAction.SsbSeek or EncoderAction.BandSelect;
        var osdVfo = TransmitVfo;
        var frequency = osdVfo is 0 or 1 ? GetRequestedFrequency(osdVfo.Value) : null;
        var mode = osdVfo == 0 ? _mainModeCode : osdVfo == 1 ? _subModeCode : null;
        var isTuningLocked = isTuning && !isFilterOverride && DisableEncoderTuningForDataU
            && mode == 'C';
        var filterOsd = GetReceiverFilterOsdState(osdVfo, mode);
        return new EncoderOsdContent(functionName, value, sequence, refreshOnly,
            frequency, mode, isTuning, filterOsd,
            isFilterOverride, isFilterOverride ? overrideFunction : null,
            EncoderAction: action.ToString(),
            EncoderOverrideFunction: overrideFunction,
            IsTuningLocked: isTuningLocked);
    }

    internal EncoderOsdContent RefreshGamingTuning(EncoderOsdContent content)
    {
        // Band selection targets RX, which can differ from TX in SPLIT.
        var vfo = GetReceiveVfo();
        var mode = GetReceiveModeCode();
        return content with
        {
            FrequencyHz = vfo is int index ? GetRequestedFrequency(index) : null,
            ModeCode = mode,
            Filters = GetReceiverFilterOsdState(vfo, mode),
            IsTuningLocked = DisableEncoderTuningForDataU && mode == 'C'
        };
    }

    internal EncoderOsdContent RefreshEncoderOsdContent(EncoderOsdContent previousContent, long sequence,
        bool preserveTuning = false)
    {
        RefreshEncoderDial(IsGlobalKeyPressed);
        var action = _encoderDialAction;
        var overrideFunction = !preserveTuning && action == EncoderAction.Normal
            ? GetActiveEncoderOverrideFunction()
                ?? (IsFilterOverrideFunction(previousContent.EncoderOverrideFunction)
                    ? null
                    : previousContent.EncoderOverrideFunction)
            : null;
        return CreateEncoderOsdContent(
            action, overrideFunction, 0, DLevel, sequence);
    }

    private ReceiverFilterOsdState? GetReceiverFilterOsdState(int? vfo, char? mode)
    {
        var filterState = vfo == 0 ? _mainFilterState : vfo == 1 ? _subFilterState : null;
        if (!IsConnected || filterState is not { } filters)
            return null;

        return new ReceiverFilterOsdState(
            GetWidthHz(filters.WidthCode, mode),
            filters.ShiftHz,
            filters.NotchEnabled,
            filters.NotchHz,
            filters.ContourEnabled,
            filters.ContourFrequencyHz,
            filters.ContourLevelDb,
            filters.ContourWidthCode);
    }

    private bool TryGetActiveReceiverFilterState(
        out int vfo, out char modeCode, out ReceiverFilterCatState filters)
    {
        vfo = TransmitVfo ?? -1;
        modeCode = default;
        filters = default;
        if (!IsConnected || vfo is not (0 or 1))
            return false;

        var mode = vfo == 0 ? _mainModeCode : _subModeCode;
        var state = vfo == 0 ? _mainFilterState : _subFilterState;
        if (mode is not char currentMode || state is not ReceiverFilterCatState currentFilters)
            return false;

        modeCode = currentMode;
        filters = currentFilters;
        return true;
    }

    private static int[] GetSupportedReceiverFilterWidthCodes(char modeCode) =>
        Enumerable.Range(0, 24)
            .Where(code => GetWidthHz(code, modeCode) is not null)
            .ToArray();

    private static bool IsFilterOverrideFunction(string? function) =>
        function is "filter.width" or "filter.shift" or "filter.notch" or "filter.contour";

    internal static int? GetWidthHz(int widthCode, char? modeCode)
    {
        if (widthCode == 0)
        {
            if (modeCode is '1' or '2')
                return 3000;
            if (modeCode is '3' or '6' or '7' or '9')
                return 500;
            if (modeCode is '8' or 'C' or 'E')
                return 3200;
            return null;
        }
        if (widthCode < 0)
            return null;
        if (modeCode is '1' or '2')
        {
            var widths = new[] { 0, 300, 400, 600, 850, 1100, 1200, 1500, 1650, 1800,
                1950, 2100, 2250, 2400, 2450, 2500, 2600, 2700, 2800, 2900, 3000, 3200, 3500, 4000 };
            return widthCode < widths.Length ? widths[widthCode] : null;
        }
        if (modeCode is '3' or '6' or '7' or '8' or '9' or 'C' or 'E')
        {
            var widths = new[] { 0, 50, 100, 150, 200, 250, 300, 350, 400, 450, 500, 600,
                800, 1200, 1400, 1700, 2000, 2400, 3000, 3200, 3500, 4000 };
            return widthCode < widths.Length ? widths[widthCode] : null;
        }
        if (modeCode == 'D' && widthCode == 1) return 6000;
        if (modeCode is '5' or 'B' or 'F' && widthCode == 2) return 9000;
        if (modeCode is '4' or 'A' && widthCode == 3) return 16000;
        return null;
    }

    private static int? GetDefaultReceiverFilterWidthCode(char modeCode) => modeCode switch
    {
        '1' or '2' or '3' or '6' or '7' or '8' or '9' or 'C' or 'E' => 0,
        'D' => 1,
        '5' or 'B' or 'F' => 2,
        '4' or 'A' => 3,
        _ => null
    };

    private static EncoderOsdValue FormatReceiverOsdPercentage(int? level, string function)
    {
        var presentation = RadioEncoderFunctions.All
            .FirstOrDefault(candidate => candidate.Id == function)?.Presentation;
        return EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Percentage, level, presentation);
    }

    private static EncoderOsdValue FormatEncoderLevel(EncoderOsdValueKind kind, int? requestedLevel) =>
        EncoderOsdValueFormatter.Format(kind, requestedLevel);

    private static decimal? GetAdjustedDLevel(decimal? current, int steps)
    {
        if (current is not decimal level || steps == 0)
            return current;
        var amount = Math.Sign(steps) * 0.5m;
        var adjusted = level + amount;
        return adjusted is >= -30m and <= 30m ? adjusted : level;
    }

    private EncoderOsdValue FormatEncoderPinnedFrequency()
    {
        if (TransmitVfo is not (0 or 1))
            return EncoderOsdValueFormatter.Format(EncoderOsdValueKind.PinnedFrequency, null);

        var vfo = TransmitVfo.Value;
        var requested = _pendingFrequencyChanges.TryGetValue(vfo, out var pending) ? pending
            : _activeFrequencyChange is { } active && active.Vfo == vfo ? active : null;
        var frequency = requested?.FrequencyHz ?? (vfo == 0 ? _mainFrequencyHz : _subFrequencyHz);
        var mode = requested?.ModeCode ?? (vfo == 0 ? _mainModeCode : _subModeCode);
        var pin = requested?.PinnedFrequency
            ?? GetPinnedFrequencies(vfo).FirstOrDefault(item =>
                item.FrequencyHz == frequency && item.ModeCode == mode);
        return EncoderOsdValueFormatter.Format(EncoderOsdValueKind.PinnedFrequency,
            string.IsNullOrWhiteSpace(pin?.CallSign) ? pin?.FrequencyHz : pin.CallSign);
    }

    private void SetEncoderAvailability(bool available)
    {
        if (_isDisposed) return;
        IsEncoderAvailable = available;
        if (available)
        {
            RefreshEncoderDial(IsGlobalKeyPressed);
            _encoderDialTimer.Start();
        }
        else
        {
            ResetEncoderMotionAccumulator();
            _encoderDialTimer.Stop();
            var hadOverride = false;
            string? endedFunction = null;
            lock (_encoderOverrideGate)
            {
                hadOverride = _encoderOverrideFunction is not null;
                endedFunction = _encoderOverrideFunction;
                _encoderOverrideFunction = null;
                _encoderOverrideDeadlineTimestamp = 0;
                _encoderOverrideGeneration++;
            }
            if (hadOverride)
            {
                if (endedFunction == "mic.gain")
                {
                    CancelPendingMicrophoneGainRefresh();
                    CancelPendingMicrophoneGainAdjustment();
                }
                PublishFilterOverrideEnded(endedFunction);
                _encoderOverrideTimer.Stop();
                RefreshEncoderDial(IsGlobalKeyPressed);
                PublishEncoderFunctionChanged();
                OnPropertyChanged(nameof(EncoderDialText));
                PublishRadioApiStateChanged();
            }
        }
    }

    private void SetEncoderConnectionState(RotaryEncoderConnectionState state)
    {
        if (_isDisposed) return;
        IsEncoderConnected = state == RotaryEncoderConnectionState.Connected;
        IsEncoderConnecting = state == RotaryEncoderConnectionState.Connecting;
    }

    private void RefreshEncoderDial(Func<int, bool> isPressed)
    {
        var modifiers = ReadEncoderModifiers(isPressed);
        UpdateEncoderDial(modifiers, modifiers != EncoderModifiers.None && HasOtherEncoderKeysPressed(isPressed));
    }

    private void UpdateEncoderDial(EncoderModifiers modifiers, bool otherKeyPressed)
    {
        SetEncoderDialAction(GetEncoderAction(modifiers, otherKeyPressed));
    }

    private void SetEncoderDialAction(EncoderAction action)
    {
        if (_encoderDialAction == action) return;
        ResetEncoderMotionAccumulator();
        _encoderDialAction = action;
        OnPropertyChanged(nameof(EncoderDialText));
        PublishEncoderFunctionChanged();
    }

    private void PublishEncoderFunctionChanged()
    {
        if (!_isDisposed && EncoderOsdEnabled)
        {
            var overrideFunction = _encoderDialAction == EncoderAction.Normal
                ? GetActiveEncoderOverrideFunction() : null;
            EncoderFunctionChanged?.Invoke(
                GetEncoderActionDisplayName(_encoderDialAction, overrideFunction),
                overrideFunction is null && IsTuningFunction(_encoderDialAction, null),
                _encoderOsdSequence);
        }
    }

    private void AdjustEncoderVolume(int vfo, int steps)
    {
        var current = vfo == 0 ? MainVolumeLevel : SubVolumeLevel;
        SetVolumeLevelFromUser(vfo, Math.Clamp(current + steps * (double)VolumeStep, 0, 255));
    }

    private static readonly int[] EncoderTxPowerPositions = [5, 10, 15, 20, 25, 30, 50, 100];

    private bool TryHandleEncoderOverride(int steps) => TryHandleEncoderOverrideWithFunction(steps, out _);

    private bool TryHandleEncoderOverrideWithFunction(int steps, out string? function) =>
        TryHandleEncoderOverrideWithFunction(steps, out function, out _);

    private bool TryHandleEncoderOverrideWithFunction(int steps, out string? function, out Task? valueChange)
    {
        lock (_encoderOverrideGate)
        {
            function = _encoderOverrideFunction;
        }
        valueChange = null;
        if (function is null)
            return false;

        ResetEncoderOverrideTimer();
        switch (function)
        {
            case "tx.power":
                valueChange = AdjustEncoderTxPower(steps);
                break;
            case "main.volume":
                AdjustEncoderVolume(0, steps);
                break;
            case "sub.volume":
                AdjustEncoderVolume(1, steps);
                break;
            case "main.rfGain":
                AdjustMainRfGain(steps);
                break;
            case "sub.rfGain":
                AdjustSubRfGain(steps);
                break;
            case "main.squelch":
                AdjustMainSquelch(steps);
                break;
            case "sub.squelch":
                AdjustSubSquelch(steps);
                break;
            case "nb.level":
                valueChange = ChangeNoiseBlankerLevelAsync(Math.Sign(steps));
                break;
            case "dnr.level":
                valueChange = ChangeDigitalNoiseReductionLevelAsync(Math.Sign(steps));
                break;
            case "dLevel":
                valueChange = ChangeDLevelAsync(Math.Sign(steps) * 0.5m);
                break;
            case "proc.level":
                AdjustProcessorLevel(steps);
                break;
            case "mic.gain":
                AdjustMicrophoneGain(steps);
                break;
            case "amc.level":
                AdjustAmcLevel(steps);
                break;
            case "agc.mode":
                valueChange = AdjustAgcAsync(steps);
                break;
            case "clar.mode":
                AdjustClarifier(0, steps);
                break;
            case "clar.offset":
                AdjustClarifier(1, steps);
                break;
            case "filter.width":
            case "filter.shift":
            case "filter.notch":
            case "filter.contour":
                AdjustReceiverFilter(function, steps);
                break;
            case "pinnedFrequency.select":
                SelectNextPinnedFrequency(steps);
                break;
        }
        return true;
    }

    private void AdjustReceiverFilter(string function, int steps)
    {
        if (steps == 0 || !TryGetActiveReceiverFilterState(out var vfo, out var modeCode, out var filters))
            return;

        var target = filters;
        var writeValue = true;
        bool? notchEnabledCommand = null;
        bool? contourEnabledCommand = null;
        switch (function)
        {
            case "filter.width":
            {
                var codes = GetSupportedReceiverFilterWidthCodes(modeCode);
                var index = Array.IndexOf(codes, filters.WidthCode);
                if (index < 0 || codes.Length < 2)
                    return;
                var next = (int)Math.Clamp((long)index + steps, 0, codes.Length - 1);
                if (next == index)
                    return;
                target = filters with { WidthCode = codes[next] };
                break;
            }
            case "filter.shift":
            {
                var next = (int)Math.Clamp((long)filters.ShiftHz + (long)steps * 20, -1200, 1200);
                if (next == filters.ShiftHz)
                    return;
                target = filters with { ShiftHz = next };
                break;
            }
            case "filter.notch":
            {
                var current = filters.NotchEnabled && filters.NotchHz is int notch ? notch : 0;
                var next = (int)Math.Clamp((long)current + (long)steps * 10, 0, 3200);
                if (next == current)
                    return;
                var enabled = next > 0;
                notchEnabledCommand = enabled != filters.NotchEnabled ? enabled : null;
                target = filters with { NotchEnabled = enabled, NotchHz = next > 0 ? next : filters.NotchHz };
                writeValue = next > 0;
                break;
            }
            case "filter.contour":
            {
                var current = filters.ContourEnabled && filters.ContourFrequencyHz is int contour ? contour : 0;
                var next = (int)Math.Clamp((long)current + (long)steps * 10, 0, 3200);
                if (next == current)
                    return;
                var enabled = next > 0;
                contourEnabledCommand = enabled != filters.ContourEnabled ? enabled : null;
                target = filters with
                {
                    ContourEnabled = enabled,
                    ContourFrequencyHz = next > 0 ? next : filters.ContourFrequencyHz
                };
                writeValue = next > 0;
                break;
            }
            default:
                return;
        }

        QueueReceiverFilterAdjustment(vfo, modeCode, function, target, writeValue,
            notchEnabledCommand, contourEnabledCommand);
    }

    private void QueueReceiverFilterAdjustment(int vfo, char modeCode, string function,
        ReceiverFilterCatState target, bool writeValue, bool? notchEnabledCommand, bool? contourEnabledCommand)
    {
        var generation = _receiverFilterAdjustmentGeneration;
        if (_pendingReceiverFilterAdjustment is { } pending
            && pending.Generation == generation && pending.Vfo == vfo && pending.Function == function)
        {
            notchEnabledCommand ??= pending.NotchEnabledCommand;
            contourEnabledCommand ??= pending.ContourEnabledCommand;
            writeValue |= pending.WriteValue;
        }

        var adjustment = new ReceiverFilterAdjustment(vfo, modeCode, function, target, writeValue,
            notchEnabledCommand, contourEnabledCommand, generation);
        _pendingReceiverFilterAdjustment = adjustment;
        _receiverFilterAutoInfoGuard = adjustment;
        _receiverFilterAutoInfoGuardUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        SetReceiverFilterState(vfo, target);
        if (!_receiverFilterAdjustmentRunning)
            _ = SendReceiverFilterAdjustmentsAsync();
    }

    private async Task SendReceiverFilterAdjustmentsAsync()
    {
        if (_receiverFilterAdjustmentRunning)
            return;

        _receiverFilterAdjustmentRunning = true;
        var connection = _catOperationsCancellation;
        try
        {
            while (_pendingReceiverFilterAdjustment is { } adjustment && connection is not null)
            {
                await Task.Delay(45, connection.Token);
                if (!ReferenceEquals(connection, _catOperationsCancellation)
                    || adjustment.Generation != _receiverFilterAdjustmentGeneration
                    || _pendingReceiverFilterAdjustment is null)
                    continue;

                adjustment = _pendingReceiverFilterAdjustment;
                _pendingReceiverFilterAdjustment = null;
                _sendingReceiverFilterAdjustment = adjustment;
                await RunCatTaskAsync(async () =>
                {
                    switch (adjustment.Function)
                    {
                        case "filter.width":
                            _cat.SetReceiverFilterWidth(adjustment.Vfo, adjustment.Target.WidthCode);
                            break;
                        case "filter.shift":
                            _cat.SetIfShift(adjustment.Vfo, adjustment.Target.ShiftHz);
                            break;
                        case "filter.notch":
                            if (adjustment.Target.NotchEnabled && adjustment.WriteValue
                                && adjustment.Target.NotchHz is int notchHz)
                            {
                                _setManualNotchFrequency(adjustment.Vfo, notchHz);
                                if (adjustment.NotchEnabledCommand == true)
                                    await WaitForFilterCommandSpacingAsync(connection.Token);
                            }
                            if (adjustment.NotchEnabledCommand is bool notchEnabled)
                                _setManualNotchEnabled(adjustment.Vfo, notchEnabled);
                            break;
                        case "filter.contour":
                            if (adjustment.Target.ContourEnabled && adjustment.WriteValue
                                && adjustment.Target.ContourFrequencyHz is int contourHz)
                            {
                                _setContourFrequency(adjustment.Vfo, contourHz);
                                if (adjustment.ContourEnabledCommand == true)
                                    await WaitForFilterCommandSpacingAsync(connection.Token);
                            }
                            if (adjustment.ContourEnabledCommand is bool contourEnabled)
                                _setContourEnabled(adjustment.Vfo, contourEnabled);
                            break;
                    }
                    return true;
                }, canExecute: () =>
                    ReferenceEquals(connection, _catOperationsCancellation)
                    && adjustment.Generation == _receiverFilterAdjustmentGeneration
                    && TransmitVfo == adjustment.Vfo
                    && (adjustment.Vfo == 0 ? _mainModeCode : _subModeCode) == adjustment.ModeCode);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                _receiverFilterAutoInfoGuard = null;
                SetStatusError(Localize("Nie udało się ustawić filtru: ", "Failed to set filter: ") + exception.Message);
                await RefreshReceiverFilterStateAfterFailureAsync(connection);
            }
        }
        finally
        {
            _sendingReceiverFilterAdjustment = null;
            _receiverFilterAdjustmentRunning = false;
            if (_pendingReceiverFilterAdjustment is not null
                && connection is not null && ReferenceEquals(connection, _catOperationsCancellation))
                _ = SendReceiverFilterAdjustmentsAsync();
        }
    }

    private async Task RefreshReceiverFilterStateAfterFailureAsync(CancellationTokenSource? connection)
    {
        if (connection is null || !ReferenceEquals(connection, _catOperationsCancellation)
            || TransmitVfo is not (0 or 1))
            return;

        var vfo = TransmitVfo.Value;
        try
        {
            var actual = await RunCatAsync(() => _cat.ReadReceiverFilterState(vfo), canExecute: () =>
                ReferenceEquals(connection, _catOperationsCancellation) && TransmitVfo == vfo);
            if (ReferenceEquals(connection, _catOperationsCancellation))
                SetReceiverFilterState(vfo, actual);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
                SetStatusError(Localize("Nie udało się ponownie odczytać stanu filtru: ",
                    "Failed to resynchronize filter state: ") + exception.Message);
        }
    }

    private void SetReceiverFilterState(int vfo, ReceiverFilterCatState state)
    {
        if (vfo == 0)
            _mainFilterState = state;
        else
            _subFilterState = state;
        UpdateCallsignSerial();
        PublishRadioApiStateChanged();
        RefreshFilterOverrideOsd();
    }

    private bool IgnoreStaleReceiverFilterAutoInformation(
        int vfo, string function, int? widthCode = null, int? shiftHz = null,
        bool? enabled = null, int? frequencyHz = null)
    {
        var adjustment = _pendingReceiverFilterAdjustment ?? _sendingReceiverFilterAdjustment
            ?? _receiverFilterAutoInfoGuard;
        if (adjustment is null || adjustment.Vfo != vfo
            || Stopwatch.GetTimestamp() > _receiverFilterAutoInfoGuardUntil
            || adjustment.Function != function)
            return false;

        return function switch
        {
            "filter.width" => widthCode != adjustment.Target.WidthCode,
            "filter.shift" => shiftHz != adjustment.Target.ShiftHz,
            "filter.notch" => enabled is bool notchEnabled
                ? notchEnabled != adjustment.Target.NotchEnabled
                : frequencyHz != (adjustment.Target.NotchEnabled ? adjustment.Target.NotchHz : 0),
            "filter.contour" => enabled is bool contourEnabled
                ? contourEnabled != adjustment.Target.ContourEnabled
                : frequencyHz != (adjustment.Target.ContourEnabled ? adjustment.Target.ContourFrequencyHz : 0),
            _ => false
        };
    }

    private void RefreshFilterOverrideOsd()
    {
        var function = GetActiveEncoderOverrideFunction();
        if (!EncoderOsdEnabled)
            return;

        if (IsFilterOverrideFunction(function))
        {
            var sequence = ++_encoderOsdSequence;
            EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(
                EncoderAction.Normal, function, 0, DLevel, sequence));
            return;
        }

        if (function is null && _encoderOsdSequence > 0)
        {
            EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(
                EncoderAction.Normal, null, 0, DLevel, _encoderOsdSequence, refreshOnly: true));
        }
    }

    private Task? AdjustEncoderTxPower(int steps)
    {
        if (!CanSetRfPower || (_encoderPowerPendingTarget ?? _rfPowerWatts) is not int current)
            return null;

        if (GetEncoderTxPowerTarget(current, MaximumRfPower, steps) is int target)
            return StartRfPowerPreset(target.ToString(CultureInfo.InvariantCulture), fromEncoder: true);
        return null;
    }

    private static int? GetEncoderTxPowerTarget(int current, int maximum, int steps)
    {
        var available = EncoderTxPowerPositions.Where(watts => watts <= maximum);
        var target = steps > 0
            ? available.FirstOrDefault(watts => watts > current)
            : steps < 0 ? available.LastOrDefault(watts => watts < current) : 0;
        return target == 0 ? null : target;
    }

    private void AdjustMainRfGain(int steps)
    {
        if (MainRfGainLevel is int level) AdjustReceiverLevel("RG", 0, level, steps);
    }

    private void AdjustSubRfGain(int steps)
    {
        if (SubRfGainLevel is int level) AdjustReceiverLevel("RG", 1, level, steps);
    }

    private void AdjustMainSquelch(int steps)
    {
        if (MainSquelchLevel is int level) AdjustReceiverLevel("SQ", 0, level, steps);
    }

    private void AdjustSubSquelch(int steps)
    {
        if (SubSquelchLevel is int level) AdjustReceiverLevel("SQ", 1, level, steps);
    }

    private async void AdjustReceiverLevel(string command, int vfo, int level, int steps)
    {
        if (!IsConnected || steps == 0) return;
        var requested = Math.Clamp(level + Math.Sign(steps) * 5, 0, 255);
        if (requested == level) return;
        ApplyReceiverLevel(command, vfo, requested);
        var index = vfo * 2 + (command == "SQ" ? 1 : 0);
        var version = _receiverLevelVersions[index];
        var connection = _catOperationsCancellation;
        try
        {
            await RunCatAsync(() =>
            {
                if (command == "RG") _cat.SetRfGain(vfo, requested);
                else _cat.SetSquelch(vfo, requested);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                if (version == _receiverLevelVersions[index]) ApplyReceiverLevel(command, vfo, null);
                SetStatusError($"Nie udało się ustawić {command}{vfo}: {exception.Message}");
            }
        }
    }

    private Task? OnSsbSeekMotion(int steps)
    {
        if (steps == 0 || IsTransmitting || !SdrSsbDetectionEnabled || !IsAnySdrEnabled
            || _ssbSeekResolver is null || TransmitVfo is not int vfo
            || !CanTuneEncoderVfo(vfo))
            return null;
        var mode = GetReceiveModeCode();
        if (mode is not ('1' or '2'))
            return null;
        if (GetRequestedFrequency(vfo) is not int frequencyHz)
            return null;
        var targetHz = frequencyHz;
        var seekRight = steps > 0;
        for (long remaining = Math.Abs((long)steps); remaining > 0; remaining--)
        {
            var target = _ssbSeekResolver(targetHz, seekRight, mode);
            if (target is not long resolved || resolved < int.MinValue || resolved > int.MaxValue
                || (seekRight ? resolved <= targetHz : resolved >= targetHz))
                break;
            targetHz = (int)resolved;
        }
        if (targetHz == frequencyHz)
            return null;
        return QueueFrequencyChange(vfo, targetHz, isEncoder: true);
    }

    private Task? OnEncoderMotion(int steps, int stepHz)
    {
        if (steps == 0 || stepHz == 0 || TransmitVfo is not int vfo || !CanTuneEncoderVfo(vfo))
        {
            return null;
        }

        if (GetRequestedFrequency(vfo) is int currentFrequency)
        {
            var frequency = CalculateEncoderFrequency(currentFrequency, steps, stepHz);
            if (frequency != currentFrequency)
            {
                return QueueFrequencyChange(vfo, frequency, isEncoder: true);
            }
        }
        return null;
    }

    private static int CalculateEncoderFrequency(int currentFrequency, long steps, int stepHz)
    {
        if (steps == 0) return currentFrequency;
        var targetStep = currentFrequency / stepHz + steps;
        if (steps < 0 && currentFrequency % stepHz != 0) targetStep++;
        return (int)Math.Clamp(targetStep * stepHz, 0, 999_999_999);
    }

    public Task AdjustFrequencyDigitAsync(int vfo, int digitOrdinal, int direction)
    {
        if (vfo is not (0 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(vfo), "VFO must be 0 (MAIN) or 1 (SUB).");
        }

        if (direction is not (-1 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(direction), "Direction must be -1 or 1.");
        }

        if (!IsConnected
            || !(vfo == 0 ? IsMainFrequencyEditable : IsSubFrequencyEditable)
            || GetRequestedFrequency(vfo) is not int baseFrequency)
        {
            return Task.CompletedTask;
        }

        var requestedFrequency = AdjustFrequencyAtDigit(baseFrequency, digitOrdinal, direction);
        if (requestedFrequency == baseFrequency)
        {
            return Task.CompletedTask;
        }

        return QueueFrequencyChange(vfo, requestedFrequency);
    }

    private static int AdjustFrequencyAtDigit(int frequencyHz, int digitOrdinal, int direction)
    {
        if (frequencyHz is < 0 or > 999_999_999)
        {
            throw new ArgumentOutOfRangeException(nameof(frequencyHz), "Frequency must fit in nine digits.");
        }

        var digitCount = FormatFrequency(frequencyHz).Count(static character => character is >= '0' and <= '9');
        if (digitOrdinal < 0 || digitOrdinal >= digitCount)
        {
            throw new ArgumentOutOfRangeException(nameof(digitOrdinal));
        }

        if (direction is not (-1 or 1))
        {
            throw new ArgumentOutOfRangeException(nameof(direction));
        }

        var placeValue = 1;
        for (var exponent = digitCount - digitOrdinal - 1; exponent > 0; exponent--)
        {
            placeValue *= 10;
        }

        var adjustedFrequency = (long)frequencyHz + (long)direction * placeValue;
        return (int)Math.Clamp(adjustedFrequency, 0, 999_999_999);
    }

    private ObservableCollection<PinnedFrequencyViewModel> GetPinnedFrequencies(int vfo) =>
        vfo == 0 ? MainPinnedFrequencies : SubPinnedFrequencies;

    private Task? SelectNextPinnedFrequency(int steps)
    {
        if (!IsConnected || TransmitVfo is not (0 or 1) || steps == 0) return null;
        var vfo = TransmitVfo.Value;
        if (!CanTuneEncoderVfo(vfo)) return null;
        var pins = GetPinnedFrequencies(vfo);
        if (pins.Count == 0) return null;

        var requested = _pendingFrequencyChanges.TryGetValue(vfo, out var pending) ? pending
            : _activeFrequencyChange is { } active && active.Vfo == vfo ? active : null;
        if (requested is not null && (!ReferenceEquals(requested.Connection, _catOperationsCancellation)
            || (requested.IsEncoder || requested.PinnedFrequency is not null)
                && requested.EncoderGeneration != _encoderAdjustmentGeneration
            || requested.PinnedFrequency is not null && !pins.Contains(requested.PinnedFrequency)))
            requested = null;
        var frequency = requested?.FrequencyHz ?? (vfo == 0 ? _mainFrequencyHz : _subFrequencyHz);
        var mode = requested?.ModeCode ?? (vfo == 0 ? _mainModeCode : _subModeCode);
        var index = -1;
        for (var i = 0; i < pins.Count; i++)
            if (pins[i].FrequencyHz == frequency && pins[i].ModeCode == mode)
            {
                index = i;
                break;
            }

        var offset = (int)(Math.Abs((long)steps) % pins.Count);
        var target = index < 0
            ? steps > 0 ? (int)((Math.Abs((long)steps) - 1) % pins.Count)
                : pins.Count - 1 - (int)((Math.Abs((long)steps) - 1) % pins.Count)
            : (index + (steps > 0 ? offset : -offset) + pins.Count) % pins.Count;
        var pin = pins[target];
        if (requested is null && frequency == pin.FrequencyHz && mode == pin.ModeCode) return null;
        if (requested is not null && requested.FrequencyHz == pin.FrequencyHz && requested.ModeCode == pin.ModeCode) return null;
        return SelectPinnedFrequency(vfo, pin.FrequencyHz, pin.ModeCode, pin, RadioCommandOrigin.Encoder);
    }

    private Task SelectPinnedFrequency(int vfo, int frequencyHz, char modeCode, PinnedFrequencyViewModel? pinnedFrequency = null,
        RadioCommandOrigin origin = RadioCommandOrigin.Gui)
    {
        if (!IsConnected)
        {
            return Task.CompletedTask;
        }

        var isAlreadySelectedTransmitFrequency = vfo switch
        {
            0 => TransmitVfo == 0 && _mainFrequencyHz == frequencyHz && _mainModeCode == modeCode,
            1 => TransmitVfo == 1 && _subFrequencyHz == frequencyHz && _subModeCode == modeCode,
            _ => false
        };
        if (isAlreadySelectedTransmitFrequency)
        {
            _callsignSerial.RequestResend();
        }

        return QueueFrequencyChange(vfo, frequencyHz, modeCode, pinnedFrequency: pinnedFrequency, origin: origin);
    }

    internal static string FormatSMeterValue(int raw)
    {
        if (raw <= HdmiStatusPanelCatalog.SMeterS9MaximumRaw)
        {
            var sLevel = (int)Math.Round(raw * 9.0 / 125, MidpointRounding.AwayFromZero);
            return $"S{sLevel}";
        }

        var dbOverS9 = raw <= 172
            ? (raw - 125) * 20.0 / 47
            : raw <= 220
                ? 20 + (raw - 172) * 20.0 / 48
                : 40 + (raw - 220) * 20.0 / 35;
        return $"S9+{Math.Round(dbOverS9, MidpointRounding.AwayFromZero):0} dB";
    }

    private static double ConvertPowerReading(int raw)
    {
        var first = PowerCalibration[0];
        var second = PowerCalibration[1];
        if (raw <= first.Raw)
        {
            return Math.Clamp(
                first.Watts + (raw - first.Raw) * (second.Watts - first.Watts) / (second.Raw - first.Raw),
                0,
                100);
        }

        for (var index = 1; index < PowerCalibration.Length; index++)
        {
            var lower = PowerCalibration[index - 1];
            var upper = PowerCalibration[index];
            if (raw <= upper.Raw)
            {
                return lower.Watts + (raw - lower.Raw) * (upper.Watts - lower.Watts) / (upper.Raw - lower.Raw);
            }
        }

        var last = PowerCalibration[PowerCalibration.Length - 1];
        var previous = PowerCalibration[PowerCalibration.Length - 2];
        var extrapolated = last.Watts + (raw - last.Raw) * (last.Watts - previous.Watts) / (last.Raw - previous.Raw);
        return Math.Clamp(extrapolated, 0, 100);
    }

    private static double ConvertSwrReading(int raw)
    {
        var first = SwrCalibration[0];
        if (raw <= first.Raw)
        {
            return first.Swr;
        }

        for (var index = 1; index < SwrCalibration.Length; index++)
        {
            var lower = SwrCalibration[index - 1];
            var upper = SwrCalibration[index];
            if (raw <= upper.Raw)
            {
                return lower.Swr + (raw - lower.Raw) * (upper.Swr - lower.Swr) / (upper.Raw - lower.Raw);
            }
        }

        var last = SwrCalibration[SwrCalibration.Length - 1];
        var previous = SwrCalibration[SwrCalibration.Length - 2];
        return last.Swr + (raw - last.Raw) * (last.Swr - previous.Swr) / (last.Raw - previous.Raw);
    }

    private static int ConvertAlcReading(int raw) =>
        Math.Clamp((int)Math.Round(raw * 100.0 / 255, MidpointRounding.AwayFromZero), 0, 100);

    private static bool TryParseTransmitVfo(string message, out int transmitVfo)
    {
        transmitVfo = -1;
        if (message.Length != 3
            || !message.StartsWith("FT", StringComparison.OrdinalIgnoreCase)
            || message[2] is not ('0' or '1'))
        {
            return false;
        }

        transmitVfo = message[2] - '0';
        return true;
    }

    private static bool TryParseTransmitStatus(string message, out bool isTransmitting)
    {
        isTransmitting = false;
        if (message.Length != 3
            || !message.Equals("TX0", StringComparison.OrdinalIgnoreCase)
                && !message.Equals("TX1", StringComparison.OrdinalIgnoreCase)
                && !message.Equals("TX2", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        isTransmitting = message[2] != '0';
        return true;
    }

    private static bool TryParseVfoAudioGain(string message, out int vfo, out int audioGain)
    {
        vfo = -1;
        audioGain = 0;
        if (message.Length != 6
            || !message.StartsWith("AG", StringComparison.OrdinalIgnoreCase)
            || message[2] is not ('0' or '1')
            || !int.TryParse(message.AsSpan(3, 3), out audioGain)
            || audioGain is < 0 or > 255)
        {
            return false;
        }

        vfo = message[2] - '0';
        return true;
    }

    private void SetAudioGainFromRadio(int vfo, int level)
    {
        _isApplyingRadioAudioGain = true;
        try
        {
            if (vfo == 0)
            {
                MainVolumeLevel = level;
                IsMainVolumeMuted = level == 0;
                if (level > 0)
                {
                    _mainVolumeBeforeMute = level;
                }
            }
            else
            {
                SubVolumeLevel = level;
                IsSubVolumeMuted = level == 0;
                if (level > 0)
                {
                    _subVolumeBeforeMute = level;
                }
            }
        }
        finally
        {
            _isApplyingRadioAudioGain = false;
        }
    }

    private static string FormatAudioGainDisplay(int level) =>
        $"{(int)Math.Round(level * 100.0 / 255, MidpointRounding.AwayFromZero)}%";

    private void UpdateRfPowerContext()
    {
        RefreshPowerWarnings();
        var frequency = TransmitVfo == 0 ? _mainFrequencyHz : TransmitVfo == 1 ? _subFrequencyHz : null;
        var mode = TransmitVfo == 0 ? _mainModeCode : TransmitVfo == 1 ? _subModeCode : null;
        int? band = frequency switch
        {
            > 0 and <= 30_000_000 => 5,
            >= 50_000_000 and < 60_000_000 => 6,
            >= 70_000_000 and < 80_000_000 => 7,
            >= 136_000_000 and < 174_000_000 => 8,
            >= 400_000_000 and < 480_000_000 => 9,
            _ => null
        };
        (int Vfo, int Band, bool IsAm)? context =
            TransmitVfo is int vfo && band is int bandItem && mode is char modeCode
                ? (vfo, bandItem, modeCode is '5' or 'D')
                : null;
        if (_rfPowerContext == context)
        {
            return;
        }

        _rfPowerContext = context;
        if (IsConnected && _rfPowerLimits.Count > 0)
        {
            CancelRfPowerChange();
            _rfPowerWatts = null;
            RefreshRfPowerControls();
            if (_frequencyRefreshDelayPending)
            {
                _frequencyRfPowerRefreshPending = true;
            }
            else
            {
                var cancellation = new CancellationTokenSource();
                _rfPowerChangeCancellation = cancellation;
                _ = ReadRfPowerForContextAsync(cancellation);
            }
        }
        else
        {
            RefreshRfPowerControls();
        }
    }

    private void ApplyRfPowerFromRadio(int watts)
    {
        _spa1Detected = true;
        BeginInitialTunerStateRead();
        RefreshTunerAlert();
        _rfPowerVersion++;
        if (_rfPowerReadError is { } powerError)
        {
            _rfPowerReadError = null;
            if (_statusMessage.Contains(powerError, StringComparison.Ordinal))
            {
                var remaining = _statusMessage.Replace(powerError, string.Empty, StringComparison.Ordinal).Trim();
                SetStatusMessage(remaining, isError: remaining.Length > 0 && _isStatusMessageError);
            }
        }
        _rfPowerWatts = watts;
        RefreshRfPowerControls();
        UpdateCallsignSerial();
    }

    private void RefreshRfPowerControls()
    {
        OnPropertyChanged(nameof(RfPowerWatts));
        OnPropertyChanged(nameof(MaximumRfPower));
        OnPropertyChanged(nameof(CanSetRfPower));
        OnPropertyChanged(nameof(PowerOutputMeterMaximum));
        OnPropertyChanged(nameof(PowerOutputMeterMaximumReading));
        OnPropertyChanged(nameof(RfPowerReading));
        OnPropertyChanged(nameof(RfPowerBarValue));
        OnPropertyChanged(nameof(RfPowerOverLimitReading));
        RefreshPowerWarnings();
        OnPropertyChanged(nameof(IsRfPower5Selected));
        OnPropertyChanged(nameof(IsRfPower10Selected));
        OnPropertyChanged(nameof(IsRfPower15Selected));
        OnPropertyChanged(nameof(IsRfPower20Selected));
        OnPropertyChanged(nameof(IsRfPower25Selected));
        OnPropertyChanged(nameof(IsRfPower30Selected));
        OnPropertyChanged(nameof(IsRfPower50Selected));
        OnPropertyChanged(nameof(IsRfPower100Selected));
        SelectRfPowerPresetCommand.NotifyCanExecuteChanged();
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
    }

    private RadioApiCommandStart StartSetSplitFromApi(bool isSplit)
    {
        if (_isDisposed || !IsConnected)
        {
            return new RadioApiCommandStart(false, "radio_disconnected",
                "The radio is not connected; the command was not queued.");
        }

        if (!TryPrepareApiRouting($"split:{isSplit}", out var routing, out var rejection)) return rejection;
        return new RadioApiCommandStart(true, Completion: SetSplitFromApiAsync(isSplit, routing));
    }

    private RadioApiCommandStart StartToggleSplitFromApi()
    {
        if (_isDisposed || !IsConnected)
        {
            return new RadioApiCommandStart(false, "radio_disconnected",
                "The radio is not connected; the command was not queued.");
        }

        if (!TryPrepareApiRouting("toggle-split", out var routing, out var rejection)) return rejection;
        return new RadioApiCommandStart(true, Completion: SetSplitFromApiAsync(null, routing));
    }

    private RadioApiCommandStart StartToggleNotchFromApi() =>
        StartToggleReceiverFilterFromApi("filter.notch");

    private RadioApiCommandStart StartToggleContourFromApi() =>
        StartToggleReceiverFilterFromApi("filter.contour");

    private RadioApiCommandStart StartResetReceiverFilterFromApi(string command)
    {
        if (_isDisposed || !IsConnected || _catOperationsCancellation is null)
            return new RadioApiCommandStart(false, "radio_disconnected", "The radio is not connected; the command was not queued.");
        if (!TryGetActiveReceiverFilterState(out var vfo, out var modeCode, out var filters))
            return new RadioApiCommandStart(false, "function_unavailable", "The active receiver filter state has not been synchronized.");

        var widthCode = command == "filter.width.reset" ? GetDefaultReceiverFilterWidthCode(modeCode) : null;
        if (command == "filter.width.reset" && widthCode is null)
            return new RadioApiCommandStart(false, "function_unavailable", "WIDTH reset is not documented for the active mode.");

        var (function, target) = command switch
        {
            "filter.shift.reset" => ("filter.shift", filters with { ShiftHz = 0 }),
            "filter.width.reset" => ("filter.width", filters with { WidthCode = widthCode!.Value }),
            "filter.notch.off" => ("filter.notch", filters with { NotchEnabled = false }),
            "filter.contour.off" => ("filter.contour", filters with { ContourEnabled = false }),
            _ => (string.Empty, filters)
        };
        if (function.Length == 0)
            return new RadioApiCommandStart(false, "unsupported_command", "Unknown filter reset.");

        CancelPendingReceiverFilterAdjustment();
        var adjustment = new ReceiverFilterAdjustment(vfo, modeCode, function, target, true, null, null,
            _receiverFilterAdjustmentGeneration);
        _receiverFilterAutoInfoGuard = adjustment;
        _receiverFilterAutoInfoGuardUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        return new RadioApiCommandStart(true, Completion: ResetReceiverFilterFromApiAsync(adjustment, _catOperationsCancellation));
    }

    private async Task<RadioApiCommandOutcome> ResetReceiverFilterFromApiAsync(
        ReceiverFilterAdjustment adjustment, CancellationTokenSource connection)
    {
        bool IsCurrent() => ReferenceEquals(connection, _catOperationsCancellation)
            && adjustment.Generation == _receiverFilterAdjustmentGeneration
            && ReferenceEquals(_receiverFilterAutoInfoGuard, adjustment)
            && TransmitVfo == adjustment.Vfo
            && (adjustment.Vfo == 0 ? _mainModeCode : _subModeCode) == adjustment.ModeCode;
        try
        {
            var actual = await RunCatTaskAsync(async () =>
            {
                switch (adjustment.Function)
                {
                    case "filter.width": _setReceiverFilterWidth(adjustment.Vfo, adjustment.Target.WidthCode); break;
                    case "filter.shift": _setIfShift(adjustment.Vfo, 0); break;
                    case "filter.notch": _setManualNotchEnabled(adjustment.Vfo, false); break;
                    case "filter.contour": _setContourEnabled(adjustment.Vfo, false); break;
                }
                await WaitForFilterCommandSpacingAsync(connection.Token);
                if (!IsCurrent())
                    throw new OperationCanceledException("The active receiver or filter operation changed.");
                return _readReceiverFilterValue(adjustment.Vfo, adjustment.Function);
            }, connection.Token, IsCurrent);
            if (!IsCurrent())
                return new RadioApiCommandOutcome(false, ErrorCode: "radio_busy", ErrorMessage: "The active receiver or filter operation changed.");
            _receiverFilterAutoInfoGuard = null;
            _receiverFilterAutoInfoGuardUntil = 0;
            var current = adjustment.Vfo == 0 ? _mainFilterState : _subFilterState;
            if (current is not ReceiverFilterCatState filters)
                return new RadioApiCommandOutcome(false, ErrorCode: "radio_busy", ErrorMessage: "The receiver filter state is unavailable.");
            var confirmed = adjustment.Function switch
            {
                "filter.width" => filters with { WidthCode = actual },
                "filter.shift" => filters with { ShiftHz = actual },
                "filter.notch" => filters with { NotchEnabled = actual != 0 },
                "filter.contour" => filters with { ContourEnabled = actual != 0 },
                _ => filters
            };
            SetReceiverFilterState(adjustment.Vfo, confirmed);
            var applied = adjustment.Function switch
            {
                "filter.width" => GetWidthHz(actual, adjustment.ModeCode) == GetWidthHz(adjustment.Target.WidthCode, adjustment.ModeCode),
                "filter.shift" => actual == 0,
                "filter.notch" or "filter.contour" => actual == 0,
                _ => false
            };
            return applied ? new RadioApiCommandOutcome(true) :
                new RadioApiCommandOutcome(false, ErrorCode: "filter_not_applied", ErrorMessage: "The radio did not confirm the requested filter state.");
        }
        catch (OperationCanceledException)
        {
            return new RadioApiCommandOutcome(false, ErrorCode: IsConnected ? "radio_busy" : "radio_disconnected",
                ErrorMessage: "The filter reset was superseded or the radio disconnected.");
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (IsCurrent())
            {
                _receiverFilterAutoInfoGuard = null;
                _receiverFilterAutoInfoGuardUntil = 0;
                SetStatusError(Localize("Nie udało się zresetować filtru: ", "Failed to reset filter: ") + exception.Message);
            }
            return new RadioApiCommandOutcome(false, ErrorCode: "radio_communication_error",
                ErrorMessage: $"CAT communication failed: {exception.Message}");
        }
        finally
        {
            if (ReferenceEquals(_receiverFilterAutoInfoGuard, adjustment))
            {
                _receiverFilterAutoInfoGuard = null;
                _receiverFilterAutoInfoGuardUntil = 0;
            }
        }
    }

    private string? GetActiveAgcMode()
    {
        if (!IsConnected || TransmitVfo is not (0 or 1))
            return null;
        return _agcModes[TransmitVfo.Value] switch
        {
            0 => "OFF", 1 => "FAST", 2 => "MID", 3 => "SLOW", 4 => "AUTO", _ => null
        };
    }

    private void ApplyDnfState(int vfo, bool? enabled)
    {
        if (enabled is not null)
        {
            _dspUnavailableContexts[vfo, 0] = null;
            _dspRetryAfter[vfo, 0] = 0;
        }
        _dspStateVersions[vfo, 0]++;
        _dnfStates[vfo] = enabled;
        PublishRadioApiStateChanged();
    }

    private void ApplyAgcState(int vfo, int? mode)
    {
        var changed = _agcModes[vfo] != mode;
        if (mode is not null)
        {
            _dspUnavailableContexts[vfo, 1] = null;
            _dspRetryAfter[vfo, 1] = 0;
        }
        _dspStateVersions[vfo, 1]++;
        _agcModes[vfo] = mode;
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
        if (changed && TransmitVfo == vfo)
            RefreshAgcOsd();
    }

    private void RefreshAgcOsd()
    {
        if (EncoderOsdEnabled && GetActiveEncoderOverrideFunction() == "agc.mode")
            EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(
                EncoderAction.Normal, "agc.mode", 0, DLevel, _encoderOsdSequence, refreshOnly: true));
    }

    private void MarkDspUnavailable(int vfo, int kind, int context)
    {
        _dspUnavailableContexts[vfo, kind] = context;
        _dspRetryAfter[vfo, kind] = Stopwatch.GetTimestamp() + 30 * Stopwatch.Frequency;
        if (kind == 0) ApplyDnfState(vfo, null);
        else ApplyAgcState(vfo, null);
    }

    private async Task RefreshDspStatesAsync(int mask, CancellationToken cancellationToken = default)
    {
        var connection = _catOperationsCancellation;
        if (connection is null || !IsConnected) return;
        for (var vfo = 0; vfo < 2; vfo++)
        {
            if ((mask & (1 << vfo)) == 0) continue;
            for (var kind = 0; kind < 2; kind++)
            {
                var receiver = vfo;
                var stateKind = kind;
                var version = _dspStateVersions[receiver, stateKind];
                var context = _dspContextVersions[receiver];
                var selection = _dspSelectionVersion;
                if ((stateKind == 1 && TransmitVfo != receiver)
                    || (_dspUnavailableContexts[receiver, stateKind] == context
                        && Stopwatch.GetTimestamp() < _dspRetryAfter[receiver, stateKind]))
                    continue;
                try
                {
                    int? result = null;
                    Action read = () =>
                    {
                        if (stateKind == 1 && (TransmitVfo != receiver
                            || selection != Volatile.Read(ref _dspSelectionVersion)
                            || context != Volatile.Read(ref _dspContextVersions[receiver])))
                            throw new OperationCanceledException("Receiver context changed before AGC read.");
                        try
                        {
                            result = stateKind == 0
                                ? (_readDigitalNotchEnabled(receiver) ? 1 : 0)
                                : _readAgcMode(receiver);
                        }
                        catch (CatSettingUnavailableException exception) when (
                            exception.Command == $"{(stateKind == 0 ? "BC" : "GT")}{receiver};")
                        {
                            result = null;
                        }
                    };
                    await RunCatAsync(read, cancellationToken);
                    if (ReferenceEquals(connection, _catOperationsCancellation)
                        && version == _dspStateVersions[receiver, stateKind]
                        && context == _dspContextVersions[receiver])
                    {
                        if (result is not int value) MarkDspUnavailable(receiver, stateKind, context);
                        else if (stateKind == 0) ApplyDnfState(receiver, value == 1);
                        else ApplyAgcState(receiver, value);
                    }
                }
                catch (OperationCanceledException) { return; }
                catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
                    or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
                {
                    if (ReferenceEquals(connection, _catOperationsCancellation))
                    {
                        if (version == _dspStateVersions[receiver, stateKind]
                            && context == _dspContextVersions[receiver])
                        {
                            if (stateKind == 0) ApplyDnfState(receiver, null);
                            else ApplyAgcState(receiver, null);
                        }
                        var feature = stateKind == 0 ? "DNF" : "AGC";
                        SetStatusError($"Nie udało się odczytać {feature}: {exception.Message}");
                    }
                }
            }
        }
    }

    private RadioApiCommandStart StartToggleDnfFromApi()
    {
        if (_isDisposed || !IsConnected || _catOperationsCancellation is null)
            return new(false, "radio_disconnected", "The radio is not connected.");
        if (TransmitVfo is not (0 or 1) || _dnfStates[TransmitVfo.Value] is null)
            return new(false, "function_unavailable", "The active receiver DNF state has not been synchronized.");
        return new(true, Completion: ChangeDspStateAsync(TransmitVfo.Value, dnf: true, steps: 0));
    }

    private Task? AdjustAgcAsync(int steps)
    {
        if (steps == 0 || !IsConnected || TransmitVfo is not (0 or 1)
            || _agcModes[TransmitVfo.Value] is null)
            return null;
        return ChangeDspStateAsync(TransmitVfo.Value, dnf: false, steps);
    }

    private async Task<RadioApiCommandOutcome> ChangeDspStateAsync(int vfo, bool dnf, int steps)
    {
        var connection = _catOperationsCancellation;
        if (connection is null)
            return new(false, ErrorCode: "radio_disconnected", ErrorMessage: "The radio is not connected.");
        var kind = dnf ? 0 : 1;
        var version = ++_dspStateVersions[vfo, kind];
        var context = _dspContextVersions[vfo];
        var selection = _dspSelectionVersion;
        try
        {
            var actual = await RunCatAsync(() =>
            {
                var setSent = false;
                try
                {
                    var current = dnf ? (_readDigitalNotchEnabled(vfo) ? 1 : 0) : _readAgcMode(vfo);
                    if (!ReferenceEquals(connection, _catOperationsCancellation) || TransmitVfo != vfo
                        || context != Volatile.Read(ref _dspContextVersions[vfo])
                        || selection != Volatile.Read(ref _dspSelectionVersion))
                        throw new OperationCanceledException("Receiver context changed.");
                    var target = dnf ? 1 - current : (int)Math.Clamp((long)current + steps, 0, 4);
                    if (target != current)
                    {
                        if (dnf) _setDigitalNotchEnabled(vfo, target == 1);
                        else _setAgcMode(vfo, target);
                        setSent = true;
                        var confirmed = dnf ? (_readDigitalNotchEnabled(vfo) ? 1 : 0) : _readAgcMode(vfo);
                        return (Actual: (int?)confirmed, Target: (int?)target, SetSent: setSent);
                    }
                    return (Actual: (int?)current, Target: (int?)target, SetSent: setSent);
                }
                catch (CatSettingUnavailableException exception) when (
                    exception.Command == $"{(dnf ? "BC" : "GT")}{vfo};")
                {
                    return (Actual: (int?)null, Target: (int?)null, SetSent: setSent);
                }
            }, connection.Token, canExecute: () =>
                ReferenceEquals(connection, _catOperationsCancellation) && TransmitVfo == vfo
                && context == Volatile.Read(ref _dspContextVersions[vfo])
                && selection == Volatile.Read(ref _dspSelectionVersion));
            if (ReferenceEquals(connection, _catOperationsCancellation)
                && version == _dspStateVersions[vfo, kind] && context == _dspContextVersions[vfo])
            {
                if (actual.Actual is not int value) MarkDspUnavailable(vfo, kind, context);
                else if (dnf) ApplyDnfState(vfo, value == 1);
                else ApplyAgcState(vfo, value);
            }
            if (actual.Actual is null)
                return new(false, ErrorCode: "function_unavailable",
                    ErrorMessage: actual.SetSent
                        ? "The setting is unavailable for readback; the requested change could not be confirmed."
                        : "The setting is unavailable in the current radio context.");
            if (actual.Actual != actual.Target)
            {
                var message = $"{(dnf ? "DNF" : "AGC")} readback did not match the requested value.";
                SetStatusError(message);
                return new(false, ErrorCode: "radio_not_applied", ErrorMessage: message);
            }
            return new(true);
        }
        catch (OperationCanceledException)
        {
            return new(false, ErrorCode: IsConnected ? "radio_busy" : "radio_disconnected",
                ErrorMessage: "The receiver context changed before the command completed.");
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                if (version == _dspStateVersions[vfo, kind])
                {
                    if (dnf) ApplyDnfState(vfo, null);
                    else ApplyAgcState(vfo, null);
                }
                SetStatusError($"Nie udało się ustawić {(dnf ? "DNF" : "AGC")}: {exception.Message}");
            }
            return new(false, ErrorCode: "radio_communication_error",
                ErrorMessage: $"CAT communication failed: {exception.Message}");
        }
    }

    private RadioApiCommandStart StartToggleReceiverFilterFromApi(string function)
    {
        if (_isDisposed || !IsConnected || _catOperationsCancellation is null)
        {
            return new RadioApiCommandStart(false, "radio_disconnected",
                "The radio is not connected; the command was not queued.");
        }

        if (!TryGetActiveReceiverFilterState(out var vfo, out var modeCode, out var filters))
        {
            return new RadioApiCommandStart(false, "function_unavailable",
                "The active receiver filter state has not been synchronized.");
        }

        ReceiverFilterCatState target;
        bool enabled;
        bool writePosition;
        switch (function)
        {
            case "filter.notch":
                enabled = !filters.NotchEnabled;
                writePosition = enabled;
                var notchHz = GetUsableReceiverFilterPosition(filters.NotchHz);
                target = filters with
                {
                    NotchEnabled = enabled,
                    NotchHz = enabled ? notchHz : filters.NotchHz
                };
                break;
            case "filter.contour":
                enabled = !filters.ContourEnabled;
                writePosition = enabled;
                var contourHz = GetUsableReceiverFilterPosition(filters.ContourFrequencyHz);
                target = filters with
                {
                    ContourEnabled = enabled,
                    ContourFrequencyHz = enabled ? contourHz : filters.ContourFrequencyHz
                };
                break;
            default:
                return new RadioApiCommandStart(false, "invalid_value",
                    "Only NOTCH and CONTOUR have quick toggle commands.");
        }

        CancelPendingReceiverFilterAdjustment();
        var connection = _catOperationsCancellation;
        var adjustment = new ReceiverFilterAdjustment(vfo, modeCode, function, target, writePosition,
            function == "filter.notch" ? enabled : null,
            function == "filter.contour" ? enabled : null,
            _receiverFilterAdjustmentGeneration);
        _receiverFilterAutoInfoGuard = adjustment;
        _receiverFilterAutoInfoGuardUntil = Stopwatch.GetTimestamp() + Stopwatch.Frequency;
        SetReceiverFilterState(vfo, target);
        return new RadioApiCommandStart(true,
            Completion: SetReceiverFilterToggleAsync(adjustment, connection));
    }

    private async Task<RadioApiCommandOutcome> SetReceiverFilterToggleAsync(
        ReceiverFilterAdjustment adjustment, CancellationTokenSource connection)
    {
        try
        {
            await RunCatTaskAsync(async () =>
            {
                if (adjustment.Function == "filter.notch")
                {
                    if (adjustment.Target.NotchEnabled && adjustment.Target.NotchHz is int notchHz)
                    {
                        _setManualNotchFrequency(adjustment.Vfo, notchHz);
                        await WaitForFilterCommandSpacingAsync(connection.Token);
                    }
                    _setManualNotchEnabled(adjustment.Vfo, adjustment.Target.NotchEnabled);
                }
                else
                {
                    if (adjustment.Target.ContourEnabled && adjustment.Target.ContourFrequencyHz is int contourHz)
                    {
                        _setContourFrequency(adjustment.Vfo, contourHz);
                        await WaitForFilterCommandSpacingAsync(connection.Token);
                    }
                    _setContourEnabled(adjustment.Vfo, adjustment.Target.ContourEnabled);
                }

                return true;
            }, connection.Token, canExecute: () =>
                ReferenceEquals(connection, _catOperationsCancellation)
                && adjustment.Generation == _receiverFilterAdjustmentGeneration
                && TransmitVfo == adjustment.Vfo
                && (adjustment.Vfo == 0 ? _mainModeCode : _subModeCode) == adjustment.ModeCode);
            return new RadioApiCommandOutcome(true);
        }
        catch (OperationCanceledException)
        {
            return new RadioApiCommandOutcome(false,
                ErrorCode: IsConnected ? "radio_busy" : "radio_disconnected",
                ErrorMessage: IsConnected
                    ? "The filter toggle was superseded before its CAT command was sent."
                    : "The radio disconnected before the filter toggle was sent.");
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                if (ReferenceEquals(_receiverFilterAutoInfoGuard, adjustment))
                {
                    _receiverFilterAutoInfoGuard = null;
                    _receiverFilterAutoInfoGuardUntil = 0;
                }
                SetStatusError(Localize("Nie udało się przełączyć filtru: ", "Failed to toggle filter: ")
                    + exception.Message);
                if (TransmitVfo == adjustment.Vfo)
                    await RefreshReceiverFilterStateAfterFailureAsync(connection);
            }
            return new RadioApiCommandOutcome(false, ErrorCode: "radio_communication_error",
                ErrorMessage: $"CAT communication failed: {exception.Message}");
        }
    }

    private static int GetUsableReceiverFilterPosition(int? position) =>
        position is int value && value is >= 10 and <= 3200 && value % 10 == 0 ? value : 10;

    private RadioApiCommandStart StartSwapMainSubFromApi()
    {
        if (_isDisposed || !IsConnected)
        {
            return new RadioApiCommandStart(false, "radio_disconnected",
                "The radio is not connected; the command was not queued.");
        }

        if (!_radioCommandService.ArbitrationActive)
            return new RadioApiCommandStart(true, Completion: SwapMainSubFromApiAsync());
        if (!TryPrepareApiRouting("swap-main-sub", out var routing, out var rejection, swap: true)) return rejection;
        var state = routing!.Snapshot;
        if (state.ConfirmedMainFrequencyHz is null || state.ConfirmedSubFrequencyHz is null
            || state.ConfirmedMainModeCode is null || state.ConfirmedSubModeCode is null)
        {
            _radioCommandService.CompleteFrequency(routing.Ticket, false);
            return new RadioApiCommandStart(false, "radio_state_unknown", "Both VFO frequencies and modes must be confirmed.");
        }
        if (state.ConfirmedMainFrequencyHz == state.ConfirmedSubFrequencyHz
            && state.ConfirmedMainModeCode == state.ConfirmedSubModeCode)
        {
            _radioCommandService.CompleteFrequency(routing.Ticket, false);
            return new RadioApiCommandStart(false, "swap_not_verifiable", "Identical VFO states cannot confirm a swap.");
        }
        return new RadioApiCommandStart(true, Completion: SwapMainSubArbitratedAsync(routing));
    }

    private RadioApiCommandStart StartToggleTransmitSideFromApi()
    {
        if (_isDisposed || !IsConnected)
            return new RadioApiCommandStart(false, "radio_disconnected", "The radio is not connected; the command was not queued.");
        if (IsTransmitting)
            return new RadioApiCommandStart(false, "radio_transmitting", "Transmit side cannot be changed while transmitting.");

        if (!TryPrepareApiRouting("toggle-transmit-vfo", out var routing, out var rejection)) return rejection;
        return new RadioApiCommandStart(true, Completion: ToggleTransmitSideFromApiAsync(routing));
    }

    private sealed record ApiRoutingRequest(RadioCommandArbiter.FrequencyReservation Ticket,
        CancellationTokenSource Connection, RadioTuningSnapshot Snapshot);

    private bool TryPrepareApiRouting(string operation, out ApiRoutingRequest? request,
        out RadioApiCommandStart rejection, bool swap = false)
    {
        request = null;
        rejection = default!;
        if (!_radioCommandService.ArbitrationActive) return true;
        var connection = _catOperationsCancellation;
        var snapshot = connection is null ? null : _radioTuningState.SnapshotForConnection(connection);
        if (connection is null || connection.IsCancellationRequested || snapshot is null
            || snapshot.Value.ConfirmedIsTransmitting != false)
        {
            var transmitting = snapshot?.ConfirmedIsTransmitting == true;
            _cat.Diagnostics.Record("arbitration.rejected", source: "LocalApi", frame: "routing",
                reason: transmitting ? "transmit is active" : "transmit state or connection is unknown");
            rejection = new RadioApiCommandStart(false, transmitting ? "radio_transmitting" : "radio_transmit_unknown",
                transmitting ? "Routing cannot be changed while transmitting."
                    : "A confirmed receive state for the current connection is required.");
            return false;
        }
        var accepted = swap
            ? _radioCommandService.TryReserveSwap("LocalApi", out var ticket, out var reason)
            : _radioCommandService.TryReserveRouting("LocalApi", operation, out ticket, out reason);
        if (!accepted)
        {
            rejection = new RadioApiCommandStart(false, "radio_busy", $"Routing request rejected: {reason}.");
            return false;
        }
        if (ticket is null)
        {
            const string changeReason = "arbitration changed while preparing routing";
            _cat.Diagnostics.Record("arbitration.rejected", source: "LocalApi", frame: "routing", reason: changeReason);
            rejection = new RadioApiCommandStart(false, "radio_busy", $"Routing request rejected: {changeReason}.");
            return false;
        }
        request = new(ticket, connection, snapshot.Value);
        return true;
    }

    private bool IsApiRoutingSafe(ApiRoutingRequest? request)
    {
        if (request is null) return true;
        if (_isDisposed || !IsConnected || request.Connection.IsCancellationRequested
            || !ReferenceEquals(request.Connection, _catOperationsCancellation))
        {
            _cat.Diagnostics.Record("arbitration.rejected", source: "LocalApi", frame: "routing",
                reason: "connection changed or disconnected");
            return false;
        }
        var snapshot = _radioTuningState.SnapshotForConnection(request.Connection);
        if (snapshot is { ConfirmedIsTransmitting: false }
            && snapshot.Value.TransmitRevision == request.Snapshot.TransmitRevision) return true;
        _cat.Diagnostics.Record("arbitration.rejected", source: "LocalApi", frame: "routing",
            reason: "transmit state is unknown, active or changed");
        return false;
    }

    private bool CanStartApiRouting(ApiRoutingRequest? request) =>
        IsApiRoutingSafe(request) && (request is null || _radioCommandService.IsFrequencyCurrent(request.Ticket));

    private T RunApiRouting<T>(ApiRoutingRequest? request, Func<T> action)
    {
        if (request is null) return action();
        T result = default!;
        if (!_cat.RunSynchronized(() =>
        {
            if (!CanStartApiRouting(request) || !_radioCommandService.TryStartFrequency(request.Ticket)) return false;
            result = action();
            return true;
        })) throw new OperationCanceledException("Routing request became inapplicable before CAT execution.");
        return result;
    }

    private async Task<RadioApiCommandOutcome> ToggleTransmitSideFromApiAsync(ApiRoutingRequest? routing)
    {
        var connection = _catOperationsCancellation;
        var succeeded = false;
        try
        {
            var result = await RunCatAsync(() => RunApiRouting(routing, _toggleApiTransmitVfo),
                canExecute: () => ReferenceEquals(connection, _catOperationsCancellation) && !IsTransmitting
                    && CanStartApiRouting(routing));
            if (!ReferenceEquals(connection, _catOperationsCancellation) || !IsConnected)
                return new RadioApiCommandOutcome(false, ErrorCode: "radio_disconnected",
                    ErrorMessage: "The radio disconnected before the transmit side was confirmed.");
            if (!IsApiRoutingSafe(routing))
                return new RadioApiCommandOutcome(false, ErrorCode: "radio_busy",
                    ErrorMessage: "Transmit state changed before the transmit side was confirmed.");
            if (result.IsTransmitting)
            {
                return new RadioApiCommandOutcome(false, ErrorCode: "radio_transmitting",
                    ErrorMessage: "Transmit side cannot be changed while transmitting.");
            }
            if (result.Confirmed != result.Target)
            {
                SetStatusError("Radio nie potwierdziło zmiany strony nadawczej.");
                return new RadioApiCommandOutcome(false, ErrorCode: "transmit_side_not_applied",
                    ErrorMessage: "The radio did not confirm the requested transmit side.");
            }
            succeeded = true;
            return new RadioApiCommandOutcome(true, TransmitSide: result.Confirmed == 0 ? "MAIN" : "SUB");
        }
        catch (OperationCanceledException)
        {
            return new RadioApiCommandOutcome(false, ErrorCode: IsConnected ? "radio_busy" : "radio_disconnected",
                ErrorMessage: "The transmit side change was interrupted.");
        }
        catch (TimeoutException exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                if (connection is not null) _radioTuningState.ConfirmTransmitVfo(connection, null);
                TransmitVfo = null;
            }
            SetStatusError($"Nie udało się potwierdzić strony nadawczej: {exception.Message}");
            return new RadioApiCommandOutcome(false, ErrorCode: "confirmation_timeout",
                ErrorMessage: "The radio did not confirm the transmit side before the timeout.");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            if (ReferenceEquals(connection, _catOperationsCancellation))
            {
                if (connection is not null) _radioTuningState.ConfirmTransmitVfo(connection, null);
                TransmitVfo = null;
            }
            SetStatusError($"Nie udało się przełączyć strony nadawczej: {exception.Message}");
            return new RadioApiCommandOutcome(false, ErrorCode: "radio_communication_error",
                ErrorMessage: $"CAT communication failed: {exception.Message}");
        }
        finally { if (routing is not null) _radioCommandService.CompleteFrequency(routing.Ticket, succeeded); }
    }

    private async Task<RadioApiCommandOutcome> SetSplitFromApiAsync(bool? requestedSplit, ApiRoutingRequest? routing)
    {
        var succeeded = false;
        try
        {
            var result = await RunCatAsync(() => RunApiRouting(routing, () =>
            {
                var target = requestedSplit ?? !_readApiSplit();
                if (!IsApiRoutingSafe(routing))
                    throw new OperationCanceledException("Transmit state or connection changed before the SPLIT write.");
                return (Target: target, Confirmed: _setApiSplit(target));
            }), canExecute: routing is null ? null : () => CanStartApiRouting(routing));
            if (!IsApiRoutingSafe(routing))
                return new RadioApiCommandOutcome(false, ErrorCode: "radio_busy",
                    ErrorMessage: "Transmit state or connection changed before SPLIT confirmation.");
            ApplySplitFromRadio(result.Confirmed);
            if (result.Confirmed != result.Target)
            {
                SetStatusError($"Radio nie potwierdziło żądanego stanu SPLIT ({result.Target}). Odczytano: {result.Confirmed}.");
                return new RadioApiCommandOutcome(false, ErrorCode: "split_not_applied",
                    ErrorMessage: $"The radio confirmed SPLIT={result.Confirmed} instead of the requested state.",
                    Split: result.Confirmed);
            }

            succeeded = true;
            return new RadioApiCommandOutcome(true, Split: result.Confirmed);
        }
        catch (OperationCanceledException)
        {
            return new RadioApiCommandOutcome(false,
                ErrorCode: IsConnected ? "radio_busy" : "radio_disconnected",
                ErrorMessage: IsConnected
                    ? "The operation was interrupted before the radio confirmed SPLIT."
                    : "The radio disconnected before confirming SPLIT.");
        }
        catch (TimeoutException exception)
        {
            SetStatusError($"Nie udało się potwierdzić stanu SPLIT: {exception.Message}");
            return new RadioApiCommandOutcome(false, ErrorCode: "confirmation_timeout",
                ErrorMessage: "The radio did not confirm the requested SPLIT state before the timeout.");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            SetStatusError($"Nie udało się ustawić SPLIT: {exception.Message}");
            return new RadioApiCommandOutcome(false, ErrorCode: "radio_communication_error",
                ErrorMessage: $"CAT communication failed: {exception.Message}");
        }
        finally { if (routing is not null) _radioCommandService.CompleteFrequency(routing.Ticket, succeeded); }
    }

    private async Task<RadioApiCommandOutcome> ReadSplitFromApiAsync()
    {
        if (_isDisposed || !IsConnected)
        {
            return new RadioApiCommandOutcome(false, ErrorCode: "radio_disconnected",
                ErrorMessage: "The radio is not connected.");
        }

        try
        {
            var split = await RunCatAsync(_cat.ReadSplitState);
            ApplySplitFromRadio(split);
            return new RadioApiCommandOutcome(true, Split: split);
        }
        catch (OperationCanceledException)
        {
            return new RadioApiCommandOutcome(false,
                ErrorCode: IsConnected ? "radio_busy" : "radio_disconnected",
                ErrorMessage: IsConnected
                    ? "The SPLIT read was interrupted."
                    : "The radio disconnected before reporting SPLIT.");
        }
        catch (TimeoutException exception)
        {
            SetStatusError($"Nie udało się odczytać stanu SPLIT: {exception.Message}");
            return new RadioApiCommandOutcome(false, ErrorCode: "confirmation_timeout",
                ErrorMessage: "The radio did not report SPLIT before the timeout.");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            SetStatusError($"Nie udało się odczytać stanu SPLIT: {exception.Message}");
            return new RadioApiCommandOutcome(false, ErrorCode: "radio_communication_error",
                ErrorMessage: $"CAT communication failed: {exception.Message}");
        }
    }

    private bool IsApiSwapSafe(ApiRoutingRequest request)
    {
        if (!IsApiRoutingSafe(request)) return false;
        var current = _radioTuningState.SnapshotForConnection(request.Connection);
        var expected = request.Snapshot;
        return current is { } state && state.RoutingRevision == expected.RoutingRevision
            && state.ConfirmedMainFrequencyHz == expected.ConfirmedMainFrequencyHz
            && state.ConfirmedSubFrequencyHz == expected.ConfirmedSubFrequencyHz
            && state.ConfirmedMainModeCode == expected.ConfirmedMainModeCode
            && state.ConfirmedSubModeCode == expected.ConfirmedSubModeCode;
    }

    private async Task<RadioApiCommandOutcome> SwapMainSubArbitratedAsync(ApiRoutingRequest request)
    {
        var connection = request.Connection;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var frames = new List<string>();
        var captured = false;
        var sent = false;
        var confirmed = false;
        var receivedBoth = false;
        var outcome = new RadioApiCommandOutcome(false, ErrorCode: "radio_busy",
            ErrorMessage: "The MAIN/SUB swap was interrupted.");
        try
        {
            bool CanStart() => IsApiSwapSafe(request) && _radioCommandService.IsFrequencyCurrent(request.Ticket);
            await RunCatTaskAsync(async () =>
            {
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _apiVfoSwapFrames = frames;
                    _apiVfoSwapCompletion = completion;
                    _apiVfoSwapInformationMask = 0;
                    _pendingVfoSwap = null;
                    Volatile.Write(ref _apiVfoSwapRequireSent, 1);
                    Volatile.Write(ref _apiVfoSwapSent, 0);
                    Interlocked.Increment(ref _apiVfoSwapInProgressCount);
                    captured = true;
                });
                if (!_cat.RunSynchronized(() =>
                {
                    if (!CanStart() || !_radioCommandService.TryStartFrequency(request.Ticket)) return false;
                    Volatile.Write(ref _apiVfoSwapSent, 1);
                    sent = true;
                    _swapMainSub();
                    return true;
                })) throw new OperationCanceledException("Swap became inapplicable before CAT execution.");
                return true;
            }, canExecute: CanStart, source: "LocalApi.SwapMainSub");

            await completion.Task.WaitAsync(TimeSpan.FromSeconds(2), connection.Token);
            receivedBoth = true;
        }
        catch (OperationCanceledException)
        {
            outcome = new RadioApiCommandOutcome(false, ErrorCode: IsConnected ? "radio_busy" : "radio_disconnected",
                ErrorMessage: "The MAIN/SUB swap was interrupted.");
        }
        catch (TimeoutException)
        {
            outcome = new RadioApiCommandOutcome(false, ErrorCode: "confirmation_timeout",
                ErrorMessage: "The radio did not return updated VFO parameters before the timeout.");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            outcome = new RadioApiCommandOutcome(false, ErrorCode: "radio_communication_error",
                ErrorMessage: $"CAT communication failed: {exception.Message}");
        }
        finally
        {
            try
            {
                if (captured)
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        try
                        {
                            if (sent && ReferenceEquals(connection, _catOperationsCancellation) && IsConnected)
                            {
                                if (receivedBoth)
                                {
                                    (int Frequency, char Mode)? main = null, sub = null;
                                    foreach (var frame in frames)
                                        if (TryParseVfoInformation(frame, out var vfo, out var frequency, out var mode, out _))
                                        {
                                            if (vfo == 0) main = (frequency, mode);
                                            else if (vfo == 1) sub = (frequency, mode);
                                        }
                                    confirmed = IsApiRoutingSafe(request)
                                        && main is { } m && sub is { } s
                                        && m.Frequency == request.Snapshot.ConfirmedSubFrequencyHz
                                        && m.Mode == request.Snapshot.ConfirmedSubModeCode
                                        && s.Frequency == request.Snapshot.ConfirmedMainFrequencyHz
                                        && s.Mode == request.Snapshot.ConfirmedMainModeCode;
                                    outcome = confirmed
                                        ? new RadioApiCommandOutcome(true, MainSubSwapped: true)
                                        : new RadioApiCommandOutcome(false, ErrorCode: "swap_not_applied",
                                            ErrorMessage: "The radio did not confirm the requested VFO swap.");
                                }
                                if (confirmed) ApplyVfoSwap(refreshFrequencies: false);
                                foreach (var frame in frames) ApplyAutoInformation(frame);
                                if (confirmed)
                                {
                                    RefreshPinnedFrequencySelections();
                                    PublishRadioApiStateChanged();
                                }
                            }
                        }
                        finally
                        {
                            _apiVfoSwapFrames = null;
                            _apiVfoSwapCompletion = null;
                            Volatile.Write(ref _apiVfoSwapRequireSent, 0);
                            Volatile.Write(ref _apiVfoSwapSent, 0);
                            Interlocked.Decrement(ref _apiVfoSwapInProgressCount);
                        }
                    });
            }
            finally { _radioCommandService.CompleteFrequency(request.Ticket, confirmed); }
        }
        return outcome;
    }

    private async Task<RadioApiCommandOutcome> SwapMainSubFromApiAsync()
    {
        var connection = _catOperationsCancellation;
        try
        {
            await RunCatTaskAsync(async () =>
            {
                var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var frames = new List<string>();
                var confirmed = false;
                await Dispatcher.UIThread.InvokeAsync(() =>
                {
                    _apiVfoSwapFrames = frames;
                    _apiVfoSwapCompletion = completion;
                    _apiVfoSwapInformationMask = 0;
                    _pendingVfoSwap = null;
                    Interlocked.Increment(ref _apiVfoSwapInProgressCount);
                });
                try
                {
                    _swapMainSub();
                    await completion.Task.WaitAsync(TimeSpan.FromSeconds(2), connection!.Token);
                    confirmed = true;
                    return true;
                }
                finally
                {
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        try
                        {
                            if (confirmed)
                            {
                                connection!.Token.ThrowIfCancellationRequested();
                                ApplyVfoSwap(refreshFrequencies: false);
                                foreach (var frame in frames)
                                    ApplyAutoInformation(frame);
                                RefreshPinnedFrequencySelections();
                                PublishRadioApiStateChanged();
                            }
                        }
                        finally
                        {
                            _apiVfoSwapFrames = null;
                            _apiVfoSwapCompletion = null;
                            Interlocked.Decrement(ref _apiVfoSwapInProgressCount);
                            if (!confirmed && ReferenceEquals(connection, _catOperationsCancellation) && IsConnected)
                                foreach (var frame in frames)
                                    ApplyAutoInformation(frame);
                        }
                    });
                }
            }, canExecute: () => ReferenceEquals(connection, _catOperationsCancellation) && IsConnected);
            return new RadioApiCommandOutcome(true, MainSubSwapped: true);
        }
        catch (OperationCanceledException)
        {
            return new RadioApiCommandOutcome(false,
                ErrorCode: IsConnected ? "radio_busy" : "radio_disconnected",
                ErrorMessage: IsConnected
                    ? "The MAIN/SUB swap was interrupted before radio state could be refreshed."
                    : "The radio disconnected before MAIN/SUB state could be refreshed.");
        }
        catch (TimeoutException exception)
        {
            SetStatusError($"Nie udało się odświeżyć stanu VFO po zamianie MAIN/SUB: {exception.Message}");
            return new RadioApiCommandOutcome(false, ErrorCode: "confirmation_timeout",
                ErrorMessage: "The radio did not return updated VFO parameters before the timeout.");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            SetStatusError($"Nie udało się zamienić MAIN/SUB: {exception.Message}");
            return new RadioApiCommandOutcome(false, ErrorCode: "radio_communication_error",
                ErrorMessage: $"CAT communication failed: {exception.Message}");
        }
    }

    public bool IsSplitActive => IsConnected && _isSplit;

    private void ApplySplitFromRadio(bool split)
    {
        if (_isSplit == split)
        {
            RefreshOutOfHamBandAlert();
            return;
        }

        _isSplit = split;
        OnPropertyChanged(nameof(IsSplitActive));
        RefreshOutOfHamBandAlert();
        UpdateCallsignSerial();
        PublishRadioApiStateChanged();
    }

    private void CancelRfPowerChange()
    {
        var cancellation = _rfPowerChangeCancellation;
        _rfPowerChangeCancellation = null;
        _encoderPowerPendingTarget = null;
        cancellation?.Cancel();
        _rfPowerReadCompletion?.TrySetCanceled();
        _rfPowerReadCompletion = null;
    }

    private async Task ReadRfPowerForContextAsync(CancellationTokenSource cancellation)
    {
        try
        {
            var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            _rfPowerReadCompletion = completion;
            await RunCatAsync(_cat.RequestRfPower, cancellation.Token);
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellation.Token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            _rfPowerReadError = $"Nie udało się odczytać mocy RF: {exception.Message}";
            SetStatusError(_rfPowerReadError);
        }
        finally
        {
            if (ReferenceEquals(_rfPowerChangeCancellation, cancellation))
            {
                _rfPowerChangeCancellation = null;
                _rfPowerReadCompletion = null;
                _encoderPowerPendingTarget = null;
                RefreshRfPowerControls();
            }

            cancellation.Dispose();
        }
    }

    private async Task<RadioApiCommandOutcome> SetRfPowerAsync(int watts, CancellationTokenSource cancellation,
        Func<bool>? canExecute = null)
    {
        try
        {
            if (!IsConnected)
            {
                return new RadioApiCommandOutcome(false, ErrorCode: "radio_disconnected",
                    ErrorMessage: "The radio disconnected before the command could be executed.");
            }

            if (!CanSetRfPower || watts > MaximumRfPower)
            {
                return new RadioApiCommandOutcome(false, ErrorCode: "power_limit_exceeded",
                    ErrorMessage: "The requested power exceeds the currently available radio limit.");
            }

            await RunCatAsync(() =>
            {
                _cat.SetRfPower(watts);
                return true;
            }, cancellation.Token, canExecute);
            var completion = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            _rfPowerReadCompletion = completion;
            await RunCatAsync(_cat.RequestRfPower, cancellation.Token);
            var actual = await completion.Task.WaitAsync(TimeSpan.FromSeconds(2), cancellation.Token);
            if (actual != watts)
            {
                SetStatusError($"Radio ustawiło {actual} W zamiast żądanych {watts} W.");
                return new RadioApiCommandOutcome(false, actual, "power_not_applied",
                    $"The radio confirmed {actual} W instead of the requested {watts} W.");
            }

            return new RadioApiCommandOutcome(true, actual);
        }
        catch (OperationCanceledException)
        {
            return new RadioApiCommandOutcome(false,
                ErrorCode: IsConnected ? "radio_busy" : "radio_disconnected",
                ErrorMessage: IsConnected
                    ? "The operation was interrupted before the radio confirmed the setting."
                    : "The radio disconnected before confirming the setting.");
        }
        catch (TimeoutException exception)
        {
            SetStatusError($"Nie udało się potwierdzić mocy RF: {exception.Message}");
            return new RadioApiCommandOutcome(false, ErrorCode: "confirmation_timeout",
                ErrorMessage: "The radio did not confirm the requested power before the timeout.");
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException
            or UnauthorizedAccessException or InvalidDataException or System.ComponentModel.Win32Exception)
        {
            SetStatusError($"Nie udało się potwierdzić mocy RF: {exception.Message}");
            return new RadioApiCommandOutcome(false, ErrorCode: "radio_communication_error",
                ErrorMessage: $"CAT communication failed: {exception.Message}");
        }
        finally
        {
            if (ReferenceEquals(_rfPowerChangeCancellation, cancellation))
            {
                _rfPowerChangeCancellation = null;
                _rfPowerReadCompletion = null;
                _encoderPowerPendingTarget = null;
                RefreshRfPowerControls();
            }

            cancellation.Dispose();
        }
    }

    private bool CanSelectRfPowerPreset(string? value) =>
        CanSetRfPower && int.TryParse(value, out var watts) && watts >= 5 && watts <= MaximumRfPower;

    [RelayCommand(CanExecute = nameof(CanSelectRfPowerPreset))]
    private void SelectRfPowerPreset(string? value) => _ = StartRfPowerPreset(value, fromEncoder: false);

    private Task? StartRfPowerPreset(string? value, bool fromEncoder)
    {
        if (CanSelectRfPowerPreset(value) && int.TryParse(value, out var watts) && _rfPowerWatts != watts)
        {
            CancelRfPowerChange();
            if (fromEncoder)
                _encoderPowerPendingTarget = watts;
            var cancellation = new CancellationTokenSource();
            _rfPowerChangeCancellation = cancellation;
            return SetRfPowerAsync(watts, cancellation);
        }
        return null;
    }

    private RadioApiState GetRadioApiState()
    {
        var filters = GetRadioApiFilterState();
        return new RadioApiState(
            IsConnected,
            IsConnected ? _rfPowerWatts : null,
            IsConnected ? GetRadioApiMaximumRfPower() : null,
            GetEncoderApiState(),
            _isSplit,
            new RadioVfoApiState(_mainFrequencyHz, _mainModeCode, IsConnected ? _mainIsMemoryMode : null),
            new RadioVfoApiState(_subFrequencyHz, _subModeCode, IsConnected ? _subIsMemoryMode : null),
            MainVolumeLevel: IsConnected && !_isDisconnecting ? MainVolumeLevel : null,
            SubVolumeLevel: IsConnected && !_isDisconnecting ? SubVolumeLevel : null,
            MainRfGainLevel: IsConnected ? MainRfGainLevel : null,
            SubRfGainLevel: IsConnected ? SubRfGainLevel : null,
            MainSquelchLevel: IsConnected ? MainSquelchLevel : null,
            SubSquelchLevel: IsConnected ? SubSquelchLevel : null,
            NoiseBlankerLevel: IsConnected ? NoiseBlankerLevel : null,
            NoiseBlankerEnabled: IsConnected && NoiseBlankerLevel is int nb ? nb > 0 : null,
            DigitalNoiseReductionLevel: IsConnected ? DigitalNoiseReductionLevel : null,
            DigitalNoiseReductionEnabled: IsConnected && DigitalNoiseReductionLevel is int dnr ? dnr > 0 : null,
            DLevel: IsConnected ? DLevel : null,
            PinnedCallSign: GetRadioApiPinnedCallSign(),
            PinnedFrequencySelected: GetRadioApiSelectedPinnedFrequency() is not null,
            PinnedFrequencyCount: IsConnected && TransmitVfo is 0 or 1 ? GetPinnedFrequencies(TransmitVfo.Value).Count : null,
            PinnedFrequencyRevision: IsConnected && TransmitVfo is 0 or 1 ? _pinnedFrequencyRevisions[TransmitVfo.Value] : null,
            PinnedFrequencyValue: GetRadioApiPinnedFrequencyValue(),
            ProcessorLevel: IsConnected ? ProcessorLevel : null,
            ProcessorEnabled: IsConnected ? ProcessorEnabled : null,
            FilterWidthHz: filters.WidthHz,
            FilterShiftHz: filters.ShiftHz,
            NotchPositionHz: filters.NotchPositionHz,
            NotchEnabled: filters.NotchEnabled,
            ContourPositionHz: filters.ContourPositionHz,
            ContourEnabled: filters.ContourEnabled,
            ContourLevelDb: filters.ContourLevelDb,
            TransmitSide: IsConnected ? TransmitVfo switch { 0 => "MAIN", 1 => "SUB", _ => null } : null,
            MicrophoneGainLevel: IsConnected ? MicrophoneGainLevel : null,
            DnfEnabled: IsConnected && TransmitVfo is 0 or 1 ? _dnfStates[TransmitVfo.Value] : null,
            AgcMode: GetActiveAgcMode(),
            AmcLevel: IsConnected ? AmcLevel : null,
            MicrophoneEqualizerEnabled: IsConnected ? MicrophoneEqualizerEnabled : null,
            ClarMode: GetActiveClarMode(),
            ClarOffsetHz: GetActiveClarOffset(),
            ActivePresetId: IsConnected ? ActivePresetId : null,
            PresetApplying: IsPresetApplying);
    }

    private (int? WidthHz, int? ShiftHz, int? NotchPositionHz, bool? NotchEnabled,
        int? ContourPositionHz, bool? ContourEnabled, decimal? ContourLevelDb) GetRadioApiFilterState()
    {
        if (!TryGetActiveReceiverFilterState(out _, out var modeCode, out var filters))
            return (null, null, null, null, null, null, null);

        return (GetWidthHz(filters.WidthCode, modeCode), filters.ShiftHz,
            filters.NotchEnabled ? filters.NotchHz : 0, filters.NotchEnabled,
            filters.ContourEnabled ? filters.ContourFrequencyHz : 0, filters.ContourEnabled, filters.ContourLevelDb);
    }

    private void PublishRadioApiStateChanged() =>
        _radioApiController?.NotifyStateChanged(GetRadioApiState());

    private RadioApiCommandStart StartSetRfPowerFromApi(int watts, Func<bool>? canExecute = null)
    {
        if (_isDisposed || !IsConnected)
        {
            return new RadioApiCommandStart(false, "radio_disconnected",
                "The radio is not connected; the command was not queued.");
        }

        if (!CanSetRfPower || watts > MaximumRfPower)
        {
            return new RadioApiCommandStart(false, "power_limit_exceeded",
                "The requested power exceeds the currently available radio limit.");
        }

        if (_rfPowerChangeCancellation is not null)
        {
            return new RadioApiCommandStart(false, "radio_busy",
                "A power read or change is already in progress.");
        }

        if (_rfPowerWatts == watts)
        {
            return new RadioApiCommandStart(true, Completion: Task.FromResult(new RadioApiCommandOutcome(true, watts)));
        }

        var cancellation = new CancellationTokenSource();
        _rfPowerChangeCancellation = cancellation;
        return new RadioApiCommandStart(true, Completion: SetRfPowerAsync(watts, cancellation, canExecute));
    }

    private bool IsEncoderOverrideFunctionAvailable(string function) => function switch
    {
        "tx.power" => IsConnected && CanSetRfPower,
        "main.volume" or "sub.volume" => IsConnected,
        "main.rfGain" => IsConnected && MainRfGainLevel is not null,
        "sub.rfGain" => IsConnected && SubRfGainLevel is not null,
        "main.squelch" => IsConnected && MainSquelchLevel is not null,
        "sub.squelch" => IsConnected && SubSquelchLevel is not null,
        "nb.level" => IsConnected && NoiseBlankerLevel is not null,
        "dnr.level" => IsConnected && DigitalNoiseReductionLevel is not null,
        "dLevel" => IsConnected && DLevel is not null,
        "proc.level" => CanAdjustProcessorLevel,
        "mic.gain" => CanAdjustMicrophoneGain,
        "amc.level" => IsConnected && AmcLevel is >= 1 and <= 100,
        "agc.mode" => GetActiveAgcMode() is not null,
        "clar.mode" => GetActiveClarMode() is not null,
        "clar.offset" => GetActiveClarOffset() is not null,
        "filter.width" => TryGetActiveReceiverFilterState(out _, out var widthMode, out var widthFilters)
            && GetSupportedReceiverFilterWidthCodes(widthMode).Length > 1
            && Array.IndexOf(GetSupportedReceiverFilterWidthCodes(widthMode), widthFilters.WidthCode) >= 0,
        "filter.shift" => TryGetActiveReceiverFilterState(out _, out _, out var shiftFilters)
            && shiftFilters.ShiftHz is >= -1200 and <= 1200,
        "filter.notch" or "filter.contour" => TryGetActiveReceiverFilterState(out _, out _, out _),
        "pinnedFrequency.select" => IsConnected && TransmitVfo is 0 or 1,
        _ => false
    };

    private RadioApiCommandOutcome SetEncoderOverrideFromApi(string function)
    {
        if (RadioEncoderFunctions.All.All(candidate => candidate.Id != function))
        {
            return new RadioApiCommandOutcome(false, ErrorCode: "invalid_value",
                ErrorMessage: "The encoder function identifier is not known.");
        }
        string? previousFunction;
        while (true)
        {
            long generation;
            lock (_encoderOverrideGate)
            {
                previousFunction = _encoderOverrideFunction;
                generation = _encoderOverrideGeneration;
            }

            if (string.Equals(previousFunction, function, StringComparison.Ordinal))
            {
                if (DeactivateEncoderOverride(function, generation))
                    return new RadioApiCommandOutcome(true, EncoderOverrideActive: false);
                continue;
            }
            if (!IsEncoderOverrideFunctionAvailable(function))
            {
                return new RadioApiCommandOutcome(false, ErrorCode: "function_unavailable",
                    ErrorMessage: "The requested encoder function is not currently available.");
            }

            lock (_encoderOverrideGate)
            {
                if (_encoderOverrideGeneration != generation
                    || !string.Equals(_encoderOverrideFunction, previousFunction, StringComparison.Ordinal))
                    continue;
                _encoderOverrideFunction = function;
                _encoderOverrideDeadlineTimestamp = Stopwatch.GetTimestamp()
                    + Stopwatch.Frequency * _encoderTuningSettings.EncoderOverrideTimeoutSeconds;
                _encoderOverrideGeneration++;
                break;
            }
        }
        if (!string.Equals(previousFunction, function, StringComparison.Ordinal))
            ResetEncoderMotionAccumulator();
        if (previousFunction == "mic.gain" && function != "mic.gain")
        {
            CancelPendingMicrophoneGainRefresh();
            CancelPendingMicrophoneGainAdjustment();
        }
        if (IsFilterOverrideFunction(previousFunction) && !IsFilterOverrideFunction(function))
            PublishFilterOverrideEnded(previousFunction);
        if (IsFilterOverrideFunction(function))
            PublishFilterOverrideOsd(function);
        if (function == "mic.gain")
        {
            PublishMicrophoneGainOsd();
            StartMicrophoneGainRefresh();
        }
        if (!IsFilterOverrideFunction(function) && function != "mic.gain" && EncoderOsdEnabled)
        {
            var sequence = ++_encoderOsdSequence;
            EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(
                EncoderAction.Normal, function, 0, DLevel, sequence));
        }
        _encoderOverrideTimer.Start();
        RefreshEncoderDial(IsGlobalKeyPressed);
        PublishEncoderFunctionChanged();
        OnPropertyChanged(nameof(EncoderDialText));
        PublishRadioApiStateChanged();
        return new RadioApiCommandOutcome(true, EncoderOverrideActive: true);
    }

    private RadioApiCommandOutcome ClearEncoderOverrideFromApi()
    {
        DeactivateEncoderOverride(publishWhenInactive: true);
        return new RadioApiCommandOutcome(true, EncoderOverrideActive: false);
    }

    private bool DeactivateEncoderOverride(
        string? expectedFunction = null,
        long? expectedGeneration = null,
        bool onlyIfExpired = false,
        bool publishWhenInactive = false)
    {
        string? previousFunction;
        lock (_encoderOverrideGate)
        {
            if (expectedFunction is not null
                && !string.Equals(_encoderOverrideFunction, expectedFunction, StringComparison.Ordinal))
                return false;
            if (expectedGeneration is not null && _encoderOverrideGeneration != expectedGeneration.Value)
                return false;
            if (onlyIfExpired && (_encoderOverrideFunction is null
                || Stopwatch.GetTimestamp() < _encoderOverrideDeadlineTimestamp))
                return false;

            previousFunction = _encoderOverrideFunction;
            if (previousFunction is null && !publishWhenInactive)
                return false;
            _encoderOverrideFunction = null;
            _encoderOverrideDeadlineTimestamp = 0;
            _encoderOverrideGeneration++;
        }
        CompleteEncoderOverrideDeactivation(previousFunction);
        return previousFunction is not null;
    }

    private void CompleteEncoderOverrideDeactivation(string? previousFunction)
    {
        if (previousFunction is not null) ResetEncoderMotionAccumulator();
        if (previousFunction == "mic.gain")
        {
            CancelPendingMicrophoneGainRefresh();
            CancelPendingMicrophoneGainAdjustment();
        }
        PublishFilterOverrideEnded(previousFunction);
        _encoderOverrideTimer.Stop();
        RefreshEncoderDial(IsGlobalKeyPressed);
        PublishEncoderFunctionChanged();
        OnPropertyChanged(nameof(EncoderDialText));
        PublishRadioApiStateChanged();
    }

    internal long GetOsdOverrideDeadline(string function)
    {
        lock (_encoderOverrideGate)
            return _encoderOverrideFunction == function ? _encoderOverrideDeadlineTimestamp : 0;
    }

    private void ResetEncoderOverrideTimer()
    {
        lock (_encoderOverrideGate)
        {
            if (_encoderOverrideFunction is null) return;
            _encoderOverrideDeadlineTimestamp = Stopwatch.GetTimestamp()
                + Stopwatch.Frequency * _encoderTuningSettings.EncoderOverrideTimeoutSeconds;
        }
    }

    private void CancelEncoderOverrideIfUnavailable()
    {
        string? function;
        lock (_encoderOverrideGate)
        {
            function = _encoderOverrideFunction;
        }
        if (function is not null && !IsEncoderOverrideFunctionAvailable(function))
        {
            ClearEncoderOverrideFromApi();
        }
    }

    private void ExpireEncoderOverrideIfNeeded()
    {
        long generation;
        lock (_encoderOverrideGate)
        {
            if (_encoderOverrideFunction is null
                || Stopwatch.GetTimestamp() < _encoderOverrideDeadlineTimestamp)
                return;
            generation = _encoderOverrideGeneration;
        }
        DeactivateEncoderOverride(expectedGeneration: generation, onlyIfExpired: true);
    }

    private void PublishFilterOverrideOsd(string function)
    {
        if (!EncoderOsdEnabled || !IsFilterOverrideFunction(function))
            return;

        var sequence = ++_encoderOsdSequence;
        EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(
            EncoderAction.Normal, function, 0, DLevel, sequence));
    }

    private void PublishMicrophoneGainOsd()
    {
        if (!EncoderOsdEnabled)
            return;

        var sequence = ++_encoderOsdSequence;
        EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(
            EncoderAction.Normal, "mic.gain", 0, DLevel, sequence));
    }

    private void PublishFilterOverrideEnded(string? function)
    {
        if (!EncoderOsdEnabled || !IsFilterOverrideFunction(function))
            return;

        var sequence = ++_encoderOsdSequence;
        var content = CreateEncoderOsdContent(EncoderAction.Normal, function, 0, DLevel, sequence);
        EncoderFunctionUsed?.Invoke(content with
        {
            IsTuning = false,
            IsFilterOverride = false,
            ActiveFilterParameter = null,
            FilterOverrideEnded = true
        });
    }

    private IReadOnlyList<RadioEncoderFunction> GetEncoderFunctionsFromApi() =>
        RadioEncoderFunctions.All.Select(function => function with
        {
            Available = IsEncoderOverrideFunctionAvailable(function.Id)
        }).ToArray();

    private RadioEncoderApiState GetEncoderApiState() => new(
        _encoderOverrideFunction is not null,
        _encoderOverrideFunction,
        _encoderTuningSettings.EncoderOverrideTimeoutSeconds);

    private IOmniRigRadioBridge CreateOmniRigBridge() =>
        _radioSession.CreateOmniRigBridge();

    private sealed class MainViewModelRadioApiController(MainViewModel owner) : IRadioApiController
    {
        public event Action<RadioApiState>? StateChanged;

        public async Task<RadioApiState> GetStateAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.GetRadioApiState);

        public async Task<IReadOnlyList<RadioPresetInfo>> GetPresetsAsync() =>
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                try
                {
                    return owner.GetPresetList();
                }
                catch (Exception exception) when (IsPresetStorageError(exception))
                {
                    throw new IOException(exception.Message, exception);
                }
            });

        public async Task<RadioApiCommandStart> StartApplyPresetAsync(Guid id) =>
            await Dispatcher.UIThread.InvokeAsync(() => owner.StartApplyPreset(id));

        public async Task<RadioApiCommandStart> StartSetTxPowerAsync(int watts) =>
            await Dispatcher.UIThread.InvokeAsync(() => owner.StartSetRfPowerFromApi(watts));

        public async Task<RadioApiCommandStart> StartAntennaTuningAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.StartAntennaTuningFromApi);

        public async Task<RadioApiCommandStart> StartSetSplitAsync(bool isSplit) =>
            await Dispatcher.UIThread.InvokeAsync(() => owner.StartSetSplitFromApi(isSplit));

        public async Task<RadioApiCommandStart> StartToggleSplitAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.StartToggleSplitFromApi);

        public async Task<RadioApiCommandStart> StartToggleNotchAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.StartToggleNotchFromApi);

        public async Task<RadioApiCommandStart> StartToggleContourAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.StartToggleContourFromApi);

        public async Task<RadioApiCommandStart> StartResetFilterAsync(string function) =>
            await Dispatcher.UIThread.InvokeAsync(() => owner.StartResetReceiverFilterFromApi(function));

        public async Task<RadioApiCommandStart> StartToggleDnfAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.StartToggleDnfFromApi);

        public async Task<RadioApiCommandStart> StartToggleMicrophoneEqualizerAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.StartToggleMicrophoneEqualizerFromApi);

        public async Task<RadioApiCommandStart> StartSwapMainSubAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.StartSwapMainSubFromApi);

        public async Task<RadioApiCommandStart> StartToggleTransmitSideAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.StartToggleTransmitSideFromApi);

        public async Task<RadioApiCommandOutcome> ReadSplitAsync()
        {
            var read = await Dispatcher.UIThread.InvokeAsync(() => owner.ReadSplitFromApiAsync());
            return read;
        }

        public async Task<RadioApiCommandOutcome> SetEncoderOverrideAsync(string function) =>
            await Dispatcher.UIThread.InvokeAsync(() => owner.SetEncoderOverrideFromApi(function));

        public async Task<RadioApiCommandOutcome> ClearEncoderOverrideAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.ClearEncoderOverrideFromApi);

        public async Task<IReadOnlyList<RadioEncoderFunction>> GetEncoderFunctionsAsync() =>
            await Dispatcher.UIThread.InvokeAsync(owner.GetEncoderFunctionsFromApi);

        public void NotifyStateChanged(RadioApiState state) => StateChanged?.Invoke(state);
    }

    private async void SendAudioGain(int vfo, double level)
    {
        if (_isApplyingRadioAudioGain || !IsConnected)
        {
            return;
        }

        try
        {
            await RunCatAsync(() => _setAudioGain(vfo, Math.Clamp((int)Math.Round(level, MidpointRounding.AwayFromZero), 0, 255)));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception)
        {
            SetStatusError($"Nie udało się ustawić głośności {(vfo == 0 ? "MAIN" : "SUB")}: {exception.Message}");
        }
    }

    [RelayCommand]
    private Task SelectAverageMeterDetectorAsync() => SelectMeterDetectorAsync(false);

    [RelayCommand]
    private Task SelectPeakMeterDetectorAsync() => SelectMeterDetectorAsync(true);

    private async Task SelectMeterDetectorAsync(bool isPeak)
    {
        if (!CanSelectMeterDetector || IsPeakMeterDetector == isPeak)
        {
            return;
        }

        IsMeterDetectorUpdating = true;
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _requestedPeakMeterDetector = isPeak;
        _meterDetectorReadCompletion = completion;
        try
        {
            IsPeakMeterDetector = null;
            await RunCatAsync(() => _cat.SetAndRequestMeterDetector(isPeak));
            await completion.Task.WaitAsync(TimeSpan.FromSeconds(2));
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException or InvalidDataException)
        {
            SetStatusError($"Nie udało się potwierdzić trybu AVG/PEAK: {exception.Message}");
        }
        finally
        {
            if (ReferenceEquals(_meterDetectorReadCompletion, completion))
            {
                _meterDetectorReadCompletion = null;
            }

            IsMeterDetectorUpdating = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanTuneAntenna))]
    private async Task StartAntennaTuningAsync()
    {
        await StartAntennaTuningOperationAsync();
    }

    private RadioApiCommandStart StartAntennaTuningFromApi()
    {
        if (_isDisposed || !IsConnected)
        {
            return new RadioApiCommandStart(false, "radio_disconnected",
                "The radio is not connected; the command was not queued.");
        }

        if (!CanTuneAntenna)
        {
            return new RadioApiCommandStart(false, "function_unavailable",
                "Antenna tuning is unavailable for the current radio state.");
        }

        return new RadioApiCommandStart(true, Completion: StartAntennaTuningOperationAsync());
    }

    private async Task<RadioApiCommandOutcome> StartAntennaTuningOperationAsync()
    {
        try
        {
            await RunCatAsync(_cat.StartAntennaTuning);
            AntennaTuneRequested?.Invoke();
            StatusMessage = string.Empty;
            return new RadioApiCommandOutcome(true);
        }
        catch (OperationCanceledException)
        {
            return new RadioApiCommandOutcome(false, ErrorCode: "radio_disconnected",
                ErrorMessage: "Antenna tuning was cancelled because the radio connection ended.");
        }
        catch (Exception exception) when (exception is IOException or TimeoutException or InvalidOperationException or UnauthorizedAccessException)
        {
            var message = $"Nie udało się uruchomić strojenia anteny: {exception.Message}";
            SetStatusError(message);
            return new RadioApiCommandOutcome(false, ErrorCode: "antenna_tune_failed", ErrorMessage: message);
        }
    }

    private static string Localize(string polish, string english) =>
        LanguageService.IsEnglish ? english : polish;

    private static IBrush GetVfoStateBrush(bool isTransmitVfo) =>
        new SolidColorBrush(isTransmitVfo
            ? Color.FromRgb(229, 57, 53)
            : Color.FromRgb(0, 221, 245));

    private static IBrush GetFrequencyBrush(bool isTransmittingVfo, bool isReceiveVfo) =>
        isTransmittingVfo
            ? TransmitIndicatorRedBrush
            : isReceiveVfo
                ? new SolidColorBrush(Color.FromRgb(211, 211, 211))
                : new SolidColorBrush(Color.FromRgb(33, 150, 243));

    private ObservableCollection<MeterOptionViewModel> CreateMeterOptions(int vfo)
    {
        var meters = new ObservableCollection<MeterOptionViewModel>();
        foreach (var meter in MeterOptionViewModel.AvailableMeters)
        {
            meters.Add(new MeterOptionViewModel(meter.Label, meter.Code, () => SelectMeter(vfo, meter.Code)));
        }

        return meters;
    }

    private async void SelectMeter(int vfo, int meterCode)
    {
        var cancellation = _catOperationsCancellation;
        if (cancellation is null)
        {
            return;
        }

        var cancellationToken = cancellation.Token;
        try
        {
            await _meterSelectionOperation.WaitAsync(cancellationToken);
            try
            {
                var mainMeter = vfo == 0 ? meterCode : _mainMeterCode
                    ?? throw new InvalidOperationException("MAIN meter setting is not available.");
                var subMeter = vfo == 1 ? meterCode : _subMeterCode
                    ?? throw new InvalidOperationException("SUB meter setting is not available.");
                await RunCatAsync(() => _cat.SetMeters(mainMeter, subMeter), cancellationToken);
                _mainMeterCode = mainMeter;
                _subMeterCode = subMeter;

                StatusMessage = string.Empty;
            }
            finally
            {
                _meterSelectionOperation.Release();
            }
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception exception)
        {
            SetStatusError(exception.Message);
        }

        UpdateMeterSelection(MainMeters, _mainMeterCode);
        UpdateMeterSelection(SubMeters, _subMeterCode);
        OnPropertyChanged(nameof(MainSelectedMeterLabel));
        OnPropertyChanged(nameof(SubSelectedMeterLabel));
    }


    private static void UpdateMeterSelection(ObservableCollection<MeterOptionViewModel> meters, int? selectedCode)
    {
        foreach (var meter in meters)
        {
            meter.IsSelected = meter.Code == selectedCode;
        }
    }

    private void OnIsConnectedChanged(bool value)
    {
        if (!value)
        {
            _confirmedNoiseBlankerLevel = null;
            _confirmedDigitalNoiseReductionLevel = null;
            SetActivePreset(null);
        }
        _callsignSerial.SetRadioConnected(value);
        if (!value)
            _callsignSerial.SetSuspended(true);
        OnPropertyChanged(nameof(IsSplitActive));
        if (!value)
        {
            ClearStatusPanelSMeter();
            for (var vfo = 0; vfo < 2; vfo++)
            for (var kind = 0; kind < 2; kind++)
            {
                _clarStates[vfo, kind] = null;
                _clarPending[vfo, kind] = null;
                _clarRequested[vfo, kind] = null;
                Volatile.Write(ref _clarConfirmationDeadlines[vfo, kind], 0);
            }
            InvalidateEncoderMotion();
            ClearPendingFrequencyChange();
            var hadOverride = false;
            lock (_encoderOverrideGate)
            {
                hadOverride = _encoderOverrideFunction is not null;
                _encoderOverrideFunction = null;
                _encoderOverrideDeadlineTimestamp = 0;
                _encoderOverrideGeneration++;
            }
            if (hadOverride)
            {
                _encoderOverrideTimer.Stop();
                RefreshEncoderDial(IsGlobalKeyPressed);
                OnPropertyChanged(nameof(EncoderDialText));
                PublishRadioApiStateChanged();
            }
            MainRfGainLevel = null;
            SubRfGainLevel = null;
            MainSquelchLevel = null;
            SubSquelchLevel = null;
            ProcessorLevel = null;
            ProcessorEnabled = null;
            CancelPendingProcessorAdjustment();
            _sendingProcessorLevel = null;
            _processorChangeRunning = false;
        }
        OnPropertyChanged(nameof(TransmitAmateurBand));
        OnPropertyChanged(nameof(ConnectButtonText));
        OnPropertyChanged(nameof(ConnectionIndicatorBrush));
        OnPropertyChanged(nameof(CanSelectComPort));
        OnPropertyChanged(nameof(CanSelectBaudRate));
        OnPropertyChanged(nameof(CanPowerOffRadio));
        OnPropertyChanged(nameof(CanSelectMeterDetector));
        RefreshDLevelControls();
        RefreshNoiseControlLevels();
        RefreshAntennaTuning();
        RefreshRfPowerControls();
        OnPropertyChanged(nameof(CanPinMainFrequency));
        OnPropertyChanged(nameof(CanPinSubFrequency));
        UpdatePinnedFrequencySelection(MainPinnedFrequencies, value ? _mainFrequencyHz : null, _mainModeCode);
        UpdatePinnedFrequencySelection(SubPinnedFrequencies, value ? _subFrequencyHz : null, _subModeCode);
        PublishRadioApiStateChanged();
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        PowerOffRadioCommand.NotifyCanExecuteChanged();
        PowerOffRadioAndWaitCommand.NotifyCanExecuteChanged();
        RefreshOutOfHamBandAlert();
        UpdateCallsignSerial();
        if (value)
            _callsignSerial.SetSuspended(false);
    }

    partial void OnIsPeakMeterDetectorChanged(bool? value)
    {
        OnPropertyChanged(nameof(IsAverageMeterDetector));
        OnPropertyChanged(nameof(IsPeakMeterDetectorSelected));
    }

    partial void OnIsMeterDetectorUpdatingChanged(bool value) =>
        OnPropertyChanged(nameof(CanSelectMeterDetector));

    partial void OnDLevelChanged(decimal? value)
    {
        RefreshDLevelControls();
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
        UpdateCallsignSerial();
    }

    partial void OnIsDLevelUpdatingChanged(bool value) => RefreshDLevelControls();

    partial void OnNoiseBlankerLevelChanged(int? value)
    {
        if (value is null) _confirmedNoiseBlankerLevel = null;
        RefreshNoiseControlLevels();
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
        UpdateCallsignSerial();
    }

    partial void OnIsNoiseBlankerUpdatingChanged(bool value) => RefreshNoiseControlLevels();

    partial void OnDigitalNoiseReductionLevelChanged(int? value)
    {
        if (value is null) _confirmedDigitalNoiseReductionLevel = null;
        RefreshNoiseControlLevels();
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
        UpdateCallsignSerial();
    }

    partial void OnProcessorLevelChanged(int? value)
    {
        if (value is not (>= 0 and <= 100)) CancelPendingProcessorAdjustment();
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
        UpdateCallsignSerial();
    }

    partial void OnMicrophoneGainLevelChanged(int? value)
    {
        if (value is not (>= 0 and <= 100)) CancelPendingMicrophoneGainAdjustment();
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
        UpdateCallsignSerial();
        if (GetActiveEncoderOverrideFunction() == "mic.gain")
            PublishMicrophoneGainOsd();
    }

    partial void OnProcessorEnabledChanged(bool? value)
    {
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
        UpdateCallsignSerial();
    }

    partial void OnAmcLevelChanged(int? value)
    {
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
        if (GetActiveEncoderOverrideFunction() == "amc.level" && EncoderOsdEnabled)
            EncoderFunctionUsed?.Invoke(CreateEncoderOsdContent(
                EncoderAction.Normal, "amc.level", 0, DLevel, _encoderOsdSequence, refreshOnly: true));
    }

    partial void OnMicrophoneEqualizerEnabledChanged(bool? value) => PublishRadioApiStateChanged();

    partial void OnIsDigitalNoiseReductionUpdatingChanged(bool value) => RefreshNoiseControlLevels();

    private void RefreshNoiseControlLevels()
    {
        OnPropertyChanged(nameof(NoiseBlankerLevelReading));
        OnPropertyChanged(nameof(CanIncreaseNoiseBlankerLevel));
        OnPropertyChanged(nameof(CanDecreaseNoiseBlankerLevel));
        OnPropertyChanged(nameof(DigitalNoiseReductionLevelReading));
        OnPropertyChanged(nameof(CanIncreaseDigitalNoiseReductionLevel));
        OnPropertyChanged(nameof(CanDecreaseDigitalNoiseReductionLevel));
        RefreshNoiseWarnings();
    }

    private void RefreshNoiseWarnings()
    {
        if (_dismissedNoiseWarning is { } dismissed && dismissed != GetNoiseWarningState())
        {
            _dismissedNoiseWarning = null;
        }
        OnPropertyChanged(nameof(IsMainNoiseWarning));
        OnPropertyChanged(nameof(IsSubNoiseWarning));
        NotifyVfoWarnings();
        RefreshDisplayAlarm();
    }

    private void RefreshPowerWarnings()
    {
        if (_dismissedPowerWarning is { } dismissed && dismissed != GetPowerWarningState())
        {
            _dismissedPowerWarning = null;
        }
        OnPropertyChanged(nameof(IsRfPowerWarning));
        OnPropertyChanged(nameof(IsMainPowerWarning));
        OnPropertyChanged(nameof(IsSubPowerWarning));
        NotifyVfoWarnings();
        RefreshDisplayAlarm();
    }

    private void NotifyVfoWarnings(bool invalidateEncoder = true)
    {
        if (invalidateEncoder && (HasMainVfoWarning || HasSubVfoWarning))
        {
            InvalidateEncoderMotion();
        }

        OnPropertyChanged(nameof(IsMainVfoWarning));
        OnPropertyChanged(nameof(IsSubVfoWarning));
        OnPropertyChanged(nameof(IsMainVfoAlertVisible));
        OnPropertyChanged(nameof(IsSubVfoAlertVisible));
        OnPropertyChanged(nameof(IsSubStartupWarning));
        OnPropertyChanged(nameof(ShowMainNoiseWarning));
        OnPropertyChanged(nameof(ShowSubNoiseWarning));
        OnPropertyChanged(nameof(ShowSubStartupLcdAcknowledgement));
        OnPropertyChanged(nameof(ShowMainPowerWarning));
        OnPropertyChanged(nameof(ShowSubPowerWarning));
        OnPropertyChanged(nameof(ShowSubStartupWarning));
    }

    private bool HasMainVfoWarning => IsMainNoiseWarning || IsMainPowerWarning;
    private bool HasSubVfoWarning => IsSubNoiseWarning || IsSubPowerWarning || IsSubStartupWarning;

    private void OnAlertPresentationChanged()
    {
        NotifyVfoWarnings(invalidateEncoder: false);
        OnPropertyChanged(nameof(ShowSwrOsdAlert));
        RefreshOutOfHamBandAlert();
        RefreshTunerAlert();
    }

    private void RefreshTunerAlert()
    {
        OnPropertyChanged(nameof(IsTunerOffAlert));
        OnPropertyChanged(nameof(ShowTunerOffTrxAlert));
        OnPropertyChanged(nameof(ShowTunerOffOsdAlert));
        RefreshDisplayAlarm();
    }

    private void InitializeStartupTransmitVfoWarning()
    {
        if (_startupTransmitVfoChecked) return;
        _startupTransmitVfoChecked = true;
        _startupSubWarningPending = TransmitVfo == 1;
        RefreshNoiseWarnings();
    }

    [RelayCommand]
    private void DismissSubStartupWarning()
    {
        if (!_startupSubWarningPending) return;
        _startupSubWarningPending = false;
        RefreshNoiseWarnings();
    }

    private (bool Active, int? Vfo, int? Watts, int Limit) GetPowerWarningState() =>
        (IsRfPowerWarning, TransmitVfo, _rfPowerWatts, _hfPowerWarningLimit);

    [RelayCommand]
    private void DismissPowerWarning()
    {
        if (IsMainPowerWarning || IsSubPowerWarning)
        {
            _dismissedPowerWarning = GetPowerWarningState();
            RefreshPowerWarnings();
        }
    }

    private (bool Connected, int? Vfo, char? Mode, int? Nb, int? Dnr) GetNoiseWarningState() =>
        (IsConnected, TransmitVfo, TransmitVfo == 0 ? _mainModeCode : TransmitVfo == 1 ? _subModeCode : null,
            NoiseBlankerLevel, DigitalNoiseReductionLevel);

    [RelayCommand]
    private void DismissNoiseWarning()
    {
        if (IsMainNoiseWarning || IsSubNoiseWarning)
        {
            _dismissedNoiseWarning = GetNoiseWarningState();
            RefreshNoiseWarnings();
        }
    }

    private void RefreshDLevelControls()
    {
        OnPropertyChanged(nameof(DLevelReading));
        OnPropertyChanged(nameof(CanIncreaseDLevel));
        OnPropertyChanged(nameof(CanDecreaseDLevel));
    }

    partial void OnIsConnectingChanged(bool value)
    {
        OnPropertyChanged(nameof(ConnectButtonText));
        OnPropertyChanged(nameof(CanSelectComPort));
        OnPropertyChanged(nameof(CanSelectBaudRate));
        OnPropertyChanged(nameof(CanPowerOffRadio));
        ToggleConnectionCommand.NotifyCanExecuteChanged();
        PowerOffRadioCommand.NotifyCanExecuteChanged();
        PowerOffRadioAndWaitCommand.NotifyCanExecuteChanged();
    }

    partial void OnSelectedComPortChanged(ComPortOption? value) =>
        ToggleConnectionCommand.NotifyCanExecuteChanged();

    partial void OnSelectedFuncKnobOptionChanged(string? value) => SetFuncKnobOption(value);

    partial void OnSelectedTuningSpeedChanged(int value) => SetTuningSpeed(value);

    private void OnIsTransmittingChanged(bool value)
    {
        Interlocked.Increment(ref _transmitMeterGeneration);
        if (value)
        {
            ClearStatusPanelSMeter();
            InvalidateEncoderMotion();
        }
        else
        {
            lock (_transmitMeterSync)
                _transmitMeterRequestCancellation?.Cancel();
        }
        OnPropertyChanged(nameof(TransmitStatusText));
        OnPropertyChanged(nameof(TransmitStatusBrush));
        OnPropertyChanged(nameof(IsMainVfoTransmitting));
        OnPropertyChanged(nameof(IsSubVfoTransmitting));
        OnPropertyChanged(nameof(IsMainFrequencyEditable));
        OnPropertyChanged(nameof(IsSubFrequencyEditable));
        OnPropertyChanged(nameof(MainFrequencyBrush));
        OnPropertyChanged(nameof(SubFrequencyBrush));
        RefreshAntennaTuning();
        UpdateCallsignSerial();
    }

    partial void OnMainVolumeLevelChanged(double value)
    {
        OnPropertyChanged(nameof(IsMainVolumeMaxIconVisible));
        OnPropertyChanged(nameof(IsMainVolumeMutedIconVisible));

        if (!_isApplyingRadioAudioGain)
        {
            IsMainVolumeMuted = value <= 0;
            if (value > 0)
            {
                _mainVolumeBeforeMute = value;
            }
        }
        PublishRadioApiStateChanged();
    }

    partial void OnSubVolumeLevelChanged(double value)
    {
        OnPropertyChanged(nameof(IsSubVolumeMaxIconVisible));
        OnPropertyChanged(nameof(IsSubVolumeMutedIconVisible));

        if (!_isApplyingRadioAudioGain)
        {
            IsSubVolumeMuted = value <= 0;
            if (value > 0)
            {
                _subVolumeBeforeMute = value;
            }
        }
        PublishRadioApiStateChanged();
    }

    partial void OnMainRfGainLevelChanged(int? value) => ReceiverLevelChanged(0);
    partial void OnSubRfGainLevelChanged(int? value) => ReceiverLevelChanged(2);
    partial void OnMainSquelchLevelChanged(int? value) => ReceiverLevelChanged(1);
    partial void OnSubSquelchLevelChanged(int? value) => ReceiverLevelChanged(3);

    private void ReceiverLevelChanged(int index)
    {
        _receiverLevelVersions[index]++;
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
        UpdateCallsignSerial();
    }

    private void OnTransmitVfoChanged(int? value)
    {
        if (value == 0) _startupSubWarningPending = false;
        Interlocked.Increment(ref _dspSelectionVersion);
        InvalidateEncoderMotion();
        CancelPendingReceiverFilterAdjustment();
        RefreshNoiseWarnings();
        RefreshOutOfHamBandAlert();
        OnPropertyChanged(nameof(MainVfoStateText));
        OnPropertyChanged(nameof(SubVfoStateText));
        OnPropertyChanged(nameof(MainVfoStateBrush));
        OnPropertyChanged(nameof(SubVfoStateBrush));
        OnPropertyChanged(nameof(IsMainVfoTransmitting));
        OnPropertyChanged(nameof(IsSubVfoTransmitting));
        OnPropertyChanged(nameof(IsMainFrequencyEditable));
        OnPropertyChanged(nameof(IsSubFrequencyEditable));
        OnPropertyChanged(nameof(MainFrequencyBrush));
        OnPropertyChanged(nameof(SubFrequencyBrush));
        OnPropertyChanged(nameof(MainFrequencyFontSize));
        OnPropertyChanged(nameof(SubFrequencyFontSize));
        OnPropertyChanged(nameof(TransmitAmateurBand));
        UpdateCallsignSerial();
        if (!CanAdjustProcessorLevel) CancelPendingProcessorAdjustment();
        CancelEncoderOverrideIfUnavailable();
        PublishRadioApiStateChanged();
        RefreshAgcOsd();
        RefreshClarifierOsd();
        RefreshFilterOverrideOsd();
        RefreshAntennaTuning();
        UpdateRfPowerContext();
        var connection = _catOperationsCancellation;
        if (IsConnected && value is 0 or 1 && connection is not null)
        {
            for (var kind = 0; kind < 2; kind++)
            {
                _dspUnavailableContexts[value.Value, kind] = null;
                _dspRetryAfter[value.Value, kind] = 0;
            }
            Dispatcher.UIThread.Post(() =>
            {
                if (IsConnected && TransmitVfo == value && ReferenceEquals(connection, _catOperationsCancellation))
                    _ = RefreshDspStatesAsync(1 << value.Value);
            });
        }
    }

    private void RefreshAntennaTuning()
    {
        OnPropertyChanged(nameof(CanTuneAntenna));
        StartAntennaTuningCommand.NotifyCanExecuteChanged();
    }

    partial void OnAlcPercentChanged(int value) =>
        OnPropertyChanged(nameof(AlcIndicatorBrush));

    partial void OnSMeterRawChanged(int value)
    {
        OnPropertyChanged(nameof(SMeterSRangeValue));
        OnPropertyChanged(nameof(SMeterOverRangeValue));
    }

    partial void OnSubSMeterRawChanged(int value)
    {
        OnPropertyChanged(nameof(SubSMeterSRangeValue));
        OnPropertyChanged(nameof(SubSMeterOverRangeValue));
    }

    public void Dispose()
    {
        _waterfallBrightnessSaveTimer.Stop();
        if (_waterfallBrightnessSavePending)
        {
            _waterfallBrightnessSavePending = false;
            SaveSdrSpectrumSettings();
        }
        if (_bandLastFrequencies.Count > 0)
            SaveBandFrequencies();
        _isDisposed = true;
        StopAutomaticConnection();
        _connectCancellation?.Cancel();
        _radioSession.OmniRigActiveClientsChanged -= OnOmniRigActiveClientsChanged;
        _ = StopLocalApiServerAsync();
        _encoderDialTimer.Stop();
        _encoderOverrideTimer.Stop();
        _waterfallBrightnessSaveTimer.Stop();
        _swrAlarmClearTimer.Stop();
        _statusPanelSMeterTimer.Stop();
        IsEncoderAvailable = false;
        ClearPendingFrequencyChange();
        _rotaryEncoder?.Dispose();
        DisposeLog4OmReceiver();
        DisposeCallsignSerial();
        CancelFrequencyRefresh();
        CancelRfPowerChange();
        _meterDetectorReadCompletion?.TrySetCanceled();
        _meterDetectorReadCompletion = null;
        _confirmationMonitorCancellation?.Cancel();
        try
        {
            if (!_radioSession.ReleaseCatPtt())
                _cat.Diagnostics.Record("omnirig.ptt.shutdown_release_failed",
                    reason: "CAT PTT could not be released during application shutdown.", critical: true);
        }
        catch (Exception exception) when (exception is IOException or TimeoutException
            or InvalidOperationException or UnauthorizedAccessException or OperationCanceledException)
        {
            _cat.Diagnostics.Record("omnirig.ptt.shutdown_release_failed",
                reason: exception.Message, critical: true);
        }
        OmniRigClients.Dispose();
        _radioSession.Dispose();
        _cat.Resynchronized -= OnCatResynchronized;
        _cat.AutoInformationReceived -= OnAutoInformationReceived;
        _cat.TransmitMeterReceived -= OnTransmitMeterReceived;
        _cat.AutoInformationError -= OnAutoInformationError;
        _cat.Diagnostics.StorageError -= OnCatDiagnosticsStorageError;
        try
        {
            _cat.Dispose();
        }
        finally
        {
            _cat.CatFrameLogged -= OnCatFrameLogged;
        }
    }

    public async Task DisposeAsync()
    {
        _isDisposed = true;
        StopAutomaticConnection();
        _connectCancellation?.Cancel();
        _callsignSerial.BeginShutdown();
        try
        {
            if (_autoConnectTask is { } monitor)
                await monitor;
            if (_connectCompletion is { } connection)
                await connection.Task;
            await StopLocalApiServerAsync();
        }
        finally
        {
            Dispose();
        }
        try
        {
            await _callsignSerial.WaitForShutdownAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException)
        {
            FpgaLcdLog.Shared.Record("ERROR", "shutdown.wait.timeout",
                "Przekroczono limit oczekiwania na wysłanie HDMI OFF i zwolnienie portu.");
            Trace.TraceError("Timed out waiting for FPGA HDMI shutdown and serial-port release.");
        }
    }

    private async Task StopLocalApiServerAsync()
    {
        Interlocked.Increment(ref _localApiRetryGeneration);
        _localApiRetry.Cancel();
        await _localApiLifecycle.WaitAsync();
        try
        {
            var server = _localApiServer;
            _localApiServer = null;
            if (server is not null)
            {
                server.ClientCountChanged -= OnLocalApiClientCountChanged;
                await server.StopAsync();
            }

            LocalApiClientCount = 0;
            LocalApiStatus = "Serwer wyłączony";
        }
        finally
        {
            _localApiLifecycle.Release();
        }
    }
}
