using System;
using System.Diagnostics;
using System.IO;
using System.Security;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using FTX1Control.Services;

namespace FTX1Control.Views;

public partial class ArbitrationSettingsView : Avalonia.Controls.UserControl
{
    public ArbitrationSettingsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => (DataContext as ViewModels.MainViewModel)?.OmniRigClients.Start();
        DetachedFromVisualTree += (_, _) => (DataContext as ViewModels.MainViewModel)?.OmniRigClients.Stop();
    }

    private async void OnAddProfile(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel viewModel)
            return;

        try
        {
            var topLevel = TopLevel.GetTopLevel(this)
                ?? throw new InvalidOperationException("The profile picker has no owner window.");
            if (!topLevel.StorageProvider.CanOpen)
                throw new NotSupportedException("Executable file selection is not supported.");

            var files = await topLevel.StorageProvider.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = LanguageService.IsEnglish ? "Select client executable" : "Wybierz plik wykonywalny klienta",
                AllowMultiple = false,
                FileTypeFilter =
                [
                    new FilePickerFileType(LanguageService.IsEnglish
                        ? "Executable files (*.exe)" : "Pliki wykonywalne (*.exe)")
                    {
                        Patterns = ["*.exe"]
                    }
                ]
            });
            if (files.Count == 0)
                return;

            var path = files[0].TryGetLocalPath()
                ?? throw new NotSupportedException("The selected executable has no local path.");
            viewModel.OmniRigClients.AddClientProfile(path);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException
            or SecurityException or InvalidOperationException or NotSupportedException)
        {
            Trace.TraceError($"Unable to choose an OmniRig client executable: {exception}");
            viewModel.OmniRigClients.ClientProfilesError = exception.Message;
        }
    }

    private async void OnRemoveProfile(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not ViewModels.MainViewModel viewModel
            || !viewModel.OmniRigClients.CanRemoveClientProfile)
            return;

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
        {
            viewModel.OmniRigClients.ClientProfilesError = LanguageService.IsEnglish
                ? "The profile confirmation window is unavailable."
                : "Okno potwierdzenia profilu jest niedostępne.";
            return;
        }

        var profile = viewModel.OmniRigClients.SelectedClientProfile!;
        var dialog = new Window
        {
            Title = LanguageService.IsEnglish ? "Remove profile" : "Usuń profil",
            Width = 380,
            SizeToContent = SizeToContent.Height,
            CanResize = false,
            ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner
        };
        var removeButton = new Button
        {
            Content = LanguageService.IsEnglish ? "Remove" : "Usuń",
            MinWidth = 84
        };
        var cancelButton = new Button
        {
            Content = LanguageService.IsEnglish ? "Cancel" : "Anuluj",
            MinWidth = 84
        };
        removeButton.Click += (_, _) => dialog.Close(true);
        cancelButton.Click += (_, _) => dialog.Close(false);
        dialog.Content = new StackPanel
        {
            Spacing = 16,
            Margin = new Avalonia.Thickness(20),
            Children =
            {
                new TextBlock
                {
                    Text = string.Format(
                        LanguageService.IsEnglish
                            ? "Remove the profile for {0}?"
                            : "Czy na pewno usunąć profil dla {0}?",
                        profile.Name),
                    TextWrapping = Avalonia.Media.TextWrapping.Wrap
                },
                new StackPanel
                {
                    Orientation = Avalonia.Layout.Orientation.Horizontal,
                    HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                    Spacing = 8,
                    Children = { cancelButton, removeButton }
                }
            }
        };

        if (await dialog.ShowDialog<bool>(owner))
            viewModel.OmniRigClients.RemoveSelectedClientProfile();
    }
}
