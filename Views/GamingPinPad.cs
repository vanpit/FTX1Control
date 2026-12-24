using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using FTX1Control.ViewModels;
using static FTX1Control.Views.GamingArt;

namespace FTX1Control.Views;

// Pointer-only entry keeps keyboard focus in the game.
internal sealed class GamingPinPad : Control
{
    private const string Keys = "1234567890ABCDEFGHIJKLMNOPQRSTUVWXYZ/←×✓";
    internal string? Draft { get; private set; }
    private MainViewModel.PinOsdSnapshot? _snapshot;
    private Func<string, bool>? _save;
    internal event Action? Finished;
    internal GamingPinPad()
    {
        IsVisible = false;
        PointerPressed += (_, e) =>
        {
            var p = e.GetPosition(this);
            int row = (int)Math.Floor((p.Y / Bounds.Height - .2) * 5);
            if (row is < 0 or > 3 || Draft == null) return;
            char key = Keys[row * 10 + Math.Clamp((int)(p.X / Bounds.Width * 10), 0, 9)];
            if (key == '×' || key == '✓' && Draft.Length > 0 && _save?.Invoke(Draft) == true) Cancel();
            else if (key == '←') Draft = Draft[..Math.Max(0, Draft.Length - 1)];
            else if (key != '✓' && Draft.Length < 16) Draft += key;
            InvalidateVisual();
            e.Handled = true;
        };
    }

    internal void Begin(MainViewModel.PinOsdSnapshot pin, string draft, Func<string, bool> save)
    {
        (_snapshot, Draft, _save) = (pin, draft, save);
        InvalidateVisual();
    }

    internal void CancelIfChanged(MainViewModel.PinOsdSnapshot? pin)
    {
        if (pin != _snapshot) Cancel();
    }

    internal void Cancel()
    {
        if (Draft == null) return;
        Draft = null;
        _snapshot = null;
        _save = null;
        IsVisible = false;
        Finished?.Invoke();
    }

    public override void Render(DrawingContext c)
    {
        double w = Bounds.Width / 10, h = Bounds.Height / 5;
        c.DrawRectangle(Dark, null, new Rect(Bounds.Size));
        Label(c, $"PIN {_snapshot?.FrequencyHz}  {Draft}_", 0, h * .5, w * 10, h * .72, Lime);
        for (int i = 0; i < Keys.Length; i++)
            Label(c, Keys[i].ToString(), w * (i % 10), h * (1.5 + i / 10), w, h * .78, i >= 37 ? Cyan : Ice, true);
    }
}
