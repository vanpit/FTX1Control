using System;
using System.Globalization;
using System.IO;
using System.Diagnostics;
using System.ComponentModel;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;

namespace FTX1Control.Views;

public partial class MainWindow : Window
{
    private static readonly IBrush CatLogTransmitBrush = new SolidColorBrush(Color.Parse("#3DB5F0"));
    private static readonly string WindowPositionPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FTX1Control",
        "window-position.txt");
    private readonly string _windowPositionPath;
    private PixelPoint? _savedWindowPosition;
    private PixelPoint? _lastKnownWindowPosition;
    private double _lastCatLogVerticalOffset;
    private double _catLogManualScrollOffset;
    private Size _lastCatLogExtent;
    private Size _lastCatLogViewport;
    private bool _catLogContentUpdatePending;
    private PinnedFrequencyViewModel? _pendingPinnedCallSignFocus;
    private TextBox? _editingPinnedCallSign;
    private Point? _mainFrequencyPointerPosition;
    private Point? _subFrequencyPointerPosition;
    private readonly DispatcherTimer _clockTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly DispatcherTimer _callSignToastTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    private readonly DispatcherTimer _encoderModifierTimer = new() { Interval = TimeSpan.FromMilliseconds(50) };
    private EncoderModifierAssignmentViewModel? _encoderModifierCapture;
    private readonly Func<int, bool> _encoderModifierKeyState;
    private readonly Cursor _frequencyEditCursor;
    private readonly Cursor _frequencyReadOnlyCursor;
    private bool _isSendingCallSign;
    private bool _isWindowClosed;
    internal Action? ShutdownStarting { get; set; }
    internal bool IsolatedProbe { get; set; }
    private bool _shutdownStarted;
    private bool _shutdownCompleted;
    private bool _allowApplicationExit;
    private bool _hasOpened;
    private SettingsWindow? _settingsWindow;

    public MainWindow() : this(MainViewModel.IsGlobalKeyPressed)
    {
    }

    internal MainWindow(Func<int, bool> encoderModifierKeyState)
        : this(encoderModifierKeyState, WindowPositionPath)
    {
    }

    internal MainWindow(string windowPositionPath)
        : this(MainViewModel.IsGlobalKeyPressed, windowPositionPath)
    {
    }

    private MainWindow(Func<int, bool> encoderModifierKeyState, string windowPositionPath)
    {
        _encoderModifierKeyState = encoderModifierKeyState;
        _windowPositionPath = windowPositionPath;
        InitializeComponent();
        _frequencyEditCursor = new Cursor(StandardCursorType.Hand);
        _frequencyReadOnlyCursor = new Cursor(StandardCursorType.Arrow);
        MainFrequencyEntry.Cancelled += () => CloseFrequencyEditor(MainFrequencyEntry, MainVfoFrame, MainCallSignDisplays);
        SubFrequencyEntry.Cancelled += () => CloseFrequencyEditor(SubFrequencyEntry, SubVfoFrame, SubCallSignDisplays);
        MainFrequencyEntry.Submitted += frequency => SubmitFrequency(MainFrequencyEntry, MainVfoFrame, MainCallSignDisplays, 0, frequency);
        SubFrequencyEntry.Submitted += frequency => SubmitFrequency(SubFrequencyEntry, SubVfoFrame, SubCallSignDisplays, 1, frequency);
        _savedWindowPosition = LoadWindowPosition(_windowPositionPath, out var malformed);
        if ((malformed || _savedWindowPosition is PixelPoint initial && !IsReachable(initial))
            && Screens.Primary is { } primary)
        {
            _savedWindowPosition = primary.WorkingArea.Position;
            SaveWindowPosition(_savedWindowPosition.Value);
        }
        CatLogScrollViewer.ScrollChanged += OnCatLogScrollChanged;
        Opened += (_, _) =>
        {
            _hasOpened = true;
            EncoderKeyboardStateTracker.Attach(this);
            UpdateClock();
            _clockTimer.Start();
            if (_savedWindowPosition is PixelPoint savedPosition)
            {
                ApplyStoredPosition(savedPosition);
            }

            CaptureWindowPosition();
        };
        Activated += (_, _) => EncoderKeyboardStateTracker.Resynchronize();
        _clockTimer.Tick += (_, _) => UpdateClock();
        _encoderModifierTimer.Tick += (_, _) => UpdateEncoderModifierCapture();
        _callSignToastTimer.Tick += (_, _) =>
        {
            CallSignToast.IsVisible = false;
            _callSignToastTimer.Stop();
        };
        PositionChanged += (_, _) => CaptureWindowPosition();
        Loaded += (_, _) =>
        {
            if (DataContext is MainViewModel viewModel)
            {
                viewModel.PropertyChanged += OnMainViewModelPropertyChanged;
                UpdateFrequencyCursors(viewModel);
                UpdateVfoBlur(MainFrequencyEntry, MainVfoFrame, MainCallSignDisplays);
                UpdateVfoBlur(SubFrequencyEntry, SubVfoFrame, SubCallSignDisplays);
                viewModel.CatLogOldestLineRemoved += OnCatLogOldestLineRemoved;
                viewModel.CatLogLineAdded += OnCatLogLineAdded;
                viewModel.Log4OmMessageReceived += OnLog4OmMessageReceived;
                CatLogText.Inlines!.Clear();
                if (!string.IsNullOrEmpty(viewModel.CatLog))
                {
                    foreach (var line in viewModel.CatLog.Split(new[] { Environment.NewLine }, StringSplitOptions.None))
                    {
                        OnCatLogLineAdded(line);
                    }
                }
                UpdateVolumeFill(MainVolumeTrack, MainVolumeFill, viewModel.MainVolumeLevel);
                UpdateVolumeFill(SubVolumeTrack, SubVolumeFill, viewModel.SubVolumeLevel);
            }
        };
        Closing += OnClosing;
        Closed += (_, _) =>
        {
            EncoderKeyboardStateTracker.Detach(this);
            _isWindowClosed = true;
            _clockTimer.Stop();
            _callSignToastTimer.Stop();
            _encoderModifierTimer.Stop();
            _encoderModifierCapture = null;
            LayoutUpdated -= OnPinnedCallSignFocusLayoutUpdated;
            _pendingPinnedCallSignFocus = null;
            if (DataContext is MainViewModel viewModel)
            {
                viewModel.PropertyChanged -= OnMainViewModelPropertyChanged;
                viewModel.CatLogOldestLineRemoved -= OnCatLogOldestLineRemoved;
                viewModel.CatLogLineAdded -= OnCatLogLineAdded;
                viewModel.CloseRequested -= OnCloseRequested;
                viewModel.Log4OmMessageReceived -= OnLog4OmMessageReceived;
            }
        };
    }

    internal async void InitializeBackgroundServices()
    {
        EncoderKeyboardStateTracker.Attach(this);
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.CloseRequested += OnCloseRequested;
            if (!IsolatedProbe)
                await viewModel.TryConnectOnStartupAsync();
        }
    }

    internal void RestoreFromSystemTray()
    {
        if (_isWindowClosed) return;
        var position = GetKnownWindowPosition();
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        if (position is PixelPoint savedPosition)
            ApplyStoredPosition(savedPosition);
        Activate();
    }

    internal void RequestExitFromSystemTray()
    {
        _allowApplicationExit = true;
        Close();
    }

    private async void OnClosing(object? sender, WindowClosingEventArgs e)
    {
        if (_shutdownCompleted)
            return;

        if (OperatingSystem.IsWindows()
            && !IsolatedProbe
            && e.CloseReason == WindowCloseReason.WindowClosing
            && !_allowApplicationExit
            && DataContext is MainViewModel closeViewModel
            && closeViewModel.CloseToSystemTray)
        {
            e.Cancel = true;
            CaptureWindowPosition();
            ShowInTaskbar = false;
            Hide();
            return;
        }

        if (!IsolatedProbe && _hasOpened && GetKnownWindowPosition() is PixelPoint last)
            SaveWindowPosition(last);

        if (e.CloseReason == WindowCloseReason.OSShutdown)
        {
            try
            {
                ShutdownStarting?.Invoke();
            }
            catch (Exception exception)
            {
                Trace.TraceError($"Unable to stop application hosts during OS shutdown: {exception}");
            }

            try
            {
                if (DataContext is MainViewModel viewModel)
                    viewModel.Dispose();
            }
            catch (Exception exception)
            {
                Trace.TraceError($"Unable to shut down application services for OS shutdown: {exception}");
            }

            _shutdownCompleted = true;
            return;
        }

        e.Cancel = true;
        if (_shutdownStarted)
            return;

        _shutdownStarted = true;
        try
        {
            try
            {
                ShutdownStarting?.Invoke();
            }
            catch (Exception exception)
            {
                Trace.TraceError($"Unable to stop the OmniRig host: {exception}");
                if (DataContext is MainViewModel failedViewModel)
                    failedViewModel.ReportOmniRigHostError(exception.Message);
            }

            if (DataContext is MainViewModel viewModel)
            {
                try
                {
                    await viewModel.DisposeAsync();
                }
                catch (Exception exception)
                {
                    Trace.TraceError($"Unable to shut down the application services cleanly: {exception}");
                }
            }

            _shutdownCompleted = true;
            Close();
        }
        finally
        {
            if (!_shutdownCompleted)
                _shutdownStarted = false;
        }
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != WindowStateProperty
            || change.GetNewValue<WindowState>() != WindowState.Minimized
            || !IsVisible || !OperatingSystem.IsWindows()
            || DataContext is not MainViewModel viewModel
            || !viewModel.MinimizeToSystemTray)
            return;

        CaptureWindowPosition();
        ShowInTaskbar = false;
        Hide();
    }

    private void UpdateClock() => ClockText.Text = DateTime.Now.ToString("HH:mm", CultureInfo.InvariantCulture);

    private void OnSettingsButtonClick(object? sender, RoutedEventArgs e)
    {
        ShowSettingsFromSystemTray();
    }

    internal void ShowSettingsFromSystemTray()
    {
        RestoreFromSystemTray();
        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }

        if (DataContext is not MainViewModel mainViewModel)
            return;
        _settingsWindow = new SettingsWindow(mainViewModel);
        _settingsWindow.AttachOwner(this);
        _settingsWindow.Closed += (_, _) => _settingsWindow = null;
        _settingsWindow.Show();
    }

    private void OnEncoderModifierGotFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { DataContext: EncoderModifierAssignmentViewModel assignment }) return;
        _encoderModifierCapture = assignment;
        assignment.SetCapturing(true);
        UpdateEncoderModifierCapture();
        _encoderModifierTimer.Start();
    }

    private void OnEncoderModifierLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is not TextBox { DataContext: EncoderModifierAssignmentViewModel assignment }
            || !ReferenceEquals(_encoderModifierCapture, assignment)) return;
        UpdateEncoderModifierCapture();
        _encoderModifierTimer.Stop();
        assignment.SetCapturing(false);
        _encoderModifierCapture = null;
    }

    private void UpdateEncoderModifierCapture() =>
        _encoderModifierCapture?.UpdateCandidate(MainViewModel.ReadEncoderModifiers(_encoderModifierKeyState));

    private void OnAssignEncoderModifier(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: EncoderModifierAssignmentViewModel assignment }) return;
        assignment.UpdateCandidate(MainViewModel.ReadEncoderModifiers(_encoderModifierKeyState));
        assignment.Assign();
    }

    private void OnClearEncoderModifier(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: EncoderModifierAssignmentViewModel assignment })
            assignment.Clear();
    }

    private void OnResetEncoderModifier(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: EncoderModifierAssignmentViewModel assignment })
            assignment.ResetDefault();
    }

    private void UpdateFrequencyCursors(MainViewModel viewModel)
    {
        MainFrequencyText.Cursor = viewModel.IsMainFrequencyEditable ? _frequencyEditCursor : _frequencyReadOnlyCursor;
        SubFrequencyText.Cursor = viewModel.IsSubFrequencyEditable ? _frequencyEditCursor : _frequencyReadOnlyCursor;
        if (viewModel.IsConnected && viewModel.IsMainFrequencyEditable
            && _mainFrequencyPointerPosition is Point mainPosition)
        {
            UpdateFrequencyDigitUnderline(mainPosition, MainFrequencyText, MainFrequencyUnderlineCanvas, MainFrequencyUpperCaret, MainFrequencyLowerCaret, 0);
        }
        else
        {
            MainFrequencyUpperCaret.IsVisible = false;
            MainFrequencyLowerCaret.IsVisible = false;
        }

        if (viewModel.IsConnected && viewModel.IsSubFrequencyEditable
            && _subFrequencyPointerPosition is Point subPosition)
        {
            UpdateFrequencyDigitUnderline(subPosition, SubFrequencyText, SubFrequencyUnderlineCanvas, SubFrequencyUpperCaret, SubFrequencyLowerCaret, 1);
        }
        else
        {
            SubFrequencyUpperCaret.IsVisible = false;
            SubFrequencyLowerCaret.IsVisible = false;
        }
    }

    private void OnCloseRequested() => RequestExitFromSystemTray();

    private void OnCatStatusPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainViewModel { CanDismissStatusError: true } viewModel
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            viewModel.DismissStatusError();
            e.Handled = true;
        }
    }

    private void OnCatLogFileErrorPressed(object? sender, PointerPressedEventArgs e)
    {
        if (DataContext is MainViewModel { HasCatLogFileError: true } viewModel
            && e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            viewModel.CatLogFileError = string.Empty;
            e.Handled = true;
        }
    }

    private void OnLog4OmMessageReceived(string callSign) => ShowCallSignToast(LanguageService.IsEnglish
        ? $"Received from Log4OM 2: {callSign}"
        : $"Odebrano z Log4OM 2: {callSign}");

    private void ShowCallSignToast(string message)
    {
        if (_isWindowClosed) return;
        CallSignToastText.Text = message;
        CallSignToast.IsVisible = true;
        _callSignToastTimer.Stop();
        _callSignToastTimer.Start();
    }

    private void OnMainViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.IsTransmitting)
            && sender is MainViewModel transmitViewModel)
        {
            if (transmitViewModel.IsTransmitting)
            {
                CloseFrequencyEditor(MainFrequencyEntry, MainVfoFrame, MainCallSignDisplays);
                CloseFrequencyEditor(SubFrequencyEntry, SubVfoFrame, SubCallSignDisplays);
            }

            UpdateFrequencyCursors(transmitViewModel);
        }
        else if (e.PropertyName == nameof(MainViewModel.IsConnected) && sender is MainViewModel connectionViewModel)
        {
            if (!connectionViewModel.IsConnected)
            {
                CloseFrequencyEditor(MainFrequencyEntry, MainVfoFrame, MainCallSignDisplays);
                CloseFrequencyEditor(SubFrequencyEntry, SubVfoFrame, SubCallSignDisplays);
            }

            UpdateFrequencyCursors(connectionViewModel);
        }
        else if (e.PropertyName is nameof(MainViewModel.IsMainVfoWarning) or nameof(MainViewModel.IsSubVfoWarning))
        {
            UpdateVfoBlur(MainFrequencyEntry, MainVfoFrame, MainCallSignDisplays);
            UpdateVfoBlur(SubFrequencyEntry, SubVfoFrame, SubCallSignDisplays);
        }
        else if (e.PropertyName == nameof(MainViewModel.CatLog))
        {
            if (DataContext is MainViewModel { IsCatLogAutoScroll: true })
            {
                Dispatcher.UIThread.Post(ScrollCatLogToBottom);
            }
            else
            {
                _catLogContentUpdatePending = true;
                Dispatcher.UIThread.Post(RestoreCatLogManualScrollPosition, DispatcherPriority.Render);
            }
        }
        else if (e.PropertyName == nameof(MainViewModel.IsCatLogAutoScroll))
        {
            if (DataContext is MainViewModel { IsCatLogAutoScroll: true })
            {
                Dispatcher.UIThread.Post(ScrollCatLogToBottom);
            }
            else
            {
                _catLogManualScrollOffset = CatLogScrollViewer.Offset.Y;
            }
        }
        else if (sender is MainViewModel frequencyViewModel
            && e.PropertyName is nameof(MainViewModel.IsMainFrequencyEditable) or nameof(MainViewModel.IsSubFrequencyEditable))
        {
            UpdateFrequencyCursors(frequencyViewModel);
        }
        else if (sender is MainViewModel
            && e.PropertyName == nameof(MainViewModel.MainFrequencyDisplay)
            && _mainFrequencyPointerPosition is Point mainPosition)
        {
            UpdateFrequencyDigitUnderline(mainPosition, MainFrequencyText, MainFrequencyUnderlineCanvas, MainFrequencyUpperCaret, MainFrequencyLowerCaret, 0);
        }
        else if (sender is MainViewModel
            && e.PropertyName == nameof(MainViewModel.SubFrequencyDisplay)
            && _subFrequencyPointerPosition is Point subPosition)
        {
            UpdateFrequencyDigitUnderline(subPosition, SubFrequencyText, SubFrequencyUnderlineCanvas, SubFrequencyUpperCaret, SubFrequencyLowerCaret, 1);
        }
        else if (sender is MainViewModel viewModel
            && e.PropertyName == nameof(MainViewModel.MainVolumeLevel))
        {
            UpdateVolumeFill(MainVolumeTrack, MainVolumeFill, viewModel.MainVolumeLevel);
        }
        else if (sender is MainViewModel subViewModel
            && e.PropertyName == nameof(MainViewModel.SubVolumeLevel))
        {
            UpdateVolumeFill(SubVolumeTrack, SubVolumeFill, subViewModel.SubVolumeLevel);
        }
    }

    private void OnMainFrequencyPressed(object? sender, PointerPressedEventArgs e) =>
        OpenFrequencyEditor(e, MainFrequencyEntry, MainVfoFrame, MainCallSignDisplays, isMainVfo: true);

    private void OnSubFrequencyPressed(object? sender, PointerPressedEventArgs e) =>
        OpenFrequencyEditor(e, SubFrequencyEntry, SubVfoFrame, SubCallSignDisplays, isMainVfo: false);

    private void OnMainFrequencyPointerMoved(object? sender, PointerEventArgs e)
    {
        _mainFrequencyPointerPosition = e.GetPosition(MainFrequencyText);
        UpdateFrequencyDigitUnderline(_mainFrequencyPointerPosition.Value, MainFrequencyText, MainFrequencyUnderlineCanvas, MainFrequencyUpperCaret, MainFrequencyLowerCaret, 0);
    }

    private void OnSubFrequencyPointerMoved(object? sender, PointerEventArgs e)
    {
        _subFrequencyPointerPosition = e.GetPosition(SubFrequencyText);
        UpdateFrequencyDigitUnderline(_subFrequencyPointerPosition.Value, SubFrequencyText, SubFrequencyUnderlineCanvas, SubFrequencyUpperCaret, SubFrequencyLowerCaret, 1);
    }

    private void OnMainFrequencyPointerExited(object? sender, PointerEventArgs e)
    {
        _mainFrequencyPointerPosition = null;
        MainFrequencyUpperCaret.IsVisible = false;
        MainFrequencyLowerCaret.IsVisible = false;
    }

    private void OnSubFrequencyPointerExited(object? sender, PointerEventArgs e)
    {
        _subFrequencyPointerPosition = null;
        SubFrequencyUpperCaret.IsVisible = false;
        SubFrequencyLowerCaret.IsVisible = false;
    }

    private void OnMainFrequencyWheelChanged(object? sender, PointerWheelEventArgs e) =>
        AdjustFrequencyDigitFromWheel(e, MainFrequencyText, MainFrequencyUnderlineCanvas, MainFrequencyUpperCaret, MainFrequencyLowerCaret, vfo: 0);

    private void OnSubFrequencyWheelChanged(object? sender, PointerWheelEventArgs e) =>
        AdjustFrequencyDigitFromWheel(e, SubFrequencyText, SubFrequencyUnderlineCanvas, SubFrequencyUpperCaret, SubFrequencyLowerCaret, vfo: 1);

    private async void AdjustFrequencyDigitFromWheel(
        PointerWheelEventArgs e,
        TextBlock frequencyText,
        Canvas underlineCanvas,
        AvaloniaPath upperCaret,
        AvaloniaPath lowerCaret,
        int vfo)
    {
        var position = e.GetPosition(frequencyText);
        if (e.Delta.Y == 0
            || DataContext is not MainViewModel viewModel
            || !viewModel.IsConnected
            || !(vfo == 0 ? viewModel.IsMainFrequencyEditable : viewModel.IsSubFrequencyEditable)
            || !TryGetFrequencyDigitOrdinal(frequencyText, position, out var digitOrdinal, out _))
        {
            upperCaret.IsVisible = false;
            lowerCaret.IsVisible = false;
            return;
        }

        if (vfo == 0)
        {
            _mainFrequencyPointerPosition = position;
        }
        else
        {
            _subFrequencyPointerPosition = position;
        }

        UpdateFrequencyDigitUnderline(position, frequencyText, underlineCanvas, upperCaret, lowerCaret, vfo);
        e.Handled = true;
        await viewModel.AdjustFrequencyDigitAsync(vfo, digitOrdinal, Math.Sign(e.Delta.Y));
    }

    private void UpdateFrequencyDigitUnderline(
        Point position,
        TextBlock frequencyText,
        Canvas underlineCanvas,
        AvaloniaPath upperCaret,
        AvaloniaPath lowerCaret,
        int vfo)
    {
        if (DataContext is not MainViewModel viewModel
            || !viewModel.IsConnected
            || !(vfo == 0 ? viewModel.IsMainFrequencyEditable : viewModel.IsSubFrequencyEditable)
            || !TryGetFrequencyDigitOrdinal(frequencyText, position, out _, out var characterIndex))
        {
            upperCaret.IsVisible = false;
            lowerCaret.IsVisible = false;
            return;
        }

        var text = frequencyText.Text!;
        var characterWidth = frequencyText.Bounds.Width / text.Length;
        const double caretHeight = 5;
        const double upperCaretGap = 3;
        const double lowerCaretGap = 0;
        var textTop = (frequencyText.Bounds.Height - frequencyText.FontSize) / 2;
        var underlinePosition = frequencyText.TranslatePoint(
            new Point(characterIndex * characterWidth, textTop),
            underlineCanvas);
        if (underlinePosition is not Point point)
        {
            upperCaret.IsVisible = false;
            lowerCaret.IsVisible = false;
            return;
        }

        upperCaret.Width = characterWidth;
        upperCaret.Height = caretHeight;
        Canvas.SetLeft(upperCaret, point.X);
        Canvas.SetTop(upperCaret, point.Y - caretHeight - upperCaretGap);
        upperCaret.IsVisible = true;

        lowerCaret.Width = characterWidth;
        lowerCaret.Height = caretHeight;
        Canvas.SetLeft(lowerCaret, point.X);
        Canvas.SetTop(lowerCaret, point.Y + frequencyText.FontSize + lowerCaretGap);
        lowerCaret.IsVisible = true;
    }

    private static bool TryGetFrequencyDigitOrdinal(
        TextBlock frequencyText,
        Point position,
        out int digitOrdinal,
        out int characterIndex)
    {
        digitOrdinal = -1;
        characterIndex = -1;
        var text = frequencyText.Text;
        var width = frequencyText.Bounds.Width;
        if (string.IsNullOrEmpty(text) || width <= 0 || position.X < 0 || position.X >= width)
        {
            return false;
        }

        characterIndex = (int)(position.X * text.Length / width);
        if (characterIndex >= text.Length || text[characterIndex] is < '0' or > '9')
        {
            characterIndex = -1;
            return false;
        }

        digitOrdinal = 0;
        for (var index = 0; index < characterIndex; index++)
        {
            if (text[index] is >= '0' and <= '9')
            {
                digitOrdinal++;
            }
        }

        return true;
    }

    private void OpenFrequencyEditor(
        PointerPressedEventArgs e,
        FrequencyEntry editor,
        Border frame,
        Control callSigns,
        bool isMainVfo)
    {
        if (DataContext is not MainViewModel viewModel
            || !viewModel.IsConnected
            || !(isMainVfo ? viewModel.IsMainFrequencyEditable : viewModel.IsSubFrequencyEditable)
            || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;
        }

        editor.Open();
        UpdateVfoBlur(editor, frame, callSigns);
        e.Handled = true;
    }

    private void CloseFrequencyEditor(FrequencyEntry editor, Border frame, Control callSigns)
    {
        editor.IsVisible = false;
        UpdateVfoBlur(editor, frame, callSigns);
    }

    private void UpdateVfoBlur(FrequencyEntry editor, Border frame, Control callSigns)
    {
        var warning = DataContext is MainViewModel viewModel
            && (frame == MainVfoFrame ? viewModel.IsMainVfoWarning : viewModel.IsSubVfoWarning);
        var isBlocked = editor.IsVisible || warning;
        var effect = isBlocked ? new BlurEffect { Radius = 5 } : null;
        frame.Effect = effect;
        callSigns.Effect = effect;
        frame.IsEnabled = !isBlocked;
        callSigns.IsEnabled = !isBlocked;
        frame.IsHitTestVisible = !isBlocked;
        callSigns.IsHitTestVisible = !isBlocked;
    }

    private async void SubmitFrequency(FrequencyEntry editor, Border frame, Control callSigns, int vfo, int frequency)
    {
        CloseFrequencyEditor(editor, frame, callSigns);
        if (DataContext is MainViewModel viewModel)
        {
            await viewModel.SetFrequencyFromUserAsync(vfo, frequency);
        }
    }

    private void OnCatLogScrollChanged(object? sender, ScrollChangedEventArgs e)
    {
        var currentOffset = CatLogScrollViewer.Offset.Y;
        var extent = CatLogScrollViewer.Extent;
        var viewport = CatLogScrollViewer.Viewport;
        var layoutChanged = extent != _lastCatLogExtent || viewport != _lastCatLogViewport;

        if (!layoutChanged
            && currentOffset < _lastCatLogVerticalOffset - 0.5
            && DataContext is MainViewModel viewModel
            && viewModel.IsCatLogAutoScroll)
        {
            viewModel.IsCatLogAutoScroll = false;
        }
        else if (!layoutChanged
            && !_catLogContentUpdatePending
            && DataContext is MainViewModel { IsCatLogAutoScroll: false })
        {
            _catLogManualScrollOffset = currentOffset;
        }

        _lastCatLogVerticalOffset = currentOffset;
        _lastCatLogExtent = extent;
        _lastCatLogViewport = viewport;
    }

    private void OnCatLogOldestLineRemoved()
    {
        if (DataContext is MainViewModel { IsCatLogAutoScroll: false }
            && CatLogText.TextLayout.TextLines.Count > 0)
        {
            _catLogManualScrollOffset = Math.Max(0, _catLogManualScrollOffset - CatLogText.TextLayout.TextLines[0].Height);
        }

        var inlines = CatLogText.Inlines!;
        if (inlines.Count == 0 || inlines[0] is not Run first)
        {
            return;
        }

        var removedCharacters = first.Text?.Length ?? 0;
        var selectionStart = CatLogText.SelectionStart;
        var selectionEnd = CatLogText.SelectionEnd;
        inlines.RemoveAt(0);
        if (inlines.Count > 0 && inlines[0] is Run next
            && next.Text is string text && text.StartsWith(Environment.NewLine, StringComparison.Ordinal))
        {
            removedCharacters += Environment.NewLine.Length;
            next.Text = text.Substring(Environment.NewLine.Length);
        }

        CatLogText.SelectionStart = Math.Max(0, selectionStart - removedCharacters);
        CatLogText.SelectionEnd = Math.Max(0, selectionEnd - removedCharacters);
    }

    private void OnCatLogLineAdded(string line)
    {
        var inlines = CatLogText.Inlines!;
        var separator = line.IndexOf(' ');
        var isTransmit = separator >= 0
            && line.AsSpan(separator + 1).StartsWith("[TX] ", StringComparison.Ordinal);
        inlines.Add(new Run
        {
            Text = (inlines.Count == 0 ? string.Empty : Environment.NewLine) + line,
            Foreground = isTransmit ? CatLogTransmitBrush : Brushes.White
        });
    }

    private void RestoreCatLogManualScrollPosition()
    {
        _catLogContentUpdatePending = false;
        if (DataContext is not MainViewModel { IsCatLogAutoScroll: false })
        {
            return;
        }

        var maximumOffset = Math.Max(0, CatLogScrollViewer.Extent.Height - CatLogScrollViewer.Viewport.Height);
        var manualOffset = Math.Clamp(_catLogManualScrollOffset, 0, maximumOffset);
        CatLogScrollViewer.Offset = new Vector(CatLogScrollViewer.Offset.X, manualOffset);
        _catLogManualScrollOffset = CatLogScrollViewer.Offset.Y;
        _lastCatLogVerticalOffset = CatLogScrollViewer.Offset.Y;
    }

    private void ScrollCatLogToBottom()
    {
        if (DataContext is not MainViewModel { IsCatLogAutoScroll: true })
        {
            return;
        }

        var bottomOffset = Math.Max(0, CatLogScrollViewer.Extent.Height - CatLogScrollViewer.Viewport.Height);
        CatLogScrollViewer.Offset = new Vector(CatLogScrollViewer.Offset.X, bottomOffset);
        _lastCatLogVerticalOffset = CatLogScrollViewer.Offset.Y;
    }

    private void OnComPortDropDownOpened(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.RefreshComPorts();
        }
    }

    private void OnPinnedFrequencyPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: PinnedFrequencyViewModel frequency } tile
            && !(e.Source is Control source
                && (source is TextBox || source.FindAncestorOfType<TextBox>() is not null))
            && e.GetCurrentPoint(tile).Properties.PointerUpdateKind == PointerUpdateKind.RightButtonPressed)
        {
            e.Handled = true;
            frequency.RemoveCommand.Execute(null);
        }
    }

    private async void OnPinnedCallSignDisplayClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var frequency = button == MainCallSignDisplays
            ? viewModel.MainSelectedPinnedFrequency
            : button == SubCallSignDisplays
                ? viewModel.SubSelectedPinnedFrequency
                : null;
        if (frequency is null || string.IsNullOrWhiteSpace(frequency.CallSign) || _isSendingCallSign)
        {
            return;
        }

        e.Handled = true;

        var callSign = frequency.CallSign;
        _isSendingCallSign = true;
        string message;
        try
        {
            await viewModel.SendCallsignToLog4OmAsync(callSign);
            message = LanguageService.IsEnglish
                ? $"Sent to Log4OM 2: {callSign}"
                : $"Wysłano do Log4OM 2: {callSign}";
        }
        catch (Exception exception) when (
            exception is SocketException or IOException or InvalidDataException
                or InvalidOperationException or OperationCanceledException or ArgumentException)
        {
            Trace.TraceError($"Unable to confirm callsign delivery to Log4OM 2: {exception}");
            message = LanguageService.IsEnglish
                ? "Could not confirm sending to Log4OM 2. Check its settings."
                : "Nie potwierdzono wysłania do Log4OM 2. Sprawdź ustawienia.";
        }
        finally
        {
            _isSendingCallSign = false;
        }

        ShowCallSignToast(message);
    }

    private void OnPinMainFrequencyClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel || !viewModel.PinMainFrequencyCommand.CanExecute(null))
        {
            return;
        }

        var previous = viewModel.MainPinnedFrequencies.FirstOrDefault();
        viewModel.PinMainFrequencyCommand.Execute(null);
        FocusNewPinnedCallSign(previous, viewModel.MainPinnedFrequencies.FirstOrDefault());
    }

    private void OnPinSubFrequencyClicked(object? sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel || !viewModel.PinSubFrequencyCommand.CanExecute(null))
        {
            return;
        }

        var previous = viewModel.SubPinnedFrequencies.FirstOrDefault();
        viewModel.PinSubFrequencyCommand.Execute(null);
        FocusNewPinnedCallSign(previous, viewModel.SubPinnedFrequencies.FirstOrDefault());
    }

    private void FocusNewPinnedCallSign(PinnedFrequencyViewModel? previous, PinnedFrequencyViewModel? current)
    {
        if (current is null || ReferenceEquals(previous, current))
        {
            return;
        }

        _pendingPinnedCallSignFocus = current;
        LayoutUpdated -= OnPinnedCallSignFocusLayoutUpdated;
        LayoutUpdated += OnPinnedCallSignFocusLayoutUpdated;
        Dispatcher.UIThread.Post(TryFocusPinnedCallSign, DispatcherPriority.Render);
    }

    private void OnPinnedCallSignFocusLayoutUpdated(object? sender, EventArgs e) => TryFocusPinnedCallSign();

    private void TryFocusPinnedCallSign()
    {
        if (_pendingPinnedCallSignFocus is not { } frequency)
        {
            return;
        }

        var textBox = this.GetVisualDescendants()
            .OfType<TextBox>()
            .FirstOrDefault(control => ReferenceEquals(control.DataContext, frequency));
        if (textBox is null)
        {
            return;
        }

        LayoutUpdated -= OnPinnedCallSignFocusLayoutUpdated;
        _pendingPinnedCallSignFocus = null;
        BeginPinnedCallSignEdit(textBox);
    }

    private void OnPinnedCallSignEditClicked(object? sender, RoutedEventArgs e)
    {
        if (sender is Button button
            && button.FindAncestorOfType<Grid>() is { } container
            && container.Children.OfType<TextBox>().FirstOrDefault() is { } textBox)
        {
            e.Handled = true;
            BeginPinnedCallSignEdit(textBox);
        }
    }

    private void BeginPinnedCallSignEdit(TextBox textBox)
    {
        if (textBox.DataContext is not PinnedFrequencyViewModel frequency
            || textBox.Parent is not Grid container)
        {
            return;
        }

        if (_editingPinnedCallSign is { } previous && !ReferenceEquals(previous, textBox))
        {
            FinishPinnedCallSignEdit(previous, commit: true);
        }

        textBox.Text = frequency.CallSign;
        _editingPinnedCallSign = textBox;
        container.Children.OfType<Button>().First().IsVisible = false;
        textBox.IsVisible = true;
        textBox.Focus();
        textBox.SelectAll();
    }

    private void FinishPinnedCallSignEdit(TextBox textBox, bool commit)
    {
        if (!ReferenceEquals(_editingPinnedCallSign, textBox))
        {
            return;
        }

        _editingPinnedCallSign = null;
        if (commit && textBox.DataContext is PinnedFrequencyViewModel frequency)
        {
            var callSign = NormalizePinnedCallSign(textBox.Text ?? string.Empty, out var rejected);
            if (rejected) ShowPinnedCallSignRules();
            frequency.CallSign = callSign;
        }

        textBox.IsVisible = false;
        if (textBox.Parent is Grid container)
        {
            container.Children.OfType<Button>().First().IsVisible = true;
        }
    }

    private void OnPinnedCallSignKeyDown(object? sender, KeyEventArgs e)
    {
        if (sender is TextBox textBox && e.Key is Key.Enter or Key.Escape)
        {
            e.Handled = true;
            FinishPinnedCallSignEdit(textBox, commit: e.Key == Key.Enter);
        }
    }

    private void OnPinnedCallSignLostFocus(object? sender, RoutedEventArgs e)
    {
        if (sender is TextBox textBox)
        {
            FinishPinnedCallSignEdit(textBox, commit: true);
        }
    }

    private void OnPinnedCallSignTextChanged(object? sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox textBox || !ReferenceEquals(_editingPinnedCallSign, textBox))
        {
            return;
        }

        var text = textBox.Text ?? string.Empty;
        var normalized = NormalizePinnedCallSign(text, out var rejected);
        if (rejected) ShowPinnedCallSignRules();
        if (text == normalized)
        {
            return;
        }

        var caretIndex = Math.Clamp(textBox.CaretIndex, 0, text.Length);
        var normalizedPrefix = NormalizePinnedCallSign(text.Substring(0, caretIndex), out _);
        textBox.Text = normalized;
        textBox.CaretIndex = normalizedPrefix.Length;
    }

    internal static string NormalizePinnedCallSign(string text, out bool rejected)
    {
        var result = new StringBuilder(16);
        rejected = false;
        foreach (var character in text)
        {
            if (character is >= 'a' and <= 'z' or >= 'A' and <= 'Z' or >= '0' and <= '9' or '/')
            {
                if (result.Length < 16)
                {
                    result.Append(char.ToUpperInvariant(character));
                    continue;
                }
            }

            rejected = true;
        }

        return result.ToString();
    }

    private void ShowPinnedCallSignRules() => ShowCallSignToast(LanguageService.IsEnglish
        ? "Callsign: up to 16 characters, A–Z, 0–9 or /."
        : "Znak: maksymalnie 16 znaków A–Z, 0–9 lub /.");

    private void OnMainVolumeWheelChanged(object? sender, PointerWheelEventArgs e) =>
        AdjustVolumeWithWheel(e, isMainVfo: true);

    private void OnSubVolumeWheelChanged(object? sender, PointerWheelEventArgs e) =>
        AdjustVolumeWithWheel(e, isMainVfo: false);

    private void OnMainVolumePointerPressed(object? sender, PointerPressedEventArgs e) =>
        SetVolumeFromPointer(MainVolumeTrack, e, isMainVfo: true);

    private void OnSubVolumePointerPressed(object? sender, PointerPressedEventArgs e) =>
        SetVolumeFromPointer(SubVolumeTrack, e, isMainVfo: false);

    private void OnVolumeTrackSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            if (ReferenceEquals(sender, MainVolumeTrack))
            {
                UpdateVolumeFill(MainVolumeTrack, MainVolumeFill, viewModel.MainVolumeLevel);
            }
            else if (ReferenceEquals(sender, SubVolumeTrack))
            {
                UpdateVolumeFill(SubVolumeTrack, SubVolumeFill, viewModel.SubVolumeLevel);
            }
        }
    }

    private static void UpdateVolumeFill(Border track, Border fill, double level) =>
        fill.Height = track.Bounds.Height * Math.Clamp(level, 0, 255) / 255;

    private void SetVolumeFromPointer(Border volumeTrack, PointerPressedEventArgs e, bool isMainVfo)
    {
        e.Handled = true;
        if (volumeTrack.Bounds.Height <= 0
            || DataContext is not MainViewModel viewModel
            || !viewModel.IsConnected)
        {
            return;
        }

        var position = e.GetPosition(volumeTrack);
        var levelRatio = Math.Clamp(1 - position.Y / volumeTrack.Bounds.Height, 0, 1);
        var level = Math.Round(levelRatio * 255, MidpointRounding.AwayFromZero);
        if (isMainVfo)
        {
            viewModel.SetVolumeLevelFromUser(0, level);
        }
        else
        {
            viewModel.SetVolumeLevelFromUser(1, level);
        }
    }

    private void AdjustVolumeWithWheel(PointerWheelEventArgs e, bool isMainVfo)
    {
        if (e.Delta.Y == 0)
        {
            return;
        }

        e.Handled = true;
        if (DataContext is not MainViewModel viewModel || !viewModel.IsConnected)
        {
            return;
        }

        var currentLevel = isMainVfo ? viewModel.MainVolumeLevel : viewModel.SubVolumeLevel;
        var step = Math.Sign(e.Delta.Y) * MainViewModel.VolumeStep;
        var newLevel = Math.Clamp(currentLevel + step, 0, 255);
        viewModel.SetVolumeLevelFromUser(isMainVfo ? 0 : 1, newLevel);
    }

    private PixelPoint? GetKnownWindowPosition()
    {
        if (!_hasOpened)
            return _savedWindowPosition;
        CaptureWindowPosition();
        return _lastKnownWindowPosition;
    }

    private bool IsReachable(PixelPoint point)
    {
        if (point == new PixelPoint(-32000, -32000))
            return false;
        foreach (var screen in Screens.All)
        {
            var area = screen.WorkingArea;
            var width = (Bounds.Width > 0 ? Bounds.Width : Width) * screen.Scaling;
            if (point.X < area.Right && point.X + width > area.X &&
                point.Y < area.Bottom && point.Y + (WindowDecorationMargin.Top > 0 ? WindowDecorationMargin.Top : 24) * screen.Scaling > area.Y)
                return true;
        }
        return false;
    }

    private void ApplyStoredPosition(PixelPoint point)
    {
        if (IsReachable(point))
            Position = point;
        else
            MoveToPrimary();
    }

    internal void ResetWindowPosition()
    {
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        WindowState = WindowState.Normal;
        MoveToPrimary();
        Activate();
    }

    private void MoveToPrimary()
    {
        if (Screens.Primary is not { } screen) return;
        Position = screen.WorkingArea.Position;
        _savedWindowPosition = _lastKnownWindowPosition = Position;
        SaveWindowPosition(Position);
    }

    private void CaptureWindowPosition()
    {
        if (_hasOpened && IsVisible && WindowState == WindowState.Normal && IsReachable(Position))
            _lastKnownWindowPosition = Position;
    }

    private static PixelPoint? LoadWindowPosition(string path, out bool malformed)
    {
        malformed = false;
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var coordinates = File.ReadAllText(path).Split(',');
            if (coordinates.Length != 2
                || !int.TryParse(coordinates[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var x)
                || !int.TryParse(coordinates[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var y))
            {
                malformed = true;
                Trace.TraceError("The saved window position is invalid.");
                return null;
            }

            return new PixelPoint(x, y);
        }
        catch (IOException exception)
        {
            Trace.TraceError($"Unable to read the saved window position: {exception}");
        }
        catch (UnauthorizedAccessException exception)
        {
            Trace.TraceError($"Unable to read the saved window position: {exception}");
        }

        return null;
    }

    private void SaveWindowPosition(PixelPoint position)
    {
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_windowPositionPath)!);

            File.WriteAllText(
                _windowPositionPath,
                $"{position.X.ToString(CultureInfo.InvariantCulture)},{position.Y.ToString(CultureInfo.InvariantCulture)}");
        }
        catch (IOException exception)
        {
            Trace.TraceError($"Unable to save the window position: {exception}");
        }
        catch (UnauthorizedAccessException exception)
        {
            Trace.TraceError($"Unable to save the window position: {exception}");
        }
    }
}