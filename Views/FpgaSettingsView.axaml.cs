using System;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using FTX1Control.ViewModels;
using FTX1Control.Services;
using System.Linq;

namespace FTX1Control.Views;

public partial class FpgaSettingsView : UserControl
{
    public static FuncValueConverter<string, string?> BaudRateDisplayConverter { get; } =
        new(value => value == "3000000" ? "3 Mbaud" : value);

    public FpgaSettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => InitializeStatusParameterSelectors();
    }

    private void InitializeStatusParameterSelectors()
    {
        if (DataContext is not MainViewModel vm) return;
        var selectors = new[] {
            StatusParameter0, StatusParameter1, StatusParameter2, StatusParameter3,
            StatusParameter4, StatusParameter5, StatusParameter6, StatusParameter7
        };
        for (var i = 0; i < selectors.Length; i++)
        {
            var id = vm.StatusPanelParameterIds.ElementAtOrDefault(i);
            var parameter = HdmiStatusPanelCatalog.Find(id ?? string.Empty);
            selectors[i].IsVisible = i < vm.StatusPanelFieldCount;
            selectors[i].SelectedItem = parameter;
        }
    }

    private void OnStatusParameterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (DataContext is not MainViewModel vm || sender is not ComboBox combo
            || combo.SelectedItem is not HdmiStatusParameter parameter)
            return;
        var index = combo.Name switch
        {
            "StatusParameter0" => 0,
            "StatusParameter1" => 1,
            "StatusParameter2" => 2,
            "StatusParameter3" => 3,
            "StatusParameter4" => 4,
            "StatusParameter5" => 5,
            "StatusParameter6" => 6,
            "StatusParameter7" => 7,
            _ => -1
        };
        vm.SetStatusPanelParameter(index, parameter.Id);
    }

    private void OnCallsignPortDropDownOpened(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel vm)
            vm.RefreshCallsignSerialPorts();
    }

    private void OnPortDropDownOpened(object? sender, EventArgs e) =>
        OnCallsignPortDropDownOpened(sender, e);
}
