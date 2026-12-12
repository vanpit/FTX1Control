using System;
using System.Diagnostics;
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

public partial class SsbAcquisitionSettingsView : UserControl
{
    public SsbAcquisitionSettingsView() => InitializeComponent();

    private void OnStart(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            model.RequestSsbAcquisitionStart();
    }

    private void OnStop(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel model)
            model.RequestSsbAcquisitionStop();
    }

    private async void OnChooseFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel model)
            return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null || !top.StorageProvider.CanOpen)
            return;
        var folders = await top.StorageProvider.OpenFolderPickerAsync(
            new FolderPickerOpenOptions { AllowMultiple = false });
        if (folders.Count == 1)
        {
            var folder = folders[0].TryGetLocalPath();
            if (!string.IsNullOrEmpty(folder))
                model.SsbAcquisitionOutputFolder = folder;
        }
    }

    private void OnOpenFolder(object? sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel { SsbAcquisitionOutputFolder: { } folder } && Directory.Exists(folder))
            Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
    }

    private async void OnExport(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel model)
            return;
        var top = TopLevel.GetTopLevel(this);
        if (top is null || !top.StorageProvider.CanSave)
            return;
        var file = await top.StorageProvider.SaveFilePickerAsync(new FilePickerSaveOptions
        {
            Title = "Eksport sesji SSB",
            SuggestedFileName = "ssb-acquisition.zip",
            DefaultExtension = "zip",
            FileTypeChoices = [new FilePickerFileType("ZIP") { Patterns = ["*.zip"] }]
        });
        if (file?.TryGetLocalPath() is { } path)
            model.RequestSsbAcquisitionExport(path);
    }
}
