using CommunityToolkit.Mvvm.ComponentModel;

namespace FTX1Control.ViewModels;

public partial class SettingsWindowViewModel : ViewModelBase
{
    private static string _lastCategory = "General";

    [ObservableProperty]
    private string _selectedCategory = _lastCategory;

    partial void OnSelectedCategoryChanged(string value)
    {
        _lastCategory = value;
    }
}
