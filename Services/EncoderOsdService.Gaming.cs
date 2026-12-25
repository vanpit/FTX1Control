using System;
using System.Diagnostics;
using Avalonia.Threading;
using FTX1Control.ViewModels;
using FTX1Control.Views;

namespace FTX1Control.Services;

internal sealed partial class EncoderOsdService
{
    private GamingFullscreen? _fullscreen;
    private GamingHud? _hud;
    private EncoderOsdContent? _classicTxOverride;
    private bool _gaming, _tuneRequested, _overrideHeld;
    private DispatcherTimer? _tuneExpiry;
    private bool MainVisible => _gaming ? _lastTuningContent != null : _window?.IsVisible == true;

    private void ConfigureGaming()
    {
        _fullscreen?.Dispose();
        _fullscreen = null;
        if (_model.GamingOsdMode == 1 && OperatingSystem.IsWindows())
        {
            _fullscreen = new GamingFullscreen(SwitchGaming, _gaming);
            if (GamingPinOpen) _fullscreen.Pause(true);
        }
        else SwitchGaming(_model.GamingOsdMode == 2);
    }

    private void SwitchGaming(bool enabled)
    {
        if (_disposed || enabled == _gaming) return;
        _gaming = enabled;
        _audioStatus = string.Empty;
        if (enabled)
        {
            _model.AntennaTuneRequested += AntennaRequested;
            _window?.Hide();
            _window?.HideTransmitFrame();
            _smallWindow?.Hide();
            _tunerAlertWindow?.Hide();
            HideSsbAdditionalWindows();
            _rfCoverageTimer.Stop();
            if (_pinWindow is { IsVisible: true })
            {
                var call = _pinWindow.CallSignDraft;
                _pinWindow.Close();
                OpenGamingPin(call);
            }
            if (_transmitFrameVisible && _classicTxOverride is { } adjustment)
            {
                _lastSmallContent = adjustment;
                if (!adjustment.IsFilterOverride && adjustment.EncoderOverrideFunction is { } key
                    && _model.GetOsdOverrideDeadline(key) is var until && until > Stopwatch.GetTimestamp())
                    ExtendSmallVisibility(Remaining(until));
            }
            if (_transmitFrameVisible && _restoreTuningOsdAfterTransmit)
                _lastContent = _lastTuningContent = _transmitSavedTuningContent;
            if (_filterOverrideActive)
            {
                _lastSmallContent = _lastContent;
                _lastContent = _lastTuningContent = _savedContent;
                _savedContent = null;
                _filterOverrideActive = false;
            }
            if (_lastTuningContent != null)
            {
                UpdateAudioDevice();
                _audioRefreshTimer.Start();
                if (_cursorPausedIdleTimer)
                {
                    _cursorPausedIdleTimer = false;
                    ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
                }
            }
            RefreshGaming();
            RenderGamingRf();
            UpdateAudioPresentation();
            return;
        }

        var draft = _hud?.PinPad.Draft;
        _cursorPausedIdleTimer = false;
        DisposeGaming();
        var main = _lastTuningContent;
        var small = _lastSmallContent;
        var deadline = _idleDeadlineTimestamp;
        var smallDeadline = _smallIdleDeadlineTimestamp;
        if (_transmitFrameVisible)
        {
            _restoreTuningOsdAfterTransmit = main != null && _tuningOsdPinned;
            _transmitSavedTuningContent = _restoreTuningOsdAfterTransmit ? main : null;
            HideWindow();
            ShowClassicTransmit();
            _window?.SetTransmitActive(_model.IsTransmitting);
            if (!_model.IsTransmitting) { _transmitPeakTimer.Stop(); _transmitTimer.Stop(); }
            else OnTransmitTimerTick(null, EventArgs.Empty);
            _classicTxOverride = small;
            if (small != null) _window?.SetTransmitOverride(small.FunctionName, small.Value.Text, small.Value.Unit);
        }
        else
        {
            if (small?.IsFilterOverride == true)
            {
                _filterOverrideActive = true;
                _savedContent = main;
                main = small;
                _lastSmallContent = small = null;
            }
            if (main != null)
            {
                ShowClassicTuning(main);
                if (deadline > 0 && !_filterOverrideActive) ExtendVisibility(Remaining(deadline));
            }
            if (small != null)
            {
                ShowSmall(small);
                if (smallDeadline > 0) ExtendSmallVisibility(Remaining(smallDeadline));
            }
        }
        UpdateTunerOffOsd();
        if (draft != null) ShowPinWindow(draft);
    }

    private static TimeSpan Remaining(long deadline) =>
        TimeSpan.FromSeconds(Math.Max(.001, (deadline - Stopwatch.GetTimestamp()) / (double)Stopwatch.Frequency));

    private void DisposeGaming()
    {
        if (_disposed) _fullscreen?.Dispose();
        _model.AntennaTuneRequested -= AntennaRequested;
        _tuneExpiry?.Stop();
        _tuneRequested = false;
        if (_hud == null) return;
        _model.MainPinnedFrequencies.CollectionChanged -= PinsChanged;
        _model.SubPinnedFrequencies.CollectionChanged -= PinsChanged;
        _model.EncoderPulse -= _hud.Activity;
        _hud.Dispose();
        _hud = null;
    }

    // AC103 is a request, not telemetry. Bind it to the following TX, or expire if TX never arrives.
    private void AntennaRequested()
    {
        if (!_gaming || _disposed || !_model.TransmitOsdEnabled) return;
        _tuneRequested = true;
        if (_tuneExpiry == null)
        {
            _tuneExpiry = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _tuneExpiry.Tick += (_, _) =>
            {
                _tuneExpiry.Stop();
                if (!_model.IsTransmitting) { _tuneRequested = false; RefreshGaming(); }
            };
        }
        _tuneExpiry.Stop();
        _tuneExpiry.Start();
        RefreshGaming();
    }

    private void ApplyGamingTheme(GamingHud hud)
    {
        hud.SetTheme(_model.GamingGlassEnabled ? GamingTheme.NeonGlass : GamingTheme.Classic,
            _model.GamingIdleOpacity, _model.GamingActiveOpacity);
        _model.EncoderPulse -= hud.Activity;
        _overrideHeld = _model.GamingGlassEnabled && _model.HasEncoderOverride;
        if (_model.GamingGlassEnabled) _model.EncoderPulse += hud.Activity;
    }

    private GamingHud EnsureHud()
    {
        if (_hud != null) return _hud;
        var hud = _hud = new GamingHud { GlowIntensity = _model.GamingGlowIntensity };
        ApplyGamingTheme(hud);
        _model.MainPinnedFrequencies.CollectionChanged += PinsChanged;
        _model.SubPinnedFrequencies.CollectionChanged += PinsChanged;
        hud.Hover += OnTuningOsdInteractionRegionChanged;
        hud.Pin += OnTuningOsdPinRequested;
        hud.Brightness += OnWaterfallBrightnessStepRequested;
        hud.Bands.Selected += OnBandSelected;
        hud.Full.Plot.Rx2TuneRequested += OnRx2TuneRequested;
        hud.Full.Plot.Rx2StopRequested += OnRx2StopRequested;
        hud.Full.Plot.SsbTuneRequested += OnPanoramaSsbTuneRequested;
        hud.Zoom.Plot.SsbTuneRequested += OnPanoramaSsbTuneRequested;
        hud.Top.Opened += (_, _) => EnqueueRfPresentation();
        hud.PinPad.Finished += FinishGamingPin;
        return hud;
    }

    private void PinsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        _hud?.Full.Overlay.InvalidateVisual();
        _hud?.Zoom.Overlay.InvalidateVisual();
    }

    private bool GamingPinOpen => _gaming && _hud?.PinPad.Draft != null;

    private void FinishGamingPin()
    {
        _fullscreen?.Pause(false);
        if (!_gaming || _disposed) return;
        if (MainVisible && !_shortcutHoldActive)
            ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
        if (_lastSmallContent is { IsFilterOverride: false })
            ExtendSmallVisibility(TimeSpan.FromSeconds(2));
        RefreshGaming();
    }

    private void OpenGamingPin(string draft = "")
    {
        if (GamingPinOpen || _model.CapturePinOsdSnapshot() is not { } pin) return;
        _fullscreen?.Pause(true);
        _idleTimer.Stop();
        _smallIdleTimer.Stop();
        _idleDeadlineTimestamp = _smallIdleDeadlineTimestamp = 0;
        _cursorPausedIdleTimer = false;
        var hud = EnsureHud();
        hud.Activity();
        hud.PinPad.Begin(pin, draft, call => _model.TryPinOsdFrequency(pin, call));
        RefreshGaming();
    }

    private void CloseGamingContent()
    {
        lock (_pendingContentGate)
        {
            _pendingTuningContent = _pendingContent = _pendingFilterOverrideEnd = null;
        }
        _hud?.PinPad.Cancel();
        HideWindow();
        HideSmallWindow();
        _lastContent = null;
    }

    private void ShowGaming(EncoderOsdContent content)
    {
        if (content.Sequence < _lastSequence || !_model.EncoderOsdEnabled) return;
        if (content.FilterOverrideEnded)
        {
            _lastSequence = content.Sequence;
            if (_lastSmallContent?.IsFilterOverride == true) HideSmallWindow();
            return;
        }
        bool refresh = content.RefreshOnly;
        bool tuning = content.IsTuning && !content.IsFilterOverride;
        if (content.RefreshOnly)
        {
            var previous = tuning ? _lastTuningContent : _lastSmallContent;
            if (previous == null || previous.Sequence != content.Sequence) return;
            content = MergeRefresh(previous, content);
        }
        else if (content.Sequence <= _lastSequence) return;
        _lastSequence = content.Sequence;
        // Filter and microphone telemetry may republish the same override with a
        // new sequence. Physical pulses are signalled separately, even below the divider.
        if (!refresh && (content.EncoderOverrideFunction == null ||
            content.EncoderOverrideFunction != _lastSmallContent?.EncoderOverrideFunction))
            EnsureHud().Activity();
        if (tuning)
        {
            if (_lastTuningContent == null) _presentationGeneration++;
            if (_model.IsSplitActive) content = _model.RefreshGamingTuning(content);
            _lastContent = _lastTuningContent = content;
            if (!_shortcutHoldActive && !refresh)
                ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
            UpdateAudioDevice();
            _audioRefreshTimer.Start();
        }
        else
        {
            _lastSmallContent = content;
            if (content.IsFilterOverride)
            {
                _smallIdleTimer.Stop();
                _smallIdleDeadlineTimestamp = 0;
                if (_lastTuningContent is { } current)
                    _lastContent = _lastTuningContent = current with { Filters = content.Filters };
            }
            else if (!refresh)
            {
                var deadline = content.EncoderOverrideFunction is { } id ? _model.GetOsdOverrideDeadline(id) : 0;
                ExtendSmallVisibility(deadline > 0 ? Remaining(deadline) : TimeSpan.FromSeconds(2));
            }
        }
        RefreshGaming();
        if (MainVisible)
        {
            UpdateAudioPresentation();
            EnqueueRfPresentation();
        }
    }

    private void GamingPropertyChanged(string? name)
    {
        if (name == nameof(MainViewModel.IsTransmitting) && !_model.IsTransmitting
            || name == nameof(MainViewModel.IsConnected) && !_model.IsConnected
            || name == nameof(MainViewModel.TransmitOsdEnabled) && !_model.TransmitOsdEnabled)
            _tuneRequested = false;
        if (_hud == null) return;
        if (name is nameof(MainViewModel.GamingColorScheme) or nameof(MainViewModel.GamingIdleOpacity)
            or nameof(MainViewModel.GamingActiveOpacity))
        {
            ApplyGamingTheme(_hud);
            return;
        }
        if (name == nameof(MainViewModel.GamingGlowIntensity))
        {
            _hud.GlowIntensity = _model.GamingGlowIntensity;
            return;
        }
        if (_model.IsTransmitting && name is nameof(MainViewModel.SwrMeterValue)
            or nameof(MainViewModel.IsSwrProgramAlarm) or nameof(MainViewModel.AlcMeterValue)
            or nameof(MainViewModel.PowerOutputMeterMaximum)
            or nameof(MainViewModel.PowerOutputMeterValue))
        {
            // With a TX frame, PO is presented after the shared peak tracker observes it.
            if (!_transmitFrameVisible || name != nameof(MainViewModel.PowerOutputMeterValue))
                _hud.UpdateMeters(GamingTxMeters.Read(_model));
            return;
        }
        if (name == nameof(MainViewModel.EncoderDialText) && _model.GamingGlassEnabled
            && _overrideHeld != _model.HasEncoderOverride)
        {
            _overrideHeld = _model.HasEncoderOverride;
            RefreshGaming();
        }
        if (name == nameof(MainViewModel.EncoderDialText) && MainVisible && _hud.Bands.Selecting != _model.IsBandSelecting)
        {
            RefreshGaming();
            if (!_shortcutHoldActive) ExtendVisibility(TimeSpan.FromSeconds(_model.TuningOsdDurationSeconds));
        }
        if (name == nameof(MainViewModel.EncoderDialText) && _lastSmallContent?.EncoderOverrideFunction is { } id
            && _model.GetOsdOverrideDeadline(id) == 0)
            HideSmallWindow();
        if (name is nameof(MainViewModel.MainFrequencyHz) or nameof(MainViewModel.SubFrequencyHz)
            or nameof(MainViewModel.TransmitVfo) or nameof(MainViewModel.IsSplitActive) or nameof(MainViewModel.MainModeCode)
            or nameof(MainViewModel.SubModeCode) or nameof(MainViewModel.IsConnected))
        {
            _hud.PinPad.CancelIfChanged(_model.CapturePinOsdSnapshot());
            if (_lastTuningContent is { } current)
            {
                _lastContent = _lastTuningContent = _model.RefreshGamingTuning(current);
                EnqueueRfPresentation();
            }
        }
        else if (name is not (nameof(MainViewModel.SMeterRaw) or nameof(MainViewModel.SubSMeterRaw)
            or nameof(MainViewModel.SMeterReading) or nameof(MainViewModel.SubSMeterReading)
            or nameof(MainViewModel.ActiveSdrBand) or nameof(MainViewModel.EncoderBandTarget) or nameof(MainViewModel.IsTransmitting)
            or nameof(MainViewModel.RfPowerWatts) or nameof(MainViewModel.ShowSwrOsdAlert))) return;
        RefreshGaming();
    }

    private void RefreshGaming()
    {
        if (!_gaming || _disposed) return;
        var main = _lastTuningContent;
        var small = _lastSmallContent;
        bool tx = _transmitFrameVisible || (main != null && _model.IsTransmitting);
        bool alert = _model.ShowTunerOffOsdAlert;
        if (main == null && small == null && !tx && !alert && !_tuneRequested && _hud?.PinPad.Draft == null)
        {
            _hud?.Present(false, null);
            return;
        }
        var hud = EnsureHud();
        bool sub = (tx ? _model.TransmitVfo : _model.GetReceiveVfo()) == 1;
        int raw = sub ? _model.SubSMeterRaw : _model.SMeterRaw;
        bool valid = _model.IsConnected && (sub ? _model.SubSMeterReading : _model.SMeterReading) != "--";
        var frequency = tx ? (sub ? _model.SubFrequencyHz : _model.MainFrequencyHz) : main?.FrequencyHz;
        var mode = tx ? (sub ? _model.SubModeCode : _model.MainModeCode) : main?.ModeCode;
        var (name, value, ratio) = GamingReadout.Parameter(small, _model.PowerOutputMeterMaximum);
        if (small == null && main != null)
            name = main.IsTuningLocked ? "DATA-U  //  LOCK" : (_tuningOsdPinned ? "◆  " : "◇  ") + main.FunctionName;
        var peak = _transmitFrameVisible ? _transmitPeak.GetValue(Stopwatch.GetTimestamp(), _model.TransmitPeakHoldMilliseconds) : null;
        var elapsed = Stopwatch.GetElapsedTime(_transmitStartTimestamp,
            _transmitDeadlineTimestamp > 0 ? _transmitDeadlineTimestamp -
                (long)(_model.TransmitOsdPostTxMilliseconds / 1000d * Stopwatch.Frequency) : Stopwatch.GetTimestamp());
        string timer = _transmitFrameVisible && _model.TransmitTimerEnabled ? $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}" : "";
        // RX clears the model immediately. Only the existing post-TX summary keeps the last frame.
        bool postTx = _transmitFrameVisible && !_model.IsTransmitting;
        var meters = postTx && hud.Radio.Data is { Tx: true } last
            ? last.Meters : GamingTxMeters.Read(_model);
        var data = new GamingReadout(EncoderOsdValueFormatter.Format(EncoderOsdValueKind.Frequency, frequency).Text,
            mode is char m ? EncoderOsdWindow.GetModeLabel(m) : "—",
            valid ? MainViewModel.FormatSMeterValue(raw) : "—", valid ? raw / 255d : 0,
            name, value, ratio, tx, _tuneRequested, alert, meters,
            tx ? $"SET {_model.RfPowerReading}   PEAK {(peak is double watts ? $"{watts:0} W" : "—")}   {timer}" : "",
            _tuningOsdPinned, postTx);
        hud.Present(main != null, data, small != null || _model.IsBandSelecting || _overrideHeld);
        if (main == null) return;
        var band = _model.EncoderBandTarget ?? _model.ActiveSdrBand;
        if (hud.Bands.Active != band || hud.Bands.Selecting != _model.IsBandSelecting)
        {
            hud.Bands.Selecting = _model.IsBandSelecting;
            hud.Bands.Active = band;
            hud.Bands.InvalidateVisual();
        }
        if (hud.Dsp.Filters != main.Filters || hud.Dsp.Active != small?.ActiveFilterParameter)
        {
            hud.Dsp.Filters = main.Filters;
            hud.Dsp.Active = small?.ActiveFilterParameter;
            hud.Dsp.InvalidateVisual();
        }
        hud.Audio.UpdateOverlay(main.ModeCode, main.Filters);
    }

    internal static (PanoramaRange Full, PanoramaRange Zoom) GamingRanges(long center, int width, double low, double high)
    {
        var band = IaruRegion1BandPlan.FindAmateurBand(center);
        var full = HamBandPanorama.GetRange(center, band?.StartHz ?? low, band?.EndHz ?? high)
            ?? new PanoramaRange(low, high, "");
        double start = Math.Max(full.StartHz, low), end = Math.Min(full.EndHz, high);
        if (end <= start || center < start || center > end) { start = full.StartHz; end = full.EndHz; }
        double span = Math.Min(width, end - start);
        double left = Math.Clamp(center - span / 2, start, Math.Max(start, end - span));
        return (full, new(left, left + span, full.Band));
    }

    private void RenderGamingRf()
    {
        if (_hud is not { } hud || _lastTuningContent is not { } item) return;
        UpdateWaterfallConsumers();
        // The shared source suspends RF in TX. Keep the last synchronized pair rather
        // than replacing one plot with stale post-TX data or running a second stream.
        if (_model.IsTransmitting && _model.IsConnected && _model.IsAnySdrEnabled) return;
        var center = item.FrequencyHz;
        PanoramaSpectrumFrame? frame = null;
        bool trusted = false;
        if (_model.IsAnySdrEnabled && !_model.IsTransmitting && _model.GetReceiveFrequencyHz() != null
            && _sdr.TryGetCurrentPresentation(out var current, out _, out var received)
            && current is { } valid && received >= _sdrAvailabilityStartedTimestamp && received >= _panoramaRxStartedTimestamp)
        {
            frame = ToPanoramaFrame(valid);
            trusted = valid.FrequencyTrusted;
        }
        var levels = _sdr.Levels;
        var detections = trusted && _model.SdrSsbDetectionEnabled ? GetSsbDetections() : [];
        if (frame is { } rf && center is int hz)
        {
            var (full, zoom) = GamingRanges(hz, _model.SdrViewWidthHz, rf.LowerEdgeHz, rf.UpperEdgeHz);
            var pins = _model.GetReceiveVfo() == 1 ? _model.SubPinnedFrequencies : _model.MainPinnedFrequencies;
            hud.Full.Plot.ChangeRange(full);
            hud.Zoom.Plot.ChangeRange(zoom);
            hud.Zoom.Plot.PlotStyle!.Absolute = _model.SdrAbsoluteFrequencyScale;
            hud.Full.Overlay.Update(full, zoom, hz, item, pins);
            hud.Zoom.Overlay.Update(zoom, null, hz, item, pins);
        }
        else
        {
            hud.Full.Overlay.Update(null, null, 0, item, []);
            hud.Zoom.Overlay.Update(null, null, 0, item, []);
        }
        hud.Full.Plot.Update(center, frame, levels.IsSdrConnect ? _sdrConnectPanoramaWaterfall.GetSnapshot() :
            _panoramaWaterfall.GetSnapshot(), levels, _model.SdrConnectEnabled, _rx2.Snapshot);
        hud.Zoom.Plot.Update(center, frame, levels.IsSdrConnect ? _sdrConnectTuningWaterfall.GetSnapshot() :
            _tuningWaterfall.GetSnapshot(), levels, false, default);
        hud.Full.Plot.SetSsbDetections(detections, _model.SdrSsbCarrierOffsetHz);
        hud.Zoom.Plot.SetSsbDetections(detections, _model.SdrSsbCarrierOffsetHz);
        hud.Full.Plot.SetSsbActiveFrequency(_model.GetConfirmedTransmitFrequencyHz());
        hud.Zoom.Plot.SetSsbActiveFrequency(_model.GetConfirmedTransmitFrequencyHz());
    }
}
