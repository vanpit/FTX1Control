namespace FTX1Control.Views;

public partial class GeneralSettingsView : Avalonia.Controls.UserControl
{
    public GeneralSettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (DataContext is FTX1Control.ViewModels.MainViewModel viewModel)
                viewModel.WindowsStartupSettings.Refresh();
        };
    }
}
