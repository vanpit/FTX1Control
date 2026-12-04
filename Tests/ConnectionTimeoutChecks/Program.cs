using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;
using FTX1Control.Models;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using FTX1Control.Views;

const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

if (args.Contains("--tune-format-only"))
{
    var stores = new[] { "CatLogSettingsStore", "HfPowerWarningSettingsStore", "Log4OmSettingsStore", "CloseAfterPowerOffSettingsStore" }
        .Select(name => Activator.CreateInstance(typeof(MainViewModel).Assembly.GetType("FTX1Control.Services." + name)!,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "settings"))!).ToArray();
    var model = CreateIsolatedModel(stores);
    try
    {
        var update = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
        var serial = typeof(MainViewModel).GetField("_callsignSerial", PrivateInstance)!.GetValue(model)!;
        var text = serial.GetType().GetField("_frequencyText", PrivateInstance)!;
        var label = serial.GetType().GetField("_callsign", PrivateInstance)!;
        update.Invoke(model, new object[] { 1, 145_500_000 });
        model.TransmitVfo = 0;
        model.IsConnected = true;
        foreach (var (frequency, expected) in new[]
        {
            (7_100_000, "7.100 000 MHz"),
            (7_101_500, "7.101 500 MHz"),
            (100_001, "0.100 001 MHz"),
            (0, "0.000 000 MHz"),
            (999_999_999, "999.999 999 MHz")
        })
        {
            update.Invoke(model, new object[] { 0, frequency });
            Assert((string?)text.GetValue(serial) == expected, $"Unexpected TUNE format for {frequency} Hz.");
        }

        foreach (var (frequency, expected) in new[]
        {
            (135_700, "2200M"), (137_800, "2200M"), (137_801, "--"),
            (7_000_000, "40M"), (7_200_000, "40M"), (7_200_001, "--"),
            (14_000_000, "20M"), (14_350_000, "20M"), (14_350_001, "--"),
            (430_000_000, "70CM"), (440_000_000, "70CM"), (440_000_001, "--")
        })
        {
            update.Invoke(model, new object[] { 0, frequency });
            Assert((string?)label.GetValue(serial) == expected, $"Unexpected band label for {frequency} Hz.");
        }
        model.TransmitVfo = 1;
        Assert((string?)label.GetValue(serial) == "2M", "The band did not follow the SUB TRX side.");
        Assert((string?)text.GetValue(serial) == "145.500 000 MHz", "TUNE did not format the current SUB frequency.");
        model.IsConnected = false;
        Assert((string?)label.GetValue(serial) == "--" && (string?)text.GetValue(serial) == "-- MHz",
            "The disconnected display retained a stale band or frequency.");
        model.IsConnected = true;
        Assert((string?)label.GetValue(serial) == "2M", "Reconnecting did not restore the band.");
        var pinned = new PinnedFrequencyViewModel(145_500_000, '2', "USB", () => { }, _ => { }, "K1ABC") { IsSelected = true };
        model.SubPinnedFrequencies.Add(pinned);
        Assert((string?)label.GetValue(serial) == "K1ABC" && text.GetValue(serial) is null,
            "The pinned callsign did not take priority over the band label.");
        model.SubPinnedFrequencies.Remove(pinned);
        var contactType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.Log4OmAdifContact")!;
        typeof(MainViewModel).GetMethod("ReceiveLog4OmContact", PrivateInstance)!
            .Invoke(model, new[] { Activator.CreateInstance(contactType, "K1ABC", "20m FT8")! });
        Assert((string?)label.GetValue(serial) == "K1ABC" && (string?)text.GetValue(serial) == "20m FT8",
            "The Log4OM message did not take priority over the band label.");
    }
    finally
    {
        model.Dispose();
    }
    Console.WriteLine("TUNE frequency format checks passed.");
    return;
}

if (args.Contains("--tune-color-ui-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var originalLanguage = LanguageService.IsEnglish ? 1 : 0;
    foreach (var (language, heading, bandText, bandFrequency) in new[]
    {
        (0, "Kolory wyświetlacza LCD", "Pasmo", "Częstotliwość pasma"),
        (1, "LCD display colors", "Band", "Band frequency")
    })
    {
        LanguageService.SetLanguage(language, savePreference: false);
        Assert((string?)Application.Current!.Resources["CallsignColors"] == heading
            && (string?)Application.Current.Resources["TuneColor"] == bandText
            && (string?)Application.Current.Resources["TuneFrequencyColor"] == bandFrequency,
            "Display color labels were not localized correctly.");
    }
    LanguageService.SetLanguage(originalLanguage, savePreference: false);
    var model = CreateIsolatedModel();
    model.TuneColor = model.CallsignColors.Single(color => color.Value == 0x1F);
    model.TuneFrequencyColor = model.FrequencyColorOptions.Single(color => color.Value == 0x1C);
    var window = new MainWindow { DataContext = model };
    window.Show();
    var button = window.FindControl<Button>("SettingsButton") ?? throw new InvalidOperationException("Settings button is missing.");
    ((Flyout)button.Flyout!).ShowAt(button);
    Dispatcher.UIThread.RunJobs();
    var tuneSelector = window.FindControl<ComboBox>("TuneColorSelector")
        ?? throw new InvalidOperationException("TUNE color selector is missing.");
    var frequencySelector = window.FindControl<ComboBox>("TuneFrequencyColorSelector")
        ?? throw new InvalidOperationException("TUNE frequency color selector is missing.");
    var bandGrid = tuneSelector.Parent as Grid
        ?? throw new InvalidOperationException("Band color grid is missing.");
    var colorSection = bandGrid.Parent as StackPanel
        ?? throw new InvalidOperationException("Display color section is missing.");
    var bandIndex = colorSection.Children.IndexOf(bandGrid);
    Assert(bandIndex >= 4
        && colorSection.Children[bandIndex - 4] is TextBlock headingLabel
        && headingLabel.Text == (LanguageService.IsEnglish ? "LCD display colors" : "Kolory wyświetlacza LCD")
        && colorSection.Children[bandIndex - 1] is Border { Height: 1 }
        && colorSection.Children[bandIndex - 2] is Grid frequencyGrid
        && frequencyGrid.Children.OfType<TextBlock>().Any(label =>
            label.Text == (LanguageService.IsEnglish ? "Frequency color" : "Kolor częstotliwości"))
        && colorSection.Children[bandIndex - 3] is Grid callsignGrid
        && callsignGrid.Children.OfType<TextBlock>().Any(label =>
            label.Text == (LanguageService.IsEnglish ? "Suffix" : "Sufiks")),
        "The separator must be between frequency color and band colors.");
    Assert(ReferenceEquals(tuneSelector.SelectedItem, model.TuneColor)
        && ReferenceEquals(frequencySelector.SelectedItem, model.TuneFrequencyColor),
        "TUNE color selectors did not display their saved values.");
    tuneSelector.SelectedItem = model.CallsignColors.Single(color => color.Value == 0xE3);
    frequencySelector.SelectedItem = model.FrequencyColorOptions.Single(color => color.Value == 0xF0);
    Assert(model.TuneColor.Value == 0xE3 && model.TuneFrequencyColor.Value == 0xF0,
        "TUNE color selections did not update their settings.");
    window.Close();
    Console.WriteLine("TUNE color UI checks passed.");
    return;
}

if (args.Contains("--encoder-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var encoderType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.RotaryEncoderConnection")!;
    var readMotion = encoderType.GetMethod("TryReadMotion", BindingFlags.Static | BindingFlags.NonPublic)!;
    var report = Convert.FromHexString("0101006400000064000000640000000000000019000000");
    bool Read(byte[] data, int length, out int steps)
    {
        var parameters = new object[] { data, length, 0 };
        var result = (bool)readMotion.Invoke(null, parameters)!;
        steps = (int)parameters[2];
        return result;
    }

    var configureDivider = encoderType.GetMethod("ConfigureDivider", BindingFlags.Static | BindingFlags.NonPublic)!;
    void Configure(FakeEncoderStream stream) =>
        configureDivider.Invoke(null, new object[] { stream, new byte[64], CancellationToken.None });
    var initialConfig = Convert.FromHexString("01006009010064000105000103010401");
    using (var stream = new FakeEncoderStream(initialConfig))
    {
        Configure(stream);
        Assert(stream.Commands.Select(command => command[3]).SequenceEqual(new byte[] { 2, 3, 2 }),
            "Divider setup did not read, update, and verify the configuration.");
        var set = stream.Commands[1];
        Assert(set.Length == 64 && set[0] == 4 && set[1] == 1 && set[2] == 0 && set[6] == 12
            && set[7] == 100 && set[8] == 0 && set.AsSpan(9, 10).SequenceEqual(initialConfig.AsSpan(6, 10))
            && set[63] == FakeEncoderStream.Crc8(set.AsSpan(1, 62)),
            "SET_CONFIG did not preserve the writable settings or encode the HID request correctly.");
        Assert(stream.Config[4] == 100 && stream.Config[5] == 0
            && stream.Config.AsSpan(6).SequenceEqual(initialConfig.AsSpan(6)),
            "Divider setup changed other encoder settings.");
        Configure(stream);
        Assert(stream.Commands.Count == 4 && stream.Commands[3][3] == 2,
            "An already configured divider was unnecessarily rewritten.");
    }

    foreach (var faultyStream in new[]
    {
        new FakeEncoderStream(initialConfig) { CorruptResponse = true },
        new FakeEncoderStream(initialConfig) { Status = 5 },
        new FakeEncoderStream(initialConfig) { IgnoreSetConfig = true }
    })
    {
        using (faultyStream)
        {
            try
            {
                Configure(faultyStream);
                throw new InvalidOperationException("Invalid encoder setup was accepted.");
            }
            catch (TargetInvocationException exception) when (exception.InnerException is InvalidDataException or InvalidOperationException)
            {
            }
        }
    }

    Assert(Read(report, report.Length, out var steps) && steps == 100, "Scaled encoder delta was not decoded.");
    var paddedReport = new byte[64];
    report.CopyTo(paddedReport, 0);
    Assert(Read(paddedReport, paddedReport.Length, out steps) && steps == 100,
        "A padded HID input report was not decoded.");
    report[7] = 0xFE;
    report[8] = report[9] = report[10] = 0xFF;
    Assert(Read(report, report.Length, out steps) && steps == -2, "Negative encoder delta was not decoded.");
    Assert(!Read(report, 22, out _) && !Read(report, 64, out _), "Invalid report lengths were accepted.");
    report[0] = 3;
    Assert(!Read(report, report.Length, out _), "A command response was treated as encoder motion.");
    report[0] = 1;
    report[22] = 1;
    Assert(!Read(report, report.Length, out _), "A MEDIA profile report was treated as CUSTOM motion.");
    report[22] = 0;
    report[7] = report[8] = report[9] = report[10] = 0;
    Assert(!Read(report, report.Length, out _), "A zero scaled delta was treated as motion.");

    var calculate = typeof(MainViewModel).GetMethod("CalculateEncoderFrequency", BindingFlags.Static | BindingFlags.NonPublic)!;
    var readAlt = typeof(MainViewModel).GetMethod("IsGlobalAltPressed", BindingFlags.Static | BindingFlags.NonPublic)!;
    Assert(readAlt.Invoke(null, null) is bool, "Global Alt state could not be read.");
    int Calculate(int frequency, long delta, bool fine = false) =>
        (int)calculate.Invoke(null, new object[] { frequency, delta, fine })!;
    Assert(Calculate(7_100_000, 2) == 7_101_000 && Calculate(7_100_000, -3) == 7_098_500,
        "Encoder tuning did not apply 500 Hz per signed step.");
    Assert(Calculate(7_100_000, 2, true) == 7_100_200 && Calculate(7_100_000, -3, true) == 7_099_700,
        "Holding Alt did not apply 100 Hz per signed step.");
    Assert(Calculate(100, -1) == 0 && Calculate(999_999_900, 1) == 999_999_999,
        "Encoder tuning exceeded the CAT frequency limits.");
    Assert(Calculate(50, -1, true) == 0 && Calculate(999_999_950, 1, true) == 999_999_999,
        "Fine tuning exceeded the CAT frequency limits.");

    var model = CreateIsolatedModel();
    var cancellation = new CancellationTokenSource();
    var semaphore = (SemaphoreSlim)typeof(MainViewModel).GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
    var motion = typeof(MainViewModel).GetMethod("OnEncoderMotion", PrivateInstance)!;
    void Move(MainViewModel target, int delta, bool fine = false) => motion.Invoke(target, new object[] { delta, fine });
    var pendingChange = typeof(MainViewModel).GetField("_pendingFrequencyChange", PrivateInstance)!;
    var running = typeof(MainViewModel).GetField("_frequencyChangeRunning", PrivateInstance)!;
    (int Vfo, int Frequency)? Pending(MainViewModel target)
    {
        var pending = pendingChange.GetValue(target);
        return pending is null ? null : ((int)pending.GetType().GetProperty("Vfo")!.GetValue(pending)!,
            (int)pending.GetType().GetProperty("FrequencyHz")!.GetValue(pending)!);
    }
    try
    {
        typeof(MainViewModel).GetField("_mainFrequencyHz", PrivateInstance)!.SetValue(model, 7_100_000);
        typeof(MainViewModel).GetField("_subFrequencyHz", PrivateInstance)!.SetValue(model, 145_500_000);
        typeof(MainViewModel).GetField("_catOperationsCancellation", PrivateInstance)!.SetValue(model, cancellation);
        Move(model, 1, true);
        Assert(!(bool)running.GetValue(model)!, "Disconnected radio accepted encoder motion.");
        model.IsConnected = true;
        model.TransmitVfo = 0;
        model.IsTransmitting = true;
        Move(model, 1, true);
        Assert(!(bool)running.GetValue(model)!, "Encoder tuned the transmitting VFO.");
        model.IsTransmitting = false;
        typeof(MainViewModel).GetField("_mainIsMemoryMode", PrivateInstance)!.SetValue(model, true);
        Move(model, 1, true);
        Assert(!(bool)running.GetValue(model)!, "Encoder tuned a memory-mode VFO.");
        typeof(MainViewModel).GetField("_mainIsMemoryMode", PrivateInstance)!.SetValue(model, false);
        typeof(MainViewModel).GetField("_mainModeCode", PrivateInstance)!.SetValue(model, 'C');
        model.NoiseBlankerLevel = 1;
        Move(model, 1, true);
        Assert(model.IsMainVfoWarning && !(bool)running.GetValue(model)!,
            "Encoder tuned a VFO blocked by a warning.");
        model.NoiseBlankerLevel = 0;

        semaphore.Wait();
        Move(model, 2);
        Move(model, 3, true);
        Move(model, -1);
        Assert((bool)running.GetValue(model)! && Pending(model) == (0, 7_100_800),
            "Mixed fine and normal encoder motions were not coalesced for MAIN.");
        model.TransmitVfo = 1;
        Move(model, -4, true);
        Assert(Pending(model) == (1, 145_499_600),
            "Changing TRX VFO did not discard stale pending motion.");
        model.IsTransmitting = true;
        model.IsTransmitting = false;
        semaphore.Release();
        for (var i = 0; i < 100 && (bool)running.GetValue(model)!; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(!(bool)running.GetValue(model)! && !model.CanDismissStatusError,
            "Queued encoder tuning survived a transmission or VFO change.");
    }
    finally
    {
        cancellation.Cancel();
        model.Dispose();
    }

    var writes = new ConcurrentQueue<(int Vfo, int Frequency)>();
    using var firstWriteStarted = new ManualResetEventSlim();
    using var releaseFirstWrite = new ManualResetEventSlim();
    var fakeWrite = new Func<int, int, int>((vfo, frequency) =>
    {
        writes.Enqueue((vfo, frequency));
        if (writes.Count == 1)
        {
            firstWriteStarted.Set();
            if (!releaseFirstWrite.Wait(TimeSpan.FromSeconds(3)))
                throw new TimeoutException("Timed out waiting to release the first encoder write.");
        }
        return frequency;
    });
    var storeNames = new[] { "CatLogSettingsStore", "HfPowerWarningSettingsStore", "Log4OmSettingsStore",
        "CloseAfterPowerOffSettingsStore", "CallsignSerialSettingsStore" };
    var constructorArgs = storeNames.Select(name =>
        Activator.CreateInstance(typeof(MainViewModel).Assembly.GetType("FTX1Control.Services." + name)!,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "settings"))!)
        .Concat(new object[] { fakeWrite }).ToArray();
    var connectedModel = (MainViewModel)Activator.CreateInstance(typeof(MainViewModel), PrivateInstance, null, constructorArgs, null)!;
    bool WaitFor(Func<bool> condition)
    {
        for (var i = 0; i < 300; i++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            Thread.Sleep(10);
        }
        return false;
    }

    try
    {
        typeof(MainViewModel).GetField("_catOperationsCancellation", PrivateInstance)!
            .SetValue(connectedModel, new CancellationTokenSource());
        typeof(MainViewModel).GetField("_mainFrequencyHz", PrivateInstance)!.SetValue(connectedModel, 7_100_000);
        typeof(MainViewModel).GetField("_subFrequencyHz", PrivateInstance)!.SetValue(connectedModel, 145_500_000);
        connectedModel.IsConnected = true;
        connectedModel.TransmitVfo = 0;
        Move(connectedModel, 2);
        Assert(firstWriteStarted.Wait(TimeSpan.FromSeconds(3)), "The first encoder CAT write did not start.");
        Move(connectedModel, 3, true);
        Move(connectedModel, -1);
        Assert(writes.Count == 1 && Pending(connectedModel) == (0, 7_100_800),
            "A second CAT command was sent before the first readback.");
        var replacedEntry = connectedModel.SetFrequencyFromUserAsync(0, 7_130_000);
        var replacedWheel = connectedModel.AdjustFrequencyDigitAsync(0, 6, 1);
        Assert(replacedEntry.IsCompleted && Pending(connectedModel) == (0, 7_130_001),
            "Manual and wheel tuning did not replace the queued frequency.");
        Move(connectedModel, -1, true);
        Assert(replacedWheel.IsCompleted && writes.Count == 1 && Pending(connectedModel) == (0, 7_129_901),
            "Encoder motion did not replace the queued wheel change.");
        releaseFirstWrite.Set();
        Assert(WaitFor(() => writes.Count >= 2 && !(bool)running.GetValue(connectedModel)!),
            "Coalesced encoder motion was not sent.");
        Assert(writes.ToArray().SequenceEqual(new[] { (0, 7_101_000), (0, 7_129_901) }),
            "The latest queued frequency was not the only frequency sent after readback.");

        connectedModel.TransmitVfo = 1;
        Move(connectedModel, -1, true);
        Assert(WaitFor(() => writes.Count >= 3 && !(bool)running.GetValue(connectedModel)!),
            "SUB encoder motion was not sent.");
        Assert(writes.Last() == (1, 145_499_900), "Fine tuning did not follow the current TRX side.");
    }
    finally
    {
        releaseFirstWrite.Set();
        connectedModel.Dispose();
    }

    foreach (var throwError in new[] { false, true })
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var callCount = 0;
        var failingWrite = new Func<int, int, int>((vfo, frequency) =>
        {
            Interlocked.Increment(ref callCount);
            started.Set();
            if (!release.Wait(TimeSpan.FromSeconds(3))) throw new TimeoutException("Test readback timed out.");
            if (throwError) throw new IOException("Test CAT failure");
            return frequency - 500;
        });
        var failureArgs = (object[])constructorArgs.Clone();
        failureArgs[^1] = failingWrite;
        var failureModel = (MainViewModel)Activator.CreateInstance(typeof(MainViewModel), PrivateInstance, null, failureArgs, null)!;
        try
        {
            typeof(MainViewModel).GetField("_catOperationsCancellation", PrivateInstance)!
                .SetValue(failureModel, new CancellationTokenSource());
            failureModel.IsConnected = true;
            var first = failureModel.SetFrequencyFromUserAsync(0, 7_100_000);
            Assert(started.Wait(TimeSpan.FromSeconds(3)), "The test CAT command did not start.");
            var queued = failureModel.SetFrequencyFromUserAsync(0, 7_200_000);
            release.Set();
            Assert(WaitFor(() => first.IsCompleted && queued.IsCompleted),
                "A failed frequency change did not complete its queue.");
            Assert(callCount == 1 && failureModel.CanDismissStatusError,
                "A queued change was sent despite an unconfirmed frequency or CAT error.");
        }
        finally
        {
            release.Set();
            failureModel.Dispose();
        }
    }
    Console.WriteLine("Rotary encoder checks passed.");
    return;
}

if (args.Contains("--noise-warning-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var stores = new[] { "CatLogSettingsStore", "HfPowerWarningSettingsStore", "Log4OmSettingsStore", "CloseAfterPowerOffSettingsStore" }
        .Select(name => Activator.CreateInstance(typeof(MainViewModel).Assembly.GetType("FTX1Control.Services." + name)!,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "settings"))!).ToArray();
    var model = CreateIsolatedModel(stores);
    var window = new MainWindow { DataContext = model };
    window.Show();
    Dispatcher.UIThread.RunJobs();
    var mainFrame = window.FindControl<Border>("MainVfoFrame")!;
    var subFrame = window.FindControl<Border>("SubVfoFrame")!;
    var mainCallSigns = window.FindControl<ItemsControl>("MainCallSignDisplays")!;
    var subCallSigns = window.FindControl<ItemsControl>("SubCallSignDisplays")!;
    var mainFrequency = window.FindControl<TextBlock>("MainFrequencyText")!;
    var mainWarning = window.FindControl<Grid>("MainNoiseWarning")!;
    var subWarning = window.FindControl<Grid>("SubNoiseWarning")!;
    var mainIcon = window.FindControl<Viewbox>("MainNoiseWarningIcon")!;
    var subIcon = window.FindControl<Viewbox>("SubNoiseWarningIcon")!;
    var mainLabel = window.FindControl<TextBlock>("MainNoiseWarningLabel")!;
    var subLabel = window.FindControl<TextBlock>("SubNoiseWarningLabel")!;
    var mainClose = window.FindControl<Button>("MainNoiseWarningClose")!;
    var subClose = window.FindControl<Button>("SubNoiseWarningClose")!;
    var mainPowerLabel = window.FindControl<TextBlock>("MainPowerWarningLabel")!;
    var subPowerLabel = window.FindControl<TextBlock>("SubPowerWarningLabel")!;
    var mainPowerClose = window.FindControl<Button>("MainPowerWarningClose")!;
    var subPowerClose = window.FindControl<Button>("SubPowerWarningClose")!;
    var originalLanguage = LanguageService.IsEnglish ? 1 : 0;
    LanguageService.SetLanguage(0, savePreference: false);
    Assert(mainLabel.Text == "DIGIMODE z NB / DNR" && subLabel.Text == "DIGIMODE z NB / DNR",
        "The Polish noise warning label was not applied to both VFOs.");
    Assert(Equals(mainClose.Content, "Zamknij") && Equals(subClose.Content, "Zamknij"),
        "The Polish close label was not applied to both VFOs.");
    Assert(mainPowerLabel.Text == "LIMIT MOCY KF" && subPowerLabel.Text == "LIMIT MOCY KF",
        "The Polish power warning label was not applied to both VFOs.");
    LanguageService.SetLanguage(1, savePreference: false);
    Assert(mainLabel.Text == "DIGIMODE with NB / DNR" && subLabel.Text == "DIGIMODE with NB / DNR",
        "The English noise warning label was not applied to both VFOs.");
    Assert(Equals(mainClose.Content, "Close") && Equals(subClose.Content, "Close"),
        "The English close label was not applied to both VFOs.");
    Assert(mainPowerLabel.Text == "HF POWER LIMIT" && subPowerLabel.Text == "HF POWER LIMIT",
        "The English power warning label was not applied to both VFOs.");
    LanguageService.SetLanguage(originalLanguage, savePreference: false);
    var mainEditor = window.FindControl<FrequencyEntry>("MainFrequencyEntry")!;
    var updateMode = typeof(MainViewModel).GetMethod("UpdateMode", PrivateInstance)!;
    var closeEditor = typeof(MainWindow).GetMethod("CloseFrequencyEditor", PrivateInstance)!;
    void AssertWarningIcon(Grid warning, Viewbox icon)
    {
        window.UpdateLayout();
        var canvas = (Canvas)icon.Child!;
        var topLeft = canvas.TranslatePoint(new Point(0, 0), warning)!.Value;
        var bottomRight = canvas.TranslatePoint(new Point(120, 104), warning)!.Value;
        var height = bottomRight.Y - topLeft.Y;
        Assert(Math.Abs(height - warning.Bounds.Height / 3) < 1
            && Math.Abs((topLeft.Y + bottomRight.Y) / 2 - warning.Bounds.Height / 2) < 1
            && Math.Abs((topLeft.X + bottomRight.X) / 2 - warning.Bounds.Width / 2) < 1,
            $"Warning icon has incorrect size or position: height={height}, box={warning.Bounds.Size}, icon={icon.Bounds}, topLeft={topLeft}, bottomRight={bottomRight}.");
        var triangle = (AvaloniaPath)canvas.Children[0];
        Assert(triangle.Fill is null && triangle.Stroke is not null && triangle.StrokeJoin == PenLineJoin.Round,
            "The warning triangle is not a transparent, rounded outline.");
    }
    model.IsConnected = true;
    model.TransmitVfo = 0;
    updateMode.Invoke(model, new object[] { 0, 'C', "DATA-U" });
    updateMode.Invoke(model, new object[] { 1, 'C', "DATA-U" });
    model.NoiseBlankerLevel = 0;
    model.DigitalNoiseReductionLevel = 0;
    Assert(!mainWarning.IsVisible && !subWarning.IsVisible, "Disabled noise controls triggered a warning.");
    window.UpdateLayout();
    var originalHeight = mainFrame.Bounds.Height;
    model.NoiseBlankerLevel = 1;
    Assert(mainWarning.IsVisible && !subWarning.IsVisible && mainFrame.Effect is BlurEffect
        && mainCallSigns.Effect is BlurEffect && subFrame.Effect is null
        && !mainFrame.IsEnabled && !mainFrequency.IsEffectivelyEnabled && !mainCallSigns.IsEnabled
        && !mainFrame.IsHitTestVisible && !mainCallSigns.IsHitTestVisible
        && subFrame.IsEnabled && subCallSigns.IsEnabled && subFrame.IsHitTestVisible && subCallSigns.IsHitTestVisible
        && model.CanDecreaseNoiseBlankerLevel,
        $"NB warning state incorrect: model={model.IsMainNoiseWarning}, main={mainWarning.IsVisible}, sub={subWarning.IsVisible}, main blur={mainFrame.Effect}, callsign blur={mainCallSigns.Effect}, sub blur={subFrame.Effect}, enabled={mainFrame.IsEnabled}.");
    AssertWarningIcon(mainWarning, mainIcon);
    Assert(Math.Abs(mainFrame.Bounds.Height - originalHeight) < 1,
        "Showing the warning changed the VFO box height.");
    mainFrame.MinHeight = originalHeight + 100;
    window.UpdateLayout();
    Assert(mainFrame.Bounds.Height >= originalHeight + 99,
        "The VFO box did not grow for the warning resize check.");
    AssertWarningIcon(mainWarning, mainIcon);
    mainFrame.MinHeight = 0;
    window.UpdateLayout();
    void ClickClose(Button button)
    {
        window.UpdateLayout();
        var position = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
        window.MouseDown(position, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(position, MouseButton.Left, RawInputModifiers.None);
    }
    ClickClose(mainClose);
    Assert(!mainWarning.IsVisible && mainFrame.Effect is null && mainFrame.IsEnabled && mainCallSigns.IsEnabled,
        "Closing the MAIN warning did not restore interaction.");
    updateMode.Invoke(model, new object[] { 0, 'C', "DATA-U" });
    updateMode.Invoke(model, new object[] { 1, '2', "USB" });
    model.NoiseBlankerLevel = 1;
    Assert(!mainWarning.IsVisible, "An unchanged or unrelated radio state restored the dismissed warning.");
    model.NoiseBlankerLevel = 2;
    Assert(mainWarning.IsVisible && !mainFrame.IsEnabled, "An NB change did not restore the dismissed warning.");
    ClickClose(mainClose);
    model.DigitalNoiseReductionLevel = 1;
    Assert(mainWarning.IsVisible, "A DNR change did not restore the dismissed warning.");
    ClickClose(mainClose);
    updateMode.Invoke(model, new object[] { 0, '2', "USB" });
    updateMode.Invoke(model, new object[] { 0, 'C', "DATA-U" });
    Assert(mainWarning.IsVisible, "A mode change did not restore the dismissed warning.");
    updateMode.Invoke(model, new object[] { 1, 'C', "DATA-U" });
    mainEditor.Open();
    model.NoiseBlankerLevel = 0;
    model.DigitalNoiseReductionLevel = 0;
    Assert(!mainWarning.IsVisible && mainFrame.Effect is BlurEffect && !mainFrame.IsEnabled && !mainCallSigns.IsEnabled,
        "Clearing the warning removed the frequency editor blur.");
    model.DigitalNoiseReductionLevel = 1;
    closeEditor.Invoke(window, new object[] { mainEditor, mainFrame, mainCallSigns });
    Assert(mainWarning.IsVisible && mainFrame.Effect is BlurEffect && !mainFrame.IsEnabled && !mainCallSigns.IsEnabled,
        "Closing the frequency editor removed the active warning blur.");
    model.TransmitVfo = 1;
    Assert(!mainWarning.IsVisible && subWarning.IsVisible && mainFrame.Effect is null && subFrame.Effect is BlurEffect
        && mainFrame.IsEnabled && mainCallSigns.IsEnabled && mainFrame.IsHitTestVisible && mainCallSigns.IsHitTestVisible
        && !subFrame.IsEnabled && !subCallSigns.IsEnabled && !subFrame.IsHitTestVisible && !subCallSigns.IsHitTestVisible,
        "Switching TRX did not move the warning and blur to SUB.");
    AssertWarningIcon(subWarning, subIcon);
    ClickClose(subClose);
    Assert(!subWarning.IsVisible && subFrame.Effect is null && subFrame.IsEnabled && subCallSigns.IsEnabled,
        "Closing the SUB warning did not restore interaction.");
    model.TransmitVfo = 0;
    Assert(mainWarning.IsVisible, "Switching TRX did not restore the dismissed warning on MAIN.");
    model.TransmitVfo = 1;
    Assert(subWarning.IsVisible, "Switching TRX back did not restore the warning on SUB.");
    updateMode.Invoke(model, new object[] { 1, '2', "USB" });
    Assert(!subWarning.IsVisible && subFrame.Effect is null && subFrame.IsEnabled && subCallSigns.IsEnabled
        && subFrame.IsHitTestVisible && subCallSigns.IsHitTestVisible,
        "Leaving DATA-U did not clear the warning and restore interaction.");
    updateMode.Invoke(model, new object[] { 1, 'C', "DATA-U" });
    model.DigitalNoiseReductionLevel = null;
    Assert(!subWarning.IsVisible, "An unknown noise level triggered a warning.");
    model.NoiseBlankerLevel = 2;
    Assert(subWarning.IsVisible, "A known enabled NB did not trigger a warning when DNR was unknown.");
    model.IsConnected = false;
    Assert(!mainWarning.IsVisible && !subWarning.IsVisible && subFrame.Effect is null,
        "Disconnecting did not clear the warning and blur.");

    var updateFrequency = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
    var applyPower = typeof(MainViewModel).GetMethod("ApplyRfPowerFromRadio", PrivateInstance)!;
    updateFrequency.Invoke(model, new object[] { 0, 7_100_000 });
    updateFrequency.Invoke(model, new object[] { 1, 7_100_000 });
    updateMode.Invoke(model, new object[] { 0, 'C', "DATA-U" });
    updateMode.Invoke(model, new object[] { 1, 'C', "DATA-U" });
    model.NoiseBlankerLevel = 0;
    model.DigitalNoiseReductionLevel = 0;
    model.TransmitVfo = 0;
    model.IsConnected = true;
    applyPower.Invoke(model, new object[] { 25 });
    Assert(!mainWarning.IsVisible, "Power equal to the limit showed the overlay.");
    applyPower.Invoke(model, new object[] { 26 });
    Assert(mainWarning.IsVisible && mainPowerLabel.IsVisible && mainPowerClose.IsVisible
        && !mainLabel.IsVisible && mainFrame.Effect is BlurEffect && !mainFrame.IsEnabled
        && !mainCallSigns.IsEnabled && subFrame.Effect is null,
        "The MAIN power warning did not show and block the transmitting VFO.");
    AssertWarningIcon(mainWarning, mainIcon);
    ClickClose(mainPowerClose);
    Assert(!mainWarning.IsVisible && mainFrame.Effect is null && mainFrame.IsEnabled && model.IsRfPowerWarning,
        "Closing the power overlay did not restore interaction or incorrectly cleared the meter warning.");
    applyPower.Invoke(model, new object[] { 26 });
    Assert(!mainWarning.IsVisible, "An unchanged power reading restored the dismissed overlay.");
    applyPower.Invoke(model, new object[] { 27 });
    Assert(mainWarning.IsVisible, "A power change did not restore the dismissed overlay.");
    model.TransmitVfo = 1;
    Assert(!mainWarning.IsVisible && subWarning.IsVisible && subPowerLabel.IsVisible
        && subFrame.Effect is BlurEffect && mainFrame.Effect is null,
        "Switching TRX did not move the power overlay to SUB.");
    AssertWarningIcon(subWarning, subIcon);
    ClickClose(subPowerClose);
    Assert(!subWarning.IsVisible && subFrame.IsEnabled, "Closing the SUB power overlay did not restore interaction.");
    model.HfPowerWarningLimit = 27;
    model.HfPowerWarningLimit = 25;
    Assert(subWarning.IsVisible, "A renewed power limit violation did not restore the overlay.");
    model.NoiseBlankerLevel = 1;
    Assert(subLabel.IsVisible && subClose.IsVisible && !subPowerLabel.IsVisible,
        "The noise warning did not take precedence over the power warning.");
    ClickClose(subClose);
    Assert(subWarning.IsVisible && subPowerLabel.IsVisible && subFrame.Effect is BlurEffect && !subFrame.IsEnabled,
        "Closing the noise warning did not reveal the active power warning.");
    ClickClose(subPowerClose);
    Assert(!subWarning.IsVisible && subFrame.Effect is null && subFrame.IsEnabled,
        "Closing both warnings did not restore interaction.");
    applyPower.Invoke(model, new object[] { 25 });
    Assert(!subWarning.IsVisible, "Returning to the limit showed the power overlay.");
    applyPower.Invoke(model, new object[] { 26 });
    Assert(subWarning.IsVisible, "A new power limit violation did not show the overlay.");
    updateMode.Invoke(model, new object[] { 1, '2', "USB" });
    Assert(!subWarning.IsVisible && subFrame.Effect is null, "Leaving DATA-U did not clear the power overlay.");
    updateMode.Invoke(model, new object[] { 1, 'C', "DATA-U" });
    model.IsConnected = false;
    Assert(!subWarning.IsVisible && subFrame.Effect is null, "Disconnecting did not clear the power overlay.");
    window.Close();
    Console.WriteLine("Noise warning checks passed.");
    return;
}

if (args.Contains("--cat-status-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var window = new MainWindow();
    window.Show();
    var stores = new[] { "CatLogSettingsStore", "HfPowerWarningSettingsStore", "Log4OmSettingsStore", "CloseAfterPowerOffSettingsStore" }
        .Select(name => Activator.CreateInstance(typeof(MainViewModel).Assembly.GetType("FTX1Control.Services." + name)!,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "settings"))!).ToArray();
    var model = CreateIsolatedModel(stores);
    window.DataContext = model;
    var status = window.FindControl<TextBlock>("CatStatusMessage")!;
    var fileError = window.FindControl<TextBlock>("CatLogFileErrorText")!;
    var mainFrequencyText = window.FindControl<TextBlock>("MainFrequencyText")!;
    var subFrequencyText = window.FindControl<TextBlock>("SubFrequencyText")!;
    var funcSelector = window.FindControl<ComboBox>("FuncKnobSelector")!;
    Assert(!string.IsNullOrEmpty(funcSelector.PlaceholderText) && funcSelector.SelectedItem is null,
        "An unavailable FUNC reading is not shown as unknown.");
    model.IsConnected = true;
    model.StatusMessage = "Informacja";
    var applyFuncUpdate = typeof(MainViewModel).GetMethod("ApplyAutoInformation", PrivateInstance)!;
    applyFuncUpdate.Invoke(model, new object[] { "VM011" });
    applyFuncUpdate.Invoke(model, new object[] { "VM100" });
    Assert(model.MainVfoModeLabel == "MEM" && model.SubVfoModeLabel == "VFO",
        "MAIN and SUB VFO/Memory Auto Information did not update their labels independently.");
    Assert(!model.IsMainFrequencyEditable && model.IsSubFrequencyEditable,
        "Frequency editability did not follow the independent MAIN and SUB modes.");
    var adjustFrequencyAtDigit = typeof(MainViewModel).GetMethod(
        "AdjustFrequencyAtDigit",
        BindingFlags.Static | BindingFlags.NonPublic)!;
    int AdjustFrequency(int frequency, int digit, int direction) =>
        (int)adjustFrequencyAtDigit.Invoke(null, new object[] { frequency, digit, direction })!;
    Assert(AdjustFrequency(14_099_000, 4, 1) == 14_100_000
        && AdjustFrequency(14_100_000, 4, -1) == 14_099_000
        && AdjustFrequency(10_000_000, 4, -1) == 9_999_000,
        "Frequency digit adjustment did not carry or borrow across zero digits.");
    Assert(AdjustFrequency(0, 6, -1) == 0
        && AdjustFrequency(999_999_999, 0, 1) == 999_999_999,
        "Frequency digit adjustment did not stay within the CAT nine-digit range.");
    typeof(MainWindow).GetMethod("UpdateFrequencyCursors", PrivateInstance)!
        .Invoke(window, new object[] { model });
    Assert(!mainFrequencyText.IsHitTestVisible && subFrequencyText.IsHitTestVisible
        && !ReferenceEquals(mainFrequencyText.Cursor, subFrequencyText.Cursor),
        "MAIN MEM did not disable frequency clicks and use a non-hand cursor independently of SUB VFO.");
    model.IsConnected = false;
    applyFuncUpdate.Invoke(model, new object[] { "IF00002439525000+000000H10002" });
    Assert(model.MainVfoModeLabel == "MEM",
        "The IF Auto Information memory-mode field did not update MAIN.");
    applyFuncUpdate.Invoke(model, new object[] { "IF00000003725000+000000402002" });
    Assert(model.MainVfoModeLabel == "VFO",
        "The IF Auto Information VFO-mode field did not update MAIN.");
    Assert(model.IsMainFrequencyEditable,
        "MAIN frequency editability did not return after switching to VFO mode.");
    typeof(MainWindow).GetMethod("UpdateFrequencyCursors", PrivateInstance)!
        .Invoke(window, new object[] { model });
    Assert(mainFrequencyText.IsHitTestVisible && subFrequencyText.IsHitTestVisible
        && ReferenceEquals(mainFrequencyText.Cursor, subFrequencyText.Cursor),
        "Frequency clicks and the hand cursor were not restored in VFO mode.");
    applyFuncUpdate.Invoke(model, new object[] { "VM011" });
    applyFuncUpdate.Invoke(model, new object[] { "FA007100000" });
    applyFuncUpdate.Invoke(model, new object[] { "FB014074000" });
    applyFuncUpdate.Invoke(model, new object[] { "FA014074000" });
    applyFuncUpdate.Invoke(model, new object[] { "FB007100000" });
    Assert(model.MainVfoModeLabel == "VFO" && model.SubVfoModeLabel == "MEM",
        "The VFO/Memory labels did not move with the MAIN/SUB frequency swap.");
    Assert(model.IsMainFrequencyEditable && !model.IsSubFrequencyEditable,
        "Frequency editability did not follow the MAIN/SUB mode swap.");
    applyFuncUpdate.Invoke(model, new object[] { "VM100" });
    Assert(model.MainVfoModeLabel == "VFO" && model.SubVfoModeLabel == "VFO",
        "SUB did not return to its VFO label after the swap.");
    Assert(model.IsMainFrequencyEditable && model.IsSubFrequencyEditable,
        "Frequency editability did not return for both VFO sides.");
    applyFuncUpdate.Invoke(model, new object[] { "SF03" });
    Assert(model.SelectedFuncKnobOption == "INNA (3)" && model.StatusMessage == "Informacja",
        "An unmapped FUNC update was not shown or unexpectedly sent a command.");
    applyFuncUpdate.Invoke(model, new object[] { "SF0D" });
    Assert(model.SelectedFuncKnobOption == "RF POWER" && model.StatusMessage == "Informacja",
        "A later FUNC update was not applied or unexpectedly sent a command.");
    model.IsConnected = false;
    using var pointer = new Avalonia.Input.Pointer(Avalonia.Input.Pointer.GetNextFreeId(), PointerType.Mouse, true);
    void Press(TextBlock target, PointerUpdateKind kind)
    {
        target.RaiseEvent(new PointerPressedEventArgs(target, pointer, window, default, 0,
            new PointerPointProperties(RawInputModifiers.None, kind), KeyModifiers.None));
    }

    model.StatusMessage = "Informacja";
    Assert(!model.CanDismissStatusError && !status.Classes.Contains("dismissible-status"),
        "Informational status was made dismissible.");
    Press(status, PointerUpdateKind.LeftButtonPressed);
    Assert(model.StatusMessage == "Informacja", "Clicking an informational status cleared it.");
    typeof(MainViewModel).GetMethod("SetStatusError", PrivateInstance)!.Invoke(model, new object[] { "Błąd" });
    Assert(model.CanDismissStatusError && status.Classes.Contains("dismissible-status") && status.Cursor?.ToString() == "Hand",
        "Error status does not show the hand cursor.");
    Press(status, PointerUpdateKind.RightButtonPressed);
    Assert(model.StatusMessage == "Błąd", "Right-click dismissed an error.");
    Press(status, PointerUpdateKind.LeftButtonPressed);
    Assert(model.StatusMessage == string.Empty && !model.CanDismissStatusError && !status.Classes.Contains("dismissible-status"),
        "Clicking the error did not clear it and restore the cursor.");

    model.StatusMessage = "Informacja";
    typeof(MainViewModel).GetMethod("SetCatTimeoutMessage", PrivateInstance)!
        .Invoke(model, new object?[] { "Timeout" });
    Assert(status.Classes.Contains("dismissible-status") && status.Cursor?.ToString() == "Hand",
        "Timeout status does not show the hand cursor.");
    Press(status, PointerUpdateKind.LeftButtonPressed);
    Assert(model.StatusMessage == "Informacja" && !model.CanDismissStatusError,
        "Clicking a timeout did not dismiss it or preserve informational status.");

    model.CatLogFileError = "Błąd zapisu logu";
    Assert(fileError.IsVisible && fileError.Cursor?.ToString() == "Hand", "CAT log file error is not clickable.");
    Press(fileError, PointerUpdateKind.RightButtonPressed);
    Assert(model.HasCatLogFileError, "Right-click dismissed a CAT log file error.");
    Press(fileError, PointerUpdateKind.LeftButtonPressed);
    Assert(!model.HasCatLogFileError && !fileError.IsVisible, "Clicking the CAT log file error did not clear it.");
    model.Dispose();
    Console.WriteLine("CAT status click checks passed.");
    return;
}

if (args.Contains("--frequency-entry-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions { ShouldRenderOnUIThread = true }).SetupWithoutStarting();
    var mainWindow = new MainWindow { Width = 1000 };
    mainWindow.Show();
    var mainEditor = mainWindow.FindControl<FrequencyEntry>("MainFrequencyEntry")!;
    var isolatedStores = new[] { "CatLogSettingsStore", "HfPowerWarningSettingsStore", "Log4OmSettingsStore", "CloseAfterPowerOffSettingsStore" }
        .Select(name => Activator.CreateInstance(typeof(MainViewModel).Assembly.GetType("FTX1Control.Services." + name)!,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "settings"))!).ToArray();
    var mainModel = CreateIsolatedModel(isolatedStores);
    mainModel.MainFrequencyDisplay = "14.074 000 MHz";
    mainModel.SubFrequencyDisplay = "145.500 000 MHz";
    mainModel.IsConnected = true;
    mainWindow.DataContext = mainModel;
    Dispatcher.UIThread.RunJobs();
    mainWindow.UpdateLayout();
    var mainFrequencyText = mainWindow.FindControl<TextBlock>("MainFrequencyText")!;
    var tryGetFrequencyDigitOrdinal = typeof(MainWindow).GetMethod(
        "TryGetFrequencyDigitOrdinal",
        BindingFlags.Static | BindingFlags.NonPublic)!;
    var characterWidth = mainFrequencyText.Bounds.Width / mainFrequencyText.Text!.Length;
    object?[] digitHitTest = {
        mainFrequencyText,
        new Point(characterWidth * 4.5, mainFrequencyText.Bounds.Height / 2),
        -1,
        -1
    };
    Assert((bool)tryGetFrequencyDigitOrdinal.Invoke(null, digitHitTest)!
        && (int)digitHitTest[2]! == 3
        && (int)digitHitTest[3]! == 4,
        "Pointer hit testing did not resolve the hovered frequency digit.");
    object?[] separatorHitTest = {
        mainFrequencyText,
        new Point(characterWidth * 2.5, mainFrequencyText.Bounds.Height / 2),
        -1,
        -1
    };
    Assert(!(bool)tryGetFrequencyDigitOrdinal.Invoke(null, separatorHitTest)!,
        "Pointer hit testing treated a frequency separator as a digit.");
    var underlineCanvas = mainWindow.FindControl<Canvas>("MainFrequencyUnderlineCanvas")!;
    var upperCaret = mainWindow.FindControl<AvaloniaPath>("MainFrequencyUpperCaret")!;
    var lowerCaret = mainWindow.FindControl<AvaloniaPath>("MainFrequencyLowerCaret")!;
    var updateDigitUnderline = typeof(MainWindow).GetMethod("UpdateFrequencyDigitUnderline", PrivateInstance)!;
    var digitPosition = new Point(characterWidth * 4.5, mainFrequencyText.Bounds.Height / 2);
    updateDigitUnderline.Invoke(mainWindow, new object[] {
        digitPosition, mainFrequencyText, underlineCanvas, upperCaret, lowerCaret, 0
    });
    Assert(upperCaret.IsVisible && lowerCaret.IsVisible && upperCaret.Width > 0 && lowerCaret.Width > 0,
        "A VFO digit that can be changed by the mouse wheel did not show both caret markers.");
    Assert(Math.Abs(Canvas.GetLeft(upperCaret) - characterWidth * 4) < 0.1
        && Math.Abs(Canvas.GetLeft(lowerCaret) - characterWidth * 4) < 0.1
        && Canvas.GetTop(upperCaret) < Canvas.GetTop(lowerCaret),
        "The caret markers were not aligned around the hovered frequency digit.");
    var digitTop = mainFrequencyText.TranslatePoint(
        new Point(characterWidth * 4, (mainFrequencyText.Bounds.Height - mainFrequencyText.FontSize) / 2),
        underlineCanvas)!.Value.Y;
    Assert(Math.Abs(Canvas.GetTop(upperCaret) - (digitTop - upperCaret.Height - 3)) < 0.1
        && Math.Abs(Canvas.GetTop(lowerCaret) - (digitTop + mainFrequencyText.FontSize)) < 0.1,
        "The caret markers were not positioned at the expected distances from the digit.");
    updateDigitUnderline.Invoke(mainWindow, new object[] {
        new Point(characterWidth * 2.5, mainFrequencyText.Bounds.Height / 2),
        mainFrequencyText, underlineCanvas, upperCaret, lowerCaret, 0
    });
    Assert(!upperCaret.IsVisible && !lowerCaret.IsVisible,
        "A frequency separator showed caret markers even though the mouse wheel cannot change it.");
    updateDigitUnderline.Invoke(mainWindow, new object[] {
        digitPosition, mainFrequencyText, underlineCanvas, upperCaret, lowerCaret, 0
    });
    typeof(MainViewModel).GetMethod("ApplyAutoInformation", PrivateInstance)!
        .Invoke(mainModel, new object[] { "VM011" });
    updateDigitUnderline.Invoke(mainWindow, new object[] {
        digitPosition, mainFrequencyText, underlineCanvas, upperCaret, lowerCaret, 0
    });
    Assert(!upperCaret.IsVisible && !lowerCaret.IsVisible,
        "A MEM frequency digit showed caret markers even though the mouse wheel cannot change it.");
    typeof(MainViewModel).GetMethod("ApplyAutoInformation", PrivateInstance)!
        .Invoke(mainModel, new object[] { "VM000" });
    mainEditor.Open();
    Dispatcher.UIThread.RunJobs();
    mainWindow.UpdateLayout();
    var card = mainEditor.FindControl<Border>("EditorCard")!;
    var mainDigits = mainEditor.FindControl<StackPanel>("FrequencyDigits")!.Children.OfType<TextBox>().ToArray();
    Assert(mainDigits.All(digit => digit.Bounds.Width <= 26),
        $"Frequency digit fields are too wide: {mainDigits[0].Bounds.Width}.");
    Assert(card.Bounds.Width < mainEditor.Bounds.Width && card.DesiredSize.Width <= mainEditor.Bounds.Width,
        $"Frequency card exceeds its panel: card={card.Bounds.Width}, panel={mainEditor.Bounds.Width}, digit={mainDigits[0].Bounds.Width}.");
    var digitEnd = mainDigits[^1].TranslatePoint(new Point(mainDigits[^1].Bounds.Width, 0), card)!.Value.X;
    Assert(digitEnd <= card.Bounds.Width, "Frequency digits extend beyond the card.");
    Assert(mainEditor.IsVisible && mainDigits[0].IsFocused, "Opening MAIN did not focus the editor.");
    mainModel.TransmitVfo = 0;
    mainModel.IsTransmitting = true;
    Dispatcher.UIThread.RunJobs();
    Assert(!mainEditor.IsVisible && !mainFrequencyText.IsHitTestVisible
        && !mainModel.IsMainFrequencyEditable && mainModel.IsSubFrequencyEditable,
        "Starting transmission did not close the frequency editor and disable tuning.");
    var statusBeforeTransmitTune = mainModel.StatusMessage;
    await mainModel.SetFrequencyFromUserAsync(0, 14_074_000);
    Assert(mainModel.StatusMessage == statusBeforeTransmitTune,
        "The frequency setter attempted a CAT operation during transmission.");
    mainModel.TransmitVfo = 1;
    Assert(mainModel.IsMainFrequencyEditable && !mainModel.IsSubFrequencyEditable,
        "Frequency editability did not follow the transmitting VFO.");
    mainModel.TransmitVfo = 0;
    mainModel.IsTransmitting = false;
    Dispatcher.UIThread.RunJobs();
    Assert(mainFrequencyText.IsHitTestVisible && mainModel.IsMainFrequencyEditable
        && mainModel.IsSubFrequencyEditable,
        "Frequency tuning did not return after transmission ended.");
    mainEditor.Open();
    Dispatcher.UIThread.RunJobs();
    mainWindow.KeyTextInput("0");
    mainWindow.KeyTextInput("1");
    mainWindow.KeyTextInput("4");
    mainWindow.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
    Assert(!mainEditor.IsVisible && mainModel.StatusMessage.Contains("MAIN")
        && mainModel.StatusMessage.Contains("Connect to the radio", StringComparison.Ordinal),
        "Submitting MAIN did not reach the CAT operation and report the connection failure.");
    var subEditor = mainWindow.FindControl<FrequencyEntry>("SubFrequencyEntry")!;
    subEditor.Open();
    Dispatcher.UIThread.RunJobs();
    Assert(subEditor.IsVisible && subEditor.FindControl<StackPanel>("FrequencyDigits")!.Children.OfType<TextBox>().First().IsFocused,
        "Opening SUB did not focus the editor.");
    mainWindow.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
    Assert(!subEditor.IsVisible && mainModel.StatusMessage.Contains("SUB"),
        "Submitting SUB did not reach the CAT operation.");
    mainModel.Dispose();
    var editor = new FrequencyEntry();
    var window = new Window { Content = editor, Width = 500, Height = 200 };
    window.Show();
    var digits = editor.FindControl<StackPanel>("FrequencyDigits")!.Children.OfType<TextBox>().ToArray();
    var submitted = new System.Collections.Generic.List<int>();
    var cancelled = 0;
    editor.Submitted += submitted.Add;
    editor.Cancelled += () => cancelled++;
    editor.Open();
    editor.FindControl<Button>("CloseButton")!.Focus();
    Dispatcher.UIThread.RunJobs();
    Assert(digits[0].IsFocused, "Editor did not focus the first digit.");
    Assert(!digits[0].IsReadOnly, "Frequency digits must accept platform text input.");
    window.KeyTextInput("x");
    Assert(string.IsNullOrEmpty(digits[0].Text), "Non-digit input was accepted.");
    var paste = new RoutedEventArgs(TextBox.PastingFromClipboardEvent);
    digits[0].RaiseEvent(paste);
    Assert(paste.Handled, "Pasting bypasses digit validation.");
    for (var i = 0; i < 6; i++)
    {
        window.KeyTextInput("014074"[i].ToString());
        Assert(digits[i + 1].IsFocused, "Digit input did not advance focus.");
    }
    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
    Assert(submitted.SequenceEqual(new[] { 14_074_000 }), "Enter did not pad the remaining digits with zeros.");
    editor.Open();
    window.KeyTextInput("1");
    window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
    Assert(digits[0].IsFocused && string.IsNullOrEmpty(digits[0].Text),
        "Backspace did not return to and clear the previous digit.");
    editor.Open();
    for (var i = 0; i < digits.Length; i++) window.KeyTextInput("123456789"[i].ToString());
    Assert(submitted.SequenceEqual(new[] { 14_074_000, 123_456_789 }), "Completing all digits did not submit.");
    editor.Open();
    window.KeyTextInput("1");
    window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
    editor.FindControl<Button>("CloseButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    Assert(cancelled == 2 && submitted.Count == 2, "Escape or X did not cancel without submitting.");
    window.Close();
    Console.WriteLine("Frequency entry checks passed.");
    return;
}

static MainViewModel CreateIsolatedModel(params object[] stores) => CreateModelWithCallsignStore(null, stores);

static MainViewModel CreateModelWithCallsignStore(object? callsignStore, params object[] stores)
{
    var assembly = typeof(MainViewModel).Assembly;
    var names = new[] { "CatLogSettingsStore", "HfPowerWarningSettingsStore", "Log4OmSettingsStore", "CloseAfterPowerOffSettingsStore" };
    var args = new object[5];
    for (var i = 0; i < names.Length; i++)
    {
        var type = assembly.GetType("FTX1Control.Services." + names[i])!;
        args[i] = i < stores.Length ? stores[i] : type.GetMethod("CreateDefault")!.Invoke(null, null)!;
    }
    args[4] = callsignStore ?? Activator.CreateInstance(assembly.GetType("FTX1Control.Services.CallsignSerialSettingsStore")!,
        Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "display.json"))!;
    return (MainViewModel)Activator.CreateInstance(
        typeof(MainViewModel), PrivateInstance, null, args, null)!;
}

static MainViewModel CreateModel(string settingsPath)
{
    var storeType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.CatLogSettingsStore")!;
    return CreateIsolatedModel(Activator.CreateInstance(storeType, settingsPath)!);
}

var isolatedSettingsPath = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "settings.txt");
var viewModel = CreateModel(isolatedSettingsPath);
var wasEnglish = LanguageService.IsEnglish;
try
{
    LanguageService.SetLanguage(0, savePreference: false);
    var tuningSelector = new ComboBox { ItemsSource = viewModel.TuningSpeedOptions };
    tuningSelector.Bind(ComboBox.SelectedIndexProperty, new Binding(nameof(MainViewModel.SelectedTuningSpeed))
    {
        Source = viewModel,
        Mode = BindingMode.TwoWay
    });
    var tuningNames = new[] { ("Wolne", "Slow"), ("Normalne", "Normal"), ("Szybkie", "Fast") };
    for (var index = 0; index < tuningNames.Length; index++)
    {
        viewModel.SelectedTuningSpeed = index;
        var selectedLabel = new TextBlock();
        selectedLabel.Bind(TextBlock.TextProperty, new Binding(nameof(TuningSpeedOption.Name))
        {
            Source = tuningSelector.SelectionBoxItem
        });
        Assert(selectedLabel.Text == tuningNames[index].Item1, "Selected tuning speed was not shown in Polish.");
        LanguageService.SetLanguage(1, savePreference: false);
        foreach (var option in viewModel.TuningSpeedOptions) option.NotifyLanguageChanged();
        Assert(selectedLabel.Text == tuningNames[index].Item2 && tuningSelector.SelectedIndex == index
            && viewModel.SelectedTuningSpeed == index, "Language change did not update the selected tuning speed.");
        LanguageService.SetLanguage(0, savePreference: false);
        foreach (var option in viewModel.TuningSpeedOptions) option.NotifyLanguageChanged();
        Assert(selectedLabel.Text == tuningNames[index].Item1 && tuningSelector.SelectedIndex == index,
            "Selected tuning speed did not return to Polish.");
    }
    viewModel.SelectedTuningSpeed = -1;
    Console.WriteLine("Tuning speed localization checks passed.");
    if (args.Contains("--tuning-speed-localization-only")) return;
    Assert(viewModel.PrefixColor.Value == 0xFF && viewModel.DigitsColor.Value == 0xFF
        && viewModel.SuffixColor.Value == 0xFF, "New callsign colors should default to white.");
    viewModel.PrefixColor = viewModel.CallsignColors.Single(color => color.Value == 0xE0);
    viewModel.DigitsColor = viewModel.CallsignColors.Single(color => color.Value == 0x1C);
    viewModel.SuffixColor = viewModel.CallsignColors.Single(color => color.Value == 0x03);
    Assert(viewModel.FrequencyColor.Value == 0 && viewModel.FrequencyColor.Brush == "#4080FF",
        "Frequency color did not default to the terminal's original blue.");
    viewModel.FrequencyColor = viewModel.FrequencyColorOptions.Single(color => color.Value == 0xE0);
    Assert(viewModel.TuneColor.Value == 0xFF && viewModel.TuneFrequencyColor.Value == 0,
        "TUNE colors did not use the default white and blue.");
    viewModel.TuneColor = viewModel.CallsignColors.Single(color => color.Value == 0x1F);
    viewModel.TuneFrequencyColor = viewModel.FrequencyColorOptions.Single(color => color.Value == 0x1C);
    var colorSerial = typeof(MainViewModel).GetField("_callsignSerial", PrivateInstance)!.GetValue(viewModel)!;
    var serialColors = colorSerial.GetType().GetField("_colors", PrivateInstance)!.GetValue(colorSerial)!;
    var serialFrequencyColor = colorSerial.GetType().GetField("_frequencyColor", PrivateInstance)!.GetValue(colorSerial)!;
    Assert((byte)serialFrequencyColor.GetType().GetProperty("Red")!.GetValue(serialFrequencyColor)! == 0
        && (byte)serialFrequencyColor.GetType().GetProperty("Green")!.GetValue(serialFrequencyColor)! == 0xFF
        && (byte)serialFrequencyColor.GetType().GetProperty("Blue")!.GetValue(serialFrequencyColor)! == 0,
        "TUNE frequency color was not forwarded as RGB888.");
    Assert((byte)serialColors.GetType().GetProperty("Prefix")!.GetValue(serialColors)! == 0x1F
        && (byte)serialColors.GetType().GetProperty("Digits")!.GetValue(serialColors)! == 0x1F
        && (byte)serialColors.GetType().GetProperty("Suffix")!.GetValue(serialColors)! == 0x1F,
        "TUNE text color was not forwarded uniformly.");
    viewModel.TransmitVfo = 0;
    var colorPinned = new PinnedFrequencyViewModel(7_100_000, '2', "USB", () => { }, _ => { }, "K1ABC") { IsSelected = true };
    viewModel.MainPinnedFrequencies.Add(colorPinned);
    serialColors = colorSerial.GetType().GetField("_colors", PrivateInstance)!.GetValue(colorSerial)!;
    serialFrequencyColor = colorSerial.GetType().GetField("_frequencyColor", PrivateInstance)!.GetValue(colorSerial)!;
    Assert((byte)serialFrequencyColor.GetType().GetProperty("Red")!.GetValue(serialFrequencyColor)! == 0xFF
        && (byte)serialFrequencyColor.GetType().GetProperty("Green")!.GetValue(serialFrequencyColor)! == 0
        && (byte)serialFrequencyColor.GetType().GetProperty("Blue")!.GetValue(serialFrequencyColor)! == 0,
        "Normal frequency color was not restored for a callsign.");
    Assert((byte)serialColors.GetType().GetProperty("Prefix")!.GetValue(serialColors)! == 0xE0
        && (byte)serialColors.GetType().GetProperty("Digits")!.GetValue(serialColors)! == 0x1C
        && (byte)serialColors.GetType().GetProperty("Suffix")!.GetValue(serialColors)! == 0x03,
        "Chosen callsign colors were not forwarded to the terminal connection.");
    viewModel.MainPinnedFrequencies.Remove(colorPinned);
    var colorStore = typeof(MainViewModel).GetField("_callsignSerialSettingsStore", PrivateInstance)!.GetValue(viewModel)!;
    var savedColors = colorStore.GetType().GetMethod("Load")!.Invoke(colorStore, null)!;
    Assert((byte)savedColors.GetType().GetProperty("PrefixColor")!.GetValue(savedColors)! == 0xE0
        && (byte)savedColors.GetType().GetProperty("DigitsColor")!.GetValue(savedColors)! == 0x1C
        && (byte)savedColors.GetType().GetProperty("SuffixColor")!.GetValue(savedColors)! == 0x03
        && (byte)savedColors.GetType().GetProperty("FrequencyColor")!.GetValue(savedColors)! == 0xE0
        && (byte)savedColors.GetType().GetProperty("TuneColor")!.GetValue(savedColors)! == 0x1F
        && (byte)savedColors.GetType().GetProperty("TuneFrequencyColor")!.GetValue(savedColors)! == 0x1C,
        "Chosen callsign colors were not saved.");
    var restoredColorModel = CreateModelWithCallsignStore(colorStore);
    try
    {
        Assert(restoredColorModel.PrefixColor.Value == 0xE0 && restoredColorModel.DigitsColor.Value == 0x1C
            && restoredColorModel.SuffixColor.Value == 0x03 && restoredColorModel.FrequencyColor.Value == 0xE0
            && restoredColorModel.TuneColor.Value == 0x1F && restoredColorModel.TuneFrequencyColor.Value == 0x1C,
            "Saved display colors were not restored.");
    }
    finally { restoredColorModel.Dispose(); }
    viewModel.PrefixColor = viewModel.CallsignColors[0];
    viewModel.DigitsColor = viewModel.CallsignColors[0];
    viewModel.SuffixColor = viewModel.CallsignColors[0];
    viewModel.FrequencyColor = viewModel.FrequencyColorOptions[0];
    viewModel.TuneColor = viewModel.CallsignColors[0];
    viewModel.TuneFrequencyColor = viewModel.FrequencyColorOptions[0];
    var colorSettingsPath = (string)colorStore.GetType().GetField("_path", PrivateInstance)!.GetValue(colorStore)!;
    File.Delete(colorSettingsPath);
    Directory.Delete(Path.GetDirectoryName(colorSettingsPath)!);
    Console.WriteLine("Display color settings checks passed.");
    if (args.Contains("--display-colors-only")) return;
    var pinnedFrequency = new PinnedFrequencyViewModel(7_100_000, '2', "USB", () => { }, _ => { }, "K1ABC");
    Assert(!pinnedFrequency.IsCallSignDisplayVisible, "An unselected pinned callsign should be hidden.");
    pinnedFrequency.IsSelected = true;
    Assert(pinnedFrequency.IsCallSignDisplayVisible, "A selected pinned callsign should be shown.");
    pinnedFrequency.CallSign = " ";
    Assert(!pinnedFrequency.IsCallSignDisplayVisible, "A blank pinned callsign should be hidden.");
    pinnedFrequency.CallSign = "K1ABC";
    Assert(pinnedFrequency.IsCallSignDisplayVisible, "Editing the selected pinned callsign did not show it.");
    pinnedFrequency.IsSelected = false;
    Assert(!pinnedFrequency.IsCallSignDisplayVisible, "Deselecting a pinned frequency did not hide its callsign.");

    var mainCallsign = new PinnedFrequencyViewModel(7_100_000, '2', "USB", () => { }, _ => { }, "K1ABC");
    var subCallsign = new PinnedFrequencyViewModel(7_200_000, '2', "USB", () => { }, _ => { }, "SP1XYZ");
    var updateDisplayFrequency = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
    updateDisplayFrequency.Invoke(viewModel, new object[] { 0, 7_100_000 });
    updateDisplayFrequency.Invoke(viewModel, new object[] { 1, 7_200_000 });
    viewModel.IsConnected = true;
    viewModel.MainPinnedFrequencies.Add(mainCallsign);
    viewModel.SubPinnedFrequencies.Add(subCallsign);
    var serial = typeof(MainViewModel).GetField("_callsignSerial", PrivateInstance)!.GetValue(viewModel)!;
    var serialCallsign = serial.GetType().GetField("_callsign", PrivateInstance)!;
    var serialFrequency = serial.GetType().GetField("_frequencyHz", PrivateInstance)!;
    var selectPinned = typeof(MainViewModel).GetMethod("UpdatePinnedFrequencySelection", PrivateInstance)!;
    viewModel.TransmitVfo = 0;
    selectPinned.Invoke(viewModel, new object?[] { viewModel.MainPinnedFrequencies, 7_100_000, '2' });
    Assert((string?)serialCallsign.GetValue(serial) == "K1ABC", "Selected MAIN callsign was not forwarded.");
    Assert((int?)serialFrequency.GetValue(serial) == 7_100_000, "Selected MAIN frequency was not forwarded.");
    subCallsign.CallSign = "SP2XYZ";
    Assert((string?)serialCallsign.GetValue(serial) == "K1ABC", "SUB callsign affected the MAIN display.");
    mainCallsign.CallSign = "K2ABC";
    Assert((string?)serialCallsign.GetValue(serial) == "K2ABC", "Edited MAIN callsign was not forwarded.");
    mainCallsign.CallSign = "";
    Assert((string?)serialCallsign.GetValue(serial) == "40M" && (int?)serialFrequency.GetValue(serial) == 7_100_000,
        "A blank callsign did not show TUNE at the current MAIN frequency.");
    selectPinned.Invoke(viewModel, new object?[] { viewModel.MainPinnedFrequencies, 7_200_000, '2' });
    Assert((string?)serialCallsign.GetValue(serial) == "40M" && (int?)serialFrequency.GetValue(serial) == 7_100_000,
        "Deselecting a callsign did not restore the current TRX frequency.");
    mainCallsign.CallSign = "K1ABC";
    selectPinned.Invoke(viewModel, new object?[] { viewModel.MainPinnedFrequencies, 7_100_000, '2' });
    viewModel.MainPinnedFrequencies.Remove(mainCallsign);
    Assert((string?)serialCallsign.GetValue(serial) == "40M" && (int?)serialFrequency.GetValue(serial) == 7_100_000,
        "Removing the selected MAIN frequency did not restore TUNE.");
    viewModel.MainPinnedFrequencies.Clear();
    viewModel.SubPinnedFrequencies.Clear();
    updateDisplayFrequency.Invoke(viewModel, new object[] { 0, 7_101_500 });
    Assert((int?)serialFrequency.GetValue(serial) == 7_101_500, "TUNE did not follow radio frequency updates.");
    viewModel.TransmitVfo = 1;
    Assert((int?)serialFrequency.GetValue(serial) == 7_200_000, "TUNE did not follow the TRX side.");
    viewModel.IsConnected = false;
    var serialFrequencyText = serial.GetType().GetField("_frequencyText", PrivateInstance)!;
    Assert((string?)serialCallsign.GetValue(serial) == "--" && serialFrequency.GetValue(serial) is null
        && (string?)serialFrequencyText.GetValue(serial) == "-- MHz",
        "Disconnected TUNE displayed a stale frequency.");

    var integrationRoot = Path.Combine(Path.GetTempPath(), "FTX1Control-adif-check-" + Guid.NewGuid().ToString("N"));
    var integrationPath = Path.Combine(integrationRoot, "log4om.json");
    var integrationStore = Activator.CreateInstance(
        typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.Log4OmSettingsStore")!, integrationPath)!;
    var integrationModel = CreateIsolatedModel(
        Activator.CreateInstance(typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.CatLogSettingsStore")!,
            Path.Combine(integrationRoot, "cat.txt"))!,
        Activator.CreateInstance(typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.HfPowerWarningSettingsStore")!,
            Path.Combine(integrationRoot, "warning.txt"))!, integrationStore);
    try
    {
        using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
        var udpPort = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        reservation.Dispose();
        integrationModel.Log4OmReceivePort = udpPort.ToString();
        integrationModel.Log4OmReceiveEnabled = true;
        integrationModel.SaveLog4OmSettingsCommand.Execute(null);
        Assert(!integrationModel.HasLog4OmReceiverError, "ADIF integration listener did not start.");
        integrationModel.TransmitVfo = 0;
        var integrationSerial = typeof(MainViewModel).GetField("_callsignSerial", PrivateInstance)!.GetValue(integrationModel)!;
        var integrationCallsign = integrationSerial.GetType().GetField("_callsign", PrivateInstance)!;
        var integrationText = integrationSerial.GetType().GetField("_frequencyText", PrivateInstance)!;
        var receivedNotifications = new List<string>();
        integrationModel.Log4OmMessageReceived += receivedNotifications.Add;
        using var sender = new UdpClient();
        void SendAdif(string call)
        {
            var bytes = Encoding.ASCII.GetBytes($"<CALL:5>{call}<BAND:3>20m<MODE:3>FT8<EOR>");
            sender.Send(bytes, bytes.Length, new IPEndPoint(IPAddress.Loopback, udpPort));
        }
        void PumpUntil(Func<bool> condition)
        {
            var stopwatch = Stopwatch.StartNew();
            while (!condition() && stopwatch.Elapsed < TimeSpan.FromSeconds(5))
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
            Assert(condition(), "The ADIF message did not reach the display through the UI dispatcher.");
        }
        void PumpFor(int milliseconds)
        {
            var stopwatch = Stopwatch.StartNew();
            while (stopwatch.ElapsedMilliseconds < milliseconds)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
        }
        Assert(integrationModel.Log4OmDisplayTimeout == "10", "The default timeout is not 10 seconds.");
        var invalidAdif = Encoding.ASCII.GetBytes("<CALL:2>K1<EOR>");
        sender.Send(invalidAdif, invalidAdif.Length, new IPEndPoint(IPAddress.Loopback, udpPort));
        PumpFor(200);
        Assert(receivedNotifications.Count == 0, "Invalid ADIF generated a reception notification.");
        SendAdif("K1ABC");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "K1ABC");
        Assert(receivedNotifications.SequenceEqual(new[] { "K1ABC" }),
            "The received callsign was not reported for the toast.");
        Assert((string?)integrationText.GetValue(integrationSerial) == "20m FT8",
            "The ADIF BAND/MODE did not reach the display.");
        var defaultTimeout = Stopwatch.StartNew();
        PumpFor(8500);
        Assert((string?)integrationCallsign.GetValue(integrationSerial) == "K1ABC",
            "The default timeout cleared ADIF too early.");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "--");
        Assert(defaultTimeout.Elapsed >= TimeSpan.FromSeconds(9.8)
            && defaultTimeout.Elapsed < TimeSpan.FromSeconds(12)
            && (string?)integrationText.GetValue(integrationSerial) == "-- MHz",
            "The default timeout did not restore TUNE after 10 seconds.");

        integrationModel.Log4OmDisplayTimeout = "1";
        integrationModel.SaveLog4OmSettingsCommand.Execute(null);
        SendAdif("K1ABC");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "K1ABC");
        PumpFor(600);
        SendAdif("K2ABC");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "K2ABC");
        PumpFor(600);
        Assert((string?)integrationCallsign.GetValue(integrationSerial) == "K2ABC",
            "A new ADIF message did not restart the timeout.");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "--");

        SendAdif("K1ABC");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "K1ABC");
        PumpFor(600);
        var previousNotificationCount = receivedNotifications.Count;
        SendAdif("K1ABC");
        PumpUntil(() => receivedNotifications.Count == previousNotificationCount + 1);
        Assert(receivedNotifications[^1] == "K1ABC", "A repeated message did not produce another notification.");
        PumpFor(600);
        Assert((string?)integrationCallsign.GetValue(integrationSerial) == "K1ABC",
            "A repeated ADIF message did not restart the timeout.");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "--");

        integrationModel.Log4OmDisplayTimeout = "3";
        integrationModel.SaveLog4OmSettingsCommand.Execute(null);
        SendAdif("K1ABC");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "K1ABC");
        var changedTimeout = Stopwatch.StartNew();
        PumpFor(600);
        integrationModel.Log4OmDisplayTimeout = "1";
        integrationModel.SaveLog4OmSettingsCommand.Execute(null);
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "--");
        Assert(changedTimeout.Elapsed >= TimeSpan.FromSeconds(0.9)
            && changedTimeout.Elapsed < TimeSpan.FromSeconds(1.8),
            "Changing the timeout did not use the message's original arrival time.");

        integrationModel.Log4OmDisplayTimeout = "3";
        integrationModel.SaveLog4OmSettingsCommand.Execute(null);
        SendAdif("K1ABC");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "K1ABC");
        PumpFor(1100);
        integrationModel.Log4OmDisplayTimeout = "1";
        integrationModel.SaveLog4OmSettingsCommand.Execute(null);
        Assert((string?)integrationCallsign.GetValue(integrationSerial) == "--",
            "Shortening the timeout below the elapsed time did not restore TUNE immediately.");

        SendAdif("K1ABC");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "K1ABC");
        var pinned = new PinnedFrequencyViewModel(7_100_000, '2', "USB", () => { }, _ => { }, "SP1XYZ")
            { IsSelected = true };
        integrationModel.MainPinnedFrequencies.Add(pinned);
        previousNotificationCount = receivedNotifications.Count;
        SendAdif("K2ABC");
        PumpUntil(() => receivedNotifications.Count == previousNotificationCount + 1);
        Assert(receivedNotifications[^1] == "K2ABC", "Reception while pinned did not produce a notification.");
        PumpFor(1300);
        Assert((string?)integrationCallsign.GetValue(integrationSerial) == "SP1XYZ",
            "A UDP message or timeout displaced the pinned TRX station.");
        pinned.IsSelected = false;
        Assert((string?)integrationCallsign.GetValue(integrationSerial) == "--",
            "An ignored UDP message reappeared after the pinned station was deselected.");
        SendAdif("K3ABC");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "K3ABC");
        PumpUntil(() => (string?)integrationCallsign.GetValue(integrationSerial) == "--");
    }
    finally
    {
        integrationModel.Dispose();
        File.Delete(integrationPath);
        if (Directory.Exists(integrationRoot)) Directory.Delete(integrationRoot);
    }

    var volumeViewModel = CreateModel(Path.Combine(
        Path.GetTempPath(), "FTX1Control-volume-icon-tests", Guid.NewGuid().ToString("N"), "settings.txt"));
    try
    {
        Assert(volumeViewModel.IsMainVolumeMutedIconVisible && !volumeViewModel.IsMainVolumeMaxIconVisible,
            "Zero MAIN volume did not select the muted icon.");
        volumeViewModel.MainVolumeLevel = 1;
        Assert(volumeViewModel.IsMainVolumeMaxIconVisible && !volumeViewModel.IsMainVolumeMutedIconVisible,
            "Non-zero MAIN volume did not select the maximum icon.");
        volumeViewModel.MainVolumeLevel = 255;
        Assert(volumeViewModel.IsMainVolumeMaxIconVisible && !volumeViewModel.IsMainVolumeMutedIconVisible,
            "Maximum MAIN volume did not select the maximum icon.");
        volumeViewModel.SubVolumeLevel = 255;
        Assert(volumeViewModel.IsSubVolumeMaxIconVisible && !volumeViewModel.IsSubVolumeMutedIconVisible,
            "Non-zero SUB volume did not select the maximum icon.");
        volumeViewModel.SubVolumeLevel = 0;
        Assert(volumeViewModel.IsSubVolumeMutedIconVisible && !volumeViewModel.IsSubVolumeMaxIconVisible,
            "Zero SUB volume did not select the muted icon.");
    }
    finally
    {
        volumeViewModel.Dispose();
    }

    var connectionIndicatorChanges = 0;
    viewModel.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName == nameof(MainViewModel.ConnectionIndicatorBrush)) connectionIndicatorChanges++;
    };
    Assert(((ISolidColorBrush)viewModel.ConnectionIndicatorBrush).Color == Color.FromRgb(239, 83, 80),
        "The disconnected indicator is not red.");
    if (viewModel.StatusMessage == "Nie wykryto portu CAT Silicon Labs typu Enhanced ani Standard.")
    {
        Assert(((ISolidColorBrush)viewModel.StatusMessageBrush).Color == Color.FromRgb(231, 76, 60),
            "The missing port message is not red.");
    }

    var statusError = typeof(MainViewModel).GetMethod("SetStatusError", PrivateInstance)!;
    var brushChanges = 0;
    viewModel.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName == nameof(MainViewModel.StatusMessageBrush)) brushChanges++;
    };
    viewModel.StatusMessage = "Test status";
    statusError.Invoke(viewModel, new object[] { "Test status" });
    Assert(((ISolidColorBrush)viewModel.StatusMessageBrush).Color == Color.FromRgb(231, 76, 60),
        "An error with unchanged text is not red.");
    Assert(brushChanges >= 1, "Changing status severity did not notify the UI.");
    statusError.Invoke(viewModel, new object[] { "Nie wykryto portu CAT Silicon Labs typu Enhanced ani Standard." });
    LanguageService.SetLanguage(1, savePreference: false);
    Assert(viewModel.StatusMessage.StartsWith("No Silicon Labs", StringComparison.Ordinal)
        && ((ISolidColorBrush)viewModel.StatusMessageBrush).Color == Color.FromRgb(231, 76, 60),
        "The translated missing port message is not red.");
    var identificationError = new UnsupportedRadioException("ID1234").Message;
    Assert(LanguageService.TranslateStatus(identificationError) ==
        "Incorrect radio identification: ID1234; Expected ID0840.",
        "The identification error was not translated.");
    var pendingTimeoutModel = CreateIsolatedModel();
    try
    {
        LanguageService.SetLanguage(0, savePreference: false);
        pendingTimeoutModel.StatusMessage = "Informacja";
        typeof(MainViewModel).GetField("_catOperationsCancellation", PrivateInstance)!
            .SetValue(pendingTimeoutModel, new CancellationTokenSource());
        pendingTimeoutModel.IsConnected = true;
        var semaphore = (SemaphoreSlim)typeof(MainViewModel).GetField("_catOperation", PrivateInstance)!.GetValue(pendingTimeoutModel)!;
        await semaphore.WaitAsync();
        var pendingDisconnect = (Task)typeof(MainViewModel).GetMethod("DisconnectAfterTimeoutAsync", PrivateInstance)!
            .Invoke(pendingTimeoutModel, new object[] { new TimeoutException("Test timeout") })!;
        try
        {
            Assert(pendingTimeoutModel.CanDismissStatusError && !pendingDisconnect.IsCompleted,
                "Timeout error did not appear during disconnect.");
            pendingTimeoutModel.DismissStatusError();
            Assert(pendingTimeoutModel.StatusMessage == "Informacja" && !pendingTimeoutModel.CanDismissStatusError,
                "Dismissing the timeout did not preserve the underlying informational status.");
            Assert(typeof(MainViewModel).GetField("_catTimeoutMessage", PrivateInstance)!.GetValue(pendingTimeoutModel) is string,
                "Dismissing the timeout cleared the disconnect's failure state.");
        }
        finally
        {
            semaphore.Release();
        }
        await pendingDisconnect.WaitAsync(TimeSpan.FromSeconds(3));
        Assert(!pendingTimeoutModel.IsConnected && pendingTimeoutModel.ConnectionStatus == "BŁĄD POŁĄCZENIA"
            && pendingTimeoutModel.StatusMessage == "Informacja",
            "Dismissing a timeout changed the disconnect result or made the error reappear.");
        typeof(MainViewModel).GetMethod("SetCatTimeoutMessage", PrivateInstance)!
            .Invoke(pendingTimeoutModel, new object?[] { "Nowy błąd zamykania portu" });
        Assert(pendingTimeoutModel.CanDismissStatusError && pendingTimeoutModel.StatusMessage == "Nowy błąd zamykania portu",
            "A new timeout error did not reappear after dismissal.");
    }
    finally
    {
        pendingTimeoutModel.Dispose();
    }
    LanguageService.SetLanguage(1, savePreference: false);
    viewModel.StatusMessage = "Wybierz wykryty port COM Silicon Labs.";
    Assert(((ISolidColorBrush)viewModel.StatusMessageBrush).Color == Color.FromRgb(195, 206, 202),
        "An informational message did not restore the normal color.");
    LanguageService.SetLanguage(0, savePreference: false);
    var applyAutoInformation = typeof(MainViewModel).GetMethod("ApplyAutoInformation", PrivateInstance)!;
    applyAutoInformation.Invoke(viewModel, new object[] { "RL003" });
    Assert(viewModel.DigitalNoiseReductionLevel == 3, "The RL0 DNR frame was not applied.");
    viewModel.StatusMessage = "Test status";
    applyAutoInformation.Invoke(viewModel, new object[] { "RL103" });
    applyAutoInformation.Invoke(viewModel, new object[] { "RL100" });
    Assert(viewModel.DigitalNoiseReductionLevel == 3 && viewModel.StatusMessage == "Test status"
        && ((ISolidColorBrush)viewModel.StatusMessageBrush).Color == Color.FromRgb(195, 206, 202),
        "An RL1 Auto Information frame was treated as a malformed RL0 DNR frame.");
    typeof(MainViewModel).GetField("_catOperationsCancellation", PrivateInstance)!
        .SetValue(viewModel, new CancellationTokenSource());
    viewModel.IsConnected = true;
    Assert(((ISolidColorBrush)viewModel.ConnectionIndicatorBrush).Color == Color.FromRgb(182, 214, 108)
        && connectionIndicatorChanges == 1, "The connected indicator did not turn green.");
    var run = typeof(MainViewModel).GetMethods(PrivateInstance)
        .Single(method => method.Name == "RunCatAsync" && !method.IsGenericMethod);

    var rejected = (Task)run.Invoke(viewModel, new object[]
    {
        (Action)(() => throw new InvalidDataException("Rejected")),
        CancellationToken.None
    })!;
    try { await rejected; throw new Exception("Invalid response did not fail."); }
    catch (InvalidDataException) { }
    Assert(viewModel.IsConnected, "A non-timeout error disconnected the radio.");

    var timedOut = (Task)run.Invoke(viewModel, new object[]
    {
        (Action)(() => throw new TimeoutException("Test timeout")),
        CancellationToken.None
    })!;
    try { await timedOut; throw new Exception("Timeout was not propagated."); }
    catch (TimeoutException) { }

    var disconnect = (Task?)typeof(MainViewModel).GetField("_disconnectTask", PrivateInstance)!.GetValue(viewModel);
    Assert(disconnect is not null, "Timeout did not start disconnecting.");
    await disconnect!.WaitAsync(TimeSpan.FromSeconds(3));
    Assert(!viewModel.IsConnected && !viewModel.IsConnecting, "Timeout did not finish disconnecting.");
    Assert(((ISolidColorBrush)viewModel.ConnectionIndicatorBrush).Color == Color.FromRgb(239, 83, 80)
        && connectionIndicatorChanges == 2, "The disconnected indicator did not turn red.");
    Assert(viewModel.ConnectionStatus == "BŁĄD POŁĄCZENIA", "Connection error status is missing.");
    Assert(viewModel.StatusMessage.Contains("Test timeout", StringComparison.Ordinal), "Timeout details are missing.");
    Assert(((ISolidColorBrush)viewModel.StatusMessageBrush).Color == Color.FromRgb(231, 76, 60), "Timeout status is not red.");

    viewModel.StatusMessage = "A later status";
    Assert(viewModel.StatusMessage.Contains("Test timeout", StringComparison.Ordinal), "A later status hid the timeout.");
    LanguageService.SetLanguage(1, savePreference: false);
    Assert(viewModel.StatusMessage.StartsWith("Lost connection to the radio:", StringComparison.Ordinal), "Timeout was not localized.");

    typeof(MainViewModel).GetMethod("SetCatTimeoutMessage", PrivateInstance)!.Invoke(viewModel, new object?[] { null });
    Assert(((ISolidColorBrush)viewModel.StatusMessageBrush).Color == Color.FromRgb(195, 206, 202), "Normal status color was not restored.");

    LanguageService.SetLanguage(0, savePreference: false);
    typeof(MainViewModel).GetField("_disconnectTask", PrivateInstance)!.SetValue(viewModel, null);
    typeof(MainViewModel).GetField("_catOperationsCancellation", PrivateInstance)!
        .SetValue(viewModel, new CancellationTokenSource());
    typeof(MainViewModel).GetField("_transmitMeterPollingCancellation", PrivateInstance)!
        .SetValue(viewModel, new CancellationTokenSource());
    viewModel.IsConnected = true;
    var startPolling = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task PollWithTimeout()
    {
        await startPolling.Task;
        var operation = (Task)run.Invoke(viewModel, new object[]
        {
            (Action)(() => throw new TimeoutException("Polling timeout")),
            CancellationToken.None
        })!;
        try { await operation; }
        catch (TimeoutException) { }
    }

    var polling = PollWithTimeout();
    typeof(MainViewModel).GetField("_transmitMeterPollingTask", PrivateInstance)!.SetValue(viewModel, polling);
    startPolling.SetResult(true);
    await polling.WaitAsync(TimeSpan.FromSeconds(3));
    var pollingDisconnect = (Task)typeof(MainViewModel).GetField("_disconnectTask", PrivateInstance)!.GetValue(viewModel)!;
    await pollingDisconnect.WaitAsync(TimeSpan.FromSeconds(3));
    Assert(!viewModel.IsConnected && viewModel.StatusMessage.Contains("Polling timeout", StringComparison.Ordinal),
        "A polling timeout did not disconnect cleanly.");

    typeof(MainViewModel).GetMethod("SetCatTimeoutMessage", PrivateInstance)!.Invoke(viewModel, new object?[] { null });
    typeof(MainViewModel).GetField("_disconnectTask", PrivateInstance)!.SetValue(viewModel, null);
    typeof(MainViewModel).GetField("_catOperationsCancellation", PrivateInstance)!
        .SetValue(viewModel, new CancellationTokenSource());
    viewModel.IsConnected = true;
    using var started = new ManualResetEventSlim();
    using var finish = new ManualResetEventSlim();
    var pending = (Task)run.Invoke(viewModel, new object[]
    {
        (Action)(() =>
        {
            started.Set();
            finish.Wait();
            throw new TimeoutException("Disconnect timeout");
        }),
        CancellationToken.None
    })!;
    Assert(started.Wait(TimeSpan.FromSeconds(3)), "The request did not start.");
    var manualDisconnect = (Task)typeof(MainViewModel).GetMethod("ToggleConnectionAsync", PrivateInstance)!
        .Invoke(viewModel, null)!;
    Assert(viewModel.IsConnecting && viewModel.ConnectButtonText == "Rozłączanie...",
        "The disconnecting state was not displayed.");
    finish.Set();
    try { await pending; }
    catch (TimeoutException) { }
    await manualDisconnect.WaitAsync(TimeSpan.FromSeconds(3));
    Assert(!viewModel.IsConnected && viewModel.StatusMessage.Contains("Disconnect timeout", StringComparison.Ordinal),
        "A timeout during manual disconnect was lost.");
}
finally
{
    viewModel.Dispose();
    LanguageService.SetLanguage(wasEnglish ? 1 : 0, savePreference: false);
}

Console.WriteLine("Connection timeout UI checks passed.");

{
    var powerModel = CreateModel(Path.Combine(
        Path.GetTempPath(), "FTX1Control-power-check-" + Guid.NewGuid().ToString("N"), "settings.txt"));
    try
    {
        var closeRequests = 0;
        powerModel.CloseRequested += () => closeRequests++;
        Assert(!powerModel.CanPowerOffRadio && !powerModel.PowerOffRadioCommand.CanExecute(null),
            "Power-off should be disabled while disconnected.");
        powerModel.IsConnected = true;
        Assert(powerModel.CanPowerOffRadio && powerModel.PowerOffRadioCommand.CanExecute(null),
            "Power-off should be enabled while connected.");
        powerModel.IsConnecting = true;
        Assert(!powerModel.CanPowerOffRadio && !powerModel.PowerOffRadioCommand.CanExecute(null),
            "Power-off should be disabled while a connection transition is in progress.");
        powerModel.IsConnecting = false;
        typeof(MainViewModel).GetField("_catOperationsCancellation", PrivateInstance)!
            .SetValue(powerModel, new CancellationTokenSource());
        await powerModel.PowerOffRadioCommand.ExecuteAsync(null);
        Assert(!powerModel.IsConnected && !powerModel.CanPowerOffRadio
            && powerModel.ConnectionStatus == "NIEPOŁĄCZONY"
            && powerModel.StatusMessage.Contains("Nie udało się wyłączyć FTX-1:", StringComparison.Ordinal)
            && closeRequests == 0
            && ((ISolidColorBrush)powerModel.StatusMessageBrush).Color == Color.FromRgb(231, 76, 60),
            "A power-off write failure should disconnect and report an error.");
    }
    finally
    {
        powerModel.Dispose();
    }
}

Console.WriteLine("Power-off UI checks passed.");

var closeSettingRoot = Path.Combine(Path.GetTempPath(), "FTX1Control-close-setting-" + Guid.NewGuid().ToString("N"));
var closeSettingPath = Path.Combine(closeSettingRoot, "close.txt");
var closeModels = new List<MainViewModel>();
MainViewModel CreateCloseModel(string settingPath)
{
    var assembly = typeof(MainViewModel).Assembly;
    var cat = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.CatLogSettingsStore")!,
        Path.Combine(closeSettingRoot, "cat.txt"))!;
    var warning = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.HfPowerWarningSettingsStore")!,
        Path.Combine(closeSettingRoot, "warning.txt"))!;
    var log4Om = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.Log4OmSettingsStore")!,
        Path.Combine(closeSettingRoot, "log4om.json"))!;
    var close = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.CloseAfterPowerOffSettingsStore")!,
        settingPath)!;
    var model = CreateIsolatedModel(cat, warning, log4Om, close);
    closeModels.Add(model);
    return model;
}

try
{
    var closeModel = CreateCloseModel(closeSettingPath);
    Assert(closeModel.CloseAfterPowerOff && !closeModel.HasCloseAfterPowerOffSettingsError,
        "Closing after power-off should be enabled by default.");
    closeModel.CloseAfterPowerOff = false;
    Assert(!CreateCloseModel(closeSettingPath).CloseAfterPowerOff,
        "The disabled close-after-power-off setting was not restored.");
    var closeRequests = 0;
    closeModel.CloseRequested += () => closeRequests++;
    closeModel.IsConnected = true;
    var disconnectField = typeof(MainViewModel).GetField("_disconnectTask", PrivateInstance)!;
    disconnectField.SetValue(closeModel, Task.FromResult(true));
    await closeModel.PowerOffRadioCommand.ExecuteAsync(null);
    Assert(closeRequests == 0, "A successful power-off closed the application with the setting disabled.");

    closeModel.CloseAfterPowerOff = true;
    Assert(CreateCloseModel(closeSettingPath).CloseAfterPowerOff,
        "The enabled close-after-power-off setting was not restored.");
    disconnectField.SetValue(closeModel, Task.FromResult(false));
    await closeModel.PowerOffRadioCommand.ExecuteAsync(null);
    Assert(closeRequests == 0, "An unsuccessful power-off requested closing the application.");
    disconnectField.SetValue(closeModel, Task.FromResult(true));
    await closeModel.PowerOffRadioCommand.ExecuteAsync(null);
    Assert(closeRequests == 1, "A successful power-off did not request closing the application.");

    File.WriteAllText(closeSettingPath, "invalid");
    Assert(CreateCloseModel(closeSettingPath).HasCloseAfterPowerOffSettingsError,
        "An invalid close-after-power-off setting was not reported.");
    var inaccessible = CreateCloseModel(closeSettingRoot);
    inaccessible.CloseAfterPowerOff = false;
    Assert(inaccessible.HasCloseAfterPowerOffSettingsError,
        "Failure to save the close-after-power-off setting was not reported.");
}
finally
{
    foreach (var model in closeModels) model.Dispose();
    if (Directory.Exists(closeSettingRoot)) Directory.Delete(closeSettingRoot, recursive: true);
}

Console.WriteLine("Close-after-power-off checks passed.");

var warningTestRoot = Path.Combine(Path.GetTempPath(), "FTX1Control-warning-check-" + Guid.NewGuid().ToString("N"));
var warningPath = Path.Combine(warningTestRoot, "warning.txt");
var warningModels = new List<MainViewModel>();
MainViewModel CreateWarningModel(string? settingsPath = null)
{
    var assembly = typeof(MainViewModel).Assembly;
    var logStore = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.CatLogSettingsStore")!,
        Path.Combine(warningTestRoot, "log.txt"))!;
    var warningStore = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.HfPowerWarningSettingsStore")!,
        settingsPath ?? warningPath)!;
    var model = CreateIsolatedModel(logStore, warningStore);
    warningModels.Add(model);
    return model;
}

try
{
    {
        var warningModel = CreateWarningModel();
        Assert(warningModel.HfPowerWarningLimit == 25, "The default HF warning limit is incorrect.");
        Assert(warningModel.RfPowerBarValue == 0, "The power bar should be empty without a radio reading.");
        var barNotifications = 0;
        warningModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.RfPowerBarValue)) barNotifications++;
        };
        var updateFrequency = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
        var updateMode = typeof(MainViewModel).GetMethod("UpdateMode", PrivateInstance)!;
        var applyPower = typeof(MainViewModel).GetMethod("ApplyRfPowerFromRadio", PrivateInstance)!;
        updateFrequency.Invoke(warningModel, new object[] { 0, 30_000_000 });
        updateMode.Invoke(warningModel, new object[] { 0, 'C', "DATA-U" });
        warningModel.TransmitVfo = 0;
        var warningLimits = (Dictionary<int, int>)typeof(MainViewModel)
            .GetField("_rfPowerLimits", PrivateInstance)!.GetValue(warningModel)!;
        warningLimits[5] = 100;
        Assert(warningModel.MaximumRfPower == 100, "30 MHz was not recognized as the HF power context.");
        applyPower.Invoke(warningModel, new object[] { 25 });
        Assert(warningModel.RfPowerBarValue == 0, "The power bar should be empty while disconnected.");
        warningModel.IsConnected = true;
        Assert(warningModel.RfPowerBarValue == 25 && barNotifications > 0,
            "The power bar did not update from the radio reading.");
        applyPower.Invoke(warningModel, new object[] { 100 });
        Assert(warningModel.RfPowerBarValue == 100, "The power bar did not reach its 100 W maximum.");
        warningLimits[5] = 30;
        var refreshPower = typeof(MainViewModel).GetMethod("RefreshRfPowerControls", PrivateInstance)!;
        refreshPower.Invoke(warningModel, null);
        applyPower.Invoke(warningModel, new object[] { 15 });
        Assert(warningModel.MaximumRfPower == 30 && warningModel.RfPowerBarValue == 15,
            "The power bar did not use the band limit for half scale.");
        applyPower.Invoke(warningModel, new object[] { 30 });
        Assert(warningModel.RfPowerBarValue == warningModel.MaximumRfPower,
            "The power bar was not full at the band limit.");
        warningLimits.Clear();
        refreshPower.Invoke(warningModel, null);
        Assert(warningModel.RfPowerBarValue == 0, "The power bar should be empty when the band limit is unknown.");
        applyPower.Invoke(warningModel, new object[] { 25 });
        Assert(!warningModel.IsRfPowerWarning, "Power equal to the limit triggered a warning.");
        Assert(warningModel.RfPowerOverLimitReading == string.Empty, "Equal power reported an excess.");
        applyPower.Invoke(warningModel, new object[] { 26 });
        Assert(warningModel.IsRfPowerWarning && warningModel.RfPowerOverLimitReading == "+1 W",
            "DATA-U at 30 MHz did not report the power above the limit.");
        var warningNotifications = 0;
        var excessNotifications = 0;
        warningModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.IsRfPowerWarning)) warningNotifications++;
            if (e.PropertyName == nameof(MainViewModel.RfPowerOverLimitReading)) excessNotifications++;
        };
        applyPower.Invoke(warningModel, new object[] { 30 });
        Assert(warningModel.RfPowerOverLimitReading == "+5 W" && excessNotifications > 0,
            "A new radio reading did not update the power excess.");
        applyPower.Invoke(warningModel, new object[] { 26 });
        excessNotifications = 0;
        updateMode.Invoke(warningModel, new object[] { 0, '2', "USB" });
        Assert(!warningModel.IsRfPowerWarning && warningNotifications > 0,
            "Changing mode within the same RF power context did not clear the warning.");
        updateMode.Invoke(warningModel, new object[] { 0, 'C', "DATA-U" });
        updateFrequency.Invoke(warningModel, new object[] { 0, 30_000_001 });
        Assert(!warningModel.IsRfPowerWarning, "A frequency above 30 MHz triggered the warning.");
        updateFrequency.Invoke(warningModel, new object[] { 1, 7_100_000 });
        updateMode.Invoke(warningModel, new object[] { 1, 'C', "DATA-U" });
        warningModel.TransmitVfo = 1;
        Assert(warningModel.IsRfPowerWarning, "The SUB TRX VFO did not trigger the warning.");
        warningModel.HfPowerWarningLimit = 26;
        Assert(!warningModel.IsRfPowerWarning && warningModel.RfPowerOverLimitReading == string.Empty
            && excessNotifications > 0 && File.ReadAllText(warningPath) == "26",
            "Changing the limit did not update and save the warning.");
        warningModel.HfPowerWarningLimit = 5;
        Assert(warningModel.IsRfPowerWarning && warningModel.RfPowerOverLimitReading == "+21 W",
            "The minimum limit did not update the power excess.");
        warningModel.HfPowerWarningLimit = 100;
        Assert(!warningModel.IsRfPowerWarning, "The maximum limit did not clear the warning.");
        warningModel.HfPowerWarningLimit = 5;
        warningModel.IsConnected = false;
        Assert(!warningModel.IsRfPowerWarning, "The warning remained active after disconnecting.");
        warningModel.HfPowerWarningLimit = 100;
        typeof(MainViewModel).GetMethod("ClearRadioReadings", PrivateInstance)!.Invoke(warningModel, null);
        Assert(warningModel.RfPowerBarValue == 0, "The power bar was not cleared with the radio readings.");
    }

    {
        var meterModel = CreateWarningModel();
        var updateFrequency = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
        var updateMode = typeof(MainViewModel).GetMethod("UpdateMode", PrivateInstance)!;
        var updatePower = typeof(MainViewModel).GetMethod("UpdatePowerReading", PrivateInstance)!;
        var updateSwr = typeof(MainViewModel).GetMethod("UpdateSwrReading", PrivateInstance)!;
        var updateAlc = typeof(MainViewModel).GetMethod("UpdateAlcReading", PrivateInstance)!;
        Assert(meterModel.PowerOutputMeterValue is null && meterModel.SwrMeterValue is null
            && meterModel.AlcMeterValue is null, "Meters should not show markers before readings arrive.");
        updateFrequency.Invoke(meterModel, new object[] { 0, 14_000_000 });
        updateMode.Invoke(meterModel, new object[] { 0, 'C', "DATA-U" });
        meterModel.TransmitVfo = 0;
        var limits = (Dictionary<int, int>)typeof(MainViewModel)
            .GetField("_rfPowerLimits", PrivateInstance)!.GetValue(meterModel)!;
        limits[5] = 30;
        typeof(MainViewModel).GetMethod("ApplyRfPowerFromRadio", PrivateInstance)!.Invoke(meterModel, new object[] { 20 });
        meterModel.IsConnected = true;
        Assert(meterModel.PowerOutputMeterMaximum == 30 && meterModel.PowerOutputMeterMaximumReading == "30 W",
            "The PO scale did not use the available band power.");
        updatePower.Invoke(meterModel, new object[] { 97 });
        Assert(meterModel.PowerOutputMeterValue == 20 && meterModel.PowerOutputReading == "20 W",
            "The PO marker did not follow the calibrated power reading.");
        updateSwr.Invoke(meterModel, new object[] { 65 });
        Assert(meterModel.SwrMeterValue == 1.5
            && ((ISolidColorBrush)meterModel.SwrIndicatorBrush).Color == Color.FromRgb(233, 239, 237),
            "SWR 1.5 should remain below the orange threshold.");
        updateSwr.Invoke(meterModel, new object[] { 66 });
        Assert(meterModel.SwrMeterValue > 1.5
            && ((ISolidColorBrush)meterModel.SwrIndicatorBrush).Color == Color.FromRgb(213, 154, 66),
            "SWR above 1.5 should be orange.");
        updateSwr.Invoke(meterModel, new object[] { 113 });
        Assert(meterModel.SwrMeterValue == 2.0
            && ((ISolidColorBrush)meterModel.SwrIndicatorBrush).Color == Color.FromRgb(213, 154, 66),
            "SWR 2.0 should remain orange.");
        updateSwr.Invoke(meterModel, new object[] { 114 });
        Assert(meterModel.SwrMeterValue > 2.0
            && ((ISolidColorBrush)meterModel.SwrIndicatorBrush).Color == Color.FromRgb(229, 57, 53),
            "SWR above 2.0 should be red.");
        updateAlc.Invoke(meterModel, new object[] { 0 });
        Assert(meterModel.AlcMeterValue == 0 && meterModel.AlcReading == "0%",
            "A zero ALC reading was confused with missing data.");
        updateAlc.Invoke(meterModel, new object[] { 128 });
        Assert(meterModel.AlcMeterValue == 50 && meterModel.AlcReading == "50%",
            "The ALC marker did not follow the converted percentage.");
        typeof(MainViewModel).GetMethod("ClearTransmitMeterReadings", PrivateInstance)!.Invoke(meterModel, null);
        Assert(meterModel.PowerOutputMeterValue is null && meterModel.SwrMeterValue is null
            && meterModel.AlcMeterValue is null, "Transmit meter markers did not clear on RX.");
    }

    {
        var bandModel = CreateWarningModel();
        var updateFrequency = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
        var bandChanges = 0;
        bandModel.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(MainViewModel.TransmitAmateurBand)) bandChanges++;
        };
        updateFrequency.Invoke(bandModel, new object[] { 0, 14_000_000 });
        bandModel.TransmitVfo = 0;
        Assert(bandModel.TransmitAmateurBand == "--", "A disconnected radio displayed an amateur band.");
        bandModel.IsConnected = true;
        Assert(bandModel.TransmitAmateurBand == "20 m", "The TRX amateur band was not displayed.");
        var bands = new (int Lower, int Upper, string Name)[]
        {
            (135_700, 137_800, "2200 m"), (472_000, 479_000, "630 m"),
            (1_810_000, 2_000_000, "160 m"), (3_500_000, 3_800_000, "80 m"),
            (5_351_500, 5_366_500, "60 m"), (7_000_000, 7_200_000, "40 m"),
            (10_100_000, 10_150_000, "30 m"), (14_000_000, 14_350_000, "20 m"),
            (18_068_000, 18_168_000, "17 m"), (21_000_000, 21_450_000, "15 m"),
            (24_890_000, 24_990_000, "12 m"), (28_000_000, 29_700_000, "10 m"),
            (50_000_000, 52_000_000, "6 m"), (70_000_000, 70_500_000, "4 m"),
            (144_000_000, 146_000_000, "2 m"), (430_000_000, 440_000_000, "70 cm")
        };
        foreach (var band in bands)
        {
            updateFrequency.Invoke(bandModel, new object[] { 0, band.Lower });
            Assert(bandModel.TransmitAmateurBand == band.Name, $"Incorrect lower edge for {band.Name}.");
            updateFrequency.Invoke(bandModel, new object[] { 0, band.Upper });
            Assert(bandModel.TransmitAmateurBand == band.Name, $"Incorrect upper edge for {band.Name}.");
            updateFrequency.Invoke(bandModel, new object[] { 0, band.Upper + 1 });
            Assert(bandModel.TransmitAmateurBand == "--", $"Frequency above {band.Name} was treated as amateur band.");
        }
        Assert(bandChanges > 0, "Band changes were not reported to the UI.");
        updateFrequency.Invoke(bandModel, new object[] { 1, 7_100_000 });
        bandModel.TransmitVfo = 1;
        Assert(bandModel.TransmitAmateurBand == "40 m", "The band did not follow the TRX VFO.");
        bandModel.IsConnected = false;
        Assert(bandModel.TransmitAmateurBand == "--", "The band remained visible after disconnecting.");
    }

    {
        var tuneModel = CreateWarningModel();
        var updateFrequency = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
        var commandChanges = 0;
        tuneModel.StartAntennaTuningCommand.CanExecuteChanged += (_, _) => commandChanges++;
        tuneModel.IsConnected = true;
        Assert(!tuneModel.CanTuneAntenna && !tuneModel.StartAntennaTuningCommand.CanExecute(null),
            "Antenna tuning was enabled without a known TRX VFO.");
        tuneModel.TransmitVfo = 0;
        updateFrequency.Invoke(tuneModel, new object[] { 0, 30_000_000 });
        Assert(tuneModel.CanTuneAntenna && tuneModel.StartAntennaTuningCommand.CanExecute(null),
            "Antenna tuning was not enabled at the HF boundary.");
        var previousChanges = commandChanges;
        updateFrequency.Invoke(tuneModel, new object[] { 0, 30_000_001 });
        Assert(!tuneModel.CanTuneAntenna && !tuneModel.StartAntennaTuningCommand.CanExecute(null)
            && commandChanges > previousChanges, "Moving above HF did not disable antenna tuning.");
        updateFrequency.Invoke(tuneModel, new object[] { 1, 7_100_000 });
        Assert(!tuneModel.CanTuneAntenna, "The receive VFO enabled antenna tuning.");
        tuneModel.TransmitVfo = 1;
        Assert(tuneModel.CanTuneAntenna && tuneModel.StartAntennaTuningCommand.CanExecute(null),
            "Switching TRX to an HF VFO did not enable antenna tuning.");
        tuneModel.IsTransmitting = true;
        Assert(!tuneModel.CanTuneAntenna && !tuneModel.StartAntennaTuningCommand.CanExecute(null),
            "Antenna tuning was enabled during transmission.");
        tuneModel.IsTransmitting = false;
        Assert(tuneModel.CanTuneAntenna, "Antenna tuning did not return after transmission ended.");
        tuneModel.IsConnected = false;
        Assert(!tuneModel.CanTuneAntenna, "Antenna tuning remained enabled after disconnecting.");
    }

    {
        var amModel = CreateWarningModel();
        var updateFrequency = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
        var updateMode = typeof(MainViewModel).GetMethod("UpdateMode", PrivateInstance)!;
        updateFrequency.Invoke(amModel, new object[] { 0, 50_000_000 });
        updateMode.Invoke(amModel, new object[] { 0, '5', "AM" });
        amModel.TransmitVfo = 0;
        var limits = (Dictionary<int, int>)typeof(MainViewModel)
            .GetField("_rfPowerLimits", PrivateInstance)!.GetValue(amModel)!;
        limits[6] = 100;
        typeof(MainViewModel).GetMethod("ApplyRfPowerFromRadio", PrivateInstance)!.Invoke(amModel, new object[] { 25 });
        amModel.IsConnected = true;
        Assert(amModel.RfPowerBarValue == 0, "The power bar should be empty when the AM limit is unknown.");
        limits[10] = 25;
        typeof(MainViewModel).GetMethod("RefreshRfPowerControls", PrivateInstance)!.Invoke(amModel, null);
        Assert(amModel.MaximumRfPower == 25 && amModel.RfPowerBarValue == 25,
            "The power bar did not use the lower AM limit.");
    }

    {
        var restarted = CreateWarningModel();
        Assert(restarted.HfPowerWarningLimit == 100, "The HF warning limit was not restored.");
    }
    File.WriteAllText(warningPath, "101");
    {
        var invalid = CreateWarningModel();
        Assert(invalid.HasHfPowerWarningSettingsError && invalid.HfPowerWarningLimit == 25,
            "An invalid saved warning limit was not reported.");
    }
    {
        var inaccessible = CreateWarningModel(warningTestRoot);
        inaccessible.HfPowerWarningLimit = 30;
        Assert(inaccessible.HasHfPowerWarningSettingsError,
            "Failure to save the warning limit was not reported.");
    }
}
finally
{
    foreach (var model in warningModels) model.Dispose();
    if (Directory.Exists(warningTestRoot))
    {
        Directory.Delete(warningTestRoot, recursive: true);
    }
}

Console.WriteLine("HF power warning checks passed.");

var frequencyModel = CreateModel(isolatedSettingsPath);
try
{
    LanguageService.SetLanguage(0, savePreference: false);
    var updateFrequency = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
    typeof(MainViewModel).GetMethod("UpdateMode", PrivateInstance)!
        .Invoke(frequencyModel, new object[] { 0, '2', "USB" });
    frequencyModel.TransmitVfo = 0;
    updateFrequency.Invoke(frequencyModel, new object[] { 0, 14000000 });
    updateFrequency.Invoke(frequencyModel, new object[] { 1, 7100000 });
    var limits = (Dictionary<int, int>)typeof(MainViewModel).GetField("_rfPowerLimits", PrivateInstance)!.GetValue(frequencyModel)!;
    limits[5] = 100;
    limits[6] = 100;
    typeof(MainViewModel).GetField("_catOperationsCancellation", PrivateInstance)!
        .SetValue(frequencyModel, new CancellationTokenSource());
    frequencyModel.IsConnected = true;

    var clock = Stopwatch.StartNew();
    var readErrors = new ConcurrentQueue<(string Message, long Time)>();
    frequencyModel.PropertyChanged += (_, e) =>
    {
        if (e.PropertyName == nameof(MainViewModel.StatusMessage)
            && frequencyModel.StatusMessage.StartsWith("Nie udało się odczytać", StringComparison.Ordinal))
        {
            readErrors.Enqueue((frequencyModel.StatusMessage, clock.ElapsedMilliseconds));
        }
    };

    updateFrequency.Invoke(frequencyModel, new object[] { 0, 50000000 });
    await Task.Delay(80);
    Assert(readErrors.IsEmpty, "A frequency read started before the debounce delay.");
    var lastChange = clock.ElapsedMilliseconds;
    updateFrequency.Invoke(frequencyModel, new object[] { 1, 7100001 });
    await Task.Delay(150);
    Assert(readErrors.IsEmpty, "A second frequency change did not reset the debounce delay.");

    var deadline = Stopwatch.StartNew();
    while (readErrors.Count < 4 && deadline.Elapsed < TimeSpan.FromSeconds(3))
    {
        await Task.Delay(10);
    }

    var errors = readErrors.ToArray();
    Assert(errors.Length == 4 && errors.All(error => error.Time - lastChange >= 195),
        "Debounced frequency reads did not run once after the final change.");
    Assert(errors.Any(error => error.Message.Contains("D-LEVEL", StringComparison.Ordinal))
        && errors.Any(error => error.Message.Contains("NB", StringComparison.Ordinal))
        && errors.Any(error => error.Message.Contains("DNR", StringComparison.Ordinal))
        && errors.Any(error => error.Message.Contains("mocy RF", StringComparison.Ordinal)),
        "The MAIN and SUB changes did not retain all required reads.");

    while (typeof(MainViewModel).GetField("_frequencyRefreshCancellation", PrivateInstance)!.GetValue(frequencyModel) is not null
        && deadline.Elapsed < TimeSpan.FromSeconds(3))
    {
        await Task.Delay(10);
    }
    updateFrequency.Invoke(frequencyModel, new object[] { 0, 50000001 });
    var errorCount = readErrors.Count;
    var disconnect = (Task)typeof(MainViewModel).GetMethod("BeginDisconnectAsync", PrivateInstance)!.Invoke(frequencyModel, null)!;
    await disconnect.WaitAsync(TimeSpan.FromSeconds(3));
    await Task.Delay(250);
    Assert(readErrors.Count == errorCount, "A pending frequency read ran after disconnect.");
}
finally
{
    frequencyModel.Dispose();
    LanguageService.SetLanguage(wasEnglish ? 1 : 0, savePreference: false);
}

Console.WriteLine("Frequency refresh debounce checks passed.");

var testRoot = Path.Combine(Path.GetTempPath(), "FTX1Control-log-check-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testRoot);
var logModels = new List<MainViewModel>();
MainViewModel CreateLogModel(string path)
{
    var model = CreateModel(path);
    logModels.Add(model);
    return model;
}
try
{
    var settingsPath = Path.Combine(testRoot, "settings", "cat-log-folder.txt");
    var firstFolder = Path.Combine(testRoot, "first");
    var secondFolder = Path.Combine(testRoot, "second");
    Directory.CreateDirectory(firstFolder);
    Directory.CreateDirectory(secondFolder);
    var logField = typeof(MainViewModel).GetField("_catLogFilePath", PrivateInstance)!;
    var logFrame = typeof(MainViewModel).GetMethod("OnCatFrameLogged", PrivateInstance)!;

    {
        var model = CreateLogModel(settingsPath);
        Assert(!model.HasCatLogFolder && model.IsCatLogFolderUnset && logField.GetValue(model) is null,
            "File logging is not disabled by default.");
        logFrame.Invoke(model, new object[] { "[TX] FA;" });
        Assert(!File.Exists(settingsPath) && Directory.GetFiles(firstFolder).Length == 0,
            "A CAT frame created a file while file logging was disabled.");

        model.SetCatLogFolder(firstFolder);
        var firstLog = (string?)logField.GetValue(model);
        Assert(model.CatLogFolder == firstFolder && model.HasCatLogFolder && !model.HasCatLogFileError
            && firstLog is not null && File.Exists(firstLog), "Selecting a folder did not start file logging.");
        logFrame.Invoke(model, new object[] { "[TX] FA;" });
        Assert(File.ReadAllText(firstLog!).Contains("[TX] FA;", StringComparison.Ordinal),
            "The CAT frame was not written to the selected folder.");

        model.SetCatLogFolder("relative-folder");
        Assert(model.HasCatLogFileError && model.CatLogFolder == firstFolder
            && Equals(logField.GetValue(model), firstLog) && File.ReadAllText(settingsPath) == firstFolder,
            "An invalid folder changed the active or saved logging destination.");
        logFrame.Invoke(model, new object[] { "[TX] MD;" });
        Assert(File.ReadAllText(firstLog!).Contains("[TX] MD;", StringComparison.Ordinal),
            "A rejected folder stopped the previously active log.");

        var settingsDirectory = Path.GetDirectoryName(settingsPath)!;
        var savedSettingsDirectory = Path.Combine(testRoot, "saved-settings");
        Directory.Move(settingsDirectory, savedSettingsDirectory);
        File.WriteAllText(settingsDirectory, "not a directory");
        try
        {
            model.SetCatLogFolder(secondFolder);
            Assert(model.HasCatLogFileError && model.CatLogFolder == firstFolder
                && Equals(logField.GetValue(model), firstLog),
                "A settings write failure changed the active logging destination.");
        }
        finally
        {
            File.Delete(settingsDirectory);
            Directory.Move(savedSettingsDirectory, settingsDirectory);
        }
        Assert(File.ReadAllText(settingsPath) == firstFolder,
            "A settings write failure changed the saved logging destination.");

        model.SetCatLogFolder(secondFolder);
        var secondLog = (string?)logField.GetValue(model);
        logFrame.Invoke(model, new object[] { "[TX] FB;" });
        Assert(secondLog is not null && File.ReadAllText(secondLog).Contains("[TX] FB;", StringComparison.Ordinal)
            && !File.ReadAllText(firstLog!).Contains("[TX] FB;", StringComparison.Ordinal) && !model.HasCatLogFileError,
            "Changing folders did not redirect subsequent CAT frames.");
    }

    {
        var model = CreateLogModel(settingsPath);
        var restartedLog = (string?)logField.GetValue(model);
        Assert(model.CatLogFolder == secondFolder && restartedLog is not null && File.Exists(restartedLog),
            "The selected folder was not restored on restart.");
        model.SetCatLogFolder(null);
        logFrame.Invoke(model, new object[] { "[TX] PC;" });
        Assert(!model.HasCatLogFolder && logField.GetValue(model) is null
            && !File.ReadAllText(restartedLog!).Contains("[TX] PC;", StringComparison.Ordinal),
            "Disabling file logging did not stop subsequent writes.");
    }

    {
        var model = CreateLogModel(settingsPath);
        Assert(!model.HasCatLogFolder && logField.GetValue(model) is null,
            "The disabled setting was not restored on restart.");
        var missingFolder = Path.Combine(testRoot, "missing");
        model.SetCatLogFolder(missingFolder);
        Assert(model.CatLogFolder == missingFolder && model.HasCatLogFileError && logField.GetValue(model) is null,
            "A missing selected folder did not report a log creation error.");
    }

    {
        var model = CreateLogModel(settingsPath);
        Assert(model.HasCatLogFileError && logField.GetValue(model) is null,
            "An unavailable saved folder did not report an error on restart.");
        model.SetCatLogFolder(null);
        Assert(!model.HasCatLogFileError, "Disabling file logging did not clear the error.");
    }

    var invalidParent = Path.Combine(testRoot, "not-a-directory");
    File.WriteAllText(invalidParent, "test");
    {
        var model = CreateLogModel(Path.Combine(invalidParent, "settings.txt"));
        model.SetCatLogFolder(firstFolder);
        Assert(!model.HasCatLogFolder && model.HasCatLogFileError && logField.GetValue(model) is null,
            "Failure to save the folder setting was not reported.");
    }
}
finally
{
    foreach (var model in logModels) model.Dispose();
    Directory.Delete(testRoot, recursive: true);
}

Console.WriteLine("CAT log folder checks passed.");

var log4OmTestRoot = Path.Combine(Path.GetTempPath(), "FTX1Control-log4om-check-" + Guid.NewGuid().ToString("N"));
var log4OmPath = Path.Combine(log4OmTestRoot, "log4om.json");
var log4OmModels = new List<MainViewModel>();
MainViewModel CreateLog4OmModel(string path)
{
    var assembly = typeof(MainViewModel).Assembly;
    var logStore = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.CatLogSettingsStore")!,
        Path.Combine(log4OmTestRoot, "cat.txt"))!;
    var warningStore = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.HfPowerWarningSettingsStore")!,
        Path.Combine(log4OmTestRoot, "warning.txt"))!;
    var log4OmStore = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.Log4OmSettingsStore")!, path)!;
    var model = CreateIsolatedModel(logStore, warningStore, log4OmStore);
    log4OmModels.Add(model);
    return model;
}

try
{
    var model = CreateLog4OmModel(log4OmPath);
    Assert(model.Log4OmHost == "127.0.0.1" && model.Log4OmPort == "2241" && !model.HasLog4OmSettingsError,
        "The default Log4OM host and port are incorrect.");
    model.Log4OmHost = " localhost ";
    model.Log4OmPort = " 65535 ";
    model.SaveLog4OmSettingsCommand.Execute(null);
    Assert(!model.HasLog4OmSettingsError && model.Log4OmHost == "localhost" && model.Log4OmPort == "65535",
        "Valid Log4OM settings were not saved.");

    foreach (var port in new[] { "", "0", "65536", "abc" })
    {
        model.Log4OmPort = port;
        model.SaveLog4OmSettingsCommand.Execute(null);
        Assert(model.HasLog4OmSettingsError, "An invalid Log4OM port was accepted.");
    }
    model.Log4OmHost = "invalid host";
    model.Log4OmPort = "1";
    model.SaveLog4OmSettingsCommand.Execute(null);
    Assert(model.HasLog4OmSettingsError, "An invalid Log4OM host was accepted.");
    var restarted = CreateLog4OmModel(log4OmPath);
    Assert(restarted.Log4OmHost == "localhost" && restarted.Log4OmPort == "65535",
        "The saved Log4OM settings were not restored or invalid edits changed them.");

    model.Log4OmHost = "";
    model.Log4OmPort = "";
    model.SaveLog4OmSettingsCommand.Execute(null);
    var cleared = CreateLog4OmModel(log4OmPath);
    Assert(!model.HasLog4OmSettingsError && cleared.Log4OmHost == "" && cleared.Log4OmPort == "",
        "Clearing Log4OM settings was not persisted.");

    try
    {
        await cleared.SendCallsignToLog4OmAsync("K1ABC");
        throw new InvalidOperationException("An unconfigured Log4OM endpoint was accepted.");
    }
    catch (InvalidOperationException exception) when (exception.Message == "Log4OM host and port are not configured.")
    {
    }

    using (var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
    {
        var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
        model.Log4OmHost = "127.0.0.1";
        model.Log4OmPort = port.ToString();
        model.SaveLog4OmSettingsCommand.Execute(null);
        Assert(!model.HasLog4OmSettingsError, "The local Log4OM test endpoint was not saved.");
        model.Log4OmHost = "unsaved host";

        async Task ReplyAsync(bool done)
        {
            var received = await listener.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
            var xml = XElement.Parse(Encoding.UTF8.GetString(received.Buffer));
            Assert(xml.Name == "RemoteControlRequest"
                && (string?)xml.Element("RemoteControlMessage") == "SetCallsign"
                && (string?)xml.Element("Callsign") == "K1A&B"
                && Guid.TryParse((string?)xml.Element("MessageId"), out _),
                "The Log4OM request XML is incorrect.");
            var id = (string)xml.Element("MessageId")!;
            var unrelated = new XElement("RemoteControlResponse",
                new XElement("MessageId", Guid.NewGuid()),
                new XElement("RemoteControlMessage", "SetCallsign"),
                new XElement("Done", true));
            var bytes = Encoding.UTF8.GetBytes(unrelated.ToString(SaveOptions.DisableFormatting));
            await listener.SendAsync(bytes, received.RemoteEndPoint);
            var reply = new XElement("RemoteControlResponse",
                new XElement("MessageId", id),
                new XElement("RemoteControlMessage", "SetCallsign"),
                new XElement("Done", done),
                new XElement("ErrorMessage", done ? "" : "Rejected"));
            bytes = Encoding.UTF8.GetBytes(reply.ToString(SaveOptions.DisableFormatting));
            await listener.SendAsync(bytes, received.RemoteEndPoint);
        }

        var successReply = ReplyAsync(true);
        await model.SendCallsignToLog4OmAsync("K1A&B");
        await successReply;

        var failureReply = ReplyAsync(false);
        try
        {
            await model.SendCallsignToLog4OmAsync("K1A&B");
            throw new InvalidOperationException("A rejected Log4OM request was reported as successful.");
        }
        catch (InvalidOperationException exception) when (exception.Message == "Rejected")
        {
        }
        await failureReply;

        var invalidResponse = model.SendCallsignToLog4OmAsync("K1A&B");
        var invalidRequest = await listener.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var invalidXml = Encoding.UTF8.GetBytes("<not-xml");
        await listener.SendAsync(invalidXml, invalidRequest.RemoteEndPoint);
        try
        {
            await invalidResponse;
            throw new InvalidOperationException("An invalid Log4OM response was accepted.");
        }
        catch (InvalidDataException)
        {
        }

        var timeoutRequest = model.SendCallsignToLog4OmAsync("K1A&B");
        await listener.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await timeoutRequest;
            throw new InvalidOperationException("A missing Log4OM response was reported as successful.");
        }
        catch (OperationCanceledException)
        {
        }
    }

    var legacyPath = Path.Combine(log4OmTestRoot, "legacy.json");
    File.WriteAllText(legacyPath, "{\"Host\":\"localhost\",\"Port\":2241}");
    var legacy = CreateLog4OmModel(legacyPath);
    Assert(legacy.Log4OmReceivePort == "2242" && legacy.Log4OmDisplayTimeout == "10"
        && !legacy.Log4OmReceiveEnabled && !legacy.HasLog4OmSettingsError,
        "Legacy Log4OM settings did not acquire safe receiving defaults.");
    File.WriteAllText(legacyPath, "{\"Host\":\"localhost\",\"Port\":2241,\"ReceivePort\":2242,\"ReceiveEnabled\":false}");
    var previousSettings = CreateLog4OmModel(legacyPath);
    Assert(previousSettings.Log4OmDisplayTimeout == "10" && !previousSettings.HasLog4OmSettingsError,
        "Previous receiving settings did not acquire the default display timeout.");

    foreach (var invalidTimeout in new[] { "", "0", "-1", "86401", "abc" })
    {
        model.Log4OmDisplayTimeout = invalidTimeout;
        model.SaveLog4OmSettingsCommand.Execute(null);
        Assert(model.HasLog4OmSettingsError, "An invalid ADIF display timeout was accepted.");
    }
    model.Log4OmDisplayTimeout = "30";
    foreach (var invalidPort in new[] { "", "0", "65536", "abc" })
    {
        model.Log4OmReceivePort = invalidPort;
        model.SaveLog4OmSettingsCommand.Execute(null);
        Assert(model.HasLog4OmSettingsError, "An invalid ADIF receive port was accepted.");
    }

    using (var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
    {
        var receivePort = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
        model.Log4OmHost = "";
        model.Log4OmPort = "";
        model.Log4OmReceivePort = receivePort.ToString();
        model.Log4OmReceiveEnabled = true;
        model.SaveLog4OmSettingsCommand.Execute(null);
        Assert(!model.HasLog4OmSettingsError && model.HasLog4OmReceiverError,
            "A busy UDP port was not reported.");
        reservation.Dispose();
        model.SaveLog4OmSettingsCommand.Execute(null);
        Assert(!model.HasLog4OmReceiverError, "The UDP receiver did not start after the port was freed.");
        var restoredEnabled = CreateLog4OmModel(log4OmPath);
        Assert(restoredEnabled.Log4OmReceiveEnabled && restoredEnabled.Log4OmReceivePort == receivePort.ToString()
            && restoredEnabled.Log4OmDisplayTimeout == "30"
            && restoredEnabled.HasLog4OmReceiverError,
            "Enabled receiving settings were not restored or a busy port was not reported.");

        var contactType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.Log4OmAdifContact")!;
        var receiveContact = typeof(MainViewModel).GetMethod("ReceiveLog4OmContact", PrivateInstance)!;
        var serial = typeof(MainViewModel).GetField("_callsignSerial", PrivateInstance)!.GetValue(model)!;
        var serialCallsign = serial.GetType().GetField("_callsign", PrivateInstance)!;
        var serialText = serial.GetType().GetField("_frequencyText", PrivateInstance)!;
        void Receive(string callsign, string text) => receiveContact.Invoke(model,
            new[] { Activator.CreateInstance(contactType, callsign, text)! });

        model.TransmitVfo = 0;
        Receive("K1ABC", "20m FT8");
        Assert((string?)serialCallsign.GetValue(serial) == "K1ABC"
            && (string?)serialText.GetValue(serial) == "20m FT8", "ADIF was not forwarded to the terminal.");
        var pinned = new PinnedFrequencyViewModel(7_100_000, '2', "USB", () => { }, _ => { }, "SP1XYZ")
            { IsSelected = true };
        model.MainPinnedFrequencies.Add(pinned);
        Assert((string?)serialCallsign.GetValue(serial) == "SP1XYZ" && serialText.GetValue(serial) is null,
            "The pinned TRX callsign did not replace ADIF.");
        Receive("K2ABC", "40m SSB");
        Assert((string?)serialCallsign.GetValue(serial) == "SP1XYZ",
            "ADIF replaced a pinned TRX callsign.");
        pinned.IsSelected = false;
        Assert((string?)serialCallsign.GetValue(serial) == "--", "Ignored ADIF or stale ADIF reappeared after unpinning.");
        Receive("K3ABC", "15m CW");
        Assert((string?)serialCallsign.GetValue(serial) == "K3ABC", "ADIF did not resume after unpinning.");
        model.TransmitVfo = 1;
        pinned.IsSelected = true;
        Receive("K4ABC", "10m FM");
        Assert((string?)serialCallsign.GetValue(serial) == "K4ABC",
            "A pinned station on the non-TRX VFO incorrectly blocked ADIF.");

        model.Log4OmReceiveEnabled = false;
        model.SaveLog4OmSettingsCommand.Execute(null);
        Assert((string?)serialCallsign.GetValue(serial) == "--", "Disabling reception did not restore the band display.");
        using var rebound = new UdpClient(new IPEndPoint(IPAddress.Loopback, receivePort));
        var restored = CreateLog4OmModel(log4OmPath);
        Assert(!restored.Log4OmReceiveEnabled && restored.Log4OmReceivePort == receivePort.ToString()
            && restored.Log4OmHost == "", "Receiving settings or disabled sending were not persisted.");
    }

    File.WriteAllText(log4OmPath, "{\"Host\":\"localhost\",\"Port\":0}");
    Assert(CreateLog4OmModel(log4OmPath).HasLog4OmSettingsError,
        "Invalid saved Log4OM settings were not reported.");
    File.WriteAllText(log4OmPath, "{");
    Assert(CreateLog4OmModel(log4OmPath).HasLog4OmSettingsError,
        "Malformed Log4OM settings were not reported.");

    var inaccessible = CreateLog4OmModel(log4OmTestRoot);
    inaccessible.Log4OmHost = "127.0.0.1";
    inaccessible.Log4OmPort = "1";
    inaccessible.SaveLog4OmSettingsCommand.Execute(null);
    Assert(inaccessible.HasLog4OmSettingsError, "Failure to save Log4OM settings was not reported.");
}
finally
{
    foreach (var model in log4OmModels) model.Dispose();
    if (Directory.Exists(log4OmTestRoot)) Directory.Delete(log4OmTestRoot, recursive: true);
}

Console.WriteLine("Log4OM settings checks passed.");

sealed class FakeEncoderStream : Stream
{
    private readonly Queue<byte[]> _responses = new();
    public byte[] Config { get; }
    public List<byte[]> Commands { get; } = new();
    public bool CorruptResponse { get; set; }
    public bool IgnoreSetConfig { get; set; }
    public byte Status { get; set; }

    public FakeEncoderStream(byte[] config) => Config = (byte[])config.Clone();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count)
    {
        var response = _responses.Dequeue();
        Array.Copy(response, 0, buffer, offset, response.Length);
        return response.Length;
    }

    public override void Write(byte[] buffer, int offset, int count)
    {
        var request = buffer.AsSpan(offset, count).ToArray();
        Commands.Add(request);
        if (request[3] == 3 && Status == 0 && !IgnoreSetConfig)
        {
            Array.Copy(request, 7, Config, 4, 12);
        }

        var notification = new byte[64];
        notification[0] = 3;
        notification[3] = 0x80;
        _responses.Enqueue(notification);
        var response = new byte[64];
        response[0] = 3;
        response[1] = 1;
        response[3] = request[3];
        response[4] = Status;
        response[5] = request[4];
        response[6] = request[5];
        if (request[3] == 2 && Status == 0)
        {
            response[7] = 16;
            Array.Copy(Config, 0, response, 8, 16);
        }
        response[63] = Crc8(response.AsSpan(1, 62));
        if (CorruptResponse) response[63] ^= 1;
        _responses.Enqueue(response);
    }

    public static byte Crc8(ReadOnlySpan<byte> bytes)
    {
        byte crc = 0;
        foreach (var value in bytes)
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc & 0x80) != 0 ? (byte)((crc << 1) ^ 0x07) : (byte)(crc << 1);
        }
        return crc;
    }
}
