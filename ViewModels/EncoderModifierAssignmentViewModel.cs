using System;
using System.Collections.Generic;
using FTX1Control.Services;

namespace FTX1Control.ViewModels;

public sealed class EncoderModifierAssignmentViewModel : ViewModelBase
{
    private readonly string _polishLabel;
    private readonly string _englishLabel;
    private readonly EncoderModifiers _defaultModifiers;
    private readonly Func<EncoderModifiers, bool> _assign;
    private readonly Func<bool> _clear;
    private EncoderModifiers _saved;
    private EncoderModifiers _candidate;
    private bool _isCapturing;
    internal bool IsShortcut { get; }

    internal EncoderModifierAssignmentViewModel(string polishLabel, string englishLabel,
        EncoderModifiers saved, EncoderModifiers defaultModifiers,
        Func<EncoderModifiers, bool> assign, Func<bool> clear, bool isShortcut = false)
    {
        _polishLabel = polishLabel;
        _englishLabel = englishLabel;
        _defaultModifiers = defaultModifiers;
        _assign = assign;
        _clear = clear;
        IsShortcut = isShortcut;
        _saved = _candidate = saved;
    }

    public string Label => LanguageService.IsEnglish ? _englishLabel : _polishLabel;
    public string ModifierText
    {
        get
        {
            var displayed = _isCapturing ? _candidate : _saved;
            var names = new List<string>();
            if ((displayed & EncoderModifiers.Control) != 0) names.Add("Ctrl");
            if ((displayed & EncoderModifiers.Alt) != 0) names.Add("Alt");
            if ((displayed & EncoderModifiers.AltGr) != 0) names.Add("AltGr");
            if ((displayed & EncoderModifiers.Windows) != 0) names.Add("Win");
            if ((displayed & EncoderModifiers.Shift) != 0) names.Add("Shift");
            var key = EncoderKeyboardStateTracker.ShortcutKey(displayed);
            if (key is >= 0x41 and <= 0x5A or >= 0x30 and <= 0x39) names.Add(((char)key).ToString());
            else if (key is >= 0x70 and <= 0x7B) names.Add($"F{key - 0x6F}");
            else if (key != 0)
            {
                var name = key switch
                {
                    0xBA => ";", 0xBB => "=", 0xBC => ",", 0xBD => "-", 0xBE => ".", 0xBF => "/",
                    0xDB => "[", 0xDC => "\\", 0xDD => "]", 0xDE => "'",
                    _ => null
                };
                if (name is not null) names.Add(name);
            }
            return names.Count == 0 ? (LanguageService.IsEnglish ? "None" : "Brak") : string.Join(" + ", names);
        }
    }
    internal void Assign()
    {
        if (_assign(_candidate)) _saved = _candidate;
        else _candidate = _saved;
        OnPropertyChanged(nameof(ModifierText));
    }

    internal void Clear()
    {
        if (_clear()) _saved = EncoderModifiers.None;
        _candidate = _saved;
        OnPropertyChanged(nameof(ModifierText));
    }

    internal void ResetDefault()
    {
        if (_defaultModifiers == EncoderModifiers.None)
        {
            Clear();
            return;
        }
        _candidate = _defaultModifiers;
        Assign();
    }

    internal void SetCapturing(bool capturing)
    {
        _isCapturing = capturing;
        if (!capturing && !IsShortcut) _candidate = _saved;
        OnPropertyChanged(nameof(ModifierText));
    }

    internal void UpdateCandidate(EncoderModifiers modifiers)
    {
        if (_candidate == modifiers) return;
        _candidate = modifiers;
        OnPropertyChanged(nameof(ModifierText));
    }

    internal void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(ModifierText));
    }
}
