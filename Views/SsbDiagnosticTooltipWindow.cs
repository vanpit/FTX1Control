using System;
using System.Collections.Generic;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Platform;

namespace FTX1Control.Views;

internal sealed class SsbDiagnosticTooltipWindow : Window
{
    private readonly StackPanel _columns = new() { Orientation = Avalonia.Layout.Orientation.Horizontal, Spacing = 14 };
    private readonly List<TextBlock> _textBlocks = new();
    private string? _text;
    private Size _available;
    private int _columnCount = 1;
    private int _fontSize = 11;

    internal string? DiagnosticText => _text;

    internal SsbDiagnosticTooltipWindow()
    {
        Win32Properties.AddWindowStylesCallback(this,
            (style, exStyle) => (style, (uint)EncoderOsdWindow.GetOsdExtendedStyle(exStyle)));
        CanResize = false;
        WindowDecorations = WindowDecorations.None;
        ShowInTaskbar = false;
        ShowActivated = false;
        Topmost = true;
        Focusable = false;
        IsHitTestVisible = false;
        Background = Brushes.Transparent;
        TransparencyLevelHint = new[] { WindowTransparencyLevel.Transparent };
        Content = new Border
        {
            Background = new SolidColorBrush(Color.Parse("#F2161D25")),
            BorderBrush = new SolidColorBrush(Color.Parse("#73879B")),
            BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10), Child = _columns
        };
    }

    internal void Present(string text, Window owner, PixelPoint anchor, Screen screen)
    {
        var scale = screen.Scaling;
        var area = screen.WorkingArea;
        var available = new Size(Math.Max(1, area.Width / scale - 24), Math.Max(1, area.Height / scale - 24));
        if (_text != text || _available != available)
        {
            _text = text;
            _available = available;
            LayoutText(text, available);
        }
        var size = new PixelSize((int)Math.Ceiling(Width * scale), (int)Math.Ceiling(Height * scale));
        Position = new PixelPoint(
            Math.Clamp(anchor.X, area.X, Math.Max(area.X, area.Right - size.Width)),
            Math.Clamp(anchor.Y - size.Height - 8, area.Y, Math.Max(area.Y, area.Bottom - size.Height)));
        if (!IsVisible)
        {
            if (TryGetPlatformHandle()?.HandleDescriptor == "HWND")
                EncoderOsdWindow.ApplyPassiveWindowStyles(this);
            Show(owner);
        }
    }

    private void LayoutText(string text, Size available)
    {
        var maxColumns = Math.Max(1, Math.Min(6, (int)(available.Width / 220)));
        var lineCount = 1;
        foreach (var ch in text)
            if (ch == '\n') lineCount++;
        for (var fontSize = _fontSize; fontSize >= 9; fontSize--)
        {
            for (var count = Math.Min(_columnCount, maxColumns); count <= maxColumns; count++)
            {
                var columnWidth = Math.Min(560, Math.Max(1, (available.Width - 22 - (count - 1) * 14) / count));
                while (_textBlocks.Count < count)
                {
                    var block = new TextBlock { TextWrapping = TextWrapping.Wrap,
                        Foreground = new SolidColorBrush(Color.Parse("#F5F8FC")) };
                    _textBlocks.Add(block);
                    _columns.Children.Add(block);
                }
                var start = 0;
                for (var i = 0; i < _textBlocks.Count; i++)
                {
                    var block = _textBlocks[i];
                    block.IsVisible = i < count;
                    if (i >= count) continue;
                    var end = start;
                    if (i == count - 1)
                        end = text.Length;
                    else
                        for (var line = i * lineCount / count; line < (i + 1) * lineCount / count; line++)
                        {
                            var newline = text.IndexOf('\n', end);
                            end = newline < 0 ? text.Length : newline + 1;
                        }
                    block.Text = count == 1 ? text : text.Substring(start, end - start);
                    block.FontSize = fontSize;
                    block.MaxWidth = columnWidth;
                    start = end;
                }
                _columns.InvalidateMeasure();
                var content = (Control)Content!;
                content.InvalidateMeasure();
                content.Measure(new Size(available.Width, double.PositiveInfinity));
                var desired = content.DesiredSize;
                Width = Math.Min(available.Width, desired.Width);
                Height = Math.Min(available.Height, desired.Height);
                if (desired.Height <= available.Height)
                {
                    _columnCount = count;
                    _fontSize = fontSize;
                    return;
                }
            }
        }
    }
}
