namespace FTX1Control.Views;

public partial class ArbitrationSettingsView : Avalonia.Controls.UserControl
{
    public ArbitrationSettingsView()
    {
        InitializeComponent();
        AttachedToVisualTree += (_, _) => (DataContext as ViewModels.MainViewModel)?.OmniRigClients.Start();
        DetachedFromVisualTree += (_, _) => (DataContext as ViewModels.MainViewModel)?.OmniRigClients.Stop();
    }
}
