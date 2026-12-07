using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

public partial class KeyboardSettingsView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = System.TimeSpan.FromMilliseconds(50) };
    private EncoderModifierAssignmentViewModel? _capture;

    public KeyboardSettingsView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => UpdateCapture();
        DetachedFromVisualTree += (_, _) =>
        {
            _capture?.SetCapturing(false);
            _capture = null;
            _timer.Stop();
        };
    }

    private void OnModifierGotFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: EncoderModifierAssignmentViewModel assignment })
        {
            _capture = assignment;
            assignment.SetCapturing(true);
            UpdateCapture();
            _timer.Start();
        }
    }

    private void OnModifierLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox { DataContext: EncoderModifierAssignmentViewModel assignment } &&
            ReferenceEquals(_capture, assignment))
        {
            UpdateCapture();
            assignment.SetCapturing(false);
            _capture = null;
            _timer.Stop();
        }
    }

    private void UpdateCapture()
    {
        _capture?.UpdateCandidate(MainViewModel.ReadEncoderModifiers(MainViewModel.IsGlobalKeyPressed));
    }

    private void OnAssign(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: EncoderModifierAssignmentViewModel assignment })
        {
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
