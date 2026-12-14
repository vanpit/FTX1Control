using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using FTX1Control.Services;

namespace FTX1Control.ViewModels;

public sealed class AlertOptionViewModel : ObservableObject
{
    private AlertPresentation _value;
    private readonly Action _changed;

    internal AlertOptionViewModel(string name, bool trxSupported, bool osdSupported, bool dynamicPriority,
        AlertPresentation value, Action changed, bool prioritySupported = true)
    {
        Name = name;
        TrxSupported = trxSupported;
        OsdSupported = osdSupported;
        DynamicPriority = dynamicPriority;
        PrioritySupported = prioritySupported;
        _value = value;
        _changed = changed;
    }

    public string Name { get; }
    public bool TrxSupported { get; }
    public bool OsdSupported { get; }
    public bool DynamicPriority { get; }
    public bool PrioritySupported { get; }
    public bool FixedPriority => !DynamicPriority && PrioritySupported;
    internal AlertPresentation Value => _value;
    public bool Lcd { get => _value.Lcd; set => Change(_value with { Lcd = value }); }
    public bool Trx { get => _value.Trx; set => Change(_value with { Trx = value }); }
    public bool Osd { get => _value.Osd; set => Change(_value with { Osd = value }); }
    public int Priority
    {
        get => _value.High ? 1 : 0;
        set
        {
            if (value is 0 or 1) Change(_value with { High = value == 1 });
        }
    }

    private void Change(AlertPresentation value)
    {
        if (_value == value) return;
        _value = value;
        OnPropertyChanged(nameof(Lcd));
        OnPropertyChanged(nameof(Trx));
        OnPropertyChanged(nameof(Osd));
        OnPropertyChanged(nameof(Priority));
        _changed();
    }

    internal void Reset(AlertPresentation value) => Change(value);
}

public sealed class AlertSettingsViewModel : ObservableObject
{
    private readonly AlertSettingsStore _store;
    private bool _restoring;
    private string _error = string.Empty;

    internal AlertSettingsViewModel(AlertSettingsStore store)
    {
        _store = store;
        AlertSettings settings;
        try { settings = store.Load(); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or JsonException or InvalidDataException)
        {
            Trace.TraceError($"Unable to read alert settings: {exception}");
            settings = AlertSettings.Default;
            _error = exception.Message;
        }
        CatDisconnect = new("CAT Disconnect", false, false, false, settings.CatDisconnect, Changed);
        CatError = new("CAT Error", false, false, false, settings.CatError, Changed);
        Swr = new("HI-SWR", false, true, true, settings.Swr, Changed);
        Power = new("DATA-U TX Power", true, false, false, settings.Power, Changed);
        Noise = new("Digi NB DNR", true, false, false, settings.Noise, Changed);
        Sub = new("TRX ON SUB", true, false, false, settings.Sub, Changed);
        Sdr = new("NO SDR DATA", false, false, false, settings.Sdr, Changed);
        OutOfHamBand = new("OUT OF HAM BAND", true, false, false,
            settings.OutOfHamBand, Changed, prioritySupported: false);
        TunerOff = new("TUNER OFF", true, true, false, settings.TunerOff, Changed);
        Options = new[] { TunerOff, CatDisconnect, CatError, Swr, Power, Noise, Sub, Sdr, OutOfHamBand };
        RestoreDefaultsCommand = new RelayCommand(RestoreDefaults);
    }

    public AlertOptionViewModel CatDisconnect { get; }
    public AlertOptionViewModel CatError { get; }
    public AlertOptionViewModel Swr { get; }
    public AlertOptionViewModel Power { get; }
    public AlertOptionViewModel Noise { get; }
    public AlertOptionViewModel Sub { get; }
    public AlertOptionViewModel Sdr { get; }
    public AlertOptionViewModel OutOfHamBand { get; }
    public AlertOptionViewModel TunerOff { get; }
    public IReadOnlyList<AlertOptionViewModel> Options { get; }
    public IRelayCommand RestoreDefaultsCommand { get; }
    public string Error => _error;
    public bool HasError => _error.Length != 0;
    internal event Action? PresentationChanged;

    private void Changed()
    {
        if (_restoring) return;
        PresentationChanged?.Invoke();
        try
        {
            _store.Save(new AlertSettings(CatDisconnect.Value, CatError.Value, Swr.Value,
                Power.Value, Noise.Value, Sub.Value, Sdr.Value)
            {
                OutOfHamBand = OutOfHamBand.Value,
                TunerOff = TunerOff.Value
            });
            _error = string.Empty;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
        {
            Trace.TraceError($"Unable to save alert settings: {exception}");
            _error = exception.Message;
        }
        OnPropertyChanged(nameof(Error));
        OnPropertyChanged(nameof(HasError));
    }

    private void RestoreDefaults()
    {
        var defaults = AlertSettings.Default;
        _restoring = true;
        try
        {
            CatDisconnect.Reset(defaults.CatDisconnect);
            CatError.Reset(defaults.CatError);
            Swr.Reset(defaults.Swr);
            Power.Reset(defaults.Power);
            Noise.Reset(defaults.Noise);
            Sub.Reset(defaults.Sub);
            Sdr.Reset(defaults.Sdr);
            OutOfHamBand.Reset(defaults.OutOfHamBand);
            TunerOff.Reset(defaults.TunerOff);
        }
        finally { _restoring = false; }
        Changed();
    }
}
