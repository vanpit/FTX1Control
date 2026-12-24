using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed class SsbDiagnosticControl : Control
{
    private static readonly IBrush BackgroundBrush = new SolidColorBrush(Color.Parse("#10253A"));
    private static readonly IBrush AcceptedBrush = new SolidColorBrush(Color.Parse("#52E08A"));
    private static readonly IBrush RejectedBrush = new SolidColorBrush(Color.Parse("#FF6D69"));
    private static readonly IBrush SuppressedBrush = new SolidColorBrush(Color.Parse("#FFB000"));
    private static readonly IBrush BeforeBrush = Brushes.Yellow;
    private static readonly IBrush BlockedBrush = Brushes.DodgerBlue;
    private static readonly IBrush ContextualBrush = new SolidColorBrush(Color.Parse("#40E0D0"));
    private static readonly IBrush TemporalBrush = new SolidColorBrush(Color.Parse("#FF69B4"));
    private static readonly IBrush TemporalScoreBrush = Brushes.Turquoise;
    private static readonly IBrush TemporalConfidenceBrush = Brushes.LightGreen;
    private static readonly IBrush TemporalMatchBrush = new SolidColorBrush(Color.Parse("#DC143C"));
    private static readonly Pen ScorePen = new(new SolidColorBrush(Color.Parse("#6DCAFF")), 1);
    private static readonly Pen ThresholdPen = new(SuppressedBrush, 1, dashStyle: DashStyle.Dash);
    private static readonly Pen FftPen = new(Brushes.Gray, 1);
    private static readonly Pen AggregatedPen = new(Brushes.LightBlue, 1);
    private static readonly Pen SmoothedPen = new(Brushes.DodgerBlue, 1);
    private static readonly Pen LeakagePen = new(Brushes.Orange, 1);
    private static readonly Pen EdgePen = new(Brushes.MediumOrchid, 1);
    private static readonly Pen LevelScorePen = new(new SolidColorBrush(Color.Parse("#FFD166")), 1);
    private static readonly Pen EffectiveLevelScorePen = new(new SolidColorBrush(Color.Parse("#F4A261")), 1);
    private static readonly Pen ShapeConfidencePen = new(new SolidColorBrush(Color.Parse("#80ED99")), 1);
    private static readonly Pen OnsetScorePen = new(new SolidColorBrush(Color.Parse("#FF70A6")), 1);
    private static readonly Pen OccupiedScorePen = new(new SolidColorBrush(Color.Parse("#06D6A0")), 1);
    private static readonly Pen AsymmetryScorePen = new(new SolidColorBrush(Color.Parse("#00BBF9")), 1);
    private static readonly Pen TrendScorePen = new(new SolidColorBrush(Color.Parse("#FEE440")), 1);
    private static readonly Pen ReturnScorePen = new(new SolidColorBrush(Color.Parse("#C77DFF")), 1);
    private static readonly Pen BaselineMatchScorePen = new(new SolidColorBrush(Color.Parse("#E0E0E0")), 1, dashStyle: DashStyle.Dash);
    private readonly SsbDiagnosticPresentation _presentation = new();
    private SsbDiagnosticLayers _layers = new();
    private SsbCandidateDiagnostics? _hovered;
    private Point? _pointerPosition;
    private SsbDiagnosticTooltipWindow? _tooltipWindow;
    private bool _hoverEnabled = true;
    private bool _closed;
    private bool _refreshing;
    private bool _refreshPending;
    private bool _refreshQueued;
    private readonly string?[] _tooltipEvents = new string?[64];
    private int _eventIndex;
    private string? _tooltipText;
    private HarmonicAnalysisResult? _hoveredHarmonic;
    private WriteableBitmap? _frozenWaterfall;
    private SsbDiagnosticProfile? _curveProfile;
    private SsbDiagnosticLayers? _curveLayers;
    private Size _curveSize;
    private double _curveCenter;
    private double _curveWidth;
    private double _curvePlotHeight;
    private bool _curveFrozen;
    private readonly record struct CachedCurve(StreamGeometry? Geometry, Pen Pen, Point[]? Segments = null);
    private readonly record struct CachedComponent(IReadOnlyDictionary<string, double> Source,
        string Name, bool Exists, double Value);
    private readonly record struct CachedSequence<T>(IReadOnlyList<T> Source, T[] Values);
    private List<CachedCurve> _curveGeometries = [];
    private List<CachedComponent> _curveComponents = [];
    private List<CachedSequence<SsbDiagnosticPoint>> _curvePoints = [];
    private List<CachedSequence<double>> _curveSpectra = [];
    private List<CachedSequence<SsbCandidateDiagnostics>> _curveCandidates = [];
    public SsbDiagnosticControl()
    {
        Focusable = false;
        ToolTip.SetServiceEnabled(this, false);
        SizeChanged += (_, _) => RefreshHover();
        DetachedFromVisualTree += (_, _) => CloseTooltip();
    }

    private Point[] CreateTemporalCurve(
        IEnumerable<SsbCandidateDiagnostics> candidates, string name, Func<double, double> transform)
    {
        var points = new List<Point>();
        foreach (var (frequency, value) in TemporalCurve(candidates, name, transform))
        {
            if (!double.IsFinite(value))
                continue;
            var x = X(frequency);
            var y = Y(value);
            points.Add(new Point(x - 1, y));
            points.Add(new Point(x + 1, y));
        }
        return points.ToArray();
    }

    private static IEnumerable<(double Frequency, double Value)> TemporalCurve(
        IEnumerable<SsbCandidateDiagnostics> candidates, string name, Func<double, double> transform)
    {
        foreach (var group in candidates.Where(HasTemporalObservation).OrderBy(candidate => candidate.EdgeHz)
            .GroupBy(candidate => candidate.EdgeHz))
        {
            var values = group.Select(candidate =>
                candidate.Components.TryGetValue(name, out var value) && double.IsFinite(value)
                    ? transform(value) : double.NaN).ToArray();
            yield return (group.Key, values.All(double.IsFinite) ? values.Average() : double.NaN);
        }
    }

    private static bool HasTemporalObservation(SsbCandidateDiagnostics candidate) =>
        candidate.IsTemporal && double.IsFinite(candidate.EdgeHz)
        && candidate.Components.TryGetValue("ObservationCount", out var count)
        && double.IsFinite(count) && count > 0;

    private bool IsTemporalCandidateVisible(SsbCandidateDiagnostics candidate)
    {
        if (!HasTemporalObservation(candidate) || !double.IsFinite(candidate.Score))
            return false;
        if (candidate.Status == SsbCandidateStatus.TemporalAccepted
            && candidate.Components.TryGetValue("TemporalDetection", out var detection) && detection == 1)
            return _layers.TemporalDetections;
        return candidate.Status switch
        {
            SsbCandidateStatus.TemporalAccepted => _layers.TemporalAccepted,
            SsbCandidateStatus.TemporalNmsRejected or SsbCandidateStatus.TemporalRejected => _layers.TemporalRejected,
            _ => _layers.TemporalCandidates
        };
    }

    internal bool HasInteractiveLayers => _layers.Tooltip || _layers.Regions;
    internal SsbDiagnosticTooltipWindow? TooltipWindow => _tooltipWindow;

    internal void SetHoverEnabled(bool enabled)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_closed || _hoverEnabled == enabled) return;
        _hoverEnabled = enabled;
        RecordTooltipEvent(enabled ? "enabled" : "disabled");
        if (!enabled) _pointerPosition = null;
        RefreshHover();
    }

    internal void CloseTooltip()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_closed) return;
        _closed = true;
        _hoverEnabled = false;
        _pointerPosition = null;
        _hovered = null;
        RecordTooltipEvent("disposed");
        if (!_refreshing)
            DisposeTooltipWindow();
        else
            _refreshPending = true;
    }

    internal void RecordTooltipEvent(string message) =>
        _tooltipEvents[_eventIndex++ % _tooltipEvents.Length] = $"{DateTime.UtcNow:O} [{Environment.CurrentManagedThreadId}] {message}";
    private double PlotHeight => Math.Max(1, Bounds.Height - (_presentation.Frozen ? 65 : 0)
        - (_layers.Legend ? 30 : 0));

    internal SsbDiagnosticSnapshot? ExportSnapshot => _presentation.Profile?.Snapshot is { } snapshot
        ? snapshot with { ViewportCenterHz = _presentation.CenterHz, ViewportWidthHz = _presentation.WidthHz,
            PresentationFrozen = _presentation.Frozen } : null;

    internal bool Freeze()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_closed) return false;
        if (!_presentation.Freeze())
            return false;
        BuildFrozenWaterfall();
        RecordTooltipEvent("freeze");
        RefreshHover();
        InvalidateVisual();
        return true;
    }

    internal void Resume()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_closed) return;
        _presentation.Resume();
        _frozenWaterfall?.Dispose();
        _frozenWaterfall = null;
        RecordTooltipEvent("resume");
        RefreshHover();
        InvalidateVisual();
    }

    internal void SetLayers(SsbDiagnosticLayers layers)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_closed) return;
        if (_layers == layers)
            return;
        _layers = layers;
        RecordTooltipEvent($"layers: tooltip={layers.Tooltip}; regions={layers.Regions}");
        RefreshHover();
        InvalidateVisual();
    }

    internal void Update(SsbDiagnosticProfile? profile, double center, double width)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_closed) return;
        if (_presentation.Frozen)
            return;
        if (ReferenceEquals(_presentation.Profile, profile)
            && _presentation.CenterHz == center && _presentation.WidthHz == Math.Max(1, width))
            return;
        if (!ReferenceEquals(_presentation.Profile, profile))
        {
            _curveProfile = null;
            _curveGeometries.Clear();
            _curveComponents.Clear();
            _curvePoints.Clear();
            _curveSpectra.Clear();
            _curveCandidates.Clear();
        }
        _presentation.Update(profile, center, Math.Max(1, width));
        RefreshHover();
        InvalidateVisual();
    }

    private double X(double frequency) =>
        8 + Math.Max(0, Bounds.Width - 16) * (0.5 + (frequency - _presentation.CenterHz) / _presentation.WidthHz);
    private double Y(double value) => (1 - Math.Clamp(value, 0, 1)) * (PlotHeight - 1);
    private static double DbLevel(double db) => (db + 140) / 100;

    private StreamGeometry CreateCurve(IEnumerable<(double Frequency, double Value)> values)
    {
        var geometry = new StreamGeometry();
        using (var path = geometry.Open())
        {
            var started = false;
            foreach (var (frequency, value) in values)
            {
                if (!double.IsFinite(frequency) || !double.IsFinite(value))
                {
                    if (started)
                        path.EndFigure(false);
                    started = false;
                    continue;
                }
                var point = new Point(X(frequency), Y(value));
                if (!started)
                {
                    path.BeginFigure(point, false);
                    started = true;
                }
                else
                    path.LineTo(point);
            }
            if (started)
                path.EndFigure(false);
        }
        return geometry;
    }

    private List<CachedCurve> Curves(SsbDiagnosticProfile profile)
    {
        if (ReferenceEquals(_curveProfile, profile) && _curveLayers == _layers
            && _curveSize == Bounds.Size && _curveCenter == _presentation.CenterHz
            && _curveWidth == _presentation.WidthHz && _curvePlotHeight == PlotHeight
            && _curveFrozen == _presentation.Frozen && CurveComponentsUnchanged()
            && CurveSequencesUnchanged(_curvePoints) && CurveSequencesUnchanged(_curveSpectra)
            && CurveSequencesUnchanged(_curveCandidates))
            return _curveGeometries;

        var curves = new List<CachedCurve>();
        var components = new List<CachedComponent>();
        var points = new List<CachedSequence<SsbDiagnosticPoint>>();
        var spectra = new List<CachedSequence<double>>();
        var candidates = new List<CachedSequence<SsbCandidateDiagnostics>>();
        void Add(IEnumerable<(double Frequency, double Value)> values, Pen pen) =>
            curves.Add(new CachedCurve(CreateCurve(values), pen));

        if (_layers.MatchScore || profile.View != SsbDiagnosticView.MatchScore)
            CaptureMutableSequence(profile.Points, points);
        if (_layers.MatchScore)
        {
            Add(profile.Points.Select(p => ((double)p.FrequencyHz, p.Threshold)), ThresholdPen);
            Add(profile.Points.Select(p => ((double)p.FrequencyHz, p.Shape)), ScorePen);
        }
        if (profile.View != SsbDiagnosticView.MatchScore)
            Add(profile.Points.Select(p => ((double)p.FrequencyHz, PointValue(p))), ScorePen);
        if (profile.Snapshot is { } snapshot)
        {
            void CaptureComponents(IEnumerable<SsbCandidateDiagnostics> candidates, List<string> names)
            {
                if (names.Count == 0)
                    return;
                foreach (var candidate in candidates)
                {
                    if (candidate.Components is SsbDiagnosticValues)
                        continue;
                    foreach (var name in names)
                    {
                        var exists = candidate.Components.TryGetValue(name, out var value);
                        components.Add(new CachedComponent(candidate.Components, name, exists, value));
                    }
                }
            }

            void Spectrum(IReadOnlyList<double> data, Pen pen) => Add(
                data.Select((v, i) => (snapshot.FirstBinCenterHz + i * snapshot.BinSpacingHz, DbLevel(v))), pen);
            void Temporal(bool enabled, string name, Func<double, double> transform, Pen pen)
            {
                if (enabled)
                    curves.Add(new CachedCurve(null, pen, CreateTemporalCurve(profile.TemporalCandidates, name, transform)));
            }

            if (_layers.LiveFft)
            {
                CaptureMutableSequence(snapshot.LiveDbFs, spectra);
                Spectrum(snapshot.LiveDbFs, FftPen);
            }
            if (_layers.Aggregated)
            {
                CaptureMutableSequence(snapshot.AggregatedDbFs, spectra);
                Spectrum(snapshot.AggregatedDbFs, AggregatedPen);
            }
            if (_layers.Smoothed)
            {
                CaptureMutableSequence(snapshot.SmoothedDbFs, spectra);
                Spectrum(snapshot.SmoothedDbFs, SmoothedPen);
            }
            if (_layers.Leakage) Add(ComponentCurve(snapshot.Candidates, "LeakagePenalty", v => v), LeakagePen);
            if (_layers.EdgeScore) Add(ComponentCurve(snapshot.Candidates, "EdgeScore", v => v), EdgePen);
            if (_layers.NoiseFloor) Add(ComponentCurve(snapshot.Candidates, "NoiseDbFs", DbLevel), FftPen);
            if (_layers.NoiseRelativeEdgeContrast)
                Add(ComponentCurve(snapshot.Candidates, "NoiseRelativeEdgeContrastDb", v => Math.Clamp(v / 16, 0, 1)), EdgePen);
            if (_layers.ContextualMatchScore)
                Add(ComponentCurve(snapshot.Candidates, "ContextCorrectedMatchScore", v => v), new Pen(ContextualBrush, 1));
            if (_layers.LevelScore) Add(ComponentCurve(snapshot.Candidates, "LevelScore", v => v), LevelScorePen);
            if (_layers.EffectiveLevelScore) Add(ComponentCurve(snapshot.Candidates, "EffectiveLevelScore", v => v), EffectiveLevelScorePen);
            if (_layers.ShapeConfidence) Add(ComponentCurve(snapshot.Candidates, "ShapeConfidence", v => v), ShapeConfidencePen);
            if (_layers.OnsetScore) Add(ComponentCurve(snapshot.Candidates, "OnsetScore", v => v), OnsetScorePen);
            if (_layers.OccupiedScore) Add(ComponentCurve(snapshot.Candidates, "OccupiedScore", v => v), OccupiedScorePen);
            if (_layers.AsymmetryScore) Add(ComponentCurve(snapshot.Candidates, "AsymmetryScore", v => v), AsymmetryScorePen);
            if (_layers.TrendScore) Add(ComponentCurve(snapshot.Candidates, "TrendScore", v => v), TrendScorePen);
            if (_layers.ReturnScore) Add(ComponentCurve(snapshot.Candidates, "ReturnScore", v => v), ReturnScorePen);
            if (_layers.BaselineMatchScore) Add(ComponentCurve(snapshot.Candidates, "BaselineMatchScore", v => v), BaselineMatchScorePen);
            Temporal(_layers.TemporalScore, "TemporalScore", v => v, new Pen(TemporalScoreBrush, 1));
            Temporal(_layers.TemporalPeakScore, "TemporalPeakScore", v => v, new Pen(TemporalBrush, 1));
            Temporal(_layers.TemporalConfidence, "TemporalConfidence", v => v, new Pen(TemporalConfidenceBrush, 1));
            Temporal(_layers.TemporalFrequencyStability, "TemporalFrequencyStability", v => v, new Pen(Brushes.Gray, 1));
            Temporal(_layers.TemporalMatchScore, "TemporalMatchScore", v => v, new Pen(TemporalMatchBrush, 1));
            Temporal(_layers.TemporalConfirmations, "IndependentConfirmations", v => Math.Clamp(v / 10, 0, 1),
                new Pen(Brushes.LightPink, 1, dashStyle: DashStyle.Dash));

            var names = new List<string>();
            if (_layers.Leakage) names.Add("LeakagePenalty");
            if (_layers.EdgeScore) names.Add("EdgeScore");
            if (_layers.NoiseFloor) names.Add("NoiseDbFs");
            if (_layers.NoiseRelativeEdgeContrast) names.Add("NoiseRelativeEdgeContrastDb");
            if (_layers.ContextualMatchScore) names.Add("ContextCorrectedMatchScore");
            if (_layers.LevelScore) names.Add("LevelScore");
            if (_layers.EffectiveLevelScore) names.Add("EffectiveLevelScore");
            if (_layers.ShapeConfidence) names.Add("ShapeConfidence");
            if (_layers.OnsetScore) names.Add("OnsetScore");
            if (_layers.OccupiedScore) names.Add("OccupiedScore");
            if (_layers.AsymmetryScore) names.Add("AsymmetryScore");
            if (_layers.TrendScore) names.Add("TrendScore");
            if (_layers.ReturnScore) names.Add("ReturnScore");
            if (_layers.BaselineMatchScore) names.Add("BaselineMatchScore");
            if (names.Count > 0)
            {
                CaptureMutableSequence(snapshot.Candidates, candidates);
                CaptureComponents(snapshot.Candidates, names);
            }
            names.Clear();
            if (_layers.TemporalScore) names.Add("TemporalScore");
            if (_layers.TemporalPeakScore) names.Add("TemporalPeakScore");
            if (_layers.TemporalConfidence) names.Add("TemporalConfidence");
            if (_layers.TemporalFrequencyStability) names.Add("TemporalFrequencyStability");
            if (_layers.TemporalMatchScore) names.Add("TemporalMatchScore");
            if (_layers.TemporalConfirmations) names.Add("IndependentConfirmations");
            if (names.Count > 0)
            {
                names.Add("ObservationCount");
                CaptureMutableSequence(profile.TemporalCandidates, candidates);
                CaptureComponents(profile.TemporalCandidates, names);
            }
        }
        _curveProfile = profile;
        _curveLayers = _layers;
        _curveSize = Bounds.Size;
        _curveCenter = _presentation.CenterHz;
        _curveWidth = _presentation.WidthHz;
        _curvePlotHeight = PlotHeight;
        _curveFrozen = _presentation.Frozen;
        _curveComponents = components;
        _curvePoints = points;
        _curveSpectra = spectra;
        _curveCandidates = candidates;
        return _curveGeometries = curves;
    }

    private static void CaptureMutableSequence<T>(IReadOnlyList<T> source, List<CachedSequence<T>> target)
    {
        // Detector-owned read-only snapshots are not modified after publication.
        if (source is not ReadOnlyCollection<T>)
            target.Add(new CachedSequence<T>(source, source.ToArray()));
    }

    private static bool CurveSequencesUnchanged<T>(List<CachedSequence<T>> sequences)
    {
        foreach (var sequence in sequences)
        {
            if (sequence.Source.Count != sequence.Values.Length)
                return false;
            for (var i = 0; i < sequence.Values.Length; i++)
                if (!EqualityComparer<T>.Default.Equals(sequence.Source[i], sequence.Values[i]))
                    return false;
        }
        return true;
    }

    private bool CurveComponentsUnchanged()
    {
        foreach (var component in _curveComponents)
        {
            var exists = component.Source.TryGetValue(component.Name, out var value);
            if (exists != component.Exists || (exists && !value.Equals(component.Value)))
                return false;
        }
        return true;
    }

    private static IEnumerable<(double Frequency, double Value)> ComponentCurve(
        IEnumerable<SsbCandidateDiagnostics> candidates, string name, Func<double, double> transform)
    {
        foreach (var candidate in candidates)
        {
            var value = candidate.Components.TryGetValue(name, out var component) && double.IsFinite(component)
                ? transform(component) : double.NaN;
            yield return (candidate.EdgeHz, value);
        }
    }

    private IBrush? CandidateBrush(SsbCandidateDiagnostics candidate, SsbDiagnosticPoint point) =>
        candidate.Components.ContainsKey("RegionWidthHz") && point.Accepted
            ? (_layers.ContextualAccepted ? ContextualBrush : null)
            : candidate.Components.ContainsKey("RegionWidthHz")
            ? (_layers.ContextualCandidates ? ContextualBrush : null)
            :
        candidate.Status switch
        {
            SsbCandidateStatus.ClassificationRejected => _layers.ClassificationRejected ? RejectedBrush : null,
            SsbCandidateStatus.NmsRejected => _layers.NmsRejected ? SuppressedBrush : null,
            SsbCandidateStatus.StabilizationBlocked when _layers.StabilizationBlocked => BlockedBrush,
            _ => point.Accepted && _layers.Accepted ? AcceptedBrush : null
        };

    private double PointValue(SsbDiagnosticPoint point) => double.IsFinite(point.Value) ? point.Value : point.Shape;

    public override void Render(DrawingContext context)
    {
        var width = Math.Max(0, Bounds.Width - 16);
        if (width <= 0 || Bounds.Height <= 0)
            return;
        context.DrawRectangle(BackgroundBrush, null, new Rect(Bounds.Size));
        var profile = _presentation.Profile;
        if (profile is null)
            return;
        using (context.PushClip(new Rect(8, 0, width, PlotHeight)))
        {
            if (_layers.Regions && _hovered is { } hovered)
                DrawRegions(context, hovered);
            foreach (var curve in Curves(profile))
            {
                if (curve.Geometry is { } geometry)
                    context.DrawGeometry(null, curve.Pen, geometry);
                else if (curve.Segments is { } segments)
                    for (var i = 0; i < segments.Length; i += 2)
                        context.DrawLine(curve.Pen, segments[i], segments[i + 1]);
            }
            if (profile.Snapshot is { } snapshot)
            {
                if (_layers.EnergyRegions)
                    foreach (var candidate in snapshot.Candidates)
                        DrawRegions(context, candidate);
                for (int i = 0; i < profile.Points.Count; i++)
                {
                    var point = profile.Points[i];
                    if (!point.LocalMaximum || !double.IsFinite(PointValue(point)))
                        continue;
                    var candidate = snapshot.Candidates[i];
                    var position = new Point(X(point.FrequencyHz), Y(PointValue(point)));
                    var brush = CandidateBrush(candidate, point);
                    if (brush is not null)
                    {
                        if (point.Contextual)
                        {
                            var triangle = new StreamGeometry();
                            using (var shape = triangle.Open())
                            {
                                shape.BeginFigure(new Point(position.X - 4, position.Y - 3), false);
                                shape.LineTo(new Point(position.X + 4, position.Y - 3));
                                shape.LineTo(new Point(position.X, position.Y + 4));
                                shape.EndFigure(true);
                            }
                            context.DrawGeometry(null, new Pen(ContextualBrush, 1), triangle);
                        }
                        else
                            context.DrawEllipse(brush, null, position, 2.5, 2.5);
                    }
                    if (_layers.BeforeSelection && candidate.BeforeSelection)
                        context.DrawEllipse(BeforeBrush, null, position.WithY(Math.Min(PlotHeight - 3, position.Y + 7)), 2.5, 2.5);
                }
                foreach (var candidate in profile.TemporalCandidates)
                {
                    if (!IsTemporalCandidateVisible(candidate))
                        continue;
                    var x = X(candidate.EdgeHz);
                    var y = Y(candidate.Score);
                    if (!double.IsFinite(x) || !double.IsFinite(y))
                        continue;
                    var diamond = new StreamGeometry();
                    using (var path = diamond.Open())
                    {
                        path.BeginFigure(new Point(x, y - 4), false);
                        path.LineTo(new Point(x + 4, y));
                        path.LineTo(new Point(x, y + 4));
                        path.LineTo(new Point(x - 4, y));
                        path.EndFigure(true);
                    }
                    var detection = candidate.Status == SsbCandidateStatus.TemporalAccepted
                        && candidate.Components.TryGetValue("TemporalDetection", out var detected) && detected == 1;
                    context.DrawGeometry(detection ? TemporalBrush : null, new Pen(TemporalBrush, 1), diamond);
                }
                if (_layers.Tracks)
                    foreach (var track in snapshot.After.Tracks)
                    {
                        if (!double.IsFinite(track.EstimatedFrequencyHz) || !double.IsFinite(track.MatchScore))
                            continue;
                        var x = X(track.EstimatedFrequencyHz);
                        var y = Y(track.MatchScore);
                        var diamond = new StreamGeometry();
                        using (var path = diamond.Open())
                        {
                            path.BeginFigure(new Point(x, y - 4), false);
                            path.LineTo(new Point(x + 4, y));
                            path.LineTo(new Point(x, y + 4));
                            path.LineTo(new Point(x - 4, y));
                            path.EndFigure(true);
                        }
                        context.DrawGeometry(null, new Pen(AcceptedBrush, 1), diamond);
                    }
            }
            if (profile.Snapshot is null)
                foreach (var point in profile.Points)
                {
                    if (!point.LocalMaximum || !double.IsFinite(PointValue(point)))
                        continue;
                    var brush = point.Accepted ? (_layers.Accepted ? AcceptedBrush : null)
                        : point.SuppressedBySeparation ? (_layers.NmsRejected ? SuppressedBrush : null)
                        : _layers.ClassificationRejected ? RejectedBrush : null;
                    if (brush is not null)
                        context.DrawEllipse(brush, null, new Point(X(point.FrequencyHz), Y(PointValue(point))), 2.5, 2.5);
                }
            // Retain the existing passband boundary presentation for the original layers.
            if (profile.Edges is { } edges)
                foreach (var edge in edges)
                {
                    if (!double.IsFinite(edge.BandStartFrequencyHz) || !double.IsFinite(edge.BandEndFrequencyHz))
                        continue;
                    var brush = edge.Accepted ? (_layers.Accepted ? AcceptedBrush : null)
                        : edge.SuppressedBySeparation ? (_layers.NmsRejected ? SuppressedBrush : null)
                        : _layers.ClassificationRejected ? RejectedBrush : null;
                    if (brush is null)
                        continue;
                    var pen = new Pen(brush, 1, dashStyle: edge.Accepted ? DashStyle.Dash : DashStyle.Dot);
                    context.DrawLine(pen, new Point(X(edge.BandStartFrequencyHz), 0), new Point(X(edge.BandStartFrequencyHz), PlotHeight));
                    context.DrawLine(pen, new Point(X(edge.BandEndFrequencyHz), 0), new Point(X(edge.BandEndFrequencyHz), PlotHeight));
                }
        }
        if (_layers.Legend)
            DrawLegend(context);
        if (_frozenWaterfall is { } bitmap)
        {
            context.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height),
                new Rect(8, Bounds.Height - 60, width, 60));
            var snapshot = _presentation.Profile!.Snapshot!;
            var label = new FormattedText(
                $"{_presentation.CenterHz - _presentation.WidthHz / 2:F0} – {_presentation.CenterHz + _presentation.WidthHz / 2:F0} Hz"
                + $" · {snapshot.AnalysisUtc:HH:mm:ss.fff} UTC · {(LanguageService.IsEnglish ? "Frozen" : "Zamrożone")}",
                CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 9, Brushes.White);
            context.DrawRectangle(BackgroundBrush, null, new Rect(8, Bounds.Height - 60, label.Width + 4, 12));
            context.DrawText(label, new Point(10, Bounds.Height - 60));
        }
    }

    private void DrawRegions(DrawingContext context, SsbCandidateDiagnostics candidate)
    {
        foreach (var region in candidate.Regions)
        {
            if (!double.IsFinite(region.StartHz) || !double.IsFinite(region.EndHz))
                continue;
            var color = region.Role == "Main" ? Color.FromArgb(45, 82, 224, 138)
                : region.Role.Contains("Penalty", StringComparison.Ordinal) ? Color.FromArgb(45, 255, 109, 105)
                : region.Role.StartsWith("Edge", StringComparison.Ordinal)
                    || region.Role.StartsWith("Gradient", StringComparison.Ordinal)
                    || region.Role.StartsWith("Mirror", StringComparison.Ordinal) ? Color.FromArgb(30, 255, 255, 0)
                : Colors.Transparent;
            if (color.A != 0)
                context.DrawRectangle(new SolidColorBrush(color), null,
                    new Rect(X(region.StartHz), 0, Math.Max(0, X(region.EndHz) - X(region.StartHz)), PlotHeight));
        }
        if (double.IsFinite(candidate.EdgeHz))
            context.DrawLine(new Pen(Brushes.White, 1), new Point(X(candidate.EdgeHz), 0), new Point(X(candidate.EdgeHz), PlotHeight));
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        SetPointerPosition(e.GetPosition(this));
    }

    internal void SetPointerPosition(Point? position)
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_closed) return;
        if (_pointerPosition == position)
            return;
        _pointerPosition = position;
        RefreshHover();
    }

    private void RefreshHover()
    {
        Dispatcher.UIThread.VerifyAccess();
        if (_closed) return;
        if (_refreshing)
        {
            if (!_refreshPending) RecordTooltipEvent("deferred reentry");
            _refreshPending = true;
            return;
        }
        _refreshing = true;
        try
        {
            RefreshHoverCore();
        }
        catch (Exception exception)
        {
            WriteTooltipFailure(exception);
            throw;
        }
        finally
        {
            _refreshing = false;
            if (_closed)
                DisposeTooltipWindow();
            else if (_refreshPending && !_refreshQueued)
            {
                _refreshPending = false;
                _refreshQueued = true;
                Dispatcher.UIThread.Post(() =>
                {
                    _refreshQueued = false;
                    _refreshPending = false;
                    RefreshHover();
                }, DispatcherPriority.Background);
            }
        }
    }

    private void RefreshHoverCore()
    {
        var owner = TopLevel.GetTopLevel(this) as Window;
        var closest = _hoverEnabled && owner?.IsVisible == true && HasInteractiveLayers && _pointerPosition is { } position
            ? FindCandidate(position) : null;
        var previous = _hovered;
        _hovered = closest;
        if (previous?.EdgeHz != closest?.EdgeHz || previous?.Mode != closest?.Mode)
            RecordTooltipEvent($"candidate: {closest?.EdgeHz:F1} {closest?.Mode}");
        if (_layers.Tooltip && closest is not null)
        {
            var profile = _presentation.Profile;
            var options = profile?.Snapshot?.Options;
            var raw = SsbMarkerFrequency.BeforeRaster(
                closest.TrackAfter?.EstimatedFrequencyHz ?? closest.EdgeHz, closest.Mode, options?.CarrierOffsetHz ?? 0);
            HarmonicAnalysisResult? nearest = null;
            if (profile?.HarmonicResults is { } results)
            {
                var distance = 850d;
                foreach (var result in results)
                {
                    var delta = Math.Abs(result.OriginalCarrierHz - (raw ?? closest.EdgeHz));
                    if (result.Mode != closest.Mode || delta >= distance)
                        continue;
                    distance = delta;
                    nearest = result;
                }
            }
            if (!ReferenceEquals(previous, closest) || _tooltipText is null || _hoveredHarmonic != nearest)
            {
                var text = FormatTooltip(closest, options, nearest);
                if (nearest is { } report)
                    text += "\n\n" + report.Format();
                _hoveredHarmonic = nearest;
                if (_tooltipText != text) _tooltipText = text;
            }
            _tooltipWindow ??= new SsbDiagnosticTooltipWindow();
            if (_closed || !_hoverEnabled || owner?.IsVisible != true) return;
            if (!_tooltipWindow.IsVisible) RecordTooltipEvent($"show: {closest.EdgeHz:F1} {closest.Mode}");
            var anchor = this.PointToScreen(new Point(8, 0));
            var screen = owner.Screens?.ScreenFromPoint(anchor) ?? owner.Screens?.ScreenFromWindow(owner)
                ?? owner.Screens?.Primary ?? throw new InvalidOperationException("No screen available for the SSB diagnostic tooltip.");
            _tooltipWindow.Present(_tooltipText!, owner, anchor, screen);
        }
        else if (_tooltipWindow?.IsVisible == true)
        {
            RecordTooltipEvent("hide");
            _tooltipWindow.Hide();
        }
        if (_layers.Regions && !ReferenceEquals(previous, closest))
            InvalidateVisual();
    }

    private void WriteTooltipFailure(Exception exception)
    {
        RecordTooltipEvent($"failure: {exception.GetType().Name}");
        var report = new StringBuilder();
        var count = Math.Min(_eventIndex, _tooltipEvents.Length);
        for (var i = _eventIndex - count; i < _eventIndex; i++)
            report.AppendLine(_tooltipEvents[i % _tooltipEvents.Length]);
        report.AppendLine($"enabled={_hoverEnabled}; closed={_closed}; frozen={_presentation.Frozen}; pointer={_pointerPosition}");
        report.AppendLine($"layers: tooltip={_layers.Tooltip}; regions={_layers.Regions}; candidate={_hovered?.EdgeHz}");
        report.AppendLine($"owner HWND={TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.Handle}; "
            + $"tooltip HWND={_tooltipWindow?.TryGetPlatformHandle()?.Handle}; visible={_tooltipWindow?.IsVisible}");
        report.AppendLine(exception.ToString());
        Trace.TraceError($"SSB tooltip failure: {report}");
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "FTX1Control", "Logs");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, $"ssb-tooltip-{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}.log"), report.ToString());
        }
        catch (Exception loggingException) when (loggingException is IOException or UnauthorizedAccessException)
        {
            Trace.TraceError($"Unable to save SSB tooltip failure: {loggingException}");
        }
    }

    private void DisposeTooltipWindow()
    {
        try
        {
            _tooltipWindow?.Close();
        }
        catch (Exception exception)
        {
            WriteTooltipFailure(exception);
            throw;
        }
    }

    private SsbCandidateDiagnostics? FindCandidate(Point position)
    {
        if (position.X < 8 || position.X > Bounds.Width - 8
            || position.Y < 0 || position.Y >= PlotHeight)
            return null;
        var profile = _presentation.Profile;
        SsbCandidateDiagnostics? closest = null;
        var distance = 9d * 9;
        if (profile?.Snapshot is { } snapshot)
            for (int i = 0; i < profile.Points.Count; i++)
            {
                var point = profile.Points[i];
                var candidate = snapshot.Candidates[i];
                var markerVisible = CandidateBrush(candidate, point) is not null;
                var beforeVisible = _layers.BeforeSelection && candidate.BeforeSelection;
                if (!point.LocalMaximum || (!markerVisible && !beforeVisible))
                    continue;
                var x = X(point.FrequencyHz);
                var y = Y(PointValue(point));
                if (x < 8 || x > Bounds.Width - 8 || !double.IsFinite(y))
                    continue;
                var dx = x - position.X;
                var dy = y - position.Y;
                var d = markerVisible ? dx * dx + dy * dy : double.PositiveInfinity;
                if (beforeVisible)
                {
                    var yellowDy = Math.Min(PlotHeight - 3, Y(PointValue(point)) + 7) - position.Y;
                    d = Math.Min(d, dx * dx + yellowDy * yellowDy);
                }
                if (d < distance)
                {
                    distance = d;
                    closest = candidate;
                }
            }
        if (profile is not null)
            foreach (var candidate in profile.TemporalCandidates)
            {
                if (!IsTemporalCandidateVisible(candidate))
                    continue;
                var x = X(candidate.EdgeHz);
                var y = Y(candidate.Score);
                if (!double.IsFinite(x) || !double.IsFinite(y) || x < 8 || x > Bounds.Width - 8)
                    continue;
                var dx = x - position.X;
                var dy = y - position.Y;
                var d = dx * dx + dy * dy;
                if (d < distance)
                {
                    distance = d;
                    closest = candidate;
                }
            }
        return closest;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        SetPointerPosition(null);
    }

    private static string FormatTooltip(SsbCandidateDiagnostics candidate, SsbDetectorOptions? options,
        HarmonicAnalysisResult? harmonic)
    {
        var english = LanguageService.IsEnglish;
        var text = new StringBuilder();
        var source = candidate.IsTemporal
            ? (english ? "temporal" : "czasowe")
            : candidate.Components.ContainsKey("RegionWidthHz")
                ? (english ? "contextual" : "kontekstowe")
                : (english ? "basic" : "podstawowe");
        var status = candidate.Status switch
        {
            SsbCandidateStatus.Accepted or SsbCandidateStatus.TemporalAccepted =>
                (english ? "ACCEPTED" : "ZAAKCEPTOWANY"),
            SsbCandidateStatus.ClassificationRejected or SsbCandidateStatus.TemporalRejected =>
                (english ? "CLASSIFICATION REJECTED" : "ODRZUCONY PRZEZ KLASYFIKATOR"),
            SsbCandidateStatus.NmsRejected or SsbCandidateStatus.TemporalNmsRejected =>
                (english ? "NMS REJECTED" : "ODRZUCONY PRZEZ NMS"),
            SsbCandidateStatus.StabilizationBlocked =>
                (english ? "STABILIZATION BLOCKED" : "ZABLOKOWANY PRZEZ STABILIZACJĘ"),
            SsbCandidateStatus.TemporalPotential =>
                (english ? "TEMPORAL POTENTIAL" : "POTENCJAŁ CZASOWY"),
            _ => candidate.Status.ToString()
        };

        text.AppendLine($"[{(english ? "Candidate summary" : "Podsumowanie kandydata")}]");
        text.AppendLine($"{(english ? "Detection type" : "Typ detekcji")}: {source}");
        text.AppendLine($"{(english ? "Match" : "Dopasowanie")}: {candidate.Score:F4}");
        text.AppendLine($"[{(english ? "Final status and reason" : "Końcowy status i przyczyna")}]");
        text.AppendLine($"{status} — {LocalizeReason(candidate.Reason, english)}");
        if (candidate.StabilizationReason is { } stabilizationReason)
            text.AppendLine($"{(english ? "Stabilization" : "Stabilizacja")}: {LocalizeReason(stabilizationReason, english)}");

        text.AppendLine($"[{(english ? "Edge frequency and estimated carrier" : "Częstotliwość krawędzi i estymowana nośna")}]");
        text.AppendLine($"{(english ? "Edge" : "Krawędź")}: {candidate.EdgeHz:F1} Hz");
        if (candidate.CombinationMatch is { } match)
        {
            text.AppendLine($"[{(english ? "Detection combination" : "Łączenie detekcji")}]");
            text.AppendLine($"{match.Method}: {(match.Held ? (english ? "held" : "podtrzymanie") : match.Matched ? (english ? "matched" : "dopasowano") : (english ? "unmatched" : "brak dopasowania"))}");
            if (match.EdgeShapeHz is { } edgeHz) text.AppendLine($"Edge & Shape: {edgeHz:F1} Hz");
            if (match.TemporalHz is { } temporalHz) text.AppendLine($"{(english ? "Temporal" : "Czasowa")}: {temporalHz:F1} Hz");
            if (match.DifferenceHz is { } difference) text.AppendLine($"Δ: {difference:F1} Hz");
            if (match.OutputFrequencyHz is { } resultHz) text.AppendLine($"{(english ? "Output" : "Wynik")}: {resultHz} Hz");
        }
        if (candidate.IsTemporal)
        {
            AppendComponent("EstimatedCarrierHz", english ? "Estymowana nośna" : "Estimated carrier", " Hz");
        }

        var criterionChecks = candidate.Measurements
            .Concat(candidate.LiveActivityMeasurements ?? Array.Empty<SsbDiagnosticMeasurement>())
            .Concat(candidate.StabilizationMeasurements ?? Array.Empty<SsbDiagnosticMeasurement>())
            .ToArray();
        if (criterionChecks.Length != 0)
        {
            text.AppendLine($"[{(english ? "Classification criteria" : "Kryteria klasyfikacji")}]");
            foreach (var check in criterionChecks)
            {
                if (check.Name == "DirectionalMovement")
                {
                    text.AppendLine($"{(english ? "Proposed movement" : "Proponowany ruch")}: "
                        + (check.Value > 0 ? (english ? "toward sideband" : "ku wstędze")
                            : (english ? "away from emission" : "od emisji")));
                    continue;
                }
                var result = check.Passed
                    ? (english ? "● SATISFIED" : "● SPEŁNIONE")
                    : (english ? "○ NOT SATISFIED" : "○ NIESPEŁNIONE");
                text.AppendLine($"{check.Name}: {check.Value:F3} {check.Comparison} {check.Threshold:F3} — {result}");
            }
        }

        text.AppendLine($"[{(english ? "MatchScore components" : "Składowe MatchScore")}]");
        AppendComponent("LevelScore", english ? "Original LevelScore" : "Pierwotny LevelScore");
        AppendComponent("EffectiveLevelScore", english ? "EffectiveLevelScore" : "Efektywny EffectiveLevelScore");
        AppendComponent("LevelExponent", english ? "Level exponent" : "Wykładnik LevelScore");
        AppendComponent("ShapeConfidence", "ShapeConfidence");
        AppendComponent("OnsetScore", "OnsetScore");
        AppendComponent("BaselineMatchScore", english ? "Baseline MatchScore" : "Bazowy MatchScore");
        AppendComponent("EffectiveMatchScoreThreshold", english ? "Effective MatchScore threshold" : "Efektywny próg MatchScore");
        AppendComponent("MatchScoreDelta", english ? "Experimental − baseline MatchScore" : "MatchScore eksperymentalny − bazowy");
        text.AppendLine($"{(english ? "Final MatchScore" : "Końcowy MatchScore")}: {candidate.Score:F4}");

        var summarizedComponents = new HashSet<string>(StringComparer.Ordinal)
        {
            "LevelScore", "EffectiveLevelScore", "LevelExponent", "ShapeConfidence", "OnsetScore",
            "BaselineMatchScore", "EffectiveMatchScoreThreshold", "MatchScoreDelta"
        };
        if (candidate.IsTemporal)
        {
            summarizedComponents.UnionWith(new[]
            {
                "EstimatedCarrierHz", "ObservationCount", "IndependentConfirmations", "FrequencySpreadHz",
                "TemporalScore", "TemporalPeakScore", "TemporalConfidence", "TemporalFrequencyStability",
                "TemporalMatchScore", "AggregatedShapeConfidence", "SignalToNoiseDb"
            });
        }
        var remainingComponents = candidate.Components
            .Where(component => !summarizedComponents.Contains(component.Key))
            .ToArray();
        if (remainingComponents.Length != 0)
        {
            text.AppendLine($"[{(english ? "Edge, shape and spectrum parameters" : "Parametry krawędzi, kształtu i widma")}]");
            foreach (var component in remainingComponents)
                text.AppendLine($"{component.Key}: {component.Value:F4}");
        }

        if (candidate.ConflictMetrics is { } conflictMetrics || candidate.ConflictHz is not null)
        {
            text.AppendLine($"[{(english ? "Separation and NMS conflicts" : "Konflikty separacji i NMS")}]");
            if (candidate.ConflictMetrics is { } metrics)
                foreach (var metric in metrics)
                    text.AppendLine($"{metric.Key}: {metric.Value:F4}");
            if (candidate.ConflictHz is { } conflict)
                text.AppendLine($"{(english ? "Conflict" : "Konflikt")}: {conflict:F1} Hz");
        }
        if (candidate.PreviousEdgeScore is { } previousScore)
            text.AppendLine($"PreviousEdgeScore: {previousScore:F4}, PreviousEdgeEligible: {candidate.PreviousEdgeEligible}");
        if (candidate.TrackBefore is not null || candidate.TrackAfter is not null || candidate.Confirmation is not null)
        {
            text.AppendLine($"[{(english ? "Tracking and stabilization" : "Śledzenie i stabilizacja")}]");
            if (candidate.TrackBefore is { } before)
                text.AppendLine($"{(english ? "Track before" : "Ślad przed")}: {before.EstimatedFrequencyHz:F1} Hz / {before.FrequencyHz} Hz");
            if (candidate.TrackAfter is { } after)
                text.AppendLine($"{(english ? "Track now" : "Ślad teraz")}: {after.EstimatedFrequencyHz:F1} Hz / {after.FrequencyHz} Hz");
            if (candidate.Confirmation is { } confirmation)
                text.AppendLine($"{(english ? "Confirmations" : "Potwierdzenia")}: {confirmation.Count} · {confirmation.FirstUtc:O} – {confirmation.LastUtc:O}");
        }
        if (options is not null)
        {
            double? estimated = null;
            long? final = null;
            var and = options.Temporal.Mode == SsbTemporalMode.AdditionalDetections
                && options.Temporal.Combination == SsbDetectionCombination.And;
            if (and && candidate.CombinationMatch is { } combination
                && (combination.Matched || combination.Held)
                && combination.EdgeShapeHz is { } edge && combination.TemporalHz is { } temporal)
            {
                estimated = SsbDetectionCombiner.Carrier(edge, temporal, combination.Mode,
                    options.Temporal.CombinedCarrier);
                final = combination.OutputFrequencyHz;
            }
            else if (!and && candidate.TrackAfter is { } track)
            {
                estimated = track.EstimatedFrequencyHz;
                final = track.FrequencyHz;
            }
            else if (!and && candidate.Status == SsbCandidateStatus.TemporalAccepted
                && options.Temporal.Mode == SsbTemporalMode.AdditionalDetections)
            {
                estimated = candidate.EdgeHz;
                var rawTemporal = SsbMarkerFrequency.BeforeRaster(candidate.EdgeHz, candidate.Mode, options.CarrierOffsetHz);
                if (rawTemporal is { } temporalHz)
                    final = SsbSignalDetector.RoundAbsoluteFrequency(temporalHz, options.FrequencyRasterHz);
            }
            if (estimated is { } estimate && final is { } finalHz
                && SsbMarkerFrequency.BeforeRaster(estimate, candidate.Mode, options.CarrierOffsetHz) is { } rawHz)
            {
                var carrierSource = english ? "standard" : "standardowa";
                if (harmonic is { UsesHarmonicCarrier: true, QuantizedCarrierHz: long quantized } report
                    && report.Filter != SpeechFilterState.Rejected && Math.Abs(report.OriginalCarrierHz - rawHz) < 1)
                {
                    rawHz = report.OutputCarrierHz;
                    finalHz = quantized;
                    carrierSource = "HCE";
                }
                text.AppendLine($"[{(english ? "Raster approximation" : "Aproksymacja do rastra")}]");
                text.AppendLine($"{(english ? "Before raster" : "Przed rastrem")}: {rawHz:F1} Hz ({carrierSource})");
                text.AppendLine($"{(english ? "After raster" : "Po rastrze")}: {finalHz} Hz");
                text.AppendLine($"Δ: {finalHz - rawHz:+0.0;-0.0;0.0} Hz");
            }
        }
        if (candidate.IsTemporal)
        {
            text.AppendLine($"[{(english ? "Time-frequency evidence" : "Dowody czasowo-częstotliwościowe")}]");
            AppendComponent("ObservationCount", english ? "Observations" : "Obserwacje");
            AppendComponent("IndependentConfirmations", english ? "Independent confirmations" : "Niezależne potwierdzenia");
            AppendComponent("FrequencySpreadHz", english ? "Frequency spread" : "Rozrzut częstotliwości", " Hz");
            AppendComponent("TemporalScore", "TemporalScore");
            AppendComponent("TemporalPeakScore", "TemporalPeakScore");
            AppendComponent("TemporalConfidence", "TemporalConfidence");
            AppendComponent("TemporalFrequencyStability", english ? "Frequency stability" : "Stabilność częstotliwości");
            AppendComponent("TemporalMatchScore", "TemporalMatchScore");
            AppendComponent("AggregatedShapeConfidence", english ? "Aggregated shape" : "Zagregowany kształt");
            AppendComponent("SignalToNoiseDb", "SNR", " dB");
        }
        if (candidate.Regions.Count != 0)
        {
            text.AppendLine($"[{(english ? "Spectrum parameters" : "Parametry widma")}]");
            foreach (var region in candidate.Regions)
                text.AppendLine($"{region.Role}: {region.StartHz:F1}–{region.EndHz:F1} Hz");
        }
        return text.ToString();

        void AppendComponent(string key, string label, string suffix = "")
        {
            if (candidate.Components.TryGetValue(key, out var value) && double.IsFinite(value))
                text.AppendLine($"{label}: {value:F4}{suffix}");
        }
    }

    private static string LocalizeReason(string reason, bool english)
    {
        if (!english)
        {
            return reason switch
            {
                "minimum edge prominence" => "zbyt mała wyrazistość krawędzi",
                "required asymmetry" => "niewystarczająca asymetria",
                "nominal bandwidth" => "szerokość poza zakresem nominalnym",
                "match score" => "zbyt niski MatchScore",
                "separation / NMS" => "konflikt separacji / NMS",
                "stabilization" => "blokada stabilizacji",
                "NoData" => "brak danych",
                "SameTransmission" => "ta sama emisja",
                "DirectionalHysteresisAwaitingConfirmations" => "oczekiwanie na potwierdzenie kierunku",
                "InsufficientQualityAdvantage" => "niewystarczająca przewaga jakości",
                _ => reason
            };
        }
        return reason switch
        {
            "NoData" => "no data",
            "SameTransmission" => "same transmission",
            "DirectionalHysteresisAwaitingConfirmations" => "awaiting directional confirmations",
            "InsufficientQualityAdvantage" => "insufficient quality advantage",
            _ => reason
        };
    }

    private void DrawLegend(DrawingContext context)
    {
        var entries = new List<(string Label, IBrush Brush)>();
        var en = LanguageService.IsEnglish;
        if (_layers.LiveFft) entries.Add(("FFT", Brushes.Gray));
        if (_layers.Aggregated) entries.Add((en ? "Aggregated" : "Agregacja", Brushes.LightBlue));
        if (_layers.Smoothed) entries.Add((en ? "Smoothed" : "Wygładzone", Brushes.DodgerBlue));
        if (_layers.MatchScore) entries.Add((en ? "Match" : "Dopasowanie", ScorePen.Brush!));
        if (_presentation.Profile?.View is { } view && view != SsbDiagnosticView.MatchScore)
            entries.Add((view == SsbDiagnosticView.Gradient
                ? (en ? "Legacy gradient: 0…16 dB" : "Gradient bazowy: 0…16 dB")
                : (en ? "Legacy spectrum" : "Widmo bazowe"), ScorePen.Brush!));
        if (_layers.Leakage) entries.Add((en ? "Leakage multiplier" : "Mnożnik przecieku", Brushes.Orange));
        if (_layers.EdgeScore) entries.Add((en ? "Edge" : "Krawędź", Brushes.MediumOrchid));
        if (_layers.LevelScore) entries.Add(("LevelScore", LevelScorePen.Brush!));
        if (_layers.EffectiveLevelScore) entries.Add(("EffectiveLevelScore", EffectiveLevelScorePen.Brush!));
        if (_layers.ShapeConfidence) entries.Add(("Shape Confidence", ShapeConfidencePen.Brush!));
        if (_layers.OnsetScore) entries.Add(("OnsetScore", OnsetScorePen.Brush!));
        if (_layers.OccupiedScore) entries.Add(("OccupiedScore", OccupiedScorePen.Brush!));
        if (_layers.AsymmetryScore) entries.Add(("AsymmetryScore", AsymmetryScorePen.Brush!));
        if (_layers.TrendScore) entries.Add(("TrendScore", TrendScorePen.Brush!));
        if (_layers.ReturnScore) entries.Add(("ReturnScore", ReturnScorePen.Brush!));
        if (_layers.BaselineMatchScore) entries.Add((en ? "Baseline MatchScore" : "Bazowy MatchScore", BaselineMatchScorePen.Brush!));
        if (_layers.TemporalScore) entries.Add(("Temporal Score", TemporalScoreBrush));
        if (_layers.TemporalPeakScore) entries.Add(("Temporal Peak", TemporalBrush));
        if (_layers.TemporalConfidence) entries.Add(("Temporal Confidence", TemporalConfidenceBrush));
        if (_layers.TemporalFrequencyStability) entries.Add((en ? "Frequency stability" : "Stabilność częstotliwości", Brushes.Gray));
        if (_layers.TemporalMatchScore) entries.Add(("Temporal MatchScore", TemporalMatchBrush));
        if (_layers.TemporalConfirmations) entries.Add((en ? "Independent confirmations / 10" : "Niezależne potwierdzenia / 10", Brushes.LightPink));
        if (_layers.TemporalCandidates || _layers.TemporalRejected || _layers.TemporalAccepted || _layers.TemporalDetections)
            entries.Add((en ? "◇ Temporal candidates" : "◇ Kandydaci czasowi", TemporalBrush));
        if (_layers.Accepted) entries.Add((en ? "Selected" : "Wybrane", AcceptedBrush));
        if (_layers.BeforeSelection) entries.Add((en ? "Before selection" : "Przed selekcją", BeforeBrush));
        if (_layers.ClassificationRejected) entries.Add((en ? "Classification" : "Klasyfikacja", RejectedBrush));
        if (_layers.NmsRejected) entries.Add(("NMS", SuppressedBrush));
        if (_layers.StabilizationBlocked) entries.Add((en ? "Stabilization" : "Stabilizacja", BlockedBrush));
        if (_layers.Tracks) entries.Add((en ? "◇ Tracks" : "◇ Ślady", AcceptedBrush));
        var x = 8d;
        var y = PlotHeight;
        foreach (var (label, brush) in entries)
        {
            var text = new FormattedText(label + "  ", CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
                new Typeface("Segoe UI"), 9, brush);
            if (x + text.Width > Bounds.Width - 8)
            {
                x = 8;
                y += 10;
            }
            context.DrawText(text, new Point(x, y));
            x += text.Width;
        }
        var scale = new FormattedText(en ? "FFT: −140…−40 dBFS (clipped); scores: 0…1; orange: 1 = no penalty"
            : "FFT: −140…−40 dBFS (obcięcie); oceny: 0…1; pomarańcz: 1 = brak kary",
            CultureInfo.CurrentCulture, FlowDirection.LeftToRight, new Typeface("Segoe UI"), 9, Brushes.White);
        context.DrawText(scale, new Point(8, PlotHeight + 20));
    }

    private void BuildFrozenWaterfall()
    {
        var snapshot = _presentation.Profile!.Snapshot!;
        const int width = 800;
        var rows = snapshot.AlignedHistory.Count;
        var pixels = new byte[width * rows * 4];
        for (int row = 0; row < rows; row++)
            for (int x = 0; x < width; x++)
            {
                var frequency = _presentation.CenterHz + ((x + 0.5) / width - 0.5) * _presentation.WidthHz;
                var bin = (int)Math.Round((frequency - snapshot.FirstBinCenterHz) / snapshot.BinSpacingHz);
                var sample = snapshot.AlignedHistory[rows - 1 - row];
                var level = bin >= 0 && bin < sample.Data.Length && (sample.Valid is null || sample.Valid[bin])
                    ? (byte)Math.Clamp(((-160 + sample.Data[bin] * 128d / 255) + 140) * 2.55, 0, 255) : (byte)0;
                var offset = (row * width + x) * 4;
                pixels[offset] = level;
                pixels[offset + 1] = (byte)(level * 0.75);
                pixels[offset + 2] = (byte)(level * 0.35);
                pixels[offset + 3] = 255;
            }
        _frozenWaterfall?.Dispose();
        _frozenWaterfall = new WriteableBitmap(new PixelSize(width, rows), new Vector(96, 96),
            PixelFormat.Bgra8888, AlphaFormat.Opaque);
        using var buffer = _frozenWaterfall.Lock();
        for (int row = 0; row < rows; row++)
            Marshal.Copy(pixels, row * width * 4, IntPtr.Add(buffer.Address, row * buffer.RowBytes), width * 4);
    }
}
