using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed class BandSelectionOsdWindow : Window
{
    private readonly Dictionary<string, Button> _buttons = new();
    internal event Action<string>? BandSelected;

    internal BandSelectionOsdWindow()
    {
        Win32Properties.AddWindowStylesCallback(this,
            (style, exStyle) => (style, (uint)SsbAcquisitionOsdWindow.GetInteractiveExtendedStyle(exStyle)));
        Win32Properties.AddWndProcHookCallback(this,
            (IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (message != 0x0021) return IntPtr.Zero;
                handled = true;
                return new IntPtr(3);
            });
        CanResize = false;
        WindowDecorations = WindowDecorations.None;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Background = Brushes.Transparent;
        TransparencyLevelHint = [WindowTransparencyLevel.Transparent];
        WindowStartupLocation = WindowStartupLocation.Manual;
        var panel = new StackPanel { Spacing = 5, VerticalAlignment = VerticalAlignment.Center };
        foreach (var entry in SdrConnectBandPlan.Bands)
        {
            var band = entry.Name;
            var button = new Button
            {
                Content = band,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                Padding = new Thickness(4)
            };
            button.Click += (_, _) => BandSelected?.Invoke(band);
            _buttons.Add(band, button);
            panel.Children.Add(button);
        }
        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F2161D25")),
            BorderBrush = new SolidColorBrush(Color.Parse("#73879B")),
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(16),
            Padding = new Thickness(8),
            Child = panel
        };
    }

    internal void UpdateState(string activeBand, bool canTune)
    {
        foreach (var (name, button) in _buttons)
        {
            button.IsEnabled = canTune;
            button.Background = new SolidColorBrush(Color.Parse(name == activeBand ? "#356584" : "#263746"));
        }
    }
}
