using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Models;
using FTX1Control.Services;

namespace FTX1Control.ViewModels;

public partial class MainViewModel
{
    internal RadioPresetStore Presets { get; }
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty]
    private bool _isPresetApplying;
    private int? _confirmedNoiseBlankerLevel;
    private int? _confirmedDigitalNoiseReductionLevel;
    internal Guid? ActivePresetId { get; private set; }

    partial void OnIsPresetApplyingChanged(bool value) => PublishRadioApiStateChanged();

    private void SetActivePreset(Guid? id)
    {
        if (ActivePresetId == id) return;
        ActivePresetId = id;
        OnPropertyChanged(nameof(ActivePresetId));
        PublishRadioApiStateChanged();
    }

    internal void InvalidateActivePreset(Guid id)
    {
        if (ActivePresetId == id) SetActivePreset(null);
    }

    internal IReadOnlyList<RadioPresetInfo> GetPresetList() =>
        Presets.GetAll().OrderBy(preset => preset.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(preset => new RadioPresetInfo(preset.Id, preset.Name)).ToArray();

    internal RadioApiCommandStart StartApplyPreset(Guid id)
    {
        if (IsPresetApplying)
            return new(false, "radio_busy", "Another preset is already being applied.");

        RadioPreset? preset;
        try
        {
            preset = Presets.GetAll().FirstOrDefault(item => item.Id == id);
        }
        catch (Exception exception) when (IsPresetStorageError(exception))
        {
            return new(false, "preset_storage_error", exception.Message);
        }

        if (preset is null)
            return new(false, "preset_not_found", "This preset no longer exists.");
        if (_isDisposed || !IsConnected || _catOperationsCancellation is not { } connection)
            return new(false, "radio_disconnected", "The radio is not connected.");
        if (!CanApplyPreset(connection))
            return new(false, "radio_busy", "Preset changes require confirmed receive state.");

        return new(true, Completion: ApplyPresetAsync(preset, connection));
    }

    internal static bool IsPresetStorageError(Exception exception) =>
        exception is IOException or InvalidDataException or UnauthorizedAccessException or System.Security.SecurityException or JsonException;

    private bool CanApplyPreset(CancellationTokenSource connection) =>
        ReferenceEquals(connection, _catOperationsCancellation) && !connection.IsCancellationRequested
        && _radioTuningState.SnapshotForConnection(connection)?.ConfirmedIsTransmitting == false;

    private async Task<RadioApiCommandOutcome> ApplyPresetAsync(RadioPreset preset, CancellationTokenSource connection)
    {
        IsPresetApplying = true;
        var applied = 0;
        var completed = false;
        PresetParameter? current = null;
        try
        {
            foreach (var parameter in PresetParameters.All)
            {
                if (!preset.Values.TryGetValue(parameter.Id, out var value)) continue;
                current = parameter;
                if (applied > 0) await WaitForFilterCommandSpacingAsync(connection.Token);
                if (!CanApplyPreset(connection))
                    throw new OperationCanceledException(Localize("Radio nie jest w trybie odbioru.", "The radio is not in receive state."));

                if (parameter.Id == "tx.power" || parameter.Id == "split")
                {
                    if (parameter.Id == "tx.power")
                    {
                        // Changing the VFO may invalidate the band-specific power limit while it refreshes.
                        for (var i = 0; i < 40 && (_frequencyRfPowerRefreshPending || _rfPowerChangeCancellation is not null); i++)
                            await Task.Delay(100, connection.Token);
                    }

                    if (!CanApplyPreset(connection)) throw new OperationCanceledException();
                    var start = parameter.Id == "split"
                        ? StartSetSplitFromApi(value == 1)
                        : StartSetRfPowerFromApi((int)value, () => CanApplyPreset(connection));
                    if (!start.Accepted || start.Completion is null)
                        return PresetFailed(parameter, applied, start.ErrorCode, start.ErrorMessage);

                    var result = await start.Completion;
                    if (!result.Success)
                        return PresetFailed(parameter, applied, result.ErrorCode, result.ErrorMessage);
                }
                else
                {
                    await ApplyPresetParameterAsync(parameter.Id, value, connection);
                }

                applied++;
            }

            if (!ReferenceEquals(connection, _catOperationsCancellation) || !IsConnected)
                throw new OperationCanceledException();

            var saved = Presets.GetAll().FirstOrDefault(item => item.Id == preset.Id);
            SetActivePreset(saved is not null && SamePresetValues(saved, preset) ? preset.Id : null);
            completed = true;
            return new(true, PresetId: preset.Id);
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or TimeoutException
            or InvalidDataException or InvalidOperationException or UnauthorizedAccessException or CatSettingUnavailableException
            or System.ComponentModel.Win32Exception)
        {
            var code = exception switch
            {
                OperationCanceledException => IsConnected ? "radio_busy" : "radio_disconnected",
                CatSettingUnavailableException => "function_unavailable",
                _ => "preset_not_applied"
            };
            return PresetFailed(current!, applied, code, exception.Message);
        }
        finally
        {
            if (!completed) SetActivePreset(null);
            IsPresetApplying = false;
        }
    }

    internal static bool SamePresetValues(RadioPreset first, RadioPreset second) =>
        first.Values.Count == second.Values.Count
        && first.Values.All(pair => second.Values.TryGetValue(pair.Key, out var value) && value == pair.Value);

    private static RadioApiCommandOutcome PresetFailed(PresetParameter parameter, int applied, string? code, string? detail) =>
        new(false, ErrorCode: code ?? "preset_not_applied", ErrorMessage: LanguageService.IsEnglish
            ? $"{parameter.Label}: {detail} Previously confirmed settings: {applied}."
            : $"{parameter.Label}: {detail} Liczba wcześniej potwierdzonych ustawień: {applied}.");

    private async Task ApplyPresetParameterAsync(string id, decimal value, CancellationTokenSource connection)
    {
        var fields = id.Split('.', 2);
        var vfo = fields[0] == "sub" ? 1 : 0;
        var isVfoSetting = fields[0] is "main" or "sub";
        var setting = isVfoSetting ? fields[1] : id;
        var target = (int)value;

        bool InReceive() => CanApplyPreset(connection);

        if (setting is "frequency" or "mode")
        {
            if (!(vfo == 0 ? IsMainFrequencyEditable : IsSubFrequencyEditable))
                throw new InvalidOperationException(Localize("VFO jest w trybie pamięci.", "The VFO is in memory mode."));

            if (setting == "frequency")
            {
                var pending = QueueFrequencyChange(vfo, target, origin: RadioCommandOrigin.Preset);
                await pending;
                if (pending is not Task<bool> { Result: true })
                    throw new InvalidOperationException(Localize("Radio nie potwierdziło częstotliwości.", "The radio did not confirm the frequency."));
            }
            else
            {
                var code = (char)target;
                var actual = await RunCatAsync(() =>
                {
                    _cat.SetModeNoReadback(vfo, code);
                    return _cat.ReadVfoMode(vfo);
                }, connection.Token, () => InReceive() && (vfo == 0 ? IsMainFrequencyEditable : IsSubFrequencyEditable));
                Confirm(actual, target);
            }

            return;
        }

        switch (setting)
        {
            case "volume":
            case "rfGain":
            case "squelch":
            {
                var raw = (int)Math.Round(value * 255 / 100, MidpointRounding.AwayFromZero);
                var actual = await RunCatAsync(() =>
                {
                    if (setting == "volume")
                    {
                        _cat.SetAudioGain(vfo, raw);
                        return _cat.ReadAudioGain(vfo);
                    }

                    if (setting == "rfGain") _cat.SetRfGain(vfo, raw);
                    else _cat.SetSquelch(vfo, raw);
                    return _cat.ReadReceiverLevel(setting == "rfGain" ? "RG" : "SQ", vfo);
                }, connection.Token, InReceive);

                if (ReferenceEquals(connection, _catOperationsCancellation))
                {
                    if (setting == "volume") SetAudioGainFromRadio(vfo, actual);
                    else ApplyReceiverLevel(setting == "rfGain" ? "RG" : "SQ", vfo, actual);
                }

                Confirm(actual, raw);
                return;
            }
            case "agc":
            case "dnf":
            {
                var actual = await RunCatAsync(() =>
                {
                    if (setting == "agc")
                    {
                        _cat.SetAgcMode(vfo, target);
                        return _cat.ReadAgcMode(vfo);
                    }

                    _cat.SetDigitalNotchEnabled(vfo, target == 1);
                    return _cat.ReadDigitalNotchEnabled(vfo) ? 1 : 0;
                }, connection.Token, InReceive);
                if (ReferenceEquals(connection, _catOperationsCancellation))
                {
                    if (setting == "agc") ApplyAgcState(vfo, actual);
                    else ApplyDnfState(vfo, actual == 1);
                }

                Confirm(actual, target);
                return;
            }
            case "clarMode":
            case "clarOffset":
            {
                var kind = setting == "clarMode" ? 0 : 1;
                await WriteAndConfirm(() => _cat.SetClarifier(vfo, kind, target), () => _cat.ReadClarifier(vfo, kind));
                return;
            }
            case "nb.level":
                await ApplyPresetNoiseLevelAsync(false, target, connection);
                return;
            case "dnr.level":
                await ApplyPresetNoiseLevelAsync(true, target, connection);
                return;
            case "dLevel":
                await WriteAndConfirm(() => _cat.SetDLevel(value), _cat.ReadDLevel);
                return;
            case "mic.gain":
                await WriteAndConfirm(() => _cat.SetMicrophoneGain(target), () => _cat.ReadMicrophoneGain());
                return;
            case "mic.eq":
                await WriteAndConfirm(() => _cat.SetMicrophoneEqualizerEnabled(target == 1),
                    () => _cat.ReadMicrophoneEqualizerEnabled() ? 1 : 0);
                return;
            case "amc.level":
                await WriteAndConfirm(() => _cat.SetAmcLevel(target), _cat.ReadAmcLevel);
                return;
            case "proc.level":
                await ApplyPresetProcessorLevelAsync(target, connection);
                return;
            default:
                await ApplyPresetFilterAsync(id, target, connection);
                return;
        }

        async Task WriteAndConfirm<T>(Action write, Func<T> read) where T : struct, IConvertible
        {
            var actual = await RunCatAsync(() =>
            {
                write();
                return read();
            }, connection.Token, InReceive);
            Confirm(Convert.ToDecimal(actual), value);
        }
    }

    private async Task ApplyPresetNoiseLevelAsync(bool dnr, int target, CancellationTokenSource connection)
    {
        var confirmed = dnr ? _confirmedDigitalNoiseReductionLevel : _confirmedNoiseBlankerLevel;
        if (confirmed == target && (dnr ? !IsDigitalNoiseReductionUpdating : !IsNoiseBlankerUpdating)) return;
        if (dnr) _confirmedDigitalNoiseReductionLevel = null;
        else _confirmedNoiseBlankerLevel = null;

        var command = dnr ? "RL" : "NL";
        var actual = await RunCatTaskAsync(async () =>
        {
            var level = await WriteAndReadNoiseLevelAsync();
            if (level == target) return level;

            // CAT can reject an absolute write while the previous setting is settling.
            // Retry the write only when the radio actually reported a different level.
            await WaitForFilterCommandSpacingAsync(connection.Token);
            return await WriteAndReadNoiseLevelAsync();
        }, connection.Token, () => CanApplyPreset(connection)
            && (dnr ? !IsDigitalNoiseReductionUpdating : !IsNoiseBlankerUpdating));
        Confirm(actual, target);

        async Task<int> WriteAndReadNoiseLevelAsync()
        {
            if (!CanApplyPreset(connection)) throw new OperationCanceledException();
            if (dnr) _cat.SetDigitalNoiseReductionLevel(target);
            else _cat.SetNoiseBlankerLevel(target);
            await WaitForFilterCommandSpacingAsync(connection.Token);
            if (!CanApplyPreset(connection)) throw new OperationCanceledException();
            try
            {
                return _cat.ReadNoiseControlLevel(command);
            }
            catch (TimeoutException) when (CanApplyPreset(connection))
            {
                return _cat.ReadNoiseControlLevel(command);
            }
        }
    }

    private async Task ApplyPresetProcessorLevelAsync(int target, CancellationTokenSource connection)
    {
        if (target == 0 && ProcessorEnabled == false && !_processorChangeRunning) return;
        bool CanSetLevel() => target == 0
            || (TransmitVfo == 0 ? _mainModeCode : TransmitVfo == 1 ? _subModeCode : null) is '1' or '2';
        if (!CanSetLevel())
            throw new InvalidOperationException(Localize("Poziom PROC wymaga trybu SSB.", "Setting the PROC level requires SSB mode."));

        CancelPendingProcessorAdjustment();
        var actual = await RunCatAsync(() =>
        {
            _cat.SetProcessorLevel(target);
            // SetProcessorLevel(0) already confirmed OFF using PR0.
            return target == 0 ? 0 : _cat.ReadProcessorLevel();
        }, connection.Token, () => CanApplyPreset(connection) && CanSetLevel());

        if (target == 0 && ReferenceEquals(connection, _catOperationsCancellation))
            ProcessorLevel = 0;
        Confirm(actual, target);
    }

    private async Task ApplyPresetFilterAsync(string id, int value, CancellationTokenSource connection)
    {
        if (GetReceiveVfo() is not int vfo || GetReceiveModeCode() is not char mode)
            throw new InvalidOperationException(Localize("Nieznany tryb odbiornika.", "The receive mode is unknown."));

        var widthCode = id == "filter.width"
            ? GetSupportedReceiverFilterWidthCodes(mode).FirstOrDefault(code => GetWidthHz(code, mode) == value, -1)
            : 0;
        if (widthCode < 0)
            throw new InvalidOperationException(Localize("Szerokość niedostępna w wybranym trybie.", "The selected width is unavailable in this mode."));

        CancelPendingReceiverFilterAdjustment();
        var actual = await RunCatTaskAsync(async () =>
        {
            switch (id)
            {
                case "filter.width": _cat.SetReceiverFilterWidth(vfo, widthCode); break;
                case "filter.shift": _cat.SetIfShift(vfo, value); break;
                case "filter.notch": _cat.SetManualNotchEnabled(vfo, value == 1); break;
                case "filter.notchHz": _cat.SetManualNotchFrequency(vfo, value); break;
                case "filter.contour": _cat.SetContourEnabled(vfo, value == 1); break;
                case "filter.contourHz": _cat.SetContourFrequency(vfo, value); break;
                default: throw new InvalidOperationException($"Unknown preset parameter '{id}'.");
            }

            await WaitForFilterCommandSpacingAsync(connection.Token);
            return _cat.ReadReceiverFilterValue(vfo, id, publish: true);
        }, connection.Token, () => CanApplyPreset(connection) && GetReceiveVfo() == vfo && GetReceiveModeCode() == mode);
        Confirm(id == "filter.width" ? GetWidthHz(actual, mode) : actual, value);
    }

    private static void Confirm(decimal? actual, decimal target)
    {
        if (actual != target)
            throw new InvalidOperationException(Localize(
                $"Radio nie potwierdziło żądanej wartości ({target}).",
                $"The radio did not confirm the requested value ({target})."));
    }
}
