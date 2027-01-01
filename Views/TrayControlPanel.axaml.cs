using System;
using System.IO;
using System.Linq;
using System.Windows.Input;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using FTX1Control.Services;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

internal sealed partial class TrayControlPanel : Window
{
    private static readonly TimeSpan PresetAnimationDuration = TimeSpan.FromMilliseconds(180);

    private static readonly string[] DeviceGlyphs =
    [
        "M12 3 A9 9 0 1 1 11.99 3 M12 7 V11 M12 12 L16 16",
        "M3 5 H21 V17 H3 Z M8 21 H16 M12 17 V21 M6 13 L9 10 L12 13 L17 8",
        "M4 4 H10 V10 H4 Z M14 4 H20 V10 H14 Z M4 14 H10 V20 H4 Z M14 14 H20 V20 H14 Z",
        "M2 12 H5 L8 5 L12 19 L16 8 L19 12 H22",
        "M4 4 H20 V10 H4 Z M4 14 H20 V20 H4 Z M7 7 H9 M7 17 H9 M15 7 H17 M15 17 H17",
        "M12 3 V20 M7 20 H17 M4 7 H20 M7 7 L3 15 H11 Z M17 7 L13 15 H21 Z"
    ];

    private static readonly IBrush[] Indicators =
    [
        Brush.Parse("#778593"), Brush.Parse("#73C6A0"), Brush.Parse("#E78C92"),
        Brush.Parse("#DDB36C"), Brush.Parse("#DDB36C")
    ];

    private readonly (TextBlock Label, TextBlock Value, Border Dot)[] _rows = new (TextBlock, TextBlock, Border)[6];
    private readonly Button[] _buttons = new Button[6];
    private readonly TextBlock[] _actionLabels = new TextBlock[6];
    private readonly Bitmap _logo;
    private readonly ICommand _powerOff;
    private readonly MainViewModel _model;
    private readonly Button _presetsButton;
    private readonly TextBlock _presetsLabel = new() { FontSize = 12 };
    private readonly StackPanel _presetRows = new() { Spacing = 2 };
    private readonly StackPanel _presetSection;
    private readonly PresetReveal _presetReveal;
    private readonly TextBlock _presetFeedback = new() { FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8, 4) };
    private bool? _isEnglish;
    private bool _presetsExpanded;
    private PixelRect _anchor;
    private Screen? _screen;

    public TrayControlPanel(string logoUri, string version, Action showMain, Action reset, Action showOsd,
        Action showSettings, ICommand powerOff, Action exit, MainViewModel model)
    {
        InitializeComponent();
        Win32Properties.AddWindowStylesCallback(this,
            (style, extended) => (style, (extended | 0x80u) & ~0x40000u)); // TOOLWINDOW, not APPWINDOW
        SizeToContent = SizeToContent.Height;
        ShowActivated = true; // Opened only by an explicit context-menu gesture; enables immediate Esc and keyboard navigation.
        _powerOff = powerOff;
        _model = model;
        _logo = LoadLogo(logoUri);
        Logo.Source = _logo;
        Version.Text = $"v{version}";

        for (var index = 0; index < _rows.Length; index++)
        {
            var label = new TextBlock { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis };
            var value = new TextBlock
            {
                FontSize = 11, Foreground = Brush.Parse("#B4C3CD"), TextTrimming = TextTrimming.CharacterEllipsis,
                HorizontalAlignment = HorizontalAlignment.Right
            };
            var dot = new Border { Width = 6, Height = 6, CornerRadius = new CornerRadius(3) };
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("17,*,1.05*,6"),
                ColumnSpacing = 9, Height = 26, Margin = new Thickness(3, 0) };
            Place(row, Glyph(DeviceGlyphs[index], Brush.Parse("#91A9B8")), 0);
            Place(row, label, 1);
            Place(row, value, 2);
            Place(row, dot, 3);
            Statuses.Children.Add(row);
            _rows[index] = (label, value, dot);
        }

        AddAction(0, "M3 4 H21 V16 H3 Z M8 21 H16 M12 16 V21", showMain, "primary");
        AddAction(1, "M3 10 V3 H10 M3 3 L12 12 M6 16 V20 H21 V7 H16", reset);
        AddAction(2, "M3 8 V4 H7 M17 4 H21 V8 M21 16 V20 H17 M7 20 H3 V16 M7 12 H17", showOsd);
        var accent = Brush.Parse("#9DE1E2");
        var presetHeader = new Grid { ColumnDefinitions = new ColumnDefinitions("17,*,Auto"), ColumnSpacing = 9 };
        Place(presetHeader, Glyph("M4 6 H20 M4 12 H20 M4 18 H20 M9 3 V9 M15 9 V15 M11 15 V21", accent), 0);
        Place(presetHeader, _presetsLabel, 1);
        var presetsRotation = new RotateTransform();
        var presetsArrow = new Avalonia.Controls.Shapes.Path
        {
            Data = Geometry.Parse("M0 0 L7 7 L14 0"),
            Width = 16,
            Height = 8,
            Stretch = Stretch.Fill,
            Stroke = accent,
            StrokeThickness = 1.65,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            RenderTransformOrigin = RelativePoint.Center,
            RenderTransform = presetsRotation
        };
        Place(presetHeader, presetsArrow, 2);
        _presetsButton = new Button { Content = presetHeader, FocusAdorner = null, Classes = { "trayAction" } };
        var presetsFrame = new Border
        {
            CornerRadius = new CornerRadius(8), Padding = new Thickness(5),
            Margin = new Thickness(8, 0, 4, 3), BorderThickness = new Thickness(1),
            BorderBrush = Brush.Parse("#34545D"), Background = Brush.Parse("#111D24"), Child = _presetRows
        };
        _presetReveal = new PresetReveal { Child = presetsFrame, ClipToBounds = true, IsHitTestVisible = false };
        _presetReveal.PropertyChanged += (_, e) =>
        {
            if (e.Property == PresetReveal.ProgressProperty)
                presetsRotation.Angle = 180 * _presetReveal.Progress;
        };
        _presetsButton.Click += (_, _) => TogglePresets();
        _presetSection = new StackPanel { Children = { _presetsButton, _presetReveal } };
        Actions.Children.Add(_presetSection);
        AddAction(3, "M12 4 A8 8 0 1 1 11.99 4 M12 9 A3 3 0 1 1 11.99 9", showSettings);
        AddAction(4, "M12 2 V11 M7 5 A8 8 0 1 0 17 5", () => _powerOff.Execute(null));
        Actions.Children.Add(new Border { Background = Brush.Parse("#32404A"), Height = 1, Margin = new Thickness(0, 3) });
        AddAction(5, "M12 4 H4 V20 H12 M10 12 H21 M17 8 L21 12 L17 16", exit, "exit");
        _powerOff.CanExecuteChanged += OnPowerAvailabilityChanged;
        OnPowerAvailabilityChanged(null, EventArgs.Empty);

        Deactivated += (_, _) => Close();
        Resized += (_, e) => Reposition(e.ClientSize);
        _model.PropertyChanged += OnPresetStateChanged;
    }

    private void TogglePresets()
    {
        _presetsExpanded = !_presetsExpanded;
        _presetReveal.IsHitTestVisible = _presetsExpanded;
        if (_presetsExpanded && _presetReveal.Progress == 0)
            LoadPresetRows();
        if (!_presetsExpanded && _presetRows.Children.OfType<Button>().Any(button => button.IsFocused))
            _presetsButton.Focus();
        UpdatePresetRows();
        _presetReveal.Progress = _presetsExpanded ? 1 : 0;
    }

    private void LoadPresetRows()
    {
        _presetRows.Children.Clear();
        _presetFeedback.Text = null;
        try
        {
            foreach (var preset in _model.GetPresetList())
            {
                var item = new Button
                {
                    Tag = preset.Id, FocusAdorner = null, Classes = { "trayAction" },
                    Content = new TextBlock { Text = preset.Name, FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis }
                };
                item.Click += async (_, _) => await ApplyPresetAsync(preset.Id);
                _presetRows.Children.Add(item);
            }
            if (_presetRows.Children.Count == 0)
                _presetFeedback.Text = PresetText("Brak zapisanych presetów.", "No saved presets.");
        }
        catch (Exception exception) when (MainViewModel.IsPresetStorageError(exception))
        {
            _presetFeedback.Text = PresetText("Nie udało się odczytać presetów.", "Could not read presets.");
        }
        _presetRows.Children.Add(_presetFeedback);
    }

    private async System.Threading.Tasks.Task ApplyPresetAsync(Guid id)
    {
        if (!_presetsExpanded || _model.IsPresetApplying) return;
        var start = _model.StartApplyPreset(id);
        if (!start.Accepted || start.Completion is null)
        {
            _presetFeedback.Text = start.ErrorCode switch
            {
                "radio_disconnected" => PresetText("Radio nie jest połączone.", "The radio is not connected."),
                "radio_busy" => PresetText("Radio nie jest gotowe. Poczekaj na odbiór.", "The radio is not ready. Wait for receive."),
                _ => start.ErrorMessage
            };
            UpdatePresetRows();
            return;
        }

        _presetFeedback.Text = PresetText("Stosowanie presetu…", "Applying preset…");
        UpdatePresetRows();
        var result = await start.Completion;
        _presetFeedback.Text = result.Success ? null : result.ErrorMessage;
        UpdatePresetRows();
    }

    private void OnPresetStateChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ActivePresetId) or nameof(MainViewModel.IsConnected)
            or nameof(MainViewModel.IsPresetApplying))
            UpdatePresetRows();
    }

    private void UpdatePresetRows()
    {
        foreach (var button in _presetRows.Children.OfType<Button>())
        {
            button.IsEnabled = _model.IsConnected && !_model.IsPresetApplying;
            button.IsTabStop = _presetsExpanded;
            button.Classes.Set("presetActive", button.Tag is Guid id && _model.ActivePresetId == id);
        }
        _presetFeedback.IsVisible = !string.IsNullOrEmpty(_presetFeedback.Text);
    }

    private static string PresetText(string polish, string english) => LanguageService.IsEnglish ? english : polish;

    private static Bitmap LoadLogo(string uri)
    {
        using var source = AssetLoader.Open(new Uri(uri));
        using var ico = new MemoryStream();
        source.CopyTo(ico);
        using var frame = new MemoryStream(SystemTrayController.GetIconFrame(ico.ToArray(), 64).ToArray());
        return new Bitmap(frame);
    }

    private static Control Glyph(string geometry, IBrush brush) => new Avalonia.Controls.Shapes.Path
    {
        Data = Geometry.Parse(geometry),
        Stretch = Stretch.Uniform,
        Stroke = brush,
        StrokeThickness = 1.65,
        StrokeLineCap = PenLineCap.Round,
        Width = 16,
        Height = 16
    };

    private static void Place(Grid grid, Control control, int column)
    {
        control.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(control, column);
        grid.Children.Add(control);
    }

    private void AddAction(int index, string geometry, Action action, string? accent = null)
    {
        var brush = Brush.Parse(accent switch { "primary" => "#B4E7F1", "exit" => "#E6A4A7", _ => "#DCE6ED" });
        var label = new TextBlock { Foreground = brush, FontSize = 12,
            FontWeight = accent == "primary" ? FontWeight.SemiBold : FontWeight.Normal };
        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("17,*,Auto"), ColumnSpacing = 9 };
        Place(row, Glyph(geometry, brush), 0);
        Place(row, label, 1);
        if (accent == "primary")
            Place(row, Glyph("M5 12 H18 M13 7 L18 12 L13 17", brush), 2);

        var button = new Button { Content = row, FocusAdorner = null };
        button.Classes.Add("trayAction");
        if (accent is not null) button.Classes.Add(accent);
        button.Click += (_, _) =>
        {
            if (index == 4 && !_powerOff.CanExecute(null)) return;
            Close();
            action();
        };
        Actions.Children.Add(button);
        _buttons[index] = button;
        _actionLabels[index] = label;
    }

    internal void UpdateLanguage()
    {
        var english = LanguageService.IsEnglish;
        if (_isEnglish == english) return;
        _isEnglish = english;
        SetText(ServicesHeading, english ? "DEVICES AND SERVICES" : "URZĄDZENIA I USŁUGI");
        SetText(_presetsLabel, PresetText("Presety", "Presets"));
        AutomationProperties.SetName(_presetsButton, _presetsLabel.Text);
        string[] labels = ["Pokaż główne okno", "Resetuj pozycję okna", "Pokaż OSD", "Ustawienia", "Wyłącz FTX-1", "Zamknij aplikację"];
        for (var index = 0; index < labels.Length; index++)
        {
            var label = index == 5 && !english
                ? "Zakończ aplikację" : LanguageService.TranslateStatus(labels[index]);
            SetText(_actionLabels[index], label);
            if (AutomationProperties.GetName(_buttons[index]) != label)
                AutomationProperties.SetName(_buttons[index], label);
        }
    }

    internal void SetStatus(int index, string label, string value, TrayIndicatorColor indicator)
    {
        var row = _rows[index];
        SetText(row.Label, LanguageService.TranslateStatus(label));
        SetText(row.Value, value);
        SetIndicator(row.Dot, indicator);
    }

    internal void SetRadio(string frequency, string receiver, string mode, string status, TrayIndicatorColor indicator)
    {
        SetText(Frequency, frequency);
        SetText(Receiver, receiver);
        SetText(Mode, mode);
        SetText(RadioStatus, status);
        FrequencyUnit.IsVisible = frequency != "—";
        ReceiverDetails.Opacity = receiver.Length == 0 ? 0 : 1;
        SetIndicator(RadioDot, indicator);
    }

    private static void SetText(TextBlock block, string value)
    {
        if (block.Text != value) block.Text = value;
    }

    private static void SetIndicator(Border dot, TrayIndicatorColor color)
    {
        var brush = Indicators[(int)color];
        if (dot.Background != brush) dot.Background = brush;
    }

    internal void ShowAt(PixelRect anchor)
    {
        _anchor = anchor;
        _screen = Screens.ScreenFromPoint(anchor.Center) ?? Screens.Primary;
        Width = 416;
        if (_screen is { } screen)
        {
            Width = Math.Min(Width, screen.WorkingArea.Width / screen.Scaling);
            MaxHeight = screen.WorkingArea.Height / screen.Scaling;
            Reposition(new Size(Width, Math.Min(600, MaxHeight)));
        }
        Show();
        Reposition(ClientSize);
        _buttons[0].Focus(); // Programmatic focus does not show the keyboard focus ring.
    }

    private void Reposition(Size size)
    {
        if (_screen is not { } screen) return;
        var pixels = new PixelSize((int)Math.Ceiling(size.Width * screen.Scaling),
            (int)Math.Ceiling(size.Height * screen.Scaling));
        var position = GetPosition(_anchor, screen.WorkingArea, pixels);
        if (Position != position) Position = position;
    }

    internal static PixelPoint GetPosition(PixelRect anchor, PixelRect work, PixelSize size)
    {
        var center = anchor.Center;
        var x = center.X - size.Width / 2;
        var y = center.Y - size.Height / 2;
        // Outside the work area, attach to the corresponding taskbar edge.
        // Inside it (overflow flyout or an auto-hidden taskbar), use the nearest screen edge.
        var left = center.X - work.X;
        var right = work.Right - center.X;
        var top = center.Y - work.Y;
        var bottom = work.Bottom - center.Y;
        var nearest = Math.Min(Math.Min(left, right), Math.Min(top, bottom));
        if (nearest == left)
            x = center.X < work.X ? work.X : anchor.Right;
        else if (nearest == right)
            x = (center.X >= work.Right ? work.Right : anchor.X) - size.Width;
        else if (nearest == top)
            y = center.Y < work.Y ? work.Y : anchor.Bottom;
        else
            y = (center.Y >= work.Bottom ? work.Bottom : anchor.Y) - size.Height;

        return new PixelPoint(
            Math.Clamp(x, work.X, Math.Max(work.X, work.Right - size.Width)),
            Math.Clamp(y, work.Y, Math.Max(work.Y, work.Bottom - size.Height)));
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        if (e.Key is Key.Up or Key.Down or Key.Home or Key.End)
        {
            var buttons = Actions.Children.SelectMany(control => control switch
            {
                Button button => new[] { button },
                StackPanel section when section == _presetSection => _presetsExpanded
                    ? _presetRows.Children.OfType<Button>().Prepend(_presetsButton)
                    : new[] { _presetsButton },
                _ => Enumerable.Empty<Button>()
            }).Where(button => button.IsEnabled).ToArray();
            var current = Array.FindIndex(buttons, button => button.IsFocused);
            var step = e.Key is Key.Up or Key.End ? -1 : 1;
            var index = e.Key == Key.Home ? -1 : e.Key == Key.End || current < 0 && step < 0 ? 0 : current;
            index = (index + step + buttons.Length) % buttons.Length;
            buttons[index].Focus(NavigationMethod.Directional);
            e.Handled = true;
            return;
        }

        base.OnKeyDown(e);
    }

    private void OnPowerAvailabilityChanged(object? sender, EventArgs e) =>
        _buttons[4].IsEnabled = _powerOff.CanExecute(null);

    protected override void OnClosed(EventArgs e)
    {
        _powerOff.CanExecuteChanged -= OnPowerAvailabilityChanged;
        _model.PropertyChanged -= OnPresetStateChanged;
        Logo.Source = null;
        _logo.Dispose();
        base.OnClosed(e);
    }

    private sealed class PresetReveal : Decorator
    {
        public static readonly StyledProperty<double> ProgressProperty =
            AvaloniaProperty.Register<PresetReveal, double>(nameof(Progress));

        static PresetReveal() => AffectsMeasure<PresetReveal>(ProgressProperty);

        public PresetReveal()
        {
            Transitions =
            [
                new DoubleTransition
                {
                    Property = ProgressProperty, Duration = PresetAnimationDuration, Easing = new CubicEaseInOut()
                }
            ];
        }

        public double Progress
        {
            get => GetValue(ProgressProperty);
            set => SetValue(ProgressProperty, value);
        }

        protected override Size MeasureOverride(Size availableSize)
        {
            var fullSize = base.MeasureOverride(availableSize.WithHeight(double.PositiveInfinity));
            return fullSize.WithHeight(fullSize.Height * Progress);
        }

        // Only the viewport shrinks. Rows keep their natural height and are clipped, not scaled.
        protected override Size ArrangeOverride(Size finalSize)
        {
            base.ArrangeOverride(finalSize.WithHeight(Child?.DesiredSize.Height ?? 0));
            return finalSize;
        }
    }
}
