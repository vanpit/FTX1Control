using System;
using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FTX1Control.Services;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

public sealed class CarrierOffsetNumericUpDown : NumericUpDown
{
    protected override Type StyleKeyOverride => typeof(NumericUpDown);

    protected override decimal? OnCoerceValue(decimal? value) => value ?? 0m;

    protected override void OnLostFocus(FocusChangedEventArgs e)
    {
        NormalizeInput();
        base.OnLostFocus(e);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            NormalizeInput();
        base.OnKeyDown(e);
    }

    private void NormalizeInput()
    {
        if (!decimal.TryParse(Text, ParsingNumberStyle, NumberFormat, out var value)
            || value < Minimum || value > Maximum)
        {
            SetCurrentValue(ValueProperty, 0m);
            SetCurrentValue(TextProperty, 0m.ToString(FormatString, NumberFormat));
        }
    }
}

public partial class SdrSettingsView : UserControl
{
    public SdrSettingsView() => InitializeComponent();

    private void OnRestoreSsbDefaults(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            model.ResetSsbDetectorSettings();
    }

    private void OnRestoreSsbExperimentalSensitivityDefaults(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            model.ResetSsbExperimentalSensitivitySettings();
    }

    private void OnRestoreSsbHarmonicDefaults(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            model.ResetSsbHarmonicSettings();
    }

    private void OnRestoreSsbTemporalDefaults(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            model.ResetSsbTemporalSettings();
    }

    private void OnSsbDiagnosticPresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel model && sender is ComboBox combo)
            model.SdrSsbLayers.ApplyPreset(combo.SelectedIndex);
    }

    private void OnSsbSensitivityPresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel model && sender is ComboBox combo)
            model.SdrSsbSensitivityPresetIndex = combo.SelectedIndex;
    }

    private void OnSsbTemporalPresetChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel model && sender is ComboBox combo)
            model.SdrSsbTemporalPresetIndex = combo.SelectedIndex;
    }

    private void ToggleSsbLayerGroup(string group, bool enabled)
    {
        if (DataContext is MainViewModel model)
            model.SdrSsbLayers.SetLayerGroup(group, enabled);
    }

    private void OnEnableSpectrumLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("spectrum", true);
    private void OnDisableSpectrumLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("spectrum", false);
    private void OnEnableShapeLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("shape", true);
    private void OnDisableShapeLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("shape", false);
    private void OnEnableScoreLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("score", true);
    private void OnDisableScoreLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("score", false);
    private void OnEnableContextLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("context", true);
    private void OnDisableContextLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("context", false);
    private void OnEnableSelectionLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("selection", true);
    private void OnDisableSelectionLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("selection", false);
    private void OnEnableTrackingLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("tracking", true);
    private void OnDisableTrackingLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("tracking", false);
    private void OnEnableTemporalMetricsLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("temporal-metrics", true);
    private void OnDisableTemporalMetricsLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("temporal-metrics", false);
    private void OnEnableTemporalResultsLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("temporal-results", true);
    private void OnDisableTemporalResultsLayers(object? sender, RoutedEventArgs e) => ToggleSsbLayerGroup("temporal-results", false);

    private async void OnRecordSsbSpectrum(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel model)
            return;
        try
        {
            var top = TopLevel.GetTopLevel(this)
                ?? throw new InvalidOperationException("Brak okna ustawień.");
            if (!top.StorageProvider.CanSave)
                throw new NotSupportedException("Zapis pliku nie jest obsługiwany.");
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = LanguageService.IsEnglish ? "Record RF spectrum" : "Zapisz widmo RF",
                SuggestedFileName = "ssb-spectrum.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
            });
            if (file is null)
                return;
            var path = file.TryGetLocalPath()
                ?? throw new NotSupportedException("Wybrany plik nie ma lokalnej ścieżki.");
            model.RequestSsbCapture(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or InvalidOperationException or NotSupportedException)
        {
            Trace.TraceError($"Unable to choose SSB recording file: {exception}");
            model.SetSsbCaptureStatus($"Nie można zapisać widma: {exception.Message}");
        }
    }

    private void OnFreezeSsbDiagnostics(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            model.ToggleSsbDiagnosticFreeze();
    }

    private async void OnExportSsbSnapshot(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel model)
            return;
        try
        {
            var top = TopLevel.GetTopLevel(this) ?? throw new InvalidOperationException("Brak okna ustawień.");
            if (!top.StorageProvider.CanSave)
                throw new NotSupportedException("Zapis pliku nie jest obsługiwany.");
            var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = LanguageService.IsEnglish ? "Export SSB diagnostic snapshot" : "Eksportuj migawkę diagnostyczną SSB",
                SuggestedFileName = "ssb-diagnostic-snapshot.json",
                DefaultExtension = "json",
                FileTypeChoices = [new FilePickerFileType("JSON") { Patterns = ["*.json"] }]
            });
            if (file is not null)
                model.RequestSsbSnapshotExport(file.TryGetLocalPath()
                    ?? throw new NotSupportedException("Wybrany plik nie ma lokalnej ścieżki."));
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or System.Security.SecurityException or InvalidOperationException or NotSupportedException)
        {
            Trace.TraceError($"Unable to choose SSB snapshot file: {exception}");
            model.SetSsbCaptureStatus((LanguageService.IsEnglish ? "Snapshot export failed: " : "Błąd eksportu migawki: ") + exception.Message);
        }
    }
}
