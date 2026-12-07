using System;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

public partial class FpgaSettingsView : UserControl
{
    public static FuncValueConverter<string, string?> BaudRateDisplayConverter { get; } =
        new(value => value == "3000000" ? "3 Mbaud" : value);

    public FpgaSettingsView()
    {
        InitializeComponent();
    }

    private void OnCallsignPortDropDownOpened(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.RefreshCallsignSerialPorts();
    }

    private void OnPortDropDownOpened(object? sender, EventArgs e) =>
        OnCallsignPortDropDownOpened(sender, e);
}
