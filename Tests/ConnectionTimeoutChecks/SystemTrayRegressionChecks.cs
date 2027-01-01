using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using FTX1Control.Views;
using FTX1Control.Services;
using FTX1Control.ViewModels;

internal static class SystemTrayRegressionChecks
{
    internal static void Run()
    {
        var wasEnglish = LanguageService.IsEnglish;
        try
        {
            LanguageService.SetLanguage(0, savePreference: false);
            Assert(LanguageService.TranslateStatus("Zamknij aplikację") == "Zamknij aplikację",
                "The Polish tray exit command was not localized.");
            LanguageService.SetLanguage(1, savePreference: false);
            Assert(LanguageService.TranslateStatus("Zamknij aplikację") == "Exit application",
                "The English tray exit command was not localized.");
            Assert(LanguageService.TranslateStatus("Wyłącz FTX-1") == "Power off FTX-1",
                "The English tray power-off command was not localized.");
        }
        finally
        {
            LanguageService.SetLanguage(wasEnglish ? 1 : 0, savePreference: false);
        }

        Assert(SystemTrayController.GetRadioState(true, false, false) == TrayRadioState.Receive,
            "A connected radio in RX was not shown as receiving.");
        Assert(SystemTrayController.GetRadioState(true, false, true) == TrayRadioState.Transmit,
            "A connected radio in TX was not shown as transmitting.");
        Assert(SystemTrayController.GetRadioState(false, true, false) == TrayRadioState.Connecting,
            "A pending radio connection was not shown as transitional.");
        Assert(SystemTrayController.GetRadioState(false, false, false) == TrayRadioState.Disconnected,
            "A disconnected radio was not shown as disconnected.");
        Assert(SystemTrayController.GetRadioState(true, true, false) == TrayRadioState.Receive,
            "The confirmed connection did not take precedence over a stale connecting state.");
        var main = SystemTrayController.GetRadioReadout(TrayRadioState.Receive, 0, 14_074_000, 432_125_151, '2', '4');
        var sub = SystemTrayController.GetRadioReadout(TrayRadioState.Transmit, 1, 14_074_000, 432_125_151, '2', '4');
        Assert(main == ("14.074000", "MAIN", "USB") && sub == ("432.125151", "SUB", "FM"),
            "The live readout did not use both the frequency and mode of the active receiver.");
        Assert(SystemTrayController.GetRadioReadout(TrayRadioState.Disconnected, 1, 14_074_000, 432_125_151, '2', '4')
            == ("—", string.Empty, string.Empty), "The disconnected card exposed cached radio data.");
        Assert(SystemTrayController.GetRadioStatus(TrayRadioState.Disconnected,
                LanguageService.TranslateStatus("OCZEKIWANIE NA RADIO")).Indicator == TrayIndicatorColor.Orange
            && SystemTrayController.GetRadioStatus(TrayRadioState.Disconnected,
                LanguageService.TranslateStatus("UTRACONO POŁĄCZENIE — OCZEKIWANIE")).Indicator == TrayIndicatorColor.Red,
            "The radio card did not distinguish waiting from a lost connection.");
        Assert(SystemTrayController.GetRadioIconIndicator(TrayRadioState.Disconnected) == TrayIndicatorColor.Gray,
            "The tray icon did not use gray for a disconnected radio.");
        var disconnectedIcon = SystemTrayController.CreateRadioIconBytes(TrayRadioState.Disconnected);
        var connectingIcon = SystemTrayController.CreateRadioIconBytes(TrayRadioState.Connecting);
        var receiveIcon = SystemTrayController.CreateRadioIconBytes(TrayRadioState.Receive);
        var transmitIcon = SystemTrayController.CreateRadioIconBytes(TrayRadioState.Transmit);
        Assert(!disconnectedIcon.SequenceEqual(connectingIcon)
            && !connectingIcon.SequenceEqual(receiveIcon) && !receiveIcon.SequenceEqual(transmitIcon),
            "The status badge was not rendered into distinct tray icon variants.");
        var iconCount = BinaryPrimitives.ReadUInt16LittleEndian(disconnectedIcon.AsSpan(4, 2));
        Assert(iconCount > 0 && disconnectedIcon.Length >= 6 + iconCount * 16,
            "The generated tray icon did not contain valid ICO image entries.");
        for (var index = 0; index < iconCount; index++)
        {
            var entryOffset = 6 + index * 16;
            var imageLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(disconnectedIcon.AsSpan(entryOffset + 8, 4));
            var imageOffset = (int)BinaryPrimitives.ReadUInt32LittleEndian(disconnectedIcon.AsSpan(entryOffset + 12, 4));
            Assert(imageLength >= 8 && imageOffset >= 6 + iconCount * 16
                && imageOffset <= disconnectedIcon.Length - imageLength
                && disconnectedIcon.AsSpan(imageOffset, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }),
                $"Generated tray icon frame {index} was invalid.");
        }

        Assert(SystemTrayController.GetEncoderPresentation(true, false, true).Indicator == TrayIndicatorColor.Green
            && SystemTrayController.GetEncoderPresentation(true, false, false).Indicator == TrayIndicatorColor.Gray
            && SystemTrayController.GetEncoderPresentation(false, true, false).Indicator == TrayIndicatorColor.Orange
            && SystemTrayController.GetEncoderPresentation(false, false, false).Indicator == TrayIndicatorColor.Red,
            "Encoder status did not distinguish connected, inactive, connecting and disconnected states.");
        Assert(SystemTrayController.GetTerminalPresentation(true, true, false).Indicator == TrayIndicatorColor.Green
            && SystemTrayController.GetTerminalPresentation(false, true, false).Indicator == TrayIndicatorColor.Orange
            && SystemTrayController.GetTerminalPresentation(false, true, true).Indicator == TrayIndicatorColor.Red
            && SystemTrayController.GetTerminalPresentation(false, false, false).Indicator == TrayIndicatorColor.Gray,
            "FPGA terminal status did not follow its confirmed connection state.");

        var localApiRunning = SystemTrayController.GetLocalApiPresentation(true,
            LanguageService.TranslateStatus("Serwer uruchomiony"), false);
        Assert(localApiRunning.Indicator == TrayIndicatorColor.Green
            && !localApiRunning.Text.Contains("2") && localApiRunning.Text == "Gotowe",
            "The Stream Deck/API entry did not report API readiness without an unrelated client count.");
        Assert(SystemTrayController.GetLocalApiPresentation(true,
                LanguageService.TranslateStatus("Serwer wyłączony"), false).Indicator == TrayIndicatorColor.Orange
            && SystemTrayController.GetLocalApiPresentation(true,
                LanguageService.TranslateStatus("Błąd serwera"), false).Indicator == TrayIndicatorColor.Red
            && SystemTrayController.GetLocalApiPresentation(false, string.Empty, false).Indicator == TrayIndicatorColor.Gray,
            "Local API startup, error and disabled states were not distinguished.");
        var omniRigRunning = SystemTrayController.GetOmniRigPresentation(true, false, 3);
        Assert(omniRigRunning.Indicator == TrayIndicatorColor.Green && omniRigRunning.Text.Contains("Klienci: 3"),
            "The OmniRig server or active client count was not presented.");
        Assert(SystemTrayController.GetOmniRigPresentation(true, false, 0).Text.Contains("Klienci: 0")
            && SystemTrayController.GetOmniRigPresentation(true, false, 1).Text.Contains("Klienci: 1"),
            "OmniRig client counts did not use a number-neutral label.");
        Assert(SystemTrayController.GetOmniRigPresentation(false, false, 0).Indicator == TrayIndicatorColor.Gray
            && SystemTrayController.GetOmniRigPresentation(false, true, 0).Indicator == TrayIndicatorColor.Red,
            "OmniRig server disabled and error states were not distinguished.");
        Assert(SystemTrayController.GetArbitrationPresentation(true, true).Indicator == TrayIndicatorColor.Green
            && SystemTrayController.GetArbitrationPresentation(true, false).Indicator == TrayIndicatorColor.Gray
            && SystemTrayController.GetArbitrationPresentation(false, true).Indicator == TrayIndicatorColor.Gray,
            "Client arbitration status did not reflect whether the server is active.");

        var current = new SdrDataStatus(true, true, true, true, 250, 250, string.Empty);
        Assert(SystemTrayController.GetSdrPresentation(true, current, 2000).Indicator == TrayIndicatorColor.Green,
            "Current SDR data was not shown as healthy.");
        Assert(SystemTrayController.GetSdrPresentation(false, current, 2000).Indicator == TrayIndicatorColor.Gray,
            "Disabled SDR integration was not shown as inactive.");
        Assert(SystemTrayController.GetSdrPresentation(true,
                new(true, false, false, false, long.MaxValue, 0, string.Empty), 2000).Indicator
            == TrayIndicatorColor.Orange,
            "An SDR receiver that has not started was not shown as transitional.");
        Assert(SystemTrayController.GetSdrPresentation(true,
                new(true, true, false, false, long.MaxValue, 1000, string.Empty), 2000).Indicator
            == TrayIndicatorColor.Orange,
            "An SDR receiver awaiting its first frame was not shown as transitional.");
        var initializingSdr = SystemTrayController.GetSdrPresentation(true,
            new(true, true, false, false, long.MaxValue, 2000, string.Empty, true), 2000);
        Assert(initializingSdr.Indicator == TrayIndicatorColor.Yellow
            && initializingSdr.Text == "Inicjalizacja",
            "SDRconnect initialization was shown as missing SDR data instead of a yellow initialization state.");
        Assert(SystemTrayController.GetSdrPresentation(true,
                new(true, true, false, true, 2100, 2100, string.Empty), 2000).Indicator
            == TrayIndicatorColor.Red,
            "Stale SDR data was not shown as lost.");
        Assert(SystemTrayController.GetSdrPresentation(true,
                new(true, true, false, false, long.MaxValue, 2000, string.Empty), 2000).Indicator
            == TrayIndicatorColor.Red,
            "An SDR receiver that timed out before its first frame was not shown as unavailable.");
        Assert(SystemTrayController.GetSdrPresentation(true,
                new(true, false, false, false, long.MaxValue, 0, "bind failed"), 2000).Indicator
            == TrayIndicatorColor.Red,
            "An SDR receiver error was not shown in red.");

        Assert(SystemTrayController.GetTerminalPresentation(true, true, false, suspended: true).Indicator
            == TrayIndicatorColor.Gray, "A paused terminal must not look operational or broken.");
        Assert(SystemTrayController.GetSdrPresentation(true,
                current with { Lifecycle = SdrLifecycleState.Suspended }, 2000).Indicator == TrayIndicatorColor.Gray
            && SystemTrayController.GetSdrPresentation(true,
                current with { Lifecycle = SdrLifecycleState.Faulted }, 2000).Indicator == TrayIndicatorColor.Red,
            "The panel must distinguish paused acquisition from a failure.");

        CheckPlacement();
        CheckPanel();
        Console.WriteLine("System tray status, placement and live panel checks passed.");
    }

    private static void CheckPlacement()
    {
        // Negative desktop coordinates and a 416 DIP panel on a 150% display.
        var size = new PixelSize(624, 900);
        var work = new PixelRect(-1920, -300, 1880, 1040);
        var anchors = new[]
        {
            new PixelRect(-90, 742, 24, 24),
            new PixelRect(-90, -328, 24, 24),
            new PixelRect(-1950, -50, 24, 24),
            new PixelRect(-37, -50, 24, 24)
        };
        var coordinates = anchors.Select(anchor => TrayControlPanel.GetPosition(anchor, work, size)).ToArray();
        Assert(coordinates.All(point => point.X >= work.X && point.Y >= work.Y
            && point.X + size.Width <= work.Right && point.Y + size.Height <= work.Bottom),
            "An edge placement clipped the panel outside a scaled secondary monitor.");
        Assert(coordinates[0].Y + size.Height == work.Bottom && coordinates[1].Y == work.Y
            && coordinates[2].X == work.X && coordinates[3].X + size.Width == work.Right,
            "A placement did not attach to its taskbar edge.");
    }

    private static void CheckPanel()
    {
        var directory = Directory.CreateTempSubdirectory("ftx-tray-presets-").FullName;
        var transport = new IsolatedCatTransport(true);
        var model = MainViewModel.CreateIsolatedComProbe(directory, transport);
        try
        {
            CheckPanelActions(model, transport);
        }
        finally
        {
            model.Dispose();
            Directory.Delete(directory, recursive: true);
        }
    }

    private static void CheckPanelActions(MainViewModel model, IsolatedCatTransport transport)
    {
        int invoked = -1;
        var power = new TestCommand(() => invoked = 4);
        for (var index = 0; index <= 6; index++)
        {
            var panel = new TrayControlPanel("avares://FTX1Control/Assets/ftx1-radio.ico", "test",
                () => invoked = 0, () => invoked = 1, () => invoked = 2, () => invoked = 3, power, () => invoked = 5, model);
            panel.UpdateLanguage();
            panel.SetRadio("—", string.Empty, string.Empty, "Oczekiwanie na radio", TrayIndicatorColor.Orange);
            panel.SetStatus(0, "Enkoder", "Rozłączono", TrayIndicatorColor.Red);
            panel.SetStatus(1, "FPGA LCD Terminal", "Wstrzymano", TrayIndicatorColor.Gray);
            panel.SetStatus(2, "Stream Deck / API", "Gotowe", TrayIndicatorColor.Green);
            panel.SetStatus(3, "SDRconnect", "Oczekiwanie", TrayIndicatorColor.Orange);
            panel.SetStatus(4, "Serwer OmniRig", "Klienci: 0", TrayIndicatorColor.Green);
            panel.SetStatus(5, "Arbitraż klientów", "Włączony", TrayIndicatorColor.Green);
            panel.ShowAt(new PixelRect(1100, 680, 24, 24));
            Dispatcher.UIThread.RunJobs();
            var actionPanel = panel.FindControl<StackPanel>("Actions")!;
            var actions = actionPanel.Children.OfType<Button>().ToArray();
            if (index == 0)
            {
                using var frame = panel.CaptureRenderedFrame();
                Assert(frame is not null && frame.PixelSize.Width > 0 && frame.PixelSize.Height > 0,
                    "The waiting panel did not render.");
                VerifyPresetDropdown(model, transport, actionPanel.Children.OfType<StackPanel>().Single());
            }
            panel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.End });
            Assert(actions[5].IsFocused, "End did not focus the last command.");
            panel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Up });
            Assert(actions[3].IsFocused, "Arrow navigation did not skip the disabled command.");
            Assert(!actions[4].IsEnabled, "An unavailable power-off action was not disabled.");
            power.SetEnabled(true);
            Assert(actions[4].IsEnabled, "The open panel did not update power-off availability.");
            var rows = panel.FindControl<StackPanel>("Statuses")!;
            var sdrRow = (Grid)rows.Children[3];
            var statusText = (TextBlock)sdrRow.Children[2];
            panel.SetStatus(3, "SDRconnect", "Odbieranie danych", TrayIndicatorColor.Green);
            panel.SetRadio("432.125151", "SUB", "FM", "RX · Połączono", TrayIndicatorColor.Green);
            if (index == 0)
            {
                Dispatcher.UIThread.RunJobs();
                using var frame = panel.CaptureRenderedFrame();
                Assert(frame is not null && frame.PixelSize.Width > 0 && frame.PixelSize.Height > 0,
                    "The connected panel did not render.");
            }
            Assert(ReferenceEquals(sdrRow, rows.Children[3]) && statusText.Text == "Odbieranie danych"
                && panel.FindControl<TextBlock>("Frequency")!.Text == "432.125151",
                "The visible panel did not update the existing readout and status controls in place.");

            invoked = -1;
            if (index < actions.Length)
                actions[index].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            else
                panel.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
            Assert(!panel.IsVisible && invoked == (index < actions.Length ? index : -1),
                "A command or Esc did not close the panel as expected.");
            Assert(power.SubscriptionCount == 0, "A closed panel retained a command subscription.");
            power.SetEnabled(false);
        }
    }

    private static void VerifyPresetDropdown(MainViewModel model, IsolatedCatTransport transport, StackPanel presetSection)
    {
        var toggle = presetSection.Children.OfType<Button>().Single();
        var reveal = presetSection.Children.OfType<Decorator>().Single();
        var frame = (Border)reveal.Child!;
        var id = Guid.NewGuid();
        var ssbId = Guid.NewGuid();
        var reads = 0;
        transport.ResponseOverride = frame => frame == "RL0;"
            ? Interlocked.Increment(ref reads) <= 2 ? "RL000;" : "RL003;"
            : null;
        model.Presets.Save(new(id, "DIGI", new() { ["dnr.level"] = 0 }));
        model.Presets.Save(new(ssbId, "SSB", new() { ["dnr.level"] = 3 }));
        model.ConnectIsolatedCatProbe();
        model.AttachIsolatedAutoInformationProbe();
        transport.Inject("RI00000000;FT0;ST0;MD02;");
        Dispatcher.UIThread.RunJobs();

        Assert(reveal.Bounds.Height == 0, "The collapsed preset list took up space.");
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(() => reveal.Bounds.Height > 0);
        var fullHeight = frame.DesiredSize.Height;
        Assert(reveal.Bounds.Height < fullHeight, "The preset list opened without animating.");
        WaitFor(() => reveal.Bounds.Height >= fullHeight);
        var items = ((StackPanel)frame.Child!).Children.OfType<Button>().ToArray();
        var item = items[0];
        Assert(item.IsEnabled && item.Content is TextBlock { Text: "DIGI" }, "The saved preset was not selectable.");
        item.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(model.IsPresetApplying && items.All(button => !button.IsEnabled)
            && !model.StartApplyPreset(ssbId).Accepted, "A second preset could start while DIGI was still applying.");
        WaitFor(() => item.IsEnabled && item.Classes.Contains("presetActive"));
        Assert(model.ActivePresetId == id, "The tray did not highlight the successfully applied preset.");

        var writes = DnrWrites();
        Assert(writes.Count(frame => frame == "RL000;") == 1 && writes.Count(frame => frame == "RL0;") == 1,
            "Initial preset apply did not write and confirm DNR.");
        var repeated = model.StartApplyPreset(id);
        Assert(repeated.Accepted && repeated.Completion is not null, "Reapplying the preset was not accepted.");
        WaitFor(() => repeated.Completion!.IsCompleted);
        Assert(repeated.Completion!.Result.Success && DnrWrites().SequenceEqual(writes),
            "Reapplying confirmed DNR sent a redundant CAT write or read.");
        var ssb = model.StartApplyPreset(ssbId);
        Assert(ssb.Accepted && items.All(button => !button.IsEnabled),
            "A preset started outside the tray did not lock the tray options.");
        WaitFor(() => ssb.Completion!.IsCompleted);
        Assert(ssb.Completion!.Result.Success && model.ActivePresetId == ssbId && items[1].Classes.Contains("presetActive")
            && DnrWrites().Skip(writes.Length).SequenceEqual(new[] { "RL003;", "RL0;", "RL003;", "RL0;" }),
            $"DNR retry failed: {ssb.Completion.Result}; active={model.ActivePresetId}; highlighted={items[1].Classes.Contains("presetActive")}; writes={string.Join(", ", DnrWrites().Skip(writes.Length))}");

        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(!reveal.IsHitTestVisible && items.All(button => !button.IsTabStop),
            "Preset options were still interactive during collapse.");
        WaitFor(() => reveal.Bounds.Height < fullHeight);
        Assert(reveal.Bounds.Height > 0, "The preset list closed without animating.");
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(() => reveal.Bounds.Height >= fullHeight);
        toggle.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        WaitFor(() => reveal.Bounds.Height == 0);
        model.DisconnectIsolatedCatProbe();
        Assert(model.ActivePresetId is null, "Disconnect left an active preset.");

        string[] DnrWrites() => transport.GetWrites().Where(frame => frame.StartsWith("RL", StringComparison.Ordinal)).ToArray();

        static void WaitFor(Func<bool> finished)
        {
            var watch = Stopwatch.StartNew();
            while (!finished())
            {
                AvaloniaHeadlessPlatform.ForceRenderTimerTick();
                Dispatcher.UIThread.RunJobs();
                if (watch.Elapsed > TimeSpan.FromSeconds(5))
                    throw new TimeoutException("The test preset did not complete.");
                Thread.Sleep(5);
            }
        }
    }

    private sealed class TestCommand(Action execute) : System.Windows.Input.ICommand
    {
        private EventHandler? _changed;
        private bool _enabled;
        public int SubscriptionCount => _changed?.GetInvocationList().Length ?? 0;
        public event EventHandler? CanExecuteChanged
        {
            add => _changed += value;
            remove => _changed -= value;
        }

        public bool CanExecute(object? parameter) => _enabled;
        public void Execute(object? parameter) => execute();

        public void SetEnabled(bool enabled)
        {
            _enabled = enabled;
            _changed?.Invoke(this, EventArgs.Empty);
        }
    }
    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
