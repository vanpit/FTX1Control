using System;
using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FTX1Control.Services;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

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

    private void OnRestoreSsbTemporalDefaults(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            model.ResetSsbTemporalSettings();
    }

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
