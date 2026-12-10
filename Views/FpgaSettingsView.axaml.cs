using System;
using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Data.Converters;
using FTX1Control.ViewModels;
using FTX1Control.Services;
using System.Linq;

namespace FTX1Control.Views;

public partial class FpgaSettingsView : UserControl
{
    private MainViewModel? _observedViewModel;
    private bool _isAttached;
    private bool _isUpdatingStatusParameterSelectors;

    public static FuncValueConverter<string, string?> BaudRateDisplayConverter { get; } =
        new(value => value == "3000000" ? "3 Mbaud" : value);

    public FpgaSettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) =>
        {
            if (_isAttached)
                ObserveViewModel(DataContext as MainViewModel);
            InitializeStatusParameterSelectors();
        };
        AttachedToVisualTree += (_, _) =>
        {
            _isAttached = true;
            ObserveViewModel(DataContext as MainViewModel);
            InitializeStatusParameterSelectors();
        };
        DetachedFromVisualTree += (_, _) =>
        {
            _isAttached = false;
            ObserveViewModel(null);
        };
    }

    private void ObserveViewModel(MainViewModel? viewModel)
    {
        if (_observedViewModel is not null)
            _observedViewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _observedViewModel = viewModel;
        if (_observedViewModel is not null)
            _observedViewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.StatusPanelFieldCount)
            or nameof(MainViewModel.StatusPanelParameterIds) or null or "")
            InitializeStatusParameterSelectors();
    }

    private void InitializeStatusParameterSelectors()
    {
        if (DataContext is not MainViewModel vm) return;
        var selectors = new[] {
            StatusParameter0, StatusParameter1, StatusParameter2, StatusParameter3,
            StatusParameter4, StatusParameter5, StatusParameter6, StatusParameter7
        };
        _isUpdatingStatusParameterSelectors = true;
        try
        {
            var ids = vm.StatusPanelParameterIds;
            for (var i = 0; i < selectors.Length; i++)
            {
                var id = ids.ElementAtOrDefault(i);
                var parameter = HdmiStatusPanelCatalog.Find(id ?? string.Empty);
                selectors[i].IsVisible = i < vm.StatusPanelFieldCount;
                selectors[i].SelectedItem = parameter;
            }
        }
        finally
        {
            _isUpdatingStatusParameterSelectors = false;
        }
    }

    private void OnStatusParameterChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingStatusParameterSelectors || DataContext is not MainViewModel vm || sender is not ComboBox combo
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
