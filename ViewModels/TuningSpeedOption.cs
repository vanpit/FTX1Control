using CommunityToolkit.Mvvm.ComponentModel;
using FTX1Control.Services;

namespace FTX1Control.ViewModels;

public sealed class TuningSpeedOption : ObservableObject
{
    private readonly string _polish;
    private readonly string _english;

    public TuningSpeedOption(string polish, string english)
    {
        _polish = polish;
        _english = english;
    }

    public string Name => LanguageService.IsEnglish ? _english : _polish;
    public void NotifyLanguageChanged() => OnPropertyChanged(nameof(Name));
}
