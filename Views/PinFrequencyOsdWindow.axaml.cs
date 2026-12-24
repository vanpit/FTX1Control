using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FTX1Control.Services;
using FTX1Control.ViewModels;

namespace FTX1Control.Views;

internal sealed partial class PinFrequencyOsdWindow : Window
{
    private readonly MainViewModel _model;
    private readonly MainViewModel.PinOsdSnapshot? _snapshot;
    private readonly CancellationTokenSource _activationCancellation = new();
    private static int _foregroundActivationPending;
    private IDisposable? _activationCheck;
    private int _activationRequest;
    private bool _activationError;

    internal string CallSignDraft
    {
        get => CallSignInput.Text ?? string.Empty;
        set => CallSignInput.Text = value;
    }

    internal PinFrequencyOsdWindow(MainViewModel model)
    {
        InitializeComponent();
        _model = model;
        _snapshot = model.CapturePinOsdSnapshot();
        var english = LanguageService.IsEnglish;
        TitleText.Text = english ? "Pin frequency" : "Przypnij częstotliwość";
        CallSignLabel.Text = english ? "CALLSIGN" : "ZNAK WYWOŁAWCZY";
        BandLabel.Text = english ? "BAND" : "PASMO";
        HintText.Text = english ? "Enter — save    Esc — cancel" : "Enter — zapisz    Esc — anuluj";
        FrequencyText.Text = _snapshot is null ? "—" :
            (_snapshot.FrequencyHz / 1_000_000d).ToString("0.000 000", CultureInfo.InvariantCulture);
        ModeText.Text = _snapshot?.Mode ?? "—";
        BandText.Text = _snapshot?.Band ?? "--";
        if (_snapshot is null)
            ErrorText.Text = english ? "Active frequency or mode is unavailable." : "Brak aktywnej częstotliwości lub emisji.";
        AddHandler(KeyDownEvent, OnKeyDown, RoutingStrategies.Tunnel);
        Closed += (_, _) =>
        {
            _activationCheck?.Dispose();
            _activationCancellation.Cancel();
            _activationCancellation.Dispose();
        };
        Opened += (_, _) => Dispatcher.UIThread.Post(() => CallSignInput.Focus(), DispatcherPriority.Input);
        Activated += (_, _) =>
        {
            ClearActivationError();
            CallSignInput.Focus();
        };
    }

    internal void ShowPrepared()
    {
        var screen = Screens.Primary ?? throw new InvalidOperationException("No primary screen is available for the pin OSD.");
        Position = EncoderOsdWindow.CalculatePosition(screen.WorkingArea, screen.Scaling, Width, Height);
        Show();
        ActivateForInput();
    }

    internal void ActivateForInput()
    {
        var request = ++_activationRequest;
        _activationCheck?.Dispose();
        _activationCheck = null;
        Activate();
        var handle = TryGetPlatformHandle();
        if (OperatingSystem.IsWindows() && handle?.HandleDescriptor == "HWND")
        {
            var window = handle.Handle;
            var foreground = GetForegroundWindow();
            if (foreground == window)
            {
                ClearActivationError();
                CallSignInput.Focus();
                return;
            }
            var cancellation = _activationCancellation.Token;
            if (!SetForegroundWindow(window) && Interlocked.CompareExchange(ref _foregroundActivationPending, 1, 0) == 0)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    try { TryActivateForeground(window, foreground, cancellation); }
                    finally { Interlocked.Exchange(ref _foregroundActivationPending, 0); }
                });
            }
            _activationCheck = DispatcherTimer.RunOnce(() =>
            {
                if (!cancellation.IsCancellationRequested && IsVisible && request == _activationRequest)
                {
                    _activationCheck = null;
                    CompleteActivationCheck(window, foreground, GetForegroundWindow());
                }
            }, TimeSpan.FromMilliseconds(250));
        }
    }

    internal bool ShouldCloseForFrequencyChange(int vfo, int? frequencyHz) =>
        _snapshot is not { } snapshot
        || snapshot.Vfo == vfo && snapshot.FrequencyHz != frequencyHz;

    private void CompleteActivationCheck(IntPtr window, IntPtr previousForeground, IntPtr currentForeground)
    {
        if (currentForeground == window)
        {
            ClearActivationError();
            CallSignInput.Focus();
        }
        else if (currentForeground == previousForeground)
        {
            _activationError = true;
            ErrorText.Text = LanguageService.IsEnglish
                ? "Windows could not activate the frame. Click it to enter a callsign."
                : "Windows nie aktywował ramki. Kliknij ją, aby wpisać znak.";
        }
    }

    private void TryActivateForeground(IntPtr window, IntPtr foreground, CancellationToken cancellation)
    {
        if (cancellation.IsCancellationRequested || foreground != GetForegroundWindow() || !IsWindow(window))
            return;
        if (foreground == IntPtr.Zero || IsHungAppWindow(foreground))
        {
            Trace.TraceWarning("Unable to activate pin OSD: the foreground window is unavailable or unresponsive.");
            return;
        }
        var foregroundThread = GetWindowThreadProcessId(foreground, out _);
        var targetThread = GetWindowThreadProcessId(window, out _);
        if (foregroundThread == 0 || targetThread == 0 || foregroundThread == targetThread)
        {
            Trace.TraceWarning("Unable to activate pin OSD: foreground input thread is unavailable.");
            return;
        }
        if (!AttachThreadInput(targetThread, foregroundThread, true))
        {
            Trace.TraceWarning($"Unable to attach foreground input: {new Win32Exception(Marshal.GetLastPInvokeError())}");
            return;
        }
        var activated = false;
        try
        {
            if (!cancellation.IsCancellationRequested && GetForegroundWindow() == foreground && IsWindow(window))
            {
                activated = SetForegroundWindow(window);
                if (!activated) Trace.TraceWarning("Windows refused to activate the pin OSD.");
            }
        }
        finally
        {
            if (!AttachThreadInput(targetThread, foregroundThread, false))
                Trace.TraceError($"Unable to detach foreground input: {new Win32Exception(Marshal.GetLastPInvokeError())}");
        }
        if (activated)
        {
            Dispatcher.UIThread.Post(() =>
            {
                if (!cancellation.IsCancellationRequested && IsVisible && GetForegroundWindow() == window)
                {
                    ClearActivationError();
                    CallSignInput.Focus();
                }
            });
        }
    }

    private void ClearActivationError()
    {
        if (!_activationError) return;
        _activationError = false;
        ErrorText.Text = _snapshot is null
            ? LanguageService.IsEnglish ? "Active frequency or mode is unavailable." : "Brak aktywnej częstotliwości lub emisji."
            : string.Empty;
    }

    private void OnCallSignTextChanged(object? sender, TextChangedEventArgs e)
    {
        var text = CallSignInput.Text ?? string.Empty;
        var normalized = MainWindow.NormalizePinnedCallSign(text, out var rejected);
        if (rejected)
            ErrorText.Text = LanguageService.IsEnglish
                ? "Callsign: up to 16 characters, A–Z, 0–9 or /."
                : "Znak: maksymalnie 16 znaków A–Z, 0–9 lub /.";
        if (text == normalized) return;
        var caret = Math.Clamp(CallSignInput.CaretIndex, 0, text.Length);
        var normalizedPrefix = MainWindow.NormalizePinnedCallSign(text.Substring(0, caret), out _);
        CallSignInput.Text = normalized;
        CallSignInput.CaretIndex = normalizedPrefix.Length;
    }

    private void OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
        }
        else if (e.Key == Key.Enter)
        {
            e.Handled = true;
            var value = MainWindow.NormalizePinnedCallSign((CallSignInput.Text ?? string.Empty).Trim(), out var rejected);
            if (rejected || value.Length == 0)
            {
                ErrorText.Text = LanguageService.IsEnglish
                    ? "Enter a callsign: up to 16 characters, A–Z, 0–9 or /."
                    : "Podaj znak: maksymalnie 16 znaków A–Z, 0–9 lub /.";
                return;
            }
            if (_snapshot is null || !_model.TryPinOsdFrequency(_snapshot, value))
            {
                ErrorText.Text = LanguageService.IsEnglish
                    ? "Radio connection or active frequency is unavailable. Reopen the frame."
                    : "Połączenie lub aktywna częstotliwość jest niedostępna. Otwórz ramkę ponownie.";
                return;
            }
            Close();
        }
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsHungAppWindow(IntPtr window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint attach, uint attachTo, bool attachInput);
}
