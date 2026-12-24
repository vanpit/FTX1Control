using System;
using System.Runtime.CompilerServices;
using FTX1Control.Services;

namespace FTX1Control.ViewModels;

public partial class MainViewModel
{
    private HarmonicAnalysisSettings _ssbHarmonic = new();
    internal HarmonicAnalysisSettings SsbHarmonicSettings => _ssbHarmonic;

    public bool SsbHceEnabled
    {
        get => _ssbHarmonic.Enabled;
        set => UpdateSsbHarmonic(_ssbHarmonic with { Enabled = value });
    }

    public bool SsbHceCorrectCarrier
    {
        get => _ssbHarmonic.CorrectCarrier;
        set => UpdateSsbHarmonic(_ssbHarmonic with { CorrectCarrier = value });
    }

    public int SsbHceSearchRadiusHz
    {
        get => _ssbHarmonic.SearchRadiusHz;
        set => UpdateSsbHarmonic(_ssbHarmonic with { SearchRadiusHz = value });
    }

    public int SsbHceMinimumPitchHz
    {
        get => _ssbHarmonic.MinimumPitchHz;
        set => UpdateSsbHarmonic(_ssbHarmonic with { MinimumPitchHz = value });
    }

    public int SsbHceMaximumPitchHz
    {
        get => _ssbHarmonic.MaximumPitchHz;
        set => UpdateSsbHarmonic(_ssbHarmonic with { MaximumPitchHz = value });
    }

    public int SsbHceMinimumHarmonics
    {
        get => _ssbHarmonic.MinimumHarmonics;
        set => UpdateSsbHarmonic(_ssbHarmonic with { MinimumHarmonics = value });
    }

    public double SsbHceWindowSeconds
    {
        get => _ssbHarmonic.WindowSeconds;
        set => UpdateSsbHarmonic(_ssbHarmonic with { WindowSeconds = value });
    }

    public double SsbHceMinimumWindowSeconds => HarmonicAnalysisSettings.MinimumWindowFor(_ssbHarmonic.AnalysesPerSecond);

    public int SsbHceMinimumCarrierConfidence
    {
        get => _ssbHarmonic.MinimumCarrierConfidence;
        set => UpdateSsbHarmonic(_ssbHarmonic with { MinimumCarrierConfidence = value });
    }

    public int SsbHceHoldSeconds
    {
        get => _ssbHarmonic.HoldSeconds;
        set => UpdateSsbHarmonic(_ssbHarmonic with { HoldSeconds = value });
    }

    public int SsbHceSpeechLowHz
    {
        get => _ssbHarmonic.SpeechLowHz;
        set => UpdateSsbHarmonic(_ssbHarmonic with { SpeechLowHz = value });
    }

    public int SsbHceSpeechHighHz
    {
        get => _ssbHarmonic.SpeechHighHz;
        set => UpdateSsbHarmonic(_ssbHarmonic with { SpeechHighHz = value });
    }

    public int SsbHceMinimumPeakSnrDb
    {
        get => _ssbHarmonic.MinimumPeakSnrDb;
        set => UpdateSsbHarmonic(_ssbHarmonic with { MinimumPeakSnrDb = value });
    }

    public int SsbHceFitToleranceHz
    {
        get => _ssbHarmonic.FitToleranceHz;
        set => UpdateSsbHarmonic(_ssbHarmonic with { FitToleranceHz = value });
    }

    public int SsbHceMinimumObservationMilliseconds
    {
        get => _ssbHarmonic.MinimumObservationMilliseconds;
        set => UpdateSsbHarmonic(_ssbHarmonic with { MinimumObservationMilliseconds = value });
    }

    public int SsbHceMaximumObservationMilliseconds =>
        Math.Min(3000, (int)Math.Round(_ssbHarmonic.WindowSeconds * 1000));

    public int SsbHceMinimumPitchSpreadHz
    {
        get => _ssbHarmonic.MinimumPitchSpreadHz;
        set => UpdateSsbHarmonic(_ssbHarmonic with { MinimumPitchSpreadHz = value });
    }

    public int SsbHceAnalysesPerSecond
    {
        get => _ssbHarmonic.AnalysesPerSecond;
        set => UpdateSsbHarmonic(_ssbHarmonic with { AnalysesPerSecond = value });
    }

    public bool SsbHceFilterSpeech
    {
        get => _ssbHarmonic.FilterSpeech;
        set => UpdateSsbHarmonic(_ssbHarmonic with { FilterSpeech = value });
    }

    public double SsbHceMinimumSpeechConfidence
    {
        get => _ssbHarmonic.MinimumSpeechConfidence;
        set => UpdateSsbHarmonic(_ssbHarmonic with { MinimumSpeechConfidence = (int)Math.Round(value) });
    }

    private bool _ssbHceAudioEnabled;
    internal string HceStatsPath => _sdrSpectrumSettingsStore.HceStatsPath;
    private int _ssbHceAgreementHz = 20;
    private static int NormalizeAgreement(int hz) => (Math.Clamp(hz, 5, 50) + 2) / 5 * 5;

    public bool SsbHceAudioEnabled
    {
        get => _ssbHceAudioEnabled;
        set { if (SetProperty(ref _ssbHceAudioEnabled, value)) SaveSdrSpectrumSettings(); }
    }

    public int SsbHceAgreementHz
    {
        get => _ssbHceAgreementHz;
        set
        {
            if (SetProperty(ref _ssbHceAgreementHz, NormalizeAgreement(value))) SaveSdrSpectrumSettings();
            if (_ssbHceAgreementHz != value) OnPropertyChanged();
        }
    }

    internal void ResetSsbHarmonicSettings()
    {
        SsbHceAudioEnabled = false;
        SsbHceAgreementHz = 20;
        UpdateSsbHarmonic(new HarmonicAnalysisSettings());
    }

    private void UpdateSsbHarmonic(HarmonicAnalysisSettings updated, [CallerMemberName] string? property = null)
    {
        var previous = _ssbHarmonic;
        _ssbHarmonic = updated.Normalize();
        if (previous == _ssbHarmonic)
        {
            if (updated != _ssbHarmonic && property is not null)
                OnPropertyChanged(property);
            return;
        }
        SaveSdrSpectrumSettings();
        if (previous.Enabled != _ssbHarmonic.Enabled) OnPropertyChanged(nameof(SsbHceEnabled));
        if (previous.CorrectCarrier != _ssbHarmonic.CorrectCarrier) OnPropertyChanged(nameof(SsbHceCorrectCarrier));
        if (previous.SearchRadiusHz != _ssbHarmonic.SearchRadiusHz) OnPropertyChanged(nameof(SsbHceSearchRadiusHz));
        if (previous.MinimumPitchHz != _ssbHarmonic.MinimumPitchHz) OnPropertyChanged(nameof(SsbHceMinimumPitchHz));
        if (previous.MaximumPitchHz != _ssbHarmonic.MaximumPitchHz) OnPropertyChanged(nameof(SsbHceMaximumPitchHz));
        if (previous.MinimumHarmonics != _ssbHarmonic.MinimumHarmonics) OnPropertyChanged(nameof(SsbHceMinimumHarmonics));
        if (previous.WindowSeconds != _ssbHarmonic.WindowSeconds)
        {
            OnPropertyChanged(nameof(SsbHceWindowSeconds));
            OnPropertyChanged(nameof(SsbHceMaximumObservationMilliseconds));
        }
        if (previous.MinimumCarrierConfidence != _ssbHarmonic.MinimumCarrierConfidence) OnPropertyChanged(nameof(SsbHceMinimumCarrierConfidence));
        if (previous.HoldSeconds != _ssbHarmonic.HoldSeconds) OnPropertyChanged(nameof(SsbHceHoldSeconds));
        if (previous.SpeechLowHz != _ssbHarmonic.SpeechLowHz) OnPropertyChanged(nameof(SsbHceSpeechLowHz));
        if (previous.SpeechHighHz != _ssbHarmonic.SpeechHighHz) OnPropertyChanged(nameof(SsbHceSpeechHighHz));
        if (previous.MinimumPeakSnrDb != _ssbHarmonic.MinimumPeakSnrDb) OnPropertyChanged(nameof(SsbHceMinimumPeakSnrDb));
        if (previous.FitToleranceHz != _ssbHarmonic.FitToleranceHz) OnPropertyChanged(nameof(SsbHceFitToleranceHz));
        if (previous.MinimumObservationMilliseconds != _ssbHarmonic.MinimumObservationMilliseconds) OnPropertyChanged(nameof(SsbHceMinimumObservationMilliseconds));
        if (previous.MinimumPitchSpreadHz != _ssbHarmonic.MinimumPitchSpreadHz) OnPropertyChanged(nameof(SsbHceMinimumPitchSpreadHz));
        if (previous.AnalysesPerSecond != _ssbHarmonic.AnalysesPerSecond)
        {
            OnPropertyChanged(nameof(SsbHceAnalysesPerSecond));
            OnPropertyChanged(nameof(SsbHceMinimumWindowSeconds));
        }
        if (previous.FilterSpeech != _ssbHarmonic.FilterSpeech) OnPropertyChanged(nameof(SsbHceFilterSpeech));
        if (previous.MinimumSpeechConfidence != _ssbHarmonic.MinimumSpeechConfidence) OnPropertyChanged(nameof(SsbHceMinimumSpeechConfidence));
        OnPropertyChanged(nameof(SsbHarmonicSettings));
    }
}
