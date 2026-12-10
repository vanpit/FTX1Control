using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FTX1Control.ViewModels;
using FTX1Control.Services;

namespace FTX1Control.Views;

public partial class KeyboardSettingsView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = System.TimeSpan.FromMilliseconds(50) };
    private EncoderModifierAssignmentViewModel? _capture;

    public KeyboardSettingsView()
    {
        InitializeComponent();
        EncoderKeyboardStateTracker.ShortcutCaptureChanged += OnShortcutCaptureChanged;
        _timer.Tick += (_, _) => UpdateCapture();
        DetachedFromVisualTree += (_, _) =>
        {
            _capture?.SetCapturing(false);
            _capture = null;
            EncoderKeyboardStateTracker.SetShortcutCapture(false);
            _timer.Stop();
            EncoderKeyboardStateTracker.ShortcutCaptureChanged -= OnShortcutCaptureChanged;
        };
        AttachedToVisualTree += (_, _) =>
        {
            EncoderKeyboardStateTracker.ShortcutCaptureChanged -= OnShortcutCaptureChanged;
            EncoderKeyboardStateTracker.ShortcutCaptureChanged += OnShortcutCaptureChanged;
        };
    }

    private void OnModifierGotFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: EncoderModifierAssignmentViewModel assignment })
        {
            _capture = assignment;
            assignment.SetCapturing(true);
            if (assignment.IsShortcut)
                EncoderKeyboardStateTracker.SetShortcutCapture(true);
            else
                UpdateCapture();
            _timer.Start();
        }
    }

    private void OnModifierLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: EncoderModifierAssignmentViewModel assignment } &&
            ReferenceEquals(_capture, assignment))
        {
            if (!assignment.IsShortcut) UpdateCapture();
            else EncoderKeyboardStateTracker.SetShortcutCapture(false);
            assignment.SetCapturing(false);
            _capture = null;
            _timer.Stop();
        }
    }

    private void UpdateCapture()
    {
        if (_capture is { IsShortcut: false } capture)
            capture.UpdateCandidate(MainViewModel.ReadEncoderModifiers(MainViewModel.IsGlobalKeyPressed));
    }

    private void OnShortcutCaptureChanged(EncoderModifiers shortcut) => _capture?.UpdateCandidate(shortcut);

    private void OnAssign(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: EncoderModifierAssignmentViewModel assignment })
        {
            if (!assignment.IsShortcut)
                assignment.UpdateCandidate(MainViewModel.ReadEncoderModifiers(MainViewModel.IsGlobalKeyPressed));
            assignment.Assign();
        }
    }

    private void OnClear(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: EncoderModifierAssignmentViewModel assignment })
            assignment.Clear();
    }

    private void OnReset(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: EncoderModifierAssignmentViewModel assignment })
            assignment.ResetDefault();
    }
}
