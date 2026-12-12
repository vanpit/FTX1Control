using System;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using FTX1Control.Services;

namespace FTX1Control.Views;

internal sealed partial class SsbAcquisitionOsdWindow : Window
{
    private const long WsExToolWindow = 0x80;
    private const long WsExAppWindow = 0x40000;
    private const long WsExLayered = 0x80000;
    private const long WsExNoActivate = 0x08000000;
    private const uint WmMouseActivate = 0x0021;
    private const int MaNoActivate = 3;
    private readonly DispatcherTimer _feedbackTimer = new() { Interval = TimeSpan.FromMilliseconds(1300) };
    private Button? _feedbackButton;

    internal event Func<string, bool>? AnnotationRequested;
    internal event Action? RecStopRequested;

    internal SsbAcquisitionOsdWindow()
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
        _feedbackTimer.Tick += (_, _) => ClearFeedback();
        ToolTip.SetTip(OkButton, LanguageService.IsEnglish ? "Confirm correct detection" : "Potwierdź prawidłową detekcję");
        ToolTip.SetTip(FalseButton, LanguageService.IsEnglish ? "Mark false detection" : "Oznacz fałszywą detekcję");
        ToolTip.SetTip(MissedButton, LanguageService.IsEnglish ? "Mark missed emission" : "Oznacz pominiętą emisję");
        ToolTip.SetTip(MarkButton, LanguageService.IsEnglish ? "Save an interesting case" : "Zapisz interesujący przypadek");
        ToolTip.SetTip(RecButton, LanguageService.IsEnglish ? "Start or stop acquisition" : "Rozpocznij lub zakończ akwizycję");
    }

    internal static long GetInteractiveExtendedStyle(long style) =>
        (style | WsExToolWindow | WsExLayered | WsExNoActivate)
        & ~WsExAppWindow & ~EncoderOsdWindow.WsExTransparentStyle;

    internal void UpdateState(string status, string duration, string size, bool active,
        bool annotationsAvailable, bool canStart, string statusDetail)
    {
        StatusText.Text = status;
        DurationText.Text = duration;
        SizeText.Text = size;
        ToolTip.SetTip(StatusText, statusDetail);
        var saving = status == "SAVING";
        var starting = status == "STARTING";
        var error = status == "ERROR";
        StatusIndicator.Fill = active || error ? new SolidColorBrush(Color.Parse("#F87171"))
            : saving ? new SolidColorBrush(Color.Parse("#FBBF24"))
            : new SolidColorBrush(Color.Parse("#A1B2C5"));
        SavingIndicator.IsVisible = saving || starting;
        var stopping = active || saving;
        RecLabel.Text = stopping ? "STOP" : "REC";
        RecLabel.Foreground = new SolidColorBrush(Color.Parse("#F87171"));
        RecIcon.IsVisible = !stopping;
        StopIcon.IsVisible = stopping;
        RecIcon.Fill = new SolidColorBrush(Color.Parse("#F87171"));
        RecButton.Classes.Remove("acq-rec");
        RecButton.Classes.Remove("acq-stop");
        RecButton.Classes.Add(stopping ? "acq-stop" : "acq-rec");
        RecButton.IsEnabled = active || (!saving && !starting && canStart);
        OkButton.IsEnabled = active && annotationsAvailable;
        FalseButton.IsEnabled = active && annotationsAvailable;
        MissedButton.IsEnabled = active && annotationsAvailable;
        MarkButton.IsEnabled = active && annotationsAvailable;
    }

    internal void ShowAnnotationFeedback(string kind, bool saved)
    {
        var button = kind switch
        {
            "OK" => OkButton,
            "FALSE" => FalseButton,
            "MISSED" => MissedButton,
            "MARK" => MarkButton,
            _ => null
        };
        if (!IsVisible || button is null)
            return;
        ClearFeedback();
        _feedbackButton = button;
        button.Classes.Add("acq-feedback");
        if (saved)
            button.Classes.Add("acq-saved");
        _feedbackTimer.Start();
    }

    private void ClearFeedback()
    {
        _feedbackTimer.Stop();
        if (_feedbackButton is null)
            return;
        _feedbackButton.Classes.Remove("acq-feedback");
        _feedbackButton.Classes.Remove("acq-saved");
        _feedbackButton = null;
    }

    internal void SetWindowGeometry(PixelPoint position, double width, double height)
    {
        if (Width != width) Width = width;
        if (Height != height) Height = height;
        if (Position != position) Position = position;
    }

    internal void ShowPrepared()
    {
        if (!IsVisible)
            Show();
    }

    protected override void OnClosed(EventArgs e)
    {
        _feedbackTimer.Stop();
        base.OnClosed(e);
    }

    private void OnOk(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        SubmitAnnotation("OK");
    private void OnFalse(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        SubmitAnnotation("FALSE");
    private void OnMissed(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        SubmitAnnotation("MISSED");
    private void OnMark(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        SubmitAnnotation("MARK");
    private void OnRecStop(object? sender, Avalonia.Interactivity.RoutedEventArgs e) =>
        RecStopRequested?.Invoke();

    private void SubmitAnnotation(string kind)
    {
        if (AnnotationRequested?.Invoke(kind) == true)
            ShowAnnotationFeedback(kind, saved: false);
    }
}
