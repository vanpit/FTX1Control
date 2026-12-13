using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;

namespace FTX1Control.Services;

internal sealed class SystemTrayController : IDisposable
{
    private readonly Application _application;
    private readonly TrayIcon _icon;
    private readonly EventHandler _iconClicked;
    private bool _disposed;

    internal SystemTrayController(Application application, Action activateMainWindow)
    {
        _application = application;
        using var iconStream = AssetLoader.Open(new Uri("avares://FTX1Control/Assets/ftx1-radio.ico"));
        _icon = new TrayIcon
        {
            Icon = new WindowIcon(iconStream),
            ToolTipText = "FTX1Control",
            IsVisible = true
        };
        _iconClicked = (_, _) => activateMainWindow();
        _icon.Clicked += _iconClicked;
        try
        {
            TrayIcon.SetIcons(application, new TrayIcons { _icon });
        }
        catch
        {
            _icon.Clicked -= _iconClicked;
            _icon.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _icon.Clicked -= _iconClicked;
        TrayIcon.SetIcons(_application, null);
        _icon.Dispose();
    }
}
