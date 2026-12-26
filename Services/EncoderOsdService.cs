using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using FTX1Control.ViewModels;
using FTX1Control.Views;

namespace FTX1Control.Services;

internal enum SdrLifecycleState
{
    Active,
    SuspensionPending,
    Rx2Only,
    Suspending,
    Suspended,
    Resuming,
    Faulted
}

internal readonly record struct SdrDataStatus(
    bool IsEnabled,
    bool IsListening,
    bool HasCurrentData,
    bool HasReceivedData,
    long DataAgeMilliseconds,
    long TimeWithoutDataMilliseconds,
    string Error,
    bool IsInitializing = false,
    SdrLifecycleState Lifecycle = SdrLifecycleState.Active);

internal sealed partial class EncoderOsdService : IDisposable
{
    private static readonly TimeSpan RfCoverageDebounce = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan SdrDataAlertTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SdrReconfigurationPresentationGrace = TimeSpan.FromSeconds(2);
    private const double SsbDetectionWindowWidth = 205.7;
    private readonly MainViewModel _model;
    private readonly DispatcherTimer _idleTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _smallIdleTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _shortcutHoldTimer = new() { Interval = TimeSpan.FromMilliseconds(300) };
    private readonly DispatcherTimer _audioRefreshTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _ssbAcquisitionPresentationTimer =
        new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _rfCoverageTimer = new() { Interval = RfCoverageDebounce };
    private readonly DispatcherTimer _sdrDataAlertTimer = new();
    private readonly DispatcherTimer _sdrConnectStatusTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _sdrSuspensionTimer = new();
    private readonly DispatcherTimer _transmitTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly DispatcherTimer _transmitPeakTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private readonly DispatcherTimer _transmitPostTimer = new();
    private readonly TransmitPeakHold _transmitPeak = new();
    private readonly AudioSpectrumService _audio = new();
    private readonly SdrSpectrumService _sdr = new();
    private readonly SdrConnectSpectrumSource _sdrConnect = new();
    private readonly SdrConnectRx2Receiver _rx2 = new();
    private readonly SdrConnectTuningWindow _sdrConnectTuningWindow = new();
    private long _sdrConnectRequestedCenter;
    private uint _sdrConnectRequestedRate;
    private char? _lastUnsupportedSdrMainMode;
    private string _rx2BandAtStart = "";
    private readonly OsdWaterfallHistory _tuningWaterfall = new(40);
    private readonly OsdWaterfallHistory _panoramaWaterfall = new(20);
    private readonly SdrConnectWaterfallTimeline _sdrConnectTuningWaterfall = new(40);
    private readonly SdrConnectWaterfallTimeline _sdrConnectPanoramaWaterfall = new(20);
    private SdrConnectWaterfallScheduler? _waterfallScheduler;
    private int _waterfallSource;
    private int _waterfallVisibleConsumers;
    private readonly SsbDetectionWorker _ssbDetector;
    private readonly SsbFrameIdentityTracker _ssbFrameIdentityTracker = new();
    private readonly SsbSpectrumRecorder _ssbRecorder = new();
    private readonly SsbAcquisitionService _ssbAcquisition = new();
    private readonly object _pendingContentGate = new();
    private EncoderOsdContent? _pendingContent;
    private EncoderOsdContent? _pendingTuningContent;
    private EncoderOsdContent? _pendingFilterOverrideEnd;
    private bool _contentDispatchPending;
    private readonly object _pendingSpectrumGate = new();
    private readonly Action _flushSpectrumAction;
    private (float[] Samples, int SampleRate, long SessionId, long Generation)? _pendingSpectrum;
    private bool _spectrumDispatchPending;
    private bool _spectrumPresentationHeld;
    private long _spectrumDispatchQueued;
    private readonly object _pendingRfGate = new();
    private bool _rfDispatchPending;
    private long _rfDispatchQueued;
    private double _nextSdrConnectDetectorFrame;
    private uint _lastSdrConnectDetectorStream;
    private long _coalescedRfUpdates;
    private readonly object _pendingHdmiWaterfallGate = new();
    private FtxSpectrumFrame? _pendingHdmiWaterfallFrame;
    private long _pendingHdmiWaterfallTimestamp;
    private SdrWaterfallLevels? _pendingHdmiWaterfallLevels;
    private byte[]? _pendingHdmiWaterfallIntensity;
    private bool _hdmiWaterfallDispatchPending;
    private double _rfDispatcherDelayMs;
    private EncoderOsdContent? _lastTuningContent;
    private EncoderOsdContent? _lastContent;
    private EncoderOsdContent? _lastSmallContent;
    private EncoderOsdContent? _savedContent;
    private bool _filterOverrideActive;
    private bool _shortcutHoldActive;
    private long _idleDeadlineTimestamp;
    private long _smallIdleDeadlineTimestamp;
    private string _audioStatus = "Brak urządzenia audio";
    private bool _rfSpectrumVisible;
    private long _rfCoverageChangeTimestamp;
    private int _rfVisibilityChanges;
    private string _rfLastHideReason = string.Empty;
    private string? _lastLoggedAudioStatus;
    private long _lastAudioStatusLogTimestamp;
    private long _lastSdrDiagnosticsTimestamp;
    private long _sdrAvailabilityStartedTimestamp;
    private long _panoramaRxStartedTimestamp;
    private EncoderOsdWindow? _window;
    private EncoderOsdWindow? _smallWindow;
    private EncoderOsdWindow? _tunerAlertWindow;
    private HamBandPanoramaWindow? _panoramaWindow;
    private BandSelectionOsdWindow? _bandSelectionWindow;
    private SsbDetectionsOsdWindow? _ssbDetectionsWindow;
    private SsbAcquisitionOsdWindow? _ssbAcquisitionWindow;
    private PinFrequencyOsdWindow? _pinWindow;
    private long _presentationGeneration;
    private long _transmitStartTimestamp;
    private long _transmitDeadlineTimestamp;
    private bool _transmitFrameVisible;
    private bool _centeringQueued;
    private EncoderOsdContent? _transmitSavedTuningContent;
    private bool _restoreTuningOsdAfterTransmit;
    private bool _cursorPausedIdleTimer;
    private bool _tuningOsdPinned;
    private long _lastAppliedSsbAcquisitionRevision;
    private bool _disposed;
    private SdrLifecycleState _sdrLifecycle;
    private long _sdrDisconnectTimestamp;
    private long _sdrLifecycleGeneration;
    private bool _sdrHasConnectedRadio;
    private bool SdrSuspended => _sdrLifecycle is SdrLifecycleState.Suspending
        or SdrLifecycleState.Suspended or SdrLifecycleState.Faulted or SdrLifecycleState.Rx2Only;

    internal event Action? SdrStatusChanged;

    public EncoderOsdService(MainViewModel model)
    {
        Dispatcher.UIThread.VerifyAccess();
        _model = model;
        _ssbDetector = new SsbDetectionWorker { HarmonicSpectrumReader = _sdrConnect.TryReadHarmonicSpectrum };
        _flushSpectrumAction = FlushPendingSpectrum;
        OsdPresentationFreeze.Changed += OnSpectrumFreezeChanged;
        _sdrLifecycle = model.SdrSuspendOnCatDisconnect && !model.IsConnected
            ? SdrLifecycleState.Suspended : SdrLifecycleState.Active;
        _sdrHasConnectedRadio = model.IsConnected;
        _sdrConnect.InitializeAudioSettings(model.SavedSdrConnectAudioMuted,
            model.SavedSdrConnectAudioVolumePercent);
        _model.ObserveBandFrequency();
        _tuningWaterfall.SetSpeed(model.SdrConnectEnabled
            ? model.SdrConnectTuningWaterfallSpeed : model.TuningOverlayWaterfallSpeed);
        _panoramaWaterfall.SetSpeed(model.SdrConnectEnabled
            ? model.SdrConnectPanoramaWaterfallSpeed : model.BandPanoramaWaterfallSpeed);
        _ssbAcquisition.UpdateSettings(CreateSsbAcquisitionSettings());
        _ssbAcquisition.StatsChanged += OnSsbAcquisitionStatsChanged;
        _ssbAcquisition.AnnotationWritten += OnSsbAcquisitionAnnotationWritten;
        _ssbDetector.AnalysisCompleted += OnSsbAnalysisCompleted;
        _ssbDetector.HarmonicPresentationChanged += EnqueueRfPresentation;
        _model.SetSsbSeekResolver((frequencyHz, seekRight, mode) =>
            _ssbDetector.FindNext(frequencyHz, seekRight, mode));
        _model.EncoderFunctionUsed += OnEncoderFunctionUsed;
        _model.EncoderFunctionChanged += OnEncoderFunctionChanged;
        _model.PropertyChanged += OnPropertyChanged;
        _model.SdrConnectRx2AudioOutputsRefreshed += OnSdrConnectRx2AudioOutputsRefreshed;
        _model.SdrConnectAudioMuteRequested += _sdrConnect.SetAudioMute;
        _model.SdrConnectAudioVolumeRequested += _sdrConnect.SetAudioVolumePercent;
        _audio.SpectrumUpdated += OnSpectrumUpdated;
        _audio.StateChanged += OnAudioStateChanged;
        _audio.AvailableChannelsChanged += OnAvailableChannelsChanged;
        _sdr.StateChanged += OnSdrStateChanged;
        _sdr.FrameReceived += OnSdrDetectionFrame;
        _sdr.RecordingFrameReceived += _ssbRecorder.Observe;
        _sdrConnect.FrameReceived += OnSdrConnectFrame;
        _sdrConnect.StateChanged += OnSdrConnectStateChanged;
        _sdrConnect.AudioStateChanged += OnSdrConnectAudioStateChanged;
        _sdrConnect.IqSamplesReceived += OnSdrConnectIqSamples;
        _pairedCapture = PairedCapture.TryStart(_model, _audio, _sdrConnect, UpdateAudioDevice);
        _rx2.StateChanged += OnSdrConnectRx2StateChanged;
        _sdrConnectStatusTimer.Tick += OnSdrConnectStatusTimer;
        _sdrSuspensionTimer.Tick += OnSdrSuspensionTimer;
        _model.SsbCaptureRequested += OnSsbCaptureRequested;
        _model.SsbSnapshotExportRequested += OnSsbSnapshotExportRequested;
        _model.SsbDiagnosticFreezeRequested += OnSsbDiagnosticFreezeRequested;
        _model.SsbAcquisitionStartRequested += OnSsbAcquisitionStartRequested;
        _model.SsbAcquisitionStopRequested += OnSsbAcquisitionStopRequested;
        _model.SsbAcquisitionExportRequested += OnSsbAcquisitionExportRequested;
        _ssbRecorder.StatusChanged += OnSsbCaptureStatusChanged;
        EncoderKeyboardStateTracker.EscapePressed += OnEscapePressed;
        EncoderKeyboardStateTracker.TuningOsdShortcutPressed += OnTuningOsdShortcutPressed;
        EncoderKeyboardStateTracker.TuningOsdShortcutHoldChanged += OnTuningOsdShortcutHoldChanged;
        EncoderKeyboardStateTracker.PinOsdShortcutPressed += OnPinOsdShortcutPressed;
        EncoderKeyboardStateTracker.CancelFramesShortcutPressed += OnCancelFramesShortcutPressed;
        EncoderKeyboardStateTracker.SendCallsignShortcutPressed += OnSendCallsignShortcutPressed;
        EncoderKeyboardStateTracker.RemovePinnedFrequencyShortcutPressed += OnRemovePinnedFrequencyShortcutPressed;
        EncoderKeyboardStateTracker.HudPinShortcutPressed += OnHudPinShortcutPressed;
        ConfigureTuningOsdShortcut();
        EncoderKeyboardStateTracker.ConfigurePinOsdShortcut(_model.PinOsdShortcut);
        EncoderKeyboardStateTracker.ConfigureCancelFramesShortcut(_model.CancelFramesShortcut);
        EncoderKeyboardStateTracker.ConfigureSendCallsignShortcut(_model.SendCallsignShortcut);
        EncoderKeyboardStateTracker.ConfigureRemovePinnedFrequencyShortcut(_model.RemovePinnedFrequencyShortcut);
        EncoderKeyboardStateTracker.ConfigureHudPinShortcut(_model.HudPinShortcut);
        _idleTimer.Tick += OnIdle;
        _smallIdleTimer.Tick += OnSmallIdle;
        _ssbAcquisitionPresentationTimer.Tick += OnSsbAcquisitionPresentationTimer;
        _shortcutHoldTimer.Tick += OnShortcutHold;
        _audioRefreshTimer.Tick += OnAudioRefresh;
        _rfCoverageTimer.Tick += OnRfCoverageTimer;
        _sdrDataAlertTimer.Tick += OnSdrDataAlertTimer;
        _transmitTimer.Tick += OnTransmitTimerTick;
        _transmitPeakTimer.Tick += OnTransmitPeakTimerTick;
        _transmitPostTimer.Tick += OnTransmitPostTimerTick;
        UpdateSpectrumGain();
        ConfigureLiveAudio();
        UpdateAudioDevice();
        _sdrAvailabilityStartedTimestamp = Stopwatch.GetTimestamp();
        UpdateSdrConfiguration();
        UpdateSdrDataAlert();
        _sdr.SetTransmitting(_model.IsTransmitting);
        UpdateSsbDetectionConfiguration();
        UpdateSsbRecordingRadioState();
        ApplySsbAcquisitionSnapshot(_ssbAcquisition.GetStats());
        ConfigureGaming();
        UpdateTunerOffOsd();
    }

    private long _lastSequence;

    private void OnEncoderFunctionUsed(EncoderOsdContent content)
    {
        lock (_pendingContentGate)
        {
            if (content.FilterOverrideEnded
                && (_pendingFilterOverrideEnd is null || content.Sequence > _pendingFilterOverrideEnd.Sequence))
                _pendingFilterOverrideEnd = content;
            ref var pending = ref (content.IsTuning ? ref _pendingTuningContent : ref _pendingContent);
            if (pending is null || content.Sequence > pending.Sequence)
                pending = content;
            else if (pending.Sequence == content.Sequence)
            {
                if (pending.RefreshOnly && !content.RefreshOnly)
                    pending = content;
                else if (!pending.RefreshOnly && content.RefreshOnly)
                    pending = MergeRefresh(pending, content);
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
            && current.EncoderAction is "Normal" or "Slow" or "Fine" or "Fast" or "SsbSeek";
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
                || !MainVisible || !isTuning || sequence != _lastContent?.Sequence
                || _lastContent is not { IsTuning: true, EncoderOverrideFunction: null })
                return;

            if (!_gaming) _window!.SetFunctionName(functionName);
            if (_lastContent is not null)
                _lastContent = _lastContent with { FunctionName = functionName };
            if (_lastTuningContent is not null)
                _lastTuningContent = _lastTuningContent with { FunctionName = functionName };
            if (_gaming) RefreshGaming();
        });
    }

    private void FlushPendingContent()
    {
        EncoderOsdContent? content;
        EncoderOsdContent? tuningContent;
        EncoderOsdContent? filterOverrideEnd;
        lock (_pendingContentGate)
        {
            content = _pendingContent;
            tuningContent = _pendingTuningContent;
            filterOverrideEnd = _pendingFilterOverrideEnd;
            _pendingContent = null;
            _pendingTuningContent = null;
            _pendingFilterOverrideEnd = null;
            _contentDispatchPending = false;
        }
        var pending = new List<EncoderOsdContent>();
        if (content is not null) pending.Add(content);
        if (tuningContent is not null) pending.Add(tuningContent);
        if (filterOverrideEnd is not null && filterOverrideEnd != content && filterOverrideEnd != tuningContent)
            pending.Add(filterOverrideEnd);
        foreach (var item in pending.OrderBy(item => item.Sequence))
        {
            if (!_gaming && item == filterOverrideEnd
                && !(_transmitFrameVisible && _model.IsTransmitting))
            {
                var next = pending.Where(next => next.Sequence > item.Sequence)
                    .OrderBy(next => next.Sequence).FirstOrDefault();
                if (next is { FilterOverrideEnded: false, EncoderOverrideFunction: not null })
                {
                    if (!next.IsFilterOverride)
                        CompleteFilterOverride(item);
                    continue;
                }
            }
            Show(item);
        }
    }

    private void Show(EncoderOsdContent content)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_disposed) return;
        if (_gaming) { ShowGaming(content); return; }
        if (_transmitFrameVisible && _model.IsTransmitting)
        {
            if (content.Sequence < _lastSequence)
                return;
            _lastSequence = Math.Max(_lastSequence, content.Sequence);
            if (content.FilterOverrideEnded)
            {
                _classicTxOverride = null;
                _window?.ClearTransmitOverride();
                return;
            }
            if (content.EncoderOverrideFunction is not null)
            {
                _classicTxOverride = content;
                _window?.SetTransmitOverride(content.FunctionName, content.Value.Text, content.Value.Unit);
            }
            return;
        }
        if (_transmitFrameVisible)
        {
            _lastSequence = Math.Max(_lastSequence, content.Sequence);
            return;
        }
        if (content.FilterOverrideEnded)
        {
            if (content.Sequence > _lastSequence)
                CompleteFilterOverride(content);
            return;
        }
        if (!_model.EncoderOsdEnabled) return;
        if (content.RefreshOnly)
        {
            var previous = content.IsTuning ? _lastContent : _lastSmallContent;
            var target = content.IsTuning ? _window : _smallWindow;
            if (content.Sequence == _lastSequence && previous is not null && target?.IsVisible == true)
            {
                content = MergeRefresh(previous, content);
                if (ReferenceEquals(content, previous))
                    return;
                target.SetContent(content, resizeToContent: false);
                if (content.IsTuning)
                {
                    _lastContent = content;
                    _lastTuningContent = content;
                    EnqueueRfPresentation();
                }
                else
                    _lastSmallContent = content;
            }
            return;
        }
        if (_filterOverrideActive && !content.IsFilterOverride && content.IsTuning)
            return;
        if (content.Sequence <= _lastSequence) return;
        _lastSequence = content.Sequence;
        if (content.IsFilterOverride && !_filterOverrideActive)
            _savedContent = _lastContent;
        if (content.IsFilterOverride)
            _filterOverrideActive = true;
        if (!content.IsTuning)
        {
            ShowSmall(content);
            return;
        }
        ShowClassicTuning(content);
    }

    private void ShowClassicTuning(EncoderOsdContent content)
    {
        try
        {
            if (_window is null)
            {
                _window = new EncoderOsdWindow();
                _window.SetWaterfallBrightness(_model.WaterfallBrightnessDb);
                _window.SetRfPassbandHighlightIntensity(_model.RfPassbandHighlightIntensity);
                _window.SetRfPassbandBoundaryLinesEnabled(_model.RfPassbandBoundaryLinesEnabled);
                _window.SetRfPassbandColorScheme(_model.RfPassbandColorScheme);
                _window.SetSsbDiagnosticsEnabled(_model.SdrSsbDetectionEnabled && _model.SdrSsbDiagnosticsEnabled);
                _window.SetSsbDiagnosticLayers(_model.SdrSsbLayers.Layers);
                _window.PinRequested += OnTuningOsdPinRequested;
                _window.WaterfallBrightnessStepRequested += OnWaterfallBrightnessStepRequested;
                _window.SetPinned(_tuningOsdPinned);
                _window.GeometryChanged += OnTuningOsdGeometryChanged;
                _window.SizeChanged += (_, _) => QueueTuningGroupCentering();
                _window.InteractionRegionChanged += OnTuningOsdInteractionRegionChanged;
                Trace.TraceInformation("Encoder OSD window and spectrum component created.");
            }
            var resizeToContent = !_window.IsVisible || _lastContent is null
                || _lastContent.IsTuning != content.IsTuning
                || !string.Equals(_lastContent.FunctionName, content.FunctionName, StringComparison.Ordinal)
                || !string.Equals(_lastContent.EncoderAction, content.EncoderAction, StringComparison.Ordinal)
                || !string.Equals(_lastContent.EncoderOverrideFunction, content.EncoderOverrideFunction, StringComparison.Ordinal);
            PrepareContent(content, resizeToContent);
            _window.ShowPrepared();
            PositionSmallWindow();
            UpdateHamBandPanorama();
            UpdateWaterfallConsumers();
            SyncSsbAcquisitionWindowVisibility();
            if (content.IsFilterOverride || _shortcutHoldActive)
            {
                _idleTimer.Stop();
                _idleDeadlineTimestamp = 0;
            }
            else
                ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            HideWindow();
            Trace.TraceError($"Unable to show encoder OSD: {exception}");
        }
    }

    private void ShowSmall(EncoderOsdContent content)
    {
        try
        {
            _smallWindow ??= new EncoderOsdWindow();
            var resize = !_smallWindow.IsVisible || _lastSmallContent is null
                || !string.Equals(_lastSmallContent.FunctionName, content.FunctionName, StringComparison.Ordinal)
                || !string.Equals(_lastSmallContent.EncoderAction, content.EncoderAction, StringComparison.Ordinal)
                || !string.Equals(_lastSmallContent.EncoderOverrideFunction, content.EncoderOverrideFunction, StringComparison.Ordinal);
            _smallWindow.SetPositionAnchor(_window?.IsVisible == true ? _window : null);
            _smallWindow.SetContent(content, resize);
            _lastSmallContent = content;
            _smallWindow.ShowPrepared();
            ExtendSmallVisibility(TimeSpan.FromSeconds(2));
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            HideSmallWindow();
            Trace.TraceError($"Unable to show encoder adjustment OSD: {exception}");
        }
    }

    private void ExtendSmallVisibility(TimeSpan duration)
    {
        _smallIdleTimer.Stop();
        if (GamingPinOpen) return;
        _smallIdleDeadlineTimestamp = Stopwatch.GetTimestamp() + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        _smallIdleTimer.Interval = duration;
        _smallIdleTimer.Start();
    }

    private void PrepareContent(EncoderOsdContent content, bool resizeToContent)
    {
        var initializeRf = _window?.IsVisible != true || _lastContent?.IsTuning != true;
        if (initializeRf || !content.IsTuning)
        {
            Interlocked.Increment(ref _presentationGeneration);
            _rfCoverageTimer.Stop();
        }
        _lastContent = content;
        _lastTuningContent = content.IsTuning ? content : null;
        UpdateAudioDevice();
        if (content.IsTuning)
            PresentRf(initializeRf, prepareGeometry: true);
        _window!.SetContent(content, resizeToContent);
        if (content.IsTuning)
        {
            _window.UpdateTuningSMeter(_model);
            UpdateAudioPresentation();
            _audioRefreshTimer.Start();
        }
        else
            _audioRefreshTimer.Stop();
    }

    private void ExtendVisibility(TimeSpan duration)
    {
        _idleTimer.Stop();
        if (_tuningOsdPinned || GamingPinOpen || _gaming && _model.IsBandSelecting)
        {
            _idleDeadlineTimestamp = 0;
            _cursorPausedIdleTimer = false;
            return;
        }
        _idleDeadlineTimestamp = Stopwatch.GetTimestamp()
            + (long)(duration.TotalSeconds * Stopwatch.Frequency);
        _idleTimer.Interval = duration;
        _idleTimer.Start();
        if (_lastContent?.IsTuning == true && !_filterOverrideActive && !_shortcutHoldActive
            && (_gaming ? _hud?.Inside : _window?.IsCursorWithinInteractionRegion()) == true)
            PauseTuningIdleTimer();
    }

    private void OnEscapePressed()
    {
        var sequence = Volatile.Read(ref _lastSequence);
        Dispatcher.UIThread.Post(() =>
        {
            if (GamingPinOpen) _hud!.PinPad.Cancel();
            else if (_model.EscapeHidesOsd && sequence == _lastSequence) HideNow();
        });
    }

    private void OnCancelFramesShortcutPressed()
    {
        var sequence = Volatile.Read(ref _lastSequence);
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            if (sequence == _lastSequence)
                HideNow();
            _pinWindow?.Close();
        });
    }

    private void OnSendCallsignShortcutPressed()
    {
        Dispatcher.UIThread.Post(async () =>
        {
            if (!_disposed)
                await _model.SendSelectedCallsignToLog4OmAsync();
        });
    }

    private void OnHudPinShortcutPressed() => Dispatcher.UIThread.Post(() =>
    {
        if (_disposed || !_model.EncoderOsdEnabled) return;
        FlushPendingContent();
        if (MainVisible && _lastTuningContent != null)
        {
            OnTuningOsdPinRequested();
            return;
        }
        _tuningOsdPinned = true;
        _window?.SetPinned(true);
        _model.RequestTuningOsd();
        FlushPendingContent();
    });

    private void OnRemovePinnedFrequencyShortcutPressed()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                _model.RemoveCurrentPinnedFrequency();
        });
    }

    private void OnTuningOsdShortcutPressed()
    {
        Trace.TraceInformation("Encoder OSD requested by the configured modifier shortcut.");
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                _model.RequestTuningOsd();
        });
    }

    private void OnPinOsdShortcutPressed()
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed) return;
            if (_gaming) { OpenGamingPin(); return; }
            if (_pinWindow is { IsVisible: true })
            {
                _pinWindow.ActivateForInput();
                return;
            }
            ShowPinWindow("");
        });
    }

    private void ShowPinWindow(string draft)
    {
        try
        {
            HideNow();
            var window = new PinFrequencyOsdWindow(_model);
            if (draft.Length > 0) window.CallSignDraft = draft;
            _pinWindow = window;
            EncoderKeyboardStateTracker.SetPinInputActive(true);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_pinWindow, window)) _pinWindow = null;
                EncoderKeyboardStateTracker.SetPinInputActive(false);
            };
            window.ShowPrepared();
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            _pinWindow?.Close();
            _pinWindow = null;
            Trace.TraceError($"Unable to show pin OSD: {exception}");
        }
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
            if (wasActive && MainVisible && _lastContent?.IsTuning == true
                && !_filterOverrideActive && !_idleTimer.IsEnabled)
            {
                ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
            }
        });
    }

    private void OnShortcutHold(object? sender, EventArgs e)
    {
        if (_disposed || !_shortcutHoldTimer.IsEnabled)
            return;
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

    private void OnTransmitStarted()
    {
        if (_disposed || !_model.TransmitOsdEnabled)
            return;
        StopWaterfallScheduler();
        if (!_transmitFrameVisible)
        {
            _restoreTuningOsdAfterTransmit = _window?.IsVisible == true
                && _lastContent?.IsTuning == true && _tuningOsdPinned;
            _transmitSavedTuningContent = _restoreTuningOsdAfterTransmit ? _lastContent : null;
        }
        if (!_gaming) _cursorPausedIdleTimer = false;
        _transmitPostTimer.Stop();
        _transmitDeadlineTimestamp = 0;
        _classicTxOverride = null;
        _transmitStartTimestamp = Stopwatch.GetTimestamp();
        _transmitPeak.Reset();
        _transmitPeak.Observe(_model.PowerOutputMeterValue, _transmitStartTimestamp, _model.TransmitPeakHoldMilliseconds);
        if (_gaming)
        {
            _transmitFrameVisible = true;
            _transmitTimer.Start();
            _transmitPeakTimer.Start();
            RefreshGaming();
            return;
        }
        HideSmallWindow();
        HideSsbAdditionalWindows();
        _idleTimer.Stop();
        _idleDeadlineTimestamp = 0;
        _audioRefreshTimer.Stop();
        _rfCoverageTimer.Stop();
        Interlocked.Increment(ref _presentationGeneration);
        _lastTuningContent = null;
        _filterOverrideActive = false;
        _savedContent = null;
        UpdateAudioDevice();
        ShowClassicTransmit();
    }

    private void ShowClassicTransmit()
    {
        try
        {
            if (_window is null)
            {
                _window = new EncoderOsdWindow();
                _window.SetRfPassbandHighlightIntensity(_model.RfPassbandHighlightIntensity);
                _window.SetRfPassbandBoundaryLinesEnabled(_model.RfPassbandBoundaryLinesEnabled);
                _window.SetRfPassbandColorScheme(_model.RfPassbandColorScheme);
                _window.SetSsbDiagnosticsEnabled(_model.SdrSsbDetectionEnabled && _model.SdrSsbDiagnosticsEnabled);
                _window.SetSsbDiagnosticLayers(_model.SdrSsbLayers.Layers);
                _window.PinRequested += OnTuningOsdPinRequested;
                _window.SetPinned(_tuningOsdPinned);
                _window.GeometryChanged += OnTuningOsdGeometryChanged;
                _window.SizeChanged += (_, _) => QueueTuningGroupCentering();
                _window.InteractionRegionChanged += OnTuningOsdInteractionRegionChanged;
            }
            _transmitFrameVisible = true;
            _window.ShowTransmitFrame(_model, _transmitPeak.GetValue(_transmitStartTimestamp, _model.TransmitPeakHoldMilliseconds));
            _window.SetTransmitActive(true);
            _window.SetTransmitTimerText(_model.TransmitTimerEnabled ? "00:00" : string.Empty);
            _window.ClearTransmitOverride();
            _transmitTimer.Start();
            _transmitPeakTimer.Start();
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            _transmitFrameVisible = false;
            _transmitSavedTuningContent = null;
            _restoreTuningOsdAfterTransmit = false;
            Trace.TraceError($"Unable to show transmit OSD: {exception}");
        }
    }

    private void OnTransmitEnded()
    {
        if (!_transmitFrameVisible)
            return;
        _transmitTimer.Stop();
        _transmitPeakTimer.Stop();
        _classicTxOverride = null;
        _window?.SetTransmitActive(false);
        _window?.ClearTransmitOverride();
        var now = Stopwatch.GetTimestamp();
        _window?.SetTransmitPeak(_transmitPeak.GetValue(now, _model.TransmitPeakHoldMilliseconds));
        if (!_gaming)
        {
            lock (_pendingContentGate)
            {
                if (_pendingContent is not null)
                    _lastSequence = Math.Max(_lastSequence, _pendingContent.Sequence);
                if (_pendingTuningContent is not null)
                    _lastSequence = Math.Max(_lastSequence, _pendingTuningContent.Sequence);
                if (_pendingFilterOverrideEnd is not null)
                    _lastSequence = Math.Max(_lastSequence, _pendingFilterOverrideEnd.Sequence);
                _pendingContent = null;
                _pendingTuningContent = null;
                _pendingFilterOverrideEnd = null;
            }
        }
        else RefreshGaming();
        _transmitPostTimer.Stop();
        _transmitDeadlineTimestamp = now + (long)(_model.TransmitOsdPostTxMilliseconds / 1000d * Stopwatch.Frequency);
        if (_model.TransmitOsdPostTxMilliseconds == 0)
            OnTransmitPostTimerTick(null, EventArgs.Empty);
        else
        {
            _transmitPostTimer.Interval = TimeSpan.FromMilliseconds(_model.TransmitOsdPostTxMilliseconds);
            _transmitPostTimer.Start();
        }
    }

    private void OnTransmitTimerTick(object? sender, EventArgs e)
    {
        if (_disposed || !_model.IsTransmitting || _transmitStartTimestamp == 0)
            return;
        var elapsed = Stopwatch.GetElapsedTime(_transmitStartTimestamp);
        if (!_model.TransmitTimerEnabled)
        {
            _window?.SetTransmitTimerText(string.Empty);
            return;
        }
        var text = elapsed.TotalHours >= 1
            ? $"{(int)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";
        _window?.SetTransmitTimerText(text);
    }

    private void OnTransmitPeakTimerTick(object? sender, EventArgs e)
    {
        if (!_disposed && _gaming && _transmitFrameVisible)
        {
            RefreshGaming();
            return;
        }
        if (!_disposed && _transmitFrameVisible && _model.IsTransmitting)
            _window?.SetTransmitPeak(_transmitPeak.GetValue(Stopwatch.GetTimestamp(), _model.TransmitPeakHoldMilliseconds));
    }

    private void OnTransmitPostTimerTick(object? sender, EventArgs e)
    {
        _transmitPostTimer.Stop();
        if (_disposed || _model.IsTransmitting || !_transmitFrameVisible || _transmitDeadlineTimestamp == 0)
            return;
        var remaining = _transmitDeadlineTimestamp - Stopwatch.GetTimestamp();
        if (remaining > 0)
        {
            _transmitPostTimer.Interval = TimeSpan.FromSeconds(remaining / (double)Stopwatch.Frequency);
            _transmitPostTimer.Start();
            return;
        }
        _transmitDeadlineTimestamp = 0;
        _transmitFrameVisible = false;
        if (_gaming) { RefreshGaming(); UpdateRfPresentation(); return; }
        HideSsbAdditionalWindows();
        if (_window?.IsVisible == true)
            _window.Hide();
        _window?.HideTransmitFrame();
        var savedTuningContent = _transmitSavedTuningContent;
        var restoreTuningOsd = _restoreTuningOsdAfterTransmit
            && savedTuningContent is not null && _model.EncoderOsdEnabled;
        _transmitSavedTuningContent = null;
        _restoreTuningOsdAfterTransmit = false;
        _lastContent = null;
        _lastTuningContent = null;
        if (restoreTuningOsd)
        {
            var refreshedContent = _model.RefreshEncoderOsdContent(
                savedTuningContent!, _lastSequence + 1, preserveTuning: true);
            Show(refreshedContent);
        }
    }

    private void HideNow()
    {
        if (!_disposed && _gaming) { CloseGamingContent(); return; }
        if (_disposed || (_window?.IsVisible != true && _smallWindow?.IsVisible != true))
            return;
        if (_transmitFrameVisible && _model.IsTransmitting)
            return;
        if (_filterOverrideActive)
            _savedContent = null;
        lock (_pendingContentGate)
        {
            if (_pendingContent is not null)
                _lastSequence = Math.Max(_lastSequence, _pendingContent.Sequence);
            if (_pendingTuningContent is not null)
                _lastSequence = Math.Max(_lastSequence, _pendingTuningContent.Sequence);
            _pendingContent = null;
            _pendingTuningContent = null;
            _pendingFilterOverrideEnd = null;
        }
        if (_transmitFrameVisible)
        {
            _transmitPostTimer.Stop();
            _transmitDeadlineTimestamp = 0;
            _transmitFrameVisible = false;
            _window?.HideTransmitFrame();
            _lastContent = null;
            _transmitSavedTuningContent = null;
            _restoreTuningOsdAfterTransmit = false;
        }
        HideWindow();
        HideSmallWindow();
        Trace.TraceInformation("Encoder OSD hidden by Escape.");
    }

    private void OnIdle(object? sender, EventArgs e)
    {
        if (!_gaming && _transmitFrameVisible && _model.IsTransmitting)
            return;
        if (_disposed || !_idleTimer.IsEnabled || _idleDeadlineTimestamp == 0)
            return;
        if (_lastContent?.IsTuning == true && (_gaming ? _hud?.Inside : _window?.IsCursorWithinInteractionRegion()) == true)
        {
            PauseTuningIdleTimer();
            return;
        }
        FlushPendingContent();
        if (!_idleTimer.IsEnabled || _idleDeadlineTimestamp == 0)
            return;
        var remaining = _idleDeadlineTimestamp - Stopwatch.GetTimestamp();
        if (remaining > 0)
        {
            _idleTimer.Interval = TimeSpan.FromSeconds((double)remaining / Stopwatch.Frequency);
            return;
        }
        HideWindow();
    }

    private void HideWindow()
    {
        Dispatcher.UIThread.VerifyAccess();
        StopWaterfallScheduler();
        HideSsbAdditionalWindows();
        _cursorPausedIdleTimer = false;
        _idleTimer.Stop();
        _audioRefreshTimer.Stop();
        _rfCoverageTimer.Stop();
        Interlocked.Increment(ref _presentationGeneration);
        if (_window?.IsVisible == true)
        {
            Trace.WriteLine($"OSD Hide: sequence={_lastSequence}", "Debug");
            _window.Hide();
        }
        StopWaterfallScheduler();
        _lastTuningContent = null;
        _idleDeadlineTimestamp = 0;
        PositionSmallWindow();
        UpdateAudioDevice();
        if (_gaming) RefreshGaming();
    }

    private void OnSmallIdle(object? sender, EventArgs e)
    {
        if (_disposed || !_smallIdleTimer.IsEnabled || _smallIdleDeadlineTimestamp == 0)
            return;
        FlushPendingContent();
        if (!_smallIdleTimer.IsEnabled || _smallIdleDeadlineTimestamp == 0)
            return;
        var remaining = _smallIdleDeadlineTimestamp - Stopwatch.GetTimestamp();
        if (remaining > 0)
        {
            _smallIdleTimer.Interval = TimeSpan.FromSeconds(remaining / (double)Stopwatch.Frequency);
            return;
        }
        if (_gaming && _lastSmallContent?.EncoderOverrideFunction is { } id
            && _model.GetOsdOverrideDeadline(id) is var deadline && deadline > Stopwatch.GetTimestamp())
        {
            ExtendSmallVisibility(Remaining(deadline));
            return;
        }
        HideSmallWindow();
    }

    private void HideSmallWindow()
    {
        _smallIdleTimer.Stop();
        _smallIdleDeadlineTimestamp = 0;
        if (_smallWindow?.IsVisible == true)
            _smallWindow.Hide();
        _lastSmallContent = null;
        if (_gaming) RefreshGaming();
    }

    private void PositionSmallWindow()
    {
        if (_smallWindow is not null)
            _smallWindow.SetPositionAnchor(_window?.IsVisible == true && !_transmitFrameVisible ? _window : null);
    }

    private void CompleteFilterOverride(EncoderOsdContent endContent)
    {
        if (!_filterOverrideActive)
            return;

        _lastSequence = Math.Max(_lastSequence, endContent.Sequence);
        _filterOverrideActive = false;
        var savedContent = _savedContent ?? _lastContent;
        _savedContent = null;
        if (_window?.IsVisible != true || savedContent is null || !_model.EncoderOsdEnabled)
            return;

        var restoredContent = _model.RefreshEncoderOsdContent(savedContent, endContent.Sequence, preserveTuning: true);
        PrepareContent(restoredContent, resizeToContent: !restoredContent.IsTuning);
        _window!.ShowPrepared();
        PositionSmallWindow();
        UpdateHamBandPanorama();
        SyncSsbAcquisitionWindowVisibility();
        if (!_shortcutHoldActive)
            ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
    }

    private void UpdateTunerOffOsd()
    {
        if (_gaming) { RefreshGaming(); return; }
        if (!_model.ShowTunerOffOsdAlert)
        {
            _tunerAlertWindow?.Hide();
            return;
        }
        if (_tunerAlertWindow?.IsVisible == true)
            return;

        try
        {
            _tunerAlertWindow ??= new EncoderOsdWindow();
            _tunerAlertWindow.SetTunerOffAlert();
            _tunerAlertWindow.ShowPrepared();
        }
        catch (Exception exception) when (exception is InvalidOperationException or Win32Exception)
        {
            Trace.TraceError($"Unable to show tuner-off OSD: {exception}");
        }
    }

    private void OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => OnPropertyChanged(sender, e));
            return;
        }
        if (_disposed)
            return;
        if (e.PropertyName == nameof(MainViewModel.GamingOsdMode)) ConfigureGaming();
        if (e.PropertyName == nameof(MainViewModel.SsbHceAudioEnabled))
        {
            ConfigureLiveAudio();
            UpdateAudioDevice();
            EnqueueRfPresentation();
        }
        if (e.PropertyName is nameof(MainViewModel.SsbHceAgreementHz) or nameof(MainViewModel.MainFrequencyHz)
            or nameof(MainViewModel.SubFrequencyHz) or nameof(MainViewModel.MainModeCode)
            or nameof(MainViewModel.SubModeCode) or nameof(MainViewModel.IsTransmitting)
            or nameof(MainViewModel.IsConnected))
            _liveAudio?.Refresh();
        if (_gaming) GamingPropertyChanged(e.PropertyName);
        if (e.PropertyName is nameof(MainViewModel.IsConnected)
            or nameof(MainViewModel.IsCatDisconnecting)
            or nameof(MainViewModel.SdrSuspendOnCatDisconnect)
            or nameof(MainViewModel.SdrSuspensionDelaySeconds)
            or nameof(MainViewModel.SdrKeepRx2OnSuspend)
            or nameof(MainViewModel.SdrConnectEnabled))
            UpdateSdrLifecycle();
        if (e.PropertyName == nameof(MainViewModel.SdrReleaseConnectOnSuspend) && SdrSuspended)
            SuspendSdr();
        if (e.PropertyName == nameof(MainViewModel.ShowTunerOffOsdAlert))
            UpdateTunerOffOsd();
        if (e.PropertyName is nameof(MainViewModel.MainFrequencyHz) or nameof(MainViewModel.SubFrequencyHz)
            or nameof(MainViewModel.TransmitVfo) or nameof(MainViewModel.IsSplitActive)
            or nameof(MainViewModel.IsConnected))
            _model.ObserveBandFrequency();
        if (e.PropertyName is nameof(MainViewModel.ActiveSdrBand) or nameof(MainViewModel.BandSelectionOsdVisible)
            or nameof(MainViewModel.IsTransmitting) or nameof(MainViewModel.IsConnected))
        {
            if (e.PropertyName is nameof(MainViewModel.ActiveSdrBand) or nameof(MainViewModel.IsConnected)
                && _model.IsConnected && !_model.IsCatDisconnecting
                && !string.IsNullOrEmpty(_model.ActiveSdrBand)
                && _rx2.Snapshot.Active && _rx2BandAtStart != _model.ActiveSdrBand)
                _rx2.Stop();
            SyncBandSelectionWindow();
            if (_ssbAcquisitionWindow?.IsVisible == true)
                SyncSsbAcquisitionWindowGeometry();
        }

        if (e.PropertyName == nameof(MainViewModel.BandPanoramaWaterfallSpeed))
        {
            if (!_model.SdrConnectEnabled)
                _panoramaWaterfall.SetSpeed(_model.BandPanoramaWaterfallSpeed);
            EnqueueRfPresentation();
        }
        if (e.PropertyName == nameof(MainViewModel.TuningOverlayWaterfallSpeed))
        {
            if (!_model.SdrConnectEnabled)
                _tuningWaterfall.SetSpeed(_model.TuningOverlayWaterfallSpeed);
            EnqueueRfPresentation();
        }
        if (e.PropertyName is nameof(MainViewModel.IsTransmitting) or nameof(MainViewModel.IsConnected))
            UpdateRx2SourceState();
        if (e.PropertyName == nameof(MainViewModel.IsTransmitting))
            _panoramaRxStartedTimestamp = Stopwatch.GetTimestamp();
        if (_model.SdrConnectEnabled
            && e.PropertyName is nameof(MainViewModel.MainFrequencyHz) or nameof(MainViewModel.SubFrequencyHz)
                or nameof(MainViewModel.MainModeCode) or nameof(MainViewModel.TransmitVfo) or nameof(MainViewModel.IsSplitActive)
                or nameof(MainViewModel.IsConnected))
            SyncSdrConnectFrequency();
        if (e.PropertyName is nameof(MainViewModel.SdrConnectRx2AudioDeviceId)
            or nameof(MainViewModel.SdrConnectRx2VolumePercent))
        {
            _rx2.SetAudioSettings(_model.SdrConnectRx2AudioDeviceId,
                _model.SdrConnectRx2VolumePercent / 100d);
        }
        if (e.PropertyName is nameof(MainViewModel.SdrConnectHfAntenna)
            or nameof(MainViewModel.SdrConnectSixMeterAntenna)
            or nameof(MainViewModel.SdrConnectVhfUhfAntenna))
        {
            SyncSdrConnectFrequency();
            OnSdrConnectStateChanged();
        }
        if (e.PropertyName is nameof(MainViewModel.HamBandPanoramaEnabled)
            or nameof(MainViewModel.IsConnected)
            or nameof(MainViewModel.IsTransmitting)
            or nameof(MainViewModel.SdrConnectEnabled)
            or nameof(MainViewModel.SdrSpectrumEnabled)
            or nameof(MainViewModel.MainFrequencyHz)
            or nameof(MainViewModel.SubFrequencyHz)
            or nameof(MainViewModel.TransmitVfo)
            or nameof(MainViewModel.IsSplitActive))
            UpdateHamBandPanorama();
        if (_pinWindow is { IsVisible: true } pinWindow)
        {
            var frequencyChanged = e.PropertyName switch
            {
                nameof(MainViewModel.MainFrequencyHz) =>
                    pinWindow.ShouldCloseForFrequencyChange(0, _model.MainFrequencyHz),
                nameof(MainViewModel.SubFrequencyHz) =>
                    pinWindow.ShouldCloseForFrequencyChange(1, _model.SubFrequencyHz),
                _ => false
            };
            if (frequencyChanged)
                pinWindow.Close();
        }
        if (_window?.IsVisible == true && _lastContent?.IsTuning == true
            && e.PropertyName is nameof(MainViewModel.SMeterRaw)
                or nameof(MainViewModel.SMeterReading)
                or nameof(MainViewModel.SubSMeterRaw)
                or nameof(MainViewModel.SubSMeterReading)
                or nameof(MainViewModel.TransmitVfo)
                or nameof(MainViewModel.IsConnected)
                or nameof(MainViewModel.IsTransmitting))
            _window.UpdateTuningSMeter(_model);

        if (_window?.IsVisible == true && !_transmitFrameVisible
            && _lastContent is { IsTuning: true } previousTuningContent
            && e.PropertyName is nameof(MainViewModel.MainModeCode) or nameof(MainViewModel.SubModeCode))
        {
            var refreshedContent = _model.RefreshEncoderOsdContent(previousTuningContent, _lastSequence,
                preserveTuning: true);
            _window.SetContent(refreshedContent, resizeToContent: false);
            _lastContent = refreshedContent;
            _lastTuningContent = refreshedContent.IsTuning ? refreshedContent : null;
        }

        if (e.PropertyName == nameof(MainViewModel.RfPassbandHighlightIntensity))
            _window?.SetRfPassbandHighlightIntensity(_model.RfPassbandHighlightIntensity);

        if (e.PropertyName == nameof(MainViewModel.WaterfallBrightnessDb))
            _window?.SetWaterfallBrightness(_model.WaterfallBrightnessDb);

        if (e.PropertyName == nameof(MainViewModel.SdrSsbLayers))
        {
            _window?.SetSsbDiagnosticLayers(_model.SdrSsbLayers.Layers);
            EnqueueRfPresentation();
        }

        if (e.PropertyName == nameof(MainViewModel.RfPassbandBoundaryLinesEnabled))
            _window?.SetRfPassbandBoundaryLinesEnabled(_model.RfPassbandBoundaryLinesEnabled);

        if (e.PropertyName == nameof(MainViewModel.RfPassbandColorScheme))
            _window?.SetRfPassbandColorScheme(_model.RfPassbandColorScheme);

        if (e.PropertyName == nameof(MainViewModel.IsTransmitting))
        {
            _sdr.SetTransmitting(_model.IsTransmitting);
            if (_model.IsTransmitting)
            {
                HideSsbDetectionsWindow();
                if (!_gaming) _cursorPausedIdleTimer = false;
                OnTransmitStarted();
            }
            else
                OnTransmitEnded();
        }

        if (e.PropertyName is nameof(MainViewModel.IsTransmitting)
            or nameof(MainViewModel.IsConnected)
            or nameof(MainViewModel.MainModeCode)
            or nameof(MainViewModel.SubModeCode)
            or nameof(MainViewModel.TransmitVfo)
            or nameof(MainViewModel.IsSplitActive)
            or nameof(MainViewModel.SdrSpectrumEnabled)
            or nameof(MainViewModel.SdrConnectEnabled)
            or nameof(MainViewModel.SdrConnectExecutablePath)
            or nameof(MainViewModel.SdrConnectHost)
            or nameof(MainViewModel.SdrConnectPort)
            or nameof(MainViewModel.SdrConnectAutoStart)
            or nameof(MainViewModel.SdrConnectStopOnExit)
            or nameof(MainViewModel.SdrConnectAutoReconnect)
            or nameof(MainViewModel.SdrConnectFftSize)
            or nameof(MainViewModel.SdrConnectFftFramesPerSecond)
            or nameof(MainViewModel.SdrDataTimeoutMilliseconds)
            or nameof(MainViewModel.SdrSsbDetectionEnabled)
            or nameof(MainViewModel.SsbDetectionStartupDelaySeconds)
            or nameof(MainViewModel.SdrSsbAdjacentEmissionDetectionEnabled)
            or nameof(MainViewModel.SdrSsbContinuousNarrowbandRejection)
            or nameof(MainViewModel.SdrSsbNarrowbandMinimumProminenceDb)
            or nameof(MainViewModel.SdrSsbNarrowbandMinimumPresencePercent)
            or nameof(MainViewModel.SdrSsbNarrowbandReleaseSeconds)
            or nameof(MainViewModel.SdrSsbStationaryEmissionRejection)
            or nameof(MainViewModel.SdrSsbStationaryEmissionAlgorithmIndex)
            or nameof(MainViewModel.SdrSsbStationaryEmissionMaximumSpreadDb)
            or nameof(MainViewModel.SdrSsbStationaryEmissionMinimumDurationSeconds)
            or nameof(MainViewModel.SdrSsbLimitToIaruRegion1SsbRanges)
            or nameof(MainViewModel.SdrSsbDetectionSensitivity)
            or nameof(MainViewModel.SdrSsbExperimentalSensitivityEnabled)
            or nameof(MainViewModel.SdrSsbLevelExponent)
            or nameof(MainViewModel.SdrSsbMinimumMatchScore)
            or nameof(MainViewModel.SdrSsbTemporalModeIndex)
            or nameof(MainViewModel.SdrSsbTemporalCombinationIndex)
            or nameof(MainViewModel.SdrSsbTemporalMatchToleranceHz)
            or nameof(MainViewModel.SdrSsbTemporalCombinedCarrierIndex)
            or nameof(MainViewModel.SdrSsbTemporalHistorySeconds)
            or nameof(MainViewModel.SdrSsbTemporalWindowMilliseconds)
            or nameof(MainViewModel.SdrSsbTemporalOverlapPercent)
            or nameof(MainViewModel.SdrSsbTemporalSampleRateHz)
            or nameof(MainViewModel.SdrSsbTemporalAggregationIndex)
            or nameof(MainViewModel.SdrSsbTemporalResolutionIndex)
            or nameof(MainViewModel.SdrSsbTemporalFrequencyToleranceHz)
            or nameof(MainViewModel.SdrSsbTemporalMinimumConfirmations)
            or nameof(MainViewModel.SdrSsbTemporalMinimumConfidence)
            or nameof(MainViewModel.SdrSsbAggregationIndex)
            or nameof(MainViewModel.SdrSsbHistorySeconds)
            or nameof(MainViewModel.SdrSsbHoldSeconds)
            or nameof(MainViewModel.SdrSsbMinimumBandwidthHz)
            or nameof(MainViewModel.SdrSsbMaximumBandwidthHz)
            or nameof(MainViewModel.SdrSsbSmoothingHz)
            or nameof(MainViewModel.SdrSsbMinimumEdgeProminenceDb)
            or nameof(MainViewModel.SdrSsbRequiredAsymmetryDb)
            or nameof(MainViewModel.SdrSsbLeakageTolerancePercent)
            or nameof(MainViewModel.SdrSsbCarrierOffsetHz)
            or nameof(MainViewModel.SdrSsbFrequencyRasterHz)
            or nameof(MainViewModel.SdrSsbSuppressionEnabled)
            or nameof(MainViewModel.SdrSsbDirectionalTrackingModeIndex)
            or nameof(MainViewModel.SdrSsbDirectionalTrackingStrength)
            or nameof(MainViewModel.SdrSsbDirectionalTrackingEnergyAdaptation)
            or nameof(MainViewModel.SdrSsbDirectionalTrackingEnergyThresholdDb)
            or nameof(MainViewModel.SdrSsbMinimumSeparationHz)
            or nameof(MainViewModel.SdrSsbDiagnosticViewIndex)
            or nameof(MainViewModel.SdrSsbDiagnosticsEnabled))
        {
            UpdateSsbDetectionConfiguration();
            EnqueueRfPresentation();
        }
        if (e.PropertyName == nameof(MainViewModel.SsbHarmonicSettings))
        {
            _ssbDetector.ConfigureHarmonics(_model.SsbHarmonicSettings);
            EnqueueRfPresentation();
        }
        if (e.PropertyName is nameof(MainViewModel.SsbDetectionListEnabled)
            or nameof(MainViewModel.SdrSsbDetectionShadowsEnabled)
            or nameof(MainViewModel.SsbDetectionOsdSortOrderIndex)
            or nameof(MainViewModel.SsbDetectionOsdLimitEnabled)
            or nameof(MainViewModel.SsbDetectionOsdMaximumItems)
            or nameof(MainViewModel.SsbDetectionOsdBandPlanFilterIndex)
            or nameof(MainViewModel.SsbDetectionOsdHamBandsOnly))
            EnqueueRfPresentation();
        if (e.PropertyName is nameof(MainViewModel.SsbAcquisitionOutputFolder)
            or nameof(MainViewModel.SsbAcquisitionStartAutomatically)
            or nameof(MainViewModel.SsbAcquisitionMaximumSessionMinutes)
            or nameof(MainViewModel.SsbAcquisitionMaximumSessionGigabytes)
            or nameof(MainViewModel.SsbAcquisitionBeforeEventSeconds)
            or nameof(MainViewModel.SsbAcquisitionAfterEventSeconds)
            or nameof(MainViewModel.SsbAcquisitionCompressData)
            or nameof(MainViewModel.SsbAcquisitionNewBasicDetections)
            or nameof(MainViewModel.SsbAcquisitionContextualDetections)
            or nameof(MainViewModel.SsbAcquisitionTemporalDetections)
            or nameof(MainViewModel.SsbAcquisitionClassifierDisagreements)
            or nameof(MainViewModel.SsbAcquisitionNearAcceptanceThreshold)
            or nameof(MainViewModel.SsbAcquisitionNmsConflicts)
            or nameof(MainViewModel.SsbAcquisitionStabilizationBlocks)
            or nameof(MainViewModel.SsbAcquisitionRelocations)
            or nameof(MainViewModel.SsbAcquisitionCandidateClusters)
            or nameof(MainViewModel.SsbAcquisitionRandomSpectrumSamples))
        {
            if (!_ssbAcquisition.TryUpdateSettings(CreateSsbAcquisitionSettings()))
                Trace.TraceInformation("SSB acquisition settings deferred until the current session finishes.");
        }
        if (e.PropertyName == nameof(MainViewModel.SsbAcquisitionShowOsd))
        {
            SyncSsbAcquisitionWindowVisibility();
            EnqueueRfPresentation();
        }
        if (e.PropertyName is nameof(MainViewModel.IsConnected)
            or nameof(MainViewModel.MainFrequencyHz)
            or nameof(MainViewModel.SubFrequencyHz)
            or nameof(MainViewModel.MainModeCode)
            or nameof(MainViewModel.SubModeCode)
            or nameof(MainViewModel.TransmitVfo)
            or nameof(MainViewModel.IsSplitActive)
            or nameof(MainViewModel.SdrSsbDetectionEnabled)
            or nameof(MainViewModel.SdrSsbAdjacentEmissionDetectionEnabled)
            or nameof(MainViewModel.SdrSsbContinuousNarrowbandRejection)
            or nameof(MainViewModel.SdrSsbNarrowbandMinimumProminenceDb)
            or nameof(MainViewModel.SdrSsbNarrowbandMinimumPresencePercent)
            or nameof(MainViewModel.SdrSsbNarrowbandReleaseSeconds)
            or nameof(MainViewModel.SdrSsbStationaryEmissionRejection)
            or nameof(MainViewModel.SdrSsbStationaryEmissionAlgorithmIndex)
            or nameof(MainViewModel.SdrSsbStationaryEmissionMaximumSpreadDb)
            or nameof(MainViewModel.SdrSsbStationaryEmissionMinimumDurationSeconds)
            or nameof(MainViewModel.SdrSsbLimitToIaruRegion1SsbRanges)
            or nameof(MainViewModel.SdrSsbDetectionSensitivity)
            or nameof(MainViewModel.SdrSsbExperimentalSensitivityEnabled)
            or nameof(MainViewModel.SdrSsbLevelExponent)
            or nameof(MainViewModel.SdrSsbMinimumMatchScore)
            or nameof(MainViewModel.SdrSsbTemporalModeIndex)
            or nameof(MainViewModel.SdrSsbTemporalCombinationIndex)
            or nameof(MainViewModel.SdrSsbTemporalMatchToleranceHz)
            or nameof(MainViewModel.SdrSsbTemporalCombinedCarrierIndex)
            or nameof(MainViewModel.SdrSsbTemporalHistorySeconds)
            or nameof(MainViewModel.SdrSsbTemporalWindowMilliseconds)
            or nameof(MainViewModel.SdrSsbTemporalOverlapPercent)
            or nameof(MainViewModel.SdrSsbTemporalSampleRateHz)
            or nameof(MainViewModel.SdrSsbTemporalAggregationIndex)
            or nameof(MainViewModel.SdrSsbTemporalResolutionIndex)
            or nameof(MainViewModel.SdrSsbTemporalFrequencyToleranceHz)
            or nameof(MainViewModel.SdrSsbTemporalMinimumConfirmations)
            or nameof(MainViewModel.SdrSsbTemporalMinimumConfidence)
            or nameof(MainViewModel.SdrDataTimeoutMilliseconds)
            or nameof(MainViewModel.SdrSsbAggregationIndex)
            or nameof(MainViewModel.SdrSsbHistorySeconds)
            or nameof(MainViewModel.SdrSsbHoldSeconds)
            or nameof(MainViewModel.SdrSsbMinimumBandwidthHz)
            or nameof(MainViewModel.SdrSsbMaximumBandwidthHz)
            or nameof(MainViewModel.SdrSsbSmoothingHz)
            or nameof(MainViewModel.SdrSsbMinimumEdgeProminenceDb)
            or nameof(MainViewModel.SdrSsbRequiredAsymmetryDb)
            or nameof(MainViewModel.SdrSsbLeakageTolerancePercent)
            or nameof(MainViewModel.SdrSsbCarrierOffsetHz)
            or nameof(MainViewModel.SdrSsbFrequencyRasterHz)
            or nameof(MainViewModel.SdrSsbSuppressionEnabled)
            or nameof(MainViewModel.SdrSsbDirectionalTrackingModeIndex)
            or nameof(MainViewModel.SdrSsbDirectionalTrackingStrength)
            or nameof(MainViewModel.SdrSsbDirectionalTrackingEnergyAdaptation)
            or nameof(MainViewModel.SdrSsbDirectionalTrackingEnergyThresholdDb)
            or nameof(MainViewModel.SdrSsbMinimumSeparationHz)
            or nameof(MainViewModel.SdrSsbDiagnosticViewIndex)
            or nameof(MainViewModel.SdrSsbDiagnosticsEnabled))
            UpdateSsbRecordingRadioState();

        if (e.PropertyName == nameof(MainViewModel.IsConnected) && !_model.IsConnected && _transmitFrameVisible)
        {
            _transmitTimer.Stop();
            _transmitPeakTimer.Stop();
            _transmitPostTimer.Stop();
            _transmitDeadlineTimestamp = 0;
            _transmitFrameVisible = false;
            _transmitSavedTuningContent = null;
            _restoreTuningOsdAfterTransmit = false;
            _window?.SetTransmitActive(false);
            _window?.HideTransmitFrame();
            HideWindow();
        }

        if (e.PropertyName == nameof(MainViewModel.IsConnected) && _model.IsConnected
            && _model.IsTransmitting && !_transmitFrameVisible)
            OnTransmitStarted();

        if (e.PropertyName == nameof(MainViewModel.TransmitOsdEnabled))
        {
            if (_model.TransmitOsdEnabled && _model.IsTransmitting && !_transmitFrameVisible)
                OnTransmitStarted();
            else if (!_model.TransmitOsdEnabled && _transmitFrameVisible)
            {
                _transmitTimer.Stop();
                _transmitPeakTimer.Stop();
                _transmitPostTimer.Stop();
                _transmitDeadlineTimestamp = 0;
                _transmitFrameVisible = false;
                _transmitSavedTuningContent = null;
                _restoreTuningOsdAfterTransmit = false;
                _window?.SetTransmitActive(false);
                _window?.HideTransmitFrame();
                if (_gaming) RefreshGaming();
                else HideWindow();
            }
        }

        if (_transmitFrameVisible && e.PropertyName == nameof(MainViewModel.ShowSwrOsdAlert))
            _window?.UpdateTransmitSwr(_model);

        if (_transmitFrameVisible && _model.IsTransmitting && e.PropertyName is
            nameof(MainViewModel.PowerOutputMeterValue)
            or nameof(MainViewModel.SwrMeterValue)
            or nameof(MainViewModel.AlcMeterValue)
            or nameof(MainViewModel.IsSwrProgramAlarm)
            or nameof(MainViewModel.RfPowerWatts)
            or nameof(MainViewModel.TransmitVfo)
            or nameof(MainViewModel.MainFrequencyHz)
            or nameof(MainViewModel.SubFrequencyHz)
            or nameof(MainViewModel.MainModeCode)
            or nameof(MainViewModel.SubModeCode)
            or nameof(MainViewModel.TransmitHiSwrBorderEnabled))
        {
            var now = Stopwatch.GetTimestamp();
            switch (e.PropertyName)
            {
                case nameof(MainViewModel.PowerOutputMeterValue):
                    _transmitPeak.Observe(_model.PowerOutputMeterValue, now, _model.TransmitPeakHoldMilliseconds);
                    if (_gaming) RefreshGaming();
                    _window?.UpdateTransmitPower(_model, _transmitPeak.GetValue(now, _model.TransmitPeakHoldMilliseconds));
                    break;
                case nameof(MainViewModel.RfPowerWatts):
                    _window?.UpdateTransmitPower(_model, _transmitPeak.GetValue(now, _model.TransmitPeakHoldMilliseconds));
                    break;
                case nameof(MainViewModel.SwrMeterValue):
                case nameof(MainViewModel.IsSwrProgramAlarm):
                case nameof(MainViewModel.TransmitHiSwrBorderEnabled):
                    _window?.UpdateTransmitSwr(_model);
                    break;
                case nameof(MainViewModel.AlcMeterValue):
                    _window?.UpdateTransmitAlc(_model);
                    break;
                default:
                    _window?.UpdateTransmitHeader(_model);
                    break;
            }
        }

        if (_transmitFrameVisible && _model.IsTransmitting
            && e.PropertyName == nameof(MainViewModel.TransmitTimerEnabled))
            OnTransmitTimerTick(null, EventArgs.Empty);

        if (e.PropertyName is nameof(MainViewModel.SdrSpectrumEnabled)
            or nameof(MainViewModel.SdrConnectEnabled)
            or nameof(MainViewModel.SdrConnectExecutablePath)
            or nameof(MainViewModel.SdrConnectHost)
            or nameof(MainViewModel.SdrConnectPort)
            or nameof(MainViewModel.SdrConnectAutoStart)
            or nameof(MainViewModel.SdrConnectStopOnExit)
            or nameof(MainViewModel.SdrConnectAutoReconnect)
            or nameof(MainViewModel.SdrConnectFftSize)
            or nameof(MainViewModel.SdrConnectFftFramesPerSecond)
            or nameof(MainViewModel.SdrConnectAutoCalibration)
            or nameof(MainViewModel.WaterfallBrightnessDb)
            or nameof(MainViewModel.SdrConnectDynamicRangeDb)
            or nameof(MainViewModel.SdrConnectGamma)
            or nameof(MainViewModel.SdrConnectPanoramaWaterfallSpeed)
            or nameof(MainViewModel.SdrConnectTuningWaterfallSpeed)
            or nameof(MainViewModel.SdrConnectFrequencySmoothingPercent)
            or nameof(MainViewModel.SdrConnectTemporalSmoothingPercent)
            or nameof(MainViewModel.SdrListenAddress)
            or nameof(MainViewModel.SdrUdpPort)
            or nameof(MainViewModel.SdrDataTimeoutMilliseconds)
            or nameof(MainViewModel.SdrViewWidthHz)
            or nameof(MainViewModel.SdrAbsoluteFrequencyScale))
        {
            if (e.PropertyName == nameof(MainViewModel.SdrConnectFftSize))
                _sdr.InvalidateExternalFrames();
            if (e.PropertyName is nameof(MainViewModel.SdrSpectrumEnabled)
                or nameof(MainViewModel.SdrListenAddress)
                or nameof(MainViewModel.SdrUdpPort))
                _sdrAvailabilityStartedTimestamp = Stopwatch.GetTimestamp();
            UpdateSdrConfiguration();
            UpdateSdrDataAlert();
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
        if (e.PropertyName == nameof(MainViewModel.PinOsdShortcut))
            EncoderKeyboardStateTracker.ConfigurePinOsdShortcut(_model.PinOsdShortcut);
        if (e.PropertyName == nameof(MainViewModel.CancelFramesShortcut))
            EncoderKeyboardStateTracker.ConfigureCancelFramesShortcut(_model.CancelFramesShortcut);
        if (e.PropertyName == nameof(MainViewModel.SendCallsignShortcut))
            EncoderKeyboardStateTracker.ConfigureSendCallsignShortcut(_model.SendCallsignShortcut);
        if (e.PropertyName == nameof(MainViewModel.RemovePinnedFrequencyShortcut))
            EncoderKeyboardStateTracker.ConfigureRemovePinnedFrequencyShortcut(_model.RemovePinnedFrequencyShortcut);
        if (e.PropertyName == nameof(MainViewModel.HudPinShortcut))
            EncoderKeyboardStateTracker.ConfigureHudPinShortcut(_model.HudPinShortcut);

        if (e.PropertyName == nameof(MainViewModel.EncoderOsdEnabled) && !_model.EncoderOsdEnabled)
        {
            HideSsbAdditionalWindows();
            _filterOverrideActive = false;
            _savedContent = null;
            if (_gaming || !_transmitFrameVisible)
                HideWindow();
            HideSmallWindow();
            _lastContent = null;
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
                    }
                }
            }
            if (e.PropertyName == nameof(MainViewModel.AudioInputDeviceId) && _liveAudio != null)
            {
                ConfigureLiveAudio();
                EnqueueRfPresentation();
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
            || _pairedCapture?.Active == true || _liveAudio != null
            ? _model.AudioInputDeviceId
            : null);
    }

    private void UpdateSpectrumGain() =>
        _audio.SetSpectrumGain(
            _model.SpectrumGainMode,
            _model.ManualSpectrumGainDb,
            _model.AutoSpectrumMaxGainDb);

    private void SetSdrLifecycle(SdrLifecycleState state)
    {
        if (_sdrLifecycle == state)
            return;
        _sdrLifecycle = state;
        Trace.TraceInformation($"SDR lifecycle: {state}.");
        SdrStatusChanged?.Invoke();
    }

    private void UpdateSdrLifecycle()
    {
        _sdrSuspensionTimer.Stop();
        if (_model.IsConnected && !_model.IsCatDisconnecting || !_model.SdrSuspendOnCatDisconnect)
        {
            if (_model.IsConnected)
                _sdrHasConnectedRadio = true;
            _sdrDisconnectTimestamp = 0;
            if (SdrSuspended)
            {
                _sdrLifecycleGeneration++;
                SetSdrLifecycle(SdrLifecycleState.Resuming);
                _sdrAvailabilityStartedTimestamp = Stopwatch.GetTimestamp();
                UpdateSdrConfiguration();
                UpdateSsbDetectionConfiguration();
                UpdateSdrDataAlert();
                EnqueueRfPresentation();
            }
            else if (_sdrLifecycle == SdrLifecycleState.SuspensionPending)
                SetSdrLifecycle(SdrLifecycleState.Active);
            return;
        }

        if (_sdrLifecycle == SdrLifecycleState.Rx2Only)
        {
            if (!_model.SdrConnectEnabled || !_model.SdrKeepRx2OnSuspend || !_rx2.Snapshot.Active)
                SuspendSdr();
            return;
        }
        if (SdrSuspended)
            return;
        if (!_sdrHasConnectedRadio)
        {
            SuspendSdr();
            return;
        }
        if (_sdrDisconnectTimestamp == 0)
            _sdrDisconnectTimestamp = Stopwatch.GetTimestamp();
        var remaining = TimeSpan.FromSeconds(_model.SdrSuspensionDelaySeconds)
            - Stopwatch.GetElapsedTime(_sdrDisconnectTimestamp);
        if (remaining > TimeSpan.Zero)
        {
            SetSdrLifecycle(SdrLifecycleState.SuspensionPending);
            _sdrSuspensionTimer.Interval = remaining;
            _sdrSuspensionTimer.Start();
            return;
        }
        if (_model.SdrConnectEnabled && _model.SdrKeepRx2OnSuspend && _rx2.Snapshot.Active)
        {
            EnterRx2Only();
            return;
        }
        SuspendSdr();
    }

    private void OnSdrSuspensionTimer(object? sender, EventArgs e) => UpdateSdrLifecycle();

    private void SuspendSdr()
    {
        var generation = ++_sdrLifecycleGeneration;
        SetSdrLifecycle(SdrLifecycleState.Suspending);
        if (!_model.SdrKeepRx2OnSuspend)
            _rx2.Stop();
        UpdateSdrConfiguration();
        ClearSdrPresentation();
        _ = CompleteSdrSuspensionAsync(generation, _sdrConnect.TransitionTask);
    }

    private void EnterRx2Only()
    {
        _sdrLifecycleGeneration++;
        SetSdrLifecycle(SdrLifecycleState.Rx2Only);
        UpdateSdrConfiguration();
        ClearSdrPresentation();
    }

    private void ClearSdrPresentation()
    {
        _tuningWaterfall.Clear();
        _panoramaWaterfall.Clear();
        _sdrConnectTuningWaterfall.Clear();
        _sdrConnectPanoramaWaterfall.Clear();
        Interlocked.Exchange(ref _waterfallSource, 0);
        StopWaterfallScheduler();
        UpdateSsbDetectionConfiguration();
        UpdateSdrDataAlert();
        EnqueueRfPresentation();
    }

    private async Task CompleteSdrSuspensionAsync(long generation, Task? transition)
    {
        Exception? error = null;
        try
        {
            if (transition is not null)
                await transition.ConfigureAwait(false);
        }
        catch (Exception exception)
        {
            error = exception;
            Trace.TraceError($"Unable to suspend SDR: {exception}");
        }
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && generation == _sdrLifecycleGeneration
                && _sdrLifecycle == SdrLifecycleState.Suspending)
                SetSdrLifecycle(error is null ? SdrLifecycleState.Suspended : SdrLifecycleState.Faulted);
        });
    }

    private void UpdateSdrConfiguration()
    {
        _tuningWaterfall.SetSpeed(_model.SdrConnectEnabled
            ? _model.SdrConnectTuningWaterfallSpeed : _model.TuningOverlayWaterfallSpeed);
        _panoramaWaterfall.SetSpeed(_model.SdrConnectEnabled
            ? _model.SdrConnectPanoramaWaterfallSpeed : _model.BandPanoramaWaterfallSpeed);
        _sdrConnectTuningWaterfall.SetSpeed(_model.SdrConnectTuningWaterfallSpeed);
        _sdrConnectPanoramaWaterfall.SetSpeed(_model.SdrConnectPanoramaWaterfallSpeed);
        _waterfallScheduler?.Notify();
        _sdrConnect.SetSpectrumProcessingEnabled(!SdrSuspended);
        if (_model.SdrConnectEnabled && (!SdrSuspended || _sdrLifecycle == SdrLifecycleState.Rx2Only))
        {
            _sdrConnectStatusTimer.Start();
            _sdr.Configure(new SdrSpectrumSettings(
                false,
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
                _model.SdrAbsoluteFrequencyScale)
            {
                ActiveSource = SdrSuspended ? SdrDataSource.None : SdrDataSource.SdrConnect,
                SdrConnectWaterfall = new SdrConnectWaterfallSettings(_model.SdrConnectAutoCalibration,
                    _model.SdrConnectDynamicRangeDb, _model.SdrConnectGamma,
                    _model.SdrConnectPanoramaWaterfallSpeed, _model.SdrConnectTuningWaterfallSpeed)
                {
                    FrequencySmoothingPercent = _model.SdrConnectFrequencySmoothingPercent,
                    TemporalSmoothingPercent = _model.SdrConnectTemporalSmoothingPercent
                }
            }, _model.WaterfallBrightnessDb);
            _sdrConnect.Configure(new SdrConnectSettings(
                true,
                _model.SdrConnectExecutablePath,
                _model.SdrConnectHost,
                _model.SdrConnectPort,
                _model.SdrConnectAutoStart,
                _model.SdrConnectStopOnExit,
                _model.SdrConnectAutoReconnect,
                _model.SdrDataTimeoutMilliseconds,
                _model.SdrConnectFftSize,
                _model.SdrConnectFftFramesPerSecond,
                _model.SdrConnectRx2AudioDeviceId,
                _model.SdrConnectRx2VolumePercent));
            SyncSdrConnectFrequency();
        }

        else
        {
            _sdrConnectStatusTimer.Stop();
            _sdrConnect.Configure(new SdrConnectSettings(false,
                _model.SdrConnectExecutablePath,
                _model.SdrConnectHost,
                _model.SdrConnectPort,
                _model.SdrConnectAutoStart,
                _model.SdrConnectStopOnExit,
                _model.SdrConnectAutoReconnect,
                _model.SdrDataTimeoutMilliseconds,
                _model.SdrConnectFftSize,
                _model.SdrConnectFftFramesPerSecond), SdrSuspended ? _model.SdrReleaseConnectOnSuspend : null);
        _sdr.Configure(new SdrSpectrumSettings(
            _model.SdrSpectrumEnabled && !SdrSuspended,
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
            _model.SdrAbsoluteFrequencyScale)
        {
            ActiveSource = _model.SdrSpectrumEnabled && !SdrSuspended ? SdrDataSource.SdRuno : SdrDataSource.None
        }, _model.WaterfallBrightnessDb);
        }
        UpdateRx2SourceState();
    }

    private void UpdateRx2SourceState()
    {
        _rx2.SetAudioSettings(_model.SdrConnectRx2AudioDeviceId,
            _model.SdrConnectRx2VolumePercent / 100d);
        _rx2.UpdateSourceState(_model.SdrConnectEnabled,
            _sdrConnect.IsConnected && (_sdrLifecycle == SdrLifecycleState.Rx2Only
                ? _sdrConnect.HasCurrentIqData : _sdrConnect.HasCurrentData),
            _sdrConnect.Started, _model.IsTransmitting,
            _sdrConnect.CenterFrequencyHz, _sdrConnect.SampleRateHz);
    }

    private void OnSdrConnectIqSamples(byte[] payload, int offset, int count,
        long centerFrequencyHz, uint sampleRateHz) =>
        _rx2.SubmitIq(payload.AsSpan(offset, count), centerFrequencyHz, sampleRateHz);

    private void OnRx2TuneRequested(long frequencyHz)
    {
        if (_disposed || !_model.SdrConnectEnabled || _model.IsTransmitting
            || SdrConnectBandPlan.Find(_model.ActiveSdrBand) is not { } band)
            return;
        _rx2BandAtStart = _model.ActiveSdrBand;
        _rx2.Start(frequencyHz, band.DefaultMode, _model.SdrConnectRx2AudioDeviceId,
            _model.SdrConnectRx2VolumePercent / 100d);
    }

    private void OnRx2StopRequested() => _rx2.Stop();

    private void OnSdrConnectRx2AudioOutputsRefreshed() => _rx2.RefreshAudioOutput();

    private void OnSdrConnectAudioStateChanged() => Dispatcher.UIThread.Post(() =>
    {
        if (!_disposed)
            _model.UpdateSdrConnectAudioState(_sdrConnect.AudioMute, _sdrConnect.AudioVolumePercent);
    });

    private void OnSdrConnectRx2StateChanged()
    {
        if (_disposed)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
                return;
            UpdateSdrLifecycle();
            UpdateHamBandPanorama();
            OnSdrConnectStateChanged();
        });
    }

    private void SyncSdrConnectFrequency()
    {
        if (_model.MainFrequencyHz is int mainFrequencyHz && mainFrequencyHz > 0)
            _sdrConnect.SetVfoFrequency(mainFrequencyHz);
        if (GetSdrConnectDemodulator(_model.MainModeCode) is SdrConnectMode demodulator)
        {
            _lastUnsupportedSdrMainMode = null;
            _sdrConnect.SetDemodulator(demodulator);
        }
        else if (_model.MainModeCode is char mainMode && _lastUnsupportedSdrMainMode != mainMode)
        {
            _lastUnsupportedSdrMainMode = mainMode;
            Trace.TraceWarning($"SDRconnect VFO modulation cannot match unsupported FTX-1 MAIN mode '{mainMode}'.");
        }
        if (_model.GetReceiveFrequencyHz() is not long frequencyHz)
        {
            _sdrConnect.SetAntennaPreset("");
            return;
        }
        _sdrConnect.SetAntennaPreset(_model.GetSdrConnectAntenna(frequencyHz));
        var configuration = _sdrConnectTuningWindow.Update(frequencyHz, _model.SdrViewWidthHz);
        if (_sdrConnectRequestedCenter != configuration.CenterFrequencyHz
            || _sdrConnectRequestedRate != configuration.SampleRateHz)
        {
            _sdrConnectRequestedCenter = configuration.CenterFrequencyHz;
            _sdrConnectRequestedRate = configuration.SampleRateHz;
            _sdr.InvalidateExternalFrames();
        }
        _sdrConnect.SetSampleRate(configuration.SampleRateHz);
        _sdrConnect.SetPanoramaCenter(configuration.CenterFrequencyHz);
    }

    private static SdrConnectMode? GetSdrConnectDemodulator(char? modeCode) => modeCode switch
    {
        '1' => SdrConnectMode.Lsb,
        '2' => SdrConnectMode.Usb,
        _ => null
    };

    private void UpdateSsbDetectionConfiguration()
    {
        var mode = _model.IsConnected ? _model.GetReceiveModeCode() : null;
        SsbMode? sideband = mode switch
        {
            '1' => SsbMode.Lsb,
            '2' => SsbMode.Usb,
            _ => null
        };
        _ssbDetector.Configure(!SdrSuspended && _model.IsAnySdrEnabled && _model.SdrSsbDetectionEnabled,
            sideband, _model.SdrSsbDetectionSensitivity, _model.IsTransmitting,
            _model.SdrDataTimeoutMilliseconds, _model.SsbDetectionStartupDelaySeconds);
        _ssbDetector.ConfigureDetector(CreateSsbDetectorOptions(),
            _model.SdrSsbDiagnosticsEnabled);
        _ssbDetector.ConfigureHarmonics(_model.SsbHarmonicSettings);
        _window?.SetSsbDiagnosticsEnabled(_model.SdrSsbDetectionEnabled && _model.SdrSsbDiagnosticsEnabled);
        _window?.SetSsbDiagnosticLayers(_model.SdrSsbLayers.Layers);
    }

    private SsbDetectorOptions CreateSsbDetectorOptions()
    {
        return new SsbDetectorOptions(
            (SsbAggregationMethod)_model.SdrSsbAggregationIndex,
            _model.SdrSsbHistorySeconds, _model.SdrSsbHoldSeconds,
            _model.SdrSsbMinimumBandwidthHz, _model.SdrSsbMaximumBandwidthHz,
            _model.SdrSsbSmoothingHz, _model.SdrSsbMinimumEdgeProminenceDb,
            _model.SdrSsbRequiredAsymmetryDb, _model.SdrSsbLeakageTolerancePercent,
            _model.SdrSsbCarrierOffsetHz, _model.SdrSsbFrequencyRasterHz,
            (SsbDiagnosticView)_model.SdrSsbDiagnosticViewIndex,
            _model.SdrSsbSuppressionEnabled, _model.SdrSsbMinimumSeparationHz,
            (SsbDirectionalTrackingMode)_model.SdrSsbDirectionalTrackingModeIndex
                is SsbDirectionalTrackingMode.EdgeShape or SsbDirectionalTrackingMode.Both,
            _model.SdrSsbDirectionalTrackingStrength,
            _model.SdrSsbAdjacentEmissionDetectionEnabled, _model.SdrSsbExperimentalSensitivityEnabled,
            _model.SdrSsbLevelExponent, _model.SdrSsbMinimumMatchScore,
            _model.SdrSsbLimitToIaruRegion1SsbRanges)
        {
            DirectionalTrackingMode = (SsbDirectionalTrackingMode)_model.SdrSsbDirectionalTrackingModeIndex,
            DirectionalTrackingEnergyAdaptation = _model.SdrSsbDirectionalTrackingEnergyAdaptation,
            DirectionalTrackingEnergyThresholdDb = _model.SdrSsbDirectionalTrackingEnergyThresholdDb,
            ContinuousNarrowbandRejection = _model.SdrSsbContinuousNarrowbandRejection,
            ContinuousNarrowbandMinimumProminenceDb = _model.SdrSsbNarrowbandMinimumProminenceDb,
            ContinuousNarrowbandMinimumPresencePercent = _model.SdrSsbNarrowbandMinimumPresencePercent,
            ContinuousNarrowbandReleaseSeconds = _model.SdrSsbNarrowbandReleaseSeconds,
            StationaryEmissionRejection = _model.SdrSsbStationaryEmissionRejection,
            StationaryEmissionAlgorithm = (SsbStationaryEmissionAlgorithm)_model.SdrSsbStationaryEmissionAlgorithmIndex,
            StationaryEmissionMaximumSpreadDb = _model.SdrSsbStationaryEmissionMaximumSpreadDb,
            StationaryEmissionMinimumDurationSeconds = _model.SdrSsbStationaryEmissionMinimumDurationSeconds,
            Temporal = SsbSignalDetector.EffectiveTemporalOptions(new SsbTemporalOptions(
                (SsbTemporalMode)_model.SdrSsbTemporalModeIndex,
                _model.SdrSsbTemporalHistorySeconds,
                _model.SdrSsbTemporalWindowMilliseconds,
                _model.SdrSsbTemporalOverlapPercent,
                _model.SdrSsbTemporalSampleRateHz,
                (SsbAggregationMethod)_model.SdrSsbTemporalAggregationIndex,
                _model.SdrSsbTemporalFrequencyToleranceHz,
                _model.SdrSsbTemporalMinimumConfirmations,
                _model.SdrSsbTemporalMinimumConfidence)
                {
                    Resolution = (SsbTemporalResolution)_model.SdrSsbTemporalResolutionIndex,
                    Combination = (SsbDetectionCombination)_model.SdrSsbTemporalCombinationIndex,
                    MatchToleranceHz = _model.SdrSsbTemporalMatchToleranceHz,
                    CombinedCarrier = (SsbCombinedCarrier)_model.SdrSsbTemporalCombinedCarrierIndex
                })
        };
    }

    internal IReadOnlyList<SsbDetection> GetSsbDetections() => _ssbDetector.GetSnapshot();

    internal SsbDetection? FindNearestSsbDetection(long frequencyHz) =>
        _ssbDetector.FindNearest(frequencyHz);

    private SsbAcquisitionSettings CreateSsbAcquisitionSettings() => new(
        _model.SsbAcquisitionShowOsd,
        _model.SsbAcquisitionOutputFolder,
        _model.SsbAcquisitionStartAutomatically,
        _model.SsbAcquisitionMaximumSessionMinutes,
        _model.SsbAcquisitionMaximumSessionGigabytes,
        _model.SsbAcquisitionBeforeEventSeconds,
        _model.SsbAcquisitionAfterEventSeconds,
        _model.SsbAcquisitionCompressData,
        _model.SsbAcquisitionNewBasicDetections,
        _model.SsbAcquisitionContextualDetections,
        _model.SsbAcquisitionTemporalDetections,
        _model.SsbAcquisitionClassifierDisagreements,
        _model.SsbAcquisitionNearAcceptanceThreshold,
        _model.SsbAcquisitionNmsConflicts,
        _model.SsbAcquisitionStabilizationBlocks,
        _model.SsbAcquisitionRelocations,
        _model.SsbAcquisitionCandidateClusters,
        _model.SsbAcquisitionRandomSpectrumSamples);

    private void OnSsbAcquisitionStartRequested()
    {
        if (_disposed)
            return;
        string? error = null;
        if (!_model.IsAnySdrEnabled)
            error = "Integracja SDR jest wyłączona.";
        else if (!_model.SdrSsbDetectionEnabled)
            error = "Detektor SSB jest wyłączony.";
        else if (_model.IsTransmitting)
            error = "Akwizycja nie może rozpocząć się podczas TX.";
        else if (_model.GetReceiveModeCode() is not ('1' or '2'))
            error = "Wybierz tryb USB lub LSB.";
        else if (!_sdr.TryGetCurrentPresentation(out var frame, out _) || frame is not { FrequencyTrusted: true })
            error = "Brak aktualnych wiarygodnych danych SDR.";

        if (error is not null)
        {
            _ssbAcquisition.ReportStartError(error);
            return;
        }

        _ = _ssbAcquisition.StartAsync(CreateSsbAcquisitionSettings());
    }

    private void OnSsbAcquisitionStopRequested()
    {
        if (_disposed)
            return;
        _ = _ssbAcquisition.StopAsync();
    }

    private void OnSsbAcquisitionExportRequested(string path)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                // Export is implemented for a completed session directory selected by caller.
                var folder = _model.SsbAcquisitionOutputFolder;
                if (string.IsNullOrWhiteSpace(folder))
                    return;
                var session = Directory.GetDirectories(folder, "SSB-Session-*",
                    SearchOption.TopDirectoryOnly).OrderByDescending(Directory.GetLastWriteTimeUtc).FirstOrDefault();
                if (session is not null)
                    await SsbAcquisitionService.ExportZipAsync(session, path).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
                or ArgumentException or System.Security.SecurityException)
            {
                Trace.TraceError($"SSB acquisition export failed: {exception}");
            }
        });
    }

    private void OnSsbAcquisitionStatsChanged(SsbAcquisitionStats stats)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
                return;
            var current = _ssbAcquisition.GetStats();
            if (stats.SessionId != current.SessionId || stats.Revision != current.Revision)
            {
                Trace.TraceInformation(
                    $"SSB-ACQ UI ignored stale callback: callbackSession={stats.SessionId ?? "-"} "
                    + $"callbackRevision={stats.Revision}; currentSession={current.SessionId ?? "-"} "
                    + $"currentRevision={current.Revision}.");
            }
            ApplySsbAcquisitionSnapshot(current);
        });
    }

    private void OnSsbAcquisitionPresentationTimer(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            _ssbAcquisitionPresentationTimer.Stop();
            return;
        }
        ApplySsbAcquisitionSnapshot(_ssbAcquisition.GetStats());
    }

    private void ApplySsbAcquisitionSnapshot(SsbAcquisitionStats snapshot)
    {
        if (snapshot.Revision < _lastAppliedSsbAcquisitionRevision)
        {
            Trace.TraceInformation(
                $"SSB-ACQ UI rejected out-of-order snapshot: session={snapshot.SessionId ?? "-"} "
                + $"revision={snapshot.Revision}; appliedRevision={_lastAppliedSsbAcquisitionRevision}.");
            snapshot = _ssbAcquisition.GetStats();
        }
        _lastAppliedSsbAcquisitionRevision = Math.Max(_lastAppliedSsbAcquisitionRevision, snapshot.Revision);

        _model.SsbAcquisitionStatus = snapshot.Status switch
        {
            SsbAcquisitionStatus.Standby => "Gotowy",
            SsbAcquisitionStatus.Starting => "Rozpoczynanie",
            SsbAcquisitionStatus.Recording => "Aktywna rejestracja",
            SsbAcquisitionStatus.Finalizing => "Finalizowanie",
            SsbAcquisitionStatus.Error => "Błąd",
            _ => "Błąd"
        };
        _model.SsbAcquisitionStatusDetail = snapshot.StatusDetail;
        _model.SsbAcquisitionActive = snapshot.Status == SsbAcquisitionStatus.Recording;
        _model.SsbAcquisitionCanStart = snapshot.Status is SsbAcquisitionStatus.Standby or SsbAcquisitionStatus.Error;
        _model.SsbAcquisitionCanStop = snapshot.Status is SsbAcquisitionStatus.Starting or SsbAcquisitionStatus.Recording;
        _model.SsbAcquisitionDuration = FormatAcquisitionDuration(snapshot.Duration);
        _model.SsbAcquisitionRecordedSize = FormatAcquisitionBytes(snapshot.RecordedBytes);
        _model.SsbAcquisitionFftFrames = snapshot.FftFrameCount;
        _model.SsbAcquisitionAutomaticEvents = snapshot.AutomaticEventCount;
        _model.SsbAcquisitionOperatorAnnotations = snapshot.OperatorAnnotationCount;
        _model.SsbAcquisitionLostFrames = snapshot.LostFftFrames;
        _model.SsbAcquisitionSkippedSnapshots = snapshot.SkippedDiagnosticSnapshots;
        _model.SsbAcquisitionWriteErrors = snapshot.WriteErrors;
        _model.SsbAcquisitionAvailableSpace = snapshot.AvailableBytes > 0
            ? FormatAcquisitionBytes(snapshot.AvailableBytes) : "—";

        if (snapshot.Status is SsbAcquisitionStatus.Recording or SsbAcquisitionStatus.Finalizing)
            _ssbAcquisitionPresentationTimer.Start();
        else
            _ssbAcquisitionPresentationTimer.Stop();

        UpdateSsbAcquisitionWindowContent(snapshot);
    }

    private static string FormatAcquisitionDuration(TimeSpan duration) =>
        $"{(int)duration.TotalHours:D2}:{duration.Minutes:D2}:{duration.Seconds:D2}";

    private void OnSsbAcquisitionAnnotationWritten(string kind)
    {
        var window = _ssbAcquisitionWindow;
        if (window is null)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && ReferenceEquals(_ssbAcquisitionWindow, window))
                window.ShowAnnotationFeedback(kind, saved: true);
        });
    }

    private static string FormatAcquisitionBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)Math.Max(0, bytes);
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }
        return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[unit];
    }

    private void OnSdrDetectionFrame(FtxSpectrumFrame frame)
    {
        if (frame.FrequencyTrusted)
        {
            var received = Stopwatch.GetTimestamp();
            var levels = _sdr.Levels;
            var intensities = levels.IsSdrConnect ? levels.GetIntensitySnapshot() : null;
            var source = levels.IsSdrConnect ? 2 : 1;
            var previous = Interlocked.Exchange(ref _waterfallSource, source);
            if (previous != 0 && previous != source)
            {
                _tuningWaterfall.Clear();
                _panoramaWaterfall.Clear();
                _sdrConnectTuningWaterfall.Clear();
                _sdrConnectPanoramaWaterfall.Clear();
            }
            if (intensities is not null)
            {
                var rate = _model.SdrConnectFftFramesPerSecond;
                var timeout = _model.SdrDataTimeoutMilliseconds;
                var tuningStarted = _sdrConnectTuningWaterfall.Add(frame, received, intensities, rate, timeout);
                var panoramaStarted = _sdrConnectPanoramaWaterfall.Add(frame, received, intensities, rate, timeout);
                var consumers = Volatile.Read(ref _waterfallVisibleConsumers);
                if ((consumers & 1) == 0)
                    _sdrConnectTuningWaterfall.Advance(received);
                if ((consumers & 2) == 0)
                    _sdrConnectPanoramaWaterfall.Advance(received);
                if (consumers != 0 && (tuningStarted || panoramaStarted))
                    Volatile.Read(ref _waterfallScheduler)?.Notify();
            }
            else
            {
                _tuningWaterfall.Add(frame, received);
                _panoramaWaterfall.Add(frame, received);
            }
        }

        var identity = _ssbFrameIdentityTracker.Observe(frame);
        _ssbAcquisition.ObserveIdentified(frame, _model.IsTransmitting, identity);
        var now = Stopwatch.GetTimestamp();
        if (!_sdr.Levels.IsSdrConnect || !frame.FrequencyTrusted
            || frame.StreamId != _lastSdrConnectDetectorStream || _nextSdrConnectDetectorFrame == 0
            || now >= _nextSdrConnectDetectorFrame)
        {
            _ssbDetector.SubmitIdentified(frame, identity, DateTime.UtcNow, fromSdrConnect: _sdr.Levels.IsSdrConnect);
            if (_sdr.Levels.IsSdrConnect)
            {
                var interval = Stopwatch.Frequency / 25d;
                _nextSdrConnectDetectorFrame = !frame.FrequencyTrusted ? 0
                    : frame.StreamId != _lastSdrConnectDetectorStream || _nextSdrConnectDetectorFrame == 0
                        ? now + interval : Math.Max(_nextSdrConnectDetectorFrame + interval, now);
                _lastSdrConnectDetectorStream = frame.StreamId;
            }
        }
        if (_model.SsbAcquisitionStartAutomatically
            && _ssbAcquisition.Status == SsbAcquisitionStatus.Standby
            && _ssbAcquisition.GetStats().SessionId is null)
            OnSsbAcquisitionStartRequested();
        if (!frame.FrequencyTrusted)
            EnqueueRfPresentation();
    }

    private void OnSdrConnectFrame(FtxSpectrumFrame frame) =>
        _sdr.AcceptFrame(frame, SdrDataSource.SdrConnect);

    private void OnSsbAnalysisCompleted(SsbDetectionAnalysisSnapshot snapshot)
    {
        _ssbAcquisition.TryRecordAnalysis(snapshot);
        EnqueueRfPresentation();
    }

    private void UpdateSsbRecordingRadioState()
    {
        var modeCode = _model.IsConnected ? _model.GetReceiveModeCode() : null;
        var mode = modeCode switch { '1' => "LSB", '2' => "USB", var code => code?.ToString() };
        _ssbRecorder.UpdateRadio(new SsbRecordingRadioState(mode, _model.GetReceiveFrequencyHz(),
            _model.SdrSsbDetectionEnabled, _model.SdrSsbDetectionSensitivity,
            CreateSsbDetectorOptions(),
            _model.SdrSsbDiagnosticsEnabled, _model.SdrDataTimeoutMilliseconds));
    }

    private void OnSsbCaptureRequested(string path)
    {
        if (!_model.IsAnySdrEnabled)
        {
            _model.SetSsbCaptureStatus("Nie można zapisać widma: integracja SDR jest wyłączona.");
            return;
        }
        _model.SetSsbCaptureStatus(_ssbRecorder.Start(path)
            ? "Trwa 15-sekundowy zapis widma."
            : "Nie można zapisać widma: zapis jest już aktywny.");
    }

    private void OnSsbDiagnosticFreezeRequested()
    {
        if (_model.SdrSsbDiagnosticFrozen)
        {
            _window?.ResumeSsbDiagnostics();
            _model.SdrSsbDiagnosticFrozen = false;
            EnqueueRfPresentation();
        }
        else if (_window?.FreezeSsbDiagnostics() == true)
            _model.SdrSsbDiagnosticFrozen = true;
        else
            _model.SetSsbCaptureStatus(LanguageService.IsEnglish
                ? "No diagnostic snapshot. Enable SSB diagnostics and wait for an analysis."
                : "Brak migawki diagnostycznej. Włącz diagnostykę SSB i poczekaj na analizę.");
    }

    private async void OnSsbSnapshotExportRequested(string path)
    {
        var snapshot = _window?.GetSsbDiagnosticSnapshot();
        if (snapshot is null)
        {
            _model.SetSsbCaptureStatus(LanguageService.IsEnglish
                ? "No diagnostic snapshot to export." : "Brak migawki diagnostycznej do eksportu.");
            return;
        }
        try
        {
            await System.Threading.Tasks.Task.Run(() => SsbDiagnosticExport.SaveAsync(path, snapshot));
            _model.SetSsbCaptureStatus(LanguageService.IsEnglish ? "Diagnostic snapshot exported." : "Wyeksportowano migawkę diagnostyczną.");
        }
        catch (Exception exception) when (exception is System.IO.IOException or UnauthorizedAccessException
            or System.Text.Json.JsonException or NotSupportedException or ArgumentException or System.Security.SecurityException)
        {
            Trace.TraceError($"SSB diagnostic snapshot export failed: {exception}");
            _model.SetSsbCaptureStatus((LanguageService.IsEnglish ? "Snapshot export failed: " : "Błąd eksportu migawki: ") + exception.Message);
        }
    }

    private void OnSsbCaptureStatusChanged(string status) =>
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                _model.SetSsbCaptureStatus(status);
        });

    private void OnSdrConnectStateChanged()
    {
        if (_disposed)
            return;
        Dispatcher.UIThread.Post(() =>
        {
            if (_disposed)
                return;
            if (SdrSuspended)
            {
                if (_sdrLifecycle == SdrLifecycleState.Rx2Only)
                    UpdateRx2SourceState();
                _model.SdrConnectStatus = _sdrLifecycle == SdrLifecycleState.Rx2Only
                    ? (LanguageService.IsEnglish ? "RX2 only" : "Tylko RX2")
                    : (LanguageService.IsEnglish ? "SDR acquisition suspended" : "Akwizycja SDR wstrzymana");
                SdrStatusChanged?.Invoke();
                return;
            }
            _model.UpdateSdrConnectAntennas(_sdrConnect.ValidAntennas);
            UpdateRx2SourceState();
            var english = LanguageService.IsEnglish;
            var status = _sdrConnect.StartingProcess
                ? (english ? "Starting SDRconnect" : "Uruchamianie SDRconnect")
                : !_sdrConnect.IsConnected
                ? string.IsNullOrWhiteSpace(_sdrConnect.LastError)
                    ? (english ? "Waiting for WebSocket" : "Oczekiwanie na WebSocket")
                    : (english ? "Communication error: " : "Błąd komunikacji: ") + _sdrConnect.LastError
                : !_sdrConnect.DeviceSelected
                    ? (english ? "WebSocket connected; selecting device" : "WebSocket połączony; wybieranie urządzenia")
                    : !_sdrConnect.Started
                        ? (english ? "Starting receiver" : "Uruchamianie odbiornika")
                        : _sdrConnect.HasCurrentData && _sdr.HasCurrentValidData(out _)
                            ? (english ? "Receiving SDR data" : "Odbieranie danych SDR")
                            : _sdrConnect.FrameCount == 0
                                ? (english ? "Waiting for spectrum" : "Oczekiwanie na dane widma")
                                : (english ? "No current SDR data" : "Brak aktualnych danych SDR");
            var details = _sdrConnect.BinCount > 0
                ? FormattableString.Invariant(
                    $" • {_sdrConnect.BinCount} bins • {_sdrConnect.CenterFrequencyHz - _sdrConnect.SampleRateHz / 2d:F0}–{_sdrConnect.CenterFrequencyHz + _sdrConnect.SampleRateHz / 2d:F0} Hz • {_sdrConnect.SampleRateHz / (double)_sdrConnect.BinCount:F1} Hz/bin • {_sdrConnect.FrameRate:F1} FPS • {_sdrConnect.FrameAgeSeconds:F1} s")
                : "";
            var rx2 = _rx2.Snapshot;
            var rx2Mode = rx2.Mode == SdrConnectMode.Lsb ? "LSB" : "USB";
            var rx2State = !rx2.Active ? (english ? "off" : "wyłączony")
                : rx2.MuteReason switch
                {
                    SdrConnectRx2MuteReason.None => (english ? "active" : "aktywny"),
                    SdrConnectRx2MuteReason.OutsideIqRange => (english ? "outside IQ range" : "poza zakresem IQ"),
                    SdrConnectRx2MuteReason.Transmitting => (english ? "muted on TX" : "wyciszony podczas TX"),
                    SdrConnectRx2MuteReason.Disconnected => (english ? "disconnected" : "brak połączenia"),
                    SdrConnectRx2MuteReason.AudioDeviceUnavailable => (english ? "audio device unavailable" : "urządzenie audio niedostępne"),
                    _ => (english ? "waiting for IQ" : "oczekiwanie na IQ")
                };
            var rx2Diagnostic = string.Format(CultureInfo.InvariantCulture,
                " • RX2 {0}: {1} Hz {2}; offset {3} Hz; IQ {4} Hz to audio {5} Hz; device '{6}'; "
                + "buffer {7:F1} ms; underruns/overruns {8}/{9}",
                rx2State, rx2.FrequencyHz, rx2Mode, rx2.FrequencyHz - rx2.CenterFrequencyHz,
                rx2.InputSampleRateHz, rx2.OutputSampleRateHz, rx2.DeviceName,
                rx2.BufferedSamples * 1000d / SdrConnectRx2Receiver.OutputSampleRateHz,
                rx2.Underruns, rx2.Overruns);
            _model.SdrConnectStatus = $"{status} • {_sdrConnect.ActiveDevice} • API {_sdrConnect.ApiVersion}{details} • "
                + (english ? "rejected: " : "odrzucone: ") + _sdrConnect.RejectedFrames
                + (english ? " • noise: " : " • szum: ")
                + (_sdr.Levels.NoiseDb is double noise ? $"{noise:F1} dB" : "—")
                + (english ? " • black: " : " • czerń: ") + $"{_sdr.Levels.MinimumDb:F1} dB"
                + (english ? " • range: " : " • zakres: ") + $"{_sdr.Levels.DynamicRangeDb} dB"
                + (english ? " • FFT target/actual: " : " • FFT zadane/rzeczywiste: ")
                + $"{_model.SdrConnectFftFramesPerSecond}/{_sdrConnect.FftCalculationsPerSecond:F1} FPS"
                + (english ? " • IQ packets/s, samples/s: " : " • IQ pakiety/s, próbki/s: ")
                + $"{_sdrConnect.IqPacketsPerSecond:F1}, {_sdrConnect.IqSamplesPerSecond:F0}"
                + (english ? " • published: " : " • publikacje: ") + $"{_sdrConnect.FrameRate:F1} FPS"
                + (english ? " • waterfall panorama/tuning: " : " • wodospady panorama/strojenie: ")
                + $"{(_model.SdrConnectEnabled ? _sdrConnectPanoramaWaterfall.RecentLinesPerSecond : _panoramaWaterfall.RecentLinesPerSecond):F1}/"
                + $"{(_model.SdrConnectEnabled ? _sdrConnectTuningWaterfall.RecentLinesPerSecond : _tuningWaterfall.RecentLinesPerSecond):F1} FPS"
                + (english ? " • FFT/render panorama/tuning: " : " • FFT/render panorama/strojenie: ")
                + $"{_sdrConnect.FftCalculationMilliseconds:F1}/{_panoramaWindow?.LastRenderMilliseconds ?? 0:F1}/{_window?.RfWaterfallRenderMilliseconds ?? 0:F1} ms"
                + (english ? " • estimated FFT duty: " : " • szac. obciążenie FFT: ")
                + $"{_sdrConnect.FftCalculationMilliseconds * _sdrConnect.FrameRate / 10:F1}%"
                + (english ? " • FFT windows skipped/UI coalesced: " : " • pominięte okna FFT/scalone UI: ")
                + $"{_sdrConnect.SkippedFftWindows}/{Interlocked.Read(ref _coalescedRfUpdates)}"
                + (english ? " • IQ buffer/IQ-to-FFT/UI delay: " : " • opóźnienie bufora IQ/IQ-FFT/UI: ")
                + $"{_sdrConnect.IqBufferLagMilliseconds:F1}/{_sdrConnect.IqToFftMilliseconds:F1}/{_rfDispatcherDelayMs:F1} ms";
            _model.SdrConnectStatus += rx2Diagnostic;
            if (!string.IsNullOrEmpty(_sdrConnect.AntennaError))
                _model.SdrConnectStatus += english
                    ? $" • SDRconnect antenna '{_sdrConnect.AntennaError}' is unavailable"
                    : $" • Antena SDRconnect „{_sdrConnect.AntennaError}” jest niedostępna";
            SdrStatusChanged?.Invoke();
        });
    }

    private void OnSdrConnectStatusTimer(object? sender, EventArgs e) => OnSdrConnectStateChanged();

    private void OnSdrStateChanged()
    {
        if (_disposed) return;
        if (_sdrLifecycle == SdrLifecycleState.Resuming && _sdr.HasCurrentValidData(out _))
            Dispatcher.UIThread.Post(() =>
            {
                if (!_disposed && _sdrLifecycle == SdrLifecycleState.Resuming
                    && _sdr.HasCurrentValidData(out _))
                    SetSdrLifecycle(SdrLifecycleState.Active);
            });
        SdrStatusChanged?.Invoke();
        EnqueueRfPresentation();
        var hasCurrentFrame = _sdr.TryGetCurrentPresentation(out var frame, out _, out var receivedTimestamp,
            out var levels, out var intensity);
        if (!hasCurrentFrame && _model.SdrConnectEnabled && levels.IsSdrConnect)
            levels.ResetVisualSmoothing();
        lock (_pendingHdmiWaterfallGate)
        {
            if (_disposed)
                return;
            _pendingHdmiWaterfallFrame = hasCurrentFrame ? frame : null;
            _pendingHdmiWaterfallTimestamp = hasCurrentFrame ? receivedTimestamp : 0;
            _pendingHdmiWaterfallLevels = levels;
            _pendingHdmiWaterfallIntensity = hasCurrentFrame ? intensity : null;
            if (_hdmiWaterfallDispatchPending)
                return;
            _hdmiWaterfallDispatchPending = true;
        }
        Dispatcher.UIThread.Post(FlushPendingHdmiWaterfallFrame);
    }

    internal SdrDataStatus GetSdrDataStatus()
    {
        var hasCurrentData = _sdr.HasCurrentValidData(out var dataAgeMilliseconds);
        return new(_model.IsAnySdrEnabled, _model.SdrConnectEnabled ? _sdrConnect.IsConnected : _sdr.IsListening, hasCurrentData,
            dataAgeMilliseconds != long.MaxValue, dataAgeMilliseconds,
            (long)_sdr.GetTimeWithoutValidData().TotalMilliseconds,
            _model.SdrConnectEnabled ? _sdrConnect.LastError : _sdr.LastError,
            _model.SdrConnectEnabled && (_sdrConnect.StartingProcess
                || (_sdrConnect.IsConnected && _sdrConnect.FrameCount == 0)), _sdrLifecycle);
    }

    private void FlushPendingHdmiWaterfallFrame()
    {
        FtxSpectrumFrame? frame;
        long receivedTimestamp;
        SdrWaterfallLevels? levels;
        byte[]? intensity;
        lock (_pendingHdmiWaterfallGate)
        {
            _hdmiWaterfallDispatchPending = false;
            frame = _pendingHdmiWaterfallFrame;
            receivedTimestamp = _pendingHdmiWaterfallTimestamp;
            levels = _pendingHdmiWaterfallLevels;
            intensity = _pendingHdmiWaterfallIntensity;
            _pendingHdmiWaterfallFrame = null;
            _pendingHdmiWaterfallTimestamp = 0;
            _pendingHdmiWaterfallLevels = null;
            _pendingHdmiWaterfallIntensity = null;
        }
        if (!_disposed && levels is not null)
        {
            _model.SubmitExternalWaterfallFrame(frame, levels, receivedTimestamp, intensity);
            if (_model.SdrDataAlertActive)
                UpdateSdrDataAlert();
        }
    }

    private void UpdateSdrDataAlert()
    {
        _sdrDataAlertTimer.Stop();
        if (!_model.IsAnySdrEnabled || SdrSuspended)
        {
            _model.SetSdrDataAlert(false);
            SyncSsbAcquisitionWindowVisibility();
            return;
        }

        var remaining = SdrDataAlertTimeout - _sdr.GetTimeWithoutValidData();
        _model.SetSdrDataAlert(remaining <= TimeSpan.Zero);
        SyncSsbAcquisitionWindowVisibility();
        if (remaining > TimeSpan.Zero)
        {
            _sdrDataAlertTimer.Interval = remaining;
            _sdrDataAlertTimer.Start();
        }
    }

    private void OnSdrDataAlertTimer(object? sender, EventArgs e) => UpdateSdrDataAlert();

    private void SetRfVisible(bool visible, string? hideReason, bool prepareGeometry)
    {
        if (_window is not null)
        {
            if (prepareGeometry)
                _window.PrepareRfSpectrumVisible(visible);
            else
                _window.SetRfSpectrumVisible(visible);
        }
        if (_rfSpectrumVisible == visible)
        {
            if (!visible && !string.IsNullOrEmpty(hideReason))
                _rfLastHideReason = hideReason;
            return;
        }
        _rfSpectrumVisible = visible;
        UpdateWaterfallConsumers();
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
        var temporal = _ssbDetector.GetTemporalStatistics();
        var narrowbandMasks = temporal?.NarrowbandMasks.OrderBy(mask => mask.FrequencyHz).ToArray()
            ?? Array.Empty<SsbNarrowbandMask>();
        _model.SdrSsbNarrowbandCount = narrowbandMasks.Length;
        _model.SdrSsbNarrowbandStatisticsText = narrowbandMasks.Length > 0
            ? string.Join("\n", narrowbandMasks.Select(mask => LanguageService.IsEnglish
                ? $"{mask.FrequencyHz:F0} Hz; width {mask.WidthHz:F0} Hz; presence {mask.Presence:P0}; mask {mask.StartHz:F0}–{mask.EndHz:F0} Hz"
                : $"{mask.FrequencyHz:F0} Hz; szerokość {mask.WidthHz:F0} Hz; obecność {mask.Presence:P0}; maska {mask.StartHz:F0}–{mask.EndHz:F0} Hz"))
            : "—";
        if (temporal is not null)
        _model.SdrSsbTemporalStatisticsText = LanguageService.IsEnglish
            ? $"FFT received/stored: {temporal.ReceivedFrames}/{temporal.StoredFrames}; input/history: {temporal.ObservedInputRateHz:F1}/{temporal.ObservedHistoryRateHz:F1} Hz\n"
                + $"Windows analyzed/skipped: {temporal.AnalyzedWindows}/{temporal.SkippedWindows} "
                + $"({temporal.AnalyzedWindowsPerSecond:F1}/s; samples/coverage/backlog: {temporal.InsufficientSamplesWindows}/{temporal.InsufficientCoverageWindows}/{temporal.BacklogWindows})\n"
                + $"Non-maxima: {temporal.LocalMaximumRejections}; observations potential/admitted: {temporal.PotentialObservations}/{temporal.AdmittedObservations}; "
                + $"rejections: {string.Join(", ", temporal.ObservationRejections.Select(item => $"{LanguageService.TemporalRejectionLabel(item.Key)}={item.Value}"))}\n"
                + $"Groups active/confirmed/confident: {temporal.ActiveGroups}/{temporal.ConfirmedGroups}/{temporal.ConfidentGroups}; "
                + $"unconfirmed/low confidence/conflicts/detections: {temporal.UnconfirmedGroups}/{temporal.LowConfidenceGroups}/{temporal.Conflicts}/{temporal.AdditionalDetections}\n"
                + $"Base mean/max: {temporal.AverageBaseAnalysisMilliseconds:F1}/{temporal.MaximumBaseAnalysisMilliseconds:F1} ms ({temporal.BaseAnalysesPerSecond:F1}/s); "
                + $"legacy queue wait mean/max: {temporal.AverageFrameWaitMilliseconds:F1}/{temporal.MaximumFrameWaitMilliseconds:F1} ms\n"
                + $"Temporal queue current/max: {temporal.TemporalQueueLength}/{temporal.MaximumTemporalQueueLength}; "
                + $"overload drops/stale results: {temporal.TemporalOverloadFrames}/{temporal.StaleResults}\n"
                + $"Base queue current/max: {temporal.BaseQueueLength}/{temporal.MaximumBaseQueueLength}; overload drops: {temporal.BaseOverloadFrames}; "
                + $"wait mean/max: {temporal.AverageBaseFrameWaitMilliseconds:F1}/{temporal.MaximumBaseFrameWaitMilliseconds:F1} ms\n"
                + $"Temporal queue wait mean/max: {temporal.AverageTemporalFrameWaitMilliseconds:F1}/{temporal.MaximumTemporalFrameWaitMilliseconds:F1} ms\n"
                + $"Window mean/max: {temporal.AverageAnalysisMilliseconds:F1}/{temporal.MaximumAnalysisMilliseconds:F1} ms; "
                + $"mean allocation: {temporal.AverageAllocatedBytes} B"
            : $"Ramki FFT odebrane/zapisane: {temporal.ReceivedFrames}/{temporal.StoredFrames}; wejście/historia: {temporal.ObservedInputRateHz:F1}/{temporal.ObservedHistoryRateHz:F1} Hz\n"
                + $"Podokna przeanalizowane/pominięte: {temporal.AnalyzedWindows}/{temporal.SkippedWindows} "
                + $"({temporal.AnalyzedWindowsPerSecond:F1}/s; próbki/pokrycie/zaległości: {temporal.InsufficientSamplesWindows}/{temporal.InsufficientCoverageWindows}/{temporal.BacklogWindows})\n"
                + $"Odrzucone niestanowiące maksimów: {temporal.LocalMaximumRejections}; obserwacje potencjalne/przyjęte: {temporal.PotentialObservations}/{temporal.AdmittedObservations}; "
                + $"odrzucenia: {string.Join(", ", temporal.ObservationRejections.Select(item => $"{LanguageService.TemporalRejectionLabel(item.Key)}={item.Value}"))}\n"
                + $"Grupy aktywne/potwierdzone/pewne: {temporal.ActiveGroups}/{temporal.ConfirmedGroups}/{temporal.ConfidentGroups}; "
                + $"bez potwierdzeń/niska pewność/konflikty/detekcje: {temporal.UnconfirmedGroups}/{temporal.LowConfidenceGroups}/{temporal.Conflicts}/{temporal.AdditionalDetections}\n"
                + $"Detekcja podstawowa średnia/maks.: {temporal.AverageBaseAnalysisMilliseconds:F1}/{temporal.MaximumBaseAnalysisMilliseconds:F1} ms ({temporal.BaseAnalysesPerSecond:F1}/s); "
                + $"dotychczasowe oczekiwanie średnie/maks.: {temporal.AverageFrameWaitMilliseconds:F1}/{temporal.MaximumFrameWaitMilliseconds:F1} ms\n"
                + $"Kolejka temporalna aktualna/maks.: {temporal.TemporalQueueLength}/{temporal.MaximumTemporalQueueLength}; "
                + $"utracone przez przeciążenie/nieaktualne wyniki: {temporal.TemporalOverloadFrames}/{temporal.StaleResults}\n"
                + $"Kolejka podstawowa aktualna/maks.: {temporal.BaseQueueLength}/{temporal.MaximumBaseQueueLength}; utracone przez przeciążenie: {temporal.BaseOverloadFrames}; "
                + $"oczekiwanie średnie/maks.: {temporal.AverageBaseFrameWaitMilliseconds:F1}/{temporal.MaximumBaseFrameWaitMilliseconds:F1} ms\n"
                + $"Oczekiwanie w kolejce temporalnej średnie/maks.: {temporal.AverageTemporalFrameWaitMilliseconds:F1}/{temporal.MaximumTemporalFrameWaitMilliseconds:F1} ms\n"
                + $"Czas podokna średni/maks.: {temporal.AverageAnalysisMilliseconds:F1}/{temporal.MaximumAnalysisMilliseconds:F1} ms; "
                + $"średnia alokacja: {temporal.AverageAllocatedBytes} B";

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
            var packetMin = frame.LowerEdgeHz;
            var packetMax = frame.UpperEdgeHz;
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
            if (_disposed)
                return;
            if (_rfDispatchPending)
            {
                Interlocked.Increment(ref _coalescedRfUpdates);
                return;
            }
            _rfDispatchPending = true;
            if (SdrTimingDiagnostics.Enabled || _sdr.Levels.IsSdrConnect)
            {
                _rfDispatchQueued = Stopwatch.GetTimestamp();
                if (SdrTimingDiagnostics.Enabled)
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
            if (_rfDispatchQueued != 0)
            {
                _rfDispatcherDelayMs = Stopwatch.GetElapsedTime(_rfDispatchQueued).TotalMilliseconds;
                _rfDispatchQueued = 0;
                if (SdrTimingDiagnostics.Enabled)
                    SdrTimingDiagnostics.PendingRfUpdates(0);
            }
        }
        UpdateRfPresentation();
        if (ShouldShowSsbAcquisitionWindow() != (_ssbAcquisitionWindow?.IsVisible == true))
            SyncSsbAcquisitionWindowVisibility();
    }

    private void UpdateRfPresentation()
    {
        if (_disposed)
            return;
        if (_gaming) { RenderGamingRf(); return; }
        UpdateHamBandPanorama();
        if (_window?.IsVisible != true || _lastTuningContent is null)
        {
            StopWaterfallScheduler();
            _rfCoverageTimer.Stop();
            HideSsbAdditionalWindows();
            UpdateSdrDiagnostics();
            return;
        }

        PresentRf(initializeVisibility: false, prepareGeometry: false);
        UpdateWaterfallConsumers();
    }

    private void UpdateWaterfallConsumers()
    {
        var visible = _model.SdrConnectEnabled && !SdrSuspended && MainVisible
            && !_model.IsTransmitting && !_transmitFrameVisible;
        var consumers = visible && _gaming ? 3 : visible && _rfSpectrumVisible ? 1 : 0;
        if (visible && _panoramaWindow?.IsVisible == true)
            consumers |= 2;
        if (Volatile.Read(ref _waterfallVisibleConsumers) == consumers)
            return;
        Volatile.Write(ref _waterfallVisibleConsumers, consumers);
        if (consumers != 0 && _waterfallScheduler is null)
            _waterfallScheduler = new SdrConnectWaterfallScheduler(NextWaterfallDeadline, AdvanceWaterfalls);
        _waterfallScheduler?.Notify();
    }

    private long NextWaterfallDeadline()
    {
        var consumers = Volatile.Read(ref _waterfallVisibleConsumers);
        var tuning = (consumers & 1) != 0 ? _sdrConnectTuningWaterfall.NextDeadline : 0;
        var panorama = (consumers & 2) != 0 ? _sdrConnectPanoramaWaterfall.NextDeadline : 0;
        return tuning == 0 ? panorama : panorama == 0 ? tuning : Math.Min(tuning, panorama);
    }

    private void AdvanceWaterfalls()
    {
        if (_disposed || !_model.SdrConnectEnabled || _model.IsTransmitting || SdrSuspended
            || !MainVisible || !_sdr.HasCurrentValidData(out _))
        {
            StopWaterfallScheduler();
            return;
        }
        var consumers = Volatile.Read(ref _waterfallVisibleConsumers);
        var now = Stopwatch.GetTimestamp();
        var tuningChanged = (consumers & 1) != 0 && _sdrConnectTuningWaterfall.Advance(now);
        var panoramaChanged = (consumers & 2) != 0 && _sdrConnectPanoramaWaterfall.Advance(now);
        if (_gaming) { if (panoramaChanged || tuningChanged) RenderGamingRf(); return; }
        if (panoramaChanged)
            UpdateHamBandPanorama();
        if (tuningChanged)
            PresentRf(initializeVisibility: false, prepareGeometry: false);
    }

    private void StopWaterfallScheduler()
    {
        Volatile.Write(ref _waterfallVisibleConsumers, 0);
        _waterfallScheduler?.Notify();
    }

    private void PresentRf(bool initializeVisibility, bool prepareGeometry)
    {
        if (_window is null || _lastTuningContent is null)
            return;
        var radioFrequencyHz = _model.GetReceiveFrequencyHz() is not null
            ? _lastTuningContent.FrequencyHz
            : null;
        if (!_model.IsAnySdrEnabled)
        {
            _rfCoverageTimer.Stop();
            _window.SetRfSsbDetections([]);
            HideSsbDetectionsWindow();
            SetRfVisible(false, "integracja wyłączona", prepareGeometry);
            UpdateSdrDiagnostics();
            return;
        }
        if (_model.IsAnySdrEnabled
            && radioFrequencyHz is int centerHz
            && _sdr.TryGetCurrentPresentation(out var currentFrame, out var history)
            && currentFrame is { } frame)
        {
            var viewportMin = centerHz - _model.SdrViewWidthHz / 2d;
            var viewportMax = centerHz + _model.SdrViewWidthHz / 2d;
            var packetMin = frame.LowerEdgeHz;
            var packetMax = frame.UpperEdgeHz;
            var coverage = packetMin <= viewportMin && packetMax >= viewportMax;
            var detections = coverage && !_model.IsTransmitting ? GetSsbDetections() : [];
            _window.SetRfSsbDetections(detections, _model.SdrSsbCarrierOffsetHz, _model.SdrSsbDetectionShadowsEnabled,
                _liveAudio?.Markers(detections) ?? default);
            UpdateSsbDetectionsPresentation();
            UpdateSsbAcquisitionWindowContent();
            _window.UpdateSsbDiagnostics(_model.SdrSsbDiagnosticsEnabled && coverage && !_model.IsTransmitting
                ? _ssbDetector.GetProfile() : null, centerHz, _model.SdrViewWidthHz);
            if (SdrTimingDiagnostics.Enabled)
            {
                var snapshot = Stopwatch.GetTimestamp();
                var (vfo, confirmed, requested) = _model.GetSdrDiagnosticFrequency();
                _window.SetRfDiagnosticContext(new SdrOsdDiagnosticContext(
                    _lastTuningContent.Value.Text + " " + _lastTuningContent.Value.Unit,
                    vfo, confirmed, requested), snapshot, _rfDispatcherDelayMs);
            }
            _window.UpdateRfSpectrum(history,
                _sdr.Levels.IsSdrConnect ? _sdrConnectTuningWaterfall.GetSnapshot() : _tuningWaterfall.GetSnapshot(), centerHz,
                _model.SdrViewWidthHz, _model.SdrAbsoluteFrequencyScale, _sdr.Levels);
            if (initializeVisibility)
            {
                _rfCoverageTimer.Stop();
                SetRfVisible(coverage, coverage ? null : "niepełne pokrycie zakresu", prepareGeometry);
            }
            else if (coverage == _rfSpectrumVisible)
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
                SetRfVisible(coverage, coverage ? null : "niepełne pokrycie zakresu", prepareGeometry);
            }
            UpdateSdrDiagnostics();
            return;
        }

        if (_rfSpectrumVisible && radioFrequencyHz is int waitingCenterHz
            && _sdr.IsExternalReconfigurationPending
            && _sdr.GetTimeWithoutValidData() < SdrReconfigurationPresentationGrace)
        {
            _window.UpdateRfSpectrumWaiting(waitingCenterHz, _model.SdrViewWidthHz);
            _window.SetRfSsbDetections([]);
            HideSsbDetectionsWindow();
            _window.UpdateSsbDiagnostics(null, waitingCenterHz, _model.SdrViewWidthHz);
            UpdateHamBandPanorama();
            var remaining = SdrReconfigurationPresentationGrace - _sdr.GetTimeWithoutValidData();
            if (remaining > TimeSpan.Zero)
            {
                _rfCoverageChangeTimestamp = Stopwatch.GetTimestamp() - (long)(RfCoverageDebounce.TotalSeconds * Stopwatch.Frequency);
                _rfCoverageTimer.Interval = remaining;
                _rfCoverageTimer.Start();
            }
            UpdateSdrDiagnostics();
            return;
        }

        _rfCoverageTimer.Stop();
        _window.SetRfSsbDetections([]);
        HideSsbDetectionsWindow();
        SetRfVisible(false, "brak prawidłowych danych", prepareGeometry);
        UpdateSdrDiagnostics();
    }

    private void OnRfCoverageTimer(object? sender, EventArgs e)
    {
        if (_disposed || !_rfCoverageTimer.IsEnabled)
            return;
        var remaining = RfCoverageDebounce - Stopwatch.GetElapsedTime(_rfCoverageChangeTimestamp);
        if (remaining > TimeSpan.Zero)
            _rfCoverageTimer.Interval = remaining;
        UpdateRfPresentation();
    }

    private bool ShouldShowSsbAcquisitionWindow() =>
        !_disposed
        && _model.SsbAcquisitionShowOsd
        && _model.EncoderOsdEnabled
        && _window?.IsVisible == true
        && _lastContent?.IsTuning == true
        && _lastTuningContent is not null
        && !_transmitFrameVisible
        && _model.IsAnySdrEnabled
        && !_model.SdrDataAlertActive
        && _sdr.TryGetCurrentPresentation(out _, out _, out var receivedTimestamp)
        && receivedTimestamp >= _sdrAvailabilityStartedTimestamp;

    private void SyncSsbAcquisitionWindowVisibility()
    {
        SyncBandSelectionWindow();
        if (!ShouldShowSsbAcquisitionWindow())
        {
            HideSsbAcquisitionWindow();
            return;
        }
        EnsureSsbAcquisitionWindow();
        UpdateSsbAcquisitionWindowContent();
        SyncSsbAcquisitionWindowGeometry();
        if (ShouldShowSsbAcquisitionWindow() && _ssbAcquisitionWindow is { } window)
        {
            var wasVisible = window.IsVisible;
            window.ShowPrepared();
            if (!wasVisible)
                QueueTuningGroupCentering();
        }
    }

    private void EnsureSsbAcquisitionWindow()
    {
        if (_ssbAcquisitionWindow is null)
        {
            _ssbAcquisitionWindow = new SsbAcquisitionOsdWindow();
            _ssbAcquisitionWindow.SizeChanged += (_, _) => QueueTuningGroupCentering();
            _ssbAcquisitionWindow.RecStopRequested += () =>
            {
                if (_ssbAcquisition.Status == SsbAcquisitionStatus.Recording)
                    _model.RequestSsbAcquisitionStop();
                else if (_ssbAcquisition.Status is SsbAcquisitionStatus.Standby or SsbAcquisitionStatus.Error)
                    _model.RequestSsbAcquisitionStart();
            };
            _ssbAcquisitionWindow.AnnotationRequested += kind =>
                _ssbAcquisition.RecordAnnotation(kind, _model.GetReceiveFrequencyHz(),
                    _model.GetReceiveModeCode() switch { '1' => "LSB", '2' => "USB", _ => null },
                    _model.TransmitVfo, null, false, GetSsbDetections(), null);
            _ssbAcquisitionWindow.Closed += (_, _) =>
            {
                _ssbAcquisitionWindow = null;
            };
        }
    }

    private void UpdateSsbAcquisitionWindowContent() =>
        ApplySsbAcquisitionSnapshot(_ssbAcquisition.GetStats());

    private void UpdateSsbAcquisitionWindowContent(SsbAcquisitionStats stats)
    {
        if (_ssbAcquisitionWindow is null)
            return;
        var reliable = _model.IsAnySdrEnabled && _model.SdrSsbDetectionEnabled
            && !_model.IsTransmitting && _sdr.TryGetCurrentPresentation(out var frame, out _)
            && frame is { FrequencyTrusted: true };
        var canStart = reliable && !string.IsNullOrWhiteSpace(_model.SsbAcquisitionOutputFolder)
            && Directory.Exists(_model.SsbAcquisitionOutputFolder);
        var status = stats.Status switch
        {
            SsbAcquisitionStatus.Recording => "REC",
            SsbAcquisitionStatus.Finalizing => "SAVING",
            SsbAcquisitionStatus.Starting => "STARTING",
            SsbAcquisitionStatus.Error => "ERROR",
            SsbAcquisitionStatus.Standby => "STANDBY",
            _ => "ERROR"
        };
        _ssbAcquisitionWindow.UpdateState(
            status,
            FormatAcquisitionDuration(stats.Duration),
            FormatAcquisitionBytes(stats.RecordedBytes),
            stats.Status == SsbAcquisitionStatus.Recording,
            reliable,
            canStart,
            stats.StatusDetail);
    }

    private void SyncSsbAcquisitionWindowGeometry()
    {
        if (_window is null || _ssbAcquisitionWindow is null)
            return;
        var screen = GetTuningScreen();
        if (screen is null)
            return;
        var scale = screen.Scaling;
        const double widthDip = 108;
        var gap = EncoderOsdWindow.AdjacentOsdGap;
        var gapPixels = (int)Math.Round(gap * scale);
        var bandWidth = _bandSelectionWindow?.IsVisible == true
            ? GetWindowPixelWidth(_bandSelectionWindow, scale) + gapPixels : 0;
        var left = _window.Position.X - GetWindowPixelWidth(_ssbAcquisitionWindow, scale) - gapPixels - bandWidth;
        var height = _window.Height;
        var position = new PixelPoint(left, _window.Position.Y);
        _ssbAcquisitionWindow.SetWindowGeometry(position, widthDip, height);
        _window.SetLeftAdjacentWindowBounds(new PixelRect(position,
            new PixelSize((int)Math.Ceiling(widthDip * scale),
                (int)Math.Ceiling(height * scale))));
    }

    private void UpdateSsbDetectionsPresentation()
    {
        var mode = _model.GetReceiveModeCode() switch
        {
            '1' => SsbMode.Lsb,
            '2' => SsbMode.Usb,
            _ => (SsbMode?)null
        };
        var hasCurrentFrame = _sdr.TryGetCurrentPresentation(out var currentFrame, out _);
        var visible = SsbDetectionOsdLogic.ShouldShow(
            _model.EncoderOsdEnabled && !_transmitFrameVisible
                && _window?.IsVisible == true && _lastContent?.IsTuning == true,
            _model.IsAnySdrEnabled, _model.SdrSsbDetectionEnabled,
            _model.SsbDetectionListEnabled, hasCurrentFrame, mode,
            _model.IsTransmitting);
        if (!visible || mode is not SsbMode activeMode
            || currentFrame is not { FrequencyTrusted: true } frame
            || !_ssbDetector.TryGetCurrentSnapshot(out var snapshot))
        {
            HideSsbDetectionsWindow();
            return;
        }

        var centerHz = _lastTuningContent?.FrequencyHz ?? 0;
        var viewportMinimumHz = centerHz - _model.SdrViewWidthHz / 2d;
        var viewportMaximumHz = centerHz + _model.SdrViewWidthHz / 2d;
        var sortOrder = (SsbDetectionOsdSortOrder)_model.SsbDetectionOsdSortOrderIndex;
        var selection = SsbDetectionOsdLogic.SelectItems(snapshot,
            frame.LowerEdgeHz, frame.UpperEdgeHz, viewportMinimumHz, viewportMaximumHz, activeMode,
            (SsbDetectionBandPlanFilter)_model.SsbDetectionOsdBandPlanFilterIndex,
            _model.SsbDetectionOsdLimitEnabled, _model.SsbDetectionOsdMaximumItems, sortOrder,
            _model.SsbDetectionOsdHamBandsOnly,
            _model.SsbDetectionConfidenceFilterEnabled,
            _model.SsbDetectionMinimumConfidencePercent);
        var currentFrequency = _model.TransmitVfo switch
        {
            0 => _model.MainFrequencyHz,
            1 => _model.SubFrequencyHz,
            _ => null
        };
        EnsureSsbDetectionsWindow();
        _window!.SetAdjacentWindowWidth(SsbDetectionWindowWidth);
        _ssbDetectionsWindow!.UpdateItems(selection, currentFrequency,
            _model.SdrSsbFrequencyRasterHz, sortOrder,
            _model.SsbDetectionOsdHamBandsOnly || _model.SsbDetectionOsdBandPlanFilterIndex != 0
                || _model.SsbDetectionOsdLimitEnabled);
        SyncSsbDetectionsWindowGeometry();
        var wasVisible = _ssbDetectionsWindow.IsVisible;
        _ssbDetectionsWindow.ShowPrepared();
        if (!wasVisible)
            QueueTuningGroupCentering();
    }

    private void EnsureSsbDetectionsWindow()
    {
        if (_ssbDetectionsWindow is not null)
            return;
        _ssbDetectionsWindow = new SsbDetectionsOsdWindow();
        _ssbDetectionsWindow.SizeChanged += (_, _) => QueueTuningGroupCentering();
        var window = _ssbDetectionsWindow;
        window.DetectionSelected += OnSsbDetectionSelected;
        window.Closed += (_, _) =>
        {
            if (ReferenceEquals(_ssbDetectionsWindow, window))
                _ssbDetectionsWindow = null;
        };
    }

    private void OnTuningOsdPinRequested()
    {
        _hud?.Activity();
        _tuningOsdPinned = !_tuningOsdPinned;
        _window?.SetPinned(_tuningOsdPinned);
        if (_gaming) RefreshGaming();
        if (MainVisible && _lastContent?.IsTuning == true
            && !_filterOverrideActive && !_shortcutHoldActive && (_gaming || !_transmitFrameVisible))
            ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
    }

    private void OnWaterfallBrightnessStepRequested(int step)
    {
        _model.WaterfallBrightnessDb = Math.Clamp(_model.WaterfallBrightnessDb + step, -40, 40);
    }

    private void SyncSsbDetectionsWindowGeometry()
    {
        if (_window is null || _ssbDetectionsWindow is null
            || _window.AdjacentWindowWidth <= 0)
            return;
        var screen = GetTuningScreen()
            ?? throw new InvalidOperationException("No primary screen is available for the SSB detections OSD.");
        var scale = screen.Scaling;
        var adjacentPosition = new PixelPoint(_window.Position.X + GetWindowPixelWidth(_window, scale)
            + (int)Math.Round(EncoderOsdWindow.AdjacentOsdGap * scale), _window.Position.Y);
        _ssbDetectionsWindow.SetWindowGeometry(adjacentPosition,
            _window.AdjacentWindowWidth, _window.Height);
        var bounds = new PixelRect(adjacentPosition,
            new PixelSize((int)Math.Ceiling(_ssbDetectionsWindow.Width * scale),
                (int)Math.Ceiling(_ssbDetectionsWindow.Height * scale)));
        _window.SetAdjacentWindowBounds(bounds);
    }

    private void OnTuningOsdGeometryChanged()
    {
        PositionSmallWindow();
        SyncBandSelectionWindow();
        if (_panoramaWindow?.IsVisible == true)
            UpdateHamBandPanorama();
        if (_ssbDetectionsWindow?.IsVisible == true)
            SyncSsbDetectionsWindowGeometry();
        if (_ssbAcquisitionWindow?.IsVisible == true)
            SyncSsbAcquisitionWindowGeometry();
    }

    private static int GetWindowPixelWidth(Window window, double scale) =>
        (int)Math.Round((window.ClientSize.Width > 0 ? window.ClientSize.Width : window.Width) * scale);

    private Avalonia.Platform.Screen? GetTuningScreen()
    {
        if (_window is null)
            return null;
        var center = new PixelPoint(_window.Position.X + GetWindowPixelWidth(_window, _window.RenderScaling) / 2,
            _window.Position.Y);
        return _window.Screens.ScreenFromPoint(center) ?? _window.Screens.Primary;
    }

    private void QueueTuningGroupCentering()
    {
        if (_centeringQueued)
            return;
        _centeringQueued = true;
        Dispatcher.UIThread.Post(CenterTuningGroup, DispatcherPriority.Render);
    }

    private void CenterTuningGroup()
    {
        _centeringQueued = false;
        if (_disposed || _window?.IsVisible != true || _lastContent?.IsTuning != true || _transmitFrameVisible)
            return;
        var screen = GetTuningScreen();
        if (screen is null)
            return;
        var scale = screen.Scaling;
        var gap = (int)Math.Round(EncoderOsdWindow.AdjacentOsdGap * scale);
        var left = _bandSelectionWindow?.IsVisible == true
            ? GetWindowPixelWidth(_bandSelectionWindow, scale) + gap : 0;
        if (_ssbAcquisitionWindow?.IsVisible == true)
            left += GetWindowPixelWidth(_ssbAcquisitionWindow, scale) + gap;
        var right = _ssbDetectionsWindow?.IsVisible == true
            ? GetWindowPixelWidth(_ssbDetectionsWindow, scale) + gap : 0;
        if (!_window.SetCompositionX(EncoderOsdWindow.CalculateCompositionX(
                screen.Bounds, GetWindowPixelWidth(_window, scale), left, right)))
            OnTuningOsdGeometryChanged();
    }

    private void HideSsbAcquisitionWindow()
    {
        if (_ssbAcquisitionWindow?.IsVisible == true)
        {
            _ssbAcquisitionWindow.Hide();
            QueueTuningGroupCentering();
        }
        _window?.SetLeftAdjacentWindowBounds(null);
    }

    private void HideSsbAdditionalWindows()
    {
        if (_bandSelectionWindow?.IsVisible == true)
        {
            _bandSelectionWindow.Hide();
            QueueTuningGroupCentering();
        }
        HideHamBandPanorama();
        HideSsbAcquisitionWindow();
        HideSsbDetectionsWindow();
    }

    private void SyncBandSelectionWindow()
    {
        if (_disposed || !_model.BandSelectionOsdVisible || !_model.EncoderOsdEnabled
            || _window?.IsVisible != true || _lastContent?.IsTuning != true
            || _transmitFrameVisible || _model.IsTransmitting)
        {
            if (_bandSelectionWindow?.IsVisible == true)
            {
                _bandSelectionWindow.Hide();
                QueueTuningGroupCentering();
            }
            return;
        }
        if (_bandSelectionWindow is null)
        {
            _bandSelectionWindow = new BandSelectionOsdWindow();
            _bandSelectionWindow.SizeChanged += (_, _) => QueueTuningGroupCentering();
            _bandSelectionWindow.BandSelected += OnBandSelected;
        }
        var screen = GetTuningScreen();
        if (screen is null)
            return;
        var scale = screen.Scaling;
        const double width = 78;
        _bandSelectionWindow.Width = width;
        _bandSelectionWindow.Height = _window.Height;
        _bandSelectionWindow.Position = new PixelPoint(
            _window.Position.X - GetWindowPixelWidth(_bandSelectionWindow, scale)
                - (int)Math.Round(EncoderOsdWindow.AdjacentOsdGap * scale),
            _window.Position.Y);
        _bandSelectionWindow.UpdateState(_model.ActiveSdrBand, _model.IsConnected && !_model.IsTransmitting);
        if (!_bandSelectionWindow.IsVisible)
        {
            _bandSelectionWindow.Show();
            QueueTuningGroupCentering();
        }
    }

    private async void OnBandSelected(string band)
    {
        try { await _model.SelectSdrBandAsync(band); }
        catch (Exception exception) when (exception is InvalidOperationException or OperationCanceledException
            or IOException or TimeoutException)
        {
            Trace.TraceError($"Band selection failed: {exception}");
        }
    }

    private void UpdateHamBandPanorama()
    {
        if (_disposed || !_model.HamBandPanoramaEnabled || !_model.EncoderOsdEnabled
            || _window?.IsVisible != true || _lastContent?.IsTuning != true || _transmitFrameVisible
            || !_model.IsAnySdrEnabled || _model.IsTransmitting
            )
        {
            HideHamBandPanorama();
            return;
        }

        if (!_sdr.TryGetCurrentPresentation(out var current, out _, out var received)
            || current is not { } receivedFrame)
        {
            if (_panoramaWindow?.IsVisible == true && _sdr.IsExternalReconfigurationPending
                && _sdr.GetTimeWithoutValidData() < SdrReconfigurationPresentationGrace)
            {
                _panoramaWindow.Update(_window, _model.GetConfirmedReceiveFrequencyHz(),
                    null, [], _sdr.Levels, _model.SdrConnectEnabled, _rx2.Snapshot);
                _window.SetPanoramaInteractionBounds(_panoramaWindow.PixelBounds);
            }
            else if (_panoramaWindow?.IsVisible == true)
                HideHamBandPanorama();
            return;
        }
        if (received < _sdrAvailabilityStartedTimestamp || received < _panoramaRxStartedTimestamp)
        {
            if (_panoramaWindow?.IsVisible == true)
                HideHamBandPanorama();
            return;
        }

        if (_panoramaWindow is null)
        {
            _panoramaWindow = new HamBandPanoramaWindow();
            _panoramaWindow.Rx2TuneRequested += OnRx2TuneRequested;
            _panoramaWindow.Rx2StopRequested += OnRx2StopRequested;
            _panoramaWindow.SsbTuneRequested += OnPanoramaSsbTuneRequested;
        }
        var detections = _model.SdrSsbDetectionEnabled && receivedFrame.FrequencyTrusted
            ? GetSsbDetections() : [];
        _panoramaWindow.SetSsbDetections(detections, _model.SdrSsbCarrierOffsetHz);
        _panoramaWindow.SetSsbActiveFrequency(_model.GetConfirmedTransmitFrequencyHz());
        _panoramaWindow.Update(_window, _model.GetConfirmedReceiveFrequencyHz(),
            ToPanoramaFrame(receivedFrame),
            _sdr.Levels.IsSdrConnect ? _sdrConnectPanoramaWaterfall.GetSnapshot() : _panoramaWaterfall.GetSnapshot(), _sdr.Levels,
            _model.SdrConnectEnabled, _rx2.Snapshot);
        _window.SetPanoramaInteractionBounds(_panoramaWindow.PixelBounds);
    }

    private void HideHamBandPanorama()
    {
        if (_panoramaWindow?.IsVisible == true)
            _panoramaWindow.Hide();
        _window?.SetPanoramaInteractionBounds(null);
        UpdateWaterfallConsumers();
    }

    private static PanoramaSpectrumFrame ToPanoramaFrame(FtxSpectrumFrame frame) =>
        new(frame.LowerEdgeHz, frame.BinSpacingHz, frame.SpectrumData);

    private void HideSsbDetectionsWindow()
    {
        if (_ssbDetectionsWindow?.IsVisible == true)
        {
            _ssbDetectionsWindow.Hide();
            QueueTuningGroupCentering();
        }
        _window?.SetAdjacentWindowBounds(null);
        _window?.SetAdjacentWindowWidth(0);
    }

    private void OnPanoramaSsbTuneRequested(long frequencyHz, SsbMode mode)
    {
        if (_disposed || (!_gaming && _panoramaWindow?.IsVisible != true)
            || !_model.EncoderOsdEnabled || _transmitFrameVisible
            || !MainVisible || _lastContent?.IsTuning != true
            || _model.IsTransmitting || !_model.IsAnySdrEnabled || !_model.SdrSsbDetectionEnabled
            || !_ssbDetector.TryGetCurrentSnapshot(out var snapshot)
            || !_sdr.TryGetCurrentPresentation(out var currentFrame, out _)
            || currentFrame is not { FrequencyTrusted: true } frame
            || _model.GetConfirmedReceiveFrequencyHz() is not long center
            || HamBandPanorama.GetRange(center, frame.LowerEdgeHz, frame.UpperEdgeHz) is not { } range
            || frequencyHz < range.StartHz || frequencyHz > range.EndHz
            || !snapshot.Any(detection => detection.FrequencyHz == frequencyHz && detection.Mode == mode))
            return;
        var modeCode = mode == SsbMode.Usb ? '2' : '1';
        if (_model.TryTuneSsbDetectionFrequency(frequencyHz, modeCode))
            ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
    }

    private void OnSsbDetectionSelected(long frequencyHz, SsbMode mode)
    {
        if (_disposed || _ssbDetectionsWindow?.IsVisible != true
            || !_model.EncoderOsdEnabled || _transmitFrameVisible
            || _window?.IsVisible != true || _lastContent?.IsTuning != true
            || _model.IsTransmitting || !_model.IsAnySdrEnabled
            || !_model.SdrSsbDetectionEnabled || !_model.SsbDetectionListEnabled
            || !_ssbDetector.TryGetCurrentSnapshot(out var snapshot)
            || !_sdr.TryGetCurrentPresentation(out var currentFrame, out _)
            || currentFrame is not { } frame || !frame.FrequencyTrusted)
            return;
        var modeCode = mode == SsbMode.Usb ? '2' : '1';
        if (_model.GetReceiveModeCode() != modeCode)
            return;
        var centerHz = _lastTuningContent?.FrequencyHz ?? 0;
        var viewportMin = centerHz - _model.SdrViewWidthHz / 2d;
        var viewportMax = centerHz + _model.SdrViewWidthHz / 2d;
        var currentSelection = SsbDetectionOsdLogic.SelectItems(snapshot,
            frame.LowerEdgeHz, frame.UpperEdgeHz, viewportMin, viewportMax, mode,
            (SsbDetectionBandPlanFilter)_model.SsbDetectionOsdBandPlanFilterIndex,
            _model.SsbDetectionOsdLimitEnabled, _model.SsbDetectionOsdMaximumItems,
            (SsbDetectionOsdSortOrder)_model.SsbDetectionOsdSortOrderIndex,
            _model.SsbDetectionOsdHamBandsOnly,
            _model.SsbDetectionConfidenceFilterEnabled,
            _model.SsbDetectionMinimumConfidencePercent);
        var stillAvailable = currentSelection.Items.Any(item => item.FrequencyHz == frequencyHz);
        if (!stillAvailable || !_model.TryTuneSsbDetectionFrequency(frequencyHz, modeCode))
            return;
        ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
    }

    private void OnTuningOsdInteractionRegionChanged(bool inside)
    {
        if (_disposed)
            return;
        if (inside)
        {
            if (MainVisible && _lastContent?.IsTuning == true
                && !_filterOverrideActive && !_shortcutHoldActive && _idleTimer.IsEnabled)
                PauseTuningIdleTimer();
            return;
        }

        if (!_cursorPausedIdleTimer)
            return;
        _cursorPausedIdleTimer = false;
        if (MainVisible && _lastContent?.IsTuning == true
            && !_filterOverrideActive && !_shortcutHoldActive && (_gaming || !_transmitFrameVisible))
            ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
    }

    private void PauseTuningIdleTimer()
    {
        if (!_idleTimer.IsEnabled || _lastContent?.IsTuning != true)
            return;
        _idleTimer.Stop();
        _idleDeadlineTimestamp = 0;
        _cursorPausedIdleTimer = true;
    }

    private void OnAvailableChannelsChanged(int channels)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed)
                _model.SetAvailableAudioChannels(channels);
        });
    }

    private void OnSpectrumUpdated(float[] samples, int sampleRate)
    {
        _model.SubmitExternalSpectrum(samples, sampleRate, Stopwatch.GetTimestamp());
        lock (_pendingSpectrumGate)
        {
            _pendingSpectrum = (samples, sampleRate, _audio.GetSnapshot().SessionId,
                Volatile.Read(ref _presentationGeneration));
            if (_spectrumDispatchPending)
            {
                OsdPerformanceDiagnostics.Count(OsdStream.Audio, OsdEvent.Merged);
                return;
            }
            _spectrumDispatchPending = true;
            if (SdrTimingDiagnostics.Enabled)
                _spectrumDispatchQueued = Stopwatch.GetTimestamp();
        }
        Dispatcher.UIThread.Post(_flushSpectrumAction);
    }

    private void FlushPendingSpectrum()
    {
        if (_spectrumDispatchQueued != 0)
        {
            OsdPerformanceDiagnostics.Duration(OsdStream.Audio, OsdDuration.Dispatcher,
                _spectrumDispatchQueued, Stopwatch.GetTimestamp());
            _spectrumDispatchQueued = 0;
        }
        if (!_disposed && OsdPresentationFreeze.IsFrozen(OsdFreezeMode.Audio))
        {
            _spectrumPresentationHeld = true;
            return;
        }
        _spectrumPresentationHeld = false;
        (float[] Samples, int SampleRate, long SessionId, long Generation)? spectrum;
        lock (_pendingSpectrumGate)
        {
            spectrum = _pendingSpectrum;
            _pendingSpectrum = null;
            _spectrumDispatchPending = false;
        }
        if (!_disposed && spectrum is { } latest && latest.Generation == _presentationGeneration
            && (_gaming || _window?.IsAudioSpectrumVisible == true) && _lastTuningContent is not null)
        {
            var snapshot = _audio.GetSnapshot();
            if (snapshot.State == AudioCaptureState.Active && snapshot.SessionId == latest.SessionId)
            {
                if (_gaming) _hud?.Audio.UpdateSpectrum(latest.Samples, latest.SampleRate);
                else _window!.SetSpectrum(latest.Samples, latest.SampleRate);
                OsdPerformanceDiagnostics.Published(OsdStream.Audio);
            }
        }
    }

    private void OnSpectrumFreezeChanged(OsdFreezeMode mode)
    {
        if ((mode & OsdFreezeMode.Audio) != 0 || !_spectrumPresentationHeld)
            return;
        _spectrumPresentationHeld = false;
        Dispatcher.UIThread.Post(_flushSpectrumAction);
    }

    private void OnAudioStateChanged(AudioCaptureState state, string detail)
    {
        if (state != AudioCaptureState.Active)
            _model.InvalidateExternalSpectrum();
        Dispatcher.UIThread.Post(() =>
        {
            if (!_disposed && _lastTuningContent is not null)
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
        if (_disposed || (!_gaming && _window is null) || _lastTuningContent is null)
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
            if (!_gaming) _window!.SetAudioStatus(presentation.Status);
        }

        if (_gaming)
        {
            _hud?.Audio.SetAudioStatus(presentation.Status);
            _hud?.Audio.SetSpectrumOpacity(presentation.SpectrumOpacity);
        }
        else _window!.SetSpectrumOpacity(presentation.SpectrumOpacity);
    }

    public void Dispose()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_disposed)
            return;
        _disposed = true;
        DisposeGaming();
        StopWaterfallScheduler();
        _waterfallScheduler?.Dispose();
        OsdPresentationFreeze.Changed -= OnSpectrumFreezeChanged;
        _model.EncoderFunctionUsed -= OnEncoderFunctionUsed;
        _model.EncoderFunctionChanged -= OnEncoderFunctionChanged;
        _model.PropertyChanged -= OnPropertyChanged;
        _model.SdrConnectRx2AudioOutputsRefreshed -= OnSdrConnectRx2AudioOutputsRefreshed;
        _model.SdrConnectAudioMuteRequested -= _sdrConnect.SetAudioMute;
        _model.SdrConnectAudioVolumeRequested -= _sdrConnect.SetAudioVolumePercent;
        _audio.AvailableChannelsChanged -= OnAvailableChannelsChanged;
        EncoderKeyboardStateTracker.EscapePressed -= OnEscapePressed;
        EncoderKeyboardStateTracker.TuningOsdShortcutPressed -= OnTuningOsdShortcutPressed;
        EncoderKeyboardStateTracker.TuningOsdShortcutHoldChanged -= OnTuningOsdShortcutHoldChanged;
        EncoderKeyboardStateTracker.PinOsdShortcutPressed -= OnPinOsdShortcutPressed;
        EncoderKeyboardStateTracker.CancelFramesShortcutPressed -= OnCancelFramesShortcutPressed;
        EncoderKeyboardStateTracker.SendCallsignShortcutPressed -= OnSendCallsignShortcutPressed;
        EncoderKeyboardStateTracker.RemovePinnedFrequencyShortcutPressed -= OnRemovePinnedFrequencyShortcutPressed;
        EncoderKeyboardStateTracker.HudPinShortcutPressed -= OnHudPinShortcutPressed;
        EncoderKeyboardStateTracker.ConfigureTuningOsdShortcut(EncoderModifiers.None);
        EncoderKeyboardStateTracker.ConfigurePinOsdShortcut(EncoderModifiers.None);
        EncoderKeyboardStateTracker.ConfigureCancelFramesShortcut(EncoderModifiers.None);
        EncoderKeyboardStateTracker.ConfigureSendCallsignShortcut(EncoderModifiers.None);
        EncoderKeyboardStateTracker.ConfigureRemovePinnedFrequencyShortcut(EncoderModifiers.None);
        EncoderKeyboardStateTracker.ConfigureHudPinShortcut(EncoderModifiers.None);
        _audio.StateChanged -= OnAudioStateChanged;
        _audio.SpectrumUpdated -= OnSpectrumUpdated;
        _sdr.StateChanged -= OnSdrStateChanged;
        _sdrConnect.StateChanged -= OnSdrConnectStateChanged;
        _sdrConnect.AudioStateChanged -= OnSdrConnectAudioStateChanged;
        _sdrConnect.FrameReceived -= OnSdrConnectFrame;
        _sdrConnect.IqSamplesReceived -= OnSdrConnectIqSamples;
        _rx2.StateChanged -= OnSdrConnectRx2StateChanged;
        _sdr.FrameReceived -= OnSdrDetectionFrame;
        _sdr.RecordingFrameReceived -= _ssbRecorder.Observe;
        _model.SsbCaptureRequested -= OnSsbCaptureRequested;
        _model.SsbSnapshotExportRequested -= OnSsbSnapshotExportRequested;
        _model.SsbDiagnosticFreezeRequested -= OnSsbDiagnosticFreezeRequested;
        _model.SsbAcquisitionStartRequested -= OnSsbAcquisitionStartRequested;
        _model.SsbAcquisitionStopRequested -= OnSsbAcquisitionStopRequested;
        _model.SsbAcquisitionExportRequested -= OnSsbAcquisitionExportRequested;
        _ssbRecorder.StatusChanged -= OnSsbCaptureStatusChanged;
        _idleTimer.Stop();
        _smallIdleTimer.Stop();
        _shortcutHoldTimer.Stop();
        _audioRefreshTimer.Stop();
        _rfCoverageTimer.Stop();
        _sdrDataAlertTimer.Stop();
        _sdrConnectStatusTimer.Stop();
        _sdrSuspensionTimer.Stop();
        _transmitTimer.Stop();
        _transmitPeakTimer.Stop();
        _transmitPostTimer.Stop();
        if (_window is not null)
            Trace.TraceInformation("Encoder OSD window and spectrum component disposed.");
        _ssbDetectionsWindow?.Close();
        _ssbDetectionsWindow = null;
        _ssbAcquisitionWindow?.Close();
        _ssbAcquisitionWindow = null;
        if (_bandSelectionWindow is not null)
        {
            _bandSelectionWindow.BandSelected -= OnBandSelected;
            _bandSelectionWindow.Close();
            _bandSelectionWindow = null;
        }
        _panoramaWindow?.Close();
        _panoramaWindow = null;
        _window?.Close();
        _smallWindow?.Close();
        _tunerAlertWindow?.Close();
        _pinWindow?.Close();
        _window = null;
        _smallWindow = null;
        _tunerAlertWindow = null;
        _pairedCapture?.Dispose();
        _liveAudio?.Dispose();
        _audio.Dispose();
        _sdr.Dispose();
        _sdrConnect.Dispose();
        _rx2.Dispose();
        _ssbDetector.Dispose();
        _ssbRecorder.Dispose();
        _ssbAcquisition.StatsChanged -= OnSsbAcquisitionStatsChanged;
        _ssbAcquisition.AnnotationWritten -= OnSsbAcquisitionAnnotationWritten;
        _ssbDetector.AnalysisCompleted -= OnSsbAnalysisCompleted;
        _ssbDetector.HarmonicPresentationChanged -= EnqueueRfPresentation;
        _ = _ssbAcquisition.StopAsync("application shutdown");
        _ssbAcquisition.Dispose();
    }
}
