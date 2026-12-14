using System;
using System.Buffers.Binary;
using System.Linq;
using Avalonia.Controls;
using FTX1Control.Services;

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
        Assert(SystemTrayController.GetDisconnectedRadioDetails(LanguageService.TranslateStatus("OCZEKIWANIE NA RADIO"))
                == LanguageService.TranslateStatus("OCZEKIWANIE NA RADIO")
            && SystemTrayController.GetDisconnectedRadioDetails(LanguageService.TranslateStatus("UTRACONO POŁĄCZENIE — OCZEKIWANIE"))
                == LanguageService.TranslateStatus("UTRACONO POŁĄCZENIE — OCZEKIWANIE")
            && SystemTrayController.GetDisconnectedRadioDetails(LanguageService.TranslateStatus("NIEPOŁĄCZONY"))
                == LanguageService.TranslateStatus("Rozłączono"),
            "The diagnostic menu did not distinguish waiting, loss and manual disconnection.");

        Assert(SystemTrayController.GetRadioIndicator(TrayRadioState.Receive) == TrayIndicatorColor.Green
            && SystemTrayController.GetRadioIndicator(TrayRadioState.Transmit) == TrayIndicatorColor.Red
            && SystemTrayController.GetRadioIndicator(TrayRadioState.Connecting) == TrayIndicatorColor.Orange
            && SystemTrayController.GetRadioIndicator(TrayRadioState.Disconnected) == TrayIndicatorColor.Red,
            "Radio diagnostic colors do not match the connection and TX states.");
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
            && !localApiRunning.Text.Contains("2") && localApiRunning.Text == "API gotowe",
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
            && initializingSdr.Text == "Trwa inicjalizacja SDR",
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

        var item = SystemTrayController.CreateStatusItem();
        Assert(item.IsEnabled && item.Command is null,
            "The informational menu item was not enabled with no command.");
        SystemTrayController.UpdateStatusItem(item, "Dane SDR", "Odbieranie danych", TrayIndicatorColor.Green);
        var initialIcon = item.Icon;
        SystemTrayController.UpdateStatusItem(item, "Dane SDR", "Utracono dane", TrayIndicatorColor.Red);
        Assert(item.IsEnabled && item.Command is null,
            "The diagnostic item was not both normally rendered and free of a command.");
        Assert(Equals(item.Header, $"{LanguageService.TranslateStatus("Dane SDR")}: {LanguageService.TranslateStatus("Utracono dane")}"),
            "An existing diagnostic menu item did not update its text in place.");
        Assert(!ReferenceEquals(initialIcon, item.Icon),
            "An existing diagnostic menu item did not update its status indicator in place.");

        Console.WriteLine("System tray status and live menu update checks passed.");
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}
