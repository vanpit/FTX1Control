using System;
using System.Runtime.CompilerServices;
using CommunityToolkit.Mvvm.ComponentModel;
using FTX1Control.Services;

namespace FTX1Control.ViewModels;

public sealed class SsbDiagnosticLayersViewModel : ObservableObject
{
    public SsbDiagnosticLayers Layers { get; private set; } = new();
    internal event Action? Changed;

    internal void Load(SsbDiagnosticLayers layers)
    {
        Layers = layers;
        OnPropertyChanged(string.Empty);
    }

    private void Set(SsbDiagnosticLayers layers, [CallerMemberName] string? name = null)
    {
        if (Layers == layers)
            return;
        Layers = layers;
        OnPropertyChanged(name);
        Changed?.Invoke();
    }

    public bool LiveFft { get => Layers.LiveFft; set => Set(Layers with { LiveFft = value }); }
    public bool Aggregated { get => Layers.Aggregated; set => Set(Layers with { Aggregated = value }); }
    public bool Smoothed { get => Layers.Smoothed; set => Set(Layers with { Smoothed = value }); }
    public bool MatchScore { get => Layers.MatchScore; set => Set(Layers with { MatchScore = value }); }
    public bool Leakage { get => Layers.Leakage; set => Set(Layers with { Leakage = value }); }
    public bool EdgeScore { get => Layers.EdgeScore; set => Set(Layers with { EdgeScore = value }); }
    public bool Accepted { get => Layers.Accepted; set => Set(Layers with { Accepted = value }); }
    public bool BeforeSelection { get => Layers.BeforeSelection; set => Set(Layers with { BeforeSelection = value }); }
    public bool ClassificationRejected { get => Layers.ClassificationRejected; set => Set(Layers with { ClassificationRejected = value }); }
    public bool NmsRejected { get => Layers.NmsRejected; set => Set(Layers with { NmsRejected = value }); }
    public bool StabilizationBlocked { get => Layers.StabilizationBlocked; set => Set(Layers with { StabilizationBlocked = value }); }
    public bool Tracks { get => Layers.Tracks; set => Set(Layers with { Tracks = value }); }
    public bool Regions { get => Layers.Regions; set => Set(Layers with { Regions = value }); }
    public bool Tooltip { get => Layers.Tooltip; set => Set(Layers with { Tooltip = value }); }
    public bool Legend { get => Layers.Legend; set => Set(Layers with { Legend = value }); }
    public bool NoiseFloor { get => Layers.NoiseFloor; set => Set(Layers with { NoiseFloor = value }); }
    public bool EnergyRegions { get => Layers.EnergyRegions; set => Set(Layers with { EnergyRegions = value }); }
    public bool NoiseRelativeEdgeContrast { get => Layers.NoiseRelativeEdgeContrast; set => Set(Layers with { NoiseRelativeEdgeContrast = value }); }
    public bool ContextualMatchScore { get => Layers.ContextualMatchScore; set => Set(Layers with { ContextualMatchScore = value }); }
    public bool ContextualCandidates { get => Layers.ContextualCandidates; set => Set(Layers with { ContextualCandidates = value }); }
    public bool ContextualAccepted { get => Layers.ContextualAccepted; set => Set(Layers with { ContextualAccepted = value }); }
    public bool LevelScore { get => Layers.LevelScore; set => Set(Layers with { LevelScore = value }); }
    public bool EffectiveLevelScore { get => Layers.EffectiveLevelScore; set => Set(Layers with { EffectiveLevelScore = value }); }
    public bool ShapeConfidence { get => Layers.ShapeConfidence; set => Set(Layers with { ShapeConfidence = value }); }
    public bool OnsetScore { get => Layers.OnsetScore; set => Set(Layers with { OnsetScore = value }); }
    public bool OccupiedScore { get => Layers.OccupiedScore; set => Set(Layers with { OccupiedScore = value }); }
    public bool AsymmetryScore { get => Layers.AsymmetryScore; set => Set(Layers with { AsymmetryScore = value }); }
    public bool TrendScore { get => Layers.TrendScore; set => Set(Layers with { TrendScore = value }); }
    public bool ReturnScore { get => Layers.ReturnScore; set => Set(Layers with { ReturnScore = value }); }
    public bool BaselineMatchScore { get => Layers.BaselineMatchScore; set => Set(Layers with { BaselineMatchScore = value }); }
    public bool TemporalScore { get => Layers.TemporalScore; set => Set(Layers with { TemporalScore = value }); }
    public bool TemporalPeakScore { get => Layers.TemporalPeakScore; set => Set(Layers with { TemporalPeakScore = value }); }
    public bool TemporalConfidence { get => Layers.TemporalConfidence; set => Set(Layers with { TemporalConfidence = value }); }
    public bool TemporalFrequencyStability { get => Layers.TemporalFrequencyStability; set => Set(Layers with { TemporalFrequencyStability = value }); }
    public bool TemporalMatchScore { get => Layers.TemporalMatchScore; set => Set(Layers with { TemporalMatchScore = value }); }
    public bool TemporalConfirmations { get => Layers.TemporalConfirmations; set => Set(Layers with { TemporalConfirmations = value }); }
    public bool TemporalCandidates { get => Layers.TemporalCandidates; set => Set(Layers with { TemporalCandidates = value }); }
    public bool TemporalRejected { get => Layers.TemporalRejected; set => Set(Layers with { TemporalRejected = value }); }
    public bool TemporalAccepted { get => Layers.TemporalAccepted; set => Set(Layers with { TemporalAccepted = value }); }
    public bool TemporalDetections { get => Layers.TemporalDetections; set => Set(Layers with { TemporalDetections = value }); }
}
