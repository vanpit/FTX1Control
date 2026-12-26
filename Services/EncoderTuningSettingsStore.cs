using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Security;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FTX1Control.Services;

[Flags]
internal enum EncoderModifiers
{
    None = 0, Shift = 1, Control = 2, Alt = 4, Windows = 8, AltGr = 16
}

// Preserve the two slow-stage values stored under their former modifier names.
internal sealed record EncoderTuningSettings(int NormalHz = 500,
    [property: JsonPropertyName("AltHz")] int ControlHz = 100,
    [property: JsonPropertyName("AltControlHz")] int AltHz = 10, int ShiftHz = 3000,
    EncoderModifiers FastModifiers = EncoderModifiers.Alt,
    EncoderModifiers SlowModifiers = EncoderModifiers.Control,
    EncoderModifiers FineModifiers = EncoderModifiers.Control | EncoderModifiers.Alt,
    EncoderModifiers MainVolumeModifiers = EncoderModifiers.Shift | EncoderModifiers.Alt,
    EncoderModifiers SubVolumeModifiers = EncoderModifiers.Shift | EncoderModifiers.Control,
    int EncoderOverrideTimeoutSeconds = 3,
    bool DisableEncoderTuningForDataU = false,
    int ResolutionDivider = 100,
    int CatTuningIntervalMilliseconds = 50,
    bool EncoderOsdEnabled = true,
    bool TuningSpectrumEnabled = true,
    string? AudioInputDeviceId = null,
    int AudioChannel = 0,
    int TuningOsdDurationSeconds = 10,
    int TuningResolutionDivider = 100,
    EncoderModifiers TuningOsdShortcutModifiers = EncoderModifiers.Windows | EncoderModifiers.Shift,
    SpectrumGainMode SpectrumGainMode = SpectrumGainMode.Auto,
    int ManualSpectrumGainDb = 6,
    int AutoSpectrumMaxGainDb = 18,
    bool EncoderAutoCenterEnabled = true,
    int EncoderIdleTimeoutMilliseconds = 500,
    int RfPassbandHighlightIntensity = 15,
    bool RfPassbandBoundaryLinesEnabled = true,
    RfPassbandColorScheme RfPassbandColorScheme = RfPassbandColorScheme.Default,
    bool TransmitOsdEnabled = true,
    int TransmitOsdPostTxMilliseconds = 1500,
    int TransmitPeakHoldMilliseconds = 1000,
    bool TransmitTimerEnabled = true,
    bool TransmitHiSwrBorderEnabled = true,
    bool SsbDetectionListEnabled = true,
    SsbDetectionOsdSortOrder SsbDetectionOsdSortOrder = SsbDetectionOsdSortOrder.Frequency,
    bool SsbDetectionOsdLimitEnabled = false,
    int SsbDetectionOsdMaximumItems = 10,
    SsbDetectionBandPlanFilter SsbDetectionOsdBandPlanFilter = SsbDetectionBandPlanFilter.None,
    bool SsbDetectionOsdHamBandsOnly = true,
    bool SsbDetectionConfidenceFilterEnabled = false,
    int SsbDetectionMinimumConfidencePercent = 70,
    bool SsbAcquisitionShowOsd = false,
    string? SsbAcquisitionOutputFolder = null,
    bool SsbAcquisitionStartAutomatically = false,
    int SsbAcquisitionMaximumSessionMinutes = 60,
    int SsbAcquisitionMaximumSessionGigabytes = 5,
    int SsbAcquisitionBeforeEventSeconds = 10,
    int SsbAcquisitionAfterEventSeconds = 5,
    bool SsbAcquisitionCompressData = true,
    bool SsbAcquisitionNewBasicDetections = true,
    bool SsbAcquisitionContextualDetections = true,
    bool SsbAcquisitionTemporalDetections = true,
    bool SsbAcquisitionClassifierDisagreements = true,
    bool SsbAcquisitionNearAcceptanceThreshold = true,
    bool SsbAcquisitionNmsConflicts = true,
    bool SsbAcquisitionStabilizationBlocks = true,
    bool SsbAcquisitionRelocations = true,
    bool SsbAcquisitionCandidateClusters = true,
    bool SsbAcquisitionRandomSpectrumSamples = true,
    bool IsAlwaysOnTop = true,
    EncoderModifiers SsbSeekModifiers = EncoderModifiers.None,
    EncoderModifiers PinOsdShortcut = EncoderModifiers.Control | EncoderModifiers.AltGr,
    EncoderModifiers CancelFramesShortcut = EncoderModifiers.None,
    bool HamBandPanoramaEnabled = false,
    int BandPanoramaWaterfallSpeed = 20,
    int TuningOverlayWaterfallSpeed = 40)
{
    public int GamingGlowIntensity { get; init; } = 35;
    public int GamingColorScheme { get; init; } = 0;
    public int GamingIdleOpacity { get; init; } = 30;
    public int GamingActiveOpacity { get; init; } = 80;
    public int GamingOsdMode { get; init; }
    public bool EscapeHidesOsd { get; init; } = true;
    public bool BandSelectionOsdVisible { get; init; } = true;
    public Dictionary<string, int>? BandLastFrequencies { get; init; }
    public int SsbDetectionStartupDelaySeconds { get; init; } = 4;
    public EncoderModifiers SendCallsignShortcut { get; init; } = EncoderModifiers.None;
    public EncoderModifiers HudPinShortcut { get; init; } = EncoderKeyboardStateTracker.WithShortcutKey(
        EncoderModifiers.Control | EncoderModifiers.Alt, 0x50); // P
    public EncoderModifiers BandSelectModifiers { get; init; } =
        EncoderModifiers.Control | EncoderModifiers.Alt | EncoderModifiers.Shift;
    public EncoderModifiers RemovePinnedFrequencyShortcut { get; init; } = EncoderModifiers.None;
}

internal sealed class EncoderTuningSettingsStore
{
    public const int MaximumStepHz = 100_000;
    private readonly string _path;

    public EncoderTuningSettingsStore(string path) => _path = path;

    public static EncoderTuningSettingsStore CreateDefault() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control", "encoder-tuning.json"));

    public static bool IsValid(EncoderTuningSettings settings) =>
        settings.GamingOsdMode is >= 0 and <= 2
        && settings.GamingColorScheme is 0 or 1
        && settings.GamingIdleOpacity is >= 10 and <= 100 && settings.GamingIdleOpacity % 5 == 0
        && settings.GamingActiveOpacity is >= 10 and <= 100 && settings.GamingActiveOpacity % 5 == 0
        && settings.GamingGlowIntensity is >= 0 and <= 100
        && settings.NormalHz is >= 1 and <= MaximumStepHz
        && settings.AltHz is >= 1 and <= MaximumStepHz
        && settings.ControlHz is >= 1 and <= MaximumStepHz
        && settings.ShiftHz is >= 1 and <= MaximumStepHz
        && settings.EncoderOverrideTimeoutSeconds is >= 1 and <= 10
        && settings.CatTuningIntervalMilliseconds is >= 10 and <= 1000
        && settings.TuningOsdDurationSeconds is >= 1 and <= 60
        && settings.AudioChannel is >= 0 and <= 1
        && Enum.IsDefined(settings.SpectrumGainMode)
        && settings.ManualSpectrumGainDb is >= 0 and <= 30
        && settings.AutoSpectrumMaxGainDb is >= 0 and <= 30
        && settings.ResolutionDivider is >= 1 and <= 1000
        && settings.TuningResolutionDivider is >= 1 and <= 1000
        && settings.EncoderIdleTimeoutMilliseconds is >= 100 and <= 2000
        && settings.RfPassbandHighlightIntensity is >= 0 and <= 100
        && settings.RfPassbandHighlightIntensity % 5 == 0
        && settings.BandPanoramaWaterfallSpeed is >= 1 and <= 40
        && settings.TuningOverlayWaterfallSpeed is >= 1 and <= 40
        && settings.SsbDetectionStartupDelaySeconds is >= 0 and <= 10
        && settings.TransmitOsdPostTxMilliseconds is >= 0 and <= 5000
        && settings.TransmitPeakHoldMilliseconds is >= 0 and <= 5000
        && Enum.IsDefined(settings.SsbDetectionOsdSortOrder)
        && settings.SsbDetectionOsdMaximumItems is >= 1 and <= 100
        && settings.SsbDetectionMinimumConfidencePercent is >= 0 and <= 100
        && Enum.IsDefined(settings.SsbDetectionOsdBandPlanFilter)
        && settings.SsbAcquisitionMaximumSessionMinutes is 0 or 15 or 30 or 60 or 120
        && settings.SsbAcquisitionMaximumSessionGigabytes is 1 or 2 or 5 or 10 or 20 or 50
        && settings.SsbAcquisitionBeforeEventSeconds is >= 5 and <= 30
        && settings.SsbAcquisitionAfterEventSeconds is >= 0 and <= 15
        && Enum.IsDefined(settings.RfPassbandColorScheme)
        && EncoderKeyboardStateTracker.IsValidShortcut(settings.TuningOsdShortcutModifiers)
        && EncoderKeyboardStateTracker.IsValidShortcut(settings.PinOsdShortcut)
        && EncoderKeyboardStateTracker.IsValidShortcut(settings.CancelFramesShortcut)
        && EncoderKeyboardStateTracker.IsValidShortcut(settings.SendCallsignShortcut)
        && EncoderKeyboardStateTracker.IsValidShortcut(settings.RemovePinnedFrequencyShortcut)
        && (settings.PinOsdShortcut == EncoderModifiers.None
            || settings.PinOsdShortcut != settings.TuningOsdShortcutModifiers)
        && (settings.CancelFramesShortcut == EncoderModifiers.None
            || settings.CancelFramesShortcut != settings.TuningOsdShortcutModifiers
                && settings.CancelFramesShortcut != settings.PinOsdShortcut)
        && (settings.SendCallsignShortcut == EncoderModifiers.None
            || settings.SendCallsignShortcut != settings.TuningOsdShortcutModifiers
                && settings.SendCallsignShortcut != settings.PinOsdShortcut
                && settings.SendCallsignShortcut != settings.CancelFramesShortcut
                && settings.SendCallsignShortcut != settings.RemovePinnedFrequencyShortcut)
        && (settings.RemovePinnedFrequencyShortcut == EncoderModifiers.None
            || settings.RemovePinnedFrequencyShortcut != settings.TuningOsdShortcutModifiers
                && settings.RemovePinnedFrequencyShortcut != settings.PinOsdShortcut
                && settings.RemovePinnedFrequencyShortcut != settings.CancelFramesShortcut
                && settings.RemovePinnedFrequencyShortcut != settings.SendCallsignShortcut)
        && EncoderKeyboardStateTracker.IsValidShortcut(settings.HudPinShortcut)
        && !ConflictsWithExisting(settings, settings.HudPinShortcut)
        && !ConflictsWithExisting(settings, settings.BandSelectModifiers)
        && (settings.HudPinShortcut == EncoderModifiers.None || settings.HudPinShortcut != settings.BandSelectModifiers)
        && ValidModifiers(settings);

    private static bool ConflictsWithExisting(EncoderTuningSettings s, EncoderModifiers value) =>
        value != EncoderModifiers.None && (value == s.FastModifiers || value == s.SlowModifiers
            || value == s.FineModifiers || value == s.MainVolumeModifiers || value == s.SubVolumeModifiers
            || value == s.SsbSeekModifiers || value == s.TuningOsdShortcutModifiers || value == s.PinOsdShortcut
            || value == s.CancelFramesShortcut || value == s.SendCallsignShortcut || value == s.RemovePinnedFrequencyShortcut);

    private static bool ValidModifiers(EncoderTuningSettings settings)
    {
        var modifiers = new[] { settings.FastModifiers, settings.SlowModifiers, settings.FineModifiers,
            settings.MainVolumeModifiers, settings.SubVolumeModifiers, settings.SsbSeekModifiers, settings.BandSelectModifiers };
        var assigned = new HashSet<EncoderModifiers>();
        foreach (var value in modifiers)
        {
            if ((value & ~(EncoderModifiers.Shift | EncoderModifiers.Control | EncoderModifiers.Alt | EncoderModifiers.Windows)) != 0
                || (value != EncoderModifiers.None && !assigned.Add(value)))
                return false;
        }
        return true;
    }

    public EncoderTuningSettings Load()
    {
        string json;
        try { json = File.ReadAllText(_path); }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }

        using var document = JsonDocument.Parse(json);
        var settings = document.RootElement.Deserialize<EncoderTuningSettings>();
        if (settings is not null && document.RootElement.ValueKind == JsonValueKind.Object
            && !document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.SsbDetectionListEnabled), out _))
        {
            settings = settings with { SsbDetectionListEnabled = true };
        }
        if (settings is not null && document.RootElement.ValueKind == JsonValueKind.Object)
        {
            if (!document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.SsbDetectionOsdSortOrder), out _))
                settings = settings with { SsbDetectionOsdSortOrder = SsbDetectionOsdSortOrder.Frequency };
            if (!document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.SsbDetectionOsdLimitEnabled), out _))
                settings = settings with { SsbDetectionOsdLimitEnabled = false };
            if (!document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.SsbDetectionOsdMaximumItems), out _))
                settings = settings with { SsbDetectionOsdMaximumItems = 10 };
            if (!document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.SsbDetectionOsdBandPlanFilter), out _))
                settings = settings with { SsbDetectionOsdBandPlanFilter = SsbDetectionBandPlanFilter.None };
            if (!document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.SsbDetectionOsdHamBandsOnly), out _))
                settings = settings with { SsbDetectionOsdHamBandsOnly = true };
            if (!document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.SsbDetectionConfidenceFilterEnabled), out _))
                settings = settings with { SsbDetectionConfidenceFilterEnabled = false };
            if (!document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.SsbDetectionMinimumConfidencePercent), out _))
                settings = settings with { SsbDetectionMinimumConfidencePercent = 70 };
            if (!document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.SsbAcquisitionShowOsd), out _))
                settings = settings with
                {
                    SsbAcquisitionShowOsd = false,
                    SsbAcquisitionOutputFolder = null,
                    SsbAcquisitionStartAutomatically = false,
                    SsbAcquisitionMaximumSessionMinutes = 60,
                    SsbAcquisitionMaximumSessionGigabytes = 5,
                    SsbAcquisitionBeforeEventSeconds = 10,
                    SsbAcquisitionAfterEventSeconds = 5,
                    SsbAcquisitionCompressData = true,
                    SsbAcquisitionNewBasicDetections = true,
                    SsbAcquisitionContextualDetections = true,
                    SsbAcquisitionTemporalDetections = true,
                    SsbAcquisitionClassifierDisagreements = true,
                    SsbAcquisitionNearAcceptanceThreshold = true,
                    SsbAcquisitionNmsConflicts = true,
                    SsbAcquisitionStabilizationBlocks = true,
                    SsbAcquisitionRelocations = true,
                    SsbAcquisitionCandidateClusters = true,
                    SsbAcquisitionRandomSpectrumSamples = true
                };
            if (!document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.IsAlwaysOnTop), out _))
                settings = settings with { IsAlwaysOnTop = true };
        }
        if (settings is not null && document.RootElement.ValueKind == JsonValueKind.Object
            && document.RootElement.TryGetProperty("AutomaticFrequencyOsdEnabled", out var automaticOsd))
        {
            if (automaticOsd.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                throw new InvalidDataException("Invalid automatic frequency OSD setting.");
            settings = settings with { TuningSpectrumEnabled = settings.TuningSpectrumEnabled && automaticOsd.GetBoolean() };
        }
        if (settings is not null
            && document.RootElement.ValueKind == JsonValueKind.Object
            && !document.RootElement.TryGetProperty(nameof(EncoderTuningSettings.TuningResolutionDivider), out _))
        {
            settings = settings with { TuningResolutionDivider = settings.ResolutionDivider };
        }
        // New defaults must never displace bindings in older profiles.
        if (settings is not null)
        {
            if (ConflictsWithExisting(settings, settings.BandSelectModifiers))
                settings = settings with { BandSelectModifiers = EncoderModifiers.None };
            if (ConflictsWithExisting(settings, settings.HudPinShortcut) || settings.HudPinShortcut == settings.BandSelectModifiers)
                settings = settings with { HudPinShortcut = EncoderModifiers.None };
        }
        if (settings is null || !IsValid(settings))
            throw new InvalidDataException("Invalid encoder tuning settings.");
        return settings;
    }

    public void Save(EncoderTuningSettings settings)
    {
        if (!IsValid(settings)) throw new ArgumentException("Invalid encoder tuning settings.", nameof(settings));
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        var temporaryPath = $"{_path}.{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temporaryPath, JsonSerializer.Serialize(settings));
            File.Move(temporaryPath, _path, overwrite: true);
        }
        finally
        {
            try { File.Delete(temporaryPath); }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or SecurityException)
            {
                Trace.TraceError($"Unable to remove temporary encoder tuning settings: {exception}");
            }
        }
    }
}
