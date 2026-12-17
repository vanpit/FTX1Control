using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed partial class SsbDetectionsOsdWindow : Window
{
    private const int GwlExStyle = -20;
    private const long WsExToolWindow = 0x80;
    private const long WsExAppWindow = 0x40000;
    private const long WsExLayered = 0x80000;
    private const long WsExNoActivate = 0x08000000;
    private const uint WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private static readonly IBrush ActiveBarBrush = new SolidColorBrush(Color.Parse("#8ECFF5"));
    private static readonly IBrush InactiveBarBrush = new SolidColorBrush(Color.Parse("#40516A7F"));
    private static readonly IBrush OutOfRangeActiveBarBrush = new SolidColorBrush(Color.Parse("#6895B2"));
    private static readonly IBrush OutOfRangeInactiveBarBrush = new SolidColorBrush(Color.Parse("#344253"));
    private readonly Dictionary<(long FrequencyHz, SsbMode Mode), DetectionRow> _rows = new();
    private IReadOnlyList<(long FrequencyHz, SsbMode Mode)> _previousSignalOrder = [];
    private IReadOnlyList<(long FrequencyHz, SsbMode Mode)> _previousConfidenceOrder = [];
    private SsbDetectionOsdSortOrder? _lastSortOrder;
    private SsbDetectionOsdSelection? _pendingSelection;
    private long? _pendingCurrentFrequencyHz;
    private int _pendingRasterHz;
    private SsbDetectionOsdSortOrder _pendingSortOrder;
    private bool _pendingShowTotalCount;
    private (long FrequencyHz, SsbMode Mode)? _hoveredTarget;
    private IntPtr _styledHandle;

    internal event Action<long, SsbMode>? DetectionSelected;
    internal event Action? PinRequested;

    internal SsbDetectionsOsdWindow()
    {
        Win32Properties.AddWindowStylesCallback(this, (style, exStyle) =>
            (style, (uint)GetInteractiveExtendedStyle(exStyle)));
        Win32Properties.AddWndProcHookCallback(this,
            (IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (message != WmMouseActivate)
                    return IntPtr.Zero;
                handled = true;
                return new IntPtr(MaNoActivate);
            });
        InitializeComponent();
        PointerExited += (_, _) => FlushPendingItems();
        Closed += (_, _) => _rows.Clear();
        ApplyWindowStyles();
    }

    internal static long GetInteractiveExtendedStyle(long style) =>
        (style | WsExToolWindow | WsExLayered | WsExNoActivate)
        & ~WsExAppWindow & ~EncoderOsdWindow.WsExTransparentStyle;

    internal void SetPinned(bool pinned)
    {
        PinIcon.Stroke = new SolidColorBrush(Color.Parse(pinned ? "#39AFFF" : "#758391"));
        ToolTip.SetTip(PinButton, pinned ? "Unpin OSD" : "Pin OSD");
    }

    private void OnPinClicked(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        PinRequested?.Invoke();

    internal void UpdateItems(SsbDetectionOsdSelection selection, long? currentFrequencyHz,
        int rasterHz, SsbDetectionOsdSortOrder sortOrder, bool showTotalCount)
    {
        if (_hoveredTarget is not null)
        {
            if (!selection.Items.Any(item => (item.FrequencyHz, item.Mode) == _hoveredTarget.Value)
                && _rows.TryGetValue(_hoveredTarget.Value, out var hoveredRow))
                hoveredRow.SetUnavailable();
            _pendingSelection = selection;
            _pendingCurrentFrequencyHz = currentFrequencyHz;
            _pendingRasterHz = rasterHz;
            _pendingSortOrder = sortOrder;
            _pendingShowTotalCount = showTotalCount;
            return;
        }
        ApplyItems(selection, currentFrequencyHz, rasterHz, sortOrder, showTotalCount);
    }

    internal void SetWindowGeometry(PixelPoint position, double width, double height)
    {
        if (Width != width)
            Width = width;
        if (Height != height)
            Height = height;
        if (Position != position)
            Position = position;
    }

    internal void ShowPrepared()
    {
        if (TryGetPlatformHandle()?.Handle != _styledHandle)
            ApplyWindowStyles();
        if (!IsVisible)
            Show();
    }

    private void ApplyItems(SsbDetectionOsdSelection selection, long? currentFrequencyHz,
        int rasterHz, SsbDetectionOsdSortOrder sortOrder, bool showTotalCount)
    {
        _pendingSelection = null;
        _pendingCurrentFrequencyHz = null;
        _pendingRasterHz = 0;
        _pendingShowTotalCount = false;
        if (_lastSortOrder != sortOrder)
        {
            _previousSignalOrder = [];
            _lastSortOrder = sortOrder;
        }
        var items = sortOrder == SsbDetectionOsdSortOrder.SignalStrength
            ? SsbDetectionOsdLogic.StabilizeSignalStrengthOrder(selection.Items, _previousSignalOrder)
            : sortOrder == SsbDetectionOsdSortOrder.Confidence
                ? SsbDetectionOsdLogic.StabilizeConfidenceOrder(selection.Items, _previousConfidenceOrder)
                : selection.Items;
        if (sortOrder == SsbDetectionOsdSortOrder.SignalStrength)
        {
            _previousSignalOrder = items.Select(item => (item.FrequencyHz, item.Mode)).ToArray();
            _previousConfidenceOrder = [];
        }
        else if (sortOrder == SsbDetectionOsdSortOrder.Confidence)
        {
            _previousConfidenceOrder = items.Select(item => (item.FrequencyHz, item.Mode)).ToArray();
            _previousSignalOrder = [];
        }
        var emptyKey = (long.MinValue, SsbMode.Usb);
        if (items.Count > 0 && _rows.Remove(emptyKey, out var previousEmpty))
            RowsPanel.Children.Remove(previousEmpty.Button);
        var targetKeys = new HashSet<(long FrequencyHz, SsbMode Mode)>();
        DetectionRow? currentRow = null;
        foreach (var item in items)
        {
            var key = (item.FrequencyHz, item.Mode);
            targetKeys.Add(key);
            if (!_rows.TryGetValue(key, out var row))
            {
                row = CreateRow(item);
                _rows.Add(key, row);
                RowsPanel.Children.Add(row.Button);
            }
            var isCurrent = currentFrequencyHz is long current
                && Math.Abs((double)item.FrequencyHz - current) <= rasterHz / 2d;
            row.Update(item, SsbDetectionOsdLogic.GetSignalStrengthLevel(item.SignalToNoiseDb),
                isCurrent);
            if (isCurrent)
                currentRow = row;
        }

        foreach (var key in _rows.Keys.Where(key => key != emptyKey && !targetKeys.Contains(key)).ToArray())
        {
            RowsPanel.Children.Remove(_rows[key].Button);
            _rows.Remove(key);
        }
        CountText.Text = showTotalCount
            ? $"{items.Count.ToString(CultureInfo.InvariantCulture)}/{selection.TotalDetectionCount.ToString(CultureInfo.InvariantCulture)}"
            : items.Count.ToString(CultureInfo.InvariantCulture);
        if (items.Count == 0)
        {
            if (!_rows.ContainsKey(emptyKey))
            {
                var empty = CreateEmptyRow();
                _rows.Add(emptyKey, empty);
                RowsPanel.Children.Add(empty.Button);
            }
            if (_rows[emptyKey].Button.Content is TextBlock placeholder)
                placeholder.Text = selection.TotalDetectionCount == 0
                    ? LanguageService.IsEnglish ? "No detections" : "Brak detekcji"
                    : LanguageService.IsEnglish ? "All detections filtered" : "Wszystkie detekcje odfiltrowane";
        }
        else
        {
            for (var index = 0; index < items.Count; index++)
            {
                var button = _rows[(items[index].FrequencyHz, items[index].Mode)].Button;
                var currentIndex = RowsPanel.Children.IndexOf(button);
                if (currentIndex != index)
                {
                    RowsPanel.Children.Remove(button);
                    RowsPanel.Children.Insert(index, button);
                }
            }
        }
        if (currentRow is { } rowToScroll)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (rowToScroll.IsCurrent && ReferenceEquals(rowToScroll.Button.Parent, RowsPanel))
                    rowToScroll.Button.BringIntoView();
            }, DispatcherPriority.Render);
        }
    }

    private DetectionRow CreateRow(SsbDetectionOsdItem item)
    {
        var button = new Button
        {
            Classes = { "ssb-detection-row" },
            Height = 30,
            Focusable = false,
            IsTabStop = false
        };
        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("24,*"), ColumnSpacing = 7 };
        var bars = new Canvas { Width = 22, Height = 18, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        var heights = new[] { 4d, 7d, 10d, 13d, 16d };
        var barShapes = new Rectangle[heights.Length];
        for (var index = 0; index < heights.Length; index++)
        {
            var bar = new Rectangle
            {
                Width = 3,
                Height = heights[index],
                RadiusX = 1,
                RadiusY = 1,
                Fill = InactiveBarBrush
            };
            Canvas.SetLeft(bar, index * 4 + 1);
            Canvas.SetTop(bar, 18 - heights[index]);
            bars.Children.Add(bar);
            barShapes[index] = bar;
        }
        var frequency = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            Foreground = new SolidColorBrush(Color.Parse("#F5F8FC")),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var confidence = new TextBlock
        {
            FontFamily = new FontFamily("Consolas"),
            FontSize = 13,
            FontWeight = FontWeight.SemiBold,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        var details = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 4,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
        };
        details.Children.Add(frequency);
        details.Children.Add(confidence);
        var selected = new Border
        {
            BorderBrush = Brushes.Transparent,
            BorderThickness = new Thickness(0, 0, 0, 1),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Bottom
        };
        Grid.SetColumn(details, 1);
        Grid.SetColumn(selected, 1);
        content.Children.Add(bars);
        content.Children.Add(details);
        content.Children.Add(selected);
        button.Content = content;
        var row = new DetectionRow(button, frequency, confidence, barShapes, selected, item.FrequencyHz, item.Mode);
        button.PointerEntered += (_, _) => _hoveredTarget = (row.FrequencyHz, row.Mode);
        button.PointerExited += (_, _) =>
        {
            if (_hoveredTarget == (row.FrequencyHz, row.Mode))
                _hoveredTarget = null;
            Dispatcher.UIThread.Post(FlushPendingItems);
        };
        button.Click += (_, _) =>
        {
            if (row.IsAvailable)
                DetectionSelected?.Invoke(row.FrequencyHz, row.Mode);
        };
        row.Update(item, SsbDetectionOsdLogic.GetSignalStrengthLevel(item.SignalToNoiseDb), false);
        return row;
    }

    private DetectionRow CreateEmptyRow()
    {
        var text = LanguageService.IsEnglish ? "No detections" : "Brak detekcji";
        var button = new Button
        {
            Classes = { "ssb-detection-row" },
            Height = 30,
            Focusable = false,
            IsTabStop = false,
            IsHitTestVisible = false,
            Content = new TextBlock
            {
                Text = text,
                FontSize = 12,
                Foreground = new SolidColorBrush(Color.Parse("#A1B2C5")),
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center
            }
        };
        return new DetectionRow(button, null, null, Array.Empty<Rectangle>(), null,
            long.MinValue, SsbMode.Usb);
    }

    private void FlushPendingItems()
    {
        if (_hoveredTarget is null && _pendingSelection is { } selection)
            ApplyItems(selection, _pendingCurrentFrequencyHz, _pendingRasterHz,
                _pendingSortOrder, _pendingShowTotalCount);
    }

    private void ApplyWindowStyles()
    {
        var handle = TryGetPlatformHandle();
        if (handle is null || handle.HandleDescriptor != "HWND")
            return;
        Marshal.SetLastPInvokeError(0);
        var style = GetWindowLongPtr(handle.Handle, GwlExStyle);
        if (style == IntPtr.Zero && Marshal.GetLastPInvokeError() != 0)
            throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        var updated = GetInteractiveExtendedStyle(style.ToInt64());
        if (updated != style.ToInt64())
        {
            Marshal.SetLastPInvokeError(0);
            if (SetWindowLongPtr(handle.Handle, GwlExStyle, new IntPtr(updated)) == IntPtr.Zero
                && Marshal.GetLastPInvokeError() != 0)
                throw new System.ComponentModel.Win32Exception(Marshal.GetLastPInvokeError());
        }
        _styledHandle = handle.Handle;
    }

    private static Color GetConfidenceColor(int confidencePercent)
    {
        var confidence = Math.Clamp(confidencePercent, 0, 100);
        return Color.FromRgb(
            (byte)Math.Round(255 * (100 - confidence) / 100d),
            (byte)Math.Round(255 * confidence / 100d),
            0);
    }

    private sealed class DetectionRow(Button button, TextBlock? frequency, TextBlock? confidence,
        Rectangle[] bars, Border? selected, long frequencyHz, SsbMode mode)
    {
        internal Button Button { get; } = button;
        internal long FrequencyHz { get; private set; } = frequencyHz;
        internal SsbMode Mode { get; private set; } = mode;
        internal bool IsAvailable { get; private set; } = frequency is not null;
        internal bool IsCurrent { get; private set; }

        internal void Update(SsbDetectionOsdItem item, int strength, bool isCurrent)
        {
            FrequencyHz = item.FrequencyHz;
            Mode = item.Mode;
            IsAvailable = true;
            IsCurrent = isCurrent;
            if (frequency is not null)
            {
                frequency.Text = string.Format(CultureInfo.InvariantCulture, "{0}.{1:000} {2:000}",
                    item.FrequencyHz / 1_000_000, item.FrequencyHz % 1_000_000 / 1000,
                    item.FrequencyHz % 1000);
                frequency.Foreground = new SolidColorBrush(Color.Parse(
                    item.IsInWaterfallRange ? "#F5F8FC" : "#AAB5C0"));
                if (confidence is not null)
                {
                    confidence.Text = $"({item.ConfidencePercent}%)";
                    confidence.Foreground = new SolidColorBrush(GetConfidenceColor(item.ConfidencePercent));
                }
                for (var index = 0; index < bars.Length; index++)
                    bars[index].Fill = item.IsInWaterfallRange
                        ? index < strength ? ActiveBarBrush : InactiveBarBrush
                        : index < strength ? OutOfRangeActiveBarBrush : OutOfRangeInactiveBarBrush;
                if (selected is not null)
                {
                    selected.BorderBrush = isCurrent
                        ? new SolidColorBrush(Color.Parse("#8ECFF5"))
                        : Brushes.Transparent;
                }
            }
        }

        internal void SetUnavailable()
        {
            IsAvailable = false;
            IsCurrent = false;
            if (frequency is not null)
                frequency.Foreground = new SolidColorBrush(Color.Parse("#758391"));
            if (confidence is not null)
                confidence.Foreground = new SolidColorBrush(Color.Parse("#758391"));
            foreach (var bar in bars)
                bar.Fill = InactiveBarBrush;
            if (selected is not null)
                selected.BorderBrush = Brushes.Transparent;
        }
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr GetWindowLongPtr64(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "GetWindowLongW", SetLastError = true)]
    private static extern IntPtr GetWindowLong32(IntPtr window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern IntPtr SetWindowLongPtr64(IntPtr window, int index, IntPtr value);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongW", SetLastError = true)]
    private static extern IntPtr SetWindowLong32(IntPtr window, int index, IntPtr value);

    private static IntPtr GetWindowLongPtr(IntPtr window, int index) =>
        IntPtr.Size == 8 ? GetWindowLongPtr64(window, index) : GetWindowLong32(window, index);
    private static IntPtr SetWindowLongPtr(IntPtr window, int index, IntPtr value) =>
        IntPtr.Size == 8 ? SetWindowLongPtr64(window, index, value) : SetWindowLong32(window, index, value);
}
