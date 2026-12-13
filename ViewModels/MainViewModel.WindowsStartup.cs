using FTX1Control.Services;

namespace FTX1Control.ViewModels;

public partial class MainViewModel
{
    private WindowsStartupSettings? _windowsStartupSettings;
    public WindowsStartupSettings WindowsStartupSettings =>
        _windowsStartupSettings ??= Services.WindowsStartupSettings.CreateDefault();
}
