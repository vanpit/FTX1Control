using System;
using System.Globalization;
using System.Linq;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace FTX1Control.Views;

public partial class FrequencyEntry : UserControl
{
    private readonly TextBox[] _digits;
    private int _openVersion;

    public event Action<int>? Submitted;
    public event Action? Cancelled;

    public FrequencyEntry()
    {
        InitializeComponent();
        _digits = FrequencyDigits.Children.OfType<TextBox>().ToArray();
        foreach (var digit in _digits)
        {
            digit.AddHandler(TextInputEvent, OnDigitTextInput, RoutingStrategies.Tunnel);
            digit.AddHandler(TextBox.PastingFromClipboardEvent, (_, e) => e.Handled = true);
        }
        AddHandler(KeyDownEvent, OnEditorKeyDown, RoutingStrategies.Tunnel);
    }

    public void Open()
    {
        foreach (var digit in _digits)
        {
            digit.Text = string.Empty;
        }
        IsVisible = true;
        _digits[0].Focus();
        var version = ++_openVersion;
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && version == _openVersion && _digits.All(digit => string.IsNullOrEmpty(digit.Text)))
            {
                _digits[0].Focus();
            }
        }, DispatcherPriority.Input);
    }

    private void OnDigitTextInput(object? sender, TextInputEventArgs e)
    {
        e.Handled = true;
        if (sender is not TextBox digit || e.Text is not { Length: 1 } text || text[0] is < '0' or > '9')
        {
            return;
        }

        var index = Array.IndexOf(_digits, digit);
        digit.Text = text;
        if (_digits.All(field => !string.IsNullOrEmpty(field.Text)))
        {
            Submit();
        }
        else if (index < _digits.Length - 1)
        {
            _digits[index + 1].Focus();
        }
    }

    private void OnEditorKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancelled?.Invoke();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            Submit();
        }
        else if (e.Source is TextBox digit && Array.IndexOf(_digits, digit) is var index && index >= 0)
        {
            if (e.Key == Key.Back)
            {
                e.Handled = true;
                if (!string.IsNullOrEmpty(digit.Text))
                {
                    digit.Text = string.Empty;
                }
                else if (index > 0)
                {
                    _digits[index - 1].Text = string.Empty;
                    _digits[index - 1].Focus();
                }
            }
            else if (e.Key == Key.Left && index > 0)
            {
                e.Handled = true;
                _digits[index - 1].Focus();
            }
            else if (e.Key == Key.Right && index < _digits.Length - 1)
            {
                e.Handled = true;
                _digits[index + 1].Focus();
            }
        }
    }

    private void Submit()
    {
        var text = string.Concat(_digits.Select(digit => string.IsNullOrEmpty(digit.Text) ? "0" : digit.Text));
        Submitted?.Invoke(int.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture));
    }

    private void OnCloseClicked(object? sender, RoutedEventArgs e) => Cancelled?.Invoke();
}
