using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using FTX1Control.Views;

namespace FTX1Control;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var viewModel = new MainViewModel();
            desktop.MainWindow = new MainWindow
            {
                DataContext = viewModel,
            };
            if (System.OperatingSystem.IsWindows())
            {
                var encoderOsd = new EncoderOsdService(viewModel);
                desktop.MainWindow.Closed += (_, _) => encoderOsd.Dispose();
            }
        }

        base.OnFrameworkInitializationCompleted();
    }
}