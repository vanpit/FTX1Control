using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Layout;
using FTX1Control.Services;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

public partial class PresetSettingsView : UserControl
{
    private sealed record PresetListItem(Guid Id, string Name)
    {
        public override string ToString() => Name;
    }

    private readonly Dictionary<PresetParameter, Control> _values = [];
    private Guid? _editingId;
    private bool _refreshingList;
    private bool _confirmDelete;

    public PresetSettingsView()
    {
        InitializeComponent();
        DataContextChanged += (_, _) => LoadPresets(null);
    }

    private MainViewModel? OwnerModel => DataContext as MainViewModel;

    private void LoadPresets(Guid? selected)
    {
        if (OwnerModel is not { } owner) return;

        try
        {
            var presets = owner.Presets.GetAll()
                .OrderBy(preset => preset.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
            var list = presets.Select(preset => new PresetListItem(preset.Id, preset.Name)).ToArray();
            _refreshingList = true;
            try
            {
                PresetList.ItemsSource = list;
                PresetList.SelectedItem = list.FirstOrDefault(item => item.Id == selected);
            }
            finally
            {
                _refreshingList = false;
            }

            Edit(presets.FirstOrDefault(preset => preset.Id == selected));
            Editor.IsEnabled = true;
        }
        catch (Exception exception) when (MainViewModel.IsPresetStorageError(exception))
        {
            Editor.IsEnabled = false;
            Feedback.Text = Label("PresetReadError") + " " + exception.Message;
        }
    }

    private void Edit(RadioPreset? preset)
    {
        _editingId = preset?.Id;
        _confirmDelete = false;
        PresetName.Text = preset?.Name ?? "";
        _values.Clear();
        ParameterRows.Children.Clear();
        foreach (var parameter in PresetParameters.All)
        {
            if (preset?.Values.TryGetValue(parameter.Id, out var value) == true)
                AddRow(parameter, value);
        }

        RefreshParameters();
        RefreshButtons();
    }

    private void OnPresetSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (_refreshingList || OwnerModel is not { } owner) return;
        Feedback.Text = "";
        var id = (PresetList.SelectedItem as PresetListItem)?.Id;
        Edit(id.HasValue ? owner.Presets.GetAll().FirstOrDefault(preset => preset.Id == id) : null);
    }

    private void OnNew(object? sender, RoutedEventArgs e) => LoadPresets(null);

    private void RefreshParameters()
    {
        AvailableParameters.ItemsSource = PresetParameters.All.Where(parameter => !_values.ContainsKey(parameter)).ToArray();
    }

    private void OnAddParameter(object? sender, RoutedEventArgs e)
    {
        if (AvailableParameters.SelectedItem is not PresetParameter parameter) return;
        AddRow(parameter, null);
        RefreshParameters();
        ResetDeleteConfirmation();
    }

    private void AddRow(PresetParameter parameter, decimal? value)
    {
        Control input;
        if (parameter.Choices is { } choices)
        {
            input = new ComboBox
            {
                ItemsSource = choices,
                SelectedItem = choices.FirstOrDefault(choice => choice.Value == value),
                HorizontalAlignment = HorizontalAlignment.Stretch
            };
        }
        else
        {
            input = new TextBox
            {
                Text = value?.ToString(CultureInfo.CurrentCulture),
                PlaceholderText = parameter.Range
            };
        }

        var label = new TextBlock { Text = parameter.Label, VerticalAlignment = VerticalAlignment.Center, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        var remove = new Button { Content = Label("PresetRemoveParameter") };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,150,Auto"), ColumnSpacing = 8 };
        Grid.SetColumn(input, 1);
        Grid.SetColumn(remove, 2);
        row.Children.Add(label);
        row.Children.Add(input);
        row.Children.Add(remove);
        remove.Click += (_, _) =>
        {
            _values.Remove(parameter);
            ParameterRows.Children.Remove(row);
            RefreshParameters();
            ResetDeleteConfirmation();
        };

        _values.Add(parameter, input);
        ParameterRows.Children.Add(row);
    }

    private void OnSave(object? sender, RoutedEventArgs e)
    {
        if (OwnerModel is not { } owner) return;
        ResetDeleteConfirmation();
        var name = PresetName.Text?.Trim();
        if (string.IsNullOrEmpty(name) || _values.Count == 0)
        {
            Feedback.Text = Label("PresetMissingFields");
            return;
        }

        var values = new Dictionary<string, decimal>();
        foreach (var (parameter, input) in _values)
        {
            var value = ReadValue(input);
            if (value is not decimal number || !parameter.Accepts(number))
            {
                Feedback.Text = $"{Label("PresetInvalidValue")} {parameter.Label}";
                return;
            }
            values.Add(parameter.Id, number);
        }

        var id = _editingId ?? Guid.NewGuid();
        try
        {
            var next = new RadioPreset(id, name, values);
            var previous = owner.Presets.GetAll().FirstOrDefault(preset => preset.Id == id);
            owner.Presets.Save(next);
            if (previous is not null && !MainViewModel.SamePresetValues(previous, next))
                owner.InvalidateActivePreset(id);
            LoadPresets(id);
            Feedback.Text = Label("PresetSaved");
        }
        catch (Exception exception) when (MainViewModel.IsPresetStorageError(exception) || exception is ArgumentException)
        {
            Feedback.Text = exception.Message;
        }
    }

    private static decimal? ReadValue(Control input)
    {
        if (input is ComboBox { SelectedItem: PresetChoice choice }) return choice.Value;
        return input is TextBox text && PresetParameter.TryParse(text.Text, out var value) ? value : null;
    }

    private void OnDelete(object? sender, RoutedEventArgs e)
    {
        if (_editingId is not Guid id || OwnerModel is not { } owner) return;
        if (!_confirmDelete)
        {
            _confirmDelete = true;
            RefreshButtons();
            Feedback.Text = Label("PresetDeleteQuestion");
            return;
        }

        try
        {
            owner.Presets.Delete(id);
            owner.InvalidateActivePreset(id);
            LoadPresets(null);
            Feedback.Text = Label("PresetDeleted");
        }
        catch (Exception exception) when (MainViewModel.IsPresetStorageError(exception))
        {
            ResetDeleteConfirmation();
            Feedback.Text = exception.Message;
        }
    }

    private async void OnApply(object? sender, RoutedEventArgs e)
    {
        if (_editingId is not Guid id || OwnerModel is not { IsPresetApplying: false } owner) return;
        ResetDeleteConfirmation();
        var start = owner.StartApplyPreset(id);
        if (!start.Accepted || start.Completion is null)
        {
            Feedback.Text = start.ErrorCode switch
            {
                "radio_disconnected" => Label("PresetRadioDisconnected"),
                "radio_busy" => Label("PresetRadioBusy"),
                _ => start.ErrorMessage
            };
            return;
        }

        Feedback.Text = Label("PresetApplying");
        var result = await start.Completion;
        if (_editingId == id)
            Feedback.Text = result.Success ? Label("PresetApplied") : result.ErrorMessage;
    }

    private void ResetDeleteConfirmation()
    {
        _confirmDelete = false;
        RefreshButtons();
    }

    private void RefreshButtons()
    {
        ApplyButton.IsEnabled = _editingId.HasValue;
        DeleteButton.IsEnabled = _editingId.HasValue;
        DeleteButton.Content = Label(_confirmDelete ? "PresetConfirmDelete" : "PresetDelete");
    }

    private static string Label(string key) =>
        Application.Current?.TryFindResource(key, out var value) == true && value is string text ? text : key;
}
