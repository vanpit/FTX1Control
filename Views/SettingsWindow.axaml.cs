using System;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Data.Converters;
using Avalonia;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

public partial class SettingsWindow : Window
{
    private MainViewModel? _mainViewModel;

    public SettingsWindow()
    {
        InitializeComponent();
        DataContext = new SettingsWindowViewModel();
        Opened += (_, _) => SelectCategory(((SettingsWindowViewModel)DataContext).SelectedCategory);
    }

    public SettingsWindow(MainViewModel mainViewModel) : this()
    {
        _mainViewModel = mainViewModel;
    }

    public void AttachOwner(Window owner)
    {
        Owner = owner;
    }

    private void OnCategoryClick(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string category })
            SelectCategory(category);
    }

    private void SelectCategory(string category)
    {
        var vm = (SettingsWindowViewModel)DataContext!;
        vm.SelectedCategory = category;
        SettingsContentScrollViewer.Offset = new Avalonia.Vector(0, 0);

        Control content = category switch
        {
            "Radio" => new RadioSettingsView(),
            "Presets" => new PresetSettingsView(),
            "Alerts" => new AlertSettingsView(),
            "Encoder" => new EncoderSettingsView(),
            "Keyboard" => new KeyboardSettingsView(),
            "Osd" => new OsdSettingsView(),
            "Sdr" => new SdrSettingsView(),
            "Audio" => new AudioSpectrumSettingsView(),
            "Fpga" => new FpgaSettingsView(),
            "Api" => new ApiSettingsView(),
            "OmniRig" => new OmniRigSettingsView(),
            "Arbitration" => new ArbitrationSettingsView(),
            "Log4Om" => new Log4OmSettingsView(),
            "Diagnostics" => new DiagnosticsSettingsView(),
            _ => new GeneralSettingsView()
        };
        content.DataContext = _mainViewModel;

        SettingsCategoryContent.Content = content;
        CategoryTitle.Text = category switch
        {
            "Radio" => GetResource("SettingsCategoryRadio"),
            "Presets" => GetResource("SettingsCategoryPresets"),
            "Alerts" => GetResource("SettingsCategoryAlerts"),
            "Encoder" => GetResource("SettingsCategoryEncoder"),
            "Keyboard" => GetResource("SettingsCategoryKeyboard"),
            "Osd" => GetResource("SettingsCategoryOsd"),
            "Sdr" => GetResource("SettingsCategorySdr"),
            "Audio" => GetResource("SettingsCategoryAudio"),
            "Fpga" => GetResource("SettingsCategoryFpga"),
            "Api" => GetResource("SettingsCategoryApi"),
            "OmniRig" => "OmniRig Server",
            "Arbitration" => GetResource("SettingsCategoryArbitration"),
            "Log4Om" => GetResource("SettingsCategoryLog4Om"),
            "Diagnostics" => GetResource("SettingsCategoryDiagnostics"),
            _ => GetResource("SettingsCategoryGeneral")
        };
        CategoryDescription.Text = category switch
        {
            "Radio" => GetResource("SettingsCategoryRadioDescription"),
            "Presets" => GetResource("SettingsCategoryPresetsDescription"),
            "Alerts" => GetResource("SettingsCategoryAlertsDescription"),
            "Encoder" => GetResource("SettingsCategoryEncoderDescription"),
            "Keyboard" => GetResource("SettingsCategoryKeyboardDescription"),
            "Osd" => GetResource("SettingsCategoryOsdDescription"),
            "Sdr" => GetResource("SettingsCategorySdrDescription"),
            "Audio" => GetResource("SettingsCategoryAudioDescription"),
            "Fpga" => GetResource("SettingsCategoryFpgaDescription"),
            "Api" => GetResource("SettingsCategoryApiDescription"),
            "OmniRig" => "Native OmniRig-compatible COM server and registration.",
            "Arbitration" => GetResource("SettingsCategoryArbitrationDescription"),
            "Log4Om" => GetResource("SettingsCategoryLog4OmDescription"),
            "Diagnostics" => GetResource("SettingsCategoryDiagnosticsDescription"),
            _ => GetResource("SettingsCategoryGeneralDescription")
        };
    }

    private string GetResource(string key) =>
        Application.Current?.TryFindResource(key, out var value) == true && value is string text
            ? text
            : key;

    private void OnCloseSettings(object? sender, RoutedEventArgs e) => Close();
}
