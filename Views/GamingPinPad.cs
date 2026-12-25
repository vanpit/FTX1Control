using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using FTX1Control.ViewModels;
using static FTX1Control.Views.GamingArt;

namespace FTX1Control.Views;

internal sealed class GamingPinPad : Decorator
{
    private const string Keys = "1234567890ABCDEFGHIJKLMNOPQRSTUVWXYZ/←×✓";
    internal readonly TextBox Editor = new()
    {
        IsVisible = false, MaxLength = 16, MinHeight = 0, MinWidth = 0,
        FontFamily = new FontFamily("Consolas"), FontWeight = FontWeight.Bold,
        Foreground = Lime, CaretBrush = Lime, Background = Dark, BorderBrush = Lime,
        BorderThickness = new Thickness(1), Padding = new Thickness(3, 0),
        VerticalContentAlignment = VerticalAlignment.Center, SelectionBrush = Cyan,
        SelectionForegroundBrush = Dark, FocusAdorner = null
    };
    internal void SetBackplate(IBrush brush)
    {
        Editor.Background = brush;
        Editor.Resources["TextControlBackgroundFocused"] = brush;
        Editor.Resources["TextControlBackgroundPointerOver"] = brush;
        InvalidateVisual();
    }

    internal string? Draft => _snapshot == null ? null : Editor.Text ?? "";
    internal event Action? EditRequested;
    internal bool Editing => Editor.IsVisible;
    private MainViewModel.PinOsdSnapshot? _snapshot;
    private Func<string, bool>? _save;
    internal event Action? Finished;
    internal GamingPinPad()
    {
        IsVisible = false;
        Child = Editor;
        Editor.Resources["TextControlBackgroundFocused"] = Dark;
        Editor.Resources["TextControlBackgroundPointerOver"] = Dark;
        Editor.Resources["TextControlBorderBrushFocused"] = Lime;
        Editor.Resources["TextControlBorderThemeThicknessFocused"] = new Thickness(1);
        Editor.TextChanged += (_, _) => Normalize();
        Editor.AddHandler(KeyDownEvent, (_, e) =>
        {
            if (e.Key is not (Key.Enter or Key.Escape)) return;
            e.Handled = true;
            if (e.Key == Key.Enter) Confirm();
            else Cancel();
        }, RoutingStrategies.Tunnel);
        PointerPressed += (_, e) =>
        {
            if (Draft == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
            var p = e.GetPosition(this);
            if (p.Y < Bounds.Height * .2)
            {
                if (!Editing && p.X >= FieldLeft(Bounds.Size))
                {
                    e.Handled = true;
                    EditRequested?.Invoke();
                }
                return;
            }
            int row = (int)Math.Floor((p.Y / Bounds.Height - .2) * 5);
            if (row is < 0 or > 3) return;
            char key = Keys[row * 10 + Math.Clamp((int)(p.X / Bounds.Width * 10), 0, 9)];
            e.Handled = true;
            if (key == '×') { Cancel(); return; }
            if (key == '✓') { Confirm(); return; }
            var text = Draft;
            int start = Editing ? Math.Min(Editor.SelectionStart, Editor.SelectionEnd) : text.Length;
            int end = Editing ? Math.Max(Editor.SelectionStart, Editor.SelectionEnd) : text.Length;
            if (key == '←' && start == end && start > 0) start--;
            if (key != '←' && text.Length == 16 && start == end) return;
            var insert = key == '←' ? "" : key.ToString();
            Editor.Text = text[..start] + insert + text[end..];
            Editor.CaretIndex = Editor.SelectionStart = Editor.SelectionEnd = start + insert.Length;
            if (Editing) Editor.Focus();
            InvalidateVisual();
        };
    }

    // Leave room for the original monospace frequency prefix and two spaces.
    private double FieldLeft(Size size) => Math.Min(size.Width * .45,
        $"PIN {_snapshot?.FrequencyHz}  ".Length * size.Height * .144 * .55);

    protected override Size ArrangeOverride(Size size)
    {
        var left = FieldLeft(size);
        Editor.Arrange(new Rect(left, 0, size.Width - left, size.Height / 5));
        return size;
    }

    protected override Size MeasureOverride(Size size)
    {
        if (double.IsFinite(size.Width) && double.IsFinite(size.Height))
            Editor.FontSize = Math.Max(1, Math.Min(size.Height * .135, size.Width * .049));
        return base.MeasureOverride(size);
    }

    private void Normalize()
    {
        var text = Editor.Text ?? "";
        var normalized = MainWindow.NormalizePinnedCallSign(text, out _);
        if (text == normalized) return;
        var caret = MainWindow.NormalizePinnedCallSign(text[..Math.Min(Editor.CaretIndex, text.Length)], out _).Length;
        Editor.Text = normalized;
        Editor.CaretIndex = caret;
    }

    internal void SetEditing(bool active)
    {
        Editor.IsVisible = active;
        if (active)
        {
            Editor.Focus();
            Editor.CaretIndex = Editor.SelectionStart = Editor.SelectionEnd = Draft?.Length ?? 0;
        }
        InvalidateVisual();
    }

    private void Confirm()
    {
        var call = MainWindow.NormalizePinnedCallSign(Draft ?? "", out var rejected);
        if (!rejected && call.Length > 0 && _save?.Invoke(call) == true) Cancel();
    }

    internal void Begin(MainViewModel.PinOsdSnapshot pin, string draft, Func<string, bool> save)
    {
        (_snapshot, _save) = (pin, save);
        Editor.Text = MainWindow.NormalizePinnedCallSign(draft, out _);
        InvalidateVisual();
    }

    internal void CancelIfChanged(MainViewModel.PinOsdSnapshot? pin)
    {
        if (pin != _snapshot) Cancel();
    }

    internal void Cancel()
    {
        if (Draft == null) return;
        SetEditing(false);
        _snapshot = null;
        _save = null;
        IsVisible = false;
        Finished?.Invoke();
    }

    public override void Render(DrawingContext c)
    {
        double w = Bounds.Width / 10, h = Bounds.Height / 5;
        c.DrawRectangle(Editor.Background, null, new Rect(Bounds.Size));
        if (Editing) Label(c, $"PIN {_snapshot?.FrequencyHz}", 0, h * .5, FieldLeft(Bounds.Size) - 3, h * .72, Lime);
        else Label(c, $"PIN {_snapshot?.FrequencyHz}  {Draft}_", 0, h * .5, w * 10, h * .72, Lime);
        for (int i = 0; i < Keys.Length; i++)
            Label(c, Keys[i].ToString(), w * (i % 10), h * (1.5 + i / 10), w, h * .78, i >= 37 ? Cyan : Ice, true);
    }
}
