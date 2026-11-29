using CommunityToolkit.Mvvm.ComponentModel;
using FTX1Control.Services;

namespace FTX1Control.ViewModels;

public sealed class CallsignColorOption : ObservableObject
{
    private readonly string _polish;
    private readonly string _english;

    public CallsignColorOption(byte value, string brush, string polish, string english)
    {
        Value = value;
        Brush = brush;
        _polish = polish;
        _english = english;
    }

    public byte Value { get; }
    public string Brush { get; }
    public string Name => LanguageService.IsEnglish ? _english : _polish;
    public void NotifyLanguageChanged() => OnPropertyChanged(nameof(Name));
}
