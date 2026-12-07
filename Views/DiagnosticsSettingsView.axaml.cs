using System;
using System.IO;
using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FTX1Control.Services;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

public partial class DiagnosticsSettingsView : UserControl
{
    public DiagnosticsSettingsView() => InitializeComponent();

    private async void OnChooseFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel vm)
            return;
        try
        {
            if (!TopLevel.GetTopLevel(this)!.StorageProvider.CanPickFolder)
                throw new NotSupportedException("Wybór folderu nie jest obsługiwany.");
            var window = TopLevel.GetTopLevel(this);
            if (window is null)
                return;
            var folders = await window.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
            {
                Title = LanguageService.TranslateStatus("Wybierz folder logów CAT"),
                AllowMultiple = false
            });
            if (folders.Count == 0)
                return;
            var path = folders[0].TryGetLocalPath();
            if (path is null)
                throw new NotSupportedException("Wybrany folder nie ma lokalnej ścieżki.");
            vm.SetCatLogFolder(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or System.Security.SecurityException or InvalidOperationException or NotSupportedException)
        {
            Trace.TraceError($"Unable to choose the CAT log folder: {exception}");
            vm.CatLogFileError = $"Nie można wybrać folderu logów CAT: {exception.Message}";
        }
    }

    private void OnDisableFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.SetCatLogFolder(null);
    }
}
