namespace FTX1Control.Views;

public partial class OmniRigSettingsView : Avalonia.Controls.UserControl
{
    public OmniRigSettingsView()
    {
        InitializeComponent();
    }

    private void OnServerToggleClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs args)
    {
        if (sender is not Avalonia.Controls.CheckBox checkbox || DataContext is not ViewModels.MainViewModel model)
            return;
        model.IsOmniRigServerEnabled = checkbox.IsChecked == true;
        checkbox.SetCurrentValue(Avalonia.Controls.Primitives.ToggleButton.IsCheckedProperty, model.IsOmniRigServerEnabled);
    }
}
