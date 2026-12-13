using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Linq.Expressions;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Presenters;
using Avalonia.Data;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NAudio.Wave;
using AvaloniaPath = Avalonia.Controls.Shapes.Path;
using FTX1Control.Models;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using FTX1Control.Views;

const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
const BindingFlags PrivateStatic = BindingFlags.Static | BindingFlags.NonPublic;
using var testWatchdog = new Timer(_ =>
{
    Console.Error.WriteLine("Test process exceeded its deadline; the dispatcher or an operation may be blocked.");
    Environment.Exit(124);
}, null, args.Contains("--test-watchdog-self-check") ? TimeSpan.FromMilliseconds(250)
    : args.Length == 0 ? TimeSpan.FromMinutes(15) : TimeSpan.FromMinutes(2), Timeout.InfiniteTimeSpan);

if (args.Contains("--test-watchdog-self-check"))
{
    using var neverSignaled = new ManualResetEventSlim();
    neverSignaled.Wait();
    throw new InvalidOperationException("The watchdog did not stop the blocked test.");
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

if (args.Contains("--application-shutdown-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseSkia().UseHeadless(
        new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
    ApplicationShutdownRegressionChecks.Run();
    return;
}

if (args.Contains("--system-tray-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseSkia().UseHeadless(
        new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
    SystemTrayRegressionChecks.Run();
    return;
}

static int CatWaiterCount(MainViewModel model)
{
    var scheduler = typeof(MainViewModel).GetField("_catOperationScheduler", PrivateInstance)!.GetValue(model)!;
    return (int)scheduler.GetType().GetProperty("WaiterCount", PrivateInstance)!.GetValue(scheduler)!;
}

if (args.Contains("--cat-ai-hardware-only"))
{
    var ports = args.SkipWhile(arg => arg != "--cat-ai-hardware-only").Skip(1).ToArray();
    Assert(ports.Length > 0 && ports.All(port => System.Text.RegularExpressions.Regex.IsMatch(port, @"\ACOM[0-9]+\z",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase)), "Supply one or more COM ports for the hardware test.");
    foreach (var name in ports.Distinct(StringComparer.OrdinalIgnoreCase))
    {
        using var serial = new System.IO.Ports.SerialPort(name, 115200) { ReadTimeout = 1000, WriteTimeout = 1000 };
        serial.Open();
        serial.Write("AI;");
        var response = "";
        var deadline = Stopwatch.StartNew();
        while (!response.Contains(';') && deadline.Elapsed < TimeSpan.FromSeconds(2))
        {
            response += serial.ReadExisting();
            Thread.Sleep(5);
        }
        Assert(response.Contains("AI0;", StringComparison.Ordinal),
            $"Hardware test requires AI to be OFF on {name}; received {response}.");
    }

    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-cat-hardware-" + Guid.NewGuid().ToString("N"));
    var type = typeof(MainViewModel);
    var model = (MainViewModel)type.GetMethod("CreateIsolatedComProbe", PrivateStatic)!
        .Invoke(null, new object?[] { directory, null })!;
    void Pump(Task task)
    {
        var deadline = Stopwatch.StartNew();
        while (!task.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(15))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Assert(task.IsCompleted, "Hardware CAT operation exceeded its deadline.");
        task.GetAwaiter().GetResult();
    }
    try
    {
        foreach (var name in ports)
        {
            model.SelectedComPort = new ComPortOption(name, name, false);
            model.SelectedBaudRate = "115200";
            Pump((Task)type.GetMethod("ConnectAsync", PrivateInstance)!.Invoke(model, new object[] { false })!);
            Assert(model.IsConnected, $"Connection to {name} failed: {model.StatusMessage}");
            Pump((Task<bool>)type.GetMethod("BeginDisconnectAsync", PrivateInstance)!.Invoke(model, new object[] { true })!);
            Assert(!model.IsConnected, $"Disconnect from {name} failed: {model.StatusMessage}");
            Console.WriteLine($"CAT hardware connect/disconnect passed: {name}");
        }
    }
    finally
    {
        model.Dispose();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
    return;
}

if (args.Contains("--cat-ai-reconnect-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-cat-reconnect-" + Guid.NewGuid().ToString("N"));
    var type = typeof(MainViewModel);
    var transportType = type.Assembly.GetType("FTX1Control.Services.IsolatedCatTransport")!;
    var transport = Activator.CreateInstance(transportType, new object[] { true })!;
    var model = (MainViewModel)type.GetMethod("CreateIsolatedComProbe", PrivateStatic)!
        .Invoke(null, new[] { directory, transport })!;
    var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
    var frames = new ConcurrentQueue<(string Frame, long Timestamp)>();
    void Record(string frame) => frames.Enqueue((frame, Stopwatch.GetTimestamp()));
    void Pump(Task task)
    {
        var deadline = Stopwatch.StartNew();
        while (!task.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(10))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Assert(task.IsCompleted, "CAT connection operation exceeded its deadline.");
        task.GetAwaiter().GetResult();
    }

    cat.CatFrameLogged += Record;
    try
    {
        var suppressedResponse = transportType.GetProperty("SuppressedResponseFor", PrivateInstance)!;
        suppressedResponse.SetValue(transport, "ST;");
        try
        {
            model.SelectedComPort = new ComPortOption("isolated-simulator", "Isolated simulator", false);
            model.SelectedBaudRate = "4800";
            Pump((Task)type.GetMethod("ConnectAsync", PrivateInstance)!.Invoke(model, new object[] { false })!);
            Assert(!model.IsConnected && !cat.IsPortOpen && CatWaiterCount(model) == 0,
                "A timed-out initialization left the CAT session active.");
            Assert(cat.GetCommunicationSnapshot().TotalTimeouts > 0
                && frames.Any(item => item.Frame == "[TX] ST;")
                && frames.Any(item => item.Frame == "[TX] AI0;")
                && !string.IsNullOrEmpty(model.StatusMessage),
                "The ST timeout or its cleanup was not reported.");
        }
        finally
        {
            suppressedResponse.SetValue(transport, null);
        }
        while (frames.TryDequeue(out _)) { }
        for (var cycle = 0; cycle < 3; cycle++)
        {
            type.GetMethod("SetOmniRigHostActive", PrivateInstance)!.Invoke(model, new object[] { cycle == 1 });
            Pump((Task)type.GetMethod("ConnectIsolatedThroughApplicationAsync", PrivateInstance)!.Invoke(model, null)!);
            Assert(model.IsConnected, "CAT reconnect did not complete.");
            Pump((Task<bool>)type.GetMethod("BeginDisconnectAsync", PrivateInstance)!.Invoke(model, new object[] { true })!);
        }
        var sent = frames.Where(item => item.Frame is "[TX] AI1;" or "[TX] ST;").ToArray();
        Assert(sent.Length == 6, "Each connection must send exactly one AI1 and one ST.");
        for (var i = 0; i < sent.Length; i += 2)
        {
            Assert(sent[i].Frame == "[TX] AI1;" && sent[i + 1].Frame == "[TX] ST;"
                && Stopwatch.GetElapsedTime(sent[i].Timestamp, sent[i + 1].Timestamp) >= TimeSpan.FromMilliseconds(5),
                "ST was sent before the radio had time to activate Auto Information.");
        }
    }
    finally
    {
        cat.CatFrameLogged -= Record;
        model.Dispose();
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
    Console.WriteLine("CAT Auto Information reconnect checks passed.");
    return;
}

if (args.Contains("--radio-connection-preferences-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-connection-preferences-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(directory);
    var settingsPath = Path.Combine(directory, "connection.json");
    File.WriteAllText(settingsPath, "{\"PortName\":\"COM99\",\"BaudRate\":9600}");
    var type = typeof(MainViewModel);
    var transportType = type.Assembly.GetType("FTX1Control.Services.IsolatedCatTransport")!;
    var factory = type.GetMethod("CreateIsolatedComProbe", PrivateStatic)!;
    var scanField = type.GetField("_scanComPorts", PrivateInstance)!;
    var host = type.GetMethod("SetOmniRigHostActive", PrivateInstance)!;
    var disconnect = type.GetMethod("BeginDisconnectAsync", PrivateInstance)!;
    var connect = type.GetMethod("ConnectAsync", PrivateInstance)!;
    MainViewModel CreatePreferenceModel() => (MainViewModel)factory.Invoke(null,
        new[] { directory, Activator.CreateInstance(transportType, new object[] { true }) })!;
    void Pump(Task task)
    {
        var timer = Stopwatch.StartNew();
        while (!task.IsCompleted && timer.Elapsed < TimeSpan.FromSeconds(15))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Assert(task.IsCompleted, "Connection operation did not complete.");
        task.GetAwaiter().GetResult();
    }
    var model = CreatePreferenceModel();
    try
    {
        Assert(model.AutoConnectRadio && model.PreferredCatPortIndex == 0 && model.SelectedBaudRate == "9600",
            "Legacy connection settings did not default to automatic connection and Enhanced.");
        var view = new RadioSettingsView { DataContext = model };
        var window = new Window { Content = view };
        var previousLanguage = LanguageService.IsEnglish;
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var checkbox = view.FindControl<CheckBox>("AutoConnectRadioCheckBox")!;
            var combo = view.FindControl<ComboBox>("PreferredCatPortComboBox")!;
            Assert(checkbox.IsChecked == true && combo.SelectedIndex == 0,
                "The radio settings controls did not display the loaded preferences.");
            checkbox.IsChecked = false;
            combo.SelectedIndex = 1;
            Dispatcher.UIThread.RunJobs();
            Assert(!model.AutoConnectRadio && model.PreferredCatPortIndex == 1,
                "The radio settings controls did not update the preferences.");
            LanguageService.SetLanguage(1, savePreference: false);
            Assert(checkbox.Content?.ToString() == "Connect to the radio automatically at startup",
                "The automatic connection control was not localized.");
            LanguageService.SetLanguage(0, savePreference: false);
            Assert(checkbox.Content?.ToString() == "Łącz automatycznie z radiem przy uruchomieniu",
                "The automatic connection control did not return to Polish.");
            checkbox.IsChecked = true;
            combo.SelectedIndex = 0;
            Dispatcher.UIThread.RunJobs();
        }
        finally
        {
            LanguageService.SetLanguage(previousLanguage ? 1 : 0, savePreference: false);
            window.Close();
        }
        var scans = 0;
        ComPortOption[] ports =
        {
            new("COM3", "Standard", true),
            new("COM8", "Enhanced", false)
        };
        scanField.SetValue(model, (Func<IReadOnlyList<ComPortOption>>)(() => { scans++; return ports; }));
        model.AutoConnectRadio = false;
        host.Invoke(model, new object[] { true });
        Pump(model.TryConnectOnStartupAsync());
        Assert(scans == 0 && !model.IsConnected, "Disabled startup connection scanned or connected under the COM host.");
        model.SelectedComPort = null;
        model.RefreshComPorts();
        Assert(model.SelectedComPort?.PortName == "COM8", "Enhanced was not selected by port type.");
        model.PreferredCatPortIndex = 1;
        Assert(model.SelectedComPort?.PortName == "COM3", "Standard was not selected by port type.");
        ports = new[] { new ComPortOption("COM21", "Enhanced", false), new ComPortOption("COM2", "Standard", true) };
        model.RefreshComPorts();
        Assert(model.SelectedComPort?.PortName == "COM2", "Changed COM numbering changed the preferred port type.");
        model.SelectedComPort = model.AvailableComPorts.First(port => !port.IsStandard);
        model.RefreshComPorts();
        Assert(model.SelectedComPort?.PortName == "COM21", "Manual port selection was not preserved on refresh.");
        ports = new[] { new ComPortOption("COM21", "Enhanced", false) };
        model.SelectedComPort = null;
        model.RefreshComPorts();
        Assert(model.SelectedComPort is null && model.StatusMessage.Contains("Standard", StringComparison.Ordinal),
            "A missing preferred Standard port silently fell back to Enhanced.");
        model.AutoConnectRadio = true;
        var before = scans;
        Pump(model.TryConnectOnStartupAsync());
        Assert(scans == before + 1 && !model.IsConnected, "Startup connected despite a missing preferred port.");
        ports = new[] { new ComPortOption("COM21", "Enhanced", false), new ComPortOption("COM2", "Standard", true) };
        Pump(model.TryConnectOnStartupAsync());
        Assert(model.IsConnected && model.SelectedComPort?.PortName == "COM2",
            "Automatic startup did not connect to Standard with the COM host active.");
        model.PreferredCatPortIndex = 0;
        Assert(model.IsConnected && model.SelectedComPort?.PortName == "COM2",
            "Changing preference disturbed the active connection.");
        Pump((Task<bool>)disconnect.Invoke(model, new object[] { true })!);
        Assert(!model.IsConnected && model.SelectedComPort?.PortName == "COM21",
            "Changed preference was not applied after disconnect.");
        host.Invoke(model, new object[] { false });
        model.AutoConnectRadio = false;
        model.SelectedComPort = model.AvailableComPorts.First(port => port.IsStandard);
        Pump((Task)connect.Invoke(model, new object[] { false })!);
        Assert(model.IsConnected && model.SelectedComPort?.PortName == "COM2",
            "Manual connection was unavailable with automatic connection disabled.");
        Pump((Task<bool>)disconnect.Invoke(model, new object[] { true })!);
        model.AutoConnectRadio = true;
        Pump(model.TryConnectOnStartupAsync());
        Assert(model.IsConnected && model.SelectedComPort?.PortName == "COM21",
            "Automatic startup without the COM host did not select Enhanced.");
        Pump((Task<bool>)disconnect.Invoke(model, new object[] { true })!);
        ports = new[] { new ComPortOption("COM2", "Standard", true) };
        model.SelectedComPort = null;
        model.RefreshComPorts();
        Assert(model.SelectedComPort is null && model.StatusMessage.Contains("Enhanced", StringComparison.Ordinal),
            "A missing preferred Enhanced port silently fell back to Standard.");
    }
    finally { model.Dispose(); }

    model = CreatePreferenceModel();
    try
    {
        Assert(model.AutoConnectRadio && model.PreferredCatPortIndex == 0,
            "Connection preferences were not persisted.");
        model.AutoConnectRadio = false;
        model.PreferredCatPortIndex = 1;
    }
    finally { model.Dispose(); }
    model = CreatePreferenceModel();
    try
    {
        Assert(!model.AutoConnectRadio && model.PreferredCatPortIndex == 1,
            "Disabled startup or Standard preference was not persisted.");
    }
    finally { model.Dispose(); }
    Directory.Delete(directory, recursive: true);
    Console.WriteLine("Radio connection preference checks passed.");
    return;
}

if (args.Contains("--cat-disconnect-ptt-failure-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var session = typeof(MainViewModel).GetField("_radioSession", PrivateInstance)!.GetValue(model)!;
    var sessionType = session.GetType();
    var begin = sessionType.GetMethod("Begin", PrivateInstance)!;
    var cancel = sessionType.GetMethod("Cancel", PrivateInstance)!;
    var end = sessionType.GetMethod("End", PrivateInstance)!;
    var confirmation = sessionType.GetProperty("Confirmations", PrivateInstance)!.GetValue(session)!;
    var cat = typeof(MainViewModel).GetField("_cat", PrivateInstance)!.GetValue(model)!;
    var callbackField = cat.GetType().GetField("RadioStateFrameReceived", PrivateInstance)!;
    try
    {
        var old = (CancellationTokenSource)begin.Invoke(session, null)!;
        var token = old.Token;
        model.IsConnected = true;
        var disconnect = (Task<bool>)typeof(MainViewModel).GetMethod("BeginDisconnectAsync", PrivateInstance)!
            .Invoke(model, new object[] { true })!;
        var deadline = Stopwatch.StartNew();
        while (!disconnect.IsCompleted && deadline.Elapsed < TimeSpan.FromSeconds(5))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Assert(disconnect.IsCompleted, "Disconnect did not complete before the test deadline.");
        disconnect.GetAwaiter().GetResult();
        Assert(token.IsCancellationRequested, "PTT release failure left the old session running.");
        Assert(callbackField.GetValue(cat) is null, "PTT release failure retained the CAT confirmation subscription.");
        Assert(confirmation.GetType().GetField("_session", PrivateInstance)!.GetValue(confirmation) is null,
            "PTT release failure retained the previous confirmation session.");
        Assert(!model.IsConnected && model.StatusMessage.Contains("PTT", StringComparison.Ordinal),
            "PTT release failure was not reported.");
        begin.Invoke(session, null);
        cancel.Invoke(session, null);
        end.Invoke(session, null);
    }
    finally { model.Dispose(); }
    Console.WriteLine("CAT disconnect PTT failure cleanup checks passed.");
    return;
}

if (args.Contains("--omnirig-client-view-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var originalLanguage = LanguageService.IsEnglish;
    var view = new OmniRigSettingsView { DataContext = model };
    var window = new Window { Content = view };
    try
    {
        var application = Application.Current ?? throw new InvalidOperationException("Avalonia was not initialized.");
        LanguageService.SetLanguage(0, savePreference: false);
        Assert(application.TryFindResource("OmniRigClients", out var polish) && polish is string,
            "The Polish client-management label is unavailable.");
        Assert(application.TryFindResource("OmniRigCloseClientsTip", out var polishTip) && polishTip is string,
            "The Polish shutdown tooltip is unavailable.");
        LanguageService.SetLanguage(1, savePreference: false);
        Assert(application.TryFindResource("OmniRigClients", out var english) && english is string
            && !Equals(polish, english), "The client-management label did not switch language.");
        Assert(application.TryFindResource("OmniRigCloseClientsTip", out var englishTip) && englishTip is string
            && !Equals(polishTip, englishTip), "The shutdown tooltip did not switch language.");
        var timer = (DispatcherTimer)model.OmniRigClients.GetType().GetField("_timer", PrivateInstance)!
            .GetValue(model.OmniRigClients)!;
        window.Show();
        Assert(timer.IsEnabled, "The client list did not start refreshing when attached.");
        var checkbox = view.FindControl<CheckBox>("EnableOmniRigServer")
            ?? throw new InvalidOperationException("The OmniRig server checkbox was not found.");
        Assert(ToolTip.GetTip((Border)checkbox.Parent!)?.Equals(englishTip) == true,
            "The shutdown tooltip is not attached to the enabled parent of the checkbox.");
        LanguageService.SetLanguage(0, savePreference: false);
        Assert(ToolTip.GetTip((Border)checkbox.Parent!)?.Equals(polishTip) == true,
            "The displayed shutdown tooltip did not switch to Polish.");
        LanguageService.SetLanguage(1, savePreference: false);
        var setHost = typeof(MainViewModel).GetMethod("SetOmniRigHostActive", PrivateInstance)!;
        var server = typeof(MainViewModel).GetMethod("CreateOmniRigServer", PrivateInstance)!.Invoke(model, null)!;
        var session = server.GetType().GetProperty("Session", PrivateInstance)!.GetValue(server)!;
        var sessionId = (Guid)session.GetType().GetProperty("Id", PrivateInstance)!.GetValue(session)!;
        var radio = typeof(MainViewModel).GetField("_radioSession", PrivateInstance)!.GetValue(model)!;
        var registry = radio.GetType().GetField("_clientRegistry", PrivateInstance)!.GetValue(radio)!;
        var tracker = registry.GetType().GetProperty("Tracker", PrivateInstance)!.GetValue(registry)!;
        var startInfo = new ProcessStartInfo(Environment.GetEnvironmentVariable("ComSpec")!,
            "/d /c \"echo READY & set /p probe=\"")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, CreateNoWindow = true
        };
        using var client = Process.Start(startInfo) ?? throw new InvalidOperationException("Client process did not start.");
        try
        {
            Assert(client.StandardOutput.ReadLine()?.Trim() == "READY", "Client process was not ready.");
            var identity = tracker.GetType().GetMethod("Identify", PrivateInstance)!
                .Invoke(tracker, new object[] { client.Id, DateTime.UtcNow })!;
            var capture = registry.GetType().GetMethods(PrivateInstance)
                .Single(method => method.Name == "Capture" && method.GetParameters().Length == 3);
            capture.Invoke(registry, new[] { identity, (object)sessionId, 1 });
            var blockers = radio.GetType().GetMethod("GetBlockingOmniRigSessions", PrivateInstance)!;
            Assert(((Guid[])blockers.Invoke(radio, new object[] { false })!).Length == 1,
                "The tracked client did not block the shutdown guard.");
            PumpRefreshForDisabledHost();
            setHost.Invoke(model, new object[] { true });
            void PumpRefresh()
            {
                var frame = new DispatcherFrame();
                var wake = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1200) };
                wake.Tick += (_, _) => { wake.Stop(); frame.Continue = false; };
                wake.Start();
                Dispatcher.UIThread.PushFrame(frame);
            }
            void PumpRefreshForDisabledHost()
            {
                typeof(OmniRigClientManagementViewModel).GetMethod("Refresh", PrivateInstance)!
                    .Invoke(model.OmniRigClients, null);
                Assert(checkbox.IsEnabled && checkbox.IsChecked == false,
                    "A stopped server could not be enabled while an old session remained.");
            }
            PumpRefresh();
            Assert(!checkbox.IsEnabled && checkbox.IsChecked == true,
                $"A blocking session did not disable the checked server control: enabled={checkbox.IsEnabled}, checked={checkbox.IsChecked}, host={model.IsOmniRigServerEnabled}, blocked={model.OmniRigClients.HasBlockingClients}.");
            client.StandardInput.WriteLine("done");
            Assert(client.WaitForExit(30000), "The client process did not exit.");
            for (var i = 0; i < 5 && !checkbox.IsEnabled; i++)
                PumpRefresh();
            Assert(checkbox.IsEnabled && checkbox.IsChecked == true,
                "The server control did not automatically re-enable after client exit.");
            var rejected = false;
            typeof(MainViewModel).GetField("OmniRigServerActivationRequested", PrivateInstance)!
                .SetValue(model, (Action<bool>)(enabled =>
                {
                    if (!enabled) { rejected = true; setHost.Invoke(model, new object[] { true }); }
                }));
            checkbox.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            checkbox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            PumpRefresh();
            Assert(rejected && model.IsOmniRigServerEnabled && checkbox.IsChecked == true,
                $"A rejected shutdown left the checkbox unchecked: invoked={rejected}, host={model.IsOmniRigServerEnabled}, checked={checkbox.IsChecked}.");
            typeof(MainViewModel).GetField("OmniRigServerActivationRequested", PrivateInstance)!
                .SetValue(model, (Action<bool>)(_ => { }));
            checkbox.SetCurrentValue(ToggleButton.IsCheckedProperty, false);
            checkbox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(!model.IsOmniRigServerEnabled && checkbox.IsChecked == false,
                "A successful shutdown did not uncheck the server control.");
            checkbox.SetCurrentValue(ToggleButton.IsCheckedProperty, true);
            checkbox.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(model.IsOmniRigServerEnabled && checkbox.IsChecked == true,
                "The server control could not re-enable the server after shutdown.");
            GC.KeepAlive(server);
        }
        finally
        {
            if (!client.HasExited) client.Kill();
        }
        window.Content = null;
        Assert(!timer.IsEnabled, "The client list continued refreshing after detachment.");
        Console.WriteLine("OmniRig client settings headless view checks passed.");
    }
    finally
    {
        window.Close();
        model.Dispose();
        LanguageService.SetLanguage(originalLanguage ? 1 : 0, savePreference: false);
    }
    return;
}

if (args.Contains("--omnirig-host-status-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var method = typeof(MainViewModel).GetMethod("SetOmniRigHostActive", PrivateInstance)!;
    typeof(MainViewModel).GetField("_isOmniRigServerEnabled", PrivateInstance)!.SetValue(model, true);
    method.Invoke(model, new object[] { true });
    Assert(model.IsOmniRigServerEnabled && model.OmniRigStatus == "Serwer aktywny",
        "An already-enabled host did not refresh its actual status.");
    method.Invoke(model, new object[] { false });
    method.Invoke(model, new object[] { false });
    Assert(!model.IsOmniRigServerEnabled && model.OmniRigStatus == "Serwer wyłączony",
        "An already-disabled host did not refresh its actual status.");
    model.Dispose();
    Console.WriteLine("OmniRig host status checks passed.");
    return;
}

if (args.Contains("--window-presentation-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-window-" + Guid.NewGuid().ToString("N"));
    var settingsPath = Path.Combine(directory, "omnirig.json");
    Directory.CreateDirectory(directory);
    try
    {
        var store = new OmniRigSettingsStore(settingsPath);
        Assert(!store.Load().StartMinimized && !store.Load().KeepInSystemTray,
            "The tray visibility settings must default to disabled.");
        store.Save(new OmniRigSettings(StartMinimized: true, KeepInSystemTray: true));
        var model = CreateIsolatedModel(store);
        try
        {
            Assert(model.StartMinimizedToSystemTray && model.MinimizeToSystemTray,
                "The legacy OmniRig visibility options were not loaded as the general window preferences.");
            var settings = new GeneralSettingsView { DataContext = model };
            var startCheckBox = settings.FindControl<CheckBox>("StartMinimizedToSystemTrayCheckBox")!;
            var minimizeCheckBox = settings.FindControl<CheckBox>("MinimizeToSystemTrayCheckBox")!;
            Assert(startCheckBox.IsChecked == true && minimizeCheckBox.IsChecked == true,
                "The general settings view did not expose both independent tray preferences.");

            var originalLanguage = LanguageService.IsEnglish;
            LanguageService.SetLanguage(0, savePreference: false);
            var application = Application.Current
                ?? throw new InvalidOperationException("Avalonia application was not initialized.");
            Assert(application.TryFindResource("StartMinimizedToSystemTray", out var polishStart)
                && application.TryFindResource("MinimizeToSystemTray", out var polishMinimize)
                && (string?)polishStart == "Uruchom zminimalizowany do zasobnika systemowego"
                && (string?)polishMinimize == "Minimalizuj do zasobnika systemowego",
                "The Polish tray setting labels were not applied.");
            LanguageService.SetLanguage(1, savePreference: false);
            Assert(application.TryFindResource("StartMinimizedToSystemTray", out var englishStart)
                && application.TryFindResource("MinimizeToSystemTray", out var englishMinimize)
                && (string?)englishStart == "Start minimized to system tray"
                && (string?)englishMinimize == "Minimize to system tray",
                "The English tray setting labels were not applied.");
            LanguageService.SetLanguage(originalLanguage ? 1 : 0, savePreference: false);

            model.StartMinimizedToSystemTray = false;
            Assert(!store.Load().StartMinimized && store.Load().KeepInSystemTray,
                "Changing start visibility overwrote the independent minimize-to-tray preference.");
            model.MinimizeToSystemTray = false;
            Assert(!store.Load().StartMinimized && !store.Load().KeepInSystemTray,
                "Both tray preferences were not persisted independently.");
            model.StartMinimizedToSystemTray = true;

            var window = new MainWindow { DataContext = model };
            var windowType = typeof(MainWindow);
            windowType.GetProperty("IsolatedProbe", PrivateInstance)!.SetValue(window, true);
            windowType.GetMethod("ShowInitially", PrivateInstance)!.Invoke(window,
                new object[] { model.StartMinimizedToSystemTray });
            Assert(!window.IsVisible && !window.ShowInTaskbar,
                "Start minimized to tray briefly left the main window visible or in the taskbar.");
            var restoreWindow = windowType.GetMethod("RestoreFromSystemTray", PrivateInstance)!;
            restoreWindow.Invoke(window, null);
            restoreWindow.Invoke(window, null);
            Assert(window.IsVisible && window.ShowInTaskbar && window.WindowState == WindowState.Normal,
                "Repeated tray activation did not restore and activate the main window.");

            model.MinimizeToSystemTray = true;
            window.WindowState = WindowState.Minimized;
            Assert(!window.IsVisible && !window.ShowInTaskbar,
                "Minimize-to-tray did not hide the minimized window from the taskbar.");
            restoreWindow.Invoke(window, null);
            model.MinimizeToSystemTray = false;
            window.WindowState = WindowState.Minimized;
            Assert(window.IsVisible && window.ShowInTaskbar,
                "Disabling minimize-to-tray did not preserve standard Windows minimization.");
            window.DataContext = null;
            window.Close();
        }
        finally { model.Dispose(); }

        var reloaded = store.Load();
        Assert(reloaded.StartMinimized && !reloaded.KeepInSystemTray,
            "The independent tray preferences did not survive reloading.");
        Console.WriteLine("Window startup, tray visibility, settings and restore checks passed.");
    }
    finally
    {
        if (File.Exists(settingsPath)) File.Delete(settingsPath);
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
    return;
}

if (args.Contains("--pin-mode-arbitration-ui-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var type = typeof(MainViewModel);
    foreach (var scenario in new[] { "confirmed", "wrong", "timeout", "reconnect" })
    {
        var model = CreateIsolatedModel();
        using var connection = new CancellationTokenSource();
        using var replacement = new CancellationTokenSource();
        var connectionProperty = type.GetProperty("_catOperationsCancellation", PrivateInstance)!;
        connectionProperty.SetValue(model, connection);
        var state = type.GetField("_radioTuningState", PrivateInstance)!.GetValue(model)!;
        state.GetType().GetMethod("BeginRadioConfirmations", PrivateInstance)!
            .Invoke(state, new object?[] { connection, false, 0, 14_000_000, 7_000_000, '2', '2' });
        model.IsConnected = true;
        var arbiter = (OmniRigCommandArbiter)type.GetField("_omniRigCommandArbiter", PrivateInstance)!.GetValue(model)!;
        arbiter.ArbitrationEnabled = true;
        type.GetField("_isOmniRigServerEnabled", PrivateInstance)!.SetValue(model, true);
        var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
        var receive = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), model,
            type.GetMethod("OnAutoInformationReceived", PrivateInstance)!);
        cat.AutoInformationReceived += receive;
        var writes = 0;
        type.GetField("_setAndReadFrequencyAndMode", PrivateInstance)!.SetValue(model,
            new Func<int, int, char, int>((_, frequency, _) => { Interlocked.Increment(ref writes); return frequency; }));
        var originType = type.Assembly.GetType("FTX1Control.Services.RadioCommandOrigin")
            ?? type.Assembly.GetType("FTX1Control.Models.RadioCommandOrigin")!;
        var gui = Enum.Parse(originType, "Gui");
        try
        {
            var task = (Task)type.GetMethod("SelectPinnedFrequency", PrivateInstance)!
                .Invoke(model, new object?[] { 0, 14_200_000, '3', null, gui })!;
            var clock = Stopwatch.StartNew();
            while (writes == 0 && clock.Elapsed < TimeSpan.FromSeconds(5))
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Assert(writes == 1, "The pinned frequency and mode write did not start.");
            var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
            clock.Restart();
            while (gate.CurrentCount == 0 && clock.Elapsed < TimeSpan.FromSeconds(2))
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Assert(gate.CurrentCount == 1 && !task.IsCompleted,
                "Pinned mode confirmation held the CAT gate or completed prematurely.");
            var session = type.GetField("_radioSession", PrivateInstance)!.GetValue(model)!;
            var bridge = (IOmniRigRadioBridge)session.GetType().GetMethod("CreateOmniRigBridge", PrivateInstance)!
                .Invoke(session, null)!;
            Assert(!bridge.SetMode(OmniRigCommandSource.Rig1, 0, OmniRigRigParam.CwUpper),
                "A bridge mode write bypassed the running pin reservation.");
            if (scenario == "reconnect")
            {
                connectionProperty.SetValue(model, replacement);
                connection.Cancel();
            }
            else if (scenario != "timeout")
            {
                var frame = scenario == "confirmed" ? "MD03" : "MD02";
                ((Action<string>?)typeof(CatSerialConnection).GetField("RadioStateFrameReceived", PrivateInstance)!
                    .GetValue(cat))?.Invoke(frame);
                typeof(CatSerialConnection).GetMethod("DispatchReceivedFrame", PrivateInstance)!
                    .Invoke(cat, new object[] { frame });
            }
            clock.Restart();
            while (!task.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(6))
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Assert(task.IsCompleted && task.IsCompletedSuccessfully == (scenario == "confirmed"),
                $"Pinned mode {scenario} produced an incorrect result.");
            if (task.IsFaulted) _ = task.Exception;
            if (scenario != "reconnect")
                Assert(model.MainFrequencyHz == 14_200_000,
                    $"Confirmed frequency was lost after pinned mode {scenario}.");
        }
        finally
        {
            connection.Cancel();
            replacement.Cancel();
            cat.AutoInformationReceived -= receive;
            model.Dispose();
        }
    }
    Console.WriteLine("Pinned frequency and mode arbitration checks passed.");
    return;
}

if (args.Contains("--mode-swap-arbitration-ui-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var type = typeof(MainViewModel);
    foreach (var scenario in new[] { "swap", "wrong", "partial", "reconnect", "queued-tx" })
    {
        var model = CreateIsolatedModel();
        using var connection = new CancellationTokenSource();
        using var replacement = new CancellationTokenSource();
        var connectionProperty = type.GetProperty("_catOperationsCancellation", PrivateInstance)!;
        connectionProperty.SetValue(model, connection);
        var state = type.GetField("_radioTuningState", PrivateInstance)!.GetValue(model)!;
        var begin = state.GetType().GetMethod("BeginRadioConfirmations", PrivateInstance)!;
        var confirmTx = state.GetType().GetMethod("ConfirmTransmitState", PrivateInstance)!;
        void Begin(CancellationTokenSource session, bool? tx) =>
            begin.Invoke(state, new object?[] { session, tx, 0, 14_257_000, 439_527_000, '2', 'H' });
        Begin(connection, null);
        model.IsConnected = true;
        var arbiter = (OmniRigCommandArbiter)type.GetField("_omniRigCommandArbiter", PrivateInstance)!.GetValue(model)!;
        arbiter.ArbitrationEnabled = true;
        type.GetField("_isOmniRigServerEnabled", PrivateInstance)!.SetValue(model, true);
        var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
        var receive = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), model,
            type.GetMethod("OnAutoInformationReceived", PrivateInstance)!);
        cat.AutoInformationReceived += receive;
        var dispatch = typeof(CatSerialConnection).GetMethod("DispatchReceivedFrame", PrivateInstance)!;
        var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
        var sends = 0;
        type.GetField("_swapMainSub", PrivateInstance)!.SetValue(model,
            (Action)(() => Interlocked.Increment(ref sends)));
        object Start() => type.GetMethod("StartSwapMainSubFromApi", PrivateInstance)!.Invoke(model, null)!;
        bool Accepted(object result) => (bool)result.GetType().GetProperty("Accepted")!.GetValue(result)!;
        try
        {
            Assert(!Accepted(Start()), "Unknown TX accepted an arbitrated swap.");
            confirmTx.Invoke(state, new object[] { connection, true });
            Assert(!Accepted(Start()), "Active TX accepted an arbitrated swap.");
            confirmTx.Invoke(state, new object[] { connection, false });
            if (scenario == "queued-tx") gate.Wait();
            var start = Start();
            Assert(Accepted(start), $"The {scenario} swap was not accepted.");
            var operation = (Task)start.GetType().GetProperty("Completion")!.GetValue(start)!;
            if (scenario == "queued-tx")
            {
                confirmTx.Invoke(state, new object[] { connection, true });
                gate.Release();
            }
            else
            {
                var clock = Stopwatch.StartNew();
                while (Volatile.Read(ref sends) == 0 && clock.Elapsed < TimeSpan.FromSeconds(5))
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(5);
                }
                Assert(sends == 1, $"The {scenario} swap did not send.");
                clock.Restart();
                while (gate.CurrentCount == 0 && clock.Elapsed < TimeSpan.FromSeconds(2))
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(5);
                }
                Assert(gate.CurrentCount == 1, "The CAT gate remained locked while waiting for swap AI.");
                var synchronized = typeof(CatSerialConnection).GetMethod("RunSynchronized", PrivateInstance)!;
                Assert((bool)synchronized.Invoke(cat, new object[] { new Func<bool>(() => true) })!,
                    "The transport remained locked while waiting for swap AI.");
                var session = type.GetField("_radioSession", PrivateInstance)!.GetValue(model)!;
                var bridge = (IOmniRigRadioBridge)session.GetType().GetMethod("CreateOmniRigBridge", PrivateInstance)!
                    .Invoke(session, null)!;
                Assert(!bridge.SetMode(OmniRigCommandSource.Rig1, 0, OmniRigRigParam.CwUpper)
                    && !bridge.SetMode(OmniRigCommandSource.Rig1, 1, OmniRigRigParam.CwUpper),
                    "A running swap did not protect both VFO modes.");
                if (scenario == "reconnect")
                {
                    connectionProperty.SetValue(model, replacement);
                    Begin(replacement, false);
                    connection.Cancel();
                }
                else
                {
                    dispatch.Invoke(cat, new object[] { $"IF00000{439_527_000:D9}+000000H02002" });
                    if (scenario != "partial")
                        dispatch.Invoke(cat, new object[] { scenario == "wrong"
                            ? $"OI00000{439_527_000:D9}+000000H02002"
                            : $"OI00000{14_257_000:D9}+000000200002" });
                }
            }
            var timeout = Stopwatch.StartNew();
            while (!operation.IsCompleted && timeout.Elapsed < TimeSpan.FromSeconds(6))
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Assert(operation.IsCompletedSuccessfully, $"The {scenario} swap did not complete.");
            var result = operation.GetType().GetProperty("Result")!.GetValue(operation)!;
            var success = (bool)result.GetType().GetProperty("Success")!.GetValue(result)!;
            Assert(success == (scenario == "swap"), $"Incorrect {scenario} swap result.");
            if (scenario is "swap" or "partial" or "wrong")
                Assert(model.MainFrequencyHz == 439_527_000 && model.MainModeCode == 'H',
                    $"The {scenario} swap did not replay confirmed MAIN AI.");
            if (scenario == "swap")
                Assert(model.SubFrequencyHz == 14_257_000 && model.SubModeCode == '2',
                    "The swap did not replay confirmed SUB AI.");
            if (scenario == "queued-tx") Assert(sends == 0, "A queued swap survived a TX transition.");
        }
        finally
        {
            connection.Cancel();
            replacement.Cancel();
            cat.AutoInformationReceived -= receive;
            model.Dispose();
        }
    }
    Console.WriteLine("LocalApi mode and swap arbitration checks passed.");
    return;
}

if (args.Contains("--local-api-routing-arbitration-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
    var connectionProperty = type.GetProperty("_catOperationsCancellation", PrivateInstance)!;
    using var firstConnection = new CancellationTokenSource();
    using var secondConnection = new CancellationTokenSource();
    connectionProperty.SetValue(model, firstConnection);
    var state = type.GetField("_radioTuningState", PrivateInstance)!.GetValue(model)!;
    var begin = state.GetType().GetMethod("BeginRadioConfirmations", PrivateInstance)!;
    var confirmTx = state.GetType().GetMethod("ConfirmTransmitState", PrivateInstance)!;
    void Begin(CancellationTokenSource connection, bool? tx) =>
        begin.Invoke(state, new object?[] { connection, tx, 0, 14_000_000, 7_000_000, '2', '2' });
    Begin(firstConnection, null);
    model.IsConnected = true;
    var arbiter = (OmniRigCommandArbiter)type.GetField("_omniRigCommandArbiter", PrivateInstance)!.GetValue(model)!;
    arbiter.ArbitrationEnabled = true;
    type.GetField("_isOmniRigServerEnabled", PrivateInstance)!.SetValue(model, true);
    var calls = new ConcurrentQueue<string>();
    var split = false;
    type.GetField("_readApiSplit", PrivateInstance)!.SetValue(model, new Func<bool>(() => { calls.Enqueue("ST?"); return split; }));
    type.GetField("_setApiSplit", PrivateInstance)!.SetValue(model, new Func<bool, bool>(value =>
    {
        calls.Enqueue($"ST{value}"); split = value; return value;
    }));
    type.GetField("_toggleApiTransmitVfo", PrivateInstance)!.SetValue(model,
        new Func<(bool, int, int)>(() => { calls.Enqueue("FT"); return (false, 1, 1); }));
    object Start(string name, params object[] arguments) =>
        type.GetMethod(name, PrivateInstance)!.Invoke(model, arguments)!;
    bool Accepted(object start) => (bool)start.GetType().GetProperty("Accepted")!.GetValue(start)!;
    string? Error(object start) => (string?)start.GetType().GetProperty("ErrorCode")!.GetValue(start);
    Task Completion(object start) => (Task)start.GetType().GetProperty("Completion")!.GetValue(start)!;
    bool Outcome(Task task)
    {
        for (var i = 0; i < 500 && !task.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(task.IsCompletedSuccessfully, "LocalApi command did not complete.");
        var result = task.GetType().GetProperty("Result")!.GetValue(task)!;
        return (bool)result.GetType().GetProperty("Success")!.GetValue(result)!;
    }
    try
    {
        foreach (var name in new[] { "StartToggleSplitFromApi", "StartToggleTransmitSideFromApi" })
        {
            var unknown = Start(name);
            Assert(!Accepted(unknown) && Error(unknown) == "radio_transmit_unknown",
                "Unknown confirmed TX did not reject LocalApi routing.");
        }
        confirmTx.Invoke(state, new object[] { firstConnection, false });
        var serviceField = type.GetField("_radioCommandService", PrivateInstance)!;
        var originalService = serviceField.GetValue(model)!;
        var scheduler = type.GetField("_catOperationScheduler", PrivateInstance)!.GetValue(model)!;
        var catForRace = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
        var enabledChecks = 0;
        var transientService = Activator.CreateInstance(originalService.GetType(),
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
            new object[] { scheduler, arbiter, new Func<bool>(() => Interlocked.Increment(ref enabledChecks) == 1),
                catForRace.Diagnostics }, null)!;
        transientService.GetType().GetProperty("Connection", PrivateInstance)!.SetValue(transientService, firstConnection);
        serviceField.SetValue(model, transientService);
        try
        {
            var changedMode = Start("StartSetSplitFromApi", true);
            Assert(!Accepted(changedMode) && Error(changedMode) == "radio_busy" && calls.IsEmpty,
                "A routing request bypassed arbitration after the server mode changed.");
        }
        finally { serviceField.SetValue(model, originalService); }
        gate.Wait();
        try
        {
            var first = Start("StartSetSplitFromApi", true);
            Assert(Accepted(first), "LocalApi SPLIT was not queued.");
            var session = type.GetField("_radioSession", PrivateInstance)!.GetValue(model)!;
            var bridge = (IOmniRigRadioBridge)session.GetType().GetMethod("CreateOmniRigBridge", PrivateInstance)!
                .Invoke(session, null)!;
            Assert(!bridge.SetSplit(OmniRigCommandSource.Rig1, true),
                "A lower-priority bridge request bypassed LocalApi routing.");
            var duplicate = Start("StartSetSplitFromApi", true);
            Assert(!Accepted(duplicate) && Error(duplicate) == "radio_busy", "Duplicate LocalApi request was accepted.");
            var next = Start("StartToggleSplitFromApi");
            Assert(Accepted(next), "LocalApi toggle did not supersede its queued request.");
            confirmTx.Invoke(state, new object[] { firstConnection, true });
            gate.Release();
            Assert(!Outcome(Completion(first)) && !Outcome(Completion(next)) && calls.IsEmpty,
                "Preempted or unsafe LocalApi work reached CAT.");
            gate.Wait();
        }
        finally { gate.Release(); }
        Assert(!Accepted(Start("StartToggleTransmitSideFromApi")),
            "Confirmed TX did not reject transmit-side routing.");
        confirmTx.Invoke(state, new object[] { firstConnection, false });
        var set = Start("StartSetSplitFromApi", true);
        Assert(Accepted(set) && Outcome(Completion(set)), "LocalApi SPLIT did not complete.");
        var toggle = Start("StartToggleSplitFromApi");
        Assert(Accepted(toggle) && Outcome(Completion(toggle)), "LocalApi SPLIT toggle did not complete.");
        var txVfo = Start("StartToggleTransmitSideFromApi");
        Assert(Accepted(txVfo) && Outcome(Completion(txVfo)), "LocalApi transmit-side toggle did not complete.");
        Assert(calls.SequenceEqual(new[] { "STTrue", "ST?", "STFalse", "FT" }),
            "LocalApi routing did not preserve the expected CAT operations.");

        using (var transportEntered = new ManualResetEventSlim())
        using (var releaseTransport = new ManualResetEventSlim())
        {
            var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
            var runSynchronized = typeof(CatSerialConnection).GetMethod("RunSynchronized", PrivateInstance)!;
            var heldTransport = Task.Run(() => (bool)runSynchronized.Invoke(cat, new object[] { new Func<bool>(() =>
            {
                transportEntered.Set();
                if (!releaseTransport.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Transport was not released.");
                return true;
            }) })!);
            Assert(transportEntered.Wait(TimeSpan.FromSeconds(5)), "LocalApi transport was not held.");
            var pending = Start("StartSetSplitFromApi", true);
            try
            {
                Assert(Accepted(pending) && SpinWait.SpinUntil(() => gate.CurrentCount == 0, TimeSpan.FromSeconds(5)),
                    "LocalApi did not reach the transport lock.");
                confirmTx.Invoke(state, new object[] { firstConnection, true });
                confirmTx.Invoke(state, new object[] { firstConnection, false });
            }
            finally { releaseTransport.Set(); }
            Assert(heldTransport.GetAwaiter().GetResult() && !Outcome(Completion(pending)),
                "A TX transition while waiting for transport did not cancel routing.");
        }

        type.GetField("_readApiSplit", PrivateInstance)!.SetValue(model, new Func<bool>(() =>
        {
            calls.Enqueue("ST?");
            confirmTx.Invoke(state, new object[] { firstConnection, true });
            return split;
        }));
        var interrupted = Start("StartToggleSplitFromApi");
        Assert(Accepted(interrupted) && !Outcome(Completion(interrupted)) && calls.Last() == "ST?",
            "A TX transition after the SPLIT read did not stop the write.");
        confirmTx.Invoke(state, new object[] { firstConnection, false });
        type.GetField("_readApiSplit", PrivateInstance)!.SetValue(model, new Func<bool>(() => { calls.Enqueue("ST?"); return split; }));

        gate.Wait();
        try
        {
            var expired = Start("StartSetSplitFromApi", true);
            Assert(Accepted(expired), "Expiring LocalApi request was not queued.");
            Thread.Sleep(900);
            gate.Release();
            Assert(!Outcome(Completion(expired)), "Expired LocalApi request executed.");
            gate.Wait();
        }
        finally { gate.Release(); }
        gate.Wait();
        try
        {
            var obsolete = Start("StartToggleSplitFromApi");
            Assert(Accepted(obsolete), "Old-session LocalApi request was not queued.");
            connectionProperty.SetValue(model, secondConnection);
            Begin(secondConnection, false);
            gate.Release();
            Assert(!Outcome(Completion(obsolete)), "LocalApi request survived reconnect.");
            gate.Wait();
        }
        finally { gate.Release(); }
        Assert(calls.SequenceEqual(new[] { "STTrue", "ST?", "STFalse", "FT", "ST?" }),
            "Expired or old-session routing reached CAT.");
        var diagnostics = ((CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!).Diagnostics;
        var events = diagnostics.GetRecentEvents();
        Assert(events.Any(e => e.Event == "arbitration.rejected" && e.Source == "LocalApi"
                && e.Reason!.Contains("unknown"))
            && events.Any(e => e.Event == "arbitration.rejected" && e.Source == "LocalApi"
                && e.Reason!.Contains("connection changed")),
            "LocalApi TX and session rejection reasons were not diagnosed.");
        arbiter.ArbitrationEnabled = false;
        Begin(secondConnection, null);
        var disabled = Start("StartSetSplitFromApi", true);
        Assert(Accepted(disabled) && Outcome(Completion(disabled)) && calls.Last() == "STTrue",
            "Disabled arbitration changed LocalApi behavior.");
        Console.WriteLine("LocalApi routing arbitration checks passed.");
    }
    finally
    {
        firstConnection.Cancel();
        secondConnection.Cancel();
        model.Dispose();
    }
    return;
}

if (args.Contains("--frequency-recovery-ui-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    using var connection = new CancellationTokenSource();
    try
    {
        type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, connection);
        var state = type.GetField("_radioTuningState", PrivateInstance)!.GetValue(model)!;
        state.GetType().GetMethod("BeginRadioConfirmations", PrivateInstance)!
            .Invoke(state, new object?[] { connection, false, 0, 3_736_000, 7_000_000, '2', '2' });
        type.GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(model, 3_736_000);
        type.GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, '2');
        state.GetType().GetProperty("IsConnected", PrivateInstance)!.SetValue(state, true);
        state.GetType().GetProperty("TransmitVfo", PrivateInstance)!.SetValue(state, 0);
        model.SdrSpectrumEnabled = true;
        model.SdrSsbDetectionEnabled = true;
        var arbiter = (OmniRigCommandArbiter)type.GetField("_omniRigCommandArbiter", PrivateInstance)!.GetValue(model)!;
        arbiter.ArbitrationEnabled = true;
        type.GetField("_isOmniRigServerEnabled", PrivateInstance)!.SetValue(model, true);
        var writes = 0;
        type.GetField("_setAndReadFrequency", PrivateInstance)!.SetValue(model,
            new Func<int, int, int>((_, frequency) => { Interlocked.Increment(ref writes); return frequency; }));
        Assert((bool)type.GetMethod("TryTuneSsbDetectionFrequency", PrivateInstance)!
            .Invoke(model, new object[] { 3_736_000L, '2' })!, "The detector request was not accepted.");
        var clock = Stopwatch.StartNew();
        while ((bool)type.GetField("_frequencyChangeRunning", PrivateInstance)!.GetValue(model)!
            && clock.Elapsed < TimeSpan.FromSeconds(5))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Assert(writes == 0 && !(bool)type.GetField("_frequencyChangeRunning", PrivateInstance)!.GetValue(model)!,
            "The detector sent a redundant SET despite an AI-confirmed frequency.");

        var error = "Nie udało się ustawić częstotliwości MAIN: timeout CAT";
        type.GetMethod("SetStatusError", PrivateInstance)!.Invoke(model, new object[] { error });
        type.GetField("_recoverableFrequencyCatError", PrivateInstance)!.SetValue(model, error);
        type.GetMethod("OnCatResynchronized", PrivateInstance)!.Invoke(model, null);
        Dispatcher.UIThread.RunJobs();
        Assert(model.StatusMessage == string.Empty && !model.CanDismissStatusError,
            $"A recovered CAT timeout remained visible: {model.StatusMessage}");
        type.GetMethod("SetStatusError", PrivateInstance)!.Invoke(model, new object[] { "Unrelated error" });
        type.GetMethod("OnCatResynchronized", PrivateInstance)!.Invoke(model, null);
        Dispatcher.UIThread.RunJobs();
        Assert(model.StatusMessage == "Unrelated error", "Recovery cleared an unrelated error.");
    }
    finally
    {
        connection.Cancel();
        model.Dispose();
    }
    Console.WriteLine("Frequency duplicate and CAT recovery UI checks passed.");
    return;
}

if (args.Contains("--frequency-arbitration-ui-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
    using var connection = new CancellationTokenSource();
    var writes = new ConcurrentQueue<int>();
    type.GetField("_setAndReadFrequency", PrivateInstance)!.SetValue(model,
        new Func<int, int, int>((_, frequency) => { writes.Enqueue(frequency); return frequency; }));
    type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, connection);
    var radioState = type.GetField("_radioTuningState", PrivateInstance)!.GetValue(model)!;
    var beginConfirmations = radioState.GetType().GetMethod("BeginRadioConfirmations", PrivateInstance)!;
    var confirmTransmit = radioState.GetType().GetMethod("ConfirmTransmitState", PrivateInstance)!;
    beginConfirmations.Invoke(radioState, new object?[] { connection, null, 0, 14_100_000, 7_000_000, '2', '2' });
    type.GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(model, 14_100_000);
    type.GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, '2');
    model.IsConnected = true;
    model.TransmitVfo = 0;
    model.SdrSpectrumEnabled = true;
    model.SdrSsbDetectionEnabled = true;
    var arbiter = (OmniRigCommandArbiter)type.GetField("_omniRigCommandArbiter", PrivateInstance)!.GetValue(model)!;
    arbiter.ArbitrationEnabled = true;
    type.GetField("_isOmniRigServerEnabled", PrivateInstance)!.SetValue(model, true);
    gate.Wait();
    var held = true;
    try
    {
        var unknown = model.SetFrequencyFromUserAsync(0, 14_150_000);
        Assert(unknown.IsFaulted, "Unknown confirmed TX did not reject a frequency request.");
        _ = unknown.Exception;
        confirmTransmit.Invoke(radioState, new object[] { connection, false });
        var first = model.SetFrequencyFromUserAsync(0, 14_200_000);
        var duplicate = model.SetFrequencyFromUserAsync(0, 14_200_000);
        Assert(duplicate.IsFaulted, "A duplicate GUI request reported success before execution.");
        _ = duplicate.Exception;
        var encoder = (Task)type.GetMethod("OnEncoderMotion", PrivateInstance)!
            .Invoke(model, new object[] { 1, 100 })!;
        Assert(encoder.IsFaulted, "Encoder preempted the queued GUI request.");
        _ = encoder.Exception;
        Assert(!(bool)type.GetMethod("TryTuneSsbDetectionFrequency", PrivateInstance)!
            .Invoke(model, new object[] { 14_300_000L, '2' })!, "Detector preempted the GUI request.");
        Assert(!(bool)type.GetMethod("TryTuneSsbDetectionFrequency", PrivateInstance)!
            .Invoke(model, new object[] { 14_200_000L, '2' })!,
            "Detector reported success for an unexecuted duplicate target.");
        var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
        Assert(cat.Diagnostics.GetRecentEvents().Count(e => e.Event == "arbitration.rejected") >= 3,
            "GUI, encoder and detector rejections were not diagnosed.");
        gate.Release();
        held = false;
        for (var i = 0; i < 300 && !first.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(first.IsCompletedSuccessfully && writes.SequenceEqual(new[] { 14_200_000 }),
            "The accepted GUI request did not complete through the command service.");
        var acquireGate = gate.WaitAsync();
        for (var i = 0; i < 300 && !acquireGate.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(acquireGate.IsCompletedSuccessfully, "The CAT gate did not become available.");
        held = true;
        var staleTx = model.SetFrequencyFromUserAsync(0, 14_205_000);
        confirmTransmit.Invoke(radioState, new object[] { connection, true });
        confirmTransmit.Invoke(radioState, new object[] { connection, false });
        gate.Release();
        held = false;
        for (var i = 0; i < 300 && !staleTx.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(staleTx.IsFaulted && writes.SequenceEqual(new[] { 14_200_000 }),
            "A frequency request survived a confirmed TX transition while queued.");
        _ = staleTx.Exception;
        confirmTransmit.Invoke(radioState, new object[] { connection, true });
        var transmitSide = model.SetFrequencyFromUserAsync(0, 14_206_000);
        Assert(transmitSide.IsFaulted, "The confirmed transmit VFO was tuned during TX.");
        _ = transmitSide.Exception;
        var receiveSide = model.SetFrequencyFromUserAsync(1, 7_200_000);
        for (var i = 0; i < 300 && !receiveSide.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(receiveSide.IsCompletedSuccessfully && writes.Last() == 7_200_000,
            "The confirmed non-transmit VFO could not be tuned during TX.");
        confirmTransmit.Invoke(radioState, new object[] { connection, false });
        using var writeEntered = new ManualResetEventSlim();
        using var releaseWrite = new ManualResetEventSlim();
        using var replacementConnection = new CancellationTokenSource();
        type.GetField("_setAndReadFrequency", PrivateInstance)!.SetValue(model,
            new Func<int, int, int>((_, frequency) =>
            {
                writeEntered.Set();
                if (!releaseWrite.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test write was not released.");
                return frequency;
            }));
        var interrupted = model.SetFrequencyFromUserAsync(0, 14_210_000);
        try
        {
            for (var i = 0; i < 300 && !writeEntered.IsSet; i++)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
            Assert(writeEntered.IsSet, "The frequency write did not start.");
            type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, replacementConnection);
            releaseWrite.Set();
            for (var i = 0; i < 300 && !interrupted.IsCompleted; i++)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
            Assert(interrupted.IsFaulted && interrupted.Exception!.InnerException!.Message.Contains("connection change")
                && cat.Diagnostics.GetRecentEvents().Any(e => e.Event == "arbitration.rejected"
                    && e.Reason!.Contains("connection change")),
                "A frequency request interrupted by a connection change was not rejected and diagnosed.");
            _ = interrupted.Exception;
        }
        finally
        {
            releaseWrite.Set();
            type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, connection);
        }
    }
    finally
    {
        if (held) gate.Release();
        connection.Cancel();
        model.Dispose();
    }
    Console.WriteLine("GUI, encoder and detector arbitration checks passed.");
    return;
}

if (args.Contains("--radio-tuning-state-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var stateType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Models.RadioTuningState")!;
    var state = Activator.CreateInstance(stateType, nonPublic: true)!;
    var model = CreateIsolatedModel(state);
    try
    {
        var type = typeof(MainViewModel);
        Assert(ReferenceEquals(type.GetField("_radioTuningState", PrivateInstance)!.GetValue(model), state),
            "The view model did not use the supplied independent tuning state.");
        var snapshotProperty = state.GetType().GetProperty("Snapshot", PrivateInstance)!;
        object Snapshot() => snapshotProperty.GetValue(state)!;
        object? Value(object snapshot, string name) => snapshot.GetType().GetProperty(name)!.GetValue(snapshot);
        var initial = Snapshot();
        Assert(Value(initial, "MainFrequencyHz") is null && Value(initial, "SubFrequencyHz") is null
            && Value(initial, "MainModeCode") is null && Value(initial, "SubModeCode") is null
            && Value(initial, "ConfirmedSplit") is null,
            "The independent tuning state must begin unknown.");

        var updateFrequency = type.GetMethod("UpdateFrequency", PrivateInstance)!;
        var updateMode = type.GetMethod("UpdateMode", PrivateInstance)!;
        updateFrequency.Invoke(model, new object[] { 0, 14_074_000 });
        updateFrequency.Invoke(model, new object[] { 1, 7_100_000 });
        updateMode.Invoke(model, new object[] { 0, '2', "test" });
        updateMode.Invoke(model, new object[] { 1, '3', "test" });
        var current = Snapshot();
        Assert((int?)Value(current, "MainFrequencyHz") == 14_074_000
            && (int?)Value(current, "SubFrequencyHz") == 7_100_000
            && (char?)Value(current, "MainModeCode") == '2'
            && (char?)Value(current, "SubModeCode") == '3'
            && model.MainFrequencyHz == 14_074_000 && model.SubModeCode == '3',
            "Radio updates were not reflected in the shared tuning state and view model.");
        Assert(Value(initial, "MainFrequencyHz") is null && Value(initial, "MainModeCode") is null,
            "A previously captured tuning snapshot changed.");

        var notifications = new List<string>();
        model.PropertyChanging += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.TransmitVfo) or nameof(MainViewModel.IsTransmitting))
                notifications.Add($"changing:{e.PropertyName}");
        };
        model.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName is nameof(MainViewModel.TransmitVfo) or nameof(MainViewModel.IsTransmitting))
                notifications.Add($"changed:{e.PropertyName}");
        };
        model.TransmitVfo = 1;
        model.IsTransmitting = true;
        model.IsConnected = true;
        var confirmationConnection = new object();
        var confirmVfo = stateType.GetMethod("ConfirmTransmitVfo", PrivateInstance)!;
        stateType.GetMethod("BeginRadioConfirmations", PrivateInstance)!
            .Invoke(state, new object[] { confirmationConnection, true, 1, 14_074_000, 7_100_000, '2', '3' });
        void ApplyConfirmedSplit(bool split)
        {
            stateType.GetMethod("ConfirmSplitForConnection", PrivateInstance)!
                .Invoke(state, new object[] { confirmationConnection, split });
            type.GetMethod("ApplySplitFromRadio", PrivateInstance)!.Invoke(model, new object[] { split });
        }
        model.TransmitVfo = 1;
        model.IsTransmitting = true;
        ApplyConfirmedSplit(true);
        var operating = Snapshot();
        Assert((int?)Value(operating, "TransmitVfo") == 1
            && (bool)Value(operating, "IsTransmitting")!
            && (bool)Value(operating, "IsSplit")!
            && (bool)Value(operating, "IsConnected")!
            && (bool?)Value(operating, "ConfirmedSplit") == true,
            "Operating state updates were not reflected in the shared snapshot.");
        Assert((int?)type.GetMethod("GetReceiveVfo", PrivateInstance | BindingFlags.Public)!
            .Invoke(model, null) == 0, "SPLIT did not distinguish the receive side from CAT FT.");
        Assert(notifications.SequenceEqual(new[]
        {
            "changing:TransmitVfo", "changed:TransmitVfo",
            "changing:IsTransmitting", "changed:IsTransmitting"
        }), "Operating state property notifications changed or fired redundantly.");

        var bridge = (IOmniRigRadioBridge)type.GetMethod("CreateOmniRigBridge", PrivateInstance)!
            .Invoke(model, null)!;
        var rig = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.FullTransceiver);
        var mainRig = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.MainReceiver);
        var subRig = new OmniRigComRig(2, new OmniRigCommandArbiter(), bridge,
            OmniRigRigProfile.SubReceiver);
        Assert(rig.FreqA == 14_074_000 && rig.FreqB == 7_100_000,
            "The OmniRig bridge did not read the shared tuning state.");
        var omniSnapshot = bridge.GetSnapshot();
        Assert(omniSnapshot.Vfo == OmniRigRigParam.VfoA && omniSnapshot.IsSplit
            && omniSnapshot.IsTransmitStateKnown && omniSnapshot.IsTransmitting && omniSnapshot.IsConnected
            && omniSnapshot.Status == OmniRigRigStatus.NotResponding
            && omniSnapshot.StatusText == "Not responding"
            && omniSnapshot.Mode == OmniRigRigParam.SsbUpper
            && rig.GetRxFrequency() == 14_074_000 && rig.GetTxFrequency() == 7_100_000,
            "The OmniRig bridge did not use the shared operating snapshot.");
        foreach (var txVfo in new[] { 0, 1 })
        foreach (var split in new[] { false, true })
        {
            model.TransmitVfo = txVfo;
            confirmVfo.Invoke(state, new object[] { confirmationConnection, txVfo });
            ApplyConfirmedSplit(split);
            var rxVfo = split ? 1 - txVfo : txVfo;
            var routed = bridge.GetSnapshot();
            Assert(routed.Vfo == (rxVfo == 0 ? OmniRigRigParam.VfoA : OmniRigRigParam.VfoB)
                && routed.Mode == (rxVfo == 0 ? OmniRigRigParam.SsbUpper : OmniRigRigParam.CwUpper)
                && mainRig.Mode == OmniRigRigParam.SsbUpper && subRig.Mode == OmniRigRigParam.CwUpper
                && rig.GetRxFrequency() == (rxVfo == 0 ? 14_074_000 : 7_100_000)
                && rig.GetTxFrequency() == (txVfo == 0 ? 14_074_000 : 7_100_000),
                $"Incorrect shared-state RX/TX routing for FT={txVfo}, SPLIT={split}.");
        }
        model.TransmitVfo = 1;
        confirmVfo.Invoke(state, new object[] { confirmationConnection, 1 });
        ApplyConfirmedSplit(true);

        type.GetMethod("UpdateFrequencyUnconfirmed", PrivateInstance)!
            .Invoke(model, new object[] { 0, 14_080_000 });
        type.GetMethod("UpdateModeUnconfirmed", PrivateInstance)!
            .Invoke(model, new object[] { 0, '3', "test" });
        var unconfirmed = Snapshot();
        Assert(model.MainFrequencyHz == 14_080_000 && model.MainModeCode == '3'
            && (int?)Value(unconfirmed, "ConfirmedMainFrequencyHz") == 14_074_000
            && (char?)Value(unconfirmed, "ConfirmedMainModeCode") == '2',
            "An unconfirmed command replaced radio-confirmed state or changed GUI behavior.");
        Assert(rig.FreqA == 14_074_000 && bridge.GetSnapshot().Mode == OmniRigRigParam.SsbUpper
            && mainRig.Mode == OmniRigRigParam.SsbUpper,
            "The OmniRig bridge exposed an unconfirmed GUI update as radio state.");
        var applyRadio = type.GetMethod("ApplyAutoInformation", PrivateInstance)!;
        var confirmTuning = stateType.GetMethod("ConfirmTuningForConnection", PrivateInstance)!;
        confirmTuning.Invoke(state, new object?[] { confirmationConnection, 0, 14_081_000, '3' });
        applyRadio.Invoke(model, new object[] { "FA014081000" });
        applyRadio.Invoke(model, new object[] { "MD03" });
        var confirmed = Snapshot();
        Assert(model.MainFrequencyHz == 14_081_000 && model.MainModeCode == '3'
            && (int?)Value(confirmed, "ConfirmedMainFrequencyHz") == 14_081_000
            && (char?)Value(confirmed, "ConfirmedMainModeCode") == '3',
            "Radio Auto Information did not replace the prior confirmed values.");
        Assert(rig.FreqA == 14_081_000 && bridge.GetSnapshot().Mode == OmniRigRigParam.CwUpper
            && mainRig.Mode == OmniRigRigParam.CwUpper,
            "The OmniRig bridge did not expose radio-confirmed Auto Information.");
        confirmTuning.Invoke(state, new object?[] { confirmationConnection, 0, 14_075_000, null });
        updateFrequency.Invoke(model, new object[] { 0, 14_075_000 });
        Assert(rig.FreqA == 14_075_000, "The OmniRig bridge returned stale tuning data.");

        model.IsConnected = false;
        type.GetMethod("ClearRadioReadings", PrivateInstance)!.Invoke(model, null);
        var cleared = Snapshot();
        Assert(Value(cleared, "MainFrequencyHz") is null && Value(cleared, "SubFrequencyHz") is null
            && Value(cleared, "MainModeCode") is null && Value(cleared, "SubModeCode") is null
            && Value(cleared, "ConfirmedMainFrequencyHz") is null && Value(cleared, "ConfirmedSubFrequencyHz") is null
            && Value(cleared, "ConfirmedMainModeCode") is null && Value(cleared, "ConfirmedSubModeCode") is null
            && Value(cleared, "ConfirmedSplit") is null && Value(cleared, "ConfirmedIsTransmitting") is null
            && Value(cleared, "ConfirmedTransmitVfo") is null
            && Value(cleared, "TransmitVfo") is null && !(bool)Value(cleared, "IsTransmitting")!
            && !(bool)Value(cleared, "IsConnected")!,
            "Disconnect did not clear the shared tuning state.");
        Assert(rig.FreqA == 0 && rig.FreqB == 0,
            "The OmniRig bridge retained tuning data after the radio state was cleared.");
        Assert(rig.Vfo == OmniRigRigParam.Unknown && rig.Split == OmniRigRigParam.Unknown
            && rig.GetRxFrequency() == 0 && rig.GetTxFrequency() == 0
            && rig.Tx == OmniRigRigParam.Unknown
            && mainRig.Mode == OmniRigRigParam.Unknown && subRig.Mode == OmniRigRigParam.Unknown,
            "The OmniRig bridge invented a VFO or SPLIT value after disconnect.");
        type.GetMethod("ApplySplitFromRadio", PrivateInstance)!.Invoke(model, new object[] { true });
        Assert(Value(Snapshot(), "ConfirmedSplit") is null,
            "A delayed GUI update revived SPLIT confirmation after disconnect.");
        type.GetMethod("ClearRadioReadings", PrivateInstance)!.Invoke(model, null);

        var concurrentState = Activator.CreateInstance(stateType, nonPublic: true)!;
        var mainProperty = stateType.GetProperty("MainFrequencyHz", PrivateInstance)!;
        var subProperty = stateType.GetProperty("SubFrequencyHz", PrivateInstance)!;
        using var barrier = new Barrier(3);
        void WaitForParticipants()
        {
            if (!barrier.SignalAndWait(TimeSpan.FromSeconds(10)))
                throw new TimeoutException("Concurrent tuning-state test timed out.");
        }
        Task WriteFrequency(PropertyInfo property) => Task.Run(() =>
        {
            for (var i = 1; i <= 200; i++)
            {
                WaitForParticipants();
                property.SetValue(concurrentState, i);
                WaitForParticipants();
            }
        });
        var mainWriter = WriteFrequency(mainProperty);
        var subWriter = WriteFrequency(subProperty);
        for (var i = 1; i <= 200; i++)
        {
            mainProperty.SetValue(concurrentState, null);
            subProperty.SetValue(concurrentState, null);
            WaitForParticipants();
            WaitForParticipants();
            var concurrentSnapshot = snapshotProperty.GetValue(concurrentState)!;
            Assert((int?)Value(concurrentSnapshot, "MainFrequencyHz") == i
                && (int?)Value(concurrentSnapshot, "SubFrequencyHz") == i,
                "Concurrent tuning-state updates lost a value.");
        }
        await Task.WhenAll(mainWriter, subWriter);

        var standaloneState = Activator.CreateInstance(stateType, nonPublic: true)!;
        stateType.GetProperty("MainFrequencyHz", PrivateInstance)!.SetValue(standaloneState, 7_074_000);
        stateType.GetProperty("MainModeCode", PrivateInstance)!.SetValue(standaloneState, '3');
        stateType.GetProperty("TransmitVfo", PrivateInstance)!.SetValue(standaloneState, 0);
        var standaloneConnection = new object();
        stateType.GetMethod("BeginRadioConfirmations", PrivateInstance)!
            .Invoke(standaloneState, new object?[] { standaloneConnection, false, 0, 7_074_000, null, '3', null });
        using var standaloneCat = new CatSerialConnection(new CatDiagnosticsService(
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "diagnostics")));
        var providerType = type.Assembly.GetType("FTX1Control.Services.OmniRigRadioState")!;
        var provider = Activator.CreateInstance(providerType, PrivateInstance | BindingFlags.Public, null,
            new[] { standaloneState, standaloneCat }, null)!;
        var standaloneSnapshot = (OmniRigRadioSnapshot)providerType.GetMethod("GetSnapshot", PrivateInstance)!
            .Invoke(provider, null)!;
        Assert(standaloneSnapshot.MainFrequencyHz == 7_074_000
            && standaloneSnapshot.Mode == OmniRigRigParam.Unknown
            && standaloneSnapshot.Vfo == OmniRigRigParam.Unknown && !standaloneSnapshot.IsSplitKnown
            && standaloneSnapshot.Status == OmniRigRigStatus.NotResponding,
            "The OmniRig snapshot provider invented an unconfirmed SPLIT or depended on the view model.");
        stateType.GetMethod("ConfirmSplitForConnection", PrivateInstance)!
            .Invoke(standaloneState, new object[] { standaloneConnection, false });
        standaloneSnapshot = (OmniRigRadioSnapshot)providerType.GetMethod("GetSnapshot", PrivateInstance)!
            .Invoke(provider, null)!;
        Assert(standaloneSnapshot.Vfo == OmniRigRigParam.VfoA && standaloneSnapshot.IsSplitKnown
            && standaloneSnapshot.Mode == OmniRigRigParam.CwUpper,
            "Confirmed simplex routing did not expose the receive mode.");
        foreach (var (code, expectedMode) in new[]
        {
            ('1', OmniRigRigParam.SsbLower), ('2', OmniRigRigParam.SsbUpper),
            ('3', OmniRigRigParam.CwUpper), ('4', OmniRigRigParam.Fm),
            ('5', OmniRigRigParam.Am), ('6', OmniRigRigParam.DigitalLower),
            ('7', OmniRigRigParam.CwLower), ('8', OmniRigRigParam.DigitalLower),
            ('9', OmniRigRigParam.DigitalUpper), ('A', OmniRigRigParam.Unknown),
            ('B', OmniRigRigParam.Fm), ('C', OmniRigRigParam.DigitalUpper),
            ('D', OmniRigRigParam.Am), ('E', OmniRigRigParam.Unknown),
            ('F', OmniRigRigParam.Unknown), ('H', OmniRigRigParam.Unknown),
            ('I', OmniRigRigParam.Unknown)
        })
        {
            confirmTuning.Invoke(standaloneState, new object?[] { standaloneConnection, 0, null, code });
            standaloneSnapshot = (OmniRigRadioSnapshot)providerType.GetMethod("GetSnapshot", PrivateInstance)!
                .Invoke(provider, null)!;
            Assert(standaloneSnapshot.Mode == expectedMode, $"Incorrect OmniRig mapping for CAT mode {code}.");
        }
        var frames = 0;
        standaloneCat.CatFrameLogged += _ => Interlocked.Increment(ref frames);
        for (var i = 0; i < 1000; i++)
            providerType.GetMethod("GetSnapshot", PrivateInstance)!.Invoke(provider, null);
        Assert(frames == 0, "Reading OmniRig snapshots generated CAT traffic.");
    }
    finally { model.Dispose(); }
    Console.WriteLine("Shared radio tuning state checks passed.");
    return;
}

if (args.Contains("--hdmi-tx-state-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    try
    {
        var type = typeof(MainViewModel);
        var serial = type.GetField("_callsignSerial", PrivateInstance)!.GetValue(model)!;
        var transmitting = serial.GetType().GetField("_spectrumTransmitting", PrivateInstance)!;
        var apply = type.GetMethod("ApplyAutoInformation", PrivateInstance)!;
        foreach (var (frame, expected) in new[]
        {
            ("TX", true), ("RX", false), ("TX1", true), ("TX0", false),
            ("TX2", true), ("RI00000000", false), ("RI00010000", true), ("RX", false)
        })
        {
            apply.Invoke(model, new object[] { frame });
            Assert(model.IsTransmitting == expected && (bool)transmitting.GetValue(serial)! == expected,
                $"Radio frame {frame} did not propagate its TX state to the HDMI connection.");
        }
    }
    finally
    {
        model.Dispose();
    }
    Console.WriteLine("HDMI radio TX state checks passed.");
    return;
}

if (args.Contains("--transmit-confirmation-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var state = type.GetField("_radioTuningState", PrivateInstance)!.GetValue(model)!;
    var stateType = state.GetType();
    var begin = stateType.GetMethod("BeginRadioConfirmations", PrivateInstance)!;
    var confirm = stateType.GetMethod("ConfirmTransmitState", PrivateInstance)!;
    var confirmVfo = stateType.GetMethod("ConfirmTransmitVfo", PrivateInstance)!;
    var end = stateType.GetMethod("EndRadioConfirmations", PrivateInstance)!;
    var connectionProperty = type.GetProperty("_catOperationsCancellation", PrivateInstance)!;
    var session = type.GetField("_radioSession", PrivateInstance)!.GetValue(model)!;
    var confirmation = session.GetType().GetProperty("Confirmations", PrivateInstance)!.GetValue(session)!;
    var processFrame = confirmation.GetType().GetMethod("ProcessFrame", PrivateInstance)!;
    Action<object, object[]> receive = (_, values) =>
        processFrame.Invoke(confirmation, new[] { connectionProperty.GetValue(model)!, values[0] });
    using var first = new CancellationTokenSource();
    using var second = new CancellationTokenSource();
    try
    {
        model.IsConnected = true;
        model.TransmitVfo = 0;
        connectionProperty.SetValue(model, first);
        begin.Invoke(state, new object?[] { first, false, 0, null, null, null, null });
        stateType.GetMethod("ConfirmSplitForConnection", PrivateInstance)!.Invoke(state, new object[] { first, false });
        var bridge = (IOmniRigRadioBridge)type.GetMethod("CreateOmniRigBridge", PrivateInstance)!.Invoke(model, null)!;
        var rig = new OmniRigComRig(1, new OmniRigCommandArbiter(), bridge, OmniRigRigProfile.FullTransceiver);
        Assert(rig.Tx == OmniRigRigParam.Rx, "The initial confirmed transmit state was not exposed.");
        receive.Invoke(model, new object[] { "FA014074000" });
        receive.Invoke(model, new object[] { "FB007100000" });
        receive.Invoke(model, new object[] { "MD02" });
        receive.Invoke(model, new object[] { "MD17" });
        Assert(rig.FreqA == 14_074_000 && rig.FreqB == 7_100_000
            && bridge.GetSnapshot().MainMode == OmniRigRigParam.SsbUpper
            && bridge.GetSnapshot().SubMode == OmniRigRigParam.CwLower
            && model.MainFrequencyHz is null && model.MainModeCode is null,
            "CAT tuning confirmations did not precede the UI dispatcher.");
        receive.Invoke(model, new object[] { "FA014075000" });
        receive.Invoke(model, new object[] { "MD03" });
        type.GetMethod("ApplyAutoInformation", PrivateInstance)!.Invoke(model, new object[] { "FA014074000" });
        type.GetMethod("ApplyAutoInformation", PrivateInstance)!.Invoke(model, new object[] { "MD02" });
        Assert(rig.FreqA == 14_075_000 && bridge.GetSnapshot().MainMode == OmniRigRigParam.CwUpper,
            "Delayed GUI updates overwrote newer CAT tuning confirmations.");
        receive.Invoke(model, new object[] { "IF00000003725000+015010402002" });
        receive.Invoke(model, new object[] { "OI00000007100000+000000200002" });
        Assert(rig.FreqA == 3_725_000 && rig.FreqB == 7_100_000
            && bridge.GetSnapshot().MainMode == OmniRigRigParam.Fm
            && bridge.GetSnapshot().SubMode == OmniRigRigParam.SsbUpper,
            "IF/OI frames did not atomically confirm frequency and mode.");
        receive.Invoke(model, new object[] { "FAinvalid" });
        receive.Invoke(model, new object[] { "MD0Z" });
        Assert(rig.FreqA == 3_725_000 && bridge.GetSnapshot().MainMode == OmniRigRigParam.Fm,
            "Invalid CAT frames changed confirmed tuning.");
        receive.Invoke(model, new object[] { "TX1" });
        Assert(rig.Tx == OmniRigRigParam.Tx && !model.IsTransmitting,
            "Confirmed TX was not updated before the UI dispatcher.");
        receive.Invoke(model, new object[] { "FT1" });
        Assert(rig.Vfo == OmniRigRigParam.VfoB && model.TransmitVfo == 0,
            "Confirmed FT was not updated before the UI dispatcher.");
        receive.Invoke(model, new object[] { "FT9" });
        Assert(rig.Vfo == OmniRigRigParam.VfoB, "An invalid FT frame changed confirmed routing.");
        receive.Invoke(model, new object[] { "ST1" });
        Assert(rig.Split == OmniRigRigParam.SplitOn && !model.IsSplitActive,
            "Confirmed SPLIT was not updated before the UI dispatcher.");
        receive.Invoke(model, new object[] { "ST0" });
        type.GetMethod("ApplyAutoInformation", PrivateInstance)!.Invoke(model, new object[] { "ST1" });
        Assert(rig.Split == OmniRigRigParam.SplitOff && model.IsSplitActive,
            "A delayed UI update overwrote a newer SPLIT confirmation.");
        receive.Invoke(model, new object[] { "RI00000000" });
        Assert(rig.Tx == OmniRigRigParam.Rx, "A radio RI RX frame did not confirm receive.");
        receive.Invoke(model, new object[] { "RI00010000" });
        Assert(rig.Tx == OmniRigRigParam.Tx, "A radio RI TX frame did not confirm transmit.");
        receive.Invoke(model, new object[] { "TX9" });
        Assert(rig.Tx == OmniRigRigParam.Tx, "An invalid TX frame changed confirmed state.");
        receive.Invoke(model, new object[] { "rx" });
        Assert(rig.Tx == OmniRigRigParam.Rx, "A radio RX event did not confirm receive.");
        receive.Invoke(model, new object[] { "TX2" });
        Assert(rig.Tx == OmniRigRigParam.Tx, "A TX2 frame did not confirm transmit.");
        receive.Invoke(model, new object[] { "RI00090000" });
        Assert(rig.Tx == OmniRigRigParam.Tx, "An invalid RI frame changed confirmed state.");
        begin.Invoke(state, new object?[] { second, false, 0, null, null, null, null });
        connectionProperty.SetValue(model, second);
        confirm.Invoke(state, new object[] { first, true });
        confirmVfo.Invoke(state, new object[] { first, 1 });
        stateType.GetMethod("ConfirmTuningForConnection", PrivateInstance)!
            .Invoke(state, new object?[] { first, 0, 14_200_000, '1' });
        stateType.GetMethod("ConfirmSplitForConnection", PrivateInstance)!.Invoke(state, new object[] { first, true });
        end.Invoke(state, new object[] { first });
        Assert(rig.Split == OmniRigRigParam.Unknown, "The new connection reused a stale SPLIT confirmation.");
        Assert(rig.FreqA == 0 && bridge.GetSnapshot().MainMode == OmniRigRigParam.Unknown,
            "A new connection reused stale tuning confirmations.");
        receive.Invoke(model, new object[] { "ST0" });
        Assert(rig.Tx == OmniRigRigParam.Rx && rig.Vfo == OmniRigRigParam.VfoA,
            "A previous connection changed the current TX or FT confirmation.");
        receive.Invoke(model, new object[] { "FA014250000" });
        receive.Invoke(model, new object[] { "MD02" });
        end.Invoke(state, new object[] { second });
        receive.Invoke(model, new object[] { "TX" });
        receive.Invoke(model, new object[] { "FA014260000" });
        type.GetMethod("ApplyAutoInformation", PrivateInstance)!.Invoke(model, new object[] { "FA014250000" });
        type.GetMethod("ApplyAutoInformation", PrivateInstance)!.Invoke(model, new object[] { "MD02" });
        type.GetMethod("ApplyAutoInformation", PrivateInstance)!.Invoke(model, new object[] { "ST1" });
        Assert(rig.Tx == OmniRigRigParam.Unknown && rig.Vfo == OmniRigRigParam.Unknown,
            "An ended connection revived confirmed radio state.");
        Assert(rig.FreqA == 0 && rig.Split == OmniRigRigParam.Unknown
            && bridge.GetSnapshot().MainMode == OmniRigRigParam.Unknown,
            "An ended connection retained or revived tuning confirmations.");
    }
    finally
    {
        connectionProperty.SetValue(model, null);
        model.Dispose();
    }
    Console.WriteLine("Independent transmit confirmation checks passed.");
    return;
}

if (args.Contains("--cat-scheduler-only"))
{
    using var gate = new SemaphoreSlim(1, 1);
    using var connection = new CancellationTokenSource();
    using var diagnostics = new CatDiagnosticsService(Path.Combine(Path.GetTempPath(), "FTX1Control-tests",
        Guid.NewGuid().ToString("N"), "diagnostics"));
    var schedulerType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.CatOperationScheduler")!;
    var timeoutCount = 0;
    var scheduler = Activator.CreateInstance(schedulerType, PrivateInstance | BindingFlags.Public, null,
        new object[] { gate, diagnostics, new Action<TimeoutException, CancellationTokenSource>((_, _) => timeoutCount++) },
        null)!;
    var serviceType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.RadioCommandService")!;
    var service = Activator.CreateInstance(serviceType, PrivateInstance | BindingFlags.Public, null,
        new[] { scheduler }, null)!;
    var serviceConnection = serviceType.GetProperty("Connection", PrivateInstance)!;
    serviceConnection.SetValue(service, connection);
    var run = serviceType.GetMethod("RunAsync", PrivateInstance)!.MakeGenericMethod(typeof(int));
    var tryRun = serviceType.GetMethod("TryRunAsync", PrivateInstance)!;
    var waiterCount = schedulerType.GetProperty("WaiterCount", PrivateInstance)!;
    Task<int> Enqueue(Func<Task<int>> action, CancellationToken token, string source) =>
        (Task<int>)run.Invoke(service, new object?[] { action, token, null, source })!;

    var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var order = new ConcurrentQueue<string>();
    var first = Enqueue(async () =>
    {
        order.Enqueue(diagnostics.CurrentOperationSource!);
        started.SetResult(true);
        await release.Task;
        return 1;
    }, CancellationToken.None, "client-a");
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    var second = Enqueue(() =>
    {
        order.Enqueue(diagnostics.CurrentOperationSource!);
        return Task.FromResult(2);
    }, CancellationToken.None, "client-b");
    Assert((int)waiterCount.GetValue(scheduler)! == 1, "The second operation was not queued.");
    var skipped = (Task<bool>)tryRun.Invoke(service,
        new object[] { (Action)(() => throw new InvalidOperationException("Poll must be skipped.")),
            CancellationToken.None, "poll" })!;
    Assert(!await skipped, "A poll did not yield to an active command.");
    using var cancelled = new CancellationTokenSource();
    var cancelledTask = Enqueue(() => Task.FromResult(3), cancelled.Token, "cancelled");
    cancelled.Cancel();
    try { await cancelledTask; throw new InvalidOperationException("Queued cancellation was not propagated."); }
    catch (OperationCanceledException) { }
    release.SetResult(true);
    Assert(await first == 1 && await second == 2 && order.SequenceEqual(new[] { "client-a", "client-b" }),
        "Serialized commands lost their order or diagnostic sources.");
    Assert((int)waiterCount.GetValue(scheduler)! == 0 && gate.CurrentCount == 1,
        "The scheduler did not restore its queue and gate.");
    var timeout = Enqueue(() => throw new TimeoutException("test"), CancellationToken.None, "timeout");
    try { await timeout; throw new InvalidOperationException("Timeout was not propagated."); }
    catch (TimeoutException) { }
    Assert(timeoutCount == 1 && gate.CurrentCount == 1, "Timeout handling did not restore the gate.");
    serviceConnection.SetValue(service, null);
    try
    {
        _ = Enqueue(() => Task.FromResult(4), CancellationToken.None, "disconnected");
        throw new InvalidOperationException("Disconnected commands were accepted.");
    }
    catch (TargetInvocationException exception) when (exception.InnerException is InvalidOperationException) { }
    using var cancelledConnection = new CancellationTokenSource();
    serviceConnection.SetValue(service, cancelledConnection);
    cancelledConnection.Cancel();
    try
    {
        await Enqueue(() => Task.FromResult(5), CancellationToken.None, "cancelled-connection");
        throw new InvalidOperationException("A cancelled connection accepted a command.");
    }
    catch (OperationCanceledException) { }
    serviceConnection.SetValue(service, null);
    var beginConnection = serviceType.GetMethod("BeginConnection", PrivateInstance)!;
    var cancelConnection = serviceType.GetMethod("CancelConnection", PrivateInstance)!;
    var endConnection = serviceType.GetMethod("EndConnection", PrivateInstance)!;
    var ownedConnection = (CancellationTokenSource)beginConnection.Invoke(service, null)!;
    var ownedToken = ownedConnection.Token;
    Assert(ReferenceEquals(serviceConnection.GetValue(service), ownedConnection),
        "The command service did not own its new connection.");
    try
    {
        beginConnection.Invoke(service, null);
        throw new InvalidOperationException("A second command connection was accepted.");
    }
    catch (TargetInvocationException exception) when (exception.InnerException is InvalidOperationException) { }
    cancelConnection.Invoke(service, null);
    Assert(ownedToken.IsCancellationRequested, "Cancelling the command connection did not cancel its token.");
    endConnection.Invoke(service, null);
    Assert(serviceConnection.GetValue(service) is null, "The command connection was not cleared.");
    var reconnected = (CancellationTokenSource)beginConnection.Invoke(service, null)!;
    Assert(!ReferenceEquals(reconnected, ownedConnection)
        && !reconnected.IsCancellationRequested
        && await Enqueue(() => Task.FromResult(6), CancellationToken.None, "reconnected") == 6,
        "A new command connection did not work independently of the old one.");
    cancelConnection.Invoke(service, null);
    endConnection.Invoke(service, null);
    Console.WriteLine("Independent radio command service and CAT scheduler checks passed.");
    return;
}

if (args.Contains("--omnirig-bridge-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var connectionProperty = type.GetProperty("_catOperationsCancellation", PrivateInstance)!;
    var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
    using var connection = new CancellationTokenSource();
    var gateHeld = false;
    try
    {
        connectionProperty.SetValue(model, connection);
        var bridge = (IOmniRigRadioBridge)type.GetMethod("CreateOmniRigBridge", PrivateInstance)!
            .Invoke(model, null)!;
        gate.Wait();
        gateHeld = true;
        var call = Task.Run(() =>
        {
            var previous = SynchronizationContext.Current;
            SynchronizationContext.SetSynchronizationContext(new QueuedOnlySynchronizationContext());
            try { return bridge.SetFrequency(OmniRigCommandSource.Rig2, 0, 14_250_000); }
            finally { SynchronizationContext.SetSynchronizationContext(previous); }
        });
        Assert(SpinWait.SpinUntil(() => CatWaiterCount(model) == 1, TimeSpan.FromSeconds(5)),
            "The OmniRig command did not use the shared CAT gate.");
        gate.Release();
        gateHeld = false;
        Assert(call.Wait(TimeSpan.FromSeconds(5)), "The OmniRig command deadlocked on a synchronization context.");
        Assert(!call.GetAwaiter().GetResult(), "The bridge accepted a command with no open CAT port.");
        var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
        Assert(cat.Diagnostics.GetRecentEvents().Any(item => item.Event == "operation.queued"
                && item.Source == "OmniRig.Rig2.SetFrequency"),
            "The OmniRig rig identity did not reach the shared CAT command service.");
    }
    finally
    {
        if (gateHeld) gate.Release();
        connectionProperty.SetValue(model, null);
        model.Dispose();
    }
    Console.WriteLine("Independent OmniRig command bridge checks passed.");
    return;
}

if (args.Contains("--omnirig-settings-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-OmniRig-" + Guid.NewGuid().ToString("N"));
    var path = Path.Combine(directory, "settings.json");
    try
    {
        var store = new OmniRigSettingsStore(path);
        Directory.CreateDirectory(directory);
        File.WriteAllText(path, "{}");
        var defaults = store.Load();
        Assert(defaults.Rig1Priority == 30 && defaults.Rig2Priority == 20,
            "Existing settings without rig priorities did not use the expected defaults.");
        File.WriteAllText(path, "{\"Mode\":0,\"ArbitrationEnabled\":true}");
        Assert(!store.Load().ArbitrationEnabled,
            "A legacy Compatibility configuration did not preserve its unrestricted behavior.");
        store.Save(store.Load());
        Assert(!store.Load().ArbitrationEnabled && store.Load().Mode == OmniRigServerMode.Compatibility,
            "Saving migrated Compatibility settings did not canonicalize the legacy mode.");
        File.WriteAllText(path, "{\"Mode\":1,\"ArbitrationEnabled\":true}");
        Assert(store.Load().ArbitrationEnabled,
            "A legacy Enhanced configuration did not preserve enabled arbitration.");
        store.Save(store.Load());
        Assert(store.Load().ArbitrationEnabled && store.Load().Mode == OmniRigServerMode.Enhanced,
            "Saving migrated Enhanced settings did not canonicalize the legacy mode.");
        File.WriteAllText(path, "{\"Mode\":1,\"ArbitrationEnabled\":false}");
        Assert(!store.Load().ArbitrationEnabled,
            "A disabled legacy arbitration checkbox became enabled during migration.");
        var settings = new OmniRigSettings(Enabled: true, AutomaticStartup: false, StartMinimized: true,
            KeepInSystemTray: false, Mode: OmniRigServerMode.Enhanced, ArbitrationEnabled: true,
            Rig1Profile: OmniRigRigProfile.MainReceiver, Rig2Profile: OmniRigRigProfile.Disabled,
            RegistrationBackupPath: "preserved", Rig1Priority: 5, Rig2Priority: 70);
        store.Save(settings);
        var original = File.ReadAllText(path);
        var model = CreateIsolatedModel(store);
        Assert(File.ReadAllText(path) == original, "Loading OmniRig settings must not rewrite them.");
        Assert(!model.IsOmniRigServerEnabled && !string.IsNullOrEmpty(model.OmniRigSettingsError),
            "The unfinished server must remain disabled and report the saved enabled setting.");
        Assert(!model.OmniRigAutomaticStartup && model.StartMinimizedToSystemTray && !model.MinimizeToSystemTray
            && model.OmniRigArbitrationEnabled
            && model.OmniRigRig1ProfileIndex == (int)settings.Rig1Profile
            && model.OmniRigRig2ProfileIndex == (int)settings.Rig2Profile,
            "Loading OmniRig settings must preserve all configured options.");
        var arbiter = typeof(MainViewModel).GetField("_omniRigCommandArbiter", PrivateInstance)!.GetValue(model)!;
        Assert((int)arbiter.GetType().GetField("_rig1Priority", PrivateInstance)!.GetValue(arbiter)! == 5
            && (int)arbiter.GetType().GetField("_rig2Priority", PrivateInstance)!.GetValue(arbiter)! == 70,
            "Configured rig priorities were not applied to the arbiter.");
        model.StartMinimizedToSystemTray = false;
        var saved = store.Load();
        Assert(!saved.Enabled && !saved.StartMinimized && saved.RegistrationBackupPath == "preserved"
            && saved.Rig1Priority == 5 && saved.Rig2Priority == 70,
            "An explicit settings change must save the disabled server and preserve unrelated settings.");
        Console.WriteLine("OmniRig settings initialization checks passed.");
    }
    finally
    {
        if (File.Exists(path)) File.Delete(path);
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
    return;
}

static object CreateOsdContent(Type assemblyType, string functionName, string value, string unit, long sequence,
    bool isTuning = false, int? frequencyHz = null, char? modeCode = null, bool refreshOnly = false,
    object? filters = null, bool isFilterOverride = false, string? activeFilterParameter = null,
    bool filterOverrideEnded = false, string? encoderAction = null, string? encoderOverrideFunction = null,
    string valueKind = "Level", bool isTuningLocked = false)
{
    var assembly = assemblyType.Assembly;
    var valueType = assembly.GetType("FTX1Control.Services.EncoderOsdValue")!;
    var kindType = assembly.GetType("FTX1Control.Services.EncoderOsdValueKind")!;
    var contentType = assembly.GetType("FTX1Control.Services.EncoderOsdContent")!;
    var valueObject = Activator.CreateInstance(valueType,
        new[] { (object)value, unit, Enum.Parse(kindType, valueKind) })!;
    return Activator.CreateInstance(contentType,
        new object?[]
        {
            functionName, valueObject, sequence, refreshOnly, frequencyHz, modeCode, isTuning,
            filters, isFilterOverride, activeFilterParameter, filterOverrideEnded,
            encoderAction, encoderOverrideFunction, isTuningLocked
        })!;
}

static object CreateSsbHoverProfile()
{
    var assembly = typeof(MainViewModel).Assembly;
    var detectorType = assembly.GetType("FTX1Control.Services.SsbSignalDetector")!;
    var frameType = assembly.GetType("FTX1Control.Services.FtxSpectrumFrame")!;
    var modeType = assembly.GetType("FTX1Control.Services.SsbMode")!;
    var optionsType = assembly.GetType("FTX1Control.Services.SsbDetectorOptions")!;
    var detector = Activator.CreateInstance(detectorType, nonPublic: true)!;
    var options = optionsType.GetConstructors().Single().Invoke(
        optionsType.GetConstructors().Single().GetParameters().Select(p => p.DefaultValue).ToArray());
    var now = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    for (int tick = 0; tick <= 20; tick++)
    {
        var data = new byte[2048];
        for (int i = 0; i < data.Length; i++)
        {
            var frequency = 14_200_000 + (i - 1024) * 48000d / 2048;
            var offset = frequency - 14_198_200;
            var db = offset >= 0 && offset <= 3000 ? -94 - offset / 500 : -120;
            data[i] = (byte)Math.Round((db + 160) * 255 / 128);
        }
        var frame = Activator.CreateInstance(frameType, new object[]
            { (ushort)1, (ushort)1, (uint)tick, 1u, 0ul, 14_200_000ul, 48000u, (ushort)2048, data, true })!;
        detectorType.GetMethod("Process", PrivateInstance)!.Invoke(detector,
            new object[] { frame, Enum.Parse(modeType, "Usb"), 50, now.AddMilliseconds(tick * 250), options, true });
    }
    return detectorType.GetMethod("GetProfile", PrivateInstance)!.Invoke(detector, null)!;
}

static Window? SsbTooltip(Control graph) =>
    (Window?)graph.GetType().GetProperty("TooltipWindow", PrivateInstance)!.GetValue(graph);

static bool SsbTooltipOpen(Control graph) => SsbTooltip(graph)?.IsVisible == true;

static string? SsbTooltipText(Control graph) => SsbTooltipOpen(graph)
    ? (string?)SsbTooltip(graph)!.GetType().GetProperty("DiagnosticText", PrivateInstance)!.GetValue(SsbTooltip(graph))
    : null;

static string[] ReadGZipLines(string path)
{
    using var stream = File.OpenRead(path);
    using var gzip = new GZipStream(stream, CompressionMode.Decompress);
    using var reader = new StreamReader(gzip);
    var lines = new List<string>();
    while (reader.ReadLine() is { } line)
        lines.Add(line);
    return lines.ToArray();
}

static int CountGZipLines(string path)
{
    using var stream = File.OpenRead(path);
    using var gzip = new GZipStream(stream, CompressionMode.Decompress);
    using var reader = new StreamReader(gzip);
    var lines = 0;
    while (reader.ReadLine() is not null)
        lines++;
    return lines;
}

if (args.Contains("--ssb-acquisition-lifecycle-only"))
{
    var sessionRoot = Path.Combine(Path.GetTempPath(),
        "FTX1Control-ssb-acquisition-" + Guid.NewGuid().ToString("N"));
    Directory.CreateDirectory(sessionRoot);
    var assembly = typeof(MainViewModel).Assembly;
    var serviceType = assembly.GetType("FTX1Control.Services.SsbAcquisitionService")!;
    var settingsType = assembly.GetType("FTX1Control.Services.SsbAcquisitionSettings")!;
    var settingsConstructor = settingsType.GetConstructors(PrivateInstance | BindingFlags.Public)
        .OrderByDescending(constructor => constructor.GetParameters().Length).First();
    var settings = settingsConstructor.Invoke(settingsConstructor.GetParameters().Select(parameter =>
        parameter.Name?.ToLowerInvariant() switch
        {
            "outputfolder" => (object?)sessionRoot,
            "maximumsessiongigabytes" => 0,
            "compressdata" => true,
            _ => parameter.DefaultValue
        }).ToArray());
    var service = Activator.CreateInstance(serviceType,
        BindingFlags.Instance | BindingFlags.NonPublic, null,
        new object[] { settings, CompressionLevel.Fastest }, null)!;
    var snapshots = new List<object>();
    var changed = serviceType.GetEvent("StatsChanged", PrivateInstance)!;
    var delegateType = changed.EventHandlerType!;
    var delegateParameter = Expression.Parameter(delegateType.GetMethod("Invoke")!.GetParameters()[0].ParameterType);
    var addSnapshot = typeof(List<object>).GetMethod(nameof(List<object>.Add))!;
    var callback = Expression.Lambda(delegateType,
        Expression.Call(Expression.Constant(snapshots), addSnapshot,
            Expression.Convert(delegateParameter, typeof(object))), delegateParameter).Compile();
    changed.GetAddMethod(nonPublic: true)!.Invoke(service, new object[] { callback });
    var start = serviceType.GetMethod("StartAsync", PrivateInstance)!;
    var stop = serviceType.GetMethod("StopAsync", PrivateInstance)!;
    var observe = serviceType.GetMethod("Observe", PrivateInstance)!;
    var recordAnnotation = serviceType.GetMethod("RecordAnnotation", PrivateInstance)!;
    var recordAutomaticEvent = serviceType.GetMethod("RecordAutomaticEvent", PrivateInstance)!;
    var getStats = serviceType.GetMethod("GetStats", PrivateInstance)!;
    var frameType = assembly.GetType("FTX1Control.Services.FtxSpectrumFrame")!;
    var analysisType = assembly.GetType("FTX1Control.Services.SsbAcquisitionAnalysis")!;
    var analysisFactoryType = typeof(Func<>).MakeGenericType(analysisType);
    var tryRecordAnalysis = serviceType.GetMethod("TryRecordAnalysis", PrivateInstance, null,
        new[] { analysisFactoryType }, null)!;
    var recordAnalysis = serviceType.GetMethod("RecordAnalysis", PrivateInstance, null,
        new[] { analysisType }, null)!;
    var temporalStatisticsType = assembly.GetType("FTX1Control.Services.SsbTemporalDiagnosticsSnapshot")!;
    var temporalFrameType = assembly.GetType("FTX1Control.Services.SsbTemporalFrame")!;
    var temporalOptionsType = assembly.GetType("FTX1Control.Services.SsbTemporalOptions")!;
    var detectionType = assembly.GetType("FTX1Control.Services.SsbDetection")!;
    var candidateType = assembly.GetType("FTX1Control.Services.SsbCandidateDiagnostics")!;
    var detectionArray = Array.CreateInstance(detectionType, 0);
    var candidateArray = Array.CreateInstance(candidateType, 0);
    var temporalOptionsConstructor = temporalOptionsType.GetConstructors(PrivateInstance | BindingFlags.Public)
        .OrderByDescending(constructor => constructor.GetParameters().Length).First();
    var temporalOptions = temporalOptionsConstructor.Invoke(
        temporalOptionsConstructor.GetParameters().Select(parameter => parameter.DefaultValue).ToArray());
    var temporalFrameConstructor = temporalFrameType.GetConstructors(PrivateInstance | BindingFlags.Public)
        .OrderByDescending(constructor => constructor.GetParameters().Length).First();
    var temporalStatisticsConstructor = temporalStatisticsType.GetConstructors(PrivateInstance | BindingFlags.Public)
        .OrderByDescending(constructor => constructor.GetParameters().Length).First();
    long sequence = 0;
    object MakeFrame(bool trusted)
    {
        var frameSequence = Interlocked.Increment(ref sequence);
        var data = new byte[4096];
        for (var index = 0; index < data.Length; index++)
            data[index] = (byte)((index + frameSequence) % 256);
        return Activator.CreateInstance(frameType, new object[]
        {
            (ushort)1, (ushort)0, (uint)frameSequence, 7u,
            (ulong)Stopwatch.GetTimestamp(), 14_200_000ul, 48_000u, (ushort)4096, data, trusted
        })!;
    }
    object MakeTemporalSnapshot(int historyCount)
    {
        var history = Array.CreateInstance(temporalFrameType, historyCount);
        var frame = MakeFrame(trusted: true);
        for (var index = 0; index < historyCount; index++)
        {
            history.SetValue(temporalFrameConstructor.Invoke(new object[]
            {
                DateTime.UtcNow.AddMilliseconds(-50L * (historyCount - index)), frame
            }), index);
        }
        return temporalStatisticsConstructor.Invoke(new object[]
        {
            temporalOptions, history, candidateArray, 20d, 12, 1d, 4096L
        });
    }
    object MakeAnalysis(long id, object? temporalStatistics = null) =>
        Activator.CreateInstance(analysisType, new object?[]
    {
        "analysis-check-" + id, "", DateTime.UtcNow, Stopwatch.GetTimestamp(), "test-config",
        "frame-check-" + id, null, detectionArray, candidateArray, temporalStatistics
    })!;
    object Snapshot() => getStats.Invoke(service, null)!;
    string SessionId(object snapshot) =>
        (string)snapshot.GetType().GetProperty("SessionId")!.GetValue(snapshot)!;
    string State(object snapshot) =>
        snapshot.GetType().GetProperty("Status")!.GetValue(snapshot)!.ToString()!;
    long Number(object snapshot, string property) =>
        (long)snapshot.GetType().GetProperty(property)!.GetValue(snapshot)!;
    TimeSpan Duration(object snapshot) =>
        (TimeSpan)snapshot.GetType().GetProperty("Duration")!.GetValue(snapshot)!;
    async Task<bool> StartSessionAsync()
    {
        var task = (Task<bool>)start.Invoke(service, new[] { settings })!;
        return await task.ConfigureAwait(false);
    }
    async Task StopSessionAsync()
    {
        var task = (Task)stop.Invoke(service, new object[] { "lifecycle test" })!;
        await task.ConfigureAwait(false);
    }
    string? previousSession = null;
    var totalFftFrames = 0;
    var finalizationDurations = new List<double>();
    var stressProducersRunning = 0;
    var stressBurst = 0;
    Task[] stressProducers = [];
    Task? stressFinalization = null;

    try
    {
        var initialTemporalSnapshot = MakeTemporalSnapshot(256);
        var baselinePath = Path.Combine(sessionRoot, "baseline-full-history.jsonl.gz");
        var baselineOptions = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            Converters = { new JsonStringEnumConverter() }
        };
        var baselineStarted = Stopwatch.GetTimestamp();
        long baselineLogicalBytes = 0;
        using (var baselineFile = new FileStream(baselinePath, FileMode.CreateNew, FileAccess.Write))
        using (var baselineGzip = new GZipStream(baselineFile, CompressionLevel.SmallestSize))
        using (var baselineWriter = new StreamWriter(baselineGzip, new UTF8Encoding(false), 65536))
        {
            for (var index = 0; index < 16; index++)
            {
                var legacyAnalysis = MakeAnalysis(index, initialTemporalSnapshot);
                var json = JsonSerializer.Serialize(legacyAnalysis, analysisType, baselineOptions);
                baselineLogicalBytes += Encoding.UTF8.GetByteCount(json) + Environment.NewLine.Length;
                await baselineWriter.WriteLineAsync(json);
            }
        }
        var baselineElapsed = Stopwatch.GetElapsedTime(baselineStarted);
        var baselineCompressedBytes = new FileInfo(baselinePath).Length;
        File.Delete(baselinePath);

        var firstStartedAt = Stopwatch.GetTimestamp();
        Assert(await StartSessionAsync(), "The first acquisition session failed to start.");
        var firstRecording = Snapshot();
        Assert(State(firstRecording) == "Recording" && !string.IsNullOrEmpty(SessionId(firstRecording)),
            "The first session did not publish its Recording state and session ID.");
        Assert(await Task.Run(() =>
        {
            for (var index = 0; index < 16; index++)
            {
                observe.Invoke(service, new[] { MakeFrame(trusted: true), (object)false });
                recordAnalysis.Invoke(service, new[] { MakeAnalysis(index, initialTemporalSnapshot) });
                Thread.Sleep(200);
            }
            return true;
        }), "Failed to feed the short session.");
        Assert((bool)recordAnnotation.Invoke(service, new object?[]
        {
            "MARK", 14_200_000L, "USB", 0, null, true, detectionArray, candidateArray, null, null
        })!, "The operator annotation was not accepted into the short-session queue.");
        Assert((bool)recordAutomaticEvent.Invoke(service, new[]
        {
            (object)new { EventId = "event-short-session", Kind = "synthetic" }
        })!, "The automatic event was not accepted into the short-session queue.");
        observe.Invoke(service, new[] { MakeFrame(trusted: false), (object)false });
        var runningSnapshot = Snapshot();
        Assert(Duration(runningSnapshot) >= TimeSpan.FromSeconds(3)
            && Duration(runningSnapshot) >= Stopwatch.GetElapsedTime(firstStartedAt) - TimeSpan.FromMilliseconds(250),
            "Session duration did not advance from its monotonic start timestamp.");

        var firstSession = SessionId(runningSnapshot);
        var finalizingStarted = Stopwatch.GetTimestamp();
        var stopTask = (Task)stop.Invoke(service, new object[] { "short-session test" })!;
        var finalizingSnapshot = Snapshot();
        Assert(State(finalizingSnapshot) == "Finalizing",
            "STOP did not synchronously publish Finalizing.");
        var stoppedDuration = Duration(finalizingSnapshot);
        var factoryCalls = 0;
        Func<object> deferredAnalysisFactory = () =>
        {
            Interlocked.Increment(ref factoryCalls);
            return MakeAnalysis(999);
        };
        var invokeFactory = Expression.Call(Expression.Constant(deferredAnalysisFactory),
            typeof(Func<object>).GetMethod(nameof(Func<object>.Invoke))!);
        var typedAnalysisFactory = Expression.Lambda(analysisFactoryType,
            Expression.Convert(invokeFactory, analysisType)).Compile();
        Assert(!(bool)tryRecordAnalysis.Invoke(service, new[] { typedAnalysisFactory })! && factoryCalls == 0,
            "A delayed analysis callback generated a diagnostic case after STOP.");
        var rejectedStart = await (Task<bool>)start.Invoke(service, new[] { settings })!;
        Assert(!rejectedStart && State(Snapshot()) == "Finalizing",
            "A new session was accepted before finalization completed.");
        await Task.Delay(100);
        Assert(Duration(Snapshot()) == stoppedDuration,
            "Session duration continued increasing while finalization was in progress.");
        await stopTask.ConfigureAwait(false);
        var firstFinalSnapshot = Snapshot();
        var firstStages = ((IEnumerable)firstFinalSnapshot.GetType().GetProperty("FinalizationStages")!
            .GetValue(firstFinalSnapshot)!).Cast<object>().ToArray();
        finalizationDurations.Add(Stopwatch.GetElapsedTime(finalizingStarted).TotalMilliseconds);
        Assert(State(firstFinalSnapshot) == "Standby"
            && Number(firstFinalSnapshot, "FftFrameCount") == 16
            && Number(firstFinalSnapshot, "AcceptedFftFrames") == 16
            && Number(firstFinalSnapshot, "AcceptedAnalyses") == 16
            && Number(firstFinalSnapshot, "WrittenAnalyses") == 16
            && Number(firstFinalSnapshot, "AcceptedSnapshots") == 16
            && Number(firstFinalSnapshot, "WrittenSnapshots") == 16
            && Number(firstFinalSnapshot, "AcceptedSnapshotHistoryFrames") == 16 * 256
            && Number(firstFinalSnapshot, "WrittenSnapshotHistoryFrames") == 256
            && Number(firstFinalSnapshot, "AcceptedEvents") == 1
            && Number(firstFinalSnapshot, "AutomaticEventCount") == 1
            && Number(firstFinalSnapshot, "LostFftFrames") == 1
            && Number(firstFinalSnapshot, "PendingFftFrames") == 0
            && Number(firstFinalSnapshot, "PendingAnalyses") == 0
            && Number(firstFinalSnapshot, "PendingEvents") == 0
            && Number(firstFinalSnapshot, "InFlightWrites") == 0,
            "The short session did not drain all accepted records/snapshots or return cleanly to Standby.");

        var sessionDirectory = Path.Combine(sessionRoot, firstSession);
        var readerType = assembly.GetType("FTX1Control.Services.SsbAcquisitionSessionReader")!;
        var reader = Activator.CreateInstance(readerType,
            BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { sessionDirectory }, null)!;
        var readFrames = (IEnumerable)readerType.GetMethod("ReadSpectrumFrames", PrivateInstance)!
            .Invoke(reader, new object[] { true })!;
        var writtenFrameCount = readFrames.Cast<object>().Count();
        Assert(writtenFrameCount == 16,
            $"Short-session output is incomplete: expected 16 FFT records, found {writtenFrameCount}.");
        Assert(CountGZipLines(Path.Combine(sessionDirectory, "analysis.jsonl.gz")) == 16
            && File.ReadAllLines(Path.Combine(sessionDirectory, "annotations.jsonl")).Length == 1
            && CountGZipLines(Path.Combine(sessionDirectory, "events.jsonl.gz")) == 1,
            "The short session did not persist its accepted analyses, annotation and event.");
        var temporalHistoryFrameCounts = ReadGZipLines(Path.Combine(sessionDirectory, "snapshots", "diagnostics.jsonl.gz"))
            .Select(line => JsonDocument.Parse(line))
            .Select(document =>
            {
                using (document)
                    return document.RootElement.GetProperty("temporalStatistics")
                        .GetProperty("history").GetArrayLength();
            }).ToArray();
        Assert(temporalHistoryFrameCounts.Sum() == 256 && temporalHistoryFrameCounts.Count(count => count > 0) == 1,
            "Repeated analysis snapshots duplicated the same 256-frame temporal history.");
        var optimizedAnalysisBytes = new FileInfo(Path.Combine(sessionDirectory, "analysis.jsonl.gz")).Length;
        Console.WriteLine($"HISTORY_SERIALIZATION baselineFullHistoryMs={baselineElapsed.TotalMilliseconds:F1} "
            + $"baselineLogicalBytes={baselineLogicalBytes} baselineGzipBytes={baselineCompressedBytes} "
            + $"optimizedFinalizationMs={finalizationDurations[0]:F1} optimizedAnalysisGzipBytes={optimizedAnalysisBytes}.");
        using (var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(sessionDirectory, "manifest.json"))))
        {
            var root = manifest.RootElement;
            Assert(root.GetProperty("status").GetString() == "completed"
                && root.GetProperty("sessionId").GetString() == firstSession
                && root.TryGetProperty("applicationVersion", out _),
                "The completed manifest lost its session ID, completion state, or original metadata.");
        }

        var priorSnapshot = snapshots.Where(item => SessionId(item) == firstSession)
            .OrderBy(item => (long)item.GetType().GetProperty("Revision")!.GetValue(item)!)
            .First(item => State(item) == "Recording");
        long latestRevision = (long)Snapshot().GetType().GetProperty("Revision")!.GetValue(Snapshot())!;
        for (var cycle = 0; cycle < 10; cycle++)
        {
            Assert(await StartSessionAsync(), $"Rapid cycle {cycle + 1} failed to start.");
            var currentId = SessionId(Snapshot());
            Assert(currentId != firstSession && currentId != previousSession,
                "Session identifiers were reused across recording cycles.");
            for (var index = 0; index < 12; index++)
            {
                observe.Invoke(service, new[] { MakeFrame(trusted: true), (object)false });
                recordAnalysis.Invoke(service, new[] { MakeAnalysis(100 + cycle * 12 + index) });
            }
            var finalizingAt = Stopwatch.GetTimestamp();
            await StopSessionAsync();
            finalizationDurations.Add(Stopwatch.GetElapsedTime(finalizingAt).TotalMilliseconds);
            var completed = Snapshot();
            Assert(State(completed) == "Standby"
                && Number(completed, "FftFrameCount") == 12
                && Number(completed, "PendingFftFrames") == 0
                && Number(completed, "PendingAnalyses") == 0
                && Number(completed, "InFlightWrites") == 0,
                $"Rapid cycle {cycle + 1} did not write and drain all accepted records.");
            var currentDirectory = Path.Combine(sessionRoot, currentId);
            var currentReader = Activator.CreateInstance(readerType,
                BindingFlags.Instance | BindingFlags.NonPublic, null, new object[] { currentDirectory }, null)!;
            var currentFrames = (IEnumerable)readerType.GetMethod("ReadSpectrumFrames", PrivateInstance)!
                .Invoke(currentReader, new object[] { true })!;
            var currentFrameCount = currentFrames.Cast<object>().Count();
            Assert(currentFrameCount == 12,
                $"Rapid cycle {cycle + 1} contains {currentFrameCount} of 12 expected FFT records.");
            Assert(CountGZipLines(Path.Combine(currentDirectory, "analysis.jsonl.gz")) == 12,
                $"Rapid cycle {cycle + 1} did not persist all accepted analysis records.");
            previousSession = currentId;
            var completedRevision = (long)completed.GetType().GetProperty("Revision")!.GetValue(completed)!;
            Assert(completedRevision > latestRevision, "State snapshot revisions were not monotonic.");
            latestRevision = completedRevision;
        }
        Assert(State(priorSnapshot) == "Recording"
            && (long)priorSnapshot.GetType().GetProperty("Revision")!.GetValue(priorSnapshot)! < latestRevision,
            "The previous session's snapshot was not distinguishable from the newest session state.");

        var stressTemporalSnapshot = MakeTemporalSnapshot(512);
        Assert(await StartSessionAsync(), "The continuous-producer session failed to start.");
        var stressSessionId = SessionId(Snapshot());
        stressProducersRunning = 1;
        long stressFinalizedTimestamp = 0;
        stressProducers = Enumerable.Range(0, 4).Select(producerId => Task.Run(() =>
        {
            long produced = 0;
            while (Volatile.Read(ref stressProducersRunning) != 0)
            {
                var id = Interlocked.Increment(ref sequence);
                observe.Invoke(service, new[] { MakeFrame(trusted: true), (object)false });
                recordAnalysis.Invoke(service, new[] { MakeAnalysis(id, stressTemporalSnapshot) });
                if (producerId == 1 && produced % 4 == 0)
                    recordAutomaticEvent.Invoke(service, new[]
                    {
                        (object)new { EventId = "event-" + id, Kind = "synthetic-stress" }
                    });
                produced++;
                if (Volatile.Read(ref stressBurst) == 0)
                    Thread.Sleep(1);
            }
        })).ToArray();

        await Task.Delay(TimeSpan.FromMilliseconds(4500));
        Volatile.Write(ref stressBurst, 1);
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        var stressCutoffStarted = Stopwatch.GetTimestamp();
        stressFinalization = (Task)stop.Invoke(service, new object[] { "continuous-producer test" })!;
        _ = stressFinalization.ContinueWith(_ =>
                Volatile.Write(ref stressFinalizedTimestamp, Stopwatch.GetTimestamp()),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        var stressAtCutoff = Snapshot();
        Assert(State(stressAtCutoff) == "Finalizing",
            "The continuous-producer test did not enter Finalizing at STOP.");
        var acceptedAtCutoff = new[]
        {
            Number(stressAtCutoff, "AcceptedFftFrames"),
            Number(stressAtCutoff, "AcceptedAnalyses"),
            Number(stressAtCutoff, "AcceptedEvents"),
            Number(stressAtCutoff, "AcceptedAnnotations"),
            Number(stressAtCutoff, "AcceptedSnapshots")
        };
        var pendingItemsAtCutoff = Number(stressAtCutoff, "PendingFftFrames")
            + Number(stressAtCutoff, "PendingAnalyses")
            + Number(stressAtCutoff, "PendingEvents")
            + Number(stressAtCutoff, "PendingAnnotations")
            + Number(stressAtCutoff, "InFlightWrites");
        var pendingBytesAtCutoff = Number(stressAtCutoff, "PendingPayloadBytes")
            + Number(stressAtCutoff, "InFlightPayloadBytes");
        Assert(pendingItemsAtCutoff > 0 && pendingBytesAtCutoff > 0,
            "The continuous-producer stress burst did not create a measurable queue backlog at STOP.");

        await Task.Delay(TimeSpan.FromSeconds(2));
        var stressAfterCutoff = Snapshot();
        Assert(acceptedAtCutoff.SequenceEqual(new[]
            {
                Number(stressAfterCutoff, "AcceptedFftFrames"),
                Number(stressAfterCutoff, "AcceptedAnalyses"),
                Number(stressAfterCutoff, "AcceptedEvents"),
                Number(stressAfterCutoff, "AcceptedAnnotations"),
                Number(stressAfterCutoff, "AcceptedSnapshots")
            }), "The ending session accepted new data after STOP.");
        Assert(Number(stressAfterCutoff, "RejectedAfterCutoff") > 0,
            "Continuous producers did not reach the closed session admission gate after STOP.");

        var finalizationWait = await Task.WhenAny(stressFinalization, Task.Delay(TimeSpan.FromSeconds(20)));
        if (!ReferenceEquals(finalizationWait, stressFinalization))
        {
            Volatile.Write(ref stressProducersRunning, 0);
            await Task.WhenAll(stressProducers).WaitAsync(TimeSpan.FromSeconds(5));
            throw new InvalidOperationException(
                "The continuous-producer session did not finalize within the 20-second bound.");
        }
        await stressFinalization.ConfigureAwait(false);
        Volatile.Write(ref stressProducersRunning, 0);
        await Task.WhenAll(stressProducers).WaitAsync(TimeSpan.FromSeconds(5));
        var stressCompleted = Snapshot();
        var stressDuration = Stopwatch.GetElapsedTime(stressCutoffStarted,
            Volatile.Read(ref stressFinalizedTimestamp));
        finalizationDurations.Add(stressDuration.TotalMilliseconds);
        Assert(State(stressCompleted) == "Standby"
            && Number(stressCompleted, "AcceptedFftFrames") == Number(stressCompleted, "FftFrameCount")
            && Number(stressCompleted, "AcceptedAnalyses") == Number(stressCompleted, "WrittenAnalyses")
            && Number(stressCompleted, "AcceptedEvents") == Number(stressCompleted, "AutomaticEventCount")
            && Number(stressCompleted, "AcceptedAnnotations") == Number(stressCompleted, "OperatorAnnotationCount")
            && Number(stressCompleted, "AcceptedSnapshots") == Number(stressCompleted, "WrittenSnapshots")
            && Number(stressCompleted, "WrittenSnapshotHistoryFrames") == 512
            && Number(stressCompleted, "PendingFftFrames") == 0
            && Number(stressCompleted, "PendingAnalyses") == 0
            && Number(stressCompleted, "PendingEvents") == 0
            && Number(stressCompleted, "PendingAnnotations") == 0
            && Number(stressCompleted, "InFlightWrites") == 0
            && Number(stressCompleted, "PendingPayloadBytes") == 0
            && Number(stressCompleted, "InFlightPayloadBytes") == 0,
            $"The continuous-producer session did not drain every accepted item: "
            + $"state={State(stressCompleted)}, fft={Number(stressCompleted, "AcceptedFftFrames")}/"
            + $"{Number(stressCompleted, "FftFrameCount")}, analysis={Number(stressCompleted, "AcceptedAnalyses")}/"
            + $"{Number(stressCompleted, "WrittenAnalyses")}, events={Number(stressCompleted, "AcceptedEvents")}/"
            + $"{Number(stressCompleted, "AutomaticEventCount")}, annotations={Number(stressCompleted, "AcceptedAnnotations")}/"
            + $"{Number(stressCompleted, "OperatorAnnotationCount")}, snapshots={Number(stressCompleted, "AcceptedSnapshots")}/"
            + $"{Number(stressCompleted, "WrittenSnapshots")}, history={Number(stressCompleted, "WrittenSnapshotHistoryFrames")}/512, "
            + $"pending={Number(stressCompleted, "PendingFftFrames")},{Number(stressCompleted, "PendingAnalyses")},"
            + $"{Number(stressCompleted, "PendingEvents")},{Number(stressCompleted, "PendingAnnotations")},"
            + $"{Number(stressCompleted, "InFlightWrites")},bytes={Number(stressCompleted, "PendingPayloadBytes")},"
            + $"{Number(stressCompleted, "InFlightPayloadBytes")},error={stressCompleted.GetType()
                .GetProperty("LastError")!.GetValue(stressCompleted)}.");
        var stressDirectory = Path.Combine(sessionRoot, stressSessionId);
        Assert(CountGZipLines(Path.Combine(stressDirectory, "spectrum", "frames.jsonl.gz"))
                == Number(stressCompleted, "FftFrameCount")
            && CountGZipLines(Path.Combine(stressDirectory, "analysis.jsonl.gz"))
                == Number(stressCompleted, "WrittenAnalyses")
            && CountGZipLines(Path.Combine(stressDirectory, "events.jsonl.gz"))
                == Number(stressCompleted, "AutomaticEventCount"),
            "The continuous-producer output files do not contain every item counted as written.");
        Assert(await StartSessionAsync(),
            "A new acquisition session could not start after continuous-producer finalization.");
        await StopSessionAsync();
        totalFftFrames = 16 + 10 * 12 + (int)Number(stressCompleted, "AcceptedFftFrames");
        var projectedLegacyHistoryBytes = baselineLogicalBytes
            * Number(stressCompleted, "AcceptedSnapshots") * 2 / 16;

        Console.WriteLine($"SSB acquisition lifecycle passed: 1 first run (3.2 s), 10 consecutive cycles, "
            + $"plus concurrent producers for 5 s; {totalFftFrames} FFT frames accepted across tested sessions.");
        Console.WriteLine($"STOP_CUTOFF session={stressSessionId} accepted(fft={acceptedAtCutoff[0]},"
            + $"analysis={acceptedAtCutoff[1]},events={acceptedAtCutoff[2]},annotations={acceptedAtCutoff[3]},"
            + $"snapshots={acceptedAtCutoff[4]}) acceptedAfterStop=0 "
            + $"written(fft={Number(stressCompleted, "FftFrameCount")},"
            + $"analysis={Number(stressCompleted, "WrittenAnalyses")},"
            + $"events={Number(stressCompleted, "AutomaticEventCount")},"
            + $"annotations={Number(stressCompleted, "OperatorAnnotationCount")},"
            + $"snapshots={Number(stressCompleted, "WrittenSnapshots")}) "
            + $"rejectedAfterStop={Number(stressAfterCutoff, "RejectedAfterCutoff")} "
            + $"pendingItems={pendingItemsAtCutoff} pendingBytes~={pendingBytesAtCutoff} "
            + $"finalizationMs={stressDuration.TotalMilliseconds:F1} "
            + $"historyFramesDeduplicated={Number(stressCompleted, "AcceptedSnapshotHistoryFrames")
                - Number(stressCompleted, "WrittenSnapshotHistoryFrames")} "
            + $"logicalBytesIfFullHistoryRepeated~={projectedLegacyHistoryBytes}.");
        foreach (var stage in firstStages)
        {
            var stageType = stage.GetType();
            Console.WriteLine($"FINALIZATION_STAGE first {stageType.GetProperty("Name")!.GetValue(stage)} "
                + $"{stageType.GetProperty("ElapsedMilliseconds")!.GetValue(stage)}ms "
                + $"pending={stageType.GetProperty("PendingItems")!.GetValue(stage)}");
        }
        foreach (var stage in (IEnumerable)Snapshot().GetType().GetProperty("FinalizationStages")!.GetValue(Snapshot())!)
        {
            var stageType = stage!.GetType();
            Console.WriteLine($"FINALIZATION_STAGE {stageType.GetProperty("Name")!.GetValue(stage)} "
                + $"{stageType.GetProperty("ElapsedMilliseconds")!.GetValue(stage)}ms "
                + $"pending={stageType.GetProperty("PendingItems")!.GetValue(stage)}");
        }
        Console.WriteLine($"FINALIZATION_MS first={finalizationDurations[0]:F1} "
            + $"rapidMax={finalizationDurations.Skip(1).Take(10).Max():F1} "
            + $"continuous={finalizationDurations.Last():F1}");
    }
    finally
    {
        Volatile.Write(ref stressProducersRunning, 0);
        if (stressProducers.Length > 0)
            await Task.WhenAll(stressProducers).WaitAsync(TimeSpan.FromSeconds(5));
        if (stressFinalization is null || stressFinalization.IsCompleted)
        {
            ((IDisposable)service).Dispose();
            if (Directory.Exists(sessionRoot))
                Directory.Delete(sessionRoot, recursive: true);
        }
    }
    return;
}

if (args.Contains("--ssb-acquisition-osd-only"))
{
    Assert(OperatingSystem.IsWindows(), "The SSB acquisition OSD check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var cursorAvailable = OsdNativeChecks.GetCursorPos(out var originalCursor);
    var model = CreateIsolatedModel();
    model.SsbAcquisitionShowOsd = true;
    using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    model.SdrUdpPort = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
    reservation.Close();
    model.SdrDataTimeoutMilliseconds = 5000;
    model.SdrSpectrumEnabled = true;
    var assembly = typeof(MainViewModel).Assembly;
    var serviceType = assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    var mainWindowType = assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
    var acquisitionWindowType = assembly.GetType("FTX1Control.Views.SsbAcquisitionOsdWindow")!;
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var show = serviceType.GetMethod("Show", PrivateInstance)!;
    var acqWindowField = serviceType.GetField("_ssbAcquisitionWindow", PrivateInstance)!;
    var acquisitionService = serviceType.GetField("_ssbAcquisition", PrivateInstance)!.GetValue(service)!;
    var mainWindowField = serviceType.GetField("_window", PrivateInstance)!;
    var sdr = serviceType.GetField("_sdr", PrivateInstance)!.GetValue(service)!;
    serviceType.GetField("_shortcutHoldActive", PrivateInstance)!.SetValue(service, true);
    using var sender = new UdpClient();
    var datagram = new byte[40 + 2048];
    "FTXS"u8.CopyTo(datagram);
    BinaryPrimitives.WriteUInt16LittleEndian(datagram.AsSpan(4), 1);
    BinaryPrimitives.WriteUInt16LittleEndian(datagram.AsSpan(6), 1);
    BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(8), 42);
    BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(12), 7);
    BinaryPrimitives.WriteUInt64LittleEndian(datagram.AsSpan(16), 123456);
    BinaryPrimitives.WriteUInt64LittleEndian(datagram.AsSpan(24), 14_200_000);
    BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(32), 388888);
    BinaryPrimitives.WriteUInt16LittleEndian(datagram.AsSpan(36), 16384);
    BinaryPrimitives.WriteUInt16LittleEndian(datagram.AsSpan(38), 2048);
    void PumpUntil(Func<bool> condition, string message, int timeoutMilliseconds = 2000)
    {
        if (!condition())
        {
            var elapsed = Stopwatch.StartNew();
            var frame = new DispatcherFrame();
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(10) };
            timer.Tick += (_, _) =>
            {
                if (!condition() && elapsed.ElapsedMilliseconds < timeoutMilliseconds)
                    return;
                timer.Stop();
                frame.Continue = false;
            };
            timer.Start();
            Dispatcher.UIThread.PushFrame(frame);
        }
        Assert(condition(), message);
    }
    void SendFrame() => sender.Send(datagram, datagram.Length,
        new IPEndPoint(IPAddress.Loopback, model.SdrUdpPort));
    void ShowTuning(long sequence) => show.Invoke(service, new[]
    {
        CreateOsdContent(assembly.GetType("FTX1Control.ViewModels.MainViewModel")!,
            "Strojenie", "14.200 000", "MHz", sequence, isTuning: true,
            frequencyHz: 14_200_000, modeCode: '2')
    });

    try
    {
        ShowTuning(1);
        Dispatcher.UIThread.RunJobs();
        var mainWindow = (Window)mainWindowField.GetValue(service)!;
        Assert(mainWindow.IsVisible && acqWindowField.GetValue(service) is null,
            "The acquisition frame appeared before the first SDR data, during the alert grace period.");
        PumpUntil(() => (bool)sdr.GetType().GetProperty("IsListening")!.GetValue(sdr)!,
            "The SDR listener did not start.");
        SendFrame();
        PumpUntil(() => acqWindowField.GetValue(service) is Window window && window.IsVisible,
            "The acquisition frame did not appear when SDR data arrived.");
        var acquisitionWindow = (Window)acqWindowField.GetValue(service)!;
        if (cursorAvailable && mainWindow.Screens.Primary is { } primaryScreen)
            OsdNativeChecks.SetCursorPos(primaryScreen.WorkingArea.X + 4, primaryScreen.WorkingArea.Y + 4);
        Assert(mainWindow.IsVisible && acquisitionWindow.IsVisible,
            "The acquisition frame did not appear with a visible tuning OSD.");

        var statusType = assembly.GetType("FTX1Control.Services.SsbAcquisitionStatus")!;
        var acquisitionStatusField = acquisitionService.GetType().GetField("_status", PrivateInstance)!;
        var acquisitionStatus = acquisitionService.GetType().GetProperty("Status", PrivateInstance)!;
        acquisitionStatusField.SetValue(acquisitionService, Enum.Parse(statusType, "Recording"));
        var pixelScaleBeforeLoss = acquisitionWindow.RenderScaling;
        var pointBeforeLoss = new PixelPoint(
            acquisitionWindow.Position.X + (int)(acquisitionWindow.Width * pixelScaleBeforeLoss / 2),
            acquisitionWindow.Position.Y + (int)(acquisitionWindow.Height * pixelScaleBeforeLoss / 2));
        var isPointInRegion = mainWindowType.GetMethod("IsPointInInteractionRegion", PrivateInstance)!;
        PumpUntil(() => !acquisitionWindow.IsVisible,
            "The acquisition frame did not disappear when SDR data was lost.", 5000);
        Assert(mainWindow.IsVisible && !(bool)isPointInRegion.Invoke(mainWindow, new object[] { pointBeforeLoss })!
            && acquisitionStatus.GetValue(acquisitionService)?.ToString() == "Recording",
            "SDR data loss retained the frame's interaction area or changed the recording session.");
        serviceType.GetMethod("HideWindow", PrivateInstance)!.Invoke(service, null);
        ShowTuning(2);
        Dispatcher.UIThread.RunJobs();
        Assert(mainWindow.IsVisible && !acquisitionWindow.IsVisible,
            "Opening tuning OSD without SDR data displayed the acquisition frame.");
        model.SdrSpectrumEnabled = false;
        model.SdrSpectrumEnabled = true;
        Dispatcher.UIThread.RunJobs();
        Assert(!acquisitionWindow.IsVisible,
            "Re-enabling SDR displayed the acquisition frame using an old frame.");
        PumpUntil(() => (bool)sdr.GetType().GetProperty("IsListening")!.GetValue(sdr)!,
            "The SDR listener did not restart.");
        SendFrame();
        PumpUntil(() => acquisitionWindow.IsVisible,
            "The acquisition frame did not reappear after SDR data resumed.");
        Assert(acquisitionStatus.GetValue(acquisitionService)?.ToString() == "Recording",
            "Restoring SDR data changed the recording session.");
        acquisitionStatusField.SetValue(acquisitionService, Enum.Parse(statusType, "Standby"));
        serviceType.GetField("_shortcutHoldActive", PrivateInstance)!.SetValue(service, false);
        serviceType.GetMethod("ExtendVisibility", PrivateInstance)!
            .Invoke(service, new object[] { TimeSpan.FromSeconds(30) });

        acquisitionWindow.UpdateLayout();
        var buttonNames = new[] { "OkButton", "FalseButton", "MissedButton", "MarkButton", "RecButton" };
        var buttons = buttonNames.Select(name => acquisitionWindow.FindControl<Button>(name)!).ToArray();
        Assert(buttons.All(button => Math.Abs(button.Bounds.Width - buttons[0].Bounds.Width) < 0.1
                && Math.Abs(button.Bounds.Height - 32) < 0.1),
            "Acquisition OSD buttons did not render with uniform width and 32-DIP height: "
            + string.Join(", ", buttons.Select(button =>
                $"{button.Name} width={button.Width}/{button.Bounds.Width}, height={button.Bounds.Height}")));
        var setState = acquisitionWindowType.GetMethod("UpdateState", PrivateInstance)!;
        setState.Invoke(acquisitionWindow, new object[]
            { "STANDBY", "00:00:00", "0 B", false, false, true, "ready" });
        acquisitionWindow.UpdateLayout();
        Assert(acquisitionWindow.FindControl<TextBlock>("RecLabel")?.Text == "REC"
            && string.Equals(acquisitionWindow.FindControl<TextBlock>("RecLabel")?.Foreground?.ToString(),
                "#FFF87171", StringComparison.OrdinalIgnoreCase)
            && string.Equals(acquisitionWindow.FindControl<Avalonia.Controls.Shapes.Ellipse>("RecIcon")?.Fill?.ToString(),
                "#FFF87171", StringComparison.OrdinalIgnoreCase)
            && string.Equals(acquisitionWindow.FindControl<Button>("RecButton")?.Background?.ToString(),
                "#FF38272E", StringComparison.OrdinalIgnoreCase),
            "The ready-to-record action did not use the red REC semantics.");
        setState.Invoke(acquisitionWindow, new object[]
            { "REC", "00:00:01", "1 MB", true, true, true, "active" });
        acquisitionWindow.UpdateLayout();
        Assert(acquisitionWindow.FindControl<TextBlock>("StatusText")?.Text == "REC"
            && acquisitionWindow.FindControl<TextBlock>("RecLabel")?.Text == "STOP"
            && acquisitionWindow.FindControl<Control>("StopIcon")?.IsVisible == true,
            "The REC/STOP visual state was not updated.");
        Assert(string.Equals(acquisitionWindow.FindControl<Button>("RecButton")?.Background?.ToString(),
                "#FF40272D", StringComparison.OrdinalIgnoreCase),
            "The STOP action was not visually distinct from starting REC.");
        var activeColors = new[] { "#203B33", "#38272E", "#393424", "#20384B", "#40272D" };
        var activeButtons = buttonNames.Select(name => acquisitionWindow.FindControl<Button>(name)!).ToArray();
        acquisitionWindow.UpdateLayout();
        Assert(activeButtons.Select((button, index) => string.Equals(button.Background?.ToString(),
                "#FF" + activeColors[index].Substring(1), StringComparison.OrdinalIgnoreCase))
            .All(matches => matches),
            "Active acquisition controls did not render their designated local colors.");
        acquisitionWindowType.GetMethod("ShowAnnotationFeedback", PrivateInstance)!
            .Invoke(acquisitionWindow, new object[] { "OK", false });
        Assert(buttons[0].Classes.Contains("acq-feedback"),
            "Accepting an annotation did not highlight its button.");
        acquisitionWindowType.GetMethod("ShowAnnotationFeedback", PrivateInstance)!
            .Invoke(acquisitionWindow, new object[] { "OK", true });
        Assert(buttons[0].Classes.Contains("acq-saved"),
            "Confirming an annotation write did not show success feedback.");
        var savedWidth = buttons[0].Bounds.Width;
        var savedHeight = buttons[0].Bounds.Height;
        setState.Invoke(acquisitionWindow, new object[]
            { "SAVING", "00:00:02", "1 MB", false, false, false, "finalizing" });
        acquisitionWindow.UpdateLayout();
        var savingIndicator = acquisitionWindow.FindControl<ProgressBar>("SavingIndicator")!;
        var innerWidth = acquisitionWindow.Width - 18;
        Assert(acquisitionWindow.FindControl<ProgressBar>("SavingIndicator")?.IsVisible == true
            && savingIndicator.Bounds.Width / innerWidth is >= 0.35 and <= 0.50
            && savingIndicator.Bounds.Height <= 8
            && Math.Abs(buttons[0].Bounds.Width - savedWidth) < 0.1
            && Math.Abs(buttons[0].Bounds.Height - savedHeight) < 0.1,
            "Finalizing changed the fixed button geometry or omitted its activity indicator.");
        setState.Invoke(acquisitionWindow, new object[]
            { "STANDBY", "00:00:02", "1 MB", false, false, false, "standby" });
        acquisitionWindow.UpdateLayout();
        Assert(!buttons[0].IsEnabled && string.Equals(buttons[0].Background?.ToString(),
                "#FF202830", StringComparison.OrdinalIgnoreCase),
            $"Disabled acquisition controls used the default system button appearance: enabled={buttons[0].IsEnabled}, background={buttons[0].Background}.");

        var nativeStyle = (long)acquisitionWindowType.GetMethod(
            "GetInteractiveExtendedStyle", PrivateStatic)!.Invoke(null, new object[] { 0L })!;
        Assert((nativeStyle & (0x08000000 | 0x80 | 0x80000)) == (0x08000000 | 0x80 | 0x80000)
            && (nativeStyle & (0x40000 | 0x20)) == 0,
            "The acquisition frame does not retain interactive, no-activate tool-window styles.");
        var pixelScale = acquisitionWindow.RenderScaling;
        var panelPoint = new PixelPoint(acquisitionWindow.Position.X + (int)(acquisitionWindow.Width * pixelScale / 2),
            acquisitionWindow.Position.Y + (int)(acquisitionWindow.Height * pixelScale / 2));
        Assert((bool)isPointInRegion.Invoke(mainWindow, new object[] { panelPoint })!,
            "The visible acquisition frame was not included in the shared cursor interaction area.");
        var interactionChanged = serviceType.GetMethod("OnTuningOsdInteractionRegionChanged", PrivateInstance)!;
        var cursorPausedField = serviceType.GetField("_cursorPausedIdleTimer", PrivateInstance)!;
        interactionChanged.Invoke(service, new object[] { true });
        Assert((bool)cursorPausedField.GetValue(service)!,
            "Hovering over the visible acquisition frame did not pause the shared OSD auto-hide timer.");
        interactionChanged.Invoke(service, new object[] { false });
        Assert(!(bool)cursorPausedField.GetValue(service)!,
            "Leaving the acquisition frame did not resume the shared OSD auto-hide timer.");

        acquisitionStatusField.SetValue(acquisitionService, Enum.Parse(statusType, "Recording"));
        serviceType.GetMethod("HideWindow", PrivateInstance)!.Invoke(service, null);
        Assert(!mainWindow.IsVisible && !acquisitionWindow.IsVisible
            && !(bool)isPointInRegion.Invoke(mainWindow, new object[] { panelPoint })!,
            "Hiding the tuning OSD left the acquisition frame visible.");
        Assert(acquisitionStatus.GetValue(acquisitionService)?.ToString() == "Recording",
            "Hiding OSD changed the active acquisition status.");
        acquisitionStatusField.SetValue(acquisitionService, Enum.Parse(statusType, "Finalizing"));
        var stats = acquisitionService.GetType().GetMethod("GetStats", PrivateInstance)!
            .Invoke(acquisitionService, null)!;
        serviceType.GetMethod("OnSsbAcquisitionStatsChanged", PrivateInstance)!
            .Invoke(service, new[] { stats });
        Dispatcher.UIThread.RunJobs();
        Assert(!acquisitionWindow.IsVisible
            && acquisitionStatus.GetValue(acquisitionService)?.ToString() == "Finalizing",
            "A delayed statistics callback reopened the acquisition frame after OSD hide.");

        ShowTuning(3);
        Dispatcher.UIThread.RunJobs();
        Assert(((Window)acqWindowField.GetValue(service)!).IsVisible,
            "The acquisition frame did not return with a new tuning presentation.");
        model.SsbAcquisitionShowOsd = false;
        Assert(!((Window)acqWindowField.GetValue(service)!).IsVisible,
            "Disabling acquisition-frame visibility did not hide it immediately.");
        model.SsbAcquisitionShowOsd = true;
        show.Invoke(service, new[]
        {
            CreateOsdContent(assembly.GetType("FTX1Control.ViewModels.MainViewModel")!,
                "Głośność MAIN", "30", "%", 4)
        });
        Dispatcher.UIThread.RunJobs();
        Assert(!((Window)acqWindowField.GetValue(service)!).IsVisible,
            "Replacing tuning OSD with a functional frame left acquisition OSD visible.");

        ShowTuning(5);
        Dispatcher.UIThread.RunJobs();
        serviceType.GetMethod("OnEscapePressed", PrivateInstance)!.Invoke(service, null);
        Dispatcher.UIThread.RunJobs();
        Assert(!mainWindow.IsVisible && !((Window)acqWindowField.GetValue(service)!).IsVisible,
            "Escape did not hide both tuning and acquisition OSD frames.");
        ShowTuning(6);
        Dispatcher.UIThread.RunJobs();
        model.IsTransmitting = true;
        Dispatcher.UIThread.RunJobs();
        Assert(!((Window)acqWindowField.GetValue(service)!).IsVisible
            && !mainWindow.FindControl<Grid>("TuningContent")!.IsVisible,
            "TX replacement left acquisition OSD visible or failed to replace tuning content.");
            Console.WriteLine("SSB acquisition OSD native layout/colors/states, feedback, shared cursor area, active/finalizing hide, deferred stats, settings toggle, functional replacement, Escape and TX checks passed.");
    }
    finally
    {
        ((IDisposable)service).Dispose();
        model.Dispose();
        if (cursorAvailable)
            OsdNativeChecks.SetCursorPos(originalCursor.X, originalCursor.Y);
    }
    return;
}

if (args.Contains("--encoder-osd-interaction-native-only"))
{
    Assert(OperatingSystem.IsWindows(), "The encoder OSD interaction check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var cursorAvailable = OsdNativeChecks.GetCursorPos(out var originalCursor);
    var model = CreateIsolatedModel();
    var serviceType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    var osdType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var show = serviceType.GetMethod("Show", PrivateInstance)!;
    var interaction = serviceType.GetMethod("OnTuningOsdInteractionRegionChanged", PrivateInstance)!;
    var windowField = serviceType.GetField("_window", PrivateInstance)!;
    var pausedField = serviceType.GetField("_cursorPausedIdleTimer", PrivateInstance)!;
    var timerField = serviceType.GetField("_idleTimer", PrivateInstance)!;
    try
    {
        model.TuningOsdDurationSeconds = 10;
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.200 000", "MHz", 1,
                isTuning: true, frequencyHz: 14_200_000, modeCode: '2')
        });
        Dispatcher.UIThread.RunJobs();
        var window = (Window)windowField.GetValue(service)!;
        var screen = window.Screens.Primary;
        Assert(screen is not null, "No primary screen is available.");
        if (cursorAvailable)
            OsdNativeChecks.SetCursorPos(screen!.WorkingArea.X + 4, screen.WorkingArea.Y + 4);
        osdType.GetMethod("SetSsbDiagnosticsEnabled", PrivateInstance)!
            .Invoke(window, new object[] { false });
        var pointerTimer = (DispatcherTimer)osdType
            .GetField("_diagnosticPointerTimer", PrivateInstance)!.GetValue(window)!;
        Assert(window.IsVisible && pointerTimer.IsEnabled,
            "The global cursor monitor did not run for tuning OSD with diagnostics disabled.");

        var scale = window.RenderScaling;
        var mainBounds = new PixelRect(window.Position,
            new PixelSize((int)Math.Ceiling(window.Width * scale),
                (int)Math.Ceiling(window.Height * scale)));
        var mainPoint = new PixelPoint(mainBounds.X + mainBounds.Width / 2,
            mainBounds.Y + mainBounds.Height / 2);
        var isInInteractionRegion = osdType.GetMethod("IsPointInInteractionRegion", PrivateInstance)!;
        Assert((bool)isInInteractionRegion.Invoke(window, new object[] { mainPoint })!,
            "The single tuning OSD was not included in its interaction region.");
        var setAdjacentBounds = osdType.GetMethod("SetAdjacentWindowBounds", PrivateInstance)!;
        setAdjacentBounds.Invoke(window, new object?[] { null });
        Assert((bool)isInInteractionRegion.Invoke(window, new object[] { mainPoint })!,
            "The tuning OSD stopped holding visibility when no adjacent window was available.");

        var gap = (int)Math.Round(8 * scale);
        var adjacentBounds = new PixelRect(mainBounds.Right + gap, mainBounds.Y,
            (int)Math.Ceiling(176 * scale), mainBounds.Height);
        setAdjacentBounds.Invoke(window, new object?[] { adjacentBounds });
        var adjacentPoint = new PixelPoint(adjacentBounds.X + adjacentBounds.Width / 2,
            adjacentBounds.Y + adjacentBounds.Height / 2);
        var gapPoint = new PixelPoint(mainBounds.Right + Math.Max(0, gap / 2), mainPoint.Y);
        Assert((bool)isInInteractionRegion.Invoke(window, new object[] { mainPoint })!
            && (bool)isInInteractionRegion.Invoke(window, new object[] { adjacentPoint })!
            && (bool)isInInteractionRegion.Invoke(window, new object[] { gapPoint })!,
            "The two OSD windows or the gap between them were excluded from the interaction region.");

        var idleTimer = (DispatcherTimer)timerField.GetValue(service)!;
        var timeoutTicks = (long)(model.TuningOsdDurationSeconds * Stopwatch.Frequency);
        interaction.Invoke(service, new object[] { true });
        Assert((bool)pausedField.GetValue(service)! && !idleTimer.IsEnabled && window.IsVisible,
            "Hovering over the OSD did not pause auto-hide without hiding the window.");
        Thread.Sleep(40);
        interaction.Invoke(service, new object[] { false });
        var resumedDeadline = (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!
            .GetValue(service)!;
        Assert(!(bool)pausedField.GetValue(service)! && idleTimer.IsEnabled
            && resumedDeadline >= Stopwatch.GetTimestamp() + timeoutTicks - Stopwatch.Frequency / 4,
            "Leaving the combined OSD region did not restart the full configured timeout.");
        interaction.Invoke(service, new object[] { true });
        interaction.Invoke(service, new object[] { false });
        Assert(idleTimer.IsEnabled
            && (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!
                .GetValue(service)! >= Stopwatch.GetTimestamp() + timeoutTicks - Stopwatch.Frequency / 4,
            "A repeated hover did not restart a fresh full auto-hide timeout.");

        interaction.Invoke(service, new object[] { true });
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Głośność MAIN", "30", "%", 2)
        });
        Dispatcher.UIThread.RunJobs();
        Assert(!(bool)pausedField.GetValue(service)! && idleTimer.IsEnabled
            && !window.FindControl<Grid>("TuningContent")!.IsVisible,
            "Replacing tuning OSD with a functional frame was delayed by cursor hold.");

        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.201 000", "MHz", 3,
                isTuning: true, frequencyHz: 14_201_000, modeCode: '2')
        });
        interaction.Invoke(service, new object[] { true });
        model.IsTransmitting = true;
        Dispatcher.UIThread.RunJobs();
        Assert((bool)serviceType.GetField("_transmitFrameVisible", PrivateInstance)!.GetValue(service)!
            && !window.FindControl<Grid>("TuningContent")!.IsVisible
            && !(bool)pausedField.GetValue(service)!,
            "Starting TX while cursor-held did not immediately replace the tuning frame.");

        serviceType.GetMethod("HideWindow", PrivateInstance)!.Invoke(service, null);
        Assert(!window.IsVisible && !pointerTimer.IsEnabled && !idleTimer.IsEnabled,
            "Cursor monitoring or auto-hide remained active after the OSD was hidden.");
        Console.WriteLine("Encoder OSD single/group cursor hold, gap, full timeout restart, frame replacement, TX, diagnostics-off and hide lifecycle checks passed.");
    }
    finally
    {
        ((IDisposable)service).Dispose();
        model.Dispose();
        if (cursorAvailable)
            OsdNativeChecks.SetCursorPos(originalCursor.X, originalCursor.Y);
    }
    return;
}

if (args.Contains("--ssb-tooltip-native-only"))
{
    Assert(OperatingSystem.IsWindows(), "The native SSB tooltip check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var assembly = typeof(MainViewModel).Assembly;
    var osdType = assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
    var graphType = assembly.GetType("FTX1Control.Views.SsbDiagnosticControl")!;
    var window = (Window)Activator.CreateInstance(osdType, nonPublic: true)!;
    void Invoke(string method, params object?[] values) =>
        osdType.GetMethod(method, PrivateInstance)!.Invoke(window, values);
    var foreground = OsdNativeChecks.GetForegroundWindow();
    var focus = OsdNativeChecks.GetFocus();
    var cursorTimer = (DispatcherTimer)osdType.GetField("_diagnosticPointerTimer", PrivateInstance)!.GetValue(window)!;
    void Pump()
    {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(20) };
        timer.Tick += (_, _) => { timer.Stop(); frame.Continue = false; };
        timer.Start();
        Dispatcher.UIThread.PushFrame(frame);
    }
    try
    {
        Invoke("SetContent", CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.200 000", "MHz", 1,
            isTuning: true, frequencyHz: 14_200_000, modeCode: '2'), true);
        Invoke("SetRfSpectrumVisible", true);
        Invoke("SetSsbDiagnosticsEnabled", true);
        Invoke("SetSsbDiagnosticLayers", new SsbDiagnosticLayers { Tooltip = true, Regions = true });
        Invoke("ShowPrepared");
        window.UpdateLayout();
        var graph = window.FindControl<Control>("SsbDiagnostics")!;
        Assert(cursorTimer.IsEnabled, "Visible diagnostic layers did not enable cursor sampling.");
        cursorTimer.Stop();
        var profile = CreateSsbHoverProfile();
        void Update(object value) =>
            graphType.GetMethod("Update", PrivateInstance)!.Invoke(graph, new object[] { value, 14_200_000d, 10_000d });
        Update(profile);
        var points = ((System.Collections.IEnumerable)profile.GetType().GetProperty("Points")!.GetValue(profile)!)
            .Cast<object>().ToArray();
        var selected = Array.FindIndex(points, p => (bool)p.GetType().GetProperty("Accepted")!.GetValue(p)!
            && (bool)p.GetType().GetProperty("LocalMaximum")!.GetValue(p)!);
        var second = Array.FindIndex(points, p => !ReferenceEquals(p, points[selected])
            && (bool)p.GetType().GetProperty("LocalMaximum")!.GetValue(p)!
            && Math.Abs((long)p.GetType().GetProperty("FrequencyHz")!.GetValue(p)! - 14_200_000) < 4000);
        Assert(selected >= 0 && second >= 0, "The native fixture needs two visible candidates.");
        Point PositionFor(int index, bool frozen = false)
        {
            var point = points[index];
            var frequency = (long)point.GetType().GetProperty("FrequencyHz")!.GetValue(point)!;
            var value = (double)point.GetType().GetProperty("Value")!.GetValue(point)!;
            if (!double.IsFinite(value)) value = (double)point.GetType().GetProperty("Shape")!.GetValue(point)!;
            return new Point(8 + (graph.Bounds.Width - 16) * (0.5 + (frequency - 14_200_000d) / 10_000),
                (1 - value) * (graph.Bounds.Height - (frozen ? 65 : 0) - 1));
        }
        object WithScore(double score)
        {
            var clone = typeof(object).GetMethod("MemberwiseClone", PrivateInstance)!;
            var snapshotProperty = profile.GetType().GetProperty("Snapshot")!;
            var snapshot = clone.Invoke(snapshotProperty.GetValue(profile), null)!;
            var candidatesProperty = snapshot.GetType().GetProperty("Candidates")!;
            var candidates = ((System.Collections.IEnumerable)candidatesProperty.GetValue(snapshot)!).Cast<object>().ToArray();
            var array = Array.CreateInstance(candidates[0].GetType(), candidates.Length);
            for (int i = 0; i < candidates.Length; i++)
            {
                var candidate = clone.Invoke(candidates[i], null)!;
                if (i == selected) candidate.GetType().GetProperty("Score")!.SetValue(candidate, score);
                array.SetValue(candidate, i);
            }
            candidatesProperty.SetValue(snapshot, array);
            var result = clone.Invoke(profile, null)!;
            snapshotProperty.SetValue(result, snapshot);
            return result;
        }
        var target = PositionFor(selected);
        var roundTrip = graph.PointToClient(graph.PointToScreen(target));
        Assert(Math.Abs(roundTrip.X - target.X) <= 1 / window.RenderScaling
            && Math.Abs(roundTrip.Y - target.Y) <= 1 / window.RenderScaling,
            "DPI-aware screen-to-graph cursor conversion lost more than one physical pixel.");
        Invoke("SetDiagnosticPointer", target);
        var tip = SsbTooltip(graph)!;
        Assert(SsbTooltipOpen(graph) && SsbTooltipText(graph)!.Contains("EdgeContrastDb"),
            "Native candidate tooltip did not display the complete profile.");
        Assert(!ToolTip.GetServiceEnabled(graph) && ToolTip.GetTip(graph) is null, "Automatic tooltip service is still in use.");
        var content = (Control)tip.Content!;
        var parent = content.GetVisualParent();
        void CheckPassive(Window passive)
        {
            var hwnd = passive.TryGetPlatformHandle()!.Handle;
            var style = OsdNativeChecks.GetWindowLongPtr(hwnd, -20).ToInt64();
            Assert((style & 0x080800A0) == 0x080800A0 && !passive.IsHitTestVisible && !passive.IsActive,
                $"A passive diagnostic window lost native click-through or NOACTIVATE: 0x{style:X}.");
            var screen = passive.PointToScreen(new Point(5, 5));
            Assert(OsdNativeChecks.WindowFromPoint(new OsdNativeChecks.Point(screen.X, screen.Y)) != hwnd,
                "A passive diagnostic window intercepts native hit-testing.");
            Assert(OsdNativeChecks.GetForegroundWindow() == foreground && OsdNativeChecks.GetFocus() == focus,
                "SSB tooltip changed activation or keyboard focus.");
            var area = passive.Screens.ScreenFromWindow(passive)!.WorkingArea;
            var topLeft = passive.Position;
            Assert(topLeft.X >= area.X && topLeft.Y >= area.Y
                && topLeft.X + passive.Bounds.Width * passive.RenderScaling <= area.Right + 1
                && topLeft.Y + passive.Bounds.Height * passive.RenderScaling <= area.Bottom + 1,
                "The passive diagnostic tooltip exceeds the screen working area.");
            if (passive == tip)
            {
                passive.UpdateLayout();
                var displayed = string.Concat(passive.GetVisualDescendants().OfType<TextBlock>()
                    .Where(block => block.IsVisible).Select(block => block.Text));
                Assert(displayed == SsbTooltipText(graph) && content.DesiredSize.Height <= passive.ClientSize.Height + 1,
                    "Full diagnostic text was lost or clipped in the passive tooltip.");
                foreach (var block in passive.GetVisualDescendants().OfType<TextBlock>().Where(block => block.IsVisible))
                {
                    block.InvalidateMeasure();
                    block.Measure(new Size(block.MaxWidth, double.PositiveInfinity));
                    Assert(block.DesiredSize.Height + 22 <= passive.ClientSize.Height + 1,
                        "An unconstrained diagnostic text column is taller than its displayed window.");
                }
            }
        }
        CheckPassive(window);
        CheckPassive(tip);
        var visibleChanges = 0;
        tip.PropertyChanged += (_, e) => { if (e.Property == Visual.IsVisibleProperty) visibleChanges++; };
        for (int cycle = 0; cycle < 8; cycle++)
        {
            Update(WithScore(0.1234 + cycle * 0.01));
            var before = visibleChanges;
            Pump();
            Assert(SsbTooltipOpen(graph) && ReferenceEquals(tip, SsbTooltip(graph)) && visibleChanges == before
                && SsbTooltipText(graph)!.Contains((0.1234 + cycle * 0.01).ToString("F4")),
                "A live profile reopened the native tooltip or lost current data.");
            Invoke("SetDiagnosticPointer", PositionFor(second));
            Assert(SsbTooltipOpen(graph), "Moving to the second candidate closed the native tooltip.");
            Invoke("SetDiagnosticPointer", (object?)null);
            Assert(!SsbTooltipOpen(graph), "Leaving candidates retained the native tooltip.");
            Invoke("SetDiagnosticPointer", target);
            Invoke("SetSsbDiagnosticLayers", new SsbDiagnosticLayers { Regions = true });
            Assert(!SsbTooltipOpen(graph), "Regions-only retained a native tooltip.");
            Invoke("SetSsbDiagnosticLayers", new SsbDiagnosticLayers());
            Assert(cursorTimer.IsEnabled,
                "Disabling diagnostic layers also stopped the tuning OSD interaction monitor.");
            Invoke("SetSsbDiagnosticLayers", new SsbDiagnosticLayers { Tooltip = true, Regions = true });
            cursorTimer.Stop();
            Invoke("SetDiagnosticPointer", target);
            window.Hide();
            Assert(!SsbTooltipOpen(graph) && !cursorTimer.IsEnabled, "Hiding the OSD retained tooltip or sampling.");
            Pump();
            Invoke("ShowPrepared");
            Assert(cursorTimer.IsEnabled, "Showing the OSD did not restore sampling.");
            cursorTimer.Stop();
            Invoke("SetDiagnosticPointer", target);
            Assert((bool)osdType.GetMethod("FreezeSsbDiagnostics", PrivateInstance)!.Invoke(window, null)!,
                "Native diagnostic freeze failed.");
            window.UpdateLayout();
            Invoke("SetDiagnosticPointer", PositionFor(selected, frozen: true));
            var frozen = SsbTooltipText(graph);
            Update(WithScore(0.9876));
            Assert(SsbTooltipText(graph) == frozen, "A live update replaced a frozen native tooltip.");
            Invoke("ResumeSsbDiagnostics");
            window.UpdateLayout();
            Invoke("SetDiagnosticPointer", target);
            Update(WithScore(0.9876));
            Assert(SsbTooltipText(graph)!.Contains(0.9876.ToString("F4")), "Resume retained frozen tooltip data.");
            Assert(ReferenceEquals(parent, content.GetVisualParent()), "Tooltip content changed its visual parent.");
            CheckPassive(tip);
        }
        var injected = false;
        tip.PropertyChanged += (_, e) =>
        {
            if (injected || e.Property != Visual.IsVisibleProperty || tip.IsVisible) return;
            injected = true;
            Invoke("SetDiagnosticPointer", target);
        };
        Invoke("SetDiagnosticPointer", (object?)null);
        Pump();
        Assert(injected, "The native close-cycle reentrancy fixture did not run.");
        Assert(SsbTooltipOpen(graph) && ReferenceEquals(parent, content.GetVisualParent()),
            "A reentrant close-cycle update failed to settle on the same passive content.");
        var events = (string?[])graphType.GetField("_tooltipEvents", PrivateInstance)!.GetValue(graph)!;
        var eventIndex = (int)graphType.GetField("_eventIndex", PrivateInstance)!.GetValue(graph)!;
        Assert(eventIndex > events.Length && events.All(entry => entry is not null)
            && events.Any(entry => entry!.Contains("deferred reentry")),
            "Lifecycle instrumentation did not retain a bounded recent-event buffer including reentrancy.");
        var tooltipScreen = tip.Screens.ScreenFromWindow(tip)!;
        var lines = (int)(tooltipScreen.WorkingArea.Height / tooltipScreen.Scaling / 10) + 10;
        var longText = string.Join("\n", Enumerable.Range(0, lines).Select(i => $"Measurement {i}: 0.5 >= 0.1"));
        tip.GetType().GetMethod("Present", PrivateInstance)!.Invoke(tip,
            new object[] { longText, window, graph.PointToScreen(new Point(8, 0)), tooltipScreen });
        CheckPassive(tip);
        Assert(tip.GetVisualDescendants().OfType<TextBlock>().Count(block => block.IsVisible) > 1,
            "Long diagnostic text did not flow into screen-constrained columns.");
        injected = false;
        Invoke("SetDiagnosticPointer", (object?)null);
        Assert((bool)graphType.GetField("_refreshQueued", PrivateInstance)!.GetValue(graph)!,
            "The close test must have a pending deferred hover update.");
        Update(WithScore(0.5678));
        Assert(SsbTooltipOpen(graph), "The close test must dispose an active tooltip.");
        window.Close();
        Invoke("SetDiagnosticPointer", target);
        Update(WithScore(0.4321));
        Pump();
        Assert(!tip.IsVisible && !cursorTimer.IsEnabled, "A late update reopened the tooltip after OSD disposal.");
        Console.WriteLine("Native OSD + candidate tooltip: repeated open/close, candidate transitions, live updates, layers, hide/show, freeze/resume, deferred reentrancy, passive styles, screen limits and active-tooltip disposal passed.");
    }
    finally { window.Close(); }
    return;
}

if (args.Contains("--ssb-detections-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
    var assembly = typeof(MainViewModel).Assembly;
    var logicType = assembly.GetType("FTX1Control.Services.SsbDetectionOsdLogic")!;
    var modeType = assembly.GetType("FTX1Control.Services.SsbMode")!;
    var detectionType = assembly.GetType("FTX1Control.Services.SsbDetection")!;
    object Detection(long frequencyHz, string mode, double snr, double bandStartHz = 0, double bandEndHz = 0,
        double estimatedFrequencyHz = 0)
    {
        var detection = Activator.CreateInstance(detectionType, new object[]
        {
            frequencyHz, Enum.Parse(modeType, mode), 0.8, snr, 2600d,
            DateTime.UnixEpoch, DateTime.UnixEpoch
        })!;
        detectionType.GetProperty("BandStartFrequencyHz")!.SetValue(detection, bandStartHz);
        detectionType.GetProperty("BandEndFrequencyHz")!.SetValue(detection, bandEndHz);
        detectionType.GetProperty("EstimatedFrequencyHz")!.SetValue(detection, estimatedFrequencyHz);
        return detection;
    }
    var getLevel = logicType.GetMethod("GetSignalStrengthLevel", PrivateStatic)!;
    foreach (var (snr, expected) in new[]
    {
        (-1d, 1), (3.99, 1), (4d, 2), (7.99, 2), (8d, 3),
        (11.99, 3), (12d, 4), (17.99, 4), (18d, 5),
        (double.NaN, 0), (double.PositiveInfinity, 0)
    })
        Assert((int)getLevel.Invoke(null, new object[] { snr })! == expected,
            $"SNR {snr} mapped to the wrong visual level.");

    var detections = Array.CreateInstance(detectionType, 6);
    detections.SetValue(Detection(14_200_000, "Usb", 10), 0);
    detections.SetValue(Detection(14_100_000, "Usb", 8), 1);
    detections.SetValue(Detection(14_100_000, "Usb", 12), 2);
    detections.SetValue(Detection(14_150_000, "Lsb", 20), 3);
    detections.SetValue(Detection(14_250_000, "Usb", 18), 4);
    detections.SetValue(Detection(14_500_000, "Usb", 18), 5);
    var selectItems = logicType.GetMethod("SelectItems", PrivateStatic)!;
    var sortType = assembly.GetType("FTX1Control.Services.SsbDetectionOsdSortOrder")!;
    var filterType = assembly.GetType("FTX1Control.Services.SsbDetectionBandPlanFilter")!;
    var selectionType = assembly.GetType("FTX1Control.Services.SsbDetectionOsdSelection")!;
    object Select(Array source, string mode = "Usb", string filter = "None",
        bool limit = false, int maximum = 10, string sort = "Frequency", bool hamOnly = true) =>
        selectItems.Invoke(null, new object[]
        {
            source, 14_000_000d, 14_400_000d, 14_100_000d, 14_200_000d,
            Enum.Parse(modeType, mode), Enum.Parse(filterType, filter), limit, maximum,
            Enum.Parse(sortType, sort), hamOnly
        })!;
    object CreateSelection(object items, int total, int bandPlanFiltered = 0, int limitFiltered = 0) =>
        Activator.CreateInstance(selectionType, new[]
        {
            items, (object)total, bandPlanFiltered, limitFiltered
        })!;
    object[] GetItems(object selection) =>
        ((System.Collections.IEnumerable)selectionType.GetProperty("Items")!.GetValue(selection)!)
            .Cast<object>().ToArray();

    var selection = Select(detections);
    var selectedItemsArray = GetItems(selection);
    var frequencies = selectedItemsArray
        .Select(item => (long)item.GetType().GetProperty("FrequencyHz")!.GetValue(item)!).ToArray();
    var inWaterfall = selectedItemsArray
        .Select(item => (bool)item.GetType().GetProperty("IsInWaterfallRange")!.GetValue(item)!).ToArray();
    Assert(frequencies.SequenceEqual(new long[] { 14_100_000, 14_200_000, 14_250_000 })
        && inWaterfall.SequenceEqual(new[] { true, true, false }),
        "SSB detections were not FFT-range filtered, mode filtered, deduplicated, sorted and marked by viewport.");
    Assert((double)detectionType.GetProperty("SignalToNoiseDb")!.GetValue(detections.GetValue(0))! == 10
        && (long)detectionType.GetProperty("FrequencyHz")!.GetValue(detections.GetValue(0))! == 14_200_000,
        "Presentational list processing mutated an original detector result.");

    var sortAndLimitDetections = Array.CreateInstance(detectionType, 4);
    sortAndLimitDetections.SetValue(Detection(14_200_000, "Usb", 10), 0);
    sortAndLimitDetections.SetValue(Detection(14_100_000, "Usb", 18), 1);
    sortAndLimitDetections.SetValue(Detection(14_300_000, "Usb", 18), 2);
    sortAndLimitDetections.SetValue(Detection(14_400_000, "Usb", double.NaN), 3);
    var strongestFrequencySelection = GetItems(Select(sortAndLimitDetections,
        limit: true, maximum: 2));
    Assert(strongestFrequencySelection
            .Select(item => (long)item.GetType().GetProperty("FrequencyHz")!.GetValue(item)!)
            .SequenceEqual(new long[] { 14_100_000, 14_300_000 }),
        "The strongest-N selection did not precede frequency sorting or break SNR ties by frequency.");
    var strongestSignalSelection = GetItems(Select(sortAndLimitDetections,
        limit: true, maximum: 2, sort: "SignalStrength"));
    Assert(strongestSignalSelection
            .Select(item => (long)item.GetType().GetProperty("FrequencyHz")!.GetValue(item)!)
            .SequenceEqual(new long[] { 14_100_000, 14_300_000 }),
        "Signal-strength sorting returned a non-deterministic tie order.");
    var signalSortedSelection = GetItems(Select(sortAndLimitDetections,
        sort: "SignalStrength", hamOnly: false));
    Assert(signalSortedSelection
            .Select(item => (long)item.GetType().GetProperty("FrequencyHz")!.GetValue(item)!)
            .SequenceEqual(new long[] { 14_100_000, 14_300_000, 14_200_000, 14_400_000 }),
        "Signal-strength sorting did not order all results by SNR and frequency.");
    var invalidSnrSelection = GetItems(Select(sortAndLimitDetections,
        limit: true, maximum: 1, sort: "SignalStrength", hamOnly: false));
    Assert((long)invalidSnrSelection[0].GetType().GetProperty("FrequencyHz")!.GetValue(invalidSnrSelection[0])!
        == 14_100_000,
        "A missing SNR value was not ranked as weakest.");
    var stabilizeSignalOrder = logicType.GetMethod("StabilizeSignalStrengthOrder", PrivateStatic)!;
    var tupleType = typeof(ValueTuple<,>).MakeGenericType(typeof(long), modeType);
    var previousSignalOrder = Array.CreateInstance(tupleType, 2);
    previousSignalOrder.SetValue(Activator.CreateInstance(tupleType,
        new object[] { 14_200_000L, Enum.Parse(modeType, "Usb") }), 0);
    previousSignalOrder.SetValue(Activator.CreateInstance(tupleType,
        new object[] { 14_100_000L, Enum.Parse(modeType, "Usb") }), 1);
    var jitterDetections = Array.CreateInstance(detectionType, 2);
    jitterDetections.SetValue(Detection(14_100_000, "Usb", 11), 0);
    jitterDetections.SetValue(Detection(14_200_000, "Usb", 10), 1);
    var jitterSelection = Select(jitterDetections, sort: "SignalStrength");
    var stabilized = ((System.Collections.IEnumerable)stabilizeSignalOrder.Invoke(null,
        new[] { selectionType.GetProperty("Items")!.GetValue(jitterSelection)!, previousSignalOrder })!)
        .Cast<object>().ToArray();
    Assert((long)stabilized[0].GetType().GetProperty("FrequencyHz")!.GetValue(stabilized[0])!
        == 14_200_000,
        "Small SNR fluctuations did not preserve the previous signal-strength row order.");

    var boundaryDetection = Detection(7_040_000, "Usb", 12, 7_039_000, 7_041_000);
    var bandPlanType = assembly.GetType("FTX1Control.Services.IaruRegion1BandPlan")!;
    var isAmateurFrequency = bandPlanType.GetMethod("IsAmateurFrequency", PrivateStatic)!;
    foreach (var (frequency, expected) in new[]
    {
        (135_699L, false), (135_700L, true), (137_799L, true), (137_800L, false),
        (471_999L, false), (472_000L, true), (478_999L, true), (479_000L, false),
        (1_809_999L, false), (1_810_000L, true), (1_999_999L, true), (2_000_000L, false),
        (3_499_999L, false), (3_500_000L, true), (3_799_999L, true), (3_800_000L, false),
        (5_351_499L, false), (5_351_500L, true), (5_366_499L, true), (5_366_500L, false),
        (6_999_999L, false), (7_000_000L, true), (7_199_999L, true), (7_200_000L, false),
        (10_099_999L, false), (10_100_000L, true), (10_149_999L, true), (10_150_000L, false),
        (13_999_999L, false), (14_000_000L, true), (14_349_999L, true), (14_350_000L, false),
        (18_067_999L, false), (18_068_000L, true), (18_167_999L, true), (18_168_000L, false),
        (20_999_999L, false), (21_000_000L, true), (21_449_999L, true), (21_450_000L, false),
        (24_889_999L, false), (24_890_000L, true), (24_989_999L, true), (24_990_000L, false),
        (27_999_999L, false), (28_000_000L, true), (29_699_999L, true), (29_700_000L, false),
        (49_999_999L, false), (50_000_000L, true), (53_999_999L, true), (54_000_000L, false),
        (69_999_999L, false), (70_000_000L, true), (70_500_000L, false),
        (143_999_999L, false), (144_000_000L, true), (146_000_000L, false),
        (429_999_999L, false), (430_000_000L, true), (440_000_000L, false)
    })
        Assert((bool)isAmateurFrequency.Invoke(null, new object[] { frequency })! == expected,
            $"HAM membership was incorrect at {frequency} Hz.");

    var hamDetections = Array.CreateInstance(detectionType, 4);
    hamDetections.SetValue(Detection(5_351_500, "Usb", 15), 0);
    hamDetections.SetValue(Detection(5_400_000, "Usb", 35), 1);
    hamDetections.SetValue(Detection(14_200_000, "Usb", 20), 2);
    hamDetections.SetValue(Detection(54_000_000, "Usb", 40), 3);
    object SelectAllSpectrum(Array source, string mode = "Usb", string filter = "None",
        bool limit = false, int maximum = 10, string sort = "Frequency", bool hamOnly = true) =>
        selectItems.Invoke(null, new object[]
        {
            source, 1d, 999_999_999d, 1d, 999_999_999d,
            Enum.Parse(modeType, mode), Enum.Parse(filterType, filter), limit, maximum,
            Enum.Parse(sortType, sort), hamOnly
        })!;
    var hamOnlySelection = GetItems(SelectAllSpectrum(hamDetections));
    Assert(hamOnlySelection.Select(item => (long)item.GetType().GetProperty("FrequencyHz")!.GetValue(item)!)
            .SequenceEqual(new long[] { 5_351_500, 14_200_000 }),
        "The default HAM filter did not restrict only the displayed list to amateur-band frequencies.");
    var hamSelectionMetadata = SelectAllSpectrum(hamDetections);
    Assert((int)selectionType.GetProperty("TotalDetectionCount")!.GetValue(hamSelectionMetadata)! == 4
        && (int)selectionType.GetProperty("BandPlanFilteredCount")!.GetValue(hamSelectionMetadata)! == 2,
        "The HAM filter did not preserve the pre-filter total and report filtered results.");
    var hamFilterDisabled = GetItems(SelectAllSpectrum(hamDetections, hamOnly: false));
    Assert(hamFilterDisabled.Length == 4,
        "Disabling the HAM filter did not restore detections outside amateur bands.");
    var hamAndDigiFilter = GetItems(SelectAllSpectrum(hamDetections,
        filter: "ExcludeNarrowAndPreferredDigital"));
    Assert(hamAndDigiFilter.Select(item => (long)item.GetType().GetProperty("FrequencyHz")!.GetValue(item)!)
            .SequenceEqual(new long[] { 14_200_000 }),
        "The HAM and DIGI filters did not compose independently.");
    var strongestHam = GetItems(SelectAllSpectrum(hamDetections,
        limit: true, maximum: 1, hamOnly: true));
    Assert(strongestHam.Length == 1
        && (long)strongestHam[0].GetType().GetProperty("FrequencyHz")!.GetValue(strongestHam[0])! == 14_200_000,
        "The strongest-N selection did not choose from HAM-filtered results before sorting.");

    var isFiltered = bandPlanType.GetMethod("IsFiltered", PrivateStatic)!;
    Assert((bool)isFiltered.Invoke(null,
            new[] { boundaryDetection, Enum.Parse(filterType, "ExcludeNarrowDigital") })!,
        "A signal with half its occupied spectrum in a narrow digital segment was not filtered.");
    var justOutsideBoundary = Detection(7_050_000, "Usb", 12, 7_050_000, 7_052_000);
    Assert(!(bool)isFiltered.Invoke(null,
            new[] { justOutsideBoundary, Enum.Parse(filterType, "ExcludeNarrowDigital") })!,
        "A signal beginning at the end of a narrow digital segment was incorrectly filtered.");
    var digiPreferredDetection = Detection(7_055_000, "Usb", 12, 7_050_000, 7_060_000);
    Assert(!(bool)isFiltered.Invoke(null,
            new[] { digiPreferredDetection, Enum.Parse(filterType, "ExcludeNarrowDigital") })!
        && (bool)isFiltered.Invoke(null,
            new[] { digiPreferredDetection, Enum.Parse(filterType, "ExcludeNarrowAndPreferredDigital") })!,
        "The preferred-digital filter level did not distinguish preferred segments.");
    var usbFallback = Detection(7_051_300, "Usb", 12, estimatedFrequencyHz: 7_051_300);
    var lsbFallback = Detection(7_051_300, "Lsb", 12, estimatedFrequencyHz: 7_051_300);
    Assert(!(bool)isFiltered.Invoke(null,
            new[] { usbFallback, Enum.Parse(filterType, "ExcludeNarrowDigital") })!
        && (bool)isFiltered.Invoke(null,
            new[] { lsbFallback, Enum.Parse(filterType, "ExcludeNarrowDigital") })!,
        "The band-plan fallback did not account for USB and LSB emission direction.");
    var overlapDetection = Detection(3_600_000, "Usb", 12, 3_550_000, 3_650_000);
    Assert((bool)isFiltered.Invoke(null,
            new[] { overlapDetection, Enum.Parse(filterType, "ExcludeNarrowAndPreferredDigital") })!,
        "Overlapping 80 m digital and SSB-preferred segments were not handled by excluded-spectrum coverage.");
    var fmSimplexDetection = Detection(29_150_000, "Usb", 12, 29_149_000, 29_151_000);
    Assert((bool)isFiltered.Invoke(null,
            new[] { fmSimplexDetection, Enum.Parse(filterType, "ExcludeNarrowDigital") })!,
        "The 29.1-29.2 MHz FM simplex segment was not excluded for SSB.");
    var allModesDetection = Detection(28_250_000, "Usb", 12, 28_249_000, 28_251_000);
    Assert(!(bool)isFiltered.Invoke(null,
            new[] { allModesDetection, Enum.Parse(filterType, "ExcludeNarrowAndPreferredDigital") })!,
        "An all-modes segment was incorrectly treated as digital-preferred.");

    var filteredSelectionInput = Array.CreateInstance(detectionType, 2);
    filteredSelectionInput.SetValue(Detection(14_080_000, "Usb", 18, 14_070_000, 14_099_000), 0);
    filteredSelectionInput.SetValue(Detection(14_200_000, "Usb", 10), 1);
    var filteredSelection = Select(filteredSelectionInput,
        filter: "ExcludeNarrowAndPreferredDigital", limit: true, maximum: 1);
    Assert(GetItems(filteredSelection).Length == 1
        && (int)selectionType.GetProperty("BandPlanFilteredCount")!.GetValue(filteredSelection)! == 1
        && (int)selectionType.GetProperty("LimitFilteredCount")!.GetValue(filteredSelection)! == 0,
        "The band-plan filter and strongest-N limit did not compose in the required order.");

    var shouldShow = logicType.GetMethod("ShouldShow", PrivateStatic)!;
    var conditions = new object?[]
    {
        true, true, true, true, true, Enum.Parse(modeType, "Usb"), false
    };
    Assert((bool)shouldShow.Invoke(null, conditions)!,
        "The eligible SSB detection frame was hidden.");
    foreach (var index in new[] { 0, 1, 2, 3, 4, 6 })
    {
        var invalid = (object?[])conditions.Clone();
        invalid[index] = index == 6 ? true : false;
        Assert(!(bool)shouldShow.Invoke(null, invalid)!,
            $"SSB detection visibility ignored condition {index}.");
    }
    var nonSsb = (object?[])conditions.Clone();
    nonSsb[5] = null;
    Assert(!(bool)shouldShow.Invoke(null, nonSsb)!, "A non-SSB mode displayed the detection window.");

    var osdType = assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
    var groupPosition = osdType.GetMethod("CalculateTuningGroupPosition", PrivateStatic)!;
    var adjacentPosition = osdType.GetMethod("CalculateAdjacentPosition", PrivateStatic)!;
    var widths = osdType.GetMethod("CalculateTuningGroupWidths", PrivateStatic)!;
    var workArea = new PixelRect(-1920, 0, 1920, 1080);
    var mainPosition = (PixelPoint)groupPosition.Invoke(null,
        new object[] { workArea, 1.5, 820d, 244d, 176d, 8d })!;
    var sidePosition = (PixelPoint)adjacentPosition.Invoke(null,
        new object[] { mainPosition, 820d, 1.5, 8d })!;
    Assert(sidePosition.X > mainPosition.X && sidePosition.Y == mainPosition.Y
        && sidePosition.X + 176 * 1.5 <= workArea.Right
        && mainPosition.X >= workArea.X,
        "The adjacent OSD position ignored DPI or the monitor work area.");
    var narrowWidths = ((double TuningWidth, double AdjacentWidth))widths.Invoke(null,
        new object[] { 900d, 176d, 8d, 820d })!;
    Assert(narrowWidths.TuningWidth < 820 && narrowWidths.AdjacentWidth >= 80
        && narrowWidths.TuningWidth + narrowWidths.AdjacentWidth + 8 <= 900,
        "The OSD group did not fit a narrow work area.");

    var windowType = assembly.GetType("FTX1Control.Views.SsbDetectionsOsdWindow")!;
    var window = (Window)Activator.CreateInstance(windowType, nonPublic: true)!;
    var itemType = assembly.GetType("FTX1Control.Services.SsbDetectionOsdItem")!;
    var rowItems = Array.CreateInstance(itemType, 3);
    rowItems.SetValue(Activator.CreateInstance(itemType,
        new object[] { 14_100_000L, Enum.Parse(modeType, "Usb"), 3d, true }), 0);
    rowItems.SetValue(Activator.CreateInstance(itemType,
        new object[] { 14_200_000L, Enum.Parse(modeType, "Usb"), 12d, true }), 1);
    rowItems.SetValue(Activator.CreateInstance(itemType,
        new object[] { 14_250_000L, Enum.Parse(modeType, "Usb"), 18d, false }), 2);
    windowType.GetMethod("UpdateItems", PrivateInstance)!.Invoke(window,
        new object[] { CreateSelection(rowItems, 3), 14_100_000L, 100,
            Enum.Parse(sortType, "Frequency"), false });
    long selectedFrequency = 0;
    object? selectedMode = null;
    Action<long, object> captureSelection = (frequency, mode) =>
    {
        selectedFrequency = frequency;
        selectedMode = mode;
    };
    var selectedEvent = windowType.GetEvent("DetectionSelected", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var selectedParameters = selectedEvent.EventHandlerType!.GetMethod("Invoke")!.GetParameters()
        .Select(parameter => Expression.Parameter(parameter.ParameterType)).ToArray();
    var selectedHandler = Expression.Lambda(selectedEvent.EventHandlerType,
        Expression.Invoke(Expression.Constant(captureSelection), selectedParameters[0],
            Expression.Convert(selectedParameters[1], typeof(object))),
        selectedParameters).Compile();
    selectedEvent.GetAddMethod(true)!.Invoke(window, new object[] { selectedHandler });
    try
    {
        window.Show();
        window.UpdateLayout();
        var panel = window.FindControl<StackPanel>("RowsPanel")!;
        Assert(panel.Children.Count == 3
            && window.FindControl<TextBlock>("CountText")?.Text == "3",
            "The detection rows or count did not render.");
        using var rendered = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("The SSB detections OSD did not render.");
        var firstButton = (Button)panel.Children[0];
        Assert(!firstButton.Focusable && !firstButton.IsTabStop,
            "An SSB detection row can capture keyboard focus.");
        firstButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(selectedFrequency == 14_100_000
            && selectedMode?.ToString() == "Usb",
            "Clicking a frequency did not return its stable target.");
        var outsideViewportRow = (Button)panel.Children[2];
        var insideFrequency = ((Grid)firstButton.Content!).Children.OfType<TextBlock>().Single();
        var outsideFrequency = ((Grid)outsideViewportRow.Content!).Children.OfType<TextBlock>().Single();
        var insideBars = ((Grid)firstButton.Content!).Children.OfType<Canvas>().Single()
            .Children.OfType<Avalonia.Controls.Shapes.Rectangle>().ToArray();
        var outsideBars = ((Grid)outsideViewportRow.Content!).Children.OfType<Canvas>().Single()
            .Children.OfType<Avalonia.Controls.Shapes.Rectangle>().ToArray();
        Assert(((SolidColorBrush)insideFrequency.Foreground!).Color
                != ((SolidColorBrush)outsideFrequency.Foreground!).Color
            && ((SolidColorBrush)insideBars[0].Fill!).Color != ((SolidColorBrush)outsideBars[0].Fill!).Color,
            "An out-of-viewport detection was not rendered with subdued text and signal bars.");
        outsideViewportRow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(selectedFrequency == 14_250_000,
            "Clicking an out-of-viewport detection did not select its full-FFT target frequency.");
        var rowIdentity = panel.Children[0];
        var refreshed = Array.CreateInstance(itemType, 3);
        refreshed.SetValue(Activator.CreateInstance(itemType,
            new object[] { 14_100_000L, Enum.Parse(modeType, "Usb"), 3d, true }), 0);
        refreshed.SetValue(Activator.CreateInstance(itemType,
            new object[] { 14_200_000L, Enum.Parse(modeType, "Usb"), 15d, true }), 1);
        refreshed.SetValue(Activator.CreateInstance(itemType,
            new object[] { 14_250_000L, Enum.Parse(modeType, "Usb"), 18d, false }), 2);
        windowType.GetMethod("UpdateItems", PrivateInstance)!.Invoke(window,
            new object[] { CreateSelection(refreshed, 3), 14_100_000L, 100,
                Enum.Parse(sortType, "Frequency"), false });
        Assert(ReferenceEquals(rowIdentity, panel.Children[0]),
            "An SNR refresh recreated or reordered a stable frequency row.");

        var hoveredTargetField = windowType.GetField("_hoveredTarget", PrivateInstance)!;
        var hoveredTupleType = Nullable.GetUnderlyingType(hoveredTargetField.FieldType)!;
        hoveredTargetField.SetValue(window, Activator.CreateInstance(hoveredTupleType,
            new object[] { 14_100_000L, Enum.Parse(modeType, "Usb") }));
        windowType.GetMethod("UpdateItems", PrivateInstance)!.Invoke(window,
            new object[] { CreateSelection(refreshed, 3), 14_100_000L, 100,
                Enum.Parse(sortType, "SignalStrength"), true });
        Assert(ReferenceEquals(rowIdentity, panel.Children[0])
            && selectedFrequency == 14_250_000,
            "A dynamic sort changed the row under the pointer before the interaction ended.");
        hoveredTargetField.SetValue(window, null);
        windowType.GetMethod("FlushPendingItems", PrivateInstance)!.Invoke(window, null);
        Assert(ReferenceEquals(outsideViewportRow, panel.Children[0])
            && window.FindControl<TextBlock>("CountText")?.Text == "3/3",
            "The pending signal-strength order was not applied after the pointer left the row.");
        var noRows = Array.CreateInstance(itemType, 0);
        windowType.GetMethod("UpdateItems", PrivateInstance)!.Invoke(window,
            new object[] { CreateSelection(noRows, 3, 3), 14_100_000L, 100,
                Enum.Parse(sortType, "Frequency"), true });
        var filteredMessage = panel.Children.OfType<Button>().Single().Content as TextBlock;
        var isEnglish = (bool)assembly.GetType("FTX1Control.Services.LanguageService")!
            .GetProperty("IsEnglish")!.GetValue(null)!;
        Assert(window.FindControl<TextBlock>("CountText")?.Text == "0/3"
            && filteredMessage?.Text == (isEnglish ? "All detections filtered" : "Wszystkie detekcje odfiltrowane"),
            "The OSD did not distinguish an empty filtered list from no detections.");
        windowType.GetMethod("UpdateItems", PrivateInstance)!.Invoke(window,
            new object[] { CreateSelection(noRows, 0), 14_100_000L, 100,
                Enum.Parse(sortType, "Frequency"), false });
        Assert(window.FindControl<TextBlock>("CountText")?.Text == "0"
            && filteredMessage?.Text == (isEnglish ? "No detections" : "Brak detekcji"),
            "The OSD did not show the no-detections state.");
    }
    finally { window.Close(); }

    var tuningModel = CreateIsolatedModel();
    try
    {
        typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!
            .SetValue(tuningModel, 14_100_000);
        typeof(MainViewModel).GetProperty("_mainModeCode", PrivateInstance)!
            .SetValue(tuningModel, '2');
        tuningModel.TransmitVfo = 0;
        tuningModel.SdrSpectrumEnabled = true;
        tuningModel.SdrSsbDetectionEnabled = true;
        tuningModel.IsConnected = true;
        var tuneDetection = typeof(MainViewModel).GetMethod("TryTuneSsbDetectionFrequency", PrivateInstance)!;
        Assert((bool)tuneDetection.Invoke(tuningModel, new object[] { selectedFrequency, '2' })!
            && tuningModel.MainModeCode == '2',
            "The out-of-viewport detection target was rejected by the normal mode-preserving tuning path.");
    }
    finally { tuningModel.Dispose(); }

    var tuningStoreType = assembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!;
    var settingsPath = Path.Combine(Path.GetTempPath(), $"ftx1-ssb-osd-{Guid.NewGuid():N}.json");
    var settingsStore = Activator.CreateInstance(tuningStoreType, BindingFlags.Instance | BindingFlags.Public
        | BindingFlags.NonPublic, null, new object[] { settingsPath }, null)!;
    File.WriteAllText(settingsPath, "{}");
    var model = CreateModelWithStores(null, settingsStore);
    try
    {
        Assert(model.SsbDetectionListEnabled && model.SsbDetectionOsdHamBandsOnly
            && model.IsAlwaysOnTop && File.ReadAllText(settingsPath) == "{}",
            "The migrated defaults were incorrect or initialization persisted defaults over the legacy file.");
        var settings = new SdrSettingsView { DataContext = model };
        var checkbox = settings.FindControl<CheckBox>("SsbDetectionListEnabledCheckBox")!;
        var hamCheckbox = settings.FindControl<CheckBox>("SsbDetectionListHamBandsOnlyCheckBox")!;
        var detectorTabs = settings.FindControl<TabControl>("SsbDetectionSettingsTabs")!;
        var generalSettings = new GeneralSettingsView { DataContext = model };
        var alwaysOnTopCheckbox = generalSettings.FindControl<CheckBox>("AlwaysOnTopCheckBox")!;
        Assert(detectorTabs.Items.Count == 4,
            "The detection-list settings were not moved to a fourth tab.");
        Assert(checkbox.IsChecked == true && model.SsbDetectionOsdSortOrderIndex == 0
            && !model.SsbDetectionOsdLimitEnabled && model.SsbDetectionOsdMaximumItems == 10
            && model.SsbDetectionOsdBandPlanFilterIndex == 0
            && hamCheckbox.IsChecked == true && alwaysOnTopCheckbox.IsChecked == true,
            "The detection-list settings did not use their required defaults and bindings.");
        model.IsAlwaysOnTop = false;
        Assert(alwaysOnTopCheckbox.IsChecked == false,
            "The Always on top setting did not update its bound control immediately.");
        model.SsbDetectionListEnabled = false;
        model.SsbDetectionOsdSortOrderIndex = 1;
        model.SsbDetectionOsdLimitEnabled = true;
        model.SsbDetectionOsdMaximumItems = 12;
        model.SsbDetectionOsdBandPlanFilterIndex = 2;
        model.SsbDetectionOsdHamBandsOnly = false;
        var reloadedStore = Activator.CreateInstance(tuningStoreType, BindingFlags.Instance
            | BindingFlags.Public | BindingFlags.NonPublic, null, new object[] { settingsPath }, null)!;
        var restored = CreateModelWithStores(null, reloadedStore);
        try
        {
            Assert(!restored.SsbDetectionListEnabled && restored.SsbDetectionOsdSortOrderIndex == 1
                && restored.SsbDetectionOsdLimitEnabled && restored.SsbDetectionOsdMaximumItems == 12
                && restored.SsbDetectionOsdBandPlanFilterIndex == 2
                && !restored.SsbDetectionOsdHamBandsOnly && !restored.IsAlwaysOnTop,
                "The detection-list preferences were not persisted.");
            restored.IsAlwaysOnTop = true;
            var enabledTopmost = CreateModelWithStores(null,
                Activator.CreateInstance(tuningStoreType, BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic, null, new object[] { settingsPath }, null)!);
            try
            {
                Assert(enabledTopmost.IsAlwaysOnTop,
                    "The enabled Always on top setting was not restored after restart.");
                enabledTopmost.IsAlwaysOnTop = false;
            }
            finally { enabledTopmost.Dispose(); }
            var disabledTopmost = CreateModelWithStores(null,
                Activator.CreateInstance(tuningStoreType, BindingFlags.Instance | BindingFlags.Public
                    | BindingFlags.NonPublic, null, new object[] { settingsPath }, null)!);
            try
            {
                Assert(!disabledTopmost.IsAlwaysOnTop,
                    "The disabled Always on top setting was not restored after restart.");
            }
            finally { disabledTopmost.Dispose(); }
        }
        finally { restored.Dispose(); }
    }
    finally
    {
        model.Dispose();
        try { File.Delete(settingsPath); }
        catch (IOException) { }
    }
    Console.WriteLine("SSB detection OSD SNR levels, filtering, visibility, DPI placement, stable row rendering/clicks and settings persistence passed.");
    return;
}

if (args.Contains("--ssb-detections-native-only"))
{
    Assert(OperatingSystem.IsWindows(), "The native SSB detections OSD check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var assembly = typeof(MainViewModel).Assembly;
    var windowType = assembly.GetType("FTX1Control.Views.SsbDetectionsOsdWindow")!;
    var modeType = assembly.GetType("FTX1Control.Services.SsbMode")!;
    var itemType = assembly.GetType("FTX1Control.Services.SsbDetectionOsdItem")!;
    var selectionType = assembly.GetType("FTX1Control.Services.SsbDetectionOsdSelection")!;
    var sortType = assembly.GetType("FTX1Control.Services.SsbDetectionOsdSortOrder")!;
    var window = (Window)Activator.CreateInstance(windowType, nonPublic: true)!;
    var screen = window.Screens.Primary
        ?? throw new InvalidOperationException("No primary screen is available.");
    var scale = screen.Scaling;
    var position = new PixelPoint(screen.WorkingArea.X + (int)Math.Ceiling(24 * scale),
        screen.WorkingArea.Y + (int)Math.Ceiling(24 * scale));
    var items = Array.CreateInstance(itemType, 1);
    items.SetValue(Activator.CreateInstance(itemType, new object[]
    {
        14_100_000L, Enum.Parse(modeType, "Usb"), 12d, true
    }), 0);
    var selection = Activator.CreateInstance(selectionType,
        new object[] { items, 1, 0, 0 })!;
    windowType.GetMethod("UpdateItems", PrivateInstance)!.Invoke(window,
        new object[] { selection, 14_100_000L, 100,
            Enum.Parse(sortType, "Frequency"), false });
    windowType.GetMethod("SetWindowGeometry", PrivateInstance)!.Invoke(window,
        new object[] { position, 176d, 244d });
    var foreground = OsdNativeChecks.GetForegroundWindow();
    var focus = OsdNativeChecks.GetFocus();
    var selectedFrequency = 0L;
    Action<long, object> captureSelection = (frequency, _) => selectedFrequency = frequency;
    var selectedEvent = windowType.GetEvent("DetectionSelected", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var selectedParameters = selectedEvent.EventHandlerType!.GetMethod("Invoke")!.GetParameters()
        .Select(parameter => Expression.Parameter(parameter.ParameterType)).ToArray();
    var selectedHandler = Expression.Lambda(selectedEvent.EventHandlerType,
        Expression.Invoke(Expression.Constant(captureSelection), selectedParameters[0],
            Expression.Convert(selectedParameters[1], typeof(object))),
        selectedParameters).Compile();
    selectedEvent.GetAddMethod(true)!.Invoke(window, new object[] { selectedHandler });
    try
    {
        windowType.GetMethod("ShowPrepared", PrivateInstance)!.Invoke(window, null);
        window.UpdateLayout();
        var handle = window.TryGetPlatformHandle()!.Handle;
        var extendedStyle = OsdNativeChecks.GetWindowLongPtr(handle, -20).ToInt64();
        var nativeStyle = OsdNativeChecks.GetWindowLongPtr(handle, -16).ToInt64();
        Assert((extendedStyle & 0x08080080) == 0x08080080
            && (extendedStyle & (0x40000 | 0x20)) == 0
            && (nativeStyle & 0x00C00000) == 0
            && (extendedStyle & 0x8) != 0,
            $"The interactive OSD has unsuitable native styles: ex=0x{extendedStyle:X}, style=0x{nativeStyle:X}.");
        Assert(!window.IsActive && OsdNativeChecks.GetForegroundWindow() == foreground
            && OsdNativeChecks.GetFocus() == focus,
            "Showing the interactive OSD activated it or changed keyboard focus.");

        var rows = window.FindControl<StackPanel>("RowsPanel")!;
        var row = (Button)rows.Children[0];
        var screenPoint = row.PointToScreen(new Point(row.Bounds.Width / 2, row.Bounds.Height / 2));
        var nativePoint = new OsdNativeChecks.Point(screenPoint.X, screenPoint.Y);
        Assert(OsdNativeChecks.WindowFromPoint(nativePoint) == handle,
            "The interactive SSB row did not receive native hit-testing.");
        Assert(OsdNativeChecks.SendMessage(handle, 0x0021, IntPtr.Zero, IntPtr.Zero).ToInt32() == 3,
            "WM_MOUSEACTIVATE did not return MA_NOACTIVATE.");
        Assert(!window.IsActive && OsdNativeChecks.GetForegroundWindow() == foreground
            && OsdNativeChecks.GetFocus() == focus,
            "WM_MOUSEACTIVATE changed window activation or keyboard focus.");
        row.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert(selectedFrequency == 14_100_000 && !window.IsActive,
            "The rendered row did not route its click to the selected frequency.");
        Assert(window.IsVisible && row.IsVisible && window.FindControl<TextBlock>("CountText")?.Text == "1",
            "The native SSB detection OSD did not render its visible row and count.");
        Console.WriteLine("Native SSB detections OSD rendering, hit-testing, routed click, no-activation styles and focus retention passed.");
    }
    finally { window.Close(); }
    return;
}

if (args.Contains("--ssb-chart-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
    var assembly = typeof(MainViewModel).Assembly;
    var graphType = assembly.GetType("FTX1Control.Views.SsbDiagnosticControl")!;
    var pointType = assembly.GetType("FTX1Control.Services.SsbDiagnosticPoint")!;
    var profileType = assembly.GetType("FTX1Control.Services.SsbDiagnosticProfile")!;
    var viewType = assembly.GetType("FTX1Control.Services.SsbDiagnosticView")!;
    var points = Array.CreateInstance(pointType, 5);
    var values = new[]
    {
        (14_195_000L, 0.1, false, false), (14_198_000L, 0.8, true, true),
        (14_200_000L, 0.2, false, false), (14_202_000L, 0.6, true, false),
        (14_205_000L, 0.1, false, false)
    };
    for (var i = 0; i < values.Length; i++)
        points.SetValue(Activator.CreateInstance(pointType,
            new object[] { values[i].Item1, values[i].Item2, 0.4, values[i].Item3, values[i].Item4, values[i].Item4, values[i].Item2, false, false }), i);
    var profile = Activator.CreateInstance(profileType,
        new object?[] { points, Enum.Parse(viewType, "MatchScore"), null, null })!;
    var control = (Control)Activator.CreateInstance(graphType, nonPublic: true)!;
    var window = new Window { Width = 216, Height = 55, Content = control };
    try
    {
        window.Show();
        window.UpdateLayout();
        Assert(window.Screens.Primary is not null, "The headless chart requires a screen for tooltip layout.");
        graphType.GetMethod("Update", PrivateInstance)!.Invoke(control, new object[] { profile, 14_200_000d, 10_000d });
        using var rendered = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("The SSB graph did not render.");
        using var bitmap = new WriteableBitmap(rendered.PixelSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var fb = bitmap.Lock();
        rendered.CopyPixels(fb);
        var image = new byte[fb.RowBytes * rendered.PixelSize.Height];
        Marshal.Copy(fb.Address, image, 0, image.Length);
        bool ColorNear(int centerX, int centerY, Func<byte, byte, byte, bool> predicate)
        {
            for (var y = Math.Max(0, centerY - 4); y <= Math.Min(rendered.PixelSize.Height - 1, centerY + 4); y++)
            for (var x = Math.Max(0, centerX - 4); x <= Math.Min(rendered.PixelSize.Width - 1, centerX + 4); x++)
            {
                var p = y * fb.RowBytes + x * 4;
                if (predicate(image[p + 2], image[p + 1], image[p])) return true;
            }
            return false;
        }
        Assert(ColorNear(68, 11, (r, g, b) => g > 170 && g > r + 30),
            "The accepted maximum is missing or misaligned.");
        Assert(ColorNear(148, 22, (r, g, b) => r > 190 && r > g + 50),
            "The rejected maximum is missing or misaligned.");
        Assert(Enumerable.Range(10, 196).Any(x => ColorNear(x, 32, (r, g, b) => r > 180 && g > 90 && b < 80)),
            "The shape acceptance threshold is missing.");
        var richProfile = CreateSsbHoverProfile();
        graphType.GetMethod("Update", PrivateInstance)!.Invoke(control, new object[] { richProfile, 14_200_000d, 10_000d });
        var osdType = assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
        var policy = osdType.GetMethod("ShouldEnableDiagnosticInteraction", BindingFlags.Static | BindingFlags.NonPublic)!;
        var styles = osdType.GetMethod("GetOsdExtendedStyle", BindingFlags.Static | BindingFlags.NonPublic)!;
        for (int mask = 0; mask < 32; mask++)
        {
            var flags = Enumerable.Range(0, 5).Select(i => (mask & (1 << i)) != 0).ToArray();
            Assert((bool)policy.Invoke(null, new object[] { flags[0], flags[1], flags[2], flags[3] || flags[4] })!
                == (flags[0] && flags[1] && flags[2] && (flags[3] || flags[4])),
                $"Unexpected OSD interaction policy for mask {mask}.");
        }
        foreach (var original in new[] { 0L, 0x40020L })
        {
            var style = (long)styles.Invoke(null, new object[] { original })!;
            Assert((style & 0x080800A0) == 0x080800A0 && (style & 0x40000) == 0,
                "OSD style calculation lost click-through, NOACTIVATE, layered or tool-window flags.");
        }
        var pointList = ((System.Collections.IEnumerable)profileType.GetProperty("Points")!.GetValue(richProfile)!)
            .Cast<object>().ToArray();
        var selectedIndex = Array.FindIndex(pointList, p => (bool)pointType.GetProperty("Accepted")!.GetValue(p)!
            && (bool)pointType.GetProperty("LocalMaximum")!.GetValue(p)!);
        Assert(selectedIndex >= 0, "The hover fixture has no visible accepted candidate.");
        var selectedHz = (long)pointType.GetProperty("FrequencyHz")!.GetValue(pointList[selectedIndex])!;
        var selectedValue = (double)pointType.GetProperty("Value")!.GetValue(pointList[selectedIndex])!;
        if (!double.IsFinite(selectedValue))
            selectedValue = (double)pointType.GetProperty("Shape")!.GetValue(pointList[selectedIndex])!;
        Point CandidatePosition() => new(8 + (control.Bounds.Width - 16) * (0.5 + (selectedHz - 14_200_000d) / 10_000),
            (1 - Math.Clamp(selectedValue, 0, 1)) * (control.Bounds.Height - 1));
        void Move(Point point)
        {
            window.MouseMove(control.TranslatePoint(point, window)!.Value);
            Dispatcher.UIThread.RunJobs();
        }
        string? TooltipText() => SsbTooltipText(control);
        object? Hovered() => graphType.GetField("_hovered", PrivateInstance)!.GetValue(control);
        void Layers(SsbDiagnosticLayers layers) =>
            graphType.GetMethod("SetLayers", PrivateInstance)!.Invoke(control, new object[] { layers });
        void UpdateProfile(object value) =>
            graphType.GetMethod("Update", PrivateInstance)!.Invoke(control, new object[] { value, 14_200_000d, 10_000d });
        var cloneMethod = typeof(object).GetMethod("MemberwiseClone", PrivateInstance)!;
        var snapshotProperty = profileType.GetProperty("Snapshot")!;
        var sourceSnapshot = snapshotProperty.GetValue(richProfile)!;
        var candidatesProperty = sourceSnapshot.GetType().GetProperty("Candidates")!;
        var sourceCandidates = ((System.Collections.IEnumerable)candidatesProperty.GetValue(sourceSnapshot)!).Cast<object>().ToArray();
        object ProfileWithCandidate(double score, bool visible = true)
        {
            var candidate = cloneMethod.Invoke(sourceCandidates[selectedIndex], null)!;
            candidate.GetType().GetProperty("Score")!.SetValue(candidate, score);
            var candidates = Array.CreateInstance(candidate.GetType(), sourceCandidates.Length);
            for (int i = 0; i < sourceCandidates.Length; i++)
                candidates.SetValue(i == selectedIndex ? candidate : sourceCandidates[i], i);
            var snapshot = cloneMethod.Invoke(sourceSnapshot, null)!;
            candidatesProperty.SetValue(snapshot, candidates);
            var result = cloneMethod.Invoke(richProfile, null)!;
            snapshotProperty.SetValue(result, snapshot);
            if (!visible)
            {
                var replacedPoints = Array.CreateInstance(pointType, pointList.Length);
                for (int i = 0; i < pointList.Length; i++)
                {
                    var point = cloneMethod.Invoke(pointList[i], null)!;
                    pointType.GetProperty("LocalMaximum")!.SetValue(point, false);
                    replacedPoints.SetValue(point, i);
                }
                profileType.GetProperty("Points")!.SetValue(result, replacedPoints);
            }
            return result;
        }
        Layers(new SsbDiagnosticLayers { Tooltip = true });
        var target = CandidatePosition();
        Move(target);
        Assert(Hovered() is not null && SsbTooltipOpen(control) && TooltipText()!.Contains("EdgeContrastDb"),
            "Moving over a visible candidate did not open the complete tooltip without clicking.");
        Assert(SsbTooltip(control) is { IsHitTestVisible: false, Focusable: false }
            && !ToolTip.GetServiceEnabled(control) && ToolTip.GetTip(control) is null,
            "The diagnostic tooltip can intercept pointer input or focus.");
        var tooltip = SsbTooltip(control)!;
        var opened = 0;
        var closed = 0;
        tooltip.PropertyChanged += (_, e) =>
        {
            if (e.Property == Visual.IsVisibleProperty)
            {
                if (SsbTooltipOpen(control)) opened++; else closed++;
            }
        };
        var initialHovered = Hovered();
        UpdateProfile(ProfileWithCandidate(0.1234));
        Assert(Hovered() is not null && !ReferenceEquals(initialHovered, Hovered())
            && ReferenceEquals(tooltip, SsbTooltip(control)) && TooltipText()!.Contains(0.1234.ToString("F4"))
            && SsbTooltipOpen(control) && opened == 0 && closed == 0,
            "A stationary pointer lost its tooltip, content or passive window identity on a new snapshot.");
        UpdateProfile(ProfileWithCandidate(0.2345));
        Assert(TooltipText()!.Contains(0.2345.ToString("F4")) && opened == 0 && closed == 0,
            "Subsequent live updates reopened the tooltip or retained obsolete content.");
        var textChanges = 0;
        tooltip.GetVisualDescendants().OfType<TextBlock>().First().PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty) textChanges++;
        };
        UpdateProfile(ProfileWithCandidate(0.2345));
        Assert(textChanges == 0 && opened == 0 && closed == 0,
            "An equivalent snapshot caused unnecessary tooltip UI updates.");
        UpdateProfile(ProfileWithCandidate(0.2345, visible: false));
        Assert(Hovered() is null && !SsbTooltipOpen(control),
            "A disappearing candidate retained hover or an open tooltip.");
        UpdateProfile(richProfile);
        Move(new Point(0, control.Bounds.Height - 1));
        Assert(Hovered() is null && !SsbTooltipOpen(control), "Moving away retained the candidate tooltip.");
        Move(target);
        Layers(new SsbDiagnosticLayers { Regions = true });
        Assert(Hovered() is not null && !SsbTooltipOpen(control),
            "Regions-only lost candidate selection or displayed a tooltip.");
        byte[] RenderPixels()
        {
            using var frame = window.CaptureRenderedFrame()!;
            using var copy = new WriteableBitmap(frame.PixelSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var buffer = copy.Lock();
            frame.CopyPixels(buffer);
            var pixels = new byte[buffer.RowBytes * frame.PixelSize.Height];
            Marshal.Copy(buffer.Address, pixels, 0, pixels.Length);
            return pixels;
        }
        var regionsPixels = RenderPixels();
        Layers(new SsbDiagnosticLayers { Tooltip = true });
        Assert(Hovered() is not null && SsbTooltipOpen(control)
            && !regionsPixels.SequenceEqual(RenderPixels()), "Regions did not independently alter the rendered graph.");
        Layers(new SsbDiagnosticLayers());
        Assert(Hovered() is null && !SsbTooltipOpen(control), "Disabling both layers retained hover.");
        Layers(new SsbDiagnosticLayers { Tooltip = true, BeforeSelection = true,
            Accepted = false, ClassificationRejected = false, NmsRejected = false });
        var candidateBefore = (bool)sourceCandidates[selectedIndex].GetType().GetProperty("BeforeSelection")!
            .GetValue(sourceCandidates[selectedIndex])!;
        Move(target.WithY(Math.Min(control.Bounds.Height - 3, target.Y + 7)));
        Assert((Hovered() is not null) == candidateBefore,
            "Before-selection hover does not match the visibility of the yellow marker.");
        Layers(new SsbDiagnosticLayers { Tooltip = true, Accepted = false,
            ClassificationRejected = false, NmsRejected = false });
        Move(target);
        Assert(Hovered() is null && !SsbTooltipOpen(control), "Invisible markers can still be hovered.");
        var nearbyPoints = Array.CreateInstance(pointType, 2);
        var nearbyCandidates = Array.CreateInstance(sourceCandidates[selectedIndex].GetType(), 2);
        for (int i = 0; i < 2; i++)
        {
            var point = cloneMethod.Invoke(pointList[selectedIndex], null)!;
            pointType.GetProperty("FrequencyHz")!.SetValue(point, selectedHz + i * 500);
            nearbyPoints.SetValue(point, i);
            var candidate = cloneMethod.Invoke(sourceCandidates[selectedIndex], null)!;
            candidate.GetType().GetProperty("EdgeHz")!.SetValue(candidate, (double)selectedHz + i * 500);
            nearbyCandidates.SetValue(candidate, i);
        }
        var nearbySnapshot = cloneMethod.Invoke(sourceSnapshot, null)!;
        candidatesProperty.SetValue(nearbySnapshot, nearbyCandidates);
        var nearbyProfile = cloneMethod.Invoke(richProfile, null)!;
        profileType.GetProperty("Points")!.SetValue(nearbyProfile, nearbyPoints);
        snapshotProperty.SetValue(nearbyProfile, nearbySnapshot);
        Layers(new SsbDiagnosticLayers { Tooltip = true });
        UpdateProfile(nearbyProfile);
        var findCandidate = graphType.GetMethod("FindCandidate", PrivateInstance)!;
        object? Find(Point position) => findCandidate.Invoke(control, new object[] { position });
        Assert(ReferenceEquals(Find(target.WithX(target.X + 6)), nearbyCandidates.GetValue(1)),
            "Overlapping hover radii did not select the closest candidate.");
        Assert(ReferenceEquals(Find(target.WithX(target.X - 8.99)), nearbyCandidates.GetValue(0))
            && Find(target.WithX(target.X - 9.01)) is null,
            "Candidate hit-testing did not preserve the nine-pixel hover radius.");
        Assert(Find(new Point(0, target.Y)) is null && Find(new Point(target.X, control.Bounds.Height)) is null,
            "Hover selected a candidate outside the visible plot.");
        var mixedPoints = Array.CreateInstance(pointType, 3);
        var mixedCandidates = Array.CreateInstance(sourceCandidates[selectedIndex].GetType(), 3);
        for (int i = 0; i < 3; i++)
        {
            var point = cloneMethod.Invoke(pointList[selectedIndex], null)!;
            pointType.GetProperty("FrequencyHz")!.SetValue(point, selectedHz + (i - 1) * 1500);
            pointType.GetProperty("Contextual")!.SetValue(point, i == 1);
            mixedPoints.SetValue(point, i);
            var candidate = cloneMethod.Invoke(sourceCandidates[selectedIndex], null)!;
            candidate.GetType().GetProperty("EdgeHz")!.SetValue(candidate, (double)selectedHz + (i - 1) * 1500);
            candidate.GetType().GetProperty("Components")!.SetValue(candidate, i == 1
                ? new Dictionary<string, double> { ["RegionWidthHz"] = 5000, ["ContextLeakagePenalty"] = 0.4,
                    ["NoiseDbFs"] = double.PositiveInfinity, ["ContextCorrectedMatchScore"] = double.NaN }
                : new Dictionary<string, double> { ["LeakagePenalty"] = 0.7, ["EdgeScore"] = 0.6,
                    ["NoiseDbFs"] = -120, ["LevelScore"] = 0.5, ["EffectiveLevelScore"] = 0.7,
                    ["ShapeConfidence"] = 0.8, ["OnsetScore"] = 0.9, ["OccupiedScore"] = 0.6,
                    ["AsymmetryScore"] = 0.4, ["TrendScore"] = 0.5, ["ReturnScore"] = 0.3,
                    ["LevelExponent"] = 0.75, ["BaselineMatchScore"] = 0.2,
                    ["EffectiveMatchScoreThreshold"] = 0.18, ["MatchScoreDelta"] = 0.03 });
            var measurementType = assembly.GetType("FTX1Control.Services.SsbDiagnosticMeasurement")!;
            var failedMeasurement = Activator.CreateInstance(measurementType,
                new object[] { "SyntheticFailedCriterion", 0.1, ">=", 0.5, false })!;
            var measurements = Array.CreateInstance(measurementType, 1);
            measurements.SetValue(failedMeasurement, 0);
            candidate.GetType().GetProperty("Measurements")!.SetValue(candidate, measurements);
            mixedCandidates.SetValue(candidate, i);
        }
        var mixedSnapshot = cloneMethod.Invoke(sourceSnapshot, null)!;
        candidatesProperty.SetValue(mixedSnapshot, mixedCandidates);
        var mixedProfile = cloneMethod.Invoke(richProfile, null)!;
        profileType.GetProperty("Points")!.SetValue(mixedProfile, mixedPoints);
        snapshotProperty.SetValue(mixedProfile, mixedSnapshot);
        var componentCurve = graphType.GetMethod("ComponentCurve", BindingFlags.Static | BindingFlags.NonPublic)!;
        (double Frequency, double Value)[] Curve(string name) =>
            ((IEnumerable<(double Frequency, double Value)>)componentCurve.Invoke(null,
                new object[] { mixedCandidates, name, (Func<double, double>)(v => v) })!).ToArray();
        foreach (var name in new[] { "LeakagePenalty", "EdgeScore", "NoiseDbFs" })
        {
            var curve = Curve(name);
            Assert(curve.Length == 3 && double.IsFinite(curve[0].Value)
                && double.IsNaN(curve[1].Value) && double.IsFinite(curve[2].Value),
                $"{name} did not preserve the missing or non-finite point as a curve break.");
        }
        Assert(Curve("ContextCorrectedMatchScore").All(p => double.IsNaN(p.Value)),
            "Non-finite contextual values were rendered as real measurements.");
        var exportType = assembly.GetType("FTX1Control.Services.SsbDiagnosticExport")!;
        var jsonOptions = (JsonSerializerOptions)exportType.GetField("JsonOptions", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
        using (var json = JsonDocument.Parse(JsonSerializer.Serialize(mixedSnapshot, mixedSnapshot.GetType(), jsonOptions)))
        {
            var components = json.RootElement.GetProperty("Candidates")[1].GetProperty("Components");
            Assert(components.GetProperty("ContextLeakagePenalty").GetDouble() == 0.4
                && !components.TryGetProperty("LeakagePenalty", out _)
                && !components.TryGetProperty("EdgeScore", out _)
                && components.GetProperty("NoiseDbFs").GetString() == "Infinity"
                && components.GetProperty("ContextCorrectedMatchScore").GetString() == "NaN",
                "Diagnostic export conflated contextual and missing components or lost non-finite values.");
        }
        var noCurves = new SsbDiagnosticLayers
        {
            MatchScore = false, Accepted = false, ClassificationRejected = false, NmsRejected = false
        };
        UpdateProfile(mixedProfile);
        Layers(noCurves);
        var withoutLeakage = RenderPixels();
        Layers(noCurves with { Leakage = true });
        Assert(withoutLeakage.SequenceEqual(RenderPixels()),
            "The leakage curve bridged a candidate with a missing component.");
        var contextComponents = (Dictionary<string, double>)mixedCandidates.GetValue(1)!.GetType()
            .GetProperty("Components")!.GetValue(mixedCandidates.GetValue(1))!;
        contextComponents.Add("LeakagePenalty", 0.7);
        control.InvalidateVisual();
        Assert(!withoutLeakage.SequenceEqual(RenderPixels()),
            "The leakage layer did not render a continuous curve when all components were present.");
        contextComponents.Remove("LeakagePenalty");
        var allLayers = new SsbDiagnosticLayers
        {
            LiveFft = true, Aggregated = true, Smoothed = true, MatchScore = true,
            Leakage = true, EdgeScore = true, Accepted = true, BeforeSelection = true,
            ClassificationRejected = true, NmsRejected = true, StabilizationBlocked = true,
            Tracks = true, Regions = true, Tooltip = true, Legend = true, NoiseFloor = true,
            EnergyRegions = true, NoiseRelativeEdgeContrast = true, ContextualMatchScore = true,
            ContextualCandidates = true, ContextualAccepted = true,
            LevelScore = true, EffectiveLevelScore = true, ShapeConfidence = true, OnsetScore = true,
            OccupiedScore = true, AsymmetryScore = true, TrendScore = true, ReturnScore = true,
            BaselineMatchScore = true, TemporalScore = true, TemporalPeakScore = true,
            TemporalConfidence = true, TemporalFrequencyStability = true, TemporalMatchScore = true,
            TemporalConfirmations = true, TemporalCandidates = true, TemporalRejected = true,
            TemporalAccepted = true, TemporalDetections = true
        };
        window.Height = 150;
        window.UpdateLayout();
        Layers(allLayers);
        UpdateProfile(mixedProfile);
        using (var mixedFrame = window.CaptureRenderedFrame())
            Assert(mixedFrame is not null, "Mixed candidate diagnostics did not render.");
        Point MixedPosition(int index, bool isFrozen = false) => new(
            8 + (control.Bounds.Width - 16) * (0.5 + (selectedHz + (index - 1) * 1500 - 14_200_000d) / 10_000),
            (1 - Math.Clamp(selectedValue, 0, 1)) * (control.Bounds.Height - (isFrozen ? 65 : 0) - 30 - 1));
        Move(MixedPosition(0));
        var basicTip = TooltipText() ?? "";
        Assert(basicTip.Contains("LeakagePenalty")
            && (basicTip.Contains("Effective LevelScore") || basicTip.Contains("Efektywny LevelScore"))
            && (basicTip.Contains("Baseline MatchScore") || basicTip.Contains("Bazowy MatchScore"))
            && (basicTip.Contains("Level exponent") || basicTip.Contains("Wykładnik oceny poziomu"))
            && (basicTip.Contains("Effective MatchScore threshold") || basicTip.Contains("Efektywny próg MatchScore"))
            && (basicTip.Contains("Experimental - baseline MatchScore") || basicTip.Contains("MatchScore eksperymentalny - bazowy"))
            && basicTip.Contains("SyntheticFailedCriterion") && basicTip.Contains("[FAIL]"),
            $"Basic candidate tooltip lost sensitivity-score components: {basicTip}");
        Move(MixedPosition(1));
        Assert(TooltipText()?.Contains("ContextLeakagePenalty") == true
            && TooltipText()?.Contains("RegionWidthHz") == true
            && TooltipText()?.Contains("SyntheticFailedCriterion") == true
            && TooltipText()?.Contains("[FAIL]") == true
            && TooltipText()?.Contains("Pierwotny LevelScore") != true
            && TooltipText()?.Contains("Original LevelScore") != true,
            "Contextual candidate tooltip lost its distinct components.");
        for (int cycle = 0; cycle < 3; cycle++)
        {
            Layers(allLayers with { Leakage = false, EdgeScore = false, Tooltip = false });
            UpdateProfile(ProfileWithCandidate(0.3 + cycle * 0.01));
            using (var frame = window.CaptureRenderedFrame())
                Assert(frame is not null, "Diagnostics failed when layers were disabled during updates.");
            Layers(allLayers);
            UpdateProfile(mixedProfile);
            using (var frame = window.CaptureRenderedFrame())
                Assert(frame is not null, "Diagnostics failed when layers were re-enabled during updates.");
        }
        Assert((bool)graphType.GetMethod("Freeze", PrivateInstance)!.Invoke(control, null)!,
            "Mixed diagnostics could not be frozen.");
        Move(MixedPosition(1, isFrozen: true));
        Assert(TooltipText()?.Contains("ContextLeakagePenalty") == true,
            "Frozen contextual tooltip lost its components.");
        UpdateProfile(richProfile);
        using (var frame = window.CaptureRenderedFrame())
            Assert(frame is not null, "Frozen mixed diagnostics did not render.");
        graphType.GetMethod("Resume", PrivateInstance)!.Invoke(control, null);
        UpdateProfile(mixedProfile);
        using (var frame = window.CaptureRenderedFrame())
            Assert(frame is not null, "Resumed mixed diagnostics did not render.");
        UpdateProfile(richProfile);
        graphType.GetMethod("SetLayers", PrivateInstance)!.Invoke(control, new object[]
        {
            new SsbDiagnosticLayers { LiveFft = true, Aggregated = true, Smoothed = true, Leakage = true,
                EdgeScore = true, BeforeSelection = true, StabilizationBlocked = true,
                Tracks = true, Regions = true, Tooltip = true, Legend = true }
        });
        Assert((bool)graphType.GetMethod("Freeze", PrivateInstance)!.Invoke(control, null)!,
            "A complete diagnostic graph could not be frozen.");
        window.Height = 150;
        window.UpdateLayout();
        var frozen = graphType.GetProperty("ExportSnapshot", PrivateInstance)!.GetValue(control)!;
        Assert((bool)frozen.GetType().GetProperty("PresentationFrozen")!.GetValue(frozen)!
            && (double)frozen.GetType().GetProperty("ViewportCenterHz")!.GetValue(frozen)! == 14_200_000
            && (double)frozen.GetType().GetProperty("ViewportWidthHz")!.GetValue(frozen)! == 10_000,
            "Frozen export lost the diagnostic viewport.");
        graphType.GetMethod("Update", PrivateInstance)!.Invoke(control, new object?[] { null, 14_210_000d, 4000d });
        var stillFrozen = graphType.GetProperty("ExportSnapshot", PrivateInstance)!.GetValue(control)!;
        Assert(stillFrozen.GetType().GetProperty("AnalysisUtc")!.GetValue(stillFrozen)!.Equals(
            frozen.GetType().GetProperty("AnalysisUtc")!.GetValue(frozen))
            && (double)stillFrozen.GetType().GetProperty("ViewportCenterHz")!.GetValue(stillFrozen)! == 14_200_000,
            "Live RF updates replaced frozen diagnostic data.");
        var richPoints = (System.Collections.IEnumerable)profileType.GetProperty("Points")!.GetValue(richProfile)!;
        var acceptedPoint = richPoints.Cast<object>().First(p => (bool)pointType.GetProperty("Accepted")!.GetValue(p)!);
        var hz = (long)pointType.GetProperty("FrequencyHz")!.GetValue(acceptedPoint)!;
        var score = (double)pointType.GetProperty("Shape")!.GetValue(acceptedPoint)!;
        var plotHeight = control.Bounds.Height - 95;
        var hoverPosition = new Point(8 + (control.Bounds.Width - 16) * (0.5 + (hz - 14_200_000d) / 10_000),
            Math.Max(1, (1 - Math.Clamp(score, 0, 1)) * (plotHeight - 1)));
        window.MouseMove(control.TranslatePoint(hoverPosition, window)!.Value);
        Dispatcher.UIThread.RunJobs();
        var tip = TooltipText();
        Assert(tip is not null && tip.Contains("EdgeContrastDb")
            && (tip.Contains("Track", StringComparison.OrdinalIgnoreCase) || tip.Contains("Ślad", StringComparison.Ordinal)),
            $"Frozen candidate tooltip lost measured values or associated track information: {tip ?? "<null>"}; bounds={control.Bounds}; position={hoverPosition}");
        var frozenTooltip = SsbTooltip(control);
        UpdateProfile(ProfileWithCandidate(0.9876));
        Assert(TooltipText() == tip && ReferenceEquals(frozenTooltip, SsbTooltip(control))
            && SsbTooltipOpen(control), "Live data changed a frozen tooltip.");
        Move(new Point(0, control.Bounds.Height - 1));
        Move(hoverPosition);
        Assert(TooltipText() == tip && Hovered() is not null,
            "Hovering again while frozen did not use the frozen snapshot.");
        using var layeredFrame = window.CaptureRenderedFrame()
            ?? throw new InvalidOperationException("Frozen diagnostic layers did not render.");
        graphType.GetMethod("SetLayers", PrivateInstance)!.Invoke(control,
            new object[] { new SsbDiagnosticLayers { LiveFft = true, MatchScore = false, Tooltip = true,
                Accepted = false, ClassificationRejected = false, NmsRejected = false } });
        Assert(graphType.GetProperty("ExportSnapshot", PrivateInstance)!.GetValue(control) is not null,
            "Toggling layers discarded the frozen snapshot.");
        using var fftOnly = window.CaptureRenderedFrame()!;
        using var fftBitmap = new WriteableBitmap(fftOnly.PixelSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using var fftBuffer = fftBitmap.Lock();
        fftOnly.CopyPixels(fftBuffer);
        var fftPixels = new byte[fftBuffer.RowBytes * fftOnly.PixelSize.Height];
        Marshal.Copy(fftBuffer.Address, fftPixels, 0, fftPixels.Length);
        var liveLevels = ((System.Collections.IEnumerable)frozen.GetType().GetProperty("LiveDbFs")!.GetValue(frozen)!)
            .Cast<double>().ToArray();
        var expectedFftY = (int)Math.Round((1 - (liveLevels[1024] + 140) / 100) * (control.Bounds.Height - 66));
        var grayFft = false;
        for (int y = expectedFftY - 2; y <= expectedFftY + 2; y++)
            for (int x = 106; x <= 110; x++)
            {
                var p = y * fftBuffer.RowBytes + x * 4;
                grayFft |= fftPixels[p] > 80 && Math.Abs(fftPixels[p] - fftPixels[p + 1]) < 8
                    && Math.Abs(fftPixels[p + 1] - fftPixels[p + 2]) < 8;
            }
        Assert(grayFft, "The independent live FFT layer did not render actual dBFS at the RF-aligned frequency.");
        graphType.GetMethod("Resume", PrivateInstance)!.Invoke(control, null);
        window.Height = 55;
        window.UpdateLayout();
        Layers(new SsbDiagnosticLayers { Tooltip = true, Regions = true });
        Move(CandidatePosition());
        UpdateProfile(ProfileWithCandidate(0.9876));
        Assert(TooltipText()!.Contains(0.9876.ToString("F4")) && SsbTooltipOpen(control),
            "Resume did not restore stationary-pointer live tooltip updates.");
        graphType.GetMethod("Update", PrivateInstance)!.Invoke(control, new object?[] { null, 14_210_000d, 4000d });
        Assert(graphType.GetProperty("ExportSnapshot", PrivateInstance)!.GetValue(control) is null,
            "Resume did not return the graph to current live data.");
        Assert(!SsbTooltipOpen(control) && Hovered() is null, "Clearing the profile retained tooltip or regions.");
        var model = CreateIsolatedModel();
        var serviceType = assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
        var service = Activator.CreateInstance(serviceType, new object[] { model })!;
        try
        {
            var worker = serviceType.GetField("_ssbDetector", PrivateInstance)!.GetValue(service)!;
            var recorder = serviceType.GetField("_ssbRecorder", PrivateInstance)!.GetValue(service)!;
            foreach (var enabled in new[] { true, false })
            {
                model.SdrSsbAdjacentEmissionDetectionEnabled = enabled;
                var options = worker.GetType().GetField("_options", PrivateInstance)!.GetValue(worker)!;
                var radio = recorder.GetType().GetField("_radio", PrivateInstance)!.GetValue(recorder)!;
                var recordedOptions = radio.GetType().GetProperty("Options")!.GetValue(radio)!;
                Assert((bool)options.GetType().GetProperty("AdjacentEmissionDetectionEnabled")!.GetValue(options)! == enabled
                    && (bool)recordedOptions.GetType().GetProperty("AdjacentEmissionDetectionEnabled")!.GetValue(recordedOptions)! == enabled,
                    $"Contextual option={enabled} did not reach the worker and recorder immediately.");
            }
        }
        finally { ((IDisposable)service).Dispose(); }

        var temporalStatusType = assembly.GetType("FTX1Control.Services.SsbCandidateStatus")!;
        var modeType = assembly.GetType("FTX1Control.Services.SsbMode")!;
        var regionType = assembly.GetType("FTX1Control.Services.SsbAnalysisRegion")!;
        object TemporalCandidate(double edgeHz, string status, double score, bool detection,
            IReadOnlyDictionary<string, double> components)
        {
            var candidate = Activator.CreateInstance(sourceCandidates[selectedIndex].GetType(),
                new object[]
                {
                    edgeHz, Enum.Parse(modeType, "Usb"), score, components,
                        Array.CreateInstance(assembly.GetType("FTX1Control.Services.SsbDiagnosticMeasurement")!, 0),
                        Array.CreateInstance(regionType, 0)
                })!;
            candidate.GetType().GetProperty("IsTemporal")!.SetValue(candidate, true);
            candidate.GetType().GetProperty("Status")!.SetValue(candidate, Enum.Parse(temporalStatusType, status));
            candidate.GetType().GetProperty("Reason")!.SetValue(candidate, "HeadlessTemporalRender");
            return candidate;
        }
        var temporalMetrics = new Dictionary<string, double>
        {
            ["TemporalScore"] = 0.72, ["TemporalPeakScore"] = 0.91, ["TemporalConfidence"] = 0.81,
            ["TemporalFrequencyStability"] = 0.95, ["TemporalMatchScore"] = 0.75,
            ["IndependentConfirmations"] = 4, ["TemporalDetection"] = 1,
            ["ObservationCount"] = 7, ["EstimatedCarrierHz"] = 14_203_000
        };
        var temporalAccepted = TemporalCandidate(14_203_000, "TemporalAccepted", 0.75, true, temporalMetrics);
        var temporalRejected = TemporalCandidate(14_204_500, "TemporalRejected", 0.3, false,
            new Dictionary<string, double>
            {
                ["TemporalScore"] = double.NaN, ["TemporalConfidence"] = 0.2,
                ["IndependentConfirmations"] = 2, ["TemporalDetection"] = 0, ["ObservationCount"] = 3
            });
        var temporalProfile = cloneMethod.Invoke(richProfile, null)!;
        var temporalCurveMethod = graphType.GetMethod("TemporalCurve", BindingFlags.Static | BindingFlags.NonPublic)!;
        var temporalSamples = Array.CreateInstance(sourceCandidates[selectedIndex].GetType(), 8);
        var temporalSampleValues = new[]
        {
            temporalAccepted,
            TemporalCandidate(14_197_000, "TemporalPotential", 0.4, false,
                new Dictionary<string, double> { ["ObservationCount"] = 1, ["TemporalScore"] = 0.4 }),
            TemporalCandidate(14_199_000, "TemporalPotential", 0.3, false,
                new Dictionary<string, double> { ["ObservationCount"] = 1, ["TemporalScore"] = 0.3 }),
            TemporalCandidate(14_199_000, "TemporalPotential", 0.7, false,
                new Dictionary<string, double> { ["ObservationCount"] = 2, ["TemporalScore"] = 0.7 }),
            TemporalCandidate(14_201_000, "TemporalPotential", 0.5, false,
                new Dictionary<string, double> { ["ObservationCount"] = 1 }),
            TemporalCandidate(14_200_000, "TemporalPotential", 0.5, false,
                new Dictionary<string, double> { ["ObservationCount"] = 0, ["TemporalScore"] = 0.5 }),
            TemporalCandidate(14_202_000, "TemporalPotential", 0.5, false,
                new Dictionary<string, double> { ["ObservationCount"] = 1, ["TemporalScore"] = double.PositiveInfinity }),
            TemporalCandidate(14_201_000, "TemporalPotential", 0.5, false,
                new Dictionary<string, double> { ["ObservationCount"] = 1, ["TemporalScore"] = 0.6 })
        };
        for (var i = 0; i < temporalSampleValues.Length; i++)
            temporalSamples.SetValue(temporalSampleValues[i], i);
        var temporalCurve = ((IEnumerable<(double Frequency, double Value)>)temporalCurveMethod.Invoke(null,
            new object[] { temporalSamples, "TemporalScore", (Func<double, double>)(v => v) })!).ToArray();
        Assert(temporalCurve.Length == 5 && temporalCurve[0].Frequency == 14_197_000
            && temporalCurve[1].Frequency == 14_199_000 && Math.Abs(temporalCurve[1].Value - 0.5) < 0.0001
            && temporalCurve[2].Frequency == 14_201_000 && double.IsNaN(temporalCurve[2].Value)
            && temporalCurve[3].Frequency == 14_202_000 && double.IsNaN(temporalCurve[3].Value)
            && temporalCurve[4].Frequency == 14_203_000,
            "Temporal curve did not sort and aggregate groups or preserve missing values.");
        profileType.GetProperty("TemporalCandidates")!.SetValue(temporalProfile, temporalSamples);
        window.Height = 150;
        window.UpdateLayout();
        UpdateProfile(temporalProfile);
        Layers(noCurves);
        var noTemporalPixels = RenderPixels();
        Layers(noCurves with { TemporalScore = true });
        var scorePixels = RenderPixels();
        Assert(!noTemporalPixels.SequenceEqual(scorePixels), "Temporal score samples did not render.");
        var width = (int)Math.Round(control.Bounds.Width);
        var gapX = (int)Math.Round(8 + (control.Bounds.Width - 16) * 0.5);
        var gapY = (int)Math.Round((1 - 0.5) * (control.Bounds.Height - 1));
        for (var y = gapY - 2; y <= gapY + 2; y++)
            for (var x = gapX - 2; x <= gapX + 2; x++)
            {
                var pixel = (y * width + x) * 4;
                Assert(noTemporalPixels.AsSpan(pixel, 4).SequenceEqual(scorePixels.AsSpan(pixel, 4)),
                    "Temporal groups were connected through a frequency with no observations.");
            }
        foreach (var layer in new[]
        {
            noCurves with { TemporalPeakScore = true }, noCurves with { TemporalConfidence = true },
            noCurves with { TemporalFrequencyStability = true }, noCurves with { TemporalMatchScore = true },
            noCurves with { TemporalConfirmations = true }
        })
        {
            Layers(layer);
            Assert(!noTemporalPixels.SequenceEqual(RenderPixels()), "An independent temporal metric layer did not render.");
        }
        var noEvidenceProfile = cloneMethod.Invoke(richProfile, null)!;
        var noEvidence = Array.CreateInstance(sourceCandidates[selectedIndex].GetType(), 1);
        noEvidence.SetValue(temporalSampleValues[5], 0);
        profileType.GetProperty("TemporalCandidates")!.SetValue(noEvidenceProfile, noEvidence);
        UpdateProfile(noEvidenceProfile);
        Layers(noCurves with { TemporalCandidates = true, TemporalAccepted = true,
            TemporalRejected = true, TemporalDetections = true });
        Assert(noTemporalPixels.SequenceEqual(RenderPixels()), "A marker was drawn without temporal observations.");
        UpdateProfile(temporalProfile);
        profileType.GetProperty("TemporalCandidates")!.SetValue(temporalProfile,
            Array.CreateInstance(sourceCandidates[selectedIndex].GetType(), 2));
        ((Array)profileType.GetProperty("TemporalCandidates")!.GetValue(temporalProfile)!)
            .SetValue(temporalAccepted, 0);
        ((Array)profileType.GetProperty("TemporalCandidates")!.GetValue(temporalProfile)!)
            .SetValue(temporalRejected, 1);
        window.Height = 150;
        window.UpdateLayout();
        Layers(allLayers);
        UpdateProfile(temporalProfile);
        using (var temporalFrame = window.CaptureRenderedFrame())
            Assert(temporalFrame is not null,
                "All temporal diagnostic layers failed to render incomplete candidate data.");
        var temporalX = (int)Math.Round(8 + (control.Bounds.Width - 16)
            * (0.5 + (14_203_000 - 14_200_000d) / 10_000));
        var temporalY = (int)Math.Round((1 - 0.75) * (control.Bounds.Height - 30 - 1));
        var pixelWidth = (int)Math.Round(control.Bounds.Width);
        var temporalPixels = RenderPixels();
        bool HasTemporalMarker() =>
            Enumerable.Range(Math.Max(0, temporalY - 5), Math.Min(11, temporalPixels.Length / 4))
                .Any(y => Enumerable.Range(Math.Max(0, temporalX - 5), 11).Any(x =>
                {
                    var index = y * pixelWidth * 4 + x * 4;
                    return index + 2 < temporalPixels.Length
                        && temporalPixels[index + 2] > 200 && temporalPixels[index + 1] < 150
                        && temporalPixels[index] > 120;
                }));
        Assert(HasTemporalMarker(), "The accepted temporal candidate marker is missing from the rendered chart.");
        var temporalHover = new Point(temporalX, temporalY);
        Move(temporalHover);
        var temporalTip = TooltipText() ?? "";
        Assert(temporalTip.Contains("Candidate source: temporal")
            || temporalTip.Contains("Źródło kandydata: czasowe"),
            $"Temporal candidates did not expose a distinct tooltip: {temporalTip}");
        Assert(temporalTip.Contains("Independent confirmations")
            || temporalTip.Contains("Niezależne potwierdzenia"),
            "Temporal candidate tooltip omitted independent confirmation count.");
        Assert(temporalTip.Contains(4d.ToString("F2")),
            "Temporal candidate tooltip did not show the actual confirmation count.");
        Layers(allLayers with { TemporalScore = false, TemporalDetections = false });
        UpdateProfile(temporalProfile);
        using (var disabledTemporalFrame = window.CaptureRenderedFrame())
            Assert(disabledTemporalFrame is not null, "Disabling temporal layers during updates broke rendering.");
        Layers(allLayers);
        UpdateProfile(temporalProfile);
        Assert((bool)graphType.GetMethod("Freeze", PrivateInstance)!.Invoke(control, null)!,
            "Temporal diagnostics could not be frozen.");
        var frozenTemporalY = (int)Math.Round((1 - 0.75) * (control.Bounds.Height - 65 - 30 - 1));
        Move(new Point(temporalX, frozenTemporalY));
        Assert((TooltipText() ?? "").Contains("Independent confirmations")
            || (TooltipText() ?? "").Contains("Niezależne potwierdzenia"),
            $"Freezing diagnostics lost the temporal candidate tooltip: {TooltipText() ?? "<null>"}; "
            + $"hover={Hovered()?.GetType().GetProperty("EdgeHz")?.GetValue(Hovered())}; "
            + $"position={temporalX},{frozenTemporalY}; bounds={control.Bounds}");
        UpdateProfile(richProfile);
        Assert((TooltipText() ?? "").Contains("Independent confirmations")
            || (TooltipText() ?? "").Contains("Niezależne potwierdzenia"),
            "Live input replaced the frozen temporal candidate.");
        graphType.GetMethod("Resume", PrivateInstance)!.Invoke(control, null);
        UpdateProfile(temporalProfile);
        using (var resumedTemporalFrame = window.CaptureRenderedFrame())
            Assert(resumedTemporalFrame is not null, "Resuming temporal diagnostics failed to render.");

        Console.WriteLine("SSB chart rendering, OSD interaction policy/styles, hover, live tooltip continuity, disappearance, independent layers and freeze/resume checks passed.");
    }
    finally { window.Close(); }
    return;
}

if (args.Contains("--ssb-osd-native-only"))
{
    Assert(OperatingSystem.IsWindows(), "The SSB OSD native check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var osdType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
    var foreground = OsdNativeChecks.GetForegroundWindow();
    var focus = OsdNativeChecks.GetFocus();
    for (int instance = 0; instance < 2; instance++)
    {
        var window = (Window)Activator.CreateInstance(osdType, nonPublic: true)!;
        void Invoke(string method, params object?[] values) =>
            osdType.GetMethod(method, PrivateInstance)!.Invoke(window, values);
        void CheckStyle()
        {
            var style = OsdNativeChecks.GetWindowLongPtr(window.TryGetPlatformHandle()!.Handle, -20).ToInt64();
            Assert((style & 0x08080080) == 0x08080080 && (style & 0x40000) == 0
                && (style & 0x20) != 0 && !window.IsHitTestVisible,
                $"Unexpected passive native SSB OSD styles: 0x{style:X}.");
            Assert(!window.IsActive && OsdNativeChecks.GetForegroundWindow() == foreground
                && OsdNativeChecks.GetFocus() == focus, "SSB OSD interaction changed activation or keyboard focus.");
        }
        try
        {
            Invoke("SetContent", CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.200 000", "MHz", 1,
                isTuning: true, frequencyHz: 14_200_000, modeCode: '2'), true);
            Invoke("SetRfSpectrumVisible", true);
            Invoke("SetSsbDiagnosticsEnabled", true);
            Invoke("SetSsbDiagnosticLayers", new SsbDiagnosticLayers { Tooltip = true });
            Invoke("ShowPrepared");
            window.UpdateLayout();
            var graph = window.FindControl<Control>("SsbDiagnostics")!;
            var center = new Point(graph.Bounds.Width / 2, graph.Bounds.Height / 2);
            Invoke("SetDiagnosticPointer", center);
            CheckStyle();
            Invoke("SetDiagnosticPointer", (object?)null);
            CheckStyle();
            var transparentPoint = window.PointToScreen(new Point(2, 2));
            Assert(OsdNativeChecks.WindowFromPoint(new OsdNativeChecks.Point(transparentPoint.X, transparentPoint.Y))
                != window.TryGetPlatformHandle()!.Handle, "Transparent OSD still intercepts native point hit-testing.");
            var screenPoint = graph.PointToScreen(center);
            var packed = new IntPtr((long)(ushort)screenPoint.X | ((long)(ushort)screenPoint.Y << 16));
            OsdNativeChecks.SendMessage(window.TryGetPlatformHandle()!.Handle, 0x0084, IntPtr.Zero, packed);
            Assert(!SsbTooltipOpen(graph), "Native hit-testing opened a diagnostic tooltip.");
            CheckStyle();
            OsdNativeChecks.SendMessage(window.TryGetPlatformHandle()!.Handle, 0x0021, IntPtr.Zero, IntPtr.Zero);
            CheckStyle();
            var outside = window.PointToScreen(new Point(2, 2));
            packed = new IntPtr((long)(ushort)outside.X | ((long)(ushort)outside.Y << 16));
            OsdNativeChecks.SendMessage(window.TryGetPlatformHandle()!.Handle, 0x0084, IntPtr.Zero, packed);
            CheckStyle();
            Invoke("SetSsbDiagnosticLayers", new SsbDiagnosticLayers { Regions = true });
            Invoke("SetDiagnosticPointer", center);
            CheckStyle();
            Invoke("SetSsbDiagnosticLayers", new SsbDiagnosticLayers());
            CheckStyle();
            Invoke("SetSsbDiagnosticLayers", new SsbDiagnosticLayers { Tooltip = true, Regions = true });
            Invoke("SetDiagnosticPointer", center);
            Invoke("SetSsbDiagnosticsEnabled", false);
            CheckStyle();
            Invoke("SetSsbDiagnosticsEnabled", true);
            Invoke("SetDiagnosticPointer", center);
            Invoke("SetRfSpectrumVisible", false);
            CheckStyle();
            Invoke("SetRfSpectrumVisible", true);
            Invoke("SetDiagnosticPointer", center);
            Invoke("SetContent", CreateOsdContent(typeof(MainViewModel), "DNR", "2", "", 2), true);
            CheckStyle();
            Invoke("SetContent", CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.200 000", "MHz", 3,
                isTuning: true, frequencyHz: 14_200_000, modeCode: '2'), true);
            Invoke("SetDiagnosticPointer", center);
            window.Hide();
            CheckStyle();
            Invoke("ShowPrepared");
            Invoke("SetDiagnosticPointer", center);
            CheckStyle();
        }
        finally { window.Close(); }
    }
    Console.WriteLine("Native passive SSB OSD styles, NOACTIVATE, visibility/layer/frame transitions, hide/show and fresh HWND checks passed.");
    return;
}

if (args.Contains("--pin-osd-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var assembly = typeof(MainViewModel).Assembly;
    var tracker = assembly.GetType("FTX1Control.Services.EncoderKeyboardStateTracker")!;
    var modifierType = assembly.GetType("FTX1Control.Services.EncoderModifiers")!;
    var update = tracker.GetMethod("UpdateKeyState", BindingFlags.Static | BindingFlags.NonPublic)!;
    var configurePin = tracker.GetMethod("ConfigurePinOsdShortcut", BindingFlags.Static | BindingFlags.NonPublic)!;
    var configureTuning = tracker.GetMethod("ConfigureTuningOsdShortcut", BindingFlags.Static | BindingFlags.NonPublic)!;
    var pinEvent = tracker.GetEvent("PinOsdShortcutPressed", BindingFlags.Static | BindingFlags.NonPublic)!;
    var tuningEvent = tracker.GetEvent("TuningOsdShortcutPressed", BindingFlags.Static | BindingFlags.NonPublic)!;
    var captureEvent = tracker.GetEvent("ShortcutCaptureChanged", BindingFlags.Static | BindingFlags.NonPublic)!;
    var capture = tracker.GetMethod("SetShortcutCapture", BindingFlags.Static | BindingFlags.NonPublic)!;
    var raw = (List<(int Key, bool Down, int Time)>)tracker.GetField("PendingRawKeys", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
    var flush = tracker.GetMethod("FlushRawKeys", BindingFlags.Static | BindingFlags.NonPublic)!;
    var count = 0;
    var tuningCount = 0;
    Action onPin = () => count++;
    Action onTuning = () => tuningCount++;
    pinEvent.GetAddMethod(true)!.Invoke(null, new object[] { onPin });
    tuningEvent.GetAddMethod(true)!.Invoke(null, new object[] { onTuning });
    void Key(int key, bool down) => update.Invoke(null, new object[] { key, down });
    object Shortcut(int value) => Enum.ToObject(modifierType, value);
    try
    {
        configurePin.Invoke(null, new[] { Shortcut(2 | 16) });
        Key(0xA2, true);
        raw.Add((0xA2, true, 10));
        raw.Add((0xA5, true, 10));
        flush.Invoke(null, null);
        raw.Add((0xA5, false, 20));
        raw.Add((0xA2, false, 20));
        flush.Invoke(null, null);
        Assert(count == 1, "Ctrl+AltGr with synthetic Ctrl did not fire.");
        Key(0xA2, false);
        Key(0xA2, true); Key(0xA4, true); Key(0xA4, false); Key(0xA2, false);
        Assert(count == 1, "Ordinary Ctrl+Alt triggered Ctrl+AltGr.");
        raw.Add((0xA2, true, 30)); raw.Add((0xA5, true, 30));
        raw.Add((0xA5, false, 40)); raw.Add((0xA2, false, 40));
        flush.Invoke(null, null);
        Assert(count == 1, "AltGr alone triggered Ctrl+AltGr.");

        foreach (var key in Enumerable.Range(0x30, 10).Concat(Enumerable.Range(0x41, 26)).Concat(Enumerable.Range(0x70, 12)))
        {
            configurePin.Invoke(null, new[] { Shortcut(2 | (key << 8)) });
            Key(0xA2, true); Key(key, true); Key(key, true); Key(key, false); Key(0xA2, false);
        }
        Assert(count == 49, "Some A–Z, 0–9 or F1–F12 shortcuts were not triggered exactly once.");
        configureTuning.Invoke(null, new[] { Shortcut(16 | (0x41 << 8)) });
        Key(0xA5, true); Key(0x41, true); Key(0x41, false); Key(0xA5, false);
        Assert(tuningCount == 1, "The existing tuning shortcut did not accept AltGr+A.");

        var captured = 0;
        var handlerType = captureEvent.EventHandlerType!;
        var parameter = Expression.Parameter(modifierType);
        var captureValues = new List<int>();
        Action<int> saveCapture = captureValues.Add;
        var adapter = Expression.Lambda(handlerType,
            Expression.Invoke(Expression.Constant(saveCapture), Expression.Convert(parameter, typeof(int))), parameter).Compile();
        captureEvent.GetAddMethod(true)!.Invoke(null, new[] { adapter });
        capture.Invoke(null, new object[] { true });
        Key(0xA2, true); Key(0xA5, true); Key(0x41, true);
        captured = captureValues[^1];
        Key(0x41, false); Key(0xA5, false); Key(0xA2, false);
        capture.Invoke(null, new object[] { false });
        captureEvent.GetRemoveMethod(true)!.Invoke(null, new[] { adapter });
        Assert(captured == (2 | 16 | (0x41 << 8)) && tuningCount == 1,
            "Shortcut capture lost AltGr or activated a shortcut.");
    }
    finally
    {
        configurePin.Invoke(null, new[] { Shortcut(0) });
        configureTuning.Invoke(null, new[] { Shortcut(0) });
        pinEvent.GetRemoveMethod(true)!.Invoke(null, new object[] { onPin });
        tuningEvent.GetRemoveMethod(true)!.Invoke(null, new object[] { onTuning });
    }

    var path = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "encoder.json");
    var store = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!, path)!;
    var model = CreateModelWithStores(null, store);
    var type = typeof(MainViewModel);
    var frequency = type.GetProperty("_mainFrequencyHz", PrivateInstance)!;
    var mode = type.GetProperty("_mainModeCode", PrivateInstance)!;
    var pinType = assembly.GetType("FTX1Control.Views.PinFrequencyOsdWindow")!;
    var assignment = model.PinOsdShortcutAssignment;
    var cancelAssignment = model.CancelFramesShortcutAssignment;
    try
    {
        Assert(assignment.ModifierText == "Ctrl + AltGr", "Incorrect default pin shortcut.");
        Assert(cancelAssignment.ModifierText == "Brak", "The frame-cancel shortcut should be empty by default.");
        typeof(EncoderModifierAssignmentViewModel).GetMethod("UpdateCandidate", PrivateInstance)!
            .Invoke(cancelAssignment, new[] { Shortcut(2 | (0x58 << 8)) });
        typeof(EncoderModifierAssignmentViewModel).GetMethod("Assign", PrivateInstance)!.Invoke(cancelAssignment, null);
        var cancelReload = CreateModelWithStores(null, store);
        try
        {
            Assert(cancelReload.CancelFramesShortcutAssignment.ModifierText == "Ctrl + X",
                "The frame-cancel shortcut did not persist.");
        }
        finally { cancelReload.Dispose(); }

        typeof(EncoderModifierAssignmentViewModel).GetMethod("UpdateCandidate", PrivateInstance)!
            .Invoke(assignment, new[] { Shortcut(16 | (0x7B << 8)) });
        typeof(EncoderModifierAssignmentViewModel).GetMethod("Assign", PrivateInstance)!.Invoke(assignment, null);
        var reload = CreateModelWithStores(null, store);
        try { Assert(reload.PinOsdShortcutAssignment.ModifierText == "AltGr + F12", "Shortcut did not persist."); }
        finally { reload.Dispose(); }

        var keyboard = new KeyboardSettingsView { DataContext = model };
        var settingsWindow = new Window { Content = keyboard, Width = 900, Height = 500 };
        settingsWindow.Show();
        Dispatcher.UIThread.RunJobs();
        var shortcutField = keyboard.FindControl<TextBox>("PinOsdShortcutField")!;
        var assignButton = keyboard.FindControl<Button>("AssignPinOsdShortcutButton")!;
        Assert(keyboard.FindControl<TextBox>("CancelFramesShortcutField")?.Text == "Ctrl + X",
            "The frame-cancel shortcut was not shown in keyboard settings.");
        Assert(shortcutField.Focus(), "The pin shortcut field could not be focused.");
        Key(0xA2, true); Key(0xA5, true); Key(0x5A, true);
        Key(0x5A, false); Key(0xA5, false); Key(0xA2, false);
        Assert(shortcutField.Text == "Ctrl + AltGr + Z", "The shortcut configurator did not capture the chord.");
        assignButton.Focus();
        assignButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(assignment.ModifierText == "Ctrl + AltGr + Z", "The captured shortcut was lost on focus change.");
        settingsWindow.Close();

        model.IsConnected = true;
        model.TransmitVfo = 0;
        frequency.SetValue(model, 14_074_000);
        mode.SetValue(model, '2');
        typeof(EncoderModifierAssignmentViewModel).GetMethod("UpdateCandidate", PrivateInstance)!
            .Invoke(assignment, new[] { Shortcut(2 | 16) });
        typeof(EncoderModifierAssignmentViewModel).GetMethod("Assign", PrivateInstance)!.Invoke(assignment, null);
        var serviceType = assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
        var service = Activator.CreateInstance(serviceType, new object[] { model })!;
        try
        {
            Key(0xA2, true); Key(0xA5, true); Key(0xA5, false); Key(0xA2, false);
            Dispatcher.UIThread.RunJobs();
            var opened = (Window?)serviceType.GetField("_pinWindow", PrivateInstance)!.GetValue(service);
            Assert(opened?.IsVisible == true, "The configured global shortcut did not open the pin OSD.");
            Key(0xA2, true); Key(0x58, true); Key(0x58, false); Key(0xA2, false);
            Dispatcher.UIThread.RunJobs();
            Assert(!opened!.IsVisible, "The additional cancel shortcut did not close the pin OSD.");

            Key(0xA2, true); Key(0xA5, true); Key(0xA5, false); Key(0xA2, false);
            Dispatcher.UIThread.RunJobs();
            opened = (Window?)serviceType.GetField("_pinWindow", PrivateInstance)!.GetValue(service);
            Assert(opened?.IsVisible == true, "The pin OSD did not reopen for the Escape check.");
            var openInput = opened!.FindControl<TextBox>("CallSignInput")!;
            openInput.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Escape });
            Assert(!opened!.IsVisible, "Escape did not close the shortcut-opened pin OSD.");

            Key(0xA2, true); Key(0xA5, true); Key(0xA5, false); Key(0xA2, false);
            Dispatcher.UIThread.RunJobs();
            var frequencyChangeWindow = (Window?)serviceType.GetField("_pinWindow", PrivateInstance)!.GetValue(service);
            Assert(frequencyChangeWindow?.IsVisible == true, "The pin OSD did not reopen for frequency-change checks.");
            var updateFrequency = type.GetMethod("UpdateFrequency", PrivateInstance)!;
            updateFrequency.Invoke(model, new object[] { 0, 14_074_000 });
            Dispatcher.UIThread.RunJobs();
            Assert(frequencyChangeWindow!.IsVisible,
                "A repeated report of the same frequency closed the pin OSD.");
            updateFrequency.Invoke(model, new object[] { 1, 145_500_000 });
            Dispatcher.UIThread.RunJobs();
            Assert(frequencyChangeWindow.IsVisible,
                "A change to the inactive VFO frequency closed the pin OSD.");
            updateFrequency.Invoke(model, new object[] { 0, 14_075_000 });
            Dispatcher.UIThread.RunJobs();
            Assert(!frequencyChangeWindow.IsVisible
                && serviceType.GetField("_pinWindow", PrivateInstance)!.GetValue(service) is null,
                "Changing the pinned VFO frequency did not immediately close the pin OSD.");
            frequency.SetValue(model, 14_074_000);
        }
        finally { ((IDisposable)service).Dispose(); }
        var window = (Window)Activator.CreateInstance(pinType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, new object[] { model }, null)!;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var input = window.FindControl<TextBox>("CallSignInput")!;
        var error = window.FindControl<TextBlock>("ErrorText")!;
        Assert(input.IsFocused, "The callsign field was not focused.");
        var completeActivation = pinType.GetMethod("CompleteActivationCheck", PrivateInstance)!;
        var target = new IntPtr(1);
        var previous = new IntPtr(2);
        void CompleteActivation(IntPtr current) =>
            completeActivation.Invoke(window, new object[] { target, previous, current });
        CompleteActivation(target);
        Assert(string.IsNullOrEmpty(error.Text), "A focused OSD showed a false activation warning.");
        CompleteActivation(previous);
        Assert(error.Text?.Contains("Windows") == true, "A genuine activation failure was not reported.");
        CompleteActivation(target);
        Assert(string.IsNullOrEmpty(error.Text), "The activation warning remained after the OSD received focus.");
        CompleteActivation(new IntPtr(3));
        Assert(string.IsNullOrEmpty(error.Text), "Changing focus to a different window showed a stale warning.");
        void Enter() => input.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
        window.KeyTextInput(" ");
        Dispatcher.UIThread.RunJobs();
        Enter();
        Assert(window.IsVisible && !string.IsNullOrEmpty(error.Text) && model.MainPinnedFrequencies.Count == 0,
            "An empty callsign was accepted.");
        var validationError = error.Text;
        CompleteActivation(target);
        Assert(error.Text == validationError, "Successful activation cleared an unrelated validation error.");
        window.KeyTextInput("a$żb/9-ø");
        Dispatcher.UIThread.RunJobs();
        Assert(input.Text == "AB/9" && !string.IsNullOrEmpty(error.Text),
            "The callsign was not immediately uppercased and filtered.");
        input.CaretIndex = 1;
        window.KeyTextInput("$c");
        Dispatcher.UIThread.RunJobs();
        Assert(input.Text == "ACB/9" && input.CaretIndex == 2,
            "Callsign filtering did not preserve the caret position.");
        input.SelectAll();
        window.KeyTextInput("ab1234567890cd/e");
        Dispatcher.UIThread.RunJobs();
        Assert(input.Text == "AB1234567890CD/E", "A valid 16-character callsign was not accepted.");
        input.CaretIndex = 0;
        window.KeyTextInput("z");
        Dispatcher.UIThread.RunJobs();
        Assert(input.Text == "AB1234567890CD/E", "The callsign limit was not enforced.");
        input.SelectAll();
        window.Clipboard!.SetTextAsync("sp1!abc/9").GetAwaiter().GetResult();
        window.KeyPress(Avalonia.Input.Key.V, RawInputModifiers.Control, PhysicalKey.V, null);
        Dispatcher.UIThread.RunJobs();
        Assert(input.Text == "SP1ABC/9", "Pasted callsign text was not normalized.");
        input.SelectAll();
        window.KeyTextInput("sp9/abc");
        Dispatcher.UIThread.RunJobs();
        Assert(input.Text == "SP9/ABC", "Typing without clicking did not normalize the callsign.");
        frequency.SetValue(model, 7_100_000);
        Enter();
        Assert(!window.IsVisible && model.MainPinnedFrequencies[0].FrequencyHz == 14_074_000
            && model.MainPinnedFrequencies[0].CallSign == "SP9/ABC" && !model.MainPinnedFrequencies[0].IsSelected,
            "The original VFO snapshot or normalized callsign was not saved correctly.");

        frequency.SetValue(model, 14_074_000);
        var duplicate = (Window)Activator.CreateInstance(pinType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, new object[] { model }, null)!;
        duplicate.Show();
        duplicate.UpdateLayout();
        var title = duplicate.FindControl<TextBlock>("TitleText")!;
        var frequencyLabel = duplicate.FindControl<TextBlock>("FrequencyText")!;
        var modeBadge = duplicate.FindControl<Border>("ModeBadge")!;
        var modeLabel = duplicate.FindControl<TextBlock>("ModeText")!;
        foreach (var (displayFrequency, displayMode) in new[] { ("7.172 500", "LSB"), ("144.174 000", "DATA-FM-N") })
        {
            frequencyLabel.Text = displayFrequency;
            modeLabel.Text = displayMode;
            duplicate.UpdateLayout();
            Assert(title.DesiredSize.Width <= title.Bounds.Width && frequencyLabel.DesiredSize.Width <= frequencyLabel.Bounds.Width,
                "The pin OSD title or frequency was clipped.");
            var frequencyRight = frequencyLabel.TranslatePoint(new Point(frequencyLabel.Bounds.Width, 0), duplicate)!.Value.X;
            var modeLeft = modeBadge.TranslatePoint(new Point(0, 0), duplicate)!.Value.X;
            Assert(frequencyLabel.FontSize == 32 && frequencyRight <= modeLeft,
                "The pin OSD frequency does not match the tuning font size or overlaps the mode badge.");
        }
        var duplicateInput = duplicate.FindControl<TextBox>("CallSignInput")!;
        duplicateInput.Text = "sp1xyz";
        duplicateInput.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
        Assert(model.MainPinnedFrequencies.Count == 1 && model.MainPinnedFrequencies[0].CallSign == "SP1XYZ"
            && model.MainSelectedPinnedFrequency == model.MainPinnedFrequencies[0],
            "A duplicate was not updated and selected through the existing pin path.");

        model.TransmitVfo = 1;
        type.GetProperty("_subFrequencyHz", PrivateInstance)!.SetValue(model, 7_074_000);
        type.GetProperty("_subModeCode", PrivateInstance)!.SetValue(model, '2');
        var sub = (Window)Activator.CreateInstance(pinType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, new object[] { model }, null)!;
        sub.Show();
        model.TransmitVfo = 0;
        var subInput = sub.FindControl<TextBox>("CallSignInput")!;
        subInput.Text = "sp2xyz";
        subInput.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
        Assert(model.SubPinnedFrequencies.Count == 1 && model.SubPinnedFrequencies[0].FrequencyHz == 7_074_000,
            "The captured SUB VFO was not preserved.");

        var disconnected = (Window)Activator.CreateInstance(pinType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, new object[] { model }, null)!;
        disconnected.Show();
        model.IsConnected = false;
        var disconnectedInput = disconnected.FindControl<TextBox>("CallSignInput")!;
        disconnectedInput.Text = "sp3xyz";
        disconnectedInput.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
        Assert(disconnected.IsVisible && !string.IsNullOrEmpty(disconnected.FindControl<TextBlock>("ErrorText")!.Text)
            && model.MainPinnedFrequencies.Count == 1, "A disconnected radio was pinned or the error was hidden.");
        disconnected.Close();
        model.IsConnected = true;
        for (var i = 0; i < 5; i++)
        {
            frequency.SetValue(model, 7_100_000 + i * 1000);
            model.PinMainFrequencyCommand.Execute(null);
        }
        Assert(model.MainPinnedFrequencies.Count == 5 && model.MainPinnedFrequencies.All(pin => pin.FrequencyHz != 14_074_000),
            "Existing five-pin eviction behavior changed.");
        var cancelled = (Window)Activator.CreateInstance(pinType, BindingFlags.Instance | BindingFlags.NonPublic,
            null, new object[] { model }, null)!;
        cancelled.Show();
        var cancelledInput = cancelled.FindControl<TextBox>("CallSignInput")!;
        cancelledInput.Text = "SP9ABC";
        cancelledInput.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Escape });
        Assert(!cancelled.IsVisible && model.MainPinnedFrequencies.Count == 5, "Escape saved or failed to close.");
    }
    finally
    {
        model.Dispose();
        if (File.Exists(path)) File.Delete(path);
        if (Directory.Exists(Path.GetDirectoryName(path)!)) Directory.Delete(Path.GetDirectoryName(path)!);
    }
    Console.WriteLine("Pin OSD checks passed.");
    return;
}

if (args.Contains("--pin-osd-text-render-only"))
{
    Assert(OperatingSystem.IsWindows(), "The pin OSD font rendering check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UseSkia().WithInterFont()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var pinType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.PinFrequencyOsdWindow")!;
    var window = (Window)Activator.CreateInstance(pinType, BindingFlags.Instance | BindingFlags.NonPublic,
        null, new object[] { model }, null)!;
    try
    {
        window.Show();
        var frequencyLabel = window.FindControl<TextBlock>("FrequencyText")!;
        var modeLabel = window.FindControl<TextBlock>("ModeText")!;
        foreach (var scale in new[] { 1d, 1.25, 1.5, 1.75, 2d })
        foreach (var (frequencyText, modeText) in new[]
        {
            ("7.172 500", "LSB"), ("7.035 000", "CW-L"),
            ("144.390 000", "C4FM-DN"), ("144.174 000", "DATA-FM-N")
        })
        {
            window.SetRenderScaling(scale);
            frequencyLabel.Text = frequencyText;
            modeLabel.Text = modeText;
            window.UpdateLayout();
            using var displayed = window.CaptureRenderedFrame()
                ?? throw new InvalidOperationException("The pin OSD did not present a frame.");
            using var copy = new WriteableBitmap(displayed.PixelSize, new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var framebuffer = copy.Lock();
            displayed.CopyPixels(framebuffer);
            var pixels = new byte[framebuffer.RowBytes * displayed.PixelSize.Height];
            Marshal.Copy(framebuffer.Address, pixels, 0, pixels.Length);

            (int Min, int Max) TextBounds(TextBlock label, bool frequency)
            {
                var origin = label.TranslatePoint(new Point(0, 0), window)!.Value;
                var left = Math.Max(0, (int)Math.Floor(origin.X * scale));
                var top = Math.Max(0, (int)Math.Floor(origin.Y * scale));
                var right = Math.Min(displayed.PixelSize.Width, (int)Math.Ceiling((origin.X + label.Bounds.Width) * scale));
                var bottom = Math.Min(displayed.PixelSize.Height, (int)Math.Ceiling((origin.Y + label.Bounds.Height) * scale));
                var min = int.MaxValue;
                var max = -1;
                for (var y = top; y < bottom; y++)
                for (var x = left; x < right; x++)
                {
                    var offset = y * framebuffer.RowBytes + x * 4;
                    var blue = pixels[offset];
                    var green = pixels[offset + 1];
                    var red = pixels[offset + 2];
                    if (frequency ? red > 190 && green > 190 && blue > 190 : red > 100 && green > 160 && blue > 190)
                    {
                        min = Math.Min(min, y);
                        max = Math.Max(max, y);
                    }
                }
                Assert(max >= 0, $"No rendered text found for {label.Text}.");
                return (min, max);
            }

            var frequencyBounds = TextBounds(frequencyLabel, true);
            var modeBounds = TextBounds(modeLabel, false);
            var frequencyCenter = (frequencyBounds.Min + frequencyBounds.Max) / 2d;
            var modeCenter = (modeBounds.Min + modeBounds.Max) / 2d;
            Assert(Math.Abs(frequencyCenter - modeCenter) <= 1,
                $"Rendered text centers differ at {scale:P0}, {frequencyText} / {modeText}: " +
                $"frequency={frequencyCenter}, mode={modeCenter}.");
        }
    }
    finally
    {
        window.Close();
        model.Dispose();
    }
    Console.WriteLine("Pin OSD text alignment checks passed.");
    return;
}

if (args.Contains("--pin-osd-native-focus-only") || args.Contains("--pin-osd-native-foreground-fallback-only")
    || args.Contains("--pin-osd-native-activation-flow-only"))
{
    Assert(OperatingSystem.IsWindows(), "The native pin OSD focus check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var pinType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.PinFrequencyOsdWindow")!;
    var window = (Window)Activator.CreateInstance(pinType, BindingFlags.Instance | BindingFlags.NonPublic,
        null, new object[] { model }, null)!;
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
    Exception? failure = null;
    var checkedFocus = false;
    Task? fallback = null;
    var activationWarnings = 0;
    var errorText = window.FindControl<TextBlock>("ErrorText")!;
    errorText.PropertyChanged += (_, e) =>
    {
        if (e.Property == TextBlock.TextProperty && errorText.Text?.Contains("Windows") == true)
            activationWarnings++;
    };
    timer.Tick += (_, _) =>
    {
        timer.Stop();
        try
        {
            if (fallback?.IsFaulted == true) throw fallback.Exception!;
            var handle = window.TryGetPlatformHandle()?.Handle;
            Assert(handle.HasValue && OsdNativeChecks.GetForegroundWindow() == handle.Value
                && OsdNativeChecks.GetFocus() == handle.Value
                && window.IsActive && window.FindControl<TextBox>("CallSignInput")!.IsFocused,
                $"The pin OSD was not the foreground window with the callsign field focused: " +
                $"handle={handle}, foreground={OsdNativeChecks.GetForegroundWindow()}, nativeFocus={OsdNativeChecks.GetFocus()}, active={window.IsActive}, " +
                $"focused={window.FindControl<TextBox>("CallSignInput")!.IsFocused}, " +
                $"error={window.FindControl<TextBlock>("ErrorText")!.Text}.");
            Assert(activationWarnings == 0, "A false focus warning was shown while opening the pin OSD.");
            checkedFocus = true;
        }
        catch (Exception exception) { failure = exception; }
        finally { cancellation.Cancel(); }
    };
    try
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (args.Contains("--pin-osd-native-foreground-fallback-only") || args.Contains("--pin-osd-native-activation-flow-only"))
            {
                window.ShowActivated = false;
                window.Show();
                window.ShowActivated = true;
                var foreground = OsdNativeChecks.GetForegroundWindow();
                var handle = window.TryGetPlatformHandle()!.Handle;
                OsdNativeChecks.GetWindowThreadProcessId(foreground, out var foregroundProcess);
                if (foreground == IntPtr.Zero || foreground == handle || foregroundProcess == (uint)Environment.ProcessId)
                {
                    failure = new InvalidOperationException("The fallback check needs a foreground window from another process.");
                    cancellation.Cancel();
                    return;
                }
                if (args.Contains("--pin-osd-native-activation-flow-only"))
                    pinType.GetMethod("ActivateForInput", PrivateInstance)!.Invoke(window, null);
                else
                    fallback = Dispatcher.UIThread.InvokeAsync(() => pinType.GetMethod("TryActivateForeground", PrivateInstance)!
                        .Invoke(window, new object[] { handle, foreground, cancellation.Token })).GetTask();
            }
            else
                pinType.GetMethod("ShowPrepared", PrivateInstance)!.Invoke(window, null);
            timer.Start();
        });
        Dispatcher.UIThread.MainLoop(cancellation.Token);
        if (failure is not null) throw failure;
        Assert(checkedFocus, "The native dispatcher did not complete the pin OSD focus check.");
    }
    finally
    {
        timer.Stop();
        window.Close();
        model.Dispose();
    }
    Console.WriteLine("Native pin OSD foreground and focus checks passed.");
    return;
}

if (args.Contains("--encoder-osd-smeter-render-only"))
{
    Assert(OperatingSystem.IsWindows(), "The OSD S-meter rendering check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var windowType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
    var window = (Window)Activator.CreateInstance(windowType, nonPublic: true)!;
    var model = CreateIsolatedModel();
    var setContent = windowType.GetMethod("SetContent", PrivateInstance)!;
    var updateMeter = windowType.GetMethod("UpdateTuningSMeter", PrivateInstance)!;
    var updateReading = typeof(MainViewModel).GetMethod("UpdateSMeterReading", PrivateInstance)!;
    var meter = window.FindControl<Grid>("TuningSMeter")!;
    var bar = window.FindControl<SMeterBar>("TuningSMeterBar")!;
    var s9 = window.FindControl<TextBlock>("TuningSMeterS9")!;
    var frequencyText = window.FindControl<TextBlock>("TuningFrequencyText")!;
    var frequency = window.FindControl<StackPanel>("TuningFrequency")!;
    var title = window.FindControl<StackPanel>("TuningTitle")!;
    var mode = window.FindControl<Border>("TuningMode")!;
    var panel = window.FindControl<Border>("OsdPanel")!;
    try
    {
        model.IsConnected = true;
        model.TransmitVfo = 0;
        window.Show();
        Rect? initialMeter = null;
        Rect? initialTitle = null;
        Rect? initialMode = null;
        foreach (var frequencyValue in new[] { "7.144 000", "14.144 000", "144.144 000", "999.999 999" })
        foreach (var raw in new[] { 25, 125, 172, 255 })
        {
            var content = CreateOsdContent(typeof(MainViewModel), "Strojenie", frequencyValue, "MHz", 1,
                isTuning: true, modeCode: 'A');
            setContent.Invoke(window, new[] { content, (object)false });
            updateReading.Invoke(model, new object[] { raw });
            updateMeter.Invoke(window, new object[] { model });
            window.UpdateLayout();
            initialMeter ??= meter.Bounds;
            initialTitle ??= title.Bounds;
            initialMode ??= mode.Bounds;
            Assert(meter.Bounds == initialMeter && bar.Bounds.Width == meter.Bounds.Width
                && bar.Bounds.Height == 6 && bar.Value == raw
                && title.Bounds == initialTitle && mode.Bounds == initialMode,
                $"The S-meter moved, clipped or lost its value: frequency={frequencyValue}, raw={raw}, meter={meter.Bounds}, bar={bar.Bounds}.");
            Assert(frequencyText.DesiredSize.Width <= frequencyText.Bounds.Width
                && frequency.Bounds.Width <= 255 && frequency.Bounds.Right <= mode.Bounds.Left,
                $"Frequency or mode clipped or overlapped at {frequencyValue}.");
            var s9Right = s9.TranslatePoint(new Point(s9.Bounds.Width, 0), bar)!.Value.X;
            Assert(Math.Abs(s9Right - bar.Bounds.Width * 125 / 255) <= 1,
                $"The S9 label and bar use different geometry: label={s9Right}, width={bar.Bounds.Width}.");
            using (var trackImage = new RenderTargetBitmap(new PixelSize((int)bar.Bounds.Width, (int)bar.Bounds.Height)))
            {
                trackImage.Render(bar);
                using var copy = new WriteableBitmap(trackImage.PixelSize, new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
                using var framebuffer = copy.Lock();
                trackImage.CopyPixels(framebuffer);
                var pixels = new byte[framebuffer.RowBytes * trackImage.PixelSize.Height];
                Marshal.Copy(framebuffer.Address, pixels, 0, pixels.Length);
                foreach (var sample in new[] { 10, 80, 120, 130, 150, 240 })
                {
                    var x = (int)Math.Floor(bar.Bounds.Width * sample / 255);
                    var offset = 3 * framebuffer.RowBytes + x * 4;
                    var expected = sample < raw
                        ? sample < 125 ? (R: 0x67, G: 0xB7, B: 0xE4) : (R: 0xD7, G: 0xA7, B: 0x65)
                        : (R: 0x2A, G: 0x3D, B: 0x47);
                    Assert(Math.Abs(pixels[offset + 2] - expected.R) <= 5
                        && Math.Abs(pixels[offset + 1] - expected.G) <= 5
                        && Math.Abs(pixels[offset] - expected.B) <= 5,
                        $"Incorrect rendered S-meter pixel: raw={raw}, sample={sample}, RGB={pixels[offset + 2]},{pixels[offset + 1]},{pixels[offset]}.");
                }
                if (raw == 125)
                {
                    var boundary = bar.Bounds.Width * 125 / 255;
                    var lastFilled = 3 * framebuffer.RowBytes + ((int)Math.Floor(boundary) - 1) * 4;
                    var firstEmpty = 3 * framebuffer.RowBytes + ((int)Math.Ceiling(boundary) + 1) * 4;
                    Assert(pixels[lastFilled + 2] == 0x67 && pixels[lastFilled + 1] == 0xB7
                        && pixels[firstEmpty + 2] == 0x2A && pixels[firstEmpty + 1] == 0x3D,
                        "The S9 fill does not reach the scale boundary.");
                }
            }
            using var panelImage = new RenderTargetBitmap(new PixelSize(
                (int)Math.Ceiling(panel.Bounds.Width), (int)Math.Ceiling(panel.Bounds.Height)));
            panelImage.Render(panel);
            using (var copy = new WriteableBitmap(panelImage.PixelSize, new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul))
            using (var framebuffer = copy.Lock())
            {
                panelImage.CopyPixels(framebuffer);
                var pixels = new byte[framebuffer.RowBytes * panelImage.PixelSize.Height];
                Marshal.Copy(framebuffer.Address, pixels, 0, pixels.Length);
                var origin = bar.TranslatePoint(new Point(0, 0), panel)!.Value;
                var x = (int)Math.Floor(origin.X + bar.Bounds.Width * 10 / 255);
                var y = (int)Math.Floor(origin.Y + bar.Bounds.Height / 2);
                var offset = y * framebuffer.RowBytes + x * 4;
                Assert(Math.Abs(pixels[offset + 2] - 0x67) <= 5 && Math.Abs(pixels[offset + 1] - 0xB7) <= 5
                    && Math.Abs(pixels[offset] - 0xE4) <= 5,
                    $"The S-meter fill was clipped in the OSD panel: raw={raw}, RGB={pixels[offset + 2]},{pixels[offset + 1]},{pixels[offset]}.");
            }
            var outputDirectory = Environment.GetEnvironmentVariable("FTX1_OSD_RENDER_DIR");
            if (!string.IsNullOrEmpty(outputDirectory)
                && ((frequencyValue == "7.144 000" && raw == 25)
                    || (frequencyValue == "14.144 000" && raw == 125)
                    || (frequencyValue == "144.144 000" && raw == 172)))
            {
                panelImage.Save(System.IO.Path.Combine(outputDirectory, $"smeter-fixed-{raw}.png"), PngBitmapEncoderOptions.Default);
            }
        }
        Console.WriteLine("OSD S-meter pixel rendering, scale alignment and stable header checks passed.");
    }
    finally
    {
        window.Close();
        model.Dispose();
    }
    return;
}

if (args.Contains("--sdr-dpi-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
    var controlType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.RfSpectrumControl")!;
    var presentationErrors = new List<string>();
    foreach (var scale in new[] { 1d, 1.25d, 1.5d, 2d })
    {
        var control = (Control)Activator.CreateInstance(controlType, nonPublic: true)!;
        var window = new Window { Width = 216, Height = 124, Content = control };
        try
        {
            window.Show();
            window.SetRenderScaling(scale);
            window.UpdateLayout();
            Assert(window.RenderScaling == scale && control.Bounds.Width == 216 && control.Bounds.Height == 124,
                $"Headless RF test window has incorrect geometry at {scale:P0}.");
            controlType.GetMethod("EnsureBitmap", PrivateInstance)!.Invoke(control, null);
            var pixelWidth = (int)controlType.GetField("_pixelWidth", PrivateInstance)!.GetValue(control)!;
            var pixelHeight = (int)controlType.GetField("_pixelHeight", PrivateInstance)!.GetValue(control)!;
            Assert(pixelWidth == 200 * scale && pixelHeight == 100 * scale,
                $"RF bitmap dimensions are incorrect at {scale:P0}.");
            var pixels = (byte[])controlType.GetField("_frontPixels", PrivateInstance)!.GetValue(control)!;
            var center = pixelWidth / 2;
            var radius = (int)(4 * scale);
            for (var y = 0; y < pixelHeight; y++)
            for (var x = 0; x < pixelWidth; x++)
            {
                var offset = (y * pixelWidth + x) * 4;
                pixels[offset + 1] = y < pixelHeight - 1 && Math.Abs(x - center) <= radius ? (byte)255 : (byte)0;
                pixels[offset + 2] = y == pixelHeight - 1 ? (byte)255 : (byte)0;
                pixels[offset + 3] = 255;
            }
            Assert((bool)controlType.GetMethod("CopyPixelsToBitmap", PrivateInstance)!.Invoke(control, null)!,
                "Could not copy the synthetic RF test bitmap.");
            controlType.GetField("_hasRenderedBitmap", PrivateInstance)!.SetValue(control, true);
            var size = new PixelSize((int)(216 * scale), (int)(124 * scale));
            control.InvalidateVisual();
            using var displayed = window.CaptureRenderedFrame()
                ?? throw new InvalidOperationException("The headless window did not present an RF frame.");
            Assert(displayed.PixelSize == size, $"Incorrect presented window dimensions at {scale:P0}.");
            using var copy = new WriteableBitmap(size, new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var framebuffer = copy.Lock();
            displayed.CopyPixels(framebuffer);
            var image = new byte[framebuffer.RowBytes * size.Height];
            Marshal.Copy(framebuffer.Address, image, 0, image.Length);
            var left = (int)(8 * scale);
            var row = (int)(40 * scale);
            var greenPositions = Enumerable.Range(0, pixelWidth).Where(x =>
            {
                var offset = row * framebuffer.RowBytes + (left + x) * 4;
                return image[offset + 1] > 200 && image[offset + 2] < 60 && image[offset] < 60;
            }).ToArray();
            if (!(greenPositions.Length >= 2
                && Math.Abs((greenPositions[0] + greenPositions[^1]) / 2d - center) <= 1.5 * scale
                && greenPositions[0] >= center - 6 * scale && greenPositions[^1] <= center + 6 * scale))
                presentationErrors.Add($"Rendered RF center marker moved at {scale:P0}: expected {center}, "
                    + $"green range {string.Join(",", greenPositions)}.");
            var bottomOffset = (pixelHeight - 1) * framebuffer.RowBytes
                + (left + (int)(pixelWidth * 0.36)) * 4;
            if (!(image[bottomOffset + 2] > 180 && image[bottomOffset + 1] < 80 && image[bottomOffset] < 80))
                presentationErrors.Add($"The last physical bitmap row was not presented at {scale:P0}: "
                    + $"BGRA={image[bottomOffset]},{image[bottomOffset + 1]},{image[bottomOffset + 2]},{image[bottomOffset + 3]}.");
            Console.WriteLine($"RF DrawImage checked at {scale:P0}.");
        }
        finally
        {
            window.Close();
        }
    }
    Assert(presentationErrors.Count == 0, string.Join(Environment.NewLine, presentationErrors));
    return;
}

if (args.Contains("--sdr-passband-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
    var assembly = typeof(MainViewModel).Assembly;
    var controlType = assembly.GetType("FTX1Control.Views.RfSpectrumControl")!;
    var filterType = assembly.GetType("FTX1Control.Services.ReceiverFilterOsdState")!;
    var updateOverlay = controlType.GetMethod("UpdateOverlay", PrivateInstance)!;
    var setBoundaryLines = controlType.GetMethod("SetPassbandBoundaryLinesEnabled", PrivateInstance)!;
    var setColorScheme = controlType.GetMethod("SetPassbandColorScheme", PrivateInstance)!;
    var colorSchemeType = assembly.GetType("FTX1Control.Services.RfPassbandColorScheme")!;
    var paletteType = assembly.GetType("FTX1Control.Services.RfPassbandColorSchemes")!;
    var getPalette = paletteType.GetMethod("Get", BindingFlags.Static | BindingFlags.NonPublic)!;
    var schemeControl = (Control)Activator.CreateInstance(controlType, nonPublic: true)!;
    foreach (var scheme in Enum.GetValues(colorSchemeType))
    {
        setColorScheme.Invoke(schemeControl, new object[] { scheme });
        var palette = getPalette.Invoke(null, new object[] { scheme })!;
        var central = (Color)palette.GetType().GetProperty("CentralLine")!.GetValue(palette)!;
        var boundary = (Color)palette.GetType().GetProperty("BoundaryLine")!.GetValue(palette)!;
        var boundaryAlpha = (byte)palette.GetType().GetProperty("BoundaryAlpha")!.GetValue(palette)!;
        var fill = (Color)palette.GetType().GetProperty("Fill")!.GetValue(palette)!;
        var tuningPen = (Pen)controlType.GetField("_tuningPen", PrivateInstance)!.GetValue(schemeControl)!;
        var boundaryPen = (Pen)controlType.GetField("_passbandBoundaryPen", PrivateInstance)!.GetValue(schemeControl)!;
        var fillBrush = (SolidColorBrush)controlType.GetField("_passbandFillBrush", PrivateInstance)!.GetValue(schemeControl)!;
        Assert(tuningPen.Brush is SolidColorBrush tuningBrush
                && tuningBrush.Color == central
                && boundaryPen.Brush is SolidColorBrush boundaryBrush
                && boundaryBrush.Color == Color.FromArgb(boundaryAlpha, boundary.R, boundary.G, boundary.B)
                && fillBrush.Color.R == fill.R && fillBrush.Color.G == fill.G
                && fillBrush.Color.B == fill.B,
            $"RF passband color scheme {scheme} did not update its cached palette.");
    }
    var cases = new (char? Mode, int? Width, int Shift, double? Low, double? High)[]
    {
        ('2', 3000, 0, 0, 3000), ('1', 3000, 0, -3000, 0),
        ('2', 2400, 0, 300, 2700), ('1', 2400, 0, -2700, -300),
        ('2', 1200, 0, 900, 2100), ('1', 1200, 0, -2100, -900),
        ('2', 4000, 0, 0, 4000), ('1', 4000, 0, -4000, 0),
        ('2', 1200, 200, 700, 1900), ('2', 1200, -200, 1100, 2300),
        ('1', 1200, 200, -2300, -1100), ('1', 1200, -200, -1900, -700),
        ('2', 3000, 200, -200, 2800), ('1', 3000, -200, -2800, 200),
        ('2', 1200, -4000, 4900, 6100), ('1', 1200, 4000, -6100, -4900),
        ('5', 3000, 0, -1500, 1500), ('5', 3000, 200, -1700, 1300),
        ('5', 3000, -200, -1300, 1700), (null, 3000, 0, 0, 3000),
        ('2', null, 0, null, null), ('1', 0, 0, null, null)
    };
    var captures = 0;
    foreach (var logicalWidth in new[] { 216, 816 })
    foreach (var scale in new[] { 1d, 1.25d, 1.5d, 2d })
    {
        var control = (Control)Activator.CreateInstance(controlType, nonPublic: true)!;
        var window = new Window { Width = logicalWidth, Height = 124, Content = control };
        try
        {
            window.Show();
            window.SetRenderScaling(scale);
            window.UpdateLayout();
            controlType.GetMethod("EnsureBitmap", PrivateInstance)!.Invoke(control, null);
            var pixels = (byte[])controlType.GetField("_frontPixels", PrivateInstance)!.GetValue(control)!;
            for (var offset = 0; offset < pixels.Length; offset += 4)
            {
                pixels[offset] = 80;
                pixels[offset + 1] = 60;
                pixels[offset + 2] = 40;
                pixels[offset + 3] = 255;
            }
            Assert((bool)controlType.GetMethod("CopyPixelsToBitmap", PrivateInstance)!.Invoke(control, null)!,
                "Could not copy the RF passband test bitmap.");
            controlType.GetField("_hasRenderedBitmap", PrivateInstance)!.SetValue(control, true);

            (byte[] Pixels, int Stride) Capture()
            {
                control.InvalidateVisual();
                using var displayed = window.CaptureRenderedFrame()
                    ?? throw new InvalidOperationException("The RF passband test did not present a frame.");
                using var copy = new WriteableBitmap(displayed.PixelSize, new Vector(96, 96),
                    PixelFormat.Bgra8888, AlphaFormat.Premul);
                using var framebuffer = copy.Lock();
                displayed.CopyPixels(framebuffer);
                var image = new byte[framebuffer.RowBytes * displayed.PixelSize.Height];
                Marshal.Copy(framebuffer.Address, image, 0, image.Length);
                return (image, framebuffer.RowBytes);
            }

            foreach (var span in new[] { 1000d, 4000d, 10_000d, 48_000d })
            {
                controlType.GetField("_renderedWidthHz", PrivateInstance)!.SetValue(control, span);
                // A pending viewport change must not move the overlay off the displayed raster's scale.
                controlType.GetField("_viewportWidthHz", PrivateInstance)!.SetValue(control, span * 2);
                updateOverlay.Invoke(control, new object?[] { null, null });
                var baseline = Capture();
                var plotLeft = 8 * scale;
                var plotWidth = (logicalWidth - 16) * scale;
                var center = plotLeft + plotWidth / 2;
                var row = (int)(40 * scale);
                if (span == 10_000d)
                {
                    var usbFilters = Activator.CreateInstance(filterType,
                        new object?[] { 3000, 0, null, null, null, null, null, null });
                    updateOverlay.Invoke(control, new object?[] { '2', usbFilters });
                    setBoundaryLines.Invoke(control, new object[] { false });
                    var linesOff = Capture();
                    setBoundaryLines.Invoke(control, new object[] { true });
                    var linesOn = Capture();
                    var boundaryX = (int)(plotLeft + plotWidth * 0.80);
                    var offGreen = Enumerable.Range(boundaryX - 2, 5).Max(x =>
                        linesOff.Pixels[row * linesOff.Stride + x * 4 + 1]);
                    var onGreen = Enumerable.Range(boundaryX - 2, 5).Max(x =>
                        linesOn.Pixels[row * linesOn.Stride + x * 4 + 1]);
                    Assert(onGreen > offGreen + 2,
                        $"RF passband boundary line did not render in the USB range: "
                        + $"span={span}, width={logicalWidth}, DPI={scale}.");
                    var centerOffset = row * linesOn.Stride + (int)center * 4;
                    Assert(linesOn.Pixels[centerOffset + 2] >= linesOff.Pixels[centerOffset + 2]
                            && linesOn.Pixels[centerOffset + 2] > linesOn.Pixels[centerOffset + 1] + 40,
                        $"The central tuning line lost priority over a USB boundary: "
                        + $"span={span}, width={logicalWidth}, DPI={scale}.");
                }
                foreach (var test in cases)
                {
                    var filters = test.Width.HasValue
                        ? Activator.CreateInstance(filterType,
                            new object?[] { test.Width, test.Shift, null, null, null, null, null, null })
                        : null;
                    updateOverlay.Invoke(control, new object?[] { test.Mode, filters });
                    var actual = Capture();
                    var lowX = plotLeft + plotWidth * Math.Clamp(0.5 + (test.Low ?? 0) / span, 0, 1);
                    var highX = plotLeft + plotWidth * Math.Clamp(0.5 + (test.High ?? 0) / span, 0, 1);
                    for (var x = 0; x < (int)(logicalWidth * scale); x++)
                    {
                        if (Math.Abs(x + 0.5 - lowX) < 2 || Math.Abs(x + 0.5 - highX) < 2
                            || Math.Abs(x + 0.5 - center) < 2)
                            continue;
                        var offset = row * actual.Stride + x * 4;
                        var inside = test.Low.HasValue && x + 0.5 > lowX && x + 0.5 < highX;
                        Assert(inside
                                ? actual.Pixels[offset + 1] > baseline.Pixels[offset + 1] + 8
                                : actual.Pixels.AsSpan(offset, 4).SequenceEqual(baseline.Pixels.AsSpan(offset, 4)),
                            $"RF passband mismatch: mode={test.Mode}, WIDTH={test.Width}, SHIFT={test.Shift}, "
                            + $"span={span}, width={logicalWidth}, DPI={scale}, x={x}, inside={inside}.");
                    }
                    var centerOffset = row * actual.Stride + (int)center * 4;
                    Assert(actual.Pixels[centerOffset + 2] >= baseline.Pixels[centerOffset + 2]
                        && actual.Pixels[centerOffset + 2] > actual.Pixels[centerOffset + 1] + 40,
                        "The tuning line is no longer visible above the passband.");
                    var scaleOffset = (int)(105 * scale) * actual.Stride;
                    Assert(actual.Pixels.AsSpan(scaleOffset).SequenceEqual(baseline.Pixels.AsSpan(scaleOffset)),
                        "The RF passband leaked into the frequency scale.");
                    captures++;
                }
            }
            controlType.GetField("_renderedWidthHz", PrivateInstance)!.SetValue(control, 10_000d);
            var intensityFilters = Activator.CreateInstance(filterType,
                new object?[] { 3000, 0, null, null, null, null, null, null });
            var setIntensity = controlType.GetMethod("SetPassbandHighlightIntensity", PrivateInstance)!;
            var bitmap = controlType.GetField("_bitmap", PrivateInstance)!.GetValue(control);
            var originalPixels = (byte[])pixels.Clone();
            controlType.GetField("_dirty", PrivateInstance)!.SetValue(control, false);
            var sampleY = (int)(40 * scale);
            foreach (var mode in new[] { '1', '2' })
            {
                updateOverlay.Invoke(control, new object?[] { mode, intensityFilters });
                var sampleX = (int)((8 + (logicalWidth - 16) * (mode == '1' ? 0.36 : 0.64)) * scale);
                foreach (var intensity in new[] { 0, 15, 50, 100, 0 })
                {
                    setIntensity.Invoke(control, new object[] { intensity });
                    var frame = Capture();
                    var offset = sampleY * frame.Stride + sampleX * 4;
                    var alpha = Math.Round(intensity * 255d / 100) / 255d;
                    var expected = new[] { 80 + (126 - 80) * alpha, 60 + (220 - 60) * alpha, 40 + (72 - 40) * alpha };
                    for (var channel = 0; channel < 3; channel++)
                        Assert(Math.Abs(frame.Pixels[offset + channel] - expected[channel]) <= 2,
                            $"Incorrect RF passband color at {intensity}%, mode {mode} and DPI {scale}: channel {channel}.");
                    Assert(ReferenceEquals(bitmap, controlType.GetField("_bitmap", PrivateInstance)!.GetValue(control))
                        && pixels.SequenceEqual(originalPixels)
                        && !(bool)controlType.GetField("_dirty", PrivateInstance)!.GetValue(control)!,
                        "Changing RF passband intensity changed or invalidated the waterfall raster.");
                }
            }
            controlType.GetField("_viewportWidthHz", PrivateInstance)!.SetValue(control, 10_000d);
            controlType.GetField("_renderedCenterHz", PrivateInstance)!.SetValue(control, 14_200_000d);
            controlType.GetField("_viewportCenterHz", PrivateInstance)!.SetValue(control, 14_200_000d);
            updateOverlay.Invoke(control, new object?[] { null, null });
            var beforeMarkers = Capture();
            var ssbType = assembly.GetType("FTX1Control.Services.SsbDetection")!;
            var modeType = assembly.GetType("FTX1Control.Services.SsbMode")!;
            var markerList = (System.Collections.IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(ssbType))!;
            foreach (var frequency in new[] { 14_198_000L, 14_200_000L })
                markerList.Add(Activator.CreateInstance(ssbType,
                    new object[] { frequency, Enum.Parse(modeType, "Usb"), 0.8d, 12d, 2200d, DateTime.UtcNow, DateTime.UtcNow })!);
            controlType.GetMethod("SetSsbDetections", PrivateInstance)!.Invoke(control, new object[] { markerList });
            var withMarkers = Capture();
            var markerX = (int)((8 + (logicalWidth - 16) * 0.3) * scale);
            var changedRows = 0;
            for (var y = 0; y < (int)(100 * scale); y++)
            {
                var changed = false;
                for (var x = markerX - 1; x <= markerX + 1; x++)
                {
                    var pixel = y * withMarkers.Stride + x * 4;
                    changed |= !withMarkers.Pixels.AsSpan(pixel, 4)
                        .SequenceEqual(beforeMarkers.Pixels.AsSpan(pixel, 4));
                }
                if (changed) changedRows++;
            }
            Assert(changedRows > 10 * scale && changedRows < 95 * scale,
                "The SSB marker is not a dashed line spanning the waterfall.");
            var markerPen = (Pen)controlType.GetField("SsbDetectionPen", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
            Assert(markerPen.Thickness == 2, "The SSB marker is not two DIP wide.");
            bool Amber(int x, int y)
            {
                var p = y * withMarkers.Stride + x * 4;
                return withMarkers.Pixels[p] <= 5 && Math.Abs(withMarkers.Pixels[p + 1] - 176) <= 5
                    && withMarkers.Pixels[p + 2] >= 250;
            }
            Assert(Enumerable.Range(0, Math.Max(1, (int)(3 * scale))).Any(y =>
                    Enumerable.Range(markerX - (int)(4 * scale), (int)(8 * scale) + 1)
                        .Any(x => Math.Abs(x - markerX) >= 2 * scale && Amber(x, y))),
                "The amber triangular SSB marker is missing at the waterfall top.");
            var markerScaleOffset = (int)(100 * scale) * withMarkers.Stride;
            Assert(withMarkers.Pixels.AsSpan(markerScaleOffset)
                .SequenceEqual(beforeMarkers.Pixels.AsSpan(markerScaleOffset)),
                "An SSB marker covered the frequency scale.");
            var markerCenter = (int)(40 * scale) * withMarkers.Stride
                + (int)((8 + (logicalWidth - 16) / 2d) * scale) * 4;
            Assert(withMarkers.Pixels[markerCenter + 2] > withMarkers.Pixels[markerCenter + 1] + 40,
                "The SSB marker obscured the central tuning line.");
            Assert(ReferenceEquals(bitmap, controlType.GetField("_bitmap", PrivateInstance)!.GetValue(control))
                && pixels.SequenceEqual(originalPixels)
                && !(bool)controlType.GetField("_dirty", PrivateInstance)!.GetValue(control)!,
                "SSB markers changed or invalidated the waterfall bitmap.");
            control.IsVisible = false;
            var hidden = Capture();
            updateOverlay.Invoke(control, new object?[] { null, null });
            Assert(Capture().Pixels.SequenceEqual(hidden.Pixels), "The hidden RF control still draws its passband.");
        }
        finally
        {
            window.Close();
        }
    }
    Console.WriteLine($"RF passband rendering passed: {captures} mode/WIDTH/SHIFT/span/size/DPI combinations.");
    return;
}

if (args.Contains("--sdr-timing-only"))
{
    var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-sdr-timing-" + Guid.NewGuid().ToString("N"));
    Environment.SetEnvironmentVariable("FTX1_SDR_DIAGNOSTICS", directory);
    AppBuilder.Configure<FTX1Control.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
    var assembly = typeof(MainViewModel).Assembly;
    var serviceType = assembly.GetType("FTX1Control.Services.SdrSpectrumService")!;
    var settingsType = assembly.GetType("FTX1Control.Services.SdrSpectrumSettings")!;
    using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var port = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
    reservation.Close();
    var service = Activator.CreateInstance(serviceType)!;
    try
    {
        var settings = Activator.CreateInstance(settingsType, new object[]
        {
            true, "127.0.0.1", port, 2000, 10_000, 120, 8, 25,
            true, 60, 10, -120d, -40d, true, true, false
        })!;
        serviceType.GetMethod("Configure")!.Invoke(service, new[] { settings });
        for (var i = 0; i < 100 && !(bool)serviceType.GetProperty("IsListening")!.GetValue(service)!; i++)
            Thread.Sleep(10);
        Assert((bool)serviceType.GetProperty("IsListening")!.GetValue(service)!, "Diagnostic UDP listener failed.");
        var datagram = new byte[40 + 2048];
        "FTXS"u8.CopyTo(datagram);
        BinaryPrimitives.WriteUInt16LittleEndian(datagram.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(datagram.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(8), 42);
        BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(12), 7);
        BinaryPrimitives.WriteUInt64LittleEndian(datagram.AsSpan(16), 123456);
        BinaryPrimitives.WriteUInt64LittleEndian(datagram.AsSpan(24), 14_151_500);
        BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(32), 388888);
        BinaryPrimitives.WriteUInt16LittleEndian(datagram.AsSpan(36), 16384);
        BinaryPrimitives.WriteUInt16LittleEndian(datagram.AsSpan(38), 2048);
        datagram[40 + 1066] = 255;
        using var sender = new UdpClient();
        sender.Send(datagram, datagram.Length, new IPEndPoint(IPAddress.Loopback, port));
        var getHistory = serviceType.GetMethod("GetHistory")!;
        Array history = Array.Empty<object>();
        for (var i = 0; i < 100; i++)
        {
            history = (Array)getHistory.Invoke(service, null)!;
            if (history.Length != 0) break;
            Thread.Sleep(10);
        }
        Assert(history.Length == 1, "Diagnostic frame was not stored in history.");
        var snapshotTime = Stopwatch.GetTimestamp();
        var controlType = assembly.GetType("FTX1Control.Views.RfSpectrumControl")!;
        var control = (Control)Activator.CreateInstance(controlType, nonPublic: true)!;
        control.Measure(new Size(1016, 200));
        control.Arrange(new Rect(0, 0, 1016, 200));
        var contextType = assembly.GetType("FTX1Control.Services.SdrOsdDiagnosticContext")!;
        var context = Activator.CreateInstance(contextType, new object?[] { "14.151 500 MHz", 0, 14_151_500, 14_151_500 })!;
        controlType.GetMethod("SetDiagnosticContext", PrivateInstance)!
            .Invoke(control, new object[] { context, snapshotTime, 2d });
        controlType.GetMethod("Update", PrivateInstance)!.Invoke(control, new object[]
        {
            history, 14_151_500d, 10_000d, false, serviceType.GetProperty("Levels")!.GetValue(service)!
        });
        controlType.GetMethod("OnRenderTimerTick", PrivateInstance)!.Invoke(control, new object?[] { null, EventArgs.Empty });
        using var image = new RenderTargetBitmap(new PixelSize(1016, 200));
        image.Render(control);
        for (var i = 0; i < 300 && !File.Exists(Path.Combine(directory, "timing.log")); i++)
            Thread.Sleep(10);
        Assert(File.ReadAllBytes(Path.Combine(directory, "frame.ftxs")).SequenceEqual(datagram)
            && File.ReadAllBytes(Path.Combine(directory, "history-spectrum.bin")).SequenceEqual(datagram.AsSpan(40).ToArray()),
            "Diagnostic datagram and stored spectrum do not describe the same frame.");
        using var json = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "snapshot.json")));
        var root = json.RootElement;
        Assert(root.GetProperty("SequenceNumber").GetUInt32() == 42
            && root.GetProperty("PeakBin").GetInt32() == 1066
            && root.GetProperty("RasterCenterHz").GetDouble() == 14_151_500
            && root.GetProperty("Osd").GetProperty("ConfirmedHz").GetInt32() == 14_151_500
            && root.GetProperty("Received").GetInt64() <= root.GetProperty("Parsed").GetInt64()
            && root.GetProperty("Parsed").GetInt64() <= root.GetProperty("Stored").GetInt64()
            && root.GetProperty("Stored").GetInt64() <= root.GetProperty("Snapshot").GetInt64()
            && root.GetProperty("Started").GetInt64() <= root.GetProperty("Finished").GetInt64()
            && root.GetProperty("Copied").GetInt64() <= root.GetProperty("DrawImageTimestamp").GetInt64(),
            "Diagnostic snapshot did not preserve the frame, viewport, or stage ordering.");
        var log = File.ReadAllText(Path.Combine(directory, "timing.log"));
        Assert(log.Contains("LatestReceivedSequence=42") && log.Contains("LatestDisplayedSequence=42")
            && log.Contains("DispatcherDelayMs=") && log.Contains("PendingRfUpdates="),
            "Diagnostic timing log lacks matching sequence or timing fields.");
        var rasterField = controlType.GetField("_diagnosticRaster", PrivateInstance)!;
        var pixelsField = controlType.GetField("_frontPixels", PrivateInstance)!;
        var levels = serviceType.GetProperty("Levels")!.GetValue(service)!;
        var colorFor = levels.GetType().GetMethod("ColorFor")!;
        using var loopCancellation = new CancellationTokenSource();
        var streamTest = Task.Run(async () =>
        {
            try
            {
                uint sequence = 42;
                foreach (var width in new[] { 4000, 10_000, 24_000, 48_000 })
                {
                    var observed = new HashSet<uint>();
                    double center = 14_151_500;
                    for (var n = 0; n < 24; n++)
                    {
                        sequence++;
                        BinaryPrimitives.WriteUInt32LittleEndian(datagram.AsSpan(8), sequence);
                        datagram.AsSpan(40).Clear();
                        if (n % 3 != 0)
                            datagram[40 + (n % 2 == 0 ? 986 : 1066)] = 255;
                        sender.Send(datagram, datagram.Length, new IPEndPoint(IPAddress.Loopback, port));
                        for (var attempt = 0; attempt < 100; attempt++)
                        {
                            history = (Array)getHistory.Invoke(service, null)!;
                            var latest = history.GetValue(history.Length - 1)!;
                            var latestSequence = (uint)latest.GetType().GetProperty("SequenceNumber")!.GetValue(latest)!;
                            if (latestSequence == sequence) break;
                            await Task.Delay(1);
                            Assert(attempt < 99, "Test UDP stream was not received in time.");
                        }
                        center = 14_151_500 + (n % 2 == 0 ? -200 : 200);
                        await Dispatcher.UIThread.InvokeAsync(() =>
                        {
                            controlType.GetMethod("SetDiagnosticContext", PrivateInstance)!
                                .Invoke(control, new object[] { context, Stopwatch.GetTimestamp(), 0d });
                            controlType.GetMethod("Update", PrivateInstance)!.Invoke(control, new object[]
                                { history, center, (double)width, false, levels });
                            if (rasterField.GetValue(control) is { } raster)
                            {
                                var frame = raster.GetType().GetProperty("Frame")!.GetValue(raster)!;
                                observed.Add((uint)frame.GetType().GetProperty("SequenceNumber")!.GetValue(frame)!);
                            }
                        });
                        await Task.Delay(20);
                    }
                    await Task.Delay(150);
                    await Dispatcher.UIThread.InvokeAsync(() =>
                    {
                        var finalRaster = rasterField.GetValue(control)!;
                        var frame = finalRaster.GetType().GetProperty("Frame")!.GetValue(finalRaster)!;
                        Assert(observed.Count >= 3
                            && (uint)frame.GetType().GetProperty("SequenceNumber")!.GetValue(frame)! == sequence
                            && (double)finalRaster.GetType().GetProperty("CenterHz")!.GetValue(finalRaster)! == center,
                            $"Raster timer did not keep up with the latest frame and viewport at {width} Hz.");
                        var timing = frame.GetType().GetProperty("DiagnosticTiming", PrivateInstance)!.GetValue(frame)!;
                        var received = (long)timing.GetType().GetProperty("Received", PrivateInstance)!.GetValue(timing)!;
                        var finished = (long)finalRaster.GetType().GetProperty("Finished")!.GetValue(finalRaster)!;
                        Console.WriteLine($"Synthetic UDP receive-to-raster latency at {width} Hz: "
                            + $"{Stopwatch.GetElapsedTime(received, finished).TotalMilliseconds:F2} ms.");
                        var pixelWidth = (int)finalRaster.GetType().GetProperty("PixelWidth")!.GetValue(finalRaster)!;
                        var pixels = (byte[])pixelsField.GetValue(control)!;
                        var peakHz = 14_151_500 + 42 * 388888d / 16384;
                        var expectedX = (int)((peakHz - (center - width / 2d)) / width * pixelWidth);
                        var peakColor = (uint)colorFor.Invoke(levels, new object[] { (byte)255 })!;
                        Assert(Enumerable.Range(Math.Max(0, expectedX - 2), 5).Any(x =>
                            x < pixelWidth && BitConverter.ToUInt32(pixels, x * 4) == peakColor),
                            $"The latest signal was not present at the expected top-row pixel for {width} Hz.");
                    });
                }
            }
            finally
            {
                loopCancellation.Cancel();
            }
        });
        Dispatcher.UIThread.MainLoop(loopCancellation.Token);
        streamTest.GetAwaiter().GetResult();
        Thread.Sleep(1200);
        var watchdogLog = File.ReadLines(Path.Combine(directory, "timing.log")).Last();
        Assert(watchdogLog.Contains("LatestReceivedSequence=138")
            && watchdogLog.Contains("LatestRasterizedSequence=138")
            && watchdogLog.Contains("LatestDisplayedSequence=42"),
            "The diagnostic watchdog did not distinguish a new raster from a stalled DrawImage.");
        Console.WriteLine("SDR UDP-to-DrawImage diagnostic snapshot check passed.");
    }
    finally
    {
        ((IDisposable)service).Dispose();
        Environment.SetEnvironmentVariable("FTX1_SDR_DIAGNOSTICS", null);
        if (Directory.Exists(directory))
        {
            foreach (var name in new[] { "frame.ftxs", "history-spectrum.bin", "snapshot.json", "timing.log" })
            {
                var path = Path.Combine(directory, name);
                if (File.Exists(path)) File.Delete(path);
            }
            Directory.Delete(directory);
        }
    }
    return;
}

if (args.Contains("--ssb-worker-only"))
{
    var assembly = typeof(MainViewModel).Assembly;
    var frameType = assembly.GetType("FTX1Control.Services.FtxSpectrumFrame")!;
    var workerType = assembly.GetType("FTX1Control.Services.SsbDetectionWorker")!;
    var modeType = assembly.GetType("FTX1Control.Services.SsbMode")!;
    var worker = Activator.CreateInstance(workerType, nonPublic: true)!;
    var configure = workerType.GetMethod("Configure")!;
    var submit = workerType.GetMethod("Submit")!;
    var getSnapshot = workerType.GetMethod("GetSnapshot")!;
    var findNearest = workerType.GetMethod("FindNearest")!;
    var usb = Enum.Parse(modeType, "Usb");
    int Count() => ((System.Collections.IEnumerable)getSnapshot.Invoke(worker, null)!).Cast<object>().Count();
    void Configure(bool enabled, bool tx) =>
        configure.Invoke(worker, new object[] { enabled, usb, 50, tx, 2000 });
    void Send(bool signal, int tick, bool trusted = true)
    {
        var data = new byte[512];
        var random = new Random(tick + 1747);
        for (var i = 0; i < data.Length; i++)
        {
            var offset = (i - 256) * 48000d / 512;
            var db = -120 + random.NextDouble() * 2 - 1;
            if (signal && offset is >= 300 and <= 2800)
                db += 16 - 4 * (offset - 300) / 2500;
            data[i] = (byte)Math.Clamp((int)Math.Round((db + 160) * 255 / 128), 0, 255);
        }
        var frame = Activator.CreateInstance(frameType, new object[]
        {
            (ushort)1, (ushort)(trusted ? 1 : 0), (uint)tick, (uint)1, 0UL, 14_200_000UL,
            (uint)48000, (ushort)512, data, trusted
        })!;
        submit.Invoke(worker, new[] { frame });
    }
    try
    {
        Configure(true, true);
        for (var i = 0; i < 5; i++)
        {
            Send(true, i);
            Thread.Sleep(260);
        }
        Assert(Count() == 0, "TX produced SSB detections.");
        Configure(true, false);
        for (var i = 5; i < 9; i++)
        {
            Send(false, i);
            Thread.Sleep(260);
        }
        Assert(Count() == 0, "TX spectra leaked into RX detector history.");
        for (var i = 9; i < 27 && Count() == 0; i++)
        {
            Send(true, i);
            Thread.Sleep(260);
        }
        Assert(Count() > 0, "The worker did not detect the synthetic RX signal.");
        var nearest = findNearest.Invoke(worker, new object[] { 14_200_000L });
        Assert(nearest is not null
            && Math.Abs((long)nearest.GetType().GetProperty("FrequencyHz")!.GetValue(nearest)! - 14_200_000L) <= 600,
            "The live worker did not expose the nearest detection.");
        var firstDetected = nearest!.GetType().GetProperty("FirstDetectedUtc")!.GetValue(nearest);
        Configure(true, true);
        Assert(Count() == 0 && findNearest.Invoke(worker, new object[] { 14_200_000L }) is null,
            "Entering TX did not hide displayed detections.");
        for (var i = 27; i < 31; i++) Send(true, i);
        Configure(true, false);
        Assert(Count() == 0 && findNearest.Invoke(worker, new object[] { 14_200_000L }) is null,
            "The worker exposed pre-TX detections before a fresh RX analysis.");
        for (var i = 31; i < 53 && Count() == 0; i++)
        {
            Send(true, i);
            Thread.Sleep(260);
        }
        Assert(Count() > 0, "Detector did not recover after TX.");
        nearest = findNearest.Invoke(worker, new object[] { 14_200_000L });
        Assert(nearest is not null
            && Equals(firstDetected, nearest.GetType().GetProperty("FirstDetectedUtc")!.GetValue(nearest)),
            "A short TX discarded the existing detector track.");
        Send(true, 53, trusted: false);
        Assert(Count() > 0 && findNearest.Invoke(worker, new object[] { 14_200_000L }) is not null,
            "A transient untrusted SDR frame discarded the retained RX track.");
        Thread.Sleep(2100);
        Assert(Count() == 0 && findNearest.Invoke(worker, new object[] { 14_200_000L }) is null,
            "Stale SDR data remained available through the detector API.");
        Configure(false, false);
        Send(true, 73);
        Assert(Count() == 0, "Disabled detection retained detections.");
        Console.WriteLine("SSB worker TX isolation and RX recovery checks passed.");
    }
    finally { ((IDisposable)worker).Dispose(); }
    return;
}

if (args.Contains("--ssb-stream-only"))
{
    var assembly = typeof(MainViewModel).Assembly;
    var serviceType = assembly.GetType("FTX1Control.Services.SdrSpectrumService")!;
    var settingsType = assembly.GetType("FTX1Control.Services.SdrSpectrumSettings")!;
    using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var port = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
    reservation.Close();
    var service = Activator.CreateInstance(serviceType)!;
    var count = 0;
    Action countFrame = () => Interlocked.Increment(ref count);
    var frameEvent = serviceType.GetEvent("FrameReceived")!;
    var stateEvent = serviceType.GetEvent("StateChanged")!;
    var stateChanges = 0;
    Action countState = () => Interlocked.Increment(ref stateChanges);
    var frameParameter = Expression.Parameter(frameEvent.EventHandlerType!.GenericTypeArguments[0]);
    var listener = Expression.Lambda(frameEvent.EventHandlerType,
        Expression.Invoke(Expression.Constant(countFrame)), frameParameter).Compile();
    frameEvent.AddEventHandler(service, listener);
    stateEvent.AddEventHandler(service, countState);
    try
    {
        var settings = Activator.CreateInstance(settingsType, new object[]
        {
            true, "127.0.0.1", port, 2000, 10_000, 120, 8, 25,
            true, 60, 10, -120d, -40d, true, false, false
        })!;
        serviceType.GetMethod("Configure")!.Invoke(service, new[] { settings });
        Assert(SpinWait.SpinUntil(() => (bool)serviceType.GetProperty("IsListening")!.GetValue(service)!,
            TimeSpan.FromSeconds(2)), "The SDR test receiver did not start.");
        var packet = new byte[40 + 2048];
        "FTXS"u8.CopyTo(packet);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), 1);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), 1);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), 1);
        BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(24), 14_200_000);
        BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(32), 388_888);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(36), 16384);
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(38), 2048);
        using var sender = new UdpClient();
        void Send() => sender.Send(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, port));
        Send();
        Assert(SpinWait.SpinUntil(() => Volatile.Read(ref count) == 1, TimeSpan.FromSeconds(2)),
            "The detector did not receive an RX frame.");
        Assert(SpinWait.SpinUntil(() => Volatile.Read(ref stateChanges) >= 2, TimeSpan.FromSeconds(2)),
            "The RX frame notification did not complete.");
        serviceType.GetMethod("SetTransmitting")!.Invoke(service, new object[] { true });
        var stateBeforeTx = Volatile.Read(ref stateChanges);
        Send();
        Assert(SpinWait.SpinUntil(() => Volatile.Read(ref stateChanges) > stateBeforeTx,
            TimeSpan.FromSeconds(2)), "The TX frame was not processed by the SDR receiver.");
        Assert(Volatile.Read(ref count) == 1, "A TX frame reached the detector input.");
        serviceType.GetMethod("SetTransmitting")!.Invoke(service, new object[] { false });
        Send();
        Assert(SpinWait.SpinUntil(() => Volatile.Read(ref count) == 2, TimeSpan.FromSeconds(2)),
            "Detector input did not resume after TX.");
        BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), 0);
        Send();
        Assert(SpinWait.SpinUntil(() => Volatile.Read(ref count) == 3, TimeSpan.FromSeconds(2)),
            "The detector was not informed of an untrusted SDR frame.");
        Console.WriteLine("SSB detector RX/TX input gating checks passed.");
    }
    finally
    {
        frameEvent.RemoveEventHandler(service, listener);
        stateEvent.RemoveEventHandler(service, countState);
        ((IDisposable)service).Dispose();
    }
    return;
}

if (args.Contains("--sdr-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var assembly = typeof(MainViewModel).Assembly;
    var settingsType = assembly.GetType("FTX1Control.Services.SdrSpectrumSettings")!;
    var settings = Activator.CreateInstance(settingsType, new object[]
    {
        false, "127.0.0.1", 49160, 2000, 10_000, 120, 8, 25,
        true, 60, 10, -120d, -40d, true, true, false
    })!;
    Assert((int)settingsType.GetProperty("DataTimeoutMilliseconds")!.GetValue(settings)! == 2000,
        "SDR default data timeout is not 2000 ms.");
    Assert((int)settingsType.GetProperty("DynamicRangeDb")!.GetValue(settings)! == 60,
        "SDR default dynamic range is not 60 dB.");
    Assert(!(bool)settingsType.GetProperty("SsbDetectionEnabled")!.GetValue(settings)!
        && (int)settingsType.GetProperty("SsbDetectionSensitivity")!.GetValue(settings)! == 50,
        "SSB detection defaults are incorrect.");

    var model = CreateIsolatedModel();
    var options = (IReadOnlyList<int>)model.GetType().GetProperty("SdrViewWidthOptions")!.GetValue(model)!;
    int[] expectedWidths = [4000, 6000, 8000, 10_000, 12_000, 16_000, 20_000, 24_000, 32_000, 48_000];
    Assert(options.SequenceEqual(expectedWidths),
        "SdrViewWidthOptions does not contain the complete requested bandwidth list.");
    var labels = (IReadOnlyList<string>)model.GetType().GetProperty("SdrViewWidthLabels")!.GetValue(model)!;
    string[] expectedLabels = ["4 kHz", "6 kHz", "8 kHz", "10 kHz", "12 kHz", "16 kHz", "20 kHz", "24 kHz", "32 kHz", "48 kHz"];
    Assert(labels.SequenceEqual(expectedLabels),
        "SdrViewWidthLabels does not contain the complete requested bandwidth labels.");
    var storeType = assembly.GetType("FTX1Control.Services.SdrSpectrumSettingsStore")!;
    var isValid = storeType.GetMethod("IsValid", BindingFlags.Static | BindingFlags.Public)!;
    foreach (var width in expectedWidths)
    {
        var widthSettings = Activator.CreateInstance(settingsType, new object[]
        {
            false, "127.0.0.1", 49160, 2000, width, 120, 8, 25,
            true, 60, 10, -120d, -40d, true, true, false
        })!;
        Assert((bool)isValid.Invoke(null, new object[] { widthSettings })!,
            $"Bandwidth {width / 1000} kHz was rejected by settings validation.");
    }

    var levelsType = assembly.GetType("FTX1Control.Services.SdrWaterfallLevels")!;
    var levels = Activator.CreateInstance(levelsType)!;
    var palette = (uint[])levelsType.GetMethod("CreatePalette", PrivateInstance | BindingFlags.Static)!
        .Invoke(null, null)!;
    uint[] expected =
    [
        0xff000000, 0xff071337,         0xff174cbb, 0xff00c8dd,
        0xff4cd95c,         0xffffe431, 0xffff4a20, 0xffffffff
    ];
    int[] indices = [0, 46, 92, 135, 173, 209, 240, 255];
    for (var i = 0; i < indices.Length; i++)
        Assert(palette[indices[i]] == expected[i],
            $"SDR palette mismatch at LUT index {indices[i]}: actual=0x{palette[indices[i]]:X8}, expected=0x{expected[i]:X8}.");

    using (var bitmap = new WriteableBitmap(
        new PixelSize(6, 1), new Vector(96, 96),
        PixelFormat.Bgra8888, AlphaFormat.Opaque))
    {
        var known = new byte[]
        {
            0, 0, 0, 255,
            55, 19, 7, 255,
            221, 200, 0, 255,
            32, 70, 255, 255,
            91, 217, 77, 255,
            255, 255, 255, 255
        };
        using (var framebuffer = bitmap.Lock())
        {
            var pixels = new byte[framebuffer.RowBytes];
            known.CopyTo(pixels, 0);
            if (framebuffer.Format == PixelFormat.Rgba8888)
            {
                for (var i = 0; i < 24; i += 4)
                {
                    (pixels[i], pixels[i + 2]) = (pixels[i + 2], pixels[i]);
                }
            }
            Marshal.Copy(pixels, 0, framebuffer.Address, Math.Min(pixels.Length, framebuffer.RowBytes));
        }
        using (var framebuffer = bitmap.Lock())
        {
            var pixels = new byte[framebuffer.RowBytes];
            Marshal.Copy(framebuffer.Address, pixels, 0, Math.Min(pixels.Length, framebuffer.RowBytes));
            Assert(pixels.Length >= 24, "WriteableBitmap known-color test buffer was too small.");
            if (framebuffer.Format == PixelFormat.Bgra8888)
            {
                Assert(pixels[4] == 55 && pixels[5] == 19 && pixels[6] == 7,
                    "BGRA8888 presentation changed the known navy-blue channel order.");
                Assert(pixels[20] == 255 && pixels[21] == 255 && pixels[22] == 255,
                    "BGRA8888 presentation changed known white pixels.");
            }
        }
        Console.WriteLine("WriteableBitmap known-color presentation check passed.");
    }

    var protocolType = assembly.GetType("FTX1Control.Services.FtxSpectrumProtocol")!;
    var datagram = new byte[42];
    datagram[0] = (byte)'F';
    datagram[1] = (byte)'T';
    datagram[2] = (byte)'X';
    datagram[3] = (byte)'S';
    datagram[4] = 1;
    datagram[24] = 56;
    datagram[25] = 49;
    datagram[26] = 57;
    datagram[27] = 0;
    datagram[32] = 85;
    datagram[33] = 121;
    datagram[34] = 8;
    datagram[36] = 0;
    datagram[37] = 64;
    datagram[38] = 2;
    datagram[39] = 0;
    datagram[40] = 100;
    datagram[41] = 200;
    var tryParse = protocolType.GetMethods(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
        .Single(method => method.Name == "TryParse"
            && method.GetParameters()[0].ParameterType == typeof(byte[]));
    var arguments = new object?[] { datagram, null };
    var parseSucceeded = (bool)tryParse.Invoke(null, arguments)!;
    Assert(parseSucceeded, "SDR protocol parser rejected a valid FTXS v1 frame.");

    var rfMarker = assembly.GetType("FTX1Control.Views.RfSpectrumControl")!
        .GetMethod("SsbMarkerPosition", BindingFlags.Static | BindingFlags.NonPublic)!;
    foreach (var (frequency, expectedRatio) in new[]
    {
        (14_195_000L, 0d), (14_200_000L, 0.5d), (14_205_000L, 1d),
        (14_206_000L, 1.1d)
    })
    {
        var actual = (double)rfMarker.Invoke(null, new object[] { frequency, 14_200_000d, 10_000d })!;
        Assert(Math.Abs(actual - expectedRatio) < 0.000001,
            "SSB marker position does not follow the absolute RF viewport.");
    }

    var windowSource = File.ReadAllText(Path.Combine("Views", "EncoderOsdWindow.axaml.cs"));
    var tuningMethodStart = windowSource.IndexOf("private void SetTuningContent(", StringComparison.Ordinal);
    var tuningMethodEnd = windowSource.IndexOf("internal void SetRfSpectrumVisible(", tuningMethodStart, StringComparison.Ordinal);
    var tuningMethod = windowSource.Substring(tuningMethodStart, tuningMethodEnd - tuningMethodStart);
    Assert(!tuningMethod.Contains("SetRfSpectrumVisible(false)", StringComparison.Ordinal),
        "SetTuningContent still resets RF visibility on every tuning refresh.");
    Assert(!tuningMethod.Contains("PositionOnPrimaryScreen()", StringComparison.Ordinal),
        "SetTuningContent still repositions the OSD on every tuning refresh.");
    var rfSource = File.ReadAllText(Path.Combine("Views", "RfSpectrumControl.cs"));
    var rfUpdateStart = rfSource.IndexOf("internal void Update(", StringComparison.Ordinal);
    var rfRenderStart = rfSource.IndexOf("public override void Render(", rfUpdateStart, StringComparison.Ordinal);
    var rfUpdate = rfSource.Substring(rfUpdateStart, rfRenderStart - rfUpdateStart);
    Assert(!rfUpdate.Contains("Bounds.Width =", StringComparison.Ordinal)
        && !rfUpdate.Contains("Bounds.Height =", StringComparison.Ordinal)
        && !rfUpdate.Contains("Width = viewport", StringComparison.Ordinal)
        && !rfUpdate.Contains("Position =", StringComparison.Ordinal),
        "RF viewport updates still mutate OSD or renderer geometry.");
    Assert(rfSource.Contains("WriteableBitmap", StringComparison.Ordinal)
        && rfSource.Contains("DrawImage", StringComparison.Ordinal),
        "RF waterfall is not implemented with a persistent raster bitmap.");
    Assert(!rfSource.Contains("DrawRectangle(new SolidColorBrush(color)", StringComparison.Ordinal),
        "RF waterfall still creates per-bin brushes or rectangles.");
    Assert(rfSource.Contains("GeneratePixels", StringComparison.Ordinal)
        && rfSource.Contains("PaletteSnapshot", StringComparison.Ordinal),
        "RF raster generation or palette snapshot support is missing.");

    var frameType = assembly.GetType("FTX1Control.Services.FtxSpectrumFrame")!;
    var frameArray = Array.CreateInstance(frameType, 116);
    for (var row = 0; row < frameArray.Length; row++)
    {
        var spectrum = new byte[2048];
        for (var i = 0; i < spectrum.Length; i++)
            spectrum[i] = (byte)((i * 37 + row * 11) & 255);
        spectrum[1024] = 255;
        var frame = Activator.CreateInstance(frameType,
            new object[] { (ushort)1, (ushort)1, (uint)row, (uint)1, (ulong)row,
                (ulong)14_000_000, (uint)555555, (ushort)16384, spectrum, true })!;
        frameArray.SetValue(frame, row);
    }
    var rasterType = assembly.GetType("FTX1Control.Views.RfSpectrumControl")!;
    var generatePixels = rasterType.GetMethod("GeneratePixels", PrivateInstance | BindingFlags.Static)!;
    var snapshotMethod = levelsType.GetMethod("GetPaletteSnapshot", BindingFlags.Instance | BindingFlags.Public)!;
    var snapshot = snapshotMethod.Invoke(levels, null)!;
    var paletteColors = (uint[])snapshot.GetType().GetProperty("Colors")!.GetValue(snapshot)!;
    Assert(paletteColors.Length == 256,
        "SdrWaterfallLevels palette snapshot does not contain exactly 256 colors.");
    var colorFor = levelsType.GetMethod("ColorFor", BindingFlags.Instance | BindingFlags.Public)!;
    for (var value = 0; value < 256; value++)
    {
        var oldResult = (uint)colorFor.Invoke(levels, new object[] { (byte)value })!;
        Assert(oldResult == paletteColors[value],
            $"Palette snapshot differs from ColorFor at intensity {value}: "
            + $"snapshot=0x{paletteColors[value]:X8}, ColorFor=0x{oldResult:X8}.");
    }

    var deterministicHistory = Array.CreateInstance(frameType, 3);
    for (var row = 0; row < 3; row++)
    {
        var spectrum = Enumerable.Repeat((byte)40, 2048).ToArray();
        spectrum[1024] = 255;
        for (var i = 1000; i <= 1048; i++)
            spectrum[i] = spectrum[i] > 180 ? spectrum[i] : (byte)180;
        var center = (ulong)(14_000_000 + row * 100);
        var deterministicFrame = Activator.CreateInstance(frameType,
            new object[] { (ushort)1, (ushort)1, (uint)row, (uint)1, (ulong)row,
                center, (uint)555555, (ushort)16384, spectrum, true })!;
        deterministicHistory.SetValue(deterministicFrame, row);
    }
    var deterministicPixels = (byte[])generatePixels.Invoke(null,
        new object[] { deterministicHistory, 14_000_100d, 48_000d, 414, 116, paletteColors })!;
    var strongestX = -1;
    var strongestValue = -1;
    var newestRowStart = 0;
    for (var x = 0; x < 414; x++)
    {
        var offset = (newestRowStart * 414 + x) * 4;
        var value = deterministicPixels[offset] + deterministicPixels[offset + 1] + deterministicPixels[offset + 2];
        if (value > strongestValue)
        {
            strongestValue = value;
            strongestX = x;
        }
    }
    Assert(Math.Abs(strongestX - 207) <= 12,
        $"Deterministic RF signal raster position moved: strongestX={strongestX}, expected near 207.");

    var testPalette = Enumerable.Range(0, 256).Select(i => 0xff000000u | (uint)i).ToArray();
    object MakeFrame(int sequence, ulong center, byte[] bins) =>
        Activator.CreateInstance(frameType, new object[] { (ushort)1, (ushort)1, (uint)sequence,
            (uint)1, (ulong)sequence, center, (uint)163840, (ushort)16384, bins, true })!;
    byte[] RenderFrames(Array frames, double center, double width, int pixelWidth, int pixelHeight) =>
        (byte[])generatePixels.Invoke(null, new object[]
            { frames, center, width, pixelWidth, pixelHeight, testPalette })!;

    foreach (var binCount in new[] { 4, 5 })
    {
        var bins = new byte[binCount];
        bins[binCount / 2] = 255;
        var frames = Array.CreateInstance(frameType, 1);
        frames.SetValue(MakeFrame(1, 14_000_000, bins), 0);
        var pixels = RenderFrames(frames, 14_000_000, 100, 1000, 1);
        var peak = Enumerable.Range(0, 1000).Where(x => pixels[x * 4] == 255).ToArray();
        Assert(peak.Length > 0 && peak[0] is >= 449 and <= 451
            && peak[^1] is >= 549 and <= 550,
            $"The central FFT bin is not centered on its RF frequency for {binCount} bins.");
    }

    foreach (var count in new[] { 0, 1, 5, 10, 50, 51 })
    {
        const int height = 50;
        var frames = Array.CreateInstance(frameType, count);
        for (var i = 0; i < count; i++)
            frames.SetValue(MakeFrame(i, 14_000_000, Enumerable.Repeat((byte)(i + 1), 2048).ToArray()), i);
        var pixels = RenderFrames(frames, 14_000_000, 10_000, 8, height);
        for (var y = 0; y < height; y++)
        {
            var rows = Math.Min(count, height);
            var expectedBlue = y < rows ? count - y : 58;
            Assert(pixels[(y * 8 + 4) * 4] == expectedBlue,
                $"Waterfall row incorrect for {count} frames at y={y}.");
        }
    }

    var tuningHistory = Array.CreateInstance(frameType, 2);
    var olderBins = new byte[2048];
    var newerBins = new byte[2048];
    olderBins[1024] = 200;
    newerBins[1024] = 255;
    tuningHistory.SetValue(MakeFrame(1, 13_999_000, olderBins), 0);
    tuningHistory.SetValue(MakeFrame(2, 14_001_000, newerBins), 1);
    foreach (var center in new[] { 14_000_000d, 14_000_200d, 13_999_800d })
    {
        const int pixelWidth = 1000;
        var pixels = RenderFrames(tuningHistory, center, 10_000, pixelWidth, 3);
        foreach (var (row, frequency, intensity) in new[]
        {
            (0, 14_001_000d, (byte)255),
            (1, 13_999_000d, (byte)200)
        })
        {
            var expectedX = (int)((frequency - (center - 5000)) / 10);
            Assert(Enumerable.Range(expectedX - 1, 3)
                .Any(x => pixels[(row * pixelWidth + x) * 4] == intensity),
                $"Waterfall row {row} has an incorrectly mapped signal while tuning to {center} Hz.");
        }
        Assert(pixels[(2 * pixelWidth + pixelWidth / 2) * 4] == 58,
            $"Waterfall empty area moved while tuning to {center} Hz.");
    }

    var signalBins = new byte[2048];
    foreach (var bin in new[] { 924, 1024, 1124 })
        signalBins[bin] = 255;
    var signals = Array.CreateInstance(frameType, 1);
    signals.SetValue(MakeFrame(1, 14_000_000, signalBins), 0);
    foreach (var center in new[] { 14_000_000d, 14_000_200d, 13_999_800d, 14_000_000d })
    {
        const int pixelWidth = 1000;
        var pixels = RenderFrames(signals, center, 10_000, pixelWidth, 1);
        foreach (var frequency in new[] { 13_999_000d, 14_000_000d, 14_001_000d })
        {
            var expectedX = (int)((frequency - (center - 5000)) / 10);
            Assert(Enumerable.Range(Math.Max(0, expectedX - 1), 3)
                .Any(x => x < pixelWidth && pixels[x * 4] == 255),
                $"Signal at {frequency} Hz incorrectly mapped for viewport center {center} Hz.");
        }
    }

    foreach (uint sampleRate in new uint[] { 388888, 555555 })
    foreach (var packetOffset in new[] { -1800, 0, 9, 1700 })
    foreach (var signalOffset in new[] { -4000, -2500, -1000, 0, 1000, 2500, 4000 })
    {
        const int center = 14_218_000;
        const int pixelWidth = 1000;
        var packetCenter = center + packetOffset;
        var binWidth = sampleRate / 16384d;
        var bin = (int)Math.Round(1024 + (center + signalOffset - packetCenter) / binWidth);
        var bins = new byte[2048];
        bins[bin] = 255;
        var frames = Array.CreateInstance(frameType, 1);
        frames.SetValue(Activator.CreateInstance(frameType, new object[] { (ushort)1, (ushort)1,
            1u, 1u, 1ul, (ulong)packetCenter, sampleRate, (ushort)16384, bins, true }), 0);
        var pixels = RenderFrames(frames, center, 10_000, pixelWidth, 1);
        var referenceX = (packetCenter + (bin - 1024) * binWidth - (center - 5000)) / 10;
        var peakPixels = Enumerable.Range(0, pixelWidth).Where(x => pixels[x * 4] == 255).ToArray();
        Assert(peakPixels.Length > 0 && peakPixels.All(x => Math.Abs(x - referenceX) <= 4),
            $"RF peak mismatch: sample rate {sampleRate}, packet offset {packetOffset}, "
            + $"signal offset {signalOffset}, expected x={referenceX:F2}, actual={string.Join(",", peakPixels)}.");
    }

    var control = (Control)Activator.CreateInstance(rasterType, nonPublic: true)!;
    control.Measure(new Size(430, 140));
    control.Arrange(new Rect(0, 0, 430, 140));
    var updateRf = rasterType.GetMethod("Update", PrivateInstance)!;
    var tickRf = rasterType.GetMethod("OnRenderTimerTick", PrivateInstance)!;
    var renderedCenterField = rasterType.GetField("_renderedCenterHz", PrivateInstance)!;
    var renderedWidthField = rasterType.GetField("_renderedWidthHz", PrivateInstance)!;
    void UpdateViewport(double center, double width) =>
        updateRf.Invoke(control, new object[] { signals, center, width, true, levels });
    void TickViewport() => tickRf.Invoke(control, new object?[] { null, EventArgs.Empty });
    UpdateViewport(14_000_000, 10_000);
    TickViewport();
    Assert((double)renderedCenterField.GetValue(control)! == 14_000_000, "Initial raster viewport was not published.");
    UpdateViewport(14_000_200, 24_000);
    Assert((double)renderedCenterField.GetValue(control)! == 14_000_000
        && (double)renderedWidthField.GetValue(control)! == 10_000,
        "Displayed viewport changed before its raster was ready.");
    TickViewport();
    Assert((double)renderedCenterField.GetValue(control)! == 14_000_200
        && (double)renderedWidthField.GetValue(control)! == 24_000,
        "Rendered viewport was not published with the new raster.");
    UpdateViewport(13_999_800, 4_000);
    TickViewport();
    Assert((double)renderedCenterField.GetValue(control)! == 13_999_800,
        "Viewport was not updated when tuning in the opposite direction.");

    static (double NewMs, double OldMs) BenchmarkRaster(
        Array history, Type frameType, double centerHz, int widthHz, uint[] palette,
        MethodInfo generatePixels)
    {
        var newStopwatch = Stopwatch.StartNew();
        for (var iteration = 0; iteration < 20; iteration++)
            generatePixels.Invoke(null, new object[] { history, centerHz, (double)widthHz, 414, 116, palette });
        newStopwatch.Stop();

        var oldStopwatch = Stopwatch.StartNew();
        for (var iteration = 0; iteration < 10; iteration++)
        {
            var operationCount = 0;
            for (var row = 0; row < history.Length; row++)
            {
                var frame = history.GetValue(row)!;
                var spectrum = (byte[])frameType.GetProperty("SpectrumData")!.GetValue(frame)!;
                var binCount = spectrum.Length;
                var sampleRate = (uint)frameType.GetProperty("SampleRateHz")!.GetValue(frame)!;
                var fftSize = (ushort)frameType.GetProperty("FftSize")!.GetValue(frame)!;
                var center = (ulong)frameType.GetProperty("CenterFrequencyHz")!.GetValue(frame)!;
                var binWidth = sampleRate / (double)fftSize;
                var packetMin = (double)center - (binCount / 2d) * binWidth;
                var packetMax = packetMin + binCount * binWidth;
                var viewportMin = centerHz - widthHz / 2d;
                var viewportMax = centerHz + widthHz / 2d;
                if (packetMax < viewportMin || packetMin > viewportMax)
                    continue;
                for (var i = 0; i < binCount; i++)
                {
                    var frequency = packetMin + i * binWidth;
                    if (frequency >= viewportMin && frequency <= viewportMax)
                        operationCount += 8;
                }
            }
            GC.KeepAlive(operationCount);
        }
        oldStopwatch.Stop();
        return (newStopwatch.Elapsed.TotalMilliseconds / 20, oldStopwatch.Elapsed.TotalMilliseconds / 10);
    }

    foreach (var widthHz in new[] { 4000, 10_000, 24_000, 48_000 })
    {
        var result = BenchmarkRaster(frameArray, frameType, 14_000_000d, widthHz, paletteColors, generatePixels);
        Console.WriteLine($"SDR raster benchmark: bandwidth={widthHz / 1000} kHz; "
            + $"newRasterMs={result.NewMs:F3}; legacyPerFrameMs={result.OldMs:F3}");
    }

    Console.WriteLine("SDR waterfall stability and palette checks passed.");
    return;
}

if (args.Contains("--clar-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    using var cancellation = new CancellationTokenSource();
    var writes = new ConcurrentQueue<(int Side, int Kind, int Value)>();
    type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, cancellation);
    type.GetField("_setClarifier", PrivateInstance)!.SetValue(model,
        (Action<int, int, int>)((side, kind, value) => writes.Enqueue((side, kind, value))));
    var apply = type.GetMethod("ApplyAutoInformation", PrivateInstance)!;
    var receive = type.GetMethod("OnAutoInformationReceived", PrivateInstance)!;
    var activate = type.GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
    var rotate = type.GetMethod("TryHandleEncoderOverride", PrivateInstance)!;
    var states = (int?[,])type.GetField("_clarStates", PrivateInstance)!.GetValue(model)!;
    var running = (bool[,])type.GetField("_clarChangeRunning", PrivateInstance)!.GetValue(model)!;
    var deadlines = (long[,])type.GetField("_clarConfirmationDeadlines", PrivateInstance)!.GetValue(model)!;
    var getState = type.GetMethod("GetRadioApiState", PrivateInstance)!;
    void Receive(string frame) => apply.Invoke(model, new object[] { frame });
    bool Activate(string function)
    {
        var result = activate.Invoke(model, new object[] { function })!;
        return (bool)result.GetType().GetProperty("Success")!.GetValue(result)!;
    }
    void Pump(Func<bool> done)
    {
        for (var i = 0; i < 600 && !done(); i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Dispatcher.UIThread.RunJobs();
        Assert(done(), "CLAR CAT operation did not complete.");
    }
    JsonDocument State() => JsonDocument.Parse(JsonSerializer.Serialize(getState.Invoke(model, null),
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    try
    {
        model.IsConnected = true;
        model.TransmitVfo = 0;
        Assert(!Activate("clar.mode") && !Activate("clar.offset") && writes.IsEmpty,
            "Unknown CLAR state was treated as OFF or zero.");
        receive.Invoke(model, new object[] { "CF00010000" });
        receive.Invoke(model, new object[] { "CF001-0150" });
        receive.Invoke(model, new object[] { "CF10001000" });
        receive.Invoke(model, new object[] { "CF101+9990" });
        Dispatcher.UIThread.RunJobs();
        using (var state = State())
            Assert(state.RootElement.GetProperty("clarMode").GetString() == "RX"
                && state.RootElement.GetProperty("clarOffsetHz").GetInt32() == -150,
                "Unsolicited CLAR AI did not publish MAIN state.");
        Assert(states[1, 0] == 2 && states[1, 1] == 9990, "SUB state was not independent.");
        var osd = type.GetMethod("CreateEncoderOsdContent", PrivateInstance)!;
        var normalAction = Enum.Parse(type.GetNestedType("EncoderAction", BindingFlags.NonPublic)!, "Normal");
        var offsetOsd = osd.Invoke(model, new object?[] { normalAction, "clar.offset", 0, null, 1L, false })!;
        var osdValue = offsetOsd.GetType().GetProperty("Value")!.GetValue(offsetOsd)!;
        Assert((string)offsetOsd.GetType().GetProperty("FunctionName")!.GetValue(offsetOsd)! == "CLAR OFFSET"
            && (string)osdValue.GetType().GetProperty("Text")!.GetValue(osdValue)! == "-150"
            && (string)osdValue.GetType().GetProperty("Unit")!.GetValue(osdValue)! == "Hz",
            "CLAR OSD offset formatting failed.");
        Receive("CF00012000");
        Assert(states[0, 0] == 1, "Invalid CF frame modified state.");
        model.TransmitVfo = 1;
        using (var state = State())
            Assert(state.RootElement.GetProperty("clarMode").GetString() == "TX"
                && state.RootElement.GetProperty("clarOffsetHz").GetInt32() == 9990,
                "Selecting SUB did not expose its CLAR values.");
        Assert(Activate("clar.offset"), "Known CLAR offset unavailable.");
        rotate.Invoke(model, new object[] { 1 });
        Assert(!running[1, 1] && writes.IsEmpty, "Offset wrapped at upper boundary.");
        rotate.Invoke(model, new object[] { -2000 });
        Pump(() => !running[1, 1]);
        Assert(writes.TryDequeue(out var first) && first == (1, 1, -9990), "Offset clamp or side failed.");
        Receive("CF101-9990");
        rotate.Invoke(model, new object[] { 999 });
        Pump(() => !running[1, 1]);
        Assert(writes.TryDequeue(out var second) && second == (1, 1, 0), "Offset did not pass through zero.");
        Receive("CF101+0000");
        rotate.Invoke(model, new object[] { 1 });
        rotate.Invoke(model, new object[] { 2 });
        Pump(() => !running[1, 1]);
        Assert(writes.TryDequeue(out var third) && third == (1, 1, 30) && writes.IsEmpty,
            "Fast turns were not coalesced or a non-CF write was made.");
        Receive("CF101+0030");
        Assert(Activate("clar.mode"), "Known CLAR mode unavailable.");
        rotate.Invoke(model, new object[] { 1 });
        Pump(() => !running[1, 0]);
        Assert(writes.TryDequeue(out var fourth) && fourth == (1, 0, 3) && states[1, 1] == 30,
            "Mode adjustment changed the offset or wrong side.");
        Receive("CF10011000");
        rotate.Invoke(model, new object[] { 1 });
        Assert(!running[1, 0] && writes.IsEmpty, "Mode wrapped at boundary.");
        rotate.Invoke(model, new object[] { -3 });
        Pump(() => !running[1, 0]);
        Assert(writes.TryDequeue(out var fifth) && fifth == (1, 0, 0), "Mode reverse sequence failed.");
        Receive("CF10000000");
        foreach (var (value, frame) in new[] { (1, "CF10010000"), (2, "CF10001000"), (3, "CF10011000"),
                     (2, "CF10001000"), (1, "CF10010000"), (0, "CF10000000") })
        {
            rotate.Invoke(model, new object[] { value > states[1, 0] ? 1 : -1 });
            Pump(() => !running[1, 0]);
            Assert(writes.TryDequeue(out var next) && next == (1, 0, value), "CLAR mode sequence failed.");
            Receive(frame);
        }
        rotate.Invoke(model, new object[] { 1 });
        Pump(() => !running[1, 0]);
        Assert(writes.TryDequeue(out _), "Missing-AI test did not send a command.");
        deadlines[1, 0] = 1;
        type.GetMethod("CheckNewSettingConfirmations", PrivateInstance)!.Invoke(model, null);
        Assert(states[1, 0] is null && states[1, 1] == 30, "Missing AI did not invalidate only the unconfirmed value.");
        var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
        Assert(cat.Diagnostics.GetRecentEvents().Any(entry => entry.Event == "autoinformation.missing"
            && entry.Frame == "CF100"), "Missing CLAR AI was not recorded in diagnostics.");
        model.TransmitVfo = 0;
        var divider = type.GetMethod("ApplyEncoderDivider", PrivateInstance)!;
        model.EncoderResolutionDivider = 4;
        model.TuningEncoderDivider = 16;
        foreach (var function in new[] { "clar.mode", "clar.offset" })
            Assert((int)divider.Invoke(model, new object[] { 4, normalAction, function })! == 1,
                "CLAR used the tuning divider.");
        Assert((int)divider.Invoke(model, new object?[] { 1, normalAction, null })! == 0,
            "Tuning stopped using its own divider.");
        var mainFrequency = type.GetProperty("_mainFrequencyHz", PrivateInstance)!;
        var subFrequency = type.GetProperty("_subFrequencyHz", PrivateInstance)!;
        mainFrequency.SetValue(model, 3_725_000);
        subFrequency.SetValue(model, 7_100_000);
        type.GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, '4');
        Receive("IF00000003725000+015010402002");
        Receive("CF001+0150");
        Assert((int?)mainFrequency.GetValue(model) == 3_725_000 && (int?)subFrequency.GetValue(model) == 7_100_000
            && type.GetField("_pendingFrequencyChange", PrivateInstance)!.GetValue(model) is null
            && type.GetField("_frequencyRefreshCancellation", PrivateInstance)!.GetValue(model) is null,
            "CLAR AI changed or scheduled synchronization of a base VFO frequency.");
        model.IsConnected = false;
        model.IsConnected = true;
        Assert(states[0, 0] is null && states[0, 1] is null && states[1, 1] is null,
            "Reconnect retained stale CLAR state.");
    }
    finally { cancellation.Cancel(); model.Dispose(); }
    Console.WriteLine("CLAR checks passed.");
    return;
}

if (args.Contains("--amc-mic-eq-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    using var cancellation = new CancellationTokenSource();
    var writes = new ConcurrentQueue<string>();
    type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, cancellation);
    type.GetField("_setAmcLevel", PrivateInstance)!.SetValue(model, (Action<int>)(value => writes.Enqueue($"AO{value:D3};")));
    type.GetField("_setMicrophoneEqualizerEnabled", PrivateInstance)!.SetValue(model, (Action<bool>)(value => writes.Enqueue(value ? "PR11;" : "PR10;")));
    var apply = type.GetMethod("ApplyAutoInformation", PrivateInstance)!;
    var activate = type.GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
    var rotate = type.GetMethod("TryHandleEncoderOverride", PrivateInstance)!;
    var toggle = type.GetMethod("StartToggleMicrophoneEqualizerFromApi", PrivateInstance)!;
    void Receive(string frame) => apply.Invoke(model, new object[] { frame });
    bool Accepted(object result) => (bool)result.GetType().GetProperty("Accepted")!.GetValue(result)!;
    void Pump(Func<bool> done)
    {
        for (var i = 0; i < 500 && !done(); i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
        Dispatcher.UIThread.RunJobs();
        Assert(done(), "CAT operation did not complete.");
    }
    void Turn(int steps)
    {
        Assert((bool)rotate.Invoke(model, new object[] { steps })!, "AMC override was not active.");
        Pump(() => !(bool)type.GetField("_amcChangeRunning", PrivateInstance)!.GetValue(model)!);
    }
    void Toggle()
    {
        var start = toggle.Invoke(model, null)!;
        Assert(Accepted(start), "MIC EQ toggle was rejected.");
        var task = (Task)start.GetType().GetProperty("Completion")!.GetValue(start)!;
        Pump(() => task.IsCompleted);
    }
    try
    {
        model.IsConnected = true;
        Assert(model.AmcLevel is null && model.MicrophoneEqualizerEnabled is null
            && !Accepted(toggle.Invoke(model, null)!) && writes.IsEmpty, "Unknown state triggered a write.");
        Receive("PR02");
        Receive("AO001");
        Receive("PR10");
        Assert(model.ProcessorEnabled == true && model.MicrophoneEqualizerEnabled == false && model.AmcLevel == 1,
            "Initialization or PR selector separation failed.");
        Receive("PR00");
        Assert(model.ProcessorEnabled == false && model.MicrophoneEqualizerEnabled == false,
            "PROC OFF changed MIC EQ state.");
        Receive("PR01");
        Assert(model.ProcessorEnabled == true && model.MicrophoneEqualizerEnabled == false,
            "PROC ON changed MIC EQ state.");
        Receive("AO000");
        Receive("PR12");
        Assert(model.AmcLevel == 1 && model.MicrophoneEqualizerEnabled == false && model.ProcessorEnabled == true,
            "Invalid AI changed a valid state.");
        var result = activate.Invoke(model, new object[] { "amc.level" })!;
        Assert((bool)result.GetType().GetProperty("Success")!.GetValue(result)!, "AMC override unavailable.");
        model.EncoderResolutionDivider = 4;
        model.TuningEncoderDivider = 16;
        var actionType = type.GetNestedType("EncoderAction", BindingFlags.NonPublic)!;
        var normal = Enum.Parse(actionType, "Normal");
        var divider = type.GetMethod("ApplyEncoderDivider", PrivateInstance)!;
        Assert((int)divider.Invoke(model, new[] { (object)4, normal, "amc.level" })! == 1,
            "AMC did not use the basic encoder divider.");
        var osd = type.GetMethod("CreateEncoderOsdContent", PrivateInstance)!.Invoke(model,
            new object?[] { normal, "amc.level", 0, null, 1L, false })!;
        var osdValue = osd.GetType().GetProperty("Value")!.GetValue(osd)!;
        Assert(Equals(osd.GetType().GetProperty("FunctionName")!.GetValue(osd), "AMC LEVEL")
            && Equals(osdValue.GetType().GetProperty("Text")!.GetValue(osdValue), "1"),
            "AMC OSD did not display the name and current level.");
        Turn(-1);
        Assert(writes.IsEmpty, "AMC moved below its minimum.");
        Turn(1);
        Assert(writes.Last() == "AO002;" && model.AmcLevel == 1, "AMC SET was not one step or optimistically changed state.");
        Receive("AO002");
        Turn(-1);
        Assert(writes.Last() == "AO001;", "AMC decrement failed.");
        Receive("AO001");
        Receive("AO100");
        var before = writes.Count;
        Turn(1);
        Assert(writes.Count == before, "AMC moved above its maximum.");
        Receive("PR10");
        Toggle();
        Assert(writes.Last() == "PR11;" && model.MicrophoneEqualizerEnabled == false
            && !Accepted(toggle.Invoke(model, null)!), "MIC EQ did not await AI confirmation.");
        Receive("PR10");
        Assert(model.MicrophoneEqualizerEnabled == false && !Accepted(toggle.Invoke(model, null)!),
            "An old MIC EQ AI frame incorrectly confirmed ON.");
        Receive("PR11");
        Toggle();
        Assert(writes.Last() == "PR10;" && model.MicrophoneEqualizerEnabled == true
            && !Accepted(toggle.Invoke(model, null)!), "MIC EQ did not await OFF confirmation.");
        Receive("PR11");
        Assert(model.MicrophoneEqualizerEnabled == true && !Accepted(toggle.Invoke(model, null)!),
            "An old MIC EQ AI frame incorrectly confirmed OFF.");
        Receive("PR10");
        Assert(model.ProcessorEnabled == true, "MIC EQ changed PROC.");
        var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
        gate.Wait();
        var queued = toggle.Invoke(model, null)!;
        var queuedCompletion = (Task)queued.GetType().GetProperty("Completion")!.GetValue(queued)!;
        var beforeExternalChange = writes.Count;
        Receive("PR11");
        gate.Release();
        Pump(() => queuedCompletion.IsCompleted);
        Assert(writes.Count == beforeExternalChange, "MIC EQ sent a redundant SET after an external change.");
        Receive("PR10");
        Receive("AO050");
        rotate.Invoke(model, new object[] { 1 });
        rotate.Invoke(model, new object[] { 1 });
        rotate.Invoke(model, new object[] { 1 });
        Pump(() => !(bool)type.GetField("_amcChangeRunning", PrivateInstance)!.GetValue(model)!);
        Assert(writes.Last() == "AO053;", "Rapid AMC steps were not coalesced.");
        type.GetField("_amcConfirmationDeadline", PrivateInstance)!.SetValue(model, 1L);
        type.GetMethod("CheckNewSettingConfirmations", PrivateInstance)!.Invoke(model, null);
        Assert(model.AmcLevel is null && model.StatusMessage.Contains("Auto Information", StringComparison.Ordinal),
            "Missing AMC confirmation was not diagnosed.");
        Toggle();
        type.GetField("_microphoneEqualizerConfirmationDeadline", PrivateInstance)!.SetValue(model, 1L);
        type.GetMethod("CheckNewSettingConfirmations", PrivateInstance)!.Invoke(model, null);
        Assert(model.MicrophoneEqualizerEnabled is null && model.StatusMessage.Contains("MIC EQ", StringComparison.Ordinal),
            "Missing MIC EQ confirmation was not diagnosed.");
        type.GetMethod("ClearRadioReadings", PrivateInstance)!.Invoke(model, null);
        Assert(model.AmcLevel is null && model.MicrophoneEqualizerEnabled is null, "Disconnect retained state.");
        Receive("AO050");
        Receive("PR11");
        Assert(model.AmcLevel == 50 && model.MicrophoneEqualizerEnabled == true, "Reconnect AI did not synchronize.");
        Console.WriteLine("AMC and MIC EQ checks passed.");
    }
    finally
    {
        cancellation.Cancel();
        model.Dispose();
    }
    return;
}

if (args.Contains("--dsp-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    using var cancellation = new CancellationTokenSource();
    var dnf = new[] { false, true };
    var agc = new[] { 1, 4 };
    var writes = new ConcurrentQueue<string>();
    var agcReads = new ConcurrentQueue<int>();
    var dnfPollReads = new ConcurrentQueue<int>();
    type.GetProperty("_subModeCode", PrivateInstance)!.SetValue(model, 'H');
    type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, cancellation);
    type.GetField("_readDigitalNotchEnabled", PrivateInstance)!.SetValue(model, (Func<int, bool>)(vfo =>
    {
        dnfPollReads.Enqueue(vfo);
        return dnf[vfo];
    }));
    type.GetField("_readAgcMode", PrivateInstance)!.SetValue(model, (Func<int, int>)(vfo =>
    {
        agcReads.Enqueue(vfo);
        return agc[vfo];
    }));
    type.GetField("_setDigitalNotchEnabled", PrivateInstance)!.SetValue(model, (Action<int, bool>)((vfo, value) =>
    {
        dnf[vfo] = value;
        writes.Enqueue($"BC{vfo}{(value ? 1 : 0)}");
    }));
    type.GetField("_setAgcMode", PrivateInstance)!.SetValue(model, (Action<int, int>)((vfo, value) =>
    {
        agc[vfo] = value;
        writes.Enqueue($"GT{vfo}{value}");
    }));
    var refresh = type.GetMethod("RefreshDspStatesAsync", PrivateInstance)!;
    var state = type.GetMethod("GetRadioApiState", PrivateInstance)!;
    var activate = type.GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
    var rotate = type.GetMethods(PrivateInstance).Single(method =>
        method.Name == "TryHandleEncoderOverrideWithFunction" && method.GetParameters().Length == 3);
    var osdContents = new List<object>();
    var osdEvent = type.GetEvent("EncoderFunctionUsed", PrivateInstance)!;
    var osdDelegateType = osdEvent.EventHandlerType!;
    var osdArgument = Expression.Parameter(osdDelegateType.GetMethod("Invoke")!.GetParameters()[0].ParameterType);
    var addOsd = Expression.Call(Expression.Constant(osdContents),
        typeof(List<object>).GetMethod(nameof(List<object>.Add))!, Expression.Convert(osdArgument, typeof(object)));
    osdEvent.GetAddMethod(true)!.Invoke(model,
        new object[] { Expression.Lambda(osdDelegateType, addOsd, osdArgument).Compile() });
    object Snapshot() => state.Invoke(model, null)!;
    object? Value(object snapshot, string property) => snapshot.GetType().GetProperty(property)!.GetValue(snapshot);
    async Task Rotate(int steps)
    {
        object?[] parameters = { steps, null, null };
        await Task.Run(async () =>
        {
            Assert((bool)rotate.Invoke(model, parameters)!, "AGC encoder override was not active.");
            if (parameters[2] is Task task) await task.ConfigureAwait(false);
        }).ConfigureAwait(false);
    }

    try
    {
        model.IsConnected = true;
        model.TransmitVfo = 0;
        Assert(Value(Snapshot(), "DnfEnabled") is null && Value(Snapshot(), "AgcMode") is null,
            "Unknown DSP state was interpreted as OFF.");
        var unknownToggle = type.GetMethod("StartToggleDnfFromApi", PrivateInstance)!.Invoke(model, null)!;
        Assert(!(bool)unknownToggle.GetType().GetProperty("Accepted")!.GetValue(unknownToggle)! && writes.IsEmpty,
            "An unknown DNF state was treated as OFF and toggled.");
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 3, CancellationToken.None })!).ConfigureAwait(false);
        Assert(Equals(Value(Snapshot(), "DnfEnabled"), false) && Equals(Value(Snapshot(), "AgcMode"), "FAST"),
            "Initial MAIN DSP state was not synchronized.");
        Assert(agcReads.SequenceEqual(new[] { 0 }),
            "The initial refresh queried AGC on the inactive SUB receiver.");
        var applyAutoInformation = type.GetMethod("ApplyAutoInformation", PrivateInstance)!;
        applyAutoInformation.Invoke(model, new object[] { "GT03" });
        Assert(Equals(Value(Snapshot(), "AgcMode"), "SLOW"),
            "AGC Auto Information did not update the inactive override's displayed value.");
        applyAutoInformation.Invoke(model, new object[] { "GT06" });
        Assert(Equals(Value(Snapshot(), "AgcMode"), "AUTO"),
            "An AUTO-SLOW Auto Information frame was not normalized to AUTO.");
        applyAutoInformation.Invoke(model, new object[] { "GT01" });
        Assert(agcReads.Count == 1, "AGC Auto Information caused an extra CAT read.");
        var dnfReadCount = dnfPollReads.Count;
        applyAutoInformation.Invoke(model, new object[] { "BC01" });
        Assert(Equals(Value(Snapshot(), "DnfEnabled"), true), "MAIN DNF Auto Information was not applied.");
        applyAutoInformation.Invoke(model, new object[] { "BC10" });
        model.TransmitVfo = 1;
        Assert(Equals(Value(Snapshot(), "DnfEnabled"), false), "SUB DNF Auto Information was not applied independently.");
        applyAutoInformation.Invoke(model, new object[] { "BC11" });
        model.TransmitVfo = 0;
        applyAutoInformation.Invoke(model, new object[] { "BC00" });
        Assert(Equals(Value(Snapshot(), "DnfEnabled"), false) && dnfPollReads.Count == dnfReadCount,
            "DNF Auto Information caused a CAT read or changed the wrong receiver.");
        agcReads.Clear();
        dnfPollReads.Clear();
        using (var pollingCancellation = new CancellationTokenSource())
        {
            var polling = Task.Run(async () => await (Task)type.GetMethod("MonitorSettingConfirmationsAsync", PrivateInstance)!
                .Invoke(model, new object[] { pollingCancellation.Token })!);
            await Task.Delay(2600).ConfigureAwait(false);
            pollingCancellation.Cancel();
            await polling.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
            Assert(dnfPollReads.IsEmpty && agcReads.IsEmpty,
                "The confirmation monitor queried DNF or AGC.");
        }
        type.GetMethod("ApplyAutoInformation", PrivateInstance)!.Invoke(model, new object[] { "GT14" });
        var activation = activate.Invoke(model, new object[] { "agc.mode" })!;
        Assert((bool)activation.GetType().GetProperty("Success")!.GetValue(activation)!,
            "AGC override could not be activated.");
        var activationOsd = osdContents.Last();
        await Rotate(1);
        var refreshedOsd = osdContents.Last();
        var refreshedValue = refreshedOsd.GetType().GetProperty("Value")!.GetValue(refreshedOsd)!;
        Assert((bool)refreshedOsd.GetType().GetProperty("RefreshOnly")!.GetValue(refreshedOsd)!
            && Equals(refreshedOsd.GetType().GetProperty("Sequence")!.GetValue(refreshedOsd),
                activationOsd.GetType().GetProperty("Sequence")!.GetValue(activationOsd))
            && Equals(refreshedValue.GetType().GetProperty("Text")!.GetValue(refreshedValue), "MID"),
            "Confirmed AGC changes did not refresh the visible OSD in place.");
        await Rotate(1);
        await Rotate(1);
        await Rotate(1);
        Assert(agc[0] == 4 && writes.SequenceEqual(new[] { "GT02", "GT03", "GT04" }),
            "AGC forward steps or upper boundary failed.");
        await Rotate(-1);
        await Rotate(-1);
        await Rotate(-1);
        await Rotate(-1);
        await Rotate(-1);
        Assert(agc[0] == 0 && writes.TakeLast(4).SequenceEqual(new[] { "GT03", "GT02", "GT01", "GT00" }),
            "AGC reverse steps or lower boundary failed.");
        model.TransmitVfo = 1;
        Assert(Equals(Value(Snapshot(), "DnfEnabled"), true) && Equals(Value(Snapshot(), "AgcMode"), "AUTO"),
            "Switching receivers did not expose independent DSP state.");
        var switchedOsdValue = osdContents.Last().GetType().GetProperty("Value")!.GetValue(osdContents.Last())!;
        Assert(Equals(switchedOsdValue.GetType().GetProperty("Text")!.GetValue(switchedOsdValue), "AUTO"),
            "The AGC OSD did not refresh after switching receivers.");
        await Rotate(-1);
        Assert(agc[1] == 3 && agc[0] == 0, "AGC adjustment affected the wrong receiver.");
        var start = await Task.Run(() => type.GetMethod("StartToggleDnfFromApi", PrivateInstance)!.Invoke(model, null)!)
            .ConfigureAwait(false);
        var completion = (Task)start.GetType().GetProperty("Completion")!.GetValue(start)!;
        await completion.ConfigureAwait(false);
        Assert(!dnf[1] && !dnf[0] && writes.Last() == "BC10", "DNF toggle affected the wrong receiver.");
        agc[0] = 4;
        dnf[0] = true;
        model.TransmitVfo = 0;
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 1, CancellationToken.None })!).ConfigureAwait(false);
        Assert(Equals(Value(Snapshot(), "DnfEnabled"), true) && Equals(Value(Snapshot(), "AgcMode"), "AUTO"),
            "External DSP changes were not refreshed.");
        var actionType = type.GetNestedType("EncoderAction", BindingFlags.NonPublic)!;
        model.EncoderResolutionDivider = 4;
        model.TuningEncoderDivider = 16;
        var divider = type.GetMethod("ApplyEncoderDivider", PrivateInstance)!;
        Assert((int)divider.Invoke(model, new[] { (object)4, Enum.Parse(actionType, "Normal"), "agc.mode" })! == 1,
            "AGC did not use the basic encoder divider.");
        var osd = type.GetMethod("CreateEncoderOsdContent", PrivateInstance)!.Invoke(model,
            new object?[] { Enum.Parse(actionType, "Normal"), "agc.mode", 0, null, 1L, false })!;
        var osdValue = osd.GetType().GetProperty("Value")!.GetValue(osd)!;
        Assert(Equals(osd.GetType().GetProperty("FunctionName")!.GetValue(osd), "AGC")
            && Equals(osdValue.GetType().GetProperty("Text")!.GetValue(osdValue), "AUTO"),
            "AGC OSD did not display the function and radio-confirmed mode.");
        type.GetMethod("ApplyAutoInformation", PrivateInstance)!.Invoke(model, new object[] { "GT05" });
        type.GetMethod("ApplyAutoInformation", PrivateInstance)!.Invoke(model, new object[] { "BC00" });
        Assert(Equals(Value(Snapshot(), "AgcMode"), "AUTO") && Equals(Value(Snapshot(), "DnfEnabled"), false),
            "DSP Auto Information was not synchronized.");
        type.GetField("_setAgcMode", PrivateInstance)!.SetValue(model, (Action<int, int>)((_, _) => { }));
        var failed = await Task.Run(async () =>
        {
            var task = (Task)type.GetMethod("ChangeDspStateAsync", PrivateInstance)!
                .Invoke(model, new object[] { 0, false, -1 })!;
            await task.ConfigureAwait(false);
            return task.GetType().GetProperty("Result")!.GetValue(task)!;
        }).ConfigureAwait(false);
        Assert(!(bool)failed.GetType().GetProperty("Success")!.GetValue(failed)!
            && Equals(Value(Snapshot(), "AgcMode"), "AUTO"),
            "An unconfirmed AGC write was reported as successful or replaced the actual state.");
        type.GetField("_setAgcMode", PrivateInstance)!.SetValue(model, (Action<int, int>)((vfo, value) =>
        {
            agc[vfo] = value;
            writes.Enqueue($"GT{vfo}{value}");
        }));
        var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
        await gate.WaitAsync().ConfigureAwait(false);
        var queued = Task.Run(async () => await (Task)type.GetMethod("ChangeDspStateAsync", PrivateInstance)!
            .Invoke(model, new object[] { 0, false, -1 })!);
        await Task.Delay(50).ConfigureAwait(false);
        var before = writes.Count;
        model.TransmitVfo = 1;
        model.TransmitVfo = 0;
        gate.Release();
        await queued.ConfigureAwait(false);
        Assert(writes.Count == before && agc[0] == 4,
            "A queued AGC change survived a receiver switch away and back.");
        agc[0] = 2;
        type.GetMethod("UpdateMode", PrivateInstance)!.Invoke(model, new object[] { 0, '2', "USB" });
        for (var i = 0; i < 100 && !Equals(Value(Snapshot(), "AgcMode"), "MID"); i++)
            await Task.Delay(20).ConfigureAwait(false);
        Assert(Equals(Value(Snapshot(), "AgcMode"), "MID"),
            "An externally changed mode did not refresh AGC from the radio.");
        var frequencyRefresh = type.GetField("_frequencyRefreshCancellation", PrivateInstance)!;
        for (var i = 0; i < 100 && frequencyRefresh.GetValue(model) is not null; i++)
            await Task.Delay(20).ConfigureAwait(false);
        Assert(frequencyRefresh.GetValue(model) is null, "Mode-change refresh did not finish.");
        model.TransmitVfo = 1;
        var failedReads = 0;
        var statusBeforeUnavailable = model.StatusMessage;
        type.GetField("_readAgcMode", PrivateInstance)!.SetValue(model, (Func<int, int>)(_ =>
        {
            Interlocked.Increment(ref failedReads);
            throw new CatSettingUnavailableException("GT1;");
        }));
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 2, CancellationToken.None })!).ConfigureAwait(false);
        Assert(failedReads == 1 && Value(Snapshot(), "AgcMode") is null
            && model.StatusMessage == statusBeforeUnavailable,
            $"Unavailable AGC did not stay unknown without raising an error: reads={failedReads}, "
            + $"mode={Value(Snapshot(), "AgcMode")}, before={statusBeforeUnavailable}, after={model.StatusMessage}");
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 2, CancellationToken.None })!).ConfigureAwait(false);
        Assert(failedReads == 1, "The same unavailable AGC context was polled repeatedly.");
        ((long[,])type.GetField("_dspRetryAfter", PrivateInstance)!.GetValue(model)!)[1, 1] = 0;
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 2, CancellationToken.None })!).ConfigureAwait(false);
        Assert(failedReads == 2, "AGC did not retry after its timeout backoff expired.");
        type.GetMethod("UpdateMode", PrivateInstance)!.Invoke(model, new object[] { 1, '2', "USB" });
        type.GetMethod("CancelFrequencyRefresh", PrivateInstance)!.Invoke(model, null);
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 2, CancellationToken.None })!).ConfigureAwait(false);
        Assert(failedReads == 3, "Changing the receiver mode did not permit a new AGC read.");
        type.GetField("_readAgcMode", PrivateInstance)!.SetValue(model, (Func<int, int>)(vfo => agc[vfo]));
        model.TransmitVfo = 0;
        model.TransmitVfo = 1;
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 2, CancellationToken.None })!).ConfigureAwait(false);
        Assert(Equals(Value(Snapshot(), "AgcMode"), "SLOW"),
            "AGC was not retried after explicitly selecting the receiver again.");
        var dnfReads = 0;
        type.GetField("_readDigitalNotchEnabled", PrivateInstance)!.SetValue(model, (Func<int, bool>)(_ =>
        {
            Interlocked.Increment(ref dnfReads);
            throw new CatSettingUnavailableException("BC1;");
        }));
        statusBeforeUnavailable = model.StatusMessage;
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 2, CancellationToken.None })!).ConfigureAwait(false);
        Assert(dnfReads == 1 && Value(Snapshot(), "DnfEnabled") is null
            && model.StatusMessage == statusBeforeUnavailable,
            "Unavailable DNF did not stay unknown without raising an error.");
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 2, CancellationToken.None })!).ConfigureAwait(false);
        Assert(dnfReads == 1, "Unavailable DNF was polled repeatedly.");
        ((long[,])type.GetField("_dspRetryAfter", PrivateInstance)!.GetValue(model)!)[1, 0] = 0;
        type.GetField("_readDigitalNotchEnabled", PrivateInstance)!.SetValue(model, (Func<int, bool>)(vfo => dnf[vfo]));
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 2, CancellationToken.None })!).ConfigureAwait(false);
        Assert(Equals(Value(Snapshot(), "DnfEnabled"), false), "DNF did not recover after the retry delay.");
        type.GetField("_readDigitalNotchEnabled", PrivateInstance)!.SetValue(model, (Func<int, bool>)(_ =>
            throw new CatSettingUnavailableException("BC1;")));
        var previousWrites = writes.Count;
        var unavailableBeforeWrite = await Task.Run(() =>
            type.GetMethod("StartToggleDnfFromApi", PrivateInstance)!.Invoke(model, null)!).ConfigureAwait(false);
        var beforeWriteCompletion = (Task)unavailableBeforeWrite.GetType().GetProperty("Completion")!
            .GetValue(unavailableBeforeWrite)!;
        await beforeWriteCompletion.ConfigureAwait(false);
        var beforeWriteOutcome = beforeWriteCompletion.GetType().GetProperty("Result")!.GetValue(beforeWriteCompletion)!;
        Assert(Equals(Value(beforeWriteOutcome, "ErrorCode"), "function_unavailable")
            && writes.Count == previousWrites && Value(Snapshot(), "DnfEnabled") is null
            && model.StatusMessage == statusBeforeUnavailable,
            "Unavailable DNF before a toggle emitted a SET or raised a status error.");
        ((long[,])type.GetField("_dspRetryAfter", PrivateInstance)!.GetValue(model)!)[1, 0] = 0;
        type.GetField("_readDigitalNotchEnabled", PrivateInstance)!.SetValue(model, (Func<int, bool>)(vfo => dnf[vfo]));
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 2, CancellationToken.None })!).ConfigureAwait(false);
        var readbackCount = 0;
        type.GetField("_readDigitalNotchEnabled", PrivateInstance)!.SetValue(model, (Func<int, bool>)(vfo =>
        {
            if (Interlocked.Increment(ref readbackCount) == 1) return dnf[vfo];
            throw new CatSettingUnavailableException("BC1;");
        }));
        var unavailableCommand = await Task.Run(() =>
            type.GetMethod("StartToggleDnfFromApi", PrivateInstance)!.Invoke(model, null)!).ConfigureAwait(false);
        var unavailableCompletion = (Task)unavailableCommand.GetType().GetProperty("Completion")!
            .GetValue(unavailableCommand)!;
        await unavailableCompletion.ConfigureAwait(false);
        var unavailableOutcome = unavailableCompletion.GetType().GetProperty("Result")!.GetValue(unavailableCompletion)!;
        Assert(Equals(Value(unavailableOutcome, "ErrorCode"), "function_unavailable")
            && ((string)Value(unavailableOutcome, "ErrorMessage")!).Contains("could not be confirmed")
            && Value(Snapshot(), "DnfEnabled") is null && model.StatusMessage == statusBeforeUnavailable,
            "Unavailable DNF readback did not report an unconfirmed change without a status error.");
        type.GetField("_readAgcMode", PrivateInstance)!.SetValue(model, (Func<int, int>)(_ =>
            throw new IOException("AGC transport failed")));
        await Task.Run(async () => await (Task)refresh.Invoke(model,
            new object[] { 2, CancellationToken.None })!).ConfigureAwait(false);
        Assert(model.StatusMessage.Contains("AGC transport failed", StringComparison.Ordinal),
            "A genuine CAT transport error was incorrectly treated as an unavailable setting.");
        Console.WriteLine("DNF and AGC synchronization and encoder checks passed.");
    }
    finally
    {
        cancellation.Cancel();
        model.Dispose();
    }
    return;
}

if (args.Contains("--filter-timing-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    using var cancellation = new CancellationTokenSource();
    var frames = new ConcurrentQueue<(string Name, long Time)>();
    var positionWritten = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    var stateField = type.GetField("_mainFilterState", PrivateInstance)!;
    var running = type.GetField("_receiverFilterAdjustmentRunning", PrivateInstance)!;
    var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
    void Record(string frame)
    {
        frames.Enqueue((frame, Stopwatch.GetTimestamp()));
        if (frame.EndsWith("-position", StringComparison.Ordinal))
            positionWritten.TrySetResult(true);
    }

    async Task WaitIdle()
    {
        for (var i = 0; i < 400 && (bool)running.GetValue(model)!; i++)
            await Task.Delay(10).ConfigureAwait(false);
        Assert(!(bool)running.GetValue(model)!, "Filter adjustment did not finish.");
    }

    async Task CheckActivation(Task completion, string filter)
    {
        await positionWritten.Task.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        Assert(gate.CurrentCount == 0 && frames.Count == 1,
            $"{filter} did not hold the CAT gate after writing its position.");
        var runCat = type.GetMethods(PrivateInstance)
            .Single(method => method.Name == "RunCatAsync" && !method.IsGenericMethod);
        var competingCommand = Task.Run(async () => await (Task)runCat.Invoke(model,
            new object[] { (Action)(() => Record("other")), CancellationToken.None, "filter-timing-test" })!);
        await completion.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        await competingCommand.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        var sent = frames.ToArray();
        Assert(sent.Length == 3 && sent[0].Name == filter + "-position" && sent[1].Name == filter + "-on"
            && sent[2].Name == "other"
            && Stopwatch.GetElapsedTime(sent[0].Time, sent[1].Time) >= TimeSpan.FromMilliseconds(50),
            $"{filter} activation did not wait at least 50 ms between position and ON: "
            + string.Join(", ", sent.Select(frame => $"{frame.Name}@{frame.Time}"))
            + (sent.Length >= 2 ? $", elapsed {Stopwatch.GetElapsedTime(sent[0].Time, sent[1].Time).TotalMilliseconds:F3} ms" : ""));
    }

    try
    {
        type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, cancellation);
        type.GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, '2');
        model.IsConnected = true;
        model.TransmitVfo = 0;
        type.GetField("_setManualNotchFrequency", PrivateInstance)!.SetValue(model,
            new Action<int, int>((_, _) => Record("notch-position")));
        type.GetField("_setManualNotchEnabled", PrivateInstance)!.SetValue(model,
            new Action<int, bool>((_, enabled) => Record(enabled ? "notch-on" : "notch-off")));
        type.GetField("_setContourFrequency", PrivateInstance)!.SetValue(model,
            new Action<int, int>((_, _) => Record("contour-position")));
        type.GetField("_setContourEnabled", PrivateInstance)!.SetValue(model,
            new Action<int, bool>((_, enabled) => Record(enabled ? "contour-on" : "contour-off")));
        var activate = type.GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
        var adjust = type.GetMethod("TryHandleEncoderOverride", PrivateInstance)!;

        foreach (var filter in new[] { "notch", "contour" })
        {
            foreach (var toggle in new[] { false, true })
            {
                stateField.SetValue(model, new ReceiverFilterCatState(1, 0, false, 1950, false, 2450));
                frames.Clear();
                positionWritten = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                Task completion;
                if (toggle)
                {
                    var method = type.GetMethod(filter == "notch" ? "StartToggleNotchFromApi" : "StartToggleContourFromApi", PrivateInstance)!;
                    var start = await Task.Run(() => method.Invoke(model, null)!).ConfigureAwait(false);
                    completion = (Task)start.GetType().GetProperty("Completion")!.GetValue(start)!;
                }
                else
                {
                    var start = activate.Invoke(model, new object[] { "filter." + filter })!;
                    Assert((bool)start.GetType().GetProperty("Success")!.GetValue(start)!, "Filter override unavailable.");
                    await Task.Run(() => adjust.Invoke(model, new object[] { 1 })).ConfigureAwait(false);
                    completion = WaitIdle();
                }
                await CheckActivation(completion, filter).ConfigureAwait(false);

                if (!toggle)
                {
                    frames.Clear();
                    await Task.Run(() => adjust.Invoke(model, new object[] { 1 })).ConfigureAwait(false);
                    await WaitIdle().ConfigureAwait(false);
                    Assert(frames.Select(frame => frame.Name).SequenceEqual(new[] { filter + "-position" }),
                        $"{filter} active adjustment sent a state command.");
                    frames.Clear();
                    await Task.Run(() => adjust.Invoke(model, new object[] { -2 })).ConfigureAwait(false);
                    await WaitIdle().ConfigureAwait(false);
                    Assert(frames.Select(frame => frame.Name).SequenceEqual(new[] { filter + "-off" }),
                        $"{filter} OFF sent a position command.");
                }
            }
        }

        stateField.SetValue(model, new ReceiverFilterCatState(1, 0, false, 1950, false, 2450));
        frames.Clear();
        positionWritten = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var toggleNotch = type.GetMethod("StartToggleNotchFromApi", PrivateInstance)!;
        var cancelledStart = await Task.Run(() => toggleNotch.Invoke(model, null)!).ConfigureAwait(false);
        var cancelledCompletion = (Task)cancelledStart.GetType().GetProperty("Completion")!.GetValue(cancelledStart)!;
        await positionWritten.Task.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        cancellation.Cancel();
        await cancelledCompletion.WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
        var cancelledOutcome = cancelledCompletion.GetType().GetProperty("Result")!.GetValue(cancelledCompletion)!;
        Assert(!(bool)cancelledOutcome.GetType().GetProperty("Success")!.GetValue(cancelledOutcome)!
            && frames.Select(frame => frame.Name).SequenceEqual(new[] { "notch-position" })
            && gate.CurrentCount == 1, "Cancellation during the delay sent ON or retained the CAT gate.");
    }
    finally
    {
        cancellation.Cancel();
        model.Dispose();
    }
    Console.WriteLine("Filter CAT activation timing checks passed.");
    return;
}

if (args.Contains("--filter-toggle-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var spectrumType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.SpectrumControl")!;
    var createContourGeometry = spectrumType.GetMethod("CreateContourGeometry", BindingFlags.Static | BindingFlags.NonPublic)!;
    var contourGeometry = (StreamGeometry)createContourGeometry.Invoke(null,
        new object?[] { 500d, 800d, 10d, 210d, null })!;
    var narrowContourGeometry = (StreamGeometry)createContourGeometry.Invoke(null,
        new object?[] { 500d, 800d, 10d, 210d, 1 })!;
    var wideContourGeometry = (StreamGeometry)createContourGeometry.Invoke(null,
        new object?[] { 500d, 800d, 10d, 210d, 11 })!;
    Assert(contourGeometry.Bounds.Width < 800 * 0.24
        && contourGeometry.Bounds.Height > 200 * 0.60
        && narrowContourGeometry.Bounds.Width < contourGeometry.Bounds.Width
        && wideContourGeometry.Bounds.Width > contourGeometry.Bounds.Width
        && wideContourGeometry.Bounds.Width < 800 * 0.24,
        "The CONTOUR OSD shape is not bell-shaped, vertically pronounced, or responsive to its width code.");
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var cancellation = new CancellationTokenSource();
    var commands = new List<string>();
    var osdContents = new List<object>();
    var filterStateField = type.GetField("_mainFilterState", PrivateInstance)!;
    var apiFilterState = type.GetMethod("GetRadioApiFilterState", PrivateInstance)!;
    var startNotch = type.GetMethod("StartToggleNotchFromApi", PrivateInstance)!;
    var startContour = type.GetMethod("StartToggleContourFromApi", PrivateInstance)!;
    var applyAutoInformation = type.GetMethod("ApplyAutoInformation", PrivateInstance)!;
    var setOverride = type.GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
    try
    {
        type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, cancellation);
        type.GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, '2');
        model.IsConnected = true;
        model.TransmitVfo = 0;
        filterStateField.SetValue(model,
            new ReceiverFilterCatState(1, 0, false, 1950, false, 2450, -15m, 7));
        type.GetField("_setManualNotchFrequency", PrivateInstance)!.SetValue(model,
            new Action<int, int>((vfo, hz) => commands.Add($"notch-position:{vfo}:{hz}")));
        type.GetField("_setManualNotchEnabled", PrivateInstance)!.SetValue(model,
            new Action<int, bool>((vfo, enabled) => commands.Add($"notch-enabled:{vfo}:{enabled}")));
        type.GetField("_setContourFrequency", PrivateInstance)!.SetValue(model,
            new Action<int, int>((vfo, hz) => commands.Add($"contour-position:{vfo}:{hz}")));
        type.GetField("_setContourEnabled", PrivateInstance)!.SetValue(model,
            new Action<int, bool>((vfo, enabled) => commands.Add($"contour-enabled:{vfo}:{enabled}")));
        var osdEvent = type.GetEvent("EncoderFunctionUsed", PrivateInstance)!;
        var osdDelegateType = osdEvent.EventHandlerType!;
        var osdArgument = Expression.Parameter(osdDelegateType.GetMethod("Invoke")!.GetParameters()[0].ParameterType);
        var addOsd = Expression.Call(Expression.Constant(osdContents),
            typeof(List<object>).GetMethod(nameof(List<object>.Add))!,
            Expression.Convert(osdArgument, typeof(object)));
        osdEvent.GetAddMethod(true)!.Invoke(model,
            new object[] { Expression.Lambda(osdDelegateType, addOsd, osdArgument).Compile() });

        object GetFilterApiState() => apiFilterState.Invoke(model, null)!;
        int? GetFilterIntState(int item)
        {
            var state = GetFilterApiState();
            return (int?)state.GetType().GetField($"Item{item}")!.GetValue(state);
        }
        bool? GetFilterBoolState(int item)
        {
            var state = GetFilterApiState();
            return (bool?)state.GetType().GetField($"Item{item}")!.GetValue(state);
        }
        decimal? GetFilterDecimalState(int item)
        {
            var state = GetFilterApiState();
            return (decimal?)state.GetType().GetField($"Item{item}")!.GetValue(state);
        }

        async Task Toggle(MethodInfo method)
        {
            var start = method.Invoke(model, null)!;
            var startType = start.GetType();
            Assert((bool)startType.GetProperty("Accepted")!.GetValue(start)!
                && startType.GetProperty("Completion")!.GetValue(start) is Task,
                "A filter toggle was not accepted.");
            var completion = (Task)startType.GetProperty("Completion")!.GetValue(start)!;
            await completion;
            var outcome = completion.GetType().GetProperty("Result")!.GetValue(completion)!;
            Assert((bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!,
                $"A filter toggle failed: {outcome.GetType().GetProperty("ErrorMessage")!.GetValue(outcome)}");
        }

        await Task.Run(() => Toggle(startNotch)).ConfigureAwait(false);
        Assert(commands.SequenceEqual(new[] { "notch-position:0:1950", "notch-enabled:0:True" }),
            "NOTCH ON did not restore its last position before enabling.");
        Assert(GetFilterIntState(3) == 1950 && GetFilterBoolState(4) == true,
            "NOTCH ON was not reflected in the radio API model.");

        commands.Clear();
        await Task.Run(() => Toggle(startNotch)).ConfigureAwait(false);
        Assert(commands.SequenceEqual(new[] { "notch-enabled:0:False" }),
            "NOTCH OFF changed its retained position or sent an unnecessary position command.");
        Assert(GetFilterIntState(3) == 0 && GetFilterBoolState(4) == false
            && ((ReceiverFilterCatState)filterStateField.GetValue(model)!).NotchHz == 1950,
            "NOTCH OFF did not expose logical zero while retaining its working position.");

        commands.Clear();
        await Task.Run(() => Toggle(startContour)).ConfigureAwait(false);
        Assert(commands.SequenceEqual(new[] { "contour-position:0:2450", "contour-enabled:0:True" }),
            "CONTOUR ON did not restore its last position before enabling.");
        var filters = (ReceiverFilterCatState)filterStateField.GetValue(model)!;
        Assert(GetFilterIntState(5) == 2450 && GetFilterBoolState(6) == true
            && GetFilterDecimalState(7) == -15m
            && filters.ContourLevelDb == -15m && filters.ContourWidthCode == 7,
            "CONTOUR toggle lost its position or changed the independent level/width.");

        Assert(osdContents.Count == 0 && type.GetField("_encoderOverrideFunction", PrivateInstance)!.GetValue(model) is null,
            "A quick toggle opened an encoder OSD or activated an override.");
        var activation = setOverride.Invoke(model, new object[] { "filter.notch" })!;
        Assert((bool)activation.GetType().GetProperty("Success")!.GetValue(activation)!,
            "The NOTCH Encoder Override could not be activated after toggling.");
        var beforeExternalChange = osdContents.Count;
        type.GetField("_receiverFilterAutoInfoGuard", PrivateInstance)!.SetValue(model, null);
        type.GetField("_receiverFilterAutoInfoGuardUntil", PrivateInstance)!.SetValue(model, 0L);
        applyAutoInformation.Invoke(model, new object[] { "BP00001" });
        applyAutoInformation.Invoke(model, new object[] { "BP01165" });
        applyAutoInformation.Invoke(model, new object[] { "CO000001" });
        applyAutoInformation.Invoke(model, new object[] { "CO012350" });
        Assert(GetFilterIntState(3) == 1650 && GetFilterBoolState(4) == true
            && GetFilterIntState(5) == 2350 && GetFilterBoolState(6) == true,
            "Direct radio filter reports did not update API state values.");
        Assert(osdContents.Count == beforeExternalChange + 4
            && osdContents.Skip(beforeExternalChange).All(content =>
                (bool)content.GetType().GetProperty("IsFilterOverride")!.GetValue(content)!
                && (string?)content.GetType().GetProperty("ActiveFilterParameter")!.GetValue(content) == "filter.notch"),
            "Radio-reported filter changes did not refresh the existing OSD in place.");

        type.GetField("_encoderOverrideFunction", PrivateInstance)!.SetValue(model, null);
        type.GetField("_encoderOsdEnabled", PrivateInstance)!.SetValue(model, true);
        type.GetField("_tuningSpectrumEnabled", PrivateInstance)!.SetValue(model, true);
        type.GetField("_encoderOsdSequence", PrivateInstance)!.SetValue(model, 77L);
        var refreshFilterOsd = type.GetMethod("RefreshFilterOverrideOsd", PrivateInstance)!;
        var beforeTuningRefresh = osdContents.Count;
        refreshFilterOsd.Invoke(model, null);
        var tuningRefresh = osdContents.Last();
        var tuningFilters = tuningRefresh.GetType().GetProperty("Filters")!.GetValue(tuningRefresh)!;
        Assert(osdContents.Count == beforeTuningRefresh + 1
            && (bool)tuningRefresh.GetType().GetProperty("RefreshOnly")!.GetValue(tuningRefresh)!
            && (bool)tuningRefresh.GetType().GetProperty("IsTuning")!.GetValue(tuningRefresh)!
            && (long)tuningRefresh.GetType().GetProperty("Sequence")!.GetValue(tuningRefresh)! == 77L
            && (bool)tuningFilters.GetType().GetProperty("ContourEnabled")!.GetValue(tuningFilters)!
            && (int?)tuningFilters.GetType().GetProperty("ContourHz")!.GetValue(tuningFilters) == 2350,
            "A visible tuning OSD did not receive an in-place filter-state refresh.");
        cancellation.Cancel();
    }
    finally
    {
        model.Dispose();
        cancellation.Dispose();
    }
    Console.WriteLine("NOTCH/CONTOUR toggle and synchronization checks passed.");
    return;
}

if (args.Contains("--cat-polling-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var cancellation = new CancellationTokenSource();
    var operationsCancellation = type.GetProperty("_catOperationsCancellation", PrivateInstance)!;
    var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
    var tryRun = type.GetMethod("TryRunCatAsync", PrivateInstance)!;
    var writes = 0;
    try
    {
        operationsCancellation.SetValue(model, cancellation);
        Assert(gate.Wait(0), "The test could not reserve the CAT operation gate.");
        var skipped = (Task<bool>)Task.Run(() => tryRun.Invoke(model, new object[]
            { new Action(() => Interlocked.Increment(ref writes)), CancellationToken.None, "poll-test" })).GetAwaiter().GetResult()!;
        Assert(!skipped.GetAwaiter().GetResult() && writes == 0 && gate.CurrentCount == 0,
            "A background CAT poll waited behind an active command instead of being skipped.");
        gate.Release();

        var executed = (Task<bool>)Task.Run(() => tryRun.Invoke(model, new object[]
            { new Action(() => Interlocked.Increment(ref writes)), CancellationToken.None, "poll-test" })).GetAwaiter().GetResult()!;
        Assert(executed.GetAwaiter().GetResult() && writes == 1 && gate.CurrentCount == 1,
            "A skipped CAT poll could not execute once the operation gate became free.");

        var diagnostics = ((CatSerialConnection)type.GetField("_cat", PrivateInstance)!
            .GetValue(model)!).Diagnostics;
        using var callerCancellation = new CancellationTokenSource();
        callerCancellation.Cancel();
        var callerCancelled = (Task<bool>)Task.Run(() => tryRun.Invoke(model, new object[]
            { new Action(() => Interlocked.Increment(ref writes)), callerCancellation.Token, "caller-cancel-test" }))
            .GetAwaiter().GetResult()!;
        try { await callerCancelled; throw new InvalidOperationException("Caller cancellation was not propagated."); }
        catch (OperationCanceledException) { }
        var callerCancellationEvent = diagnostics.GetRecentEvents()
            .Last(entry => entry.Event == "operation.cancelled" && entry.Source == "caller-cancel-test");
        Assert(callerCancellationEvent.Reason?.Contains("Caller-provided cancellation token", StringComparison.Ordinal) == true,
            "Caller cancellation was not classified with its actual cause.");

        var runCat = type.GetMethods(PrivateInstance)
            .Single(method => method.Name == "RunCatAsync" && !method.IsGenericMethod
                && method.GetParameters()[0].ParameterType == typeof(Action));
        var runCallerCancelled = (Task)Task.Run(() => runCat.Invoke(model, new object[]
            { (Action)(() => Interlocked.Increment(ref writes)), callerCancellation.Token, "run-caller-cancel-test" }))
            .GetAwaiter().GetResult()!;
        try { await runCallerCancelled; throw new InvalidOperationException("RunCat caller cancellation was not propagated."); }
        catch (OperationCanceledException) { }
        var runCallerCancellationEvent = diagnostics.GetRecentEvents()
            .Last(entry => entry.Event == "operation.cancelled" && entry.Source == "run-caller-cancel-test");
        Assert(runCallerCancellationEvent.Reason?.Contains("Caller-provided cancellation token", StringComparison.Ordinal) == true,
            "RunCat caller cancellation was not classified with its actual cause.");

        cancellation.Cancel();
        var runConnectionCancelled = (Task)Task.Run(() => runCat.Invoke(model, new object[]
            { (Action)(() => Interlocked.Increment(ref writes)), CancellationToken.None, "run-connection-cancel-test" }))
            .GetAwaiter().GetResult()!;
        try { await runConnectionCancelled; throw new InvalidOperationException("RunCat connection cancellation was not propagated."); }
        catch (OperationCanceledException) { }
        var runConnectionCancellationEvent = diagnostics.GetRecentEvents()
            .Last(entry => entry.Event == "operation.cancelled" && entry.Source == "run-connection-cancel-test");
        Assert(runConnectionCancellationEvent.Reason?.Contains("CAT connection cancellation token", StringComparison.Ordinal) == true,
            "RunCat connection cancellation was not classified with its actual cause.");

        var connectionCancelled = (Task<bool>)Task.Run(() => tryRun.Invoke(model, new object[]
            { new Action(() => Interlocked.Increment(ref writes)), CancellationToken.None, "connection-cancel-test" }))
            .GetAwaiter().GetResult()!;
        try { await connectionCancelled; throw new InvalidOperationException("Connection cancellation was not propagated."); }
        catch (OperationCanceledException) { }
        var connectionCancellationEvent = diagnostics.GetRecentEvents()
            .Last(entry => entry.Event == "operation.cancelled" && entry.Source == "connection-cancel-test");
        Assert(connectionCancellationEvent.Reason?.Contains("CAT connection cancellation token", StringComparison.Ordinal) == true,
            "Connection cancellation was not classified with its actual cause.");
    }
    finally
    {
        cancellation.Cancel();
        model.Dispose();
    }
    Console.WriteLine("CAT polling priority checks passed.");
    return;
}

if (args.Contains("--settings-channel-baud-ui-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    typeof(MainViewModel).GetMethod("SetAvailableAudioChannels", PrivateInstance)!
        .Invoke(model, new object[] { 2 });
    var audio = new AudioSpectrumSettingsView { DataContext = model };
    var window = new Window { Width = 1000, Height = 750, Content = audio };
    try
    {
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var left = audio.FindControl<Button>("LeftChannelButton")!;
        var right = audio.FindControl<Button>("RightChannelButton")!;
        Color Background(Button button) =>
            ((ISolidColorBrush)button.GetVisualDescendants().OfType<ContentPresenter>()
                .First(presenter => presenter.Name == "PART_ContentPresenter").Background!).Color;
        void Click(Button button)
        {
            window.UpdateLayout();
            var point = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
            window.MouseDown(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(point, MouseButton.Left, RawInputModifiers.None);
            window.MouseMove(new Point(1, 1));
            Dispatcher.UIThread.RunJobs();
        }
        var selectedColor = Color.Parse("#007BC4");

        Assert(left.Classes.Contains("selected") && !right.Classes.Contains("selected")
            && Background(left) == selectedColor && Background(right) != selectedColor,
            "The left audio channel is not visibly selected by default.");
        Click(right);
        Assert(model.AudioChannel == 1 && right.Classes.Contains("selected") && !left.Classes.Contains("selected")
            && Background(right) == selectedColor && Background(left) != selectedColor,
            "Selecting the right audio channel did not update its visual state.");
        Click(left);
        Assert(model.AudioChannel == 0 && left.Classes.Contains("selected")
            && Background(left) == selectedColor && Background(right) != selectedColor,
            "Selecting the left audio channel did not restore its visual state.");
        model.AudioChannel = 1;
        typeof(MainViewModel).GetMethod("SetAvailableAudioChannels", PrivateInstance)!
            .Invoke(model, new object[] { 1 });
        Dispatcher.UIThread.RunJobs();
        Assert(!right.IsEffectivelyEnabled && right.Classes.Contains("selected")
            && Background(right) == selectedColor,
            "The selected channel is not indicated when channel selection is disabled.");

        var fpga = new FpgaSettingsView { DataContext = model };
        window.Content = fpga;
        Dispatcher.UIThread.RunJobs();
        var baud = fpga.FindControl<ComboBox>("CallsignBaudRateCombo")!;
        var spectrum = fpga.FindControl<CheckBox>("ExternalSpectrumEnabledCheckBox")!;
        Assert(!spectrum.IsEffectivelyEnabled && spectrum.IsChecked == false,
            "The FPGA spectrum checkbox did not preserve its disabled default at 115200 baud.");
        var language = LanguageService.IsEnglish ? 1 : 0;
        try
        {
            LanguageService.SetLanguage(0, savePreference: false);
            Dispatcher.UIThread.RunJobs();
            Assert(Equals(spectrum.Content, "Wyświetlaj widmo audio na LCD"), "The Polish FPGA spectrum label is incorrect.");
            LanguageService.SetLanguage(1, savePreference: false);
            Dispatcher.UIThread.RunJobs();
            Assert(Equals(spectrum.Content, "Show audio spectrum on LCD"), "The English FPGA spectrum label is incorrect.");
        }
        finally { LanguageService.SetLanguage(language, savePreference: false); }
        Assert(Equals(baud.SelectedItem, "115200")
            && baud.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "115200"),
            "The standard baud rate was not displayed unchanged.");
        baud.SelectedItem = "3000000";
        Dispatcher.UIThread.RunJobs();
        Assert(model.SelectedCallsignBaudRate == "3000000"
            && baud.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "3 Mbaud")
            && spectrum.IsEffectivelyEnabled,
            "The high baud rate label or underlying selected value is incorrect.");
        spectrum.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert(model.ExternalSpectrumEnabled, "The FPGA spectrum checkbox did not update its setting.");
        baud.SelectedItem = "115200";
        Dispatcher.UIThread.RunJobs();
        Assert(model.SelectedCallsignBaudRate == "115200"
            && baud.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "115200")
            && !spectrum.IsEffectivelyEnabled && spectrum.IsChecked == true,
            "Selecting the standard baud rate did not restore its label and value.");
        var osd = new OsdSettingsView { DataContext = model };
        window.Content = osd;
        Dispatcher.UIThread.RunJobs();
        Assert(osd.FindControl<CheckBox>("ExternalSpectrumEnabledCheckBox") is null
            && osd.GetVisualDescendants().OfType<CheckBox>().All(box =>
                !Equals(box.Content, "Wyświetlaj widmo audio na LCD")
                && !Equals(box.Content, "Show audio spectrum on LCD")),
            "The FPGA spectrum checkbox remained in the OSD settings.");

        var settings = new SettingsWindow(model);
        settings.AttachOwner(window);
        settings.Show();
        try
        {
            foreach (var languageIndex in new[] { 0, 1 })
            {
                LanguageService.SetLanguage(languageIndex, savePreference: false);
                typeof(SettingsWindow).GetMethod("SelectCategory", PrivateInstance)!
                    .Invoke(settings, new object[] { "Fpga" });
                Dispatcher.UIThread.RunJobs();
                settings.UpdateLayout();
                var scroll = settings.FindControl<ScrollViewer>("SettingsContentScrollViewer")!;
                Assert(scroll.VerticalScrollBarVisibility == ScrollBarVisibility.Auto
                    && scroll.Extent.Height > scroll.Viewport.Height,
                    $"The FPGA settings cannot scroll at the default window size: extent={scroll.Extent.Height}, viewport={scroll.Viewport.Height}, language={languageIndex}.");
                scroll.Offset = new Vector(0, scroll.Extent.Height - scroll.Viewport.Height);
                Dispatcher.UIThread.RunJobs();
                settings.UpdateLayout();
                Assert(scroll.Offset.Y > 0
                    && Math.Abs(scroll.Offset.Y - (scroll.Extent.Height - scroll.Viewport.Height)) < 1,
                    $"The end of the FPGA settings cannot be reached: offset={scroll.Offset.Y}, extent={scroll.Extent.Height}, viewport={scroll.Viewport.Height}, language={languageIndex}.");
            }
            settings.Height = settings.MinHeight;
            Dispatcher.UIThread.RunJobs();
            settings.UpdateLayout();
            var resizedScroll = settings.FindControl<ScrollViewer>("SettingsContentScrollViewer")!;
            Assert(resizedScroll.Extent.Height > resizedScroll.Viewport.Height,
                "The FPGA settings lost scrolling when the window was resized smaller.");
        }
        finally
        {
            LanguageService.SetLanguage(language, savePreference: false);
            settings.Close();
        }
    }
    finally
    {
        window.Close();
        model.Dispose();
    }
    Console.WriteLine("Settings channel and baud-rate UI checks passed.");
    return;
}

if (args.Contains("--callsign-baud-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var storeType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.CallsignSerialSettingsStore")!;
    var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"));
    var settingsPath = Path.Combine(directory, "display.json");
    object CreateStore() => Activator.CreateInstance(storeType, settingsPath)!;
    int ReadSavedBaud(object store)
    {
        var savedSettings = storeType.GetMethod("Load")!.Invoke(store, null)!;
        return (int)savedSettings.GetType().GetProperty("BaudRate")!.GetValue(savedSettings)!;
    }
    bool ReadSavedSpectrumEnabled(object store)
    {
        var savedSettings = storeType.GetMethod("Load")!.Invoke(store, null)!;
        return (bool)savedSettings.GetType().GetProperty("ExternalSpectrumEnabled")!.GetValue(savedSettings)!;
    }

    Directory.CreateDirectory(directory);
    try
    {
        var store = CreateStore();
        var model = CreateModelWithCallsignStore(store);
        Assert(model.CallsignSerialBaudRates.SequenceEqual(new[] { "115200", "3000000" })
            && model.SelectedCallsignBaudRate == "115200" && !model.CanEnableExternalSpectrum
            && !model.ExternalSpectrumEnabled && !ReadSavedSpectrumEnabled(store),
            "The display baud-rate choices or default are incorrect.");
        model.SelectedCallsignBaudRate = "3000000";
        Assert(ReadSavedBaud(store) == 3000000 && model.CanEnableExternalSpectrum,
            "The 3000000 baud setting was not saved or did not enable the spectrum option.");
        model.ExternalSpectrumEnabled = true;
        Assert(ReadSavedSpectrumEnabled(store), "External spectrum setting was not persisted.");
        model.SelectedCallsignBaudRate = "9600";
        Assert(model.SelectedCallsignBaudRate == "3000000" && model.HasCallsignSerialSettingsError,
            "An unsupported display baud rate was accepted without an error.");
        model.SelectedCallsignBaudRate = "115200";
        Assert(model.SelectedCallsignBaudRate == "115200" && !model.HasCallsignSerialSettingsError
            && ReadSavedBaud(store) == 115200 && !model.CanEnableExternalSpectrum
            && model.ExternalSpectrumEnabled,
            "The 115200 baud setting was not saved, did not disable the option, or cleared the user's preference.");
        model.SelectedCallsignBaudRate = "3000000";
        Assert(ReadSavedBaud(store) == 3000000, "The 3000000 baud setting was not saved.");
        model.Dispose();

        var restoredModel = CreateModelWithCallsignStore(CreateStore());
        Assert(restoredModel.SelectedCallsignBaudRate == "3000000",
            "The 3000000 baud setting was not restored.");
        restoredModel.SelectedCallsignBaudRate = "115200";
        Assert(ReadSavedBaud(CreateStore()) == 115200,
            "The 115200 baud setting was not saved from the restored 3000000 baud setting.");
        restoredModel.Dispose();
        var restoredDefaultModel = CreateModelWithCallsignStore(CreateStore());
        Assert(restoredDefaultModel.SelectedCallsignBaudRate == "115200",
            "The 115200 baud setting was not restored.");
        restoredDefaultModel.Dispose();

        foreach (var legacyBaudRate in new[] { 9600, 0 })
        {
            File.WriteAllText(settingsPath, $"{{\"PortName\":null,\"BaudRate\":{legacyBaudRate}}}");
            var legacyStore = CreateStore();
            var legacyModel = CreateModelWithCallsignStore(legacyStore);
            Assert(legacyModel.SelectedCallsignBaudRate == "115200" && ReadSavedBaud(legacyStore) == 115200
                && !legacyModel.ExternalSpectrumEnabled,
                $"Legacy display baud rate {legacyBaudRate} was not migrated safely.");
            legacyModel.Dispose();
        }
    }
    finally
    {
        if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
    }
    Console.WriteLine("Callsign display baud-rate checks passed.");
    return;
}

if (args.Contains("--pinned-ui-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var window = new MainWindow { Width = 1000, Height = 1010 };
    var model = CreateIsolatedModel();
    window.Show();
    window.DataContext = model;
    model.IsConnected = true;
    var selections = 0;
    var removals = 0;
    void Refresh()
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }
    void Click(Control control, MouseButton button = MouseButton.Left)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(point, button, RawInputModifiers.None);
        window.MouseUp(point, button, RawInputModifiers.None);
        Refresh();
    }
    Grid Tile(PinnedFrequencyViewModel pin) => window.GetVisualDescendants().OfType<Grid>()
        .Single(control => control.Classes.Contains("pinned-tile") && ReferenceEquals(control.DataContext, pin));
    try
    {
        foreach (var pins in new[] { model.MainPinnedFrequencies, model.SubPinnedFrequencies })
        {
            for (var count = 0; count <= 5; count++)
            {
                if (count > 0)
                    pins.Add(new PinnedFrequencyViewModel(145_500_000 + count * 1000, '2', "C4FM-DN",
                        () => selections++, item => { pins.Remove(item); removals++; }, count == 1 ? "SP1XYZ" : ""));
                Refresh();
                var tiles = pins.Select(Tile).ToArray();
                Assert(tiles.Length == count, "Pinned tile count is incorrect.");
                if (count == 0) continue;
                var parent = tiles[0].FindAncestorOfType<StackPanel>()!;
                var volume = window.FindControl<Border>(ReferenceEquals(pins, model.MainPinnedFrequencies) ? "MainVolumeTrack" : "SubVolumeTrack")!;
                var volumeX = volume.TranslatePoint(new Point(0, 0), window)!.Value.X;
                var positions = tiles.Select(tile => tile.TranslatePoint(new Point(0, 0), window)!.Value).ToArray();
                var frame = window.FindControl<Border>(ReferenceEquals(pins, model.MainPinnedFrequencies) ? "MainVfoFrame" : "SubVfoFrame")!;
                var pinButton = frame.GetVisualDescendants().OfType<Button>()
                    .Single(button => button.Classes.Contains("pin"));
                var pinPosition = pinButton.TranslatePoint(new Point(0, 0), window)!.Value;
                Assert(tiles.All(tile => tile.Bounds.Width == 70 && tile.Bounds.Height == 70)
                    && positions.All(position => Math.Abs(position.Y - positions[0].Y) < 0.1)
                    && Math.Abs(pinPosition.Y - positions[0].Y) < 0.1 && pinPosition.X + pinButton.Bounds.Width <= positions[0].X
                    && positions[^1].X + 70 <= volumeX
                    && parent.Bounds.Width >= count * 72,
                    "Pinned tiles did not fit in one row before the volume slider.");
                Assert(tiles.SelectMany(tile => tile.GetVisualDescendants().OfType<TextBlock>())
                    .Where(text => text.Text == "C4FM-DN" || text.Text?.StartsWith("145.") == true)
                    .All(text => text.DesiredSize.Width <= 68),
                    "A frequency or mode label does not fit inside its tile.");
            }
        }

        foreach (var pins in new[] { model.MainPinnedFrequencies, model.SubPinnedFrequencies })
        {
            var pin = pins[0];
            var selectionsBeforeEdit = selections;
            var tile = Tile(pin);
            var placeholder = Tile(pins[1]).GetVisualDescendants().OfType<TextBlock>()
                .Single(text => text.Classes.Contains("pinned-callsign-placeholder"));
            var language = LanguageService.IsEnglish;
            LanguageService.SetLanguage(1, savePreference: false);
            Refresh();
            Assert(placeholder.IsVisible && placeholder.Text == "+ Callsign", "English callsign placeholder was not shown.");
            LanguageService.SetLanguage(0, savePreference: false);
            Refresh();
            Assert(placeholder.Text == "+ Znak", "Polish callsign placeholder was not shown.");
            LanguageService.SetLanguage(language ? 1 : 0, savePreference: false);
            Refresh();
            typeof(MainViewModel).GetMethod("UpdatePinnedFrequencySelection", PrivateInstance)!
                .Invoke(model, new object[] { pins, pin.FrequencyHz, pin.ModeCode });
            Refresh();
            Assert(tile.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("pinned-frequency")).Classes.Contains("selected"),
                "The selected pinned frequency was not highlighted.");
            var display = window.FindControl<Button>(ReferenceEquals(pins, model.MainPinnedFrequencies) ? "MainCallSignDisplays" : "SubCallSignDisplays")!;
            var tilePoint = tile.TranslatePoint(new Point(0, 0), window)!.Value;
            var displayPoint = display.TranslatePoint(new Point(0, 0), window)!.Value;
            Assert(display.IsVisible && displayPoint.Y >= tilePoint.Y + tile.Bounds.Height,
                $"Callsign display overlaps the pinned row: tile bottom {tilePoint.Y + tile.Bounds.Height}, display top {displayPoint.Y}.");
            var editorButton = tile.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("pinned-callsign-edit"));
            var editor = tile.GetVisualDescendants().OfType<TextBox>().Single(box => box.Classes.Contains("pinned-frequency-callsign"));
            var originalPosition = tile.TranslatePoint(new Point(0, 0), window);
            Click(editorButton);
            Assert(editor.IsVisible && editor.IsFocused && editor.SelectionStart == 0 && editor.SelectionEnd == pin.CallSign.Length,
                "Editing did not focus and select the existing callsign.");
            window.KeyTextInput("k1abc");
            Refresh();
            Assert(pin.CallSign == "SP1XYZ" && selections == selectionsBeforeEdit,
                $"Editing changed the model early or selected a frequency: {pin.CallSign}, {selections}, {selectionsBeforeEdit}.");
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Refresh();
            Assert(!editor.IsVisible && pin.CallSign == "SP1XYZ", "Escape did not cancel callsign editing.");
            Click(editorButton);
            window.KeyTextInput("k1abc");
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Refresh();
            Assert(pin.CallSign == "K1ABC" && !editor.IsVisible && selections == selectionsBeforeEdit,
                "Enter did not commit the normalized callsign without selecting a frequency.");
            Click(editorButton);
            window.KeyTextInput("a$żb/9-ø");
            Refresh();
            Assert(editor.Text == "AB/9" && pin.CallSign == "K1ABC",
                "Invalid callsign characters were not rejected while editing.");
            Assert(window.FindControl<Border>("CallSignToast")!.IsVisible,
                "Invalid callsign input did not show the validation rules.");
            editor.CaretIndex = 1;
            window.KeyTextInput("$c");
            Refresh();
            Assert(editor.Text == "ACB/9" && editor.CaretIndex == 2,
                "Filtering callsign input moved the caret to the wrong position.");
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Refresh();
            Assert(pin.CallSign == "K1ABC", "Cancelling invalid callsign input changed the saved value.");
            Click(editorButton);
            window.KeyTextInput("ab1234567890cd/e");
            Refresh();
            Assert(editor.Text == "AB1234567890CD/E", "A valid 16-character callsign was not accepted.");
            editor.CaretIndex = 0;
            window.KeyTextInput("z");
            Refresh();
            Assert(editor.Text == "AB1234567890CD/E", "Input over the 16-character limit changed the callsign.");
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Refresh();
            Click(editorButton);
            window.Clipboard!.SetTextAsync("sp1!abc/9").GetAwaiter().GetResult();
            window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, null);
            Refresh();
            Assert(editor.Text == "SP1ABC/9", $"Pasted callsign was not filtered and normalized: {editor.Text}.");
            editor.Text = "ab!1234567890cd/ef";
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Refresh();
            Assert(pin.CallSign == "AB1234567890CD/E", "Commit did not enforce callsign rules before TextChanged.");
            Click(editorButton);
            editor.Text = "sp?9xyz/";
            tile.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("pinned-frequency")).Focus();
            Refresh();
            Assert(pin.CallSign == "SP9XYZ/", "Losing focus did not validate the callsign.");
            Click(editorButton);
            window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
            tile.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("pinned-frequency")).Focus();
            Refresh();
            Assert(pin.CallSign == "" && !editor.IsVisible && selections == selectionsBeforeEdit,
                "Losing focus did not commit an empty callsign.");
            Assert(tile.TranslatePoint(new Point(0, 0), window) == originalPosition && tile.Bounds.Size == new Size(70, 70),
                "Editing changed tile layout.");
            var selectButton = tile.GetVisualDescendants().OfType<Button>().Single(button => button.Classes.Contains("pinned-frequency"));
            var top = selectButton.TranslatePoint(new Point(35, 20), window)!.Value;
            window.MouseDown(top, MouseButton.Left, RawInputModifiers.None);
            window.MouseUp(top, MouseButton.Left, RawInputModifiers.None);
            Refresh();
            Click(editorButton, MouseButton.Right);
        }
        Assert(selections == 2 && removals == 2, "Selecting or right-click removal failed.");
        var meters = window.GetVisualDescendants().OfType<ToggleButton>().Where(button => button.Classes.Contains("meter")).ToArray();
        Assert(meters.Length == 12 && meters.All(meter => meter.Bounds.Height == 32), "Meter buttons have an incorrect height.");
        model.MainMeters[0].IsSelected = true;
        model.SubMeters[1].IsSelected = true;
        Refresh();
        Assert(meters.Single(button => ReferenceEquals(button.DataContext, model.MainMeters[0])).IsChecked == true
            && meters.Single(button => ReferenceEquals(button.DataContext, model.SubMeters[1])).IsChecked == true,
            "Meter selection bindings did not update in both panels.");

        model.IsConnected = false;
        foreach (var prefix in new[] { "main", "sub" })
        {
            typeof(MainViewModel).GetField("_" + prefix + "FrequencyHz", PrivateInstance)!.SetValue(model, 7_100_000);
            typeof(MainViewModel).GetField("_" + prefix + "ModeCode", PrivateInstance)!.SetValue(model, '2');
        }
        model.IsConnected = true;
        Refresh();
        foreach (var pair in new[] { (model.MainPinnedFrequencies, "MainVfoFrame"), (model.SubPinnedFrequencies, "SubVfoFrame") })
        {
            var pinButton = window.FindControl<Border>(pair.Item2)!.GetVisualDescendants().OfType<Button>()
                .Single(button => button.Classes.Contains("pin"));
            Click(pinButton);
            Refresh();
            var newPin = pair.Item1[0];
            var editor = Tile(newPin).GetVisualDescendants().OfType<TextBox>().Single(box => box.Classes.Contains("pinned-frequency-callsign"));
            Assert(pair.Item1.Count == 5 && newPin.FrequencyHz == 7_100_000 && editor.IsVisible && editor.IsFocused,
                "Adding a pinned frequency did not open its callsign editor.");
            window.KeyTextInput("n0call");
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Refresh();
            Assert(newPin.CallSign == "N0CALL", "New pinned frequency callsign was not saved.");
            var oldest = pair.Item1[^1];
            var prefix = pair.Item2 == "MainVfoFrame" ? "main" : "sub";
            typeof(MainViewModel).GetField("_" + prefix + "FrequencyHz", PrivateInstance)!.SetValue(model, 7_200_000);
            Click(pinButton);
            Refresh();
            Assert(pair.Item1.Count == 5 && pair.Item1[0].FrequencyHz == 7_200_000 && !pair.Item1.Contains(oldest),
                "Adding at the limit did not replace the oldest pin.");
        }
        Console.WriteLine("Pinned frequency UI checks passed.");
    }
    finally
    {
        model.IsConnected = false;
        model.Dispose();
        window.Close();
    }
    return;
}

if (args.Contains("--encoder-osd-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var assembly = typeof(MainViewModel).Assembly;
    var settingsPath = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "encoder.json");
    var storeType = assembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!;
    var store = Activator.CreateInstance(storeType, settingsPath)!;
    var model = CreateModelWithStores(null, store);
    var input = typeof(MainViewModel).GetMethod("OnEncoderInput", PrivateInstance)!;
    var overrideField = typeof(MainViewModel).GetField("_encoderOverrideFunction", PrivateInstance)!;
    var mainFrequencyField = typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!;
    var usedEvent = typeof(MainViewModel).GetEvent("EncoderFunctionUsed", PrivateInstance)!;
    var functionChangedEvent = typeof(MainViewModel).GetEvent("EncoderFunctionChanged", PrivateInstance)!;
    var names = new List<string>();
    var changedFunctionNames = new List<string>();
    var values = new List<string>();
    var units = new List<string>();
    var refreshOnlyContent = new List<bool>();
    var tuningContent = new List<bool>();
    var tuningLockedContent = new List<bool>();
    var filterOverrideContent = new List<bool>();
    var activeFilterParameters = new List<string?>();
    var filterOverrideEnded = new List<bool>();
    Action<object> capture = content =>
    {
        names.Add((string)content.GetType().GetProperty("FunctionName")!.GetValue(content)!);
        var value = content.GetType().GetProperty("Value")!.GetValue(content)!;
        values.Add((string)value.GetType().GetProperty("Text")!.GetValue(value)!);
        units.Add((string)value.GetType().GetProperty("Unit")!.GetValue(value)!);
        refreshOnlyContent.Add((bool)content.GetType().GetProperty("RefreshOnly")!.GetValue(content)!);
        tuningContent.Add((bool)content.GetType().GetProperty("IsTuning")!.GetValue(content)!);
        tuningLockedContent.Add((bool)content.GetType().GetProperty("IsTuningLocked")!.GetValue(content)!);
        filterOverrideContent.Add((bool)content.GetType().GetProperty("IsFilterOverride")!.GetValue(content)!);
        activeFilterParameters.Add((string?)content.GetType().GetProperty("ActiveFilterParameter")!.GetValue(content));
        filterOverrideEnded.Add((bool)content.GetType().GetProperty("FilterOverrideEnded")!.GetValue(content)!);
    };
    var listener = Delegate.CreateDelegate(usedEvent.EventHandlerType!, capture.Target, capture.Method);
    usedEvent.GetAddMethod(true)!.Invoke(model, new object[] { listener });
    Action<string, bool, long> captureFunction = (name, _, _) => changedFunctionNames.Add(name);
    functionChangedEvent.GetAddMethod(true)!.Invoke(model, new object[] { captureFunction });
    var language = LanguageService.IsEnglish ? 1 : 0;
    void Turn(bool alt = false, bool control = false, bool shift = false, bool other = false) =>
        input.Invoke(model, new object[] { 100, alt, control, shift, other, false });
    int FullOsdCount() => refreshOnlyContent.Count(refreshOnly => !refreshOnly);
    try
    {
        LanguageService.SetLanguage(1, savePreference: false);
        Assert(model.EncoderOsdEnabled, "OSD should default to enabled.");
        Turn();
        Turn(control: true, alt: true);
        Turn(shift: true, alt: true);
        Assert(names.SequenceEqual(new[] { "Tuning", "Fine tuning", "MAIN volume" }),
            "OSD did not use the action resolved from the encoder modifiers.");
        Assert(values[0] == "—" && values[1] == "—" && units[1] == string.Empty,
            "OSD did not safely handle an unavailable tuning frequency.");
        model.TransmitVfo = 0;
        mainFrequencyField.SetValue(model, 14074000);
        Turn();
        Assert(values[^1] == "14.074 000", "OSD did not use the active VFO frequency.");
        Turn(control: true, alt: true);
        Assert(names[^1] == "Fine tuning" && values[^1] == "14.074 000" && units[^1] == "MHz",
            "Fine tuning did not show the current MAIN frequency.");
        typeof(MainViewModel).GetProperty("_subFrequencyHz", PrivateInstance)!.SetValue(model, 145500000);
        model.TransmitVfo = 1;
        Turn(control: true, alt: true);
        Assert(values[^1] == "145.500 000" && units[^1] == "MHz",
            "Fine tuning did not show the current SUB frequency.");
        model.TransmitVfo = 0;
        overrideField.SetValue(model, "proc.level");
        Turn();
        Turn(control: true);
        Assert(names[^2] == "PROC level" && names[^1] == "Slow tuning",
            "OSD did not follow override precedence or the PROC function.");
        model.MainRfGainLevel = 153;
        overrideField.SetValue(model, "main.rfGain");
        Turn();
        overrideField.SetValue(model, "pinnedFrequency.select");
        Turn();
        Assert(names[^2] == "RF gain MAIN" && names[^1] == "Pinned frequencies",
            "OSD did not update after an override changed.");
        Assert(values[^2] == "60" && values[^1] == "—",
            "OSD did not format receiver levels or unknown pinned values safely.");
        overrideField.SetValue(model, null);
        model.IsConnected = true;
        model.TransmitVfo = 0;
        model.MicrophoneGainLevel = 42;
        var encoderActionType = typeof(MainViewModel).GetNestedType("EncoderAction", BindingFlags.NonPublic)!;
        var createContent = typeof(MainViewModel).GetMethod("CreateEncoderOsdContent", PrivateInstance)!;
        var microphoneGainContent = createContent.Invoke(model, new object?[]
        {
            Enum.Parse(encoderActionType, "Normal"), "mic.gain", 0, null, 999L, false
        })!;
        var microphoneGainValue = microphoneGainContent.GetType().GetProperty("Value")!.GetValue(microphoneGainContent)!;
        Assert((string)microphoneGainContent.GetType().GetProperty("FunctionName")!.GetValue(microphoneGainContent)! == "MIC GAIN"
            && (string)microphoneGainValue.GetType().GetProperty("Text")!.GetValue(microphoneGainValue)! == "42"
            && (string)microphoneGainValue.GetType().GetProperty("Unit")!.GetValue(microphoneGainValue)! == "%",
            "MIC GAIN OSD did not show the raw 0-100 value as a percentage.");
        var activate = typeof(MainViewModel).GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
        var outcome = activate.Invoke(model, new object[] { "pinnedFrequency.select" })!;
        Assert((bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!, "API override activation failed.");
        Turn();
        Assert(names[^1] == "Pinned frequencies", "The API override was not reflected in the OSD.");
        var microphoneGainOutcome = activate.Invoke(model, new object[] { "mic.gain" })!;
        Assert((bool)microphoneGainOutcome.GetType().GetProperty("Success")!.GetValue(microphoneGainOutcome)!,
            "MIC GAIN API override activation failed.");
        var applyAutoInformation = typeof(MainViewModel).GetMethod("ApplyAutoInformation", PrivateInstance)!;
        applyAutoInformation.Invoke(model, new object[] { "MG059" });
        Assert(model.MicrophoneGainLevel == 59,
            $"A radio MIC GAIN Auto Information frame did not update the model: {model.MicrophoneGainLevel}.");
        Assert(names[^1] == "MIC GAIN" && values[^1] == "59" && units[^1] == "%",
            $"A radio MIC GAIN Auto Information frame did not update the active OSD value: {names[^1]} / {values[^1]} / {units[^1]}.");
        var shortcutRequest = typeof(MainViewModel).GetMethod("RequestTuningOsd", PrivateInstance)!;
        var frequencyBeforeShortcut = mainFrequencyField.GetValue(model);
        var overrideBeforeShortcut = overrideField.GetValue(model);
        var countBeforeShortcut = names.Count;
        shortcutRequest.Invoke(model, null);
        Assert(names.Count == countBeforeShortcut + 1 && names[^1] == "Tuning" && tuningContent[^1]
            && values[^1] == "14.074 000" && Equals(mainFrequencyField.GetValue(model), frequencyBeforeShortcut)
            && Equals(overrideField.GetValue(model), overrideBeforeShortcut),
            "The tuning OSD shortcut did not show current tuning state without changing the radio or override.");

        typeof(MainViewModel).GetMethod("ClearEncoderOverrideFromApi", PrivateInstance)!.Invoke(model, null);
        var updateDial = typeof(MainViewModel).GetMethod("UpdateEncoderDial", PrivateInstance)!;
        var modifierType = assembly.GetType("FTX1Control.Services.EncoderModifiers")!;
        var frequencyEventCount = FullOsdCount();
        applyAutoInformation.Invoke(model, new object[] { "FA014075000" });
        Assert(FullOsdCount() == frequencyEventCount + 1 && names[^1] == "Tuning" && tuningContent[^1]
            && values[^1] == "14.075 000",
            "A real active-VFO frequency change did not publish the standard tuning OSD.");
        frequencyEventCount = FullOsdCount();
        applyAutoInformation.Invoke(model, new object[] { "FA014075000" });
        Assert(FullOsdCount() == frequencyEventCount,
            "A repeated identical frequency published another tuning OSD update.");
        applyAutoInformation.Invoke(model, new object[] { "FB145501000" });
        Assert(FullOsdCount() == frequencyEventCount,
            "A non-active VFO frequency change published a tuning OSD update.");

        Turn(alt: true);
        Assert(names[^1] == "Fast tuning",
            "The fast-tuning encoder label was not active before its radio confirmation.");
        frequencyEventCount = FullOsdCount();
        mainFrequencyField.SetValue(model, null);
        applyAutoInformation.Invoke(model, new object[] { "FA014080000" });
        Assert(FullOsdCount() == frequencyEventCount,
            "The initial frequency read after connection displayed the tuning OSD.");
        var frequencyChangeType = typeof(MainViewModel).GetNestedType("FrequencyChange", PrivateInstance)!;
        var commandOriginType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Models.RadioCommandOrigin")!;
        var encoderChange = Activator.CreateInstance(frequencyChangeType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null,
            new object?[] { 0, 14_081_000, null, true, Enum.Parse(commandOriginType, "Encoder"), 0L, null, null, null, null }, null)!;
        typeof(MainViewModel).GetField("_activeFrequencyChange", PrivateInstance)!.SetValue(model, encoderChange);
        applyAutoInformation.Invoke(model, new object[] { "FA014081000" });
        Assert(FullOsdCount() == frequencyEventCount && refreshOnlyContent[^1],
            "An encoder frequency confirmation replaced the current encoder OSD label.");
        typeof(MainViewModel).GetField("_activeFrequencyChange", PrivateInstance)!.SetValue(model, null);

        overrideField.SetValue(model, "main.rfGain");
        applyAutoInformation.Invoke(model, new object[] { "FA014082000" });
        Assert(FullOsdCount() == frequencyEventCount,
            "An external frequency change interrupted an active encoder override.");
        overrideField.SetValue(model, null);
        applyAutoInformation.Invoke(model, new object[] { "FA014083000" });
        Assert(FullOsdCount() == frequencyEventCount + 1 && names[^1] == "Tuning"
            && values[^1] == "14.083 000",
            "A frequency change after initialization did not refresh the active tuning OSD.");

        model.TuningSpectrumEnabled = false;
        frequencyEventCount = FullOsdCount();
        applyAutoInformation.Invoke(model, new object[] { "FA014084000" });
        Assert(FullOsdCount() == frequencyEventCount
            && Equals(mainFrequencyField.GetValue(model), 14_084_000),
            "Disabling automatic frequency OSD did not suppress the display or update radio state.");
        foreach (var (alt, control, label) in new[]
        {
            (false, false, "Tuning"),
            (false, true, "Slow tuning"),
            (true, true, "Fine tuning"),
            (true, false, "Fast tuning")
        })
        {
            Turn(alt: alt, control: control);
            Assert(names[^1] == label && tuningContent[^1],
                $"Encoder action '{label}' did not show the spectrum when automatic display was disabled.");
        }
        Assert(FullOsdCount() == frequencyEventCount + 4,
            "Disabling automatic frequency OSD also disabled the encoder OSD.");
        frequencyEventCount = FullOsdCount();
        shortcutRequest.Invoke(model, null);
        Assert(FullOsdCount() == frequencyEventCount + 1 && names[^1] == "Tuning"
            && values[^1] == "14.084 000",
            "Disabling automatic frequency OSD also disabled the manual shortcut.");
        model.TuningSpectrumEnabled = true;
        frequencyEventCount = FullOsdCount();
        applyAutoInformation.Invoke(model, new object[] { "FA014085000" });
        Assert(FullOsdCount() == frequencyEventCount + 1 && values[^1] == "14.085 000",
            "Re-enabling automatic frequency OSD did not restore its behavior.");
        mainFrequencyField.SetValue(model, 14_074_000);

        var updateMode = typeof(MainViewModel).GetMethod("UpdateMode", PrivateInstance)!;
        model.DisableEncoderTuningForDataU = true;
        updateMode.Invoke(model, new object[] { 0, 'C', "DATA-U" });
        shortcutRequest.Invoke(model, null);
        Assert(tuningContent[^1] && tuningLockedContent[^1]
            && names[^1] == "Tuning",
            "The active DATA-U encoder tuning OSD did not report that tuning is locked.");
        updateMode.Invoke(model, new object[] { 0, '2', "USB" });
        Assert(refreshOnlyContent[^1] && !tuningLockedContent[^1],
            "Leaving DATA-U did not refresh the visible tuning OSD to clear its lock.");
        model.DisableEncoderTuningForDataU = false;

        var rotationCount = names.Count;
        foreach (var (modifiers, expected) in new[]
        {
            (2, "Slow tuning"),
            (6, "Fine tuning"),
            (4, "Fast tuning"),
            (5, "MAIN volume"),
            (3, "SUB volume"),
            (1, "Inactive"),
            (0, "Tuning")
        })
        {
            updateDial.Invoke(model, new[] { Enum.ToObject(modifierType, modifiers), (object)false });
            Assert(changedFunctionNames[^1] == expected && names.Count == rotationCount,
                $"The active OSD function did not update to '{expected}' without encoder rotation.");
        }
        var cancellation = new CancellationTokenSource();
        typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, cancellation);
        typeof(MainViewModel).GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, '2');
        var filterStateField = typeof(MainViewModel).GetField("_mainFilterState", PrivateInstance)!;
        var getFunctions = typeof(MainViewModel).GetMethod("GetEncoderFunctionsFromApi", PrivateInstance)!;
        var unsynchronizedWidth = ((IEnumerable<object>)getFunctions.Invoke(model, null)!)
            .Single(item => (string)item.GetType().GetProperty("Id")!.GetValue(item)! == "filter.width");
        Assert(!(bool)unsynchronizedWidth.GetType().GetProperty("Available")!.GetValue(unsynchronizedWidth)!,
            "WIDTH was available before its CAT filter state was synchronized.");
        filterStateField.SetValue(model, new ReceiverFilterCatState(1, 0, false, 1950, false, 2500));
        var filterGate = (SemaphoreSlim)typeof(MainViewModel).GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
        filterGate.Wait();
        try
        {
            var widthFunction = ((IEnumerable<object>)getFunctions.Invoke(model, null)!)
                .Single(item => (string)item.GetType().GetProperty("Id")!.GetValue(item)! == "filter.width");
            Assert((bool)widthFunction.GetType().GetProperty("Available")!.GetValue(widthFunction)!,
                "WIDTH was unavailable for a synchronized USB filter.");
            var filterActivation = activate.Invoke(model, new object[] { "filter.width" })!;
            Assert((bool)filterActivation.GetType().GetProperty("Success")!.GetValue(filterActivation)!
                && names[^1] == "Filter bandwidth" && tuningContent[^1] && filterOverrideContent[^1]
                && activeFilterParameters[^1] == "filter.width" && values[^1] == "14.074 000",
                "WIDTH activation did not immediately show the existing spectrum OSD or its active highlight.");
            var adjust = typeof(MainViewModel).GetMethod("TryHandleEncoderOverride", PrivateInstance)!;
            void TurnFilter(int steps)
            {
                Assert((bool)adjust.Invoke(model, new object[] { steps })!, "A filter override did not consume encoder motion.");
                Assert(filterOverrideContent[^1]
                    && activeFilterParameters[^1] == (string?)overrideField.GetValue(model),
                    "A filter encoder turn showed the standard OSD or lost its active highlight.");
            }
            ReceiverFilterCatState FilterState() => (ReceiverFilterCatState)filterStateField.GetValue(model)!;

            TurnFilter(1);
            Assert(FilterState().WidthCode == 2, "WIDTH did not advance to the next discrete width.");
            TurnFilter(-1);
            Assert(FilterState().WidthCode == 1, "WIDTH did not decrease to the previous discrete width.");
            TurnFilter(-1);
            Assert(FilterState().WidthCode == 0, "WIDTH did not reach the default-width option.");
            TurnFilter(-1);
            Assert(FilterState().WidthCode == 0, "WIDTH wrapped below the default-width option.");
            TurnFilter(100);
            Assert(FilterState().WidthCode == 23, "WIDTH did not clamp at the last available width.");
            TurnFilter(1);
            Assert(FilterState().WidthCode == 23, "WIDTH wrapped past its maximum.");

            var shiftActivation = activate.Invoke(model, new object[] { "filter.shift" })!;
            Assert((bool)shiftActivation.GetType().GetProperty("Success")!.GetValue(shiftActivation)!
                && activeFilterParameters[^1] == "filter.shift",
                "SHIFT could not replace the active WIDTH highlight.");
            TurnFilter(1);
            Assert(FilterState().ShiftHz == 20, "SHIFT did not increase by 20 Hz.");
            TurnFilter(-3);
            Assert(FilterState().ShiftHz == -40, "SHIFT did not preserve negative values.");
            TurnFilter(-100);
            Assert(FilterState().ShiftHz == -1200, "SHIFT did not clamp at -1200 Hz.");
            TurnFilter(-1);
            Assert(FilterState().ShiftHz == -1200, "SHIFT wrapped past its minimum.");
            TurnFilter(120);
            Assert(FilterState().ShiftHz == 1200, "SHIFT did not clamp at +1200 Hz.");
            TurnFilter(1);
            Assert(FilterState().ShiftHz == 1200, "SHIFT wrapped past its maximum.");

            foreach (var (function, enabled, stateName, frequencyName) in new[]
            {
                ("filter.notch", "NotchEnabled", "NOTCH", "NotchHz"),
                ("filter.contour", "ContourEnabled", "CONTOUR", "ContourFrequencyHz")
            })
            {
                var activation = activate.Invoke(model, new object[] { function })!;
                Assert((bool)activation.GetType().GetProperty("Success")!.GetValue(activation)!
                    && activeFilterParameters[^1] == function,
                    $"{stateName} activation did not set its highlight.");
                TurnFilter(1);
                var state = FilterState();
                Assert((bool)typeof(ReceiverFilterCatState).GetProperty(enabled)!.GetValue(state)!
                    && (int?)typeof(ReceiverFilterCatState).GetProperty(frequencyName)!.GetValue(state) == 10,
                    $"{stateName} did not automatically turn on at its first positive position.");
                TurnFilter(1);
                state = FilterState();
                Assert((int?)typeof(ReceiverFilterCatState).GetProperty(frequencyName)!.GetValue(state) == 20,
                    $"{stateName} did not increase its position.");
                TurnFilter(400);
                Assert((int?)typeof(ReceiverFilterCatState).GetProperty(frequencyName)!.GetValue(FilterState()) == 3200,
                    $"{stateName} did not clamp at its maximum.");
                TurnFilter(1);
                Assert((int?)typeof(ReceiverFilterCatState).GetProperty(frequencyName)!.GetValue(FilterState()) == 3200,
                    $"{stateName} wrapped past its maximum.");
                TurnFilter(-320);
                state = FilterState();
                Assert(!(bool)typeof(ReceiverFilterCatState).GetProperty(enabled)!.GetValue(state)!
                    && (int?)typeof(ReceiverFilterCatState).GetProperty(frequencyName)!.GetValue(state) == 3200,
                    $"{stateName} did not switch off at logical zero while retaining the radio's stored position.");
                TurnFilter(-1);
                Assert(!((bool)typeof(ReceiverFilterCatState).GetProperty(enabled)!.GetValue(FilterState())!),
                    $"{stateName} changed below zero.");
            }

            var apiState = JsonDocument.Parse(JsonSerializer.Serialize(
                typeof(MainViewModel).GetMethod("GetRadioApiState", PrivateInstance)!.Invoke(model, null),
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
            using (apiState)
            {
                Assert(apiState.RootElement.GetProperty("notchPositionHz").GetInt32() == 0
                    && !apiState.RootElement.GetProperty("notchEnabled").GetBoolean()
                    && apiState.RootElement.GetProperty("contourPositionHz").GetInt32() == 0
                    && !apiState.RootElement.GetProperty("contourEnabled").GetBoolean(),
                    "The dynamic API did not expose disabled NOTCH and CONTOUR as OFF.");
            }
            Assert(CatWaiterCount(model) <= 1,
                "Rapid filter turns queued multiple CAT operations instead of coalescing to the latest state.");

            typeof(MainViewModel).GetField("_encoderOverrideDeadlineTimestamp", PrivateInstance)!.SetValue(model, 1L);
            typeof(MainViewModel).GetMethod("ExpireEncoderOverrideIfNeeded", PrivateInstance)!.Invoke(model, null);
            Assert(overrideField.GetValue(model) is null && filterOverrideEnded[^1],
                "Filter override timeout did not publish the OSD end marker.");

            var filterOsdContent = typeof(MainViewModel).GetMethod("CreateEncoderOsdContent", PrivateInstance)!
                .Invoke(model, new object?[]
                {
                    Enum.Parse(typeof(MainViewModel).GetNestedType("EncoderAction", BindingFlags.NonPublic)!, "Normal"),
                    "filter.contour", 0, null, 999L, false
                })!;
            Assert((bool)filterOsdContent.GetType().GetProperty("IsTuning")!.GetValue(filterOsdContent)!
                && (bool)filterOsdContent.GetType().GetProperty("IsFilterOverride")!.GetValue(filterOsdContent)!
                && (string?)filterOsdContent.GetType().GetProperty("ActiveFilterParameter")!.GetValue(filterOsdContent)
                    == "filter.contour",
                "Filter OSD content selected the standard function frame or lost the active parameter.");
            cancellation.Cancel();
        }
        finally
        {
            filterGate.Release();
        }

        model.TuningSpectrumEnabled = false;
        countBeforeShortcut = names.Count;
        shortcutRequest.Invoke(model, null);
        Assert(names.Count == countBeforeShortcut + 1 && tuningContent[^1],
            "The tuning OSD shortcut did not show the spectrum while automatic display was disabled.");
        frequencyEventCount = FullOsdCount();
        applyAutoInformation.Invoke(model, new object[] { "FA014084000" });
        Assert(FullOsdCount() == frequencyEventCount,
            "An external frequency change displayed the tuning OSD while its frame was disabled.");
        model.TuningSpectrumEnabled = true;
        var count = FullOsdCount();
        Turn(shift: true);
        Turn(alt: true, other: true);
        model.MainVolumeLevel = 42;
        Assert(FullOsdCount() == count, "Disabled combinations or external changes raised an encoder OSD event.");
        model.EncoderOsdEnabled = false;
        Turn();
        Assert(FullOsdCount() == count, "Disabled OSD still received an encoder event.");
        var restored = CreateModelWithStores(null, store);
        try { Assert(!restored.EncoderOsdEnabled, "The OSD setting was not persisted."); }
        finally { restored.Dispose(); }

        var windowType = assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
        var position = windowType.GetMethod("CalculatePosition", BindingFlags.Static | BindingFlags.NonPublic)!;
        var area = new PixelRect(-1920, 100, 1920, 1040);
        var result = (PixelPoint)position.Invoke(null, new object[] { area, 1.5, 430d, 116d })!;
        Assert(result == new PixelPoint(-1282, 948), "OSD positioning did not use pixel working area and DPI scaling.");

        var formatterType = assembly.GetType("FTX1Control.Services.EncoderOsdValueFormatter")!;
        var kindType = assembly.GetType("FTX1Control.Services.EncoderOsdValueKind")!;
        var format = formatterType.GetMethod("Format", BindingFlags.Static | BindingFlags.NonPublic)!;
        object Format(string kind, object? value) =>
            format.Invoke(null, new[] { Enum.Parse(kindType, kind), value, null })!;
        string FormattedText(object formatted) =>
            (string)formatted.GetType().GetProperty("Text")!.GetValue(formatted)!;
        string FormattedUnit(object formatted) =>
            (string)formatted.GetType().GetProperty("Unit")!.GetValue(formatted)!;
        var formattedFrequency = Format("Frequency", 14074000);
        Assert(FormattedText(formattedFrequency) == "14.074 000"
            && FormattedUnit(formattedFrequency) == "MHz",
            "Radio frequency formatting was incorrect.");
        Assert(FormattedText(Format("Percentage", 153)) == "60"
            && FormattedUnit(Format("Percentage", 153)) == "%",
            "Percentage formatting was incorrect.");
        Assert(FormattedText(Format("Power", 25)) == "25"
            && FormattedUnit(Format("Power", 25)) == "W",
            "Power formatting was incorrect.");
        Assert(FormattedText(Format("PinnedFrequency", "SP5ABC")) == "SP5ABC"
            && FormattedText(Format("PinnedFrequency", 3739500)) == "3.7395"
            && FormattedText(Format("Level", null)) == "—",
            "Pinned frequency or fallback formatting was incorrect.");
    }
    finally
    {
        LanguageService.SetLanguage(language, savePreference: false);
        usedEvent.GetRemoveMethod(true)!.Invoke(model, new object[] { listener });
        functionChangedEvent.GetRemoveMethod(true)!.Invoke(model, new object[] { captureFunction });
        model.Dispose();
        if (File.Exists(settingsPath)) File.Delete(settingsPath);
        var directory = Path.GetDirectoryName(settingsPath)!;
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
    Console.WriteLine("Encoder OSD checks passed.");
    return;
}

if (args.Contains("--meter-diagnostics-only"))
{
    var previousDiagnosticSetting = Environment.GetEnvironmentVariable("FTX1_CAT_METER_DIAGNOSTICS");
    Environment.SetEnvironmentVariable("FTX1_CAT_METER_DIAGNOSTICS", "1");
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
    var receive = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), model,
        type.GetMethod("OnAutoInformationReceived", PrivateInstance)!);
    var dispatch = typeof(CatSerialConnection).GetMethod("DispatchReceivedFrame", PrivateInstance)!;
    cat.AutoInformationReceived += receive;
    void Frame(string value)
    {
        if (value.StartsWith("RM", StringComparison.OrdinalIgnoreCase) && value.Length > 2
            && value[2] is '4' or '5' or '6')
            receive(value);
        else
            dispatch.Invoke(cat, new object[] { value });
        Dispatcher.UIThread.RunJobs();
    }

    try
    {
        Frame("RM4128000");
        model.IsConnected = true;
        Frame("TX");
        Frame("RM5097000");
        Frame("RM6065000");
        Frame("RM4128000");
        Frame("RM0097128");
        Frame("RM6256000");
        Frame("RX");
        Frame("RM4128000");
        Frame("RM1128000");
        Frame("TX");
        Frame("RM4001000");
        Frame("RX");
        using var oldConnection = new CancellationTokenSource();
        type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, oldConnection);
        receive("RM4128000");
        type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, null);
        Dispatcher.UIThread.RunJobs();
        var events = cat.Diagnostics.GetRecentEvents().Where(e => e.Event.StartsWith("meter.", StringComparison.Ordinal)).ToArray();
        Assert(events.Any(e => e.Event == "meter.applied" && e.Frame == "RM5097000;" && e.Reason!.Contains("state=TX code=5 value=97")
                && e.Reason.Contains("20 W"))
            && events.Any(e => e.Event == "meter.applied" && e.Frame == "RM6065000;" && e.Reason!.Contains("state=TX code=6 value=65")
                && e.Reason.Contains($"{1.5:0.0}:1"))
            && events.Any(e => e.Event == "meter.applied" && e.Frame == "RM4128000;" && e.Reason!.Contains("state=TX code=4 value=128")
                && e.Reason.Contains("50%")),
            "Meter diagnostics omitted applied TX readings: " + string.Join(" | ", events.Select(e => $"{e.Event} {e.Frame} {e.Reason}")));
        Assert(events.Any(e => e.Event == "meter.ignored" && e.Frame == "RM0097128;" && e.Reason!.Contains("code=0")
                && e.Reason.Contains("unhandled"))
            && events.Any(e => e.Event == "meter.invalid" && e.Frame == "RM6256000;" && e.Reason!.Contains("state=TX"))
            && events.Any(e => e.Event == "meter.ignored" && e.Frame == "RM4128000;" && e.Reason!.Contains("state=RX"))
            && events.Any(e => e.Event == "meter.applied" && e.Frame == "RM1128000;" && e.Reason!.Contains("state=RX")),
            "Meter diagnostics omitted an ignored, invalid, or RX reading.");
        Assert(events.Any(e => e.Event == "meter.dropped" && e.Reason!.Contains("not connected"))
            && events.Any(e => e.Event == "meter.dropped" && e.Reason!.Contains("connection changed"))
            && events.Any(e => e.Event == "meter.applied" && e.Frame == "RM4001000;" && e.Reason!.Contains("state=TX")),
            "Meter diagnostics omitted a dropped frame or a later TX reading.");
        Assert(events.Any(e => e.Event == "meter.tx_state" && e.Reason!.Contains("state=TX"))
            && events.Any(e => e.Event == "meter.tx_state" && e.Reason!.Contains("state=RX")),
            "Meter diagnostics omitted RX/TX transitions.");
    }
    finally
    {
        cat.AutoInformationReceived -= receive;
        model.Dispose();
        Environment.SetEnvironmentVariable("FTX1_CAT_METER_DIAGNOSTICS", previousDiagnosticSetting);
    }
    Environment.SetEnvironmentVariable("FTX1_CAT_METER_DIAGNOSTICS", null);
    var disabledModel = CreateIsolatedModel();
    var disabledCat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(disabledModel)!;
    var disabledReceive = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), disabledModel,
        type.GetMethod("OnAutoInformationReceived", PrivateInstance)!);
    disabledCat.AutoInformationReceived += disabledReceive;
    try
    {
        disabledModel.IsConnected = true;
        dispatch.Invoke(disabledCat, new object[] { "TX" });
        disabledReceive("RM4128000");
        Dispatcher.UIThread.RunJobs();
        Assert(disabledModel.AlcReading == "50%" && !disabledCat.Diagnostics.GetRecentEvents()
            .Any(e => e.Event.StartsWith("meter.", StringComparison.Ordinal)),
            "Meter diagnostics were recorded while disabled or changed normal meter processing.");
    }
    finally
    {
        disabledCat.AutoInformationReceived -= disabledReceive;
        disabledModel.Dispose();
        Environment.SetEnvironmentVariable("FTX1_CAT_METER_DIAGNOSTICS", previousDiagnosticSetting);
    }
    Console.WriteLine("Meter diagnostics checks passed.");
    return;
}

if (args.Contains("--transmit-meter-poll-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
    var receive = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), model,
        type.GetMethod("OnAutoInformationReceived", PrivateInstance)!);
    var pollReceive = type.GetMethod("OnTransmitMeterReceived", PrivateInstance)!;
    var dispatch = typeof(CatSerialConnection).GetMethod("DispatchReceivedFrame", PrivateInstance)!;
    using var connection = new CancellationTokenSource();
    using var stop = new CancellationTokenSource();
    using var entered = new ManualResetEventSlim();
    using var release = new ManualResetEventSlim();
    var requests = new ConcurrentQueue<int>();
    var requestTimes = new ConcurrentQueue<long>();
    var block = 0;
    type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, connection);
    type.GetField("_requestTransmitMeterReading", PrivateInstance)!.SetValue(model, (Action<int, CancellationToken>)((code, token) =>
    {
        requests.Enqueue(code);
        requestTimes.Enqueue(Stopwatch.GetTimestamp());
        if (code == 4 && Volatile.Read(ref block) == 1)
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Test did not release the meter request.");
        }
        var frame = code switch { 4 => "RM4128000", 5 => "RM5097000", 6 => "RM6065000", _ => throw new InvalidOperationException() };
        pollReceive.Invoke(model, new object[] { frame, token });
        token.ThrowIfCancellationRequested();
    }));
    cat.AutoInformationReceived += receive;
    void Frame(string value)
    {
        dispatch.Invoke(cat, new object[] { value });
        Dispatcher.UIThread.RunJobs();
    }
    void WaitUntil(Func<bool> predicate, string error)
    {
        var clock = Stopwatch.StartNew();
        while (!predicate() && clock.Elapsed < TimeSpan.FromSeconds(4))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        Assert(predicate(), error);
    }
    model.IsConnected = true;
    var monitor = Task.Run(async () => await (Task)type.GetMethod("MonitorSettingConfirmationsAsync", PrivateInstance)!
        .Invoke(model, new object[] { stop.Token })!);
    try
    {
        Frame("TX");
        WaitUntil(() => model.PowerOutputReading == "20 W" && model.SwrMeterValue == 1.5 && model.AlcReading == "50%",
            "Polling did not update all three meters without unsolicited AI.");
        Assert(requests.Take(3).SequenceEqual(new[] { 4, 5, 6 }), "Polling order was not RM4, RM5, RM6.");
        Frame("RM4000000");
        Frame("RM5000000");
        Frame("RM6000000");
        Assert(model.PowerOutputReading == "20 W" && model.SwrMeterValue == 1.5 && model.AlcReading == "50%",
            "Unsolicited TX meter AI overwrote polling results.");
        WaitUntil(() => requestTimes.Count >= 6, "The next transmit polling cycle did not start.");
        Assert(requests.Take(6).SequenceEqual(new[] { 4, 5, 6, 4, 5, 6 })
            && Stopwatch.GetElapsedTime(requestTimes.ElementAt(2), requestTimes.ElementAt(3)) >= TimeSpan.FromMilliseconds(480),
            "The next polling cycle did not preserve the meter order and 500 ms interval.");
        Frame("RX");
        var count = requests.Count;
        Thread.Sleep(700);
        Dispatcher.UIThread.RunJobs();
        Assert(requests.Count == count && model.AlcMeterValue is null && model.SwrMeterValue is null
            && model.PowerOutputMeterValue is null, "Polling continued or values remained after RX.");

        Volatile.Write(ref block, 1);
        Frame("TX");
        WaitUntil(() => entered.IsSet, "Second TX did not start polling.");
        Frame("RX");
        Frame("TX");
        release.Set();
        Volatile.Write(ref block, 0);
        WaitUntil(() => model.PowerOutputReading == "20 W" && model.SwrMeterValue == 1.5 && model.AlcReading == "50%",
            "Polling did not recover after rapid RX/TX transitions.");
        Frame("RX");
        count = requests.Count;
        Thread.Sleep(700);
        Dispatcher.UIThread.RunJobs();
        Assert(requests.Count == count && model.AlcMeterValue is null && model.SwrMeterValue is null,
            "Polling did not stop after the final RX.");
        stop.Cancel();
        monitor.GetAwaiter().GetResult();
        Frame("TX");
        dispatch.Invoke(cat, new object[] { "RX" });
        dispatch.Invoke(cat, new object[] { "TX" });
        pollReceive.Invoke(model, new object[] { "RM4128000", CancellationToken.None });
        Dispatcher.UIThread.RunJobs();
        Assert(model.AlcMeterValue is null, "A queued result from an earlier TX session was applied.");
    }
    finally
    {
        release.Set();
        stop.Cancel();
        monitor.GetAwaiter().GetResult();
        cat.AutoInformationReceived -= receive;
        model.Dispose();
    }
    Console.WriteLine("Transmit meter polling checks passed.");
    return;
}

if (args.Contains("--transmit-meter-ai-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
    var receive = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), model,
        type.GetMethod("OnAutoInformationReceived", PrivateInstance)!);
    var dispatch = typeof(CatSerialConnection).GetMethod("DispatchReceivedFrame", PrivateInstance)!;
    var pollReceive = type.GetMethod("OnTransmitMeterReceived", PrivateInstance)!;
    cat.AutoInformationReceived += receive;
    var writes = new List<string>();
    cat.CatFrameLogged += frame => { if (frame.StartsWith("[TX]", StringComparison.Ordinal)) writes.Add(frame); };
    void Frame(string value)
    {
        if (CatSerialConnection.TryParseMeterReading(value, out var code, out _, out _) && code is 4 or 5 or 6)
            pollReceive.Invoke(model, new object[] { value, CancellationToken.None });
        else if (value.StartsWith("RM", StringComparison.OrdinalIgnoreCase) && value.Length > 2
            && value[2] is '4' or '5' or '6')
            receive(value);
        else
            dispatch.Invoke(cat, new object[] { value });
        Dispatcher.UIThread.RunJobs();
    }
    try
    {
        model.IsConnected = true;
        Frame("TX");
        Frame("RM5097000");
        Frame("RM6065000");
        Frame("RM4128000");
        Assert(model.PowerOutputReading == "20 W" && model.SwrMeterValue == 1.5
            && model.AlcReading == "50%", "Transmit meter AI did not update the model.");
        var power = model.PowerOutputMeterValue;
        var swr = model.SwrMeterValue;
        var alc = model.AlcMeterValue;
        foreach (var invalid in new[] { "RM5097", "RM6256000", "RM4+01000" })
        {
            model.DismissStatusError();
            Frame(invalid);
            Assert(model.CanDismissStatusError && model.PowerOutputMeterValue == power
                && model.SwrMeterValue == swr && model.AlcMeterValue == alc,
                $"Invalid meter AI {invalid} changed readings or was not reported.");
        }
        Frame("RX");
        Assert(model.PowerOutputMeterValue is null && model.SwrMeterValue is null && model.AlcMeterValue is null,
            "RX did not clear the transmit meters.");
        Frame("RM5097000");
        Assert(model.PowerOutputMeterValue is null, "A transmit meter AI frame changed RX readings.");
        Frame("RM1128000");
        Frame("RM2065000");
        Assert(model.SMeterRaw == 128 && model.SubSMeterRaw == 65,
            "MAIN or SUB S-meter AI stopped updating during RX.");

        model.DismissStatusError();
        type.GetField("_amcConfirmationDeadline", PrivateInstance)!.SetValue(model, 1L);
        using var cancellation = new CancellationTokenSource();
        var monitor = Task.Run(async () => await (Task)type.GetMethod("MonitorSettingConfirmationsAsync", PrivateInstance)!
            .Invoke(model, new object[] { cancellation.Token })!);
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromMilliseconds(1100))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        cancellation.Cancel();
        monitor.GetAwaiter().GetResult();
        Assert(model.StatusMessage.Contains("Auto Information", StringComparison.Ordinal),
            "The confirmation monitor did not report a missing setting confirmation.");
        Assert(writes.Count == 0, "The confirmation monitor sent a transmit meter request during RX.");

        var window = new MainWindow();
        window.DataContext = model;
        window.Measure(new Size(1400, 900));
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
        foreach (var frames in new[]
        {
            new[] { "RM4128000", "BC01", "RM6065000", "RM5097000" },
            new[] { "RM6065000", "RM5097000", "RM4128000" }
        })
        {
            Frame("RX");
            Assert(model.PowerOutputMeterValue is null && model.SwrMeterValue is null && model.AlcMeterValue is null,
                "A later RX transition retained transmit meter values.");
            Frame("TX");
            foreach (var frame in frames) Frame(frame);
            Assert(model.PowerOutputReading == "20 W" && model.SwrMeterValue == 1.5 && model.AlcReading == "50%",
                "A later TX cycle or different meter order lost a reading.");
            var bars = window.GetVisualDescendants().OfType<TransmitMeterBar>().ToArray();
            var texts = window.GetVisualDescendants().OfType<TextBlock>().ToArray();
            Assert(bars.Any(bar => bar.Value == model.PowerOutputMeterValue)
                && bars.Any(bar => bar.Value == model.SwrMeterValue)
                && bars.Any(bar => bar.Value == model.AlcMeterValue)
                && texts.Any(text => text.Text == model.PowerOutputReading)
                && texts.Any(text => text.Text == model.SwrReading)
                && texts.Any(text => text.Text == model.AlcReading),
                "The main-window bindings did not display the CAT meter readings.");
        }
        window.DataContext = null;
    }
    finally
    {
        cat.AutoInformationReceived -= receive;
        model.Dispose();
    }
    Console.WriteLine("Transmit meter Auto Information model checks passed.");
    return;
}

if (args.Contains("--transmit-osd-only"))
{
    Assert(OperatingSystem.IsWindows(), "The native transmit OSD check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var modelType = typeof(MainViewModel);
    modelType.GetField("_transmitTimerEnabled", PrivateInstance)!.SetValue(model, false);
    var assembly = modelType.Assembly;
    var serviceType = assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var cat = (CatSerialConnection)modelType.GetField("_cat", PrivateInstance)!.GetValue(model)!;
    var receive = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), model,
        modelType.GetMethod("OnAutoInformationReceived", PrivateInstance)!);
    cat.AutoInformationReceived += receive;
    var dispatch = typeof(CatSerialConnection).GetMethod("DispatchReceivedFrame", PrivateInstance)!;
    var pollReceive = modelType.GetMethod("OnTransmitMeterReceived", PrivateInstance)!;
    var txFrames = 0;
    cat.CatFrameLogged += frame => { if (frame.StartsWith("[TX]", StringComparison.Ordinal)) txFrames++; };
    void Frame(string value)
    {
        if (CatSerialConnection.TryParseMeterReading(value, out var code, out _, out _) && code is 4 or 5 or 6)
            pollReceive.Invoke(model, new object[] { value, CancellationToken.None });
        else
            dispatch.Invoke(cat, new object[] { value });
        Dispatcher.UIThread.RunJobs();
    }

    try
    {
        model.IsConnected = true;
        Frame("FT0");
        Frame("FA007144000");
        Frame("MD01");
        Frame("PC2050");
        Frame("TX");
        var window = (Window)serviceType.GetField("_window", PrivateInstance)!.GetValue(service)!;
        window.UpdateLayout();
        var po = window.FindControl<TransmitMeterBar>("TransmitPoMeter")!;
        var swr = window.FindControl<TransmitMeterBar>("TransmitSwrMeter")!;
        var alc = window.FindControl<AlcMeterBar>("TransmitAlcMeter")!;
        var poText = window.FindControl<TextBlock>("TransmitPoText")!;
        var peakText = window.FindControl<TextBlock>("TransmitPeakText")!;
        var setText = window.FindControl<TextBlock>("TransmitSetText")!;
        var swrText = window.FindControl<TextBlock>("TransmitSwrText")!;
        var swrState = window.FindControl<TextBlock>("TransmitSwrStateText")!;
        var frequency = window.FindControl<TextBlock>("TransmitFrequencyText")!;
        var mode = window.FindControl<TextBlock>("TransmitModeText")!;
        Assert(window.IsVisible && window.Width == 820 && window.Height == 280
            && window.FindControl<Grid>("TransmitContent")!.IsVisible,
            "The compact TX frame did not open with the expected geometry.");
        Assert(window.FindControl<TextBlock>("TransmitTimerText")!.Text == string.Empty
            && swrText.Text == "—" && swrState.Text == "—",
            "A disabled TX timer or missing SWR was not presented neutrally.");
        Assert(po.Value is null && po.SetPowerValue == 50 && setText.Text == "SET 50 W",
            "SET was not available before the first PO sample.");
        using (var bitmap = new RenderTargetBitmap(new PixelSize(
            (int)Math.Ceiling(po.Bounds.Width), (int)Math.Ceiling(po.Bounds.Height))))
        {
            bitmap.Render(po);
            using var copy = new WriteableBitmap(bitmap.PixelSize, new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var framebuffer = copy.Lock();
            bitmap.CopyPixels(framebuffer);
            var pixels = new byte[framebuffer.RowBytes * bitmap.PixelSize.Height];
            Marshal.Copy(framebuffer.Address, pixels, 0, pixels.Length);
            var x = (int)Math.Round(po.Bounds.Width / 2);
            var y = bitmap.PixelSize.Height / 2;
            var offset = y * framebuffer.RowBytes + x * 4;
            Assert(pixels[offset + 2] > 200 && pixels[offset + 1] > 120 && pixels[offset] < 130,
                "The SET marker was not rendered when PO was unavailable.");
        }
        po.PeakValue = 50;
        using (var bitmap = new RenderTargetBitmap(new PixelSize(
            (int)Math.Ceiling(po.Bounds.Width), (int)Math.Ceiling(po.Bounds.Height))))
        {
            bitmap.Render(po);
            using var copy = new WriteableBitmap(bitmap.PixelSize, new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var framebuffer = copy.Lock();
            bitmap.CopyPixels(framebuffer);
            var pixels = new byte[framebuffer.RowBytes * bitmap.PixelSize.Height];
            Marshal.Copy(framebuffer.Address, pixels, 0, pixels.Length);
            var x = (int)Math.Round(po.Bounds.Width / 2);
            var white = (bitmap.PixelSize.Height / 4) * framebuffer.RowBytes + x * 4;
            var amber = (bitmap.PixelSize.Height * 3 / 4) * framebuffer.RowBytes + x * 4;
            Assert(pixels[white] > 180 && pixels[white + 1] > 200 && pixels[white + 2] > 200
                && pixels[amber] < 130 && pixels[amber + 1] > 120 && pixels[amber + 2] > 200,
                "Overlapping PEAK and SET markers did not retain both colors.");
        }
        po.PeakValue = null;
        Assert(Math.Abs(po.Bounds.Width - swr.Bounds.Width) < 0.1
            && Math.Abs(po.Bounds.Width - alc.Bounds.Width) < 0.1,
            "The compact TX meters do not share the same width.");
        var poLabel = window.FindControl<TextBlock>("TransmitPoLabel")!;
        var swrLabel = window.FindControl<TextBlock>("TransmitSwrLabel")!;
        var alcLabel = window.FindControl<TextBlock>("TransmitAlcLabel")!;
        static double Baseline(TextBlock text) => text.Bounds.Y + text.TextLayout.TextLines[0].Baseline;
        Assert(Math.Abs(Baseline(poLabel) - Baseline(poText)) < 1
            && Math.Abs(Baseline(swrLabel) - Baseline(swrText)) < 1
            && Math.Abs(Baseline(poLabel) - Baseline(peakText)) < 1
            && Math.Abs(Baseline(poLabel) - Baseline(setText)) < 1
            && Math.Abs(Baseline(swrLabel) - Baseline(swrState)) < 1,
            "The transmit meter labels and values do not share text baselines.");
        Assert(poLabel.TranslatePoint(default, window)?.X == swrLabel.TranslatePoint(default, window)?.X
            && poLabel.TranslatePoint(default, window)?.X == alcLabel.TranslatePoint(default, window)?.X
            && poText.TranslatePoint(default, window)?.X == swrText.TranslatePoint(default, window)?.X,
            "The transmit meter labels or numeric values are not aligned horizontally.");
        foreach (var name in new[] { "TransmitPoScale", "TransmitSwrScale", "TransmitAlcScale" })
        {
            var scale = window.FindControl<Grid>(name)!;
            Assert(Math.Abs(scale.Bounds.Width - po.Bounds.Width) < 0.1,
                $"{name} does not match the meter width.");
            var labels = scale.Children.OfType<TextBlock>().ToArray();
            for (var i = 1; i < labels.Length - 1; i++)
            {
                var center = labels[i].Bounds.X + labels[i].Bounds.Width / 2;
                var expected = po.Bounds.Width * i / (labels.Length - 1);
                Assert(Math.Abs(center - expected) < 1.1,
                    $"{name} tick {i} is not aligned with its scale position.");
            }
        }

        Frame("RM5097000");
        Frame("RM6065000");
        Frame("RM4128000");
        Assert(po.Value == model.PowerOutputMeterValue && poText.Text == model.PowerOutputReading
            && po.PeakValue == po.Value && peakText.Text == "PEAK 20 W"
            && swr.Value == model.SwrMeterValue && swrText.Text == model.SwrReading
            && alc.Value == model.AlcMeterValue,
            "CAT-dispatched PO, SWR or ALC did not reach the same model and OSD values.");
        Assert(swrState.Text == "NORMAL", "A valid normal SWR was not displayed as normal.");
        Frame("RM6145000");
        Assert(swrState.Text == "HIGH SWR" && swr.IsSwrProgramAlarm,
            "The software SWR alarm was not presented without claiming a radio HI-SWR alert.");
        var txPanel = window.FindControl<Border>("OsdPanel")!;
        model.AlertSettings.Swr.Osd = false;
        Dispatcher.UIThread.RunJobs();
        Assert(swrState.Text == "—" && swrText.Text == model.SwrReading && swr.Value == model.SwrMeterValue
            && swr.IsSwrProgramAlarm && ((ISolidColorBrush)txPanel.BorderBrush!).Color == Color.Parse("#73879B"),
            "Disabling the SWR OSD alert changed telemetry or left its border visible.");
        model.AlertSettings.Swr.Osd = true;
        Dispatcher.UIThread.RunJobs();
        Assert(swrState.Text == "HIGH SWR" && ((ISolidColorBrush)txPanel.BorderBrush!).Color == Color.Parse("#E53935"),
            "Re-enabling the SWR OSD alert did not restore the active alert.");
        model.TransmitHiSwrBorderEnabled = false;
        Dispatcher.UIThread.RunJobs();
        Assert(swrState.Text == "HIGH SWR" && ((ISolidColorBrush)txPanel.BorderBrush!).Color == Color.Parse("#73879B"),
            "The existing SWR border setting no longer controls the OSD border.");
        model.TransmitHiSwrBorderEnabled = true;
        Frame("RM6065000");
        Frame("PC2025");
        Frame("FA007145000");
        Frame("MD02");
        Assert(setText.Text == "SET 25 W" && po.SetPowerValue == 25
            && frequency.Text == "7.145 000" && mode.Text == "USB",
            "SET, frequency or mode did not update independently of meters with the timer disabled.");
        Frame("FB014074000");
        Frame("MD11");
        Frame("FT1");
        Assert(frequency.Text == "14.074 000" && mode.Text == "LSB",
            "The transmit OSD did not follow the selected transmit VFO and mode.");

        Frame("RM5057000");
        Assert(po.Value == 5 && po.PeakValue == 20,
            "Peak hold did not retain the previous PO maximum.");
        var peak = serviceType.GetField("_transmitPeak", PrivateInstance)!.GetValue(service)!;
        var peakType = peak.GetType();
        peakType.GetField("_peakTimestamp", PrivateInstance)!
            .SetValue(peak, Stopwatch.GetTimestamp() - 2 * Stopwatch.Frequency);
        var wait = Stopwatch.StartNew();
        while (po.PeakValue == 20 && wait.Elapsed < TimeSpan.FromSeconds(2))
        {
            Thread.Sleep(20);
            Dispatcher.UIThread.RunJobs();
        }
        Assert(po.PeakValue is >= 5 and < 20,
            "The local peak timer did not decay the marker without another PO sample.");

        var shows = 0;
        var hides = 0;
        Win32Properties.AddWndProcHookCallback(window,
            (IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
            {
                if (message == 0x0018)
                {
                    if (wParam != IntPtr.Zero) shows++;
                    else hides++;
                }
                return IntPtr.Zero;
            });
        Frame("RX");
        var finalPo = po.Value;
        var finalPeak = po.PeakValue;
        var finalSwr = swr.Value;
        var finalAlc = alc.Value;
        Assert(window.IsVisible && !window.FindControl<Border>("TxIndicator")!.IsVisible
            && model.PowerOutputMeterValue is null && finalPo == 5 && finalPeak is not null
            && finalSwr == 1.5 && finalAlc == 50,
            "RX clearing overwrote the held TX snapshot.");
        serviceType.GetMethod("OnTransmitPeakTimerTick", PrivateInstance)!
            .Invoke(service, new object?[] { null, EventArgs.Empty });
        Frame("PC2100");
        Assert(po.Value == finalPo && po.PeakValue == finalPeak && setText.Text == "SET 25 W",
            "A late event or peak tick changed the frozen TX snapshot.");
        serviceType.GetMethod("Show", PrivateInstance)!.Invoke(service,
            new[] { CreateOsdContent(modelType, "AF", "10", "", 100, isTuning: true) });
        Assert(window.IsVisible && window.FindControl<Grid>("TransmitContent")!.IsVisible && po.Value == finalPo,
            "An encoder update replaced the TX snapshot before the end of its hold.");
        var sameWindow = window;
        Frame("TX");
        Assert(ReferenceEquals(sameWindow, serviceType.GetField("_window", PrivateInstance)!.GetValue(service))
            && window.IsVisible && po.PeakValue is null && shows == 0 && hides == 0,
            "A new TX during hold recreated the window or failed to reset the peak.");
        Frame("RM5000000");
        Assert(model.IsTransmitting && po.Value == 0 && po.PeakValue == 0,
            "A zero PO sample incorrectly ended TX or failed to reach the OSD.");
        serviceType.GetMethod("OnTransmitPostTimerTick", PrivateInstance)!
            .Invoke(service, new object?[] { null, EventArgs.Empty });
        Assert(window.IsVisible, "A stale post-TX timeout hid the active TX frame.");
        Assert(txFrames == 0, "The transmit OSD generated a CAT command.");
        Frame("RX");
        serviceType.GetMethod("OnTransmitPostTimerTick", PrivateInstance)!
            .Invoke(service, new object?[] { null, EventArgs.Empty });
        Assert(window.IsVisible, "An early post-TX callback hid the held snapshot.");
        serviceType.GetField("_transmitDeadlineTimestamp", PrivateInstance)!
            .SetValue(service, Stopwatch.GetTimestamp() - Stopwatch.Frequency);
        serviceType.GetMethod("OnTransmitPostTimerTick", PrivateInstance)!
            .Invoke(service, new object?[] { null, EventArgs.Empty });
        Assert(!window.IsVisible
            && window.FindControl<Border>("OsdPanel")!.BorderBrush is ISolidColorBrush borderBrush
            && borderBrush.Color == Color.Parse("#73879B"),
            "The expired TX frame remained visible or left the warning border on other OSD frames.");
        Frame("TX");
        Frame("RX");
        serviceType.GetMethod("HideNow", PrivateInstance)!.Invoke(service, null);
        Assert(!window.IsVisible && !(bool)serviceType.GetField("_transmitFrameVisible", PrivateInstance)!.GetValue(service)!,
            "Dismissing the held snapshot left the TX presentation active.");
        Frame("TX");
        serviceType.GetMethod("OnTransmitPostTimerTick", PrivateInstance)!
            .Invoke(service, new object?[] { null, EventArgs.Empty });
        Assert(window.IsVisible, "A timeout from a dismissed snapshot hid the next TX session.");
        model.IsConnected = false;
        Assert(!window.IsVisible && !window.FindControl<Border>("TxIndicator")!.IsVisible,
            "Disconnect left an active TX frame visible.");
    }
    finally
    {
        cat.AutoInformationReceived -= receive;
        ((IDisposable)service).Dispose();
        model.Dispose();
    }
    Console.WriteLine("Transmit OSD presentation checks passed.");
    return;
}

if (args.Contains("--encoder-osd-resize-only"))
{
    Assert(OperatingSystem.IsWindows(), "The native OSD check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var serviceType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var show = serviceType.GetMethod("Show", PrivateInstance)!;
    var field = serviceType.GetField("_window", PrivateInstance)!;
    var language = LanguageService.IsEnglish ? 1 : 0;
    try
    {
        LanguageService.SetLanguage(0, savePreference: false);
        model.TuningSpectrumEnabled = true;
        model.RfPassbandHighlightIntensity = 35;
        show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Poziom DNR", "2", "", 1) });
        Dispatcher.UIThread.RunJobs();
        var window = (Window)field.GetValue(service)!;
        var rf = window.FindControl<Control>("RfSpectrum")!;
        var intensityField = rf.GetType().GetField("_passbandHighlightIntensity", PrivateInstance)!;
        Assert(window.IsVisible && (int)intensityField.GetValue(rf)! == 35,
            "The newly opened OSD did not use the configured passband intensity.");
        var dnrWidth = window.Width;
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.074 000", "MHz", 2,
                true, 14_074_000, '2')
        });
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && window.Width == 820 && window.FindControl<Grid>("TuningContent")!.IsVisible,
            "The tuning frame did not become visible.");
        model.RfPassbandHighlightIntensity = 0;
        Assert(window.IsVisible && (int)intensityField.GetValue(rf)! == 0,
            "The open tuning OSD did not immediately receive the new passband intensity.");
        model.IsConnected = true;
        model.TransmitVfo = 0;
        model.DigitalNoiseReductionLevel = 2;
        typeof(MainViewModel).GetField("_encoderOsdSequence", PrivateInstance)!.SetValue(model, 2L);
        var activate = typeof(MainViewModel).GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
        var result = activate.Invoke(model, new object[] { "dnr.level" })!;
        Assert((bool)result.GetType().GetProperty("Success")!.GetValue(result)!,
            "DNR override activation failed.");
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var functionName = window.FindControl<TextBlock>("FunctionName")!;
        var valueText = window.FindControl<TextBlock>("ValueText")!;
        var screen = window.Screens.Primary!;
        var expected = new PixelPoint(screen.WorkingArea.X + (int)Math.Round((screen.WorkingArea.Width - dnrWidth * screen.Scaling) / 2),
            screen.WorkingArea.Bottom - (int)Math.Round(128 * screen.Scaling));
        Assert(window.IsVisible && window.FindControl<Grid>("StandardContent")!.IsVisible
            && !window.FindControl<Grid>("TuningContent")!.IsVisible
            && window.Width == dnrWidth && window.Height == 116 && window.Position == expected
            && functionName.Text == "Poziom DNR" && valueText.Text == "2"
            && functionName.TextLayout.TextLines.All(line => !line.HasCollapsed)
            && valueText.TextLayout.TextLines.All(line => !line.HasCollapsed),
            "Switching from the tuning frame did not resize and recenter the standard OSD.");
        var deadline = (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!.GetValue(service)!;
        typeof(MainViewModel).GetField("_encoderOverrideDeadlineTimestamp", PrivateInstance)!.SetValue(model, 0L);
        typeof(MainViewModel).GetMethod("ExpireEncoderOverrideIfNeeded", PrivateInstance)!.Invoke(model, null);
        Dispatcher.UIThread.RunJobs();
        Assert(functionName.Text == "Poziom DNR"
            && (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!.GetValue(service)! == deadline,
            "Ending a standard override changed its visible title or timeout.");
        result = activate.Invoke(model, new object[] { "pinnedFrequency.select" })!;
        Assert((bool)result.GetType().GetProperty("Success")!.GetValue(result)!,
            "Pinned frequency override activation failed.");
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert(window.IsVisible && window.Width > dnrWidth && functionName.Text == "Przypięte częstotliwości"
            && functionName.TextLayout.TextLines.All(line => !line.HasCollapsed)
            && valueText.TextLayout.TextLines.All(line => !line.HasCollapsed),
            "Switching directly to pinned frequencies did not resize the standard OSD.");

        var sequenceField = typeof(MainViewModel).GetField("_encoderOsdSequence", PrivateInstance)!;
        var sequence = (long)sequenceField.GetValue(model)!;
        object Pin(string value, long seq, bool refreshOnly = false) =>
            CreateOsdContent(typeof(MainViewModel), "Przypięte częstotliwości", value, "", seq,
                refreshOnly: refreshOnly, encoderAction: "Normal",
                encoderOverrideFunction: "pinnedFrequency.select", valueKind: "PinnedFrequency");
        show.Invoke(service, new[] { Pin("A", ++sequence) });
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var shortWidth = window.Width;
        show.Invoke(service, new[] { Pin("SP1234567890ABC", ++sequence) });
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        var longWidth = window.Width;
        Assert(longWidth > shortWidth && valueText.Text == "SP1234567890ABC"
            && functionName.TextLayout.TextLines.All(line => !line.HasCollapsed)
            && valueText.TextLayout.TextLines.All(line => !line.HasCollapsed)
            && window.Position == new PixelPoint(
                screen.WorkingArea.X + (int)Math.Round((screen.WorkingArea.Width - longWidth * screen.Scaling) / 2),
                screen.WorkingArea.Bottom - (int)Math.Round(128 * screen.Scaling)),
            $"A longer pinned callsign did not resize and recenter without clipping: "
            + $"short={shortWidth}, long={longWidth}, value={valueText.Text}, "
            + $"functionCollapsed={functionName.TextLayout.TextLines.Any(line => line.HasCollapsed)}, "
            + $"valueCollapsed={valueText.TextLayout.TextLines.Any(line => line.HasCollapsed)}, position={window.Position}.");
        var pinDeadline = (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!.GetValue(service)!;
        show.Invoke(service, new[] { Pin("A", sequence, refreshOnly: true) });
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert(window.Width == shortWidth && valueText.Text == "A"
            && (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!.GetValue(service)! == pinDeadline,
            "A shorter pinned callsign refresh did not resize the OSD or changed its timeout.");
        show.Invoke(service, new[] { Pin("SP1234567890ABC", sequence, refreshOnly: true) });
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Assert(window.Width == longWidth && valueText.TextLayout.TextLines.All(line => !line.HasCollapsed)
            && (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!.GetValue(service)! == pinDeadline,
            "A longer pinned callsign refresh did not resize the OSD or changed its timeout.");
        show.Invoke(service, new[] { Pin(new string('W', 500), sequence, refreshOnly: true) });
        Dispatcher.UIThread.RunJobs();
        Assert(window.Width <= Math.Max(280, screen.WorkingArea.Width / screen.Scaling - 32),
            "The pinned frequency OSD grew beyond the available screen width.");
        sequenceField.SetValue(model, sequence);

        typeof(MainViewModel).GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, '2');
        typeof(MainViewModel).GetField("_mainFilterState", PrivateInstance)!.SetValue(model,
            new ReceiverFilterCatState(20, 200, false, 1950, true, 2500, -15m, 7));
        result = activate.Invoke(model, new object[] { "filter.width" })!;
        Assert((bool)result.GetType().GetProperty("Success")!.GetValue(result)!,
            "Filter override activation failed.");
        Dispatcher.UIThread.RunJobs();
        var rfVisible = window.FindControl<Border>("RfSpectrumBorder")!.IsVisible;
        Assert(window.FindControl<Grid>("TuningContent")!.IsVisible && window.Height == (rfVisible ? 428 : 262)
            && window.FindControl<Grid>("TuningContent")!.RowDefinitions[1].Height == new GridLength(rfVisible ? 166 : 0),
            "The filter override did not show the tuning layout.");
        result = activate.Invoke(model, new object[] { "dnr.level" })!;
        Assert((bool)result.GetType().GetProperty("Success")!.GetValue(result)!,
            "DNR activation after filter override failed.");
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && window.FindControl<Grid>("StandardContent")!.IsVisible
            && functionName.Text == "Poziom DNR" && valueText.Text == "2",
            "A queued filter override end prevented switching immediately to DNR.");
    }
    finally
    {
        LanguageService.SetLanguage(language, savePreference: false);
        ((IDisposable)service).Dispose();
        model.Dispose();
    }
    Console.WriteLine("Encoder OSD layout resize checks passed.");
    return;
}

if (args.Contains("--encoder-osd-lifecycle-only"))
{
    Assert(OperatingSystem.IsWindows(), "The OSD lifecycle check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var model = CreateIsolatedModel();
    typeof(MainViewModel).GetField("_sdrSpectrumEnabled", PrivateInstance)!.SetValue(model, false);
    typeof(MainViewModel).GetField("_sdrDataTimeoutMilliseconds", PrivateInstance)!.SetValue(model, 5000);
    var assembly = typeof(MainViewModel).Assembly;
    var serviceType = assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    var windowType = assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var window = (Window)Activator.CreateInstance(windowType, nonPublic: true)!;
    var windowField = serviceType.GetField("_window", PrivateInstance)!;
    windowField.SetValue(service, window);
    var show = serviceType.GetMethod("Show", PrivateInstance)!;
    var enqueue = serviceType.GetMethod("OnEncoderFunctionUsed", PrivateInstance)!;
    var deadline = serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!;
    var idle = serviceType.GetMethod("OnIdle", PrivateInstance)!;
    var timer = (DispatcherTimer)serviceType.GetField("_idleTimer", PrivateInstance)!.GetValue(service)!;
    var rfTimer = (DispatcherTimer)serviceType.GetField("_rfCoverageTimer", PrivateInstance)!.GetValue(service)!;
    var panel = window.FindControl<Border>("OsdPanel")!;
    var rf = window.FindControl<Border>("RfSpectrumBorder")!;
    var tuning = window.FindControl<Grid>("TuningContent")!;
    var meterText = window.FindControl<TextBlock>("TuningSMeterText")!;
    var meterBar = window.FindControl<SMeterBar>("TuningSMeterBar")!;
    var applyRadio = typeof(MainViewModel).GetMethod("ApplyAutoInformation", PrivateInstance)!;
    void Radio(string frame) => applyRadio.Invoke(model, new object[] { frame });
    var shows = 0;
    var hides = 0;
    var positions = 0;
    var styleWrites = 0;
    var firstFrames = new List<(bool Tuning, bool Rf, double Height, string? Value, double Opacity, long Styles)>();
    var foreground = OsdNativeChecks.GetForegroundWindow();
    Win32Properties.AddWndProcHookCallback(window,
        (IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam, ref bool handled) =>
        {
            if (message == 0x007D && wParam.ToInt64() == -20) // WM_STYLECHANGED / GWL_EXSTYLE
                styleWrites++;
            if (message == 0x0018) // WM_SHOWWINDOW observes actual native visibility operations.
            {
                if (wParam != IntPtr.Zero)
                {
                    shows++;
                    firstFrames.Add((tuning.IsVisible, rf.IsVisible, window.Height,
                        window.FindControl<TextBlock>(tuning.IsVisible ? "TuningFrequencyText" : "ValueText")!.Text,
                        panel.Opacity, OsdNativeChecks.GetWindowLongPtr(hwnd, -20).ToInt64()));
                }
                else
                    hides++;
            }
            return IntPtr.Zero;
        });
    window.PositionChanged += (_, _) => positions++;
    object Content(long sequence, bool isTuning = false, bool refresh = false, string value = "30") =>
        CreateOsdContent(typeof(MainViewModel), isTuning ? "Tuning" : "Volume", value,
            isTuning ? "MHz" : "%", sequence, isTuning: isTuning,
            frequencyHz: isTuning ? 14_074_000 : null, modeCode: isTuning ? '2' : null,
            refreshOnly: refresh);
    void Show(object content) => show.Invoke(service, new[] { content });
    void Tick() => idle.Invoke(service, new object?[] { null, EventArgs.Empty });
    void Expire() => deadline.SetValue(service, Stopwatch.GetTimestamp() - Stopwatch.Frequency);
    var sdr = serviceType.GetField("_sdr", PrivateInstance)!.GetValue(service)!;
    var sdrType = sdr.GetType();
    var frameType = assembly.GetType("FTX1Control.Services.FtxSpectrumFrame")!;
    void Data(ulong center = 14_074_000, bool stale = false, bool trusted = true)
    {
        var frame = Activator.CreateInstance(frameType, new object[] { (ushort)1, (ushort)1,
            1u, 1u, 1ul, center, 20_000u, (ushort)20, new byte[20], trusted })!;
        var history = Array.CreateInstance(frameType, 1);
        history.SetValue(frame, 0);
        sdrType.GetProperty("LastValidFrame")!.SetValue(sdr, frame);
        sdrType.GetField("_historySnapshot", PrivateInstance)!.SetValue(sdr, history);
        sdrType.GetField("_lastValidTimestamp", PrivateInstance)!.SetValue(sdr,
            Stopwatch.GetTimestamp() - (stale ? 10 * Stopwatch.Frequency : 0));
    }
    try
    {
        model.IsConnected = true;
        model.TransmitVfo = 0;
        model.TransmitOsdEnabled = false;
        typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(model, 14_074_000);
        typeof(MainViewModel).GetField("_sdrSpectrumEnabled", PrivateInstance)!.SetValue(model, true);
        typeof(MainViewModel).GetField("_sdrViewWidthHz", PrivateInstance)!.SetValue(model, 10_000);
        typeof(MainViewModel).GetProperty("_isSplit", PrivateInstance)!.SetValue(model, false);
        Show(Content(1, refresh: true));
        Assert(shows == 0 && !window.IsVisible && !timer.IsEnabled,
            "RefreshOnly opened a hidden OSD.");
        Radio("RM1125000");
        Assert(shows == 0 && !window.IsVisible && !timer.IsEnabled,
            "An S-meter update opened a hidden OSD.");
        Radio("RM1220000");
        Show(Content(1));
        Assert(shows == 1 && hides == 0 && firstFrames[0].Value == "30"
            && firstFrames[0].Height == 116 && firstFrames[0].Opacity == 1,
            "The first native show did not contain complete, immediately visible content.");
        var initialPositions = positions;
        var initialStyleWrites = styleWrites;
        windowType.GetMethod("ApplyWindowStyles", PrivateInstance)!.Invoke(window, null);
        windowType.GetMethod("ApplyWindowStyles", PrivateInstance)!.Invoke(window, null);
        Assert(styleWrites == initialStyleWrites, "Idempotent style checks rewrote unchanged native styles.");
        var firstDeadline = (long)deadline.GetValue(service)!;
        Show(Content(1, refresh: true, value: "31"));
        Assert((long)deadline.GetValue(service)! == firstDeadline
            && window.FindControl<TextBlock>("ValueText")!.Text == "31",
            "RefreshOnly failed to update content without extending visibility.");
        for (var i = 2L; i <= 50; i++)
            Show(Content(i, value: i.ToString()));
        Assert(shows == 1 && hides == 0 && positions == initialPositions && styleWrites == initialStyleWrites,
            "Rapid value updates repeated native show/hide, style writes or positioning.");
        Show(Content(51, isTuning: true));
        Assert(shows == 1 && hides == 0 && window.Height == 262 && !rf.IsVisible,
            $"Switching to tuning reopened the window or displayed unavailable RF data: shows={shows}, hides={hides}, height={window.Height}, rf={rf.IsVisible}.");
        Assert(meterText.Text == "S9+40 dB" && meterBar.Value == 220,
            "The tuning S-meter did not initialize from MAIN with the existing calibration.");
        var meterDeadline = (long)deadline.GetValue(service)!;
        var meterPosition = window.Position;
        Radio("RM1255000");
        Assert(meterText.Text == "S9+60 dB" && meterBar.Value == 255,
            "The tuning S-meter did not reach the +60 dB endpoint.");
        Radio("RM1149000");
        Assert(meterText.Text == "S9+10 dB" && meterBar.Value == 149,
            "The S-meter lost the non-linear +10 dB mapping.");
        Radio("RM1148000");
        Assert(meterText.Text == "S9+10 dB" && meterBar.Value == 148,
            "The S-meter did not follow a raw-only change.");
        model.TransmitVfo = 1;
        Assert(meterText.Text == "—" && meterBar.Value is null,
            "Switching to a receiver without data displayed the previous receiver's signal.");
        Radio("RM2172000");
        Assert(meterText.Text == "S9+20 dB" && meterBar.Value == 172,
            "Switching the tuning VFO did not immediately select the SUB reading.");
        typeof(MainViewModel).GetMethod("ApplySplitFromRadio", PrivateInstance)!.Invoke(model, new object[] { true });
        Assert(meterText.Text == "S9+20 dB",
            "SPLIT incorrectly selected the other receiver instead of the tuning frame's VFO.");
        model.TransmitVfo = null;
        Assert(meterText.Text == "—" && meterBar.Value is null,
            "An unknown tuning VFO displayed a stale reading.");
        model.TransmitVfo = 0;
        typeof(MainViewModel).GetMethod("SetTransmitState", PrivateInstance)!.Invoke(model, new object[] { true });
        Assert(meterText.Text == "—" && meterBar.Value is null,
            "The tuning S-meter retained an RX reading during transmit.");
        typeof(MainViewModel).GetMethod("SetTransmitState", PrivateInstance)!.Invoke(model, new object[] { false });
        Assert(meterText.Text == "—", "The tuning S-meter showed a stale reading after transmit.");
        Radio("RM1000000");
        Assert(meterText.Text == "S0", "A valid zero reading was mistaken for missing data.");
        model.IsConnected = false;
        Assert(meterText.Text == "—" && meterBar.Value is null,
            "Disconnect did not clear the tuning S-meter.");
        model.IsConnected = true;
        Assert((long)deadline.GetValue(service)! == meterDeadline && shows == 1 && hides == 0
            && window.Height == 262 && window.Position == meterPosition,
            "S-meter updates reopened, resized, moved or extended the tuning OSD.");
        typeof(MainViewModel).GetMethod("ApplySplitFromRadio", PrivateInstance)!.Invoke(model, new object[] { false });
        Data();
        serviceType.GetMethod("UpdateRfPresentation", PrivateInstance)!.Invoke(service, null);
        Assert(!rf.IsVisible && rfTimer.IsEnabled,
            $"Live RF availability bypassed stabilization: visible={rf.IsVisible}, timer={rfTimer.IsEnabled}, "
            + $"span={model.SdrViewWidthHz}, receive={typeof(MainViewModel).GetMethod("GetReceiveFrequencyHz", PrivateInstance)!.Invoke(model, null)}.");
        serviceType.GetField("_rfCoverageChangeTimestamp", PrivateInstance)!.SetValue(service,
            Stopwatch.GetTimestamp() - Stopwatch.Frequency);
        serviceType.GetMethod("OnRfCoverageTimer", PrivateInstance)!
            .Invoke(service, new object?[] { null, EventArgs.Empty });
        Assert(rf.IsVisible && window.Height == 428 && shows == 1 && hides == 0,
            "Stabilized RF availability did not resize in place.");
        Data(stale: true);
        serviceType.GetMethod("UpdateRfPresentation", PrivateInstance)!.Invoke(service, null);
        Assert(!rf.IsVisible && window.Height == 262 && shows == 1 && hides == 0,
            "Stale live RF data remained visible or caused a hide/show cycle.");

        Expire();
        enqueue.Invoke(service, new[] { Content(52) });
        Tick();
        Assert(window.IsVisible && shows == 1 && hides == 0 && (long)deadline.GetValue(service)! > Stopwatch.GetTimestamp(),
            "An expired timeout beat a pending new event.");
        Tick();
        Assert(window.IsVisible, "A delayed timeout hid newly updated content.");
        Expire();
        Tick();
        Assert(!window.IsVisible && hides == 1 && !timer.IsEnabled && panel.Opacity == 1,
            "Timeout did not hide the native window immediately.");
        var expiredDeadline = (long)deadline.GetValue(service)!;
        Radio("RM1172000");
        Assert(!window.IsVisible && shows == 1 && !timer.IsEnabled
            && (long)deadline.GetValue(service)! == expiredDeadline,
            "An S-meter update reopened or extended an expired tuning OSD.");
        Show(Content(52, refresh: true));
        Assert(!window.IsVisible && hides == 1 && !timer.IsEnabled,
            "A late refresh reopened the expired frame.");
        Data();
        Show(Content(53, isTuning: true, value: "14.074 000"));
        var prepared = firstFrames[^1];
        Assert(shows == 2 && prepared.Tuning && prepared.Rf && prepared.Height == 428
            && prepared.Value == "14.074 000" && prepared.Opacity == 1 && !rfTimer.IsEnabled,
            "Available RF data was not prepared before native Show or was delayed by debounce.");
        var screen = window.Screens.Primary!;
        Assert(window.Position == new PixelPoint(
            screen.WorkingArea.X + (int)Math.Round((screen.WorkingArea.Width - 820 * screen.Scaling) / 2),
            screen.WorkingArea.Bottom - (int)Math.Round((window.Height + 12) * screen.Scaling)),
            "Initial RF geometry was positioned incorrectly.");
        foreach (var state in new[] { (Stale: true, Trusted: true, Center: 14_074_000ul),
            (Stale: false, Trusted: false, Center: 14_074_000ul),
            (Stale: false, Trusted: true, Center: 7_074_000ul) })
        {
            Expire();
            Tick();
            Data(state.Center, state.Stale, state.Trusted);
            Show(Content(54 + shows, isTuning: true));
            Assert(!firstFrames[^1].Rf && firstFrames[^1].Height == 262 && !rfTimer.IsEnabled,
                "Stale, untrusted or mismatched RF data appeared on the first frame.");
        }
        var sequence = (long)serviceType.GetField("_lastSequence", PrivateInstance)!.GetValue(service)!;
        serviceType.GetField("_shortcutHoldActive", PrivateInstance)!.SetValue(service, true);
        Show(Content(++sequence, isTuning: true));
        Tick();
        Assert(window.IsVisible && !timer.IsEnabled && (long)deadline.GetValue(service)! == 0,
            "A late timeout hid tuning OSD while its modifier was held.");
        serviceType.GetMethod("OnTuningOsdShortcutHoldChanged", PrivateInstance)!
            .Invoke(service, new object[] { false });
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && timer.IsEnabled && (long)deadline.GetValue(service)! > Stopwatch.GetTimestamp(),
            "Releasing the modifier failed to restore the configured timeout.");
        var preservedDeadline = (long)deadline.GetValue(service)!;
        enqueue.Invoke(service, new[] { Content(sequence - 1, refresh: true, value: "old") });
        serviceType.GetMethod("OnEncoderFunctionChanged", PrivateInstance)!
            .Invoke(service, new object[] { "Old function", true, sequence - 1 });
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && window.FindControl<TextBlock>("TuningFrequencyText")!.Text != "old"
            && (long)deadline.GetValue(service)! == preservedDeadline,
            "Delayed content or modifier callbacks changed the new frame.");
        serviceType.GetMethod("OnSdrStateChanged", PrivateInstance)!.Invoke(service, null);
        serviceType.GetMethod("OnEscapePressed", PrivateInstance)!.Invoke(service, null);
        Show(Content(sequence + 1));
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && window.Height == 116 && !rfTimer.IsEnabled,
            "An old Escape or queued RF callback changed the new standard frame.");
        Show(CreateOsdContent(typeof(MainViewModel), "Filter", "14.074 000", "MHz", sequence + 2,
            isTuning: true, frequencyHz: 14_074_000, isFilterOverride: true));
        Show(CreateOsdContent(typeof(MainViewModel), "", "", "", sequence,
            filterOverrideEnded: true));
        Assert(window.IsVisible && !timer.IsEnabled
            && (bool)serviceType.GetField("_filterOverrideActive", PrivateInstance)!.GetValue(service)!,
            "A stale override completion interrupted the current override.");
        Assert(ReferenceEquals(window, windowField.GetValue(service))
            && firstFrames.All(frame => (frame.Styles & 0x080800A8) == 0x080800A8
                && (frame.Styles & 0x40000) == 0)
            && OsdNativeChecks.GetForegroundWindow() == foreground,
            "Window reuse or pre-show non-activating/click-through styles regressed.");
        Console.WriteLine("OSD native lifecycle, first-frame RF, refresh, timeout and stale callback checks passed.");
    }
    finally
    {
        ((IDisposable)service).Dispose();
        model.Dispose();
    }
    return;
}

if (args.Contains("--encoder-osd-race-only"))
{
    Assert(OperatingSystem.IsWindows(), "The native OSD check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var serviceType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var enqueue = serviceType.GetMethod("OnEncoderFunctionUsed", PrivateInstance)!;
    var windowField = serviceType.GetField("_window", PrivateInstance)!;
    var language = LanguageService.IsEnglish ? 1 : 0;
    try
    {
        LanguageService.SetLanguage(0, savePreference: false);
        model.TuningSpectrumEnabled = true;
        model.IsConnected = true;
        model.TransmitVfo = 0;
        typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(model, 14_070_000);
        typeof(MainViewModel).GetProperty("_subFrequencyHz", PrivateInstance)!.SetValue(model, 14_072_000);
        typeof(MainViewModel).GetProperty("_isSplit", PrivateInstance)!.SetValue(model, true);
        typeof(MainViewModel).GetField("_sdrSpectrumEnabled", PrivateInstance)!.SetValue(model, true);
        var sdr = serviceType.GetField("_sdr", PrivateInstance)!.GetValue(service)!;
        var sdrType = sdr.GetType();
        var frameType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.FtxSpectrumFrame")!;
        var frame = Activator.CreateInstance(frameType, new object[] { (ushort)1, (ushort)1,
            1u, 1u, 1ul, 14_075_000ul, 388888u, (ushort)16384, new byte[2048], true })!;
        var history = Array.CreateInstance(frameType, 1);
        history.SetValue(frame, 0);
        sdrType.GetProperty("LastValidFrame")!.SetValue(sdr, frame);
        sdrType.GetField("_historySnapshot", PrivateInstance)!.SetValue(sdr, history);
        sdrType.GetField("_lastValidTimestamp", PrivateInstance)!.SetValue(sdr, Stopwatch.GetTimestamp());
        enqueue.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie szybkie", "14.074 000", "MHz", 1,
                true, 14_074_000, '2', encoderAction: "Fast")
        });
        enqueue.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.075 000", "MHz", 1,
                true, 14_075_000, '1', refreshOnly: true, encoderAction: "Normal")
        });
        Dispatcher.UIThread.RunJobs();
        var window = (Window)windowField.GetValue(service)!;
        var tuning = window.FindControl<Grid>("TuningContent")!;
        var standard = window.FindControl<Grid>("StandardContent")!;
        var tuningName = window.FindControl<TextBlock>("TuningFunctionName")!;
        var tuningFrequency = window.FindControl<TextBlock>("TuningFrequencyText")!;
        Assert(window.IsVisible && tuning.IsVisible && !standard.IsVisible
            && tuningName.Text == "Strojenie szybkie" && tuningFrequency.Text == "14.075 000",
            "A queued radio refresh replaced the initial active tuning function or lost updated data.");
        var rfControl = window.FindControl<Control>("RfSpectrum")!;
        var viewportField = rfControl.GetType().GetField("_viewportCenterHz", PrivateInstance)!;
        Assert((double)viewportField.GetValue(rfControl)! == 14_075_000,
            "RF viewport used the confirmed receive VFO instead of the tuning header frequency.");
        enqueue.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.075 000", "MHz", 1,
                true, 14_075_000, 'C', refreshOnly: true, encoderAction: "Normal",
                isTuningLocked: true)
        });
        Dispatcher.UIThread.RunJobs();
        Assert(tuningName.Text == "Strojenie zablokowane (DATA-U)"
            && ((SolidColorBrush)tuningName.Foreground!).Color == Color.Parse("#E53935"),
            "The locked tuning title was not shown in red.");
        enqueue.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.075 000", "MHz", 1,
                true, 14_075_000, '2', refreshOnly: true, encoderAction: "Normal")
        });
        Dispatcher.UIThread.RunJobs();
        Assert(tuningName.Text == "Strojenie szybkie"
            && ((SolidColorBrush)tuningName.Foreground!).Color == Color.Parse("#C5D0DC"),
            "Clearing the tuning lock did not restore its regular title and color.");

        var updateDial = typeof(MainViewModel).GetMethod("UpdateEncoderDial", PrivateInstance)!;
        var modifiers = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderModifiers")!;
        typeof(MainViewModel).GetField("_encoderOsdSequence", PrivateInstance)!.SetValue(model, 1L);
        updateDial.Invoke(model, new[] { Enum.ToObject(modifiers, 2), (object)false });
        Dispatcher.UIThread.RunJobs();
        enqueue.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.076 000", "MHz", 1,
                true, 14_076_000, '2', refreshOnly: true, encoderAction: "Normal")
        });
        Dispatcher.UIThread.RunJobs();
        Assert(tuning.IsVisible && tuningName.Text == "Strojenie wolne"
            && tuningFrequency.Text == "14.076 000",
            "A radio refresh lost a modifier change made while the OSD was visible.");
        Assert((double)viewportField.GetValue(rfControl)! == 14_076_000,
            "A tuning refresh did not update the RF viewport to match the header.");
        typeof(MainViewModel).GetField("_sdrSpectrumEnabled", PrivateInstance)!.SetValue(model, false);
        typeof(MainViewModel).GetProperty("_isSplit", PrivateInstance)!.SetValue(model, false);
        model.IsConnected = false;
        serviceType.GetMethod("UpdateRfPresentation", PrivateInstance)!.Invoke(service, null);

        enqueue.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Głośność MAIN", "30", "%", 2,
                encoderAction: "MainVolume")
        });
        Dispatcher.UIThread.RunJobs();
        var idleDeadline = (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!.GetValue(service)!;
        enqueue.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.076 000", "MHz", 2,
                true, 14_076_000, '2', refreshOnly: true, encoderAction: "Normal")
        });
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && standard.IsVisible && !tuning.IsVisible
            && window.FindControl<TextBlock>("FunctionName")!.Text == "Głośność MAIN"
            && window.FindControl<TextBlock>("ValueText")!.Text == "30"
            && (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!.GetValue(service)! == idleDeadline,
            "An unrelated tuning refresh switched the visible OSD layout or value.");

        enqueue.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Głośność SUB", "40", "%", 3,
                encoderAction: "SubVolume")
        });
        enqueue.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.077 000", "MHz", 3,
                true, 14_077_000, '2', refreshOnly: true, encoderAction: "Normal")
        });
        Dispatcher.UIThread.RunJobs();
        Assert(standard.IsVisible && !tuning.IsVisible
            && window.FindControl<TextBlock>("FunctionName")!.Text == "Głośność SUB"
            && window.FindControl<TextBlock>("ValueText")!.Text == "40",
            "An unrelated queued refresh replaced the initial encoder action.");

        typeof(MainViewModel).GetField("_encoderOsdSequence", PrivateInstance)!.SetValue(model, 100L);
        model.IsConnected = true;
        model.TransmitVfo = 0;
        var updateFrequency = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
        updateFrequency.Invoke(model, new object[] { 0, 14_074_000 });
        updateFrequency.Invoke(model, new object[] { 0, 14_075_000 });
        Dispatcher.UIThread.RunJobs();
        var frequencyWindow = windowField.GetValue(service);
        var frequencyTuning = window.FindControl<Grid>("TuningContent")!;
        var frequencyTuningName = window.FindControl<TextBlock>("TuningFunctionName")!;
        var frequencyTuningValue = window.FindControl<TextBlock>("TuningFrequencyText")!;
        var deadlineField = serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!;
        var firstDeadline = (long)deadlineField.GetValue(service)!;
        var idleTimer = serviceType.GetField("_idleTimer", PrivateInstance)!.GetValue(service)!;
        var timerInterval = (TimeSpan)idleTimer.GetType().GetProperty("Interval")!.GetValue(idleTimer)!;
        Assert(ReferenceEquals(frequencyWindow, window) && window.IsVisible && frequencyTuning.IsVisible
            && frequencyTuningName.Text == "Strojenie" && frequencyTuningValue.Text == "14.075 000"
            && timerInterval == TimeSpan.FromSeconds(model.TuningOsdDurationSeconds),
            "An external active-VFO frequency change did not show the existing tuning OSD and configured timeout.");

        Thread.Sleep(10);
        updateFrequency.Invoke(model, new object[] { 0, 14_075_000 });
        Dispatcher.UIThread.RunJobs();
        Assert((long)deadlineField.GetValue(service)! == firstDeadline,
            "An identical frequency reading reset the OSD timeout.");
        updateFrequency.Invoke(model, new object[] { 0, 14_076_000 });
        Dispatcher.UIThread.RunJobs();
        Assert(ReferenceEquals(frequencyWindow, window) && window.IsVisible && frequencyTuning.IsVisible
            && frequencyTuningName.Text == "Strojenie" && frequencyTuningValue.Text == "14.076 000"
            && (long)deadlineField.GetValue(service)! > firstDeadline,
            "A subsequent frequency change did not update the existing OSD or extend its timeout.");

        var secondDeadline = (long)deadlineField.GetValue(service)!;
        updateFrequency.Invoke(model, new object[] { 1, 145_500_000 });
        Dispatcher.UIThread.RunJobs();
        Assert((long)deadlineField.GetValue(service)! == secondDeadline
            && frequencyTuningValue.Text == "14.076 000",
            "Changing the inactive VFO changed the OSD context or its timeout.");

        model.TuningSpectrumEnabled = false;
        updateFrequency.Invoke(model, new object[] { 0, 14_077_000 });
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && frequencyTuningValue.Text == "14.077 000"
            && (long)deadlineField.GetValue(service)! == secondDeadline,
            "Disabling automatic OSD prevented a visible frame from refreshing or extended its timeout.");
        serviceType.GetMethod("HideNow", PrivateInstance)!.Invoke(service, null);
        updateFrequency.Invoke(model, new object[] { 0, 14_078_000 });
        Dispatcher.UIThread.RunJobs();
        Assert(!window.IsVisible, "A frequency change reopened OSD while automatic display was disabled.");
        var encoderInput = typeof(MainViewModel).GetMethod("OnEncoderInput", PrivateInstance)!;
        encoderInput.Invoke(model, new object[] { 100, true, true, false, false, false });
        Dispatcher.UIThread.RunJobs();
        var spectrumRequested = serviceType.GetProperty("IsOsdSpectrumRequested", PrivateInstance)!;
        Assert(window.IsVisible && frequencyTuning.IsVisible
            && frequencyTuningName.Text == "Strojenie precyzyjne"
            && (bool)spectrumRequested.GetValue(service)!
            && (TimeSpan)idleTimer.GetType().GetProperty("Interval")!.GetValue(idleTimer)!
                == TimeSpan.FromSeconds(model.TuningOsdDurationSeconds),
            "Encoder tuning did not display the spectrum with the configured timeout when automatic display was disabled.");
        serviceType.GetMethod("HideNow", PrivateInstance)!.Invoke(service, null);
        model.TuningSpectrumEnabled = true;
        updateFrequency.Invoke(model, new object[] { 0, 14_079_000 });
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && frequencyTuningValue.Text == "14.079 000",
            "Re-enabling automatic OSD did not reopen the frame for the next frequency change.");
        var show = serviceType.GetMethod("Show", PrivateInstance)!;
        var nextSequence = (long)typeof(MainViewModel).GetField("_encoderOsdSequence", PrivateInstance)!.GetValue(model)! + 1;
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Filter width", "14.079 000", "MHz", nextSequence,
                true, 14_079_000, '2', isFilterOverride: true, activeFilterParameter: "filter.width")
        });
        model.TuningSpectrumEnabled = false;
        Assert((bool)spectrumRequested.GetValue(service)!,
            "Disabling automatic display stopped the spectrum during a filter override.");
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "", "", "", nextSequence + 1, filterOverrideEnded: true)
        });
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && frequencyTuning.IsVisible && (bool)spectrumRequested.GetValue(service)!,
            "The tuning spectrum was not restored after a filter override with automatic display disabled.");
    }
    finally
    {
        LanguageService.SetLanguage(language, savePreference: false);
        (service as IDisposable)?.Dispose();
        model.Dispose();
    }
    Console.WriteLine("Encoder OSD refresh race checks passed.");
    return;
}

if (args.Contains("--encoder-osd-rf-coverage-only"))
{
    Assert(OperatingSystem.IsWindows(), "The OSD RF coverage check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var serviceType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var port = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
    reservation.Close();
    model.IsConnected = true;
    model.TransmitVfo = 0;
    model.TuningOsdDurationSeconds = 60;
    typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(model, 14_074_000);
    typeof(MainViewModel).GetProperty("_isSplit", PrivateInstance)!.SetValue(model, false);
    typeof(MainViewModel).GetField("_sdrSpectrumEnabled", PrivateInstance)!.SetValue(model, true);
    typeof(MainViewModel).GetField("_sdrUdpPort", PrivateInstance)!.SetValue(model, port);
    typeof(MainViewModel).GetField("_sdrDataTimeoutMilliseconds", PrivateInstance)!.SetValue(model, 5000);
    typeof(MainViewModel).GetField("_sdrViewWidthHz", PrivateInstance)!.SetValue(model, 10_000);
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var sdr = serviceType.GetField("_sdr", PrivateInstance)!.GetValue(service)!;
    var sdrType = sdr.GetType();
    var getHistory = sdrType.GetMethod("GetHistory")!;
    using var sender = new UdpClient();
    try
    {
        for (var i = 0; i < 100 && !(bool)sdrType.GetProperty("IsListening")!.GetValue(sdr)!; i++)
            Thread.Sleep(10);
        Assert((bool)sdrType.GetProperty("IsListening")!.GetValue(sdr)!, "SDR listener did not start.");
        serviceType.GetMethod("Show", PrivateInstance)!.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Tuning", "14.074 000", "MHz", 1,
                isTuning: true, frequencyHz: 14_074_000, modeCode: '2')
        });
        Dispatcher.UIThread.RunJobs();
        var window = (Window)serviceType.GetField("_window", PrivateInstance)!.GetValue(service)!;
        var rf = window.FindControl<Border>("RfSpectrumBorder")!;
        var audio = window.FindControl<Border>("AudioSpectrumBorder")!;
        var tuning = window.FindControl<Grid>("TuningContent")!;
        void Pump(int milliseconds)
        {
            using var cancellation = new CancellationTokenSource(milliseconds);
            Dispatcher.UIThread.MainLoop(cancellation.Token);
            Dispatcher.UIThread.RunJobs();
        }
        void Send(uint sequence, ulong center, ushort bins = 20, bool trusted = true)
        {
            var packet = new byte[40 + bins];
            "FTXS"u8.CopyTo(packet);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), 1);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), trusted ? (ushort)1 : (ushort)0);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(8), sequence);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), 1);
            BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(24), center);
            BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(32), 20_000);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(36), 20);
            BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(38), bins);
            sender.Send(packet, packet.Length, new IPEndPoint(IPAddress.Loopback, port));
            if (!trusted)
                return;
            for (var i = 0; i < 100; i++)
            {
                var history = (Array)getHistory.Invoke(sdr, null)!;
                if (history.Length > 0
                    && (uint)history.GetValue(history.Length - 1)!.GetType()
                        .GetProperty("SequenceNumber")!.GetValue(history.GetValue(history.Length - 1)!)! == sequence)
                    return;
                Thread.Sleep(10);
            }
            throw new InvalidOperationException("The SDR frame was not buffered.");
        }
        void CheckGeometry(bool visible)
        {
            Assert(rf.IsVisible == visible && window.Height == (visible ? 428 : 262)
                && tuning.RowDefinitions[1].Height == new GridLength(visible ? 166 : 0)
                && audio.CornerRadius == (visible ? new CornerRadius(0, 0, 8, 8) : new CornerRadius(8)),
                $"RF coverage visibility did not update OSD geometry and corners: expected={visible}, "
                + $"visible={rf.IsVisible}, height={window.Height}, row={tuning.RowDefinitions[1].Height}, "
                + $"corners={audio.CornerRadius}, receive={typeof(MainViewModel).GetMethod("GetReceiveFrequencyHz", PrivateInstance)!.Invoke(model, null)}, "
                + $"timer={((DispatcherTimer)serviceType.GetField("_rfCoverageTimer", PrivateInstance)!.GetValue(service)!).IsEnabled}.");
        }

        Send(1, 14_079_000); // Offset center, with the viewport exactly touching the lower edge.
        Pump(100);
        CheckGeometry(false);
        Pump(160);
        CheckGeometry(true);
        Send(2, 14_067_000); // Partial overlap.
        Pump(100);
        CheckGeometry(true);
        Send(3, 14_079_000);
        Pump(160);
        CheckGeometry(true);
        Send(4, 14_067_000);
        Pump(260);
        CheckGeometry(false);
        Send(5, 14_074_000, bins: 8); // Sample rate alone would cover the viewport, but BinCount does not.
        Pump(260);
        CheckGeometry(false);
        Assert(((Array)getHistory.Invoke(sdr, null)!).Length == 5,
            "SDR frames stopped buffering while the waterfall was hidden.");
        Send(6, 14_079_000, trusted: false);
        Pump(260);
        CheckGeometry(false);
        Send(7, 14_079_000);
        Pump(100);
        CheckGeometry(false);
        Send(8, 14_067_000);
        Pump(160);
        CheckGeometry(false);
        Send(9, 14_079_000);
        Pump(260);
        CheckGeometry(true);
        serviceType.GetMethod("Show", PrivateInstance)!.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Tuning", "14.073 000", "MHz", 1,
                isTuning: true, frequencyHz: 14_073_000, modeCode: '2', refreshOnly: true)
        });
        Pump(260);
        CheckGeometry(false);
        serviceType.GetMethod("Show", PrivateInstance)!.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Tuning", "14.074 000", "MHz", 1,
                isTuning: true, frequencyHz: 14_074_000, modeCode: '2', refreshOnly: true)
        });
        Pump(260);
        CheckGeometry(true);
        sdrType.GetField("_lastValidTimestamp", PrivateInstance)!
            .SetValue(sdr, Stopwatch.GetTimestamp() - 6 * Stopwatch.Frequency);
        serviceType.GetMethod("UpdateRfPresentation", PrivateInstance)!.Invoke(service, null);
        CheckGeometry(false);
        Send(10, 14_079_000);
        Pump(260);
        CheckGeometry(true);
        typeof(MainViewModel).GetField("_sdrViewWidthHz", PrivateInstance)!.SetValue(model, 24_000);
        serviceType.GetMethod("UpdateRfPresentation", PrivateInstance)!.Invoke(service, null);
        Pump(260);
        CheckGeometry(false);
        Console.WriteLine("OSD RF coverage, debounce, buffering and geometry checks passed.");
    }
    finally
    {
        ((IDisposable)service).Dispose();
        model.Dispose();
    }
    return;
}

if (args.Contains("--encoder-osd-geometry-only"))
{
    Assert(OperatingSystem.IsWindows(), "The OSD geometry check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var windowType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
    var window = (Window)Activator.CreateInstance(windowType, nonPublic: true)!;
    var setContent = windowType.GetMethod("SetContent", PrivateInstance)!;
    var setRfVisible = windowType.GetMethod("SetRfSpectrumVisible", PrivateInstance)!;
    var tuning = window.FindControl<Grid>("TuningContent")!;
    var rf = window.FindControl<Border>("RfSpectrumBorder")!;
    var audio = window.FindControl<Border>("AudioSpectrumBorder")!;
    var header = window.FindControl<Grid>("TuningHeader")!;
    var meter = window.FindControl<Grid>("TuningSMeter")!;
    var title = window.FindControl<StackPanel>("TuningTitle")!;
    var frequency = window.FindControl<StackPanel>("TuningFrequency")!;
    var tuningContent = CreateOsdContent(typeof(MainViewModel), "Tuning", "14.074 000", "MHz", 1,
        isTuning: true, frequencyHz: 14_074_000, modeCode: '2');
    var volumeContent = CreateOsdContent(typeof(MainViewModel), "MAIN volume", "30", "%", 2);
    using var trace = new StringWriter();
    using var listener = new TextWriterTraceListener(trace);
    Trace.Listeners.Add(listener);
    try
    {
        window.UseLayoutRounding = false;
        void SetContent(object content) => setContent.Invoke(window, new[] { content, (object)false });
        void SetRfVisible(bool visible) => setRfVisible.Invoke(window, new object[] { visible });
        void CheckGeometry(bool isTuning, bool rfVisible)
        {
            window.UpdateLayout();
            var height = isTuning ? (rfVisible ? 428 : 262) : 116;
            Assert(window.Height == height && (!isTuning || window.Width == 820)
                && tuning.IsVisible == isTuning && rf.IsVisible == rfVisible
                && tuning.RowDefinitions[1].Height == new GridLength(rfVisible ? 166 : 0),
                $"Incorrect OSD geometry: tuning={isTuning}, RF={rfVisible}, "
                + $"size={window.Width}x{window.Height}, RF row={tuning.RowDefinitions[1].Height}.");
            var screen = window.Screens.Primary!;
            var expected = new PixelPoint(
                screen.WorkingArea.X + (int)Math.Round((screen.WorkingArea.Width - window.Width * screen.Scaling) / 2),
                screen.WorkingArea.Bottom - (int)Math.Round((height + 12) * screen.Scaling));
            Assert(window.Position == expected, "The resized OSD lost its bottom-screen anchoring.");
            if (isTuning)
                Assert(meter.Parent == header && meter.Bounds.Width >= 170 && meter.Bounds.Width <= 200
                    && title.Bounds.Right <= meter.Bounds.Left && meter.Bounds.Right <= frequency.Bounds.Left
                    && meter.Bounds.Bottom <= header.Bounds.Height
                    && header.Bounds.Bottom <= (rfVisible ? rf.Bounds.Top : audio.Bounds.Top)
                    && audio.Bounds.Height == 128 && audio.Bounds.Bottom <= tuning.Bounds.Height
                    && (!rfVisible || rf.Bounds.Height == 166 && rf.Bounds.Bottom == audio.Bounds.Top),
                    $"The tuning spectra are clipped or separated: RF={rf.Bounds}, audio={audio.Bounds}.");
        }

        SetContent(tuningContent);
        window.Show();
        var rfHeading = window.FindControl<TextBlock>("RfSpectrumHeading")!;
        var audioHeading = window.FindControl<TextBlock>("AudioSpectrumHeading")!;
        var rfPlot = window.FindControl<Control>("RfSpectrum")!;
        var audioPlot = window.FindControl<Control>("Spectrum")!;
        var audioViewport = window.FindControl<Grid>("AudioSpectrumViewport")!;
        var language = LanguageService.IsEnglish ? 1 : 0;
        try
        {
            foreach (var (index, rfText, audioText) in new[]
            {
                (0, "Widmo radiowe", "Spektrum audio"),
                (1, "RF Spectrum", "Audio Spectrum")
            })
            {
                LanguageService.SetLanguage(index, savePreference: false);
                foreach (var visible in new[] { false, true })
                {
                    SetRfVisible(visible);
                    window.UpdateLayout();
                    Assert(rfHeading.Text == rfText && audioHeading.Text == audioText
                        && rfHeading.IsEffectivelyVisible == visible && audioHeading.IsEffectivelyVisible,
                        $"Spectrum heading language or visibility is incorrect: language={index}, RF={visible}.");
                    foreach (var (heading, plot, border, plotHeight) in new[]
                    {
                        (audioHeading, audioPlot, audio, 110d),
                        (rfHeading, rfPlot, rf, 140d)
                    })
                    {
                        if (!border.IsVisible)
                            continue;
                        var grid = (Grid)heading.Parent!;
                        var plotContainer = ReferenceEquals(plot, audioPlot) ? audioViewport : plot;
                        Assert(grid.Parent == border && plotContainer.Parent == grid
                            && heading.Margin == new Thickness(8, 8, 0, 4)
                            && heading.Bounds.Top == 8 && plotContainer.Bounds.Top - heading.Bounds.Bottom == 4
                            && heading.DesiredSize.Width - heading.Margin.Left <= heading.Bounds.Width
                            && heading.DesiredSize.Height - heading.Margin.Top - heading.Margin.Bottom <= heading.Bounds.Height
                            && plot.Bounds.Height == plotHeight,
                            $"Spectrum heading overlaps or clips its plot: heading={heading.Bounds}, plot={plot.Bounds}.");
                    }
                    Assert(audioPlot.Parent == audioViewport && audioViewport.ClipToBounds
                        && audioPlot.Bounds.Top == -8 && audioPlot.Bounds.Bottom == audioViewport.Bounds.Height,
                        $"Audio plot retains extra top spacing or is clipped: viewport={audioViewport.Bounds}, plot={audioPlot.Bounds}.");
                }
            }
        }
        finally
        {
            LanguageService.SetLanguage(language, savePreference: false);
        }
        SetRfVisible(true);
        windowType.GetMethod("SetSsbDiagnosticsEnabled", PrivateInstance)!.Invoke(window, new object[] { true });
        window.UpdateLayout();
        var ssbGraph = window.FindControl<Control>("SsbDiagnostics")!;
        Assert(Math.Abs(window.Height - 483) <= 1 && ssbGraph.IsVisible && ssbGraph.Bounds.Height == 55
            && tuning.RowDefinitions[2].Height == new GridLength(55)
            && rf.Bounds.Bottom == ssbGraph.Bounds.Top && ssbGraph.Bounds.Bottom == audio.Bounds.Top
            && rf.Bounds.Width == ssbGraph.Bounds.Width,
            $"The SSB diagnostic graph is not aligned: height={window.Height}, visible={ssbGraph.IsVisible}, "
            + $"row={tuning.RowDefinitions[2].Height}, RF={rf.Bounds}, graph={ssbGraph.Bounds}, audio={audio.Bounds}.");
        windowType.GetMethod("SetSsbDiagnosticsEnabled", PrivateInstance)!.Invoke(window, new object[] { false });
        SetRfVisible(false);
        foreach (var state in new[]
        {
            (Name: "Strojenie precyzyjne", Locked: false, Mode: 'A'),
            (Name: "Tuning", Locked: true, Mode: 'C')
        })
        {
            SetContent(CreateOsdContent(typeof(MainViewModel), state.Name, "144.999 999", "MHz", 1,
                isTuning: true, frequencyHz: 144_999_999, modeCode: state.Mode, isTuningLocked: state.Locked));
            window.UpdateLayout();
            var titleText = window.FindControl<TextBlock>("TuningFunctionName")!;
            Assert(title.Bounds.Right <= meter.Bounds.Left && meter.Bounds.Right <= frequency.Bounds.Left
                && meter.Bounds.Width >= 170 && title.Bounds.Height <= header.Bounds.Height
                && titleText.DesiredSize.Height <= titleText.Bounds.Height,
                $"Long tuning header overlaps or clips: title={title.Bounds}, meter={meter.Bounds}, frequency={frequency.Bounds}.");
        }
        SetContent(tuningContent);
        var rfControl = window.FindControl<Control>("RfSpectrum")!;
        var audioControl = window.FindControl<Control>("Spectrum")!;
        var filterType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.ReceiverFilterOsdState")!;
        foreach (var state in new[] { (Mode: '2', Width: 3000, Shift: 200), (Mode: '1', Width: 1200, Shift: -200) })
        {
            var filters = Activator.CreateInstance(filterType,
                new object?[] { state.Width, state.Shift, null, null, null, null, null, null })!;
            SetContent(CreateOsdContent(typeof(MainViewModel), "Tuning", "14.074 000", "MHz", 1,
                isTuning: true, frequencyHz: 14_074_000, modeCode: state.Mode, filters: filters, refreshOnly: true));
            Assert(ReferenceEquals(rfControl.GetType().GetField("_filters", PrivateInstance)!.GetValue(rfControl), filters)
                && ReferenceEquals(audioControl.GetType().GetField("_filters", PrivateInstance)!.GetValue(audioControl), filters)
                && (char?)rfControl.GetType().GetField("_modeCode", PrivateInstance)!.GetValue(rfControl) == state.Mode,
                "The RF overlay did not follow the tuning OSD's mode/WIDTH/SHIFT refresh alongside the audio spectrum.");
        }
        foreach (var visible in new[] { false, true })
        {
            SetContent(tuningContent);
            SetRfVisible(visible);
            CheckGeometry(true, visible);
            for (var i = 0; i < 12; i++)
            {
                SetContent(volumeContent);
                CheckGeometry(false, visible);
                SetContent(tuningContent);
                CheckGeometry(true, visible);
            }

            window.Height = 116;
            tuning.RowDefinitions[1].Height = new GridLength(visible ? 0 : 166);
            SetRfVisible(visible);
            CheckGeometry(true, visible);

            SetContent(volumeContent);
            foreach (var available in new[] { !visible, visible, visible })
            {
                Dispatcher.UIThread.Post(() => SetRfVisible(available));
                Dispatcher.UIThread.RunJobs();
                CheckGeometry(false, available);
            }
            SetContent(tuningContent);
            CheckGeometry(true, visible);

            window.Hide();
            SetContent(volumeContent);
            SetRfVisible(!visible);
            SetContent(tuningContent);
            window.Show();
            CheckGeometry(true, !visible);

            trace.GetStringBuilder().Clear();
            for (var i = 0; i < 12; i++)
            {
                SetContent(tuningContent);
                SetRfVisible(!visible);
            }
            Trace.Flush();
            Assert(!trace.ToString().Contains("OSD position updated:"),
                "Unchanged tuning/RF refreshes unnecessarily repositioned the OSD.");
            SetContent(volumeContent);
            trace.GetStringBuilder().Clear();
            for (var i = 0; i < 12; i++)
            {
                SetContent(volumeContent);
                SetRfVisible(i % 2 == 0);
            }
            Trace.Flush();
            Assert(window.Height == 116 && !trace.ToString().Contains("OSD position updated:"),
                "Standard content refreshes or asynchronous SDR updates resized/repositioned the small OSD.");
        }
        Console.WriteLine("OSD geometry, rapid modifier transitions, asynchronous SDR and hide/show checks passed.");
    }
    finally
    {
        Trace.Listeners.Remove(listener);
        window.Close();
    }
    return;
}

if (args.Contains("--encoder-osd-corners-only"))
{
    Assert(OperatingSystem.IsWindows(), "The OSD corner check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var windowType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.EncoderOsdWindow")!;
    var window = (Window)Activator.CreateInstance(windowType, nonPublic: true)!;
    try
    {
        window.UseLayoutRounding = false;
        windowType.GetMethod("SetContent", PrivateInstance)!.Invoke(window, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Tuning", "14.074 000", "MHz", 1,
                isTuning: true, frequencyHz: 14_074_000, modeCode: '2'),
            (object)true
        });
        window.Show();
        var tuning = window.FindControl<Grid>("TuningContent")!;
        var rf = window.FindControl<Border>("RfSpectrumBorder")!;
        var audio = window.FindControl<Border>("AudioSpectrumBorder")!;
        foreach (var visible in new[] { false, true, false, true })
        {
            windowType.GetMethod("SetRfSpectrumVisible", PrivateInstance)!.Invoke(window, new object[] { visible });
            window.UpdateLayout();
            Assert(rf.IsVisible == visible && rf.ClipToBounds && audio.ClipToBounds,
                "The spectrum panels lost their visibility or clipping.");
            Assert(audio.Bounds.Height == 128 && (!visible || rf.Bounds.Height == 166),
                $"Changing spectrum corners changed the panel dimensions: RF={rf.Bounds}, audio={audio.Bounds}.");
            if (visible)
                Assert(rf.Bounds.Bottom == audio.Bounds.Top && rf.Bounds.Left == audio.Bounds.Left
                    && rf.Bounds.Width == audio.Bounds.Width,
                    "The RF and audio panels do not meet without a gap.");

            using var bitmap = new RenderTargetBitmap(new PixelSize(
                (int)Math.Ceiling(tuning.Bounds.Width),
                (int)Math.Ceiling(Math.Max(tuning.Bounds.Height, audio.Bounds.Bottom))));
            bitmap.Render(tuning);
            using var copy = new WriteableBitmap(bitmap.PixelSize, new Vector(96, 96),
                PixelFormat.Bgra8888, AlphaFormat.Premul);
            using var framebuffer = copy.Lock();
            bitmap.CopyPixels(framebuffer);
            var pixels = new byte[framebuffer.RowBytes * bitmap.PixelSize.Height];
            Marshal.Copy(framebuffer.Address, pixels, 0, pixels.Length);
            void CheckCorners(Border panel, bool roundTop, bool roundBottom)
            {
                var origin = panel.TranslatePoint(default, tuning)!.Value;
                foreach (var right in new[] { false, true })
                foreach (var bottom in new[] { false, true })
                {
                    var x = (int)origin.X + (right ? (int)panel.Bounds.Width - 1 : 0);
                    var y = (int)origin.Y + (bottom ? (int)panel.Bounds.Height - 1 : 0);
                    var alpha = pixels[y * framebuffer.RowBytes + x * 4 + 3];
                    Assert((bottom ? roundBottom : roundTop) ? alpha == 0 : alpha == 255,
                        $"Incorrect rendered spectrum corner: RF={visible}, panel={panel.Name}, right={right}, bottom={bottom}, alpha={alpha}.");
                }
            }
            CheckCorners(audio, !visible, true);
            if (visible)
                CheckCorners(rf, true, false);
        }
        Console.WriteLine("OSD spectrum clipping and seamless join checks passed.");
    }
    finally
    {
        window.Close();
    }
    return;
}

if (args.Contains("--encoder-osd-native-only"))
{
    Assert(OperatingSystem.IsWindows(), "The native OSD check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var assembly = typeof(MainViewModel).Assembly;
    var model = CreateIsolatedModel();
    var serviceType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var show = serviceType.GetMethod("Show", PrivateInstance)!;
    var field = serviceType.GetField("_window", PrivateInstance)!;
    var osdContent = CreateOsdContent(typeof(MainViewModel), "Poziom DNR", "2", string.Empty, 1);
    var foreground = OsdNativeChecks.GetForegroundWindow();
    try
    {
        show.Invoke(service, new[] { osdContent });
        Dispatcher.UIThread.RunJobs();
        var window = (Window?)field.GetValue(service) ?? throw new InvalidOperationException("The native OSD was not created.");
        Assert(window.IsVisible, "The native OSD did not open.");
        var functionName = window.FindControl<TextBlock>("FunctionName")!;
        var valueText = window.FindControl<TextBlock>("ValueText")!;
        void CheckLabel(string label, string value)
        {
            window.UpdateLayout();
            Assert(functionName.Text == label && valueText.Text == value
                && functionName.TextLayout.TextLines.All(line => !line.HasCollapsed)
                && valueText.TextLayout.TextLines.All(line => !line.HasCollapsed),
                $"OSD content '{label}' / '{value}' is clipped: label width {functionName.Bounds.Width:F1}, window {window.Width:F1}.");
        }
        CheckLabel("Poziom DNR", "2");
        var idleDeadline = (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!.GetValue(service)!;
        serviceType.GetMethod("OnEncoderFunctionChanged", PrivateInstance)!
            .Invoke(service, new object[] { "Strojenie szybkie", true, 1L });
        Dispatcher.UIThread.RunJobs();
        Assert(functionName.Text == "Poziom DNR" && valueText.Text == "2"
            && (long)serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!.GetValue(service)! == idleDeadline,
            "A tuning modifier update changed an unrelated standard OSD or restarted its timeout.");
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "3", string.Empty, 1, refreshOnly: true)
        });
        Dispatcher.UIThread.RunJobs();
        Assert(functionName.Text == "Poziom DNR" && valueText.Text == "3",
            "A parameter-only refresh overwrote the current modifier function.");
        var handle = window.TryGetPlatformHandle()!.Handle;
        var style = OsdNativeChecks.GetWindowLongPtr(handle, -20).ToInt64();
        Assert((style & 0x080800A8) == 0x080800A8 && (style & 0x40000) == 0,
            $"The native OSD has unexpected extended styles: 0x{style:X}.");
        Assert(OsdNativeChecks.GetForegroundWindow() == foreground, "The OSD changed the foreground window.");
        Assert(window.Width < 430, "The OSD retained excessive empty width for short content.");
        var screen = window.Screens.Primary!;
        var expected = new PixelPoint(screen.WorkingArea.X + (int)Math.Round((screen.WorkingArea.Width - window.Width * screen.Scaling) / 2),
            screen.WorkingArea.Bottom - (int)Math.Round(128 * screen.Scaling));
        Assert(window.Position == expected, "The native OSD is not positioned above the primary working area.");
        var point = new OsdNativeChecks.Point(window.Position.X + (int)(160 * screen.Scaling),
            window.Position.Y + (int)(44 * screen.Scaling));
        Assert(OsdNativeChecks.WindowFromPoint(point) != handle, "The native OSD intercepts pointer hit testing.");
        Thread.Sleep(1200);
        Dispatcher.UIThread.RunJobs();
        var initialWidth = window.Width;
        show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Poziom DNR", "123456789012345", string.Empty, 2) });
        Assert(ReferenceEquals(window, field.GetValue(service)), "The OSD created a second window.");
        expected = new PixelPoint(screen.WorkingArea.X + (int)Math.Round((screen.WorkingArea.Width - window.Width * screen.Scaling) / 2),
            screen.WorkingArea.Bottom - (int)Math.Round(128 * screen.Scaling));
        Assert(window.Width == initialWidth && window.Position == expected,
            "The OSD resized while its content was changing during an encoder session.");
        show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Poziom DNR", "2", string.Empty, 3) });
        Dispatcher.UIThread.RunJobs();
        Assert(window.Width == initialWidth, "The OSD resized when only the value changed.");
        CheckLabel("Poziom DNR", "2");
        show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Poziom NB", "1", string.Empty, 4) });
        Dispatcher.UIThread.RunJobs();
        CheckLabel("Poziom NB", "1");
        Thread.Sleep(1100);
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible, "A new encoder event did not restart the idle timeout.");
        Thread.Sleep(1100);
        Dispatcher.UIThread.RunJobs();
        Thread.Sleep(200);
        Dispatcher.UIThread.RunJobs();
        Assert(!window.IsVisible, "The OSD did not hide after the idle timeout.");
        show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "A much longer function name", "12345678901234567890", string.Empty, 5) });
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && ReferenceEquals(window, field.GetValue(service))
            && window.Width > initialWidth
            && (OsdNativeChecks.GetWindowLongPtr(handle, -20).ToInt64() & 0x080800A8) == 0x080800A8
            && OsdNativeChecks.GetForegroundWindow() == foreground
            && OsdNativeChecks.WindowFromPoint(point) != handle,
            "The reused OSD lost its non-activating or click-through behavior.");

        var sequence = 5L;
        var cases = new[]
        {
            ("Poziom NB", "1", ""),
            ("Poziom DNR", "2", ""),
            ("Poziom PROC", "2", ""),
            ("Poziom PROC", "9", ""),
            ("Głośność MAIN", "9", "%"),
            ("Moc nadawcza", "9", "W"),
            ("Strojenie", "7.174 000", "MHz"),
            ("Przypięte częstotliwości", "3.7395", "")
        };
        foreach (var (label, value, unit) in cases)
        {
            window.Hide();
            show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), label, value, unit, ++sequence) });
            Dispatcher.UIThread.RunJobs();
            CheckLabel(label, value);
            var labelEnd = functionName.TranslatePoint(new Point(functionName.Bounds.Width, 0), window)!.Value.X;
            var valueStart = valueText.TranslatePoint(new Point(0, 0), window)!.Value.X;
            Assert(valueStart - labelEnd >= 52, $"Initial OSD spacing is too small for '{label}'.");
            var width = window.Width;
            if (value == "9")
            {
                foreach (var nextValue in new[] { "10", "99", "100" })
                {
                    show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), label, nextValue, unit, ++sequence) });
                    Dispatcher.UIThread.RunJobs();
                    CheckLabel(label, nextValue);
                    Assert(window.Width == width, $"OSD width changed while adjusting '{label}'.");
                }
            }

            const string frequency = "7.174 000";
            show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Strojenie szybkie", frequency, "MHz", ++sequence) });
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(250);
            Dispatcher.UIThread.RunJobs();
            CheckLabel("Strojenie szybkie", frequency);
            var fastWidth = window.Width;
            var panel = window.FindControl<Border>("OsdPanel")!;
            Assert(panel.Opacity == 1, "The OSD unexpectedly started fading.");
            show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Strojenie", frequency, "MHz", ++sequence) });
            Dispatcher.UIThread.RunJobs();
            CheckLabel("Strojenie", frequency);
            var tuningWidth = window.Width;
            expected = new PixelPoint(screen.WorkingArea.X + (int)Math.Round((screen.WorkingArea.Width - tuningWidth * screen.Scaling) / 2),
                screen.WorkingArea.Bottom - (int)Math.Round(128 * screen.Scaling));
            Assert(tuningWidth < fastWidth && window.Position == expected && panel.Opacity == 1,
                "The OSD did not resize and recenter without fading when switching to a shorter function.");
            show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Strojenie szybkie", frequency, "MHz", ++sequence) });
            Dispatcher.UIThread.RunJobs();
            CheckLabel("Strojenie szybkie", frequency);
            expected = new PixelPoint(screen.WorkingArea.X + (int)Math.Round((screen.WorkingArea.Width - window.Width * screen.Scaling) / 2),
                screen.WorkingArea.Bottom - (int)Math.Round(128 * screen.Scaling));
            Assert(window.Width > tuningWidth && window.Position == expected && panel.Opacity == 1,
                "The OSD did not resize and recenter without fading when switching to a longer function.");
        }

        model.IsConnected = true;
        model.TransmitVfo = 0;
        model.TuningOsdDurationSeconds = 60;
        var currentModeField = typeof(MainViewModel).GetProperty("_mainModeCode", PrivateInstance)!;
        var currentFrequencyField = typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!;
        var currentFilterStateField = typeof(MainViewModel).GetField("_mainFilterState", PrivateInstance)!;
        var overrideFunctionField = typeof(MainViewModel).GetField("_encoderOverrideFunction", PrivateInstance)!;
        var publishOverrideEnded = typeof(MainViewModel).GetMethod("PublishFilterOverrideEnded", PrivateInstance)!;
        currentModeField.SetValue(model, '2');
        currentFrequencyField.SetValue(model, 14_074_000);
        currentFilterStateField.SetValue(model,
            new ReceiverFilterCatState(20, 200, false, 1950, true, 2500, -15m, 7));
        model.TuningSpectrumEnabled = true;
        var tuningSequence = ++sequence;
        var tuningOsd = CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.074 000", "MHz",
            tuningSequence, true, 14_074_000, '2');
        show.Invoke(service, new[] { tuningOsd });
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && window.FindControl<Grid>("TuningContent")!.IsVisible
            && window.FindControl<TextBlock>("TuningFrequencyText")!.Text == "14.074 000"
            && window.FindControl<TextBlock>("TuningFrequencyUnitText")!.Text == "MHz"
            && window.FindControl<TextBlock>("TuningFrequencyUnitText")!.FontSize == 15
            && ((ISolidColorBrush)window.FindControl<TextBlock>("TuningFrequencyUnitText")!.Foreground!).Color
                == Color.Parse("#A1B2C5"),
            "The extended tuning frame did not render the requested active frequency.");
        var getModeLabel = window.GetType().GetMethod("GetModeLabel", BindingFlags.Static | BindingFlags.NonPublic)!;
        Assert(Equals(getModeLabel.Invoke(null, new object[] { 'H' }), "C4FM-DN")
            && Equals(getModeLabel.Invoke(null, new object[] { 'I' }), "C4FM-VW"),
            "The tuning frame did not label the supported C4FM modes.");
        var tuningModeText = window.FindControl<TextBlock>("TuningModeText")!;
        var tuningMode = window.FindControl<Border>("TuningMode")!;
        var tuningHeader = window.FindControl<Grid>("TuningHeader")!;
        var availableModeTextWidth = tuningHeader.ColumnDefinitions[4].ActualWidth
            - tuningMode.Padding.Left - tuningMode.Padding.Right
            - tuningMode.BorderThickness.Left - tuningMode.BorderThickness.Right - 8;
        foreach (var (modeCode, label) in new[] { ('H', "C4FM-DN"), ('I', "C4FM-VW") })
        {
            tuningSequence++;
            show.Invoke(service, new[]
            {
                CreateOsdContent(typeof(MainViewModel), "Strojenie", "439.527 000", "MHz",
                    tuningSequence, true, 439_527_000, modeCode)
            });
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            tuningModeText.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            Assert(tuningModeText.Text == label && tuningModeText.FontSize < 22
                && tuningModeText.DesiredSize.Width <= availableModeTextWidth
                && tuningModeText.DesiredSize.Width <= tuningModeText.Bounds.Width + 0.5,
                $"The tuning frame did not shrink {label} enough to fit its modulation badge.");
        }
        tuningSequence++;
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.074 000", "MHz",
                tuningSequence, true, 14_074_000, '2')
        });
        Dispatcher.UIThread.RunJobs();
        Assert(tuningModeText.Text == "USB" && tuningModeText.FontSize == 22,
            "The tuning frame did not restore the normal font size for a short mode label.");
        var idleDeadlineField = serviceType.GetField("_idleDeadlineTimestamp", PrivateInstance)!;
        var savedDeadlineField = serviceType.GetField("_savedContentDeadlineTimestamp", PrivateInstance)!;
        var originalTuningDeadline = (long)idleDeadlineField.GetValue(service)!;
        var filterStateType = assembly.GetType("FTX1Control.Services.ReceiverFilterOsdState")!;
        var filterState = Activator.CreateInstance(filterStateType,
            new object?[] { 3000, 200, true, 1950, true, 2500, null, 7 })!;
        var filterSequence = tuningSequence + 1;
        void EndOverride(string function)
        {
            var sequenceField = typeof(MainViewModel).GetField("_encoderOsdSequence", PrivateInstance)!;
            sequenceField.SetValue(model, filterSequence);
            overrideFunctionField.SetValue(model, function);
            publishOverrideEnded.Invoke(model, new object?[] { function });
            filterSequence = (long)sequenceField.GetValue(model)!;
            overrideFunctionField.SetValue(model, null);
        }
        var filterWidthContent = CreateOsdContent(typeof(MainViewModel), "Filter bandwidth", "14.074 000", "MHz",
            filterSequence, true, 14_074_000, '2', filters: filterState,
            isFilterOverride: true, activeFilterParameter: "filter.width");
        show.Invoke(service, new[] { filterWidthContent });
        Dispatcher.UIThread.RunJobs();
        var tuningContent = window.FindControl<Grid>("TuningContent")!;
        var standardContent = window.FindControl<Grid>("StandardContent")!;
        void CheckRestoredTuningGeometry()
        {
            var rfVisible = window.FindControl<Border>("RfSpectrumBorder")!.IsVisible;
            Assert(window.Width == 820 && window.Height == (rfVisible ? 428 : 262)
                && tuningContent.RowDefinitions[1].Height == new GridLength(rfVisible ? 166 : 0),
                $"Ending Encoder Override restored incorrect geometry: size={window.Width}x{window.Height}, "
                + $"RF visible={rfVisible}, RF row={tuningContent.RowDefinitions[1].Height}.");
        }
        var widthValue = window.FindControl<TextBlock>("WidthText")!;
        var shiftValue = window.FindControl<TextBlock>("ShiftText")!;
        var idleTimer = serviceType.GetField("_idleTimer", PrivateInstance)!.GetValue(service)!;
        var activeWidthText = window.FindControl<TextBlock>("TuningFunctionName")!.Text;
        var notchText = window.FindControl<TextBlock>("NotchText")!.Text;
        var expectedNotchText = "1" + System.Globalization.CultureInfo.CurrentCulture.NumberFormat.NumberDecimalSeparator
            + "950 kHz";
        var widthColor = ((SolidColorBrush)widthValue.Foreground!).Color;
        var shiftColor = ((SolidColorBrush)shiftValue.Foreground!).Color;
        var idleTimerEnabled = (bool)idleTimer.GetType().GetProperty("IsEnabled")!.GetValue(idleTimer)!;
        Assert(window.IsVisible && tuningContent.IsVisible && !standardContent.IsVisible
            && activeWidthText == "Filter bandwidth" && notchText == expectedNotchText
            && widthColor == Color.Parse("#8ECFF5")
            && !shiftColor.Equals(Color.Parse("#8ECFF5")) && !idleTimerEnabled,
            $"Filter OSD state was incorrect: visible={window.IsVisible}, tuning={tuningContent.IsVisible}, "
            + $"standard={standardContent.IsVisible}, active={activeWidthText}, notch={notchText}, "
            + $"widthColor={widthColor}, shiftColor={shiftColor}, idle={idleTimerEnabled}.");
        var spectrumRequested = serviceType.GetProperty("IsOsdSpectrumRequested", PrivateInstance)!;
        Assert((bool)spectrumRequested.GetValue(service)!,
            "The shared spectrum stream stopped during a filter override.");
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Filter shift", "14.074 000", "MHz", ++filterSequence,
                true, 14_074_000, '2', filters: filterState, isFilterOverride: true,
                activeFilterParameter: "filter.shift")
        });
        Dispatcher.UIThread.RunJobs();
        Assert(ReferenceEquals(window, field.GetValue(service))
            && ((SolidColorBrush)shiftValue.Foreground!).Color == Color.Parse("#8ECFF5")
            && !((SolidColorBrush)widthValue.Foreground!).Color.Equals(Color.Parse("#8ECFF5")),
            "Filter rotation recreated the OSD or failed to move the active highlight.");

        currentFrequencyField.SetValue(model, 14_075_000);
        currentModeField.SetValue(model, '1');
        currentFilterStateField.SetValue(model,
            new ReceiverFilterCatState(1, -40, false, 1950, false, 2500, -15m, 7));
        EndOverride("filter.shift");
        Dispatcher.UIThread.RunJobs();
        var restoredSpectrum = window.FindControl<Control>("Spectrum")!;
        var spectrumType = assembly.GetType("FTX1Control.Views.SpectrumControl")!;
        var restoredFilters = spectrumType.GetField("_filters", PrivateInstance)!.GetValue(restoredSpectrum)!;
        CheckRestoredTuningGeometry();
        Assert(window.IsVisible && tuningContent.IsVisible && !standardContent.IsVisible
            && window.FindControl<TextBlock>("TuningFunctionName")!.Text == "Strojenie"
            && window.FindControl<TextBlock>("TuningFrequencyText")!.Text == "14.075 000"
            && window.FindControl<TextBlock>("TuningModeText")!.Text == "LSB"
            && widthValue.Text == "300 Hz" && window.FindControl<TextBlock>("ShiftText")!.Text == "-40 Hz"
            && window.FindControl<TextBlock>("NotchText")!.Text == "OFF"
            && window.FindControl<TextBlock>("ContourText")!.Text == "OFF"
            && ((SolidColorBrush)window.FindControl<TextBlock>("ContourText")!.Foreground!).Color
                == Color.Parse("#F5F8FC")
            && (char?)spectrumType.GetField("_modeCode", PrivateInstance)!.GetValue(restoredSpectrum) == '1'
            && !(bool)restoredFilters.GetType().GetProperty("ContourEnabled")!.GetValue(restoredFilters)!
            && (int?)restoredFilters.GetType().GetProperty("WidthHz")!.GetValue(restoredFilters) == 300
            && (long)idleDeadlineField.GetValue(service)! == originalTuningDeadline
            && (bool)spectrumRequested.GetValue(service)!,
            "Ending Encoder Override restored stale tuning, mode, filter, highlight, geometry, or timeout state.");

        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Filter bandwidth", "14.075 000", "MHz", ++filterSequence,
                true, 14_075_000, '1', filters: filterState, isFilterOverride: true,
                activeFilterParameter: "filter.width")
        });
        Dispatcher.UIThread.RunJobs();
        model.TuningSpectrumEnabled = false;
        Dispatcher.UIThread.RunJobs();
        Assert((bool)spectrumRequested.GetValue(service)!,
            "Disabling tuning spectrum stopped the shared stream during an active filter override.");
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Filter shift", "14.075 000", "MHz", ++filterSequence,
                true, 14_075_000, '1', filters: filterState, isFilterOverride: true,
                activeFilterParameter: "filter.shift")
        });
        Dispatcher.UIThread.RunJobs();
        EndOverride("filter.shift");
        Dispatcher.UIThread.RunJobs();
        CheckRestoredTuningGeometry();
        Assert(window.IsVisible && tuningContent.IsVisible && !standardContent.IsVisible
            && window.FindControl<TextBlock>("TuningFunctionName")!.Text == "Strojenie"
            && window.FindControl<TextBlock>("TuningFrequencyText")!.Text == "14.075 000"
            && (bool)spectrumRequested.GetValue(service)!,
            "Ending an override with automatic spectrum disabled did not restore the tuning spectrum.");

        model.DigitalNoiseReductionLevel = 2;
        var actionType = typeof(MainViewModel).GetNestedType("EncoderAction", BindingFlags.NonPublic)!;
        var createContent = typeof(MainViewModel).GetMethod("CreateEncoderOsdContent", PrivateInstance)!;
        var normalAction = Enum.Parse(actionType, "Normal");
        var dnrContent = createContent.Invoke(model, new object?[]
        {
            normalAction, "dnr.level", 0, null, ++filterSequence, false
        })!;
        show.Invoke(service, new[] { dnrContent });
        Dispatcher.UIThread.RunJobs();
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Filter width", "14.075 000", "MHz", ++filterSequence,
                true, 14_075_000, '1', filters: filterState, isFilterOverride: true,
                activeFilterParameter: "filter.width")
        });
        Dispatcher.UIThread.RunJobs();
        model.DigitalNoiseReductionLevel = 5;
        EndOverride("filter.width");
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && standardContent.IsVisible
            && window.FindControl<TextBlock>("ValueText")!.Text == "5",
            "Restoring a standard OSD reused a stale encoder value instead of refreshing it from the model.");

        model.TuningSpectrumEnabled = true;
        var expiredTuning = CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.075 000", "MHz",
            ++filterSequence, true, 14_075_000, '1');
        show.Invoke(service, new[] { expiredTuning });
        Dispatcher.UIThread.RunJobs();
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Filter contour", "14.075 000", "MHz", ++filterSequence,
                true, 14_075_000, '1', filters: filterState, isFilterOverride: true,
                activeFilterParameter: "filter.contour")
        });
        Dispatcher.UIThread.RunJobs();
        savedDeadlineField.SetValue(service, Stopwatch.GetTimestamp() - 1);
        EndOverride("filter.contour");
        Dispatcher.UIThread.RunJobs();
        Assert(!window.IsVisible && !(bool)idleTimer.GetType().GetProperty("IsEnabled")!.GetValue(idleTimer)!,
            "An expired tuning OSD was restarted after Encoder Override ended.");

        var tracker = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderKeyboardStateTracker")!;
        var updateKeyState = tracker.GetMethod("UpdateKeyState", BindingFlags.Static | BindingFlags.NonPublic)!;
        updateKeyState.Invoke(null, new object[] { 0x1B, true });
        Dispatcher.UIThread.RunJobs();
        Assert(!window.IsVisible, "Escape did not immediately hide the extended tuning frame.");
        updateKeyState.Invoke(null, new object[] { 0x1B, true });
        show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.074 000", "MHz",
            tuningSequence, true, 14_074_000, '2', true) });
        var spectrumUpdated = serviceType.GetMethod("OnSpectrumUpdated", PrivateInstance)!;
        spectrumUpdated.Invoke(service, new object[] { new[] { -75f, -80f }, 48000 });
        Dispatcher.UIThread.RunJobs();
        Assert(!window.IsVisible, "A repeated Escape or stale tuning event reopened the hidden OSD.");
        updateKeyState.Invoke(null, new object[] { 0x1B, false });
        show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Poziom DNR", "2", string.Empty,
            ++filterSequence) });
        updateKeyState.Invoke(null, new object[] { 0x1B, true });
        Dispatcher.UIThread.RunJobs();
        Assert(!window.IsVisible, "Escape did not immediately hide the standard OSD frame.");
        updateKeyState.Invoke(null, new object[] { 0x1B, false });

        show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Strojenie", "14.075 000", "MHz",
            ++filterSequence, true, 14_075_000, '1') });
        show.Invoke(service, new[] { CreateOsdContent(typeof(MainViewModel), "Filter bandwidth",
            "14.075 000", "MHz", ++filterSequence, true, 14_075_000, '1',
            filters: filterState, isFilterOverride: true, activeFilterParameter: "filter.width",
            encoderOverrideFunction: "filter.width") });
        Dispatcher.UIThread.RunJobs();
        overrideFunctionField.SetValue(model, "filter.width");
        typeof(MainViewModel).GetField("_encoderOsdSequence", PrivateInstance)!
            .SetValue(model, filterSequence);
        publishOverrideEnded.Invoke(model, new object?[] { "filter.width" });
        var handoffSequence = (long)typeof(MainViewModel)
            .GetField("_encoderOsdSequence", PrivateInstance)!.GetValue(model)! + 1;
        overrideFunctionField.SetValue(model, "main.volume");
        serviceType.GetMethod("OnEncoderFunctionUsed", PrivateInstance)!.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Głośność MAIN", "100", "%",
                handoffSequence, encoderOverrideFunction: "main.volume")
        });
        Dispatcher.UIThread.RunJobs();
        var lastContent = serviceType.GetField("_lastContent", PrivateInstance)!.GetValue(service)!;
        Assert(window.IsVisible && ReferenceEquals(window, field.GetValue(service))
            && !(bool)serviceType.GetField("_filterOverrideActive", PrivateInstance)!.GetValue(service)!
            && (string?)lastContent.GetType().GetProperty("EncoderOverrideFunction")!.GetValue(lastContent)
                == "main.volume",
            "Switching from a filter override to another override interrupted the OSD frame.");

        var savedContentField = serviceType.GetField("_savedContent", PrivateInstance)!;
        var filterReactivationSequence = handoffSequence + 1;
        show.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Filter bandwidth", "14.075 000", "MHz",
                filterReactivationSequence, true, 14_075_000, '1', filters: filterState,
                isFilterOverride: true, activeFilterParameter: "filter.width",
                encoderOverrideFunction: "filter.width")
        });
        Dispatcher.UIThread.RunJobs();
        var savedBeforeReactivation = savedContentField.GetValue(service);
        var osdSequenceField = typeof(MainViewModel).GetField("_encoderOsdSequence", PrivateInstance)!;
        osdSequenceField.SetValue(model, filterReactivationSequence);
        overrideFunctionField.SetValue(model, "filter.width");
        publishOverrideEnded.Invoke(model, new object?[] { "filter.width" });
        var filterShiftSequence = (long)osdSequenceField.GetValue(model)! + 1;
        overrideFunctionField.SetValue(model, "filter.shift");
        serviceType.GetMethod("OnEncoderFunctionUsed", PrivateInstance)!.Invoke(service, new[]
        {
            CreateOsdContent(typeof(MainViewModel), "Filter shift", "14.075 000", "MHz",
                filterShiftSequence, true, 14_075_000, '1', filters: filterState,
                isFilterOverride: true, activeFilterParameter: "filter.shift",
                encoderOverrideFunction: "filter.shift")
        });
        Dispatcher.UIThread.RunJobs();
        Assert((bool)serviceType.GetField("_filterOverrideActive", PrivateInstance)!.GetValue(service)!
            && ReferenceEquals(savedBeforeReactivation, savedContentField.GetValue(service)),
            "A rapid filter override reactivation replaced the OSD frame's original saved content.");

        osdSequenceField.SetValue(model, filterShiftSequence);
        publishOverrideEnded.Invoke(model, new object?[] { "filter.shift" });
        overrideFunctionField.SetValue(model, null);
        Dispatcher.UIThread.RunJobs();
        lastContent = serviceType.GetField("_lastContent", PrivateInstance)!.GetValue(service)!;
        Assert(!(bool)serviceType.GetField("_filterOverrideActive", PrivateInstance)!.GetValue(service)!
            && (string?)lastContent.GetType().GetProperty("EncoderOverrideFunction")!.GetValue(lastContent)
                == "main.volume",
            "Clearing a rapidly reactivated filter override did not restore the original OSD content.");
    }
    finally
    {
        ((IDisposable)service).Dispose();
        model.Dispose();
    }
    Console.WriteLine("Native encoder OSD checks passed.");
    return;
}

if (args.Contains("--encoder-shortcut-hold-pump-only"))
{
    Assert(OperatingSystem.IsWindows(), "The native OSD check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var serviceType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var tracker = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderKeyboardStateTracker")!;
    var update = tracker.GetMethod("UpdateKeyState", BindingFlags.Static | BindingFlags.NonPublic)!;
    var idleTimer = (DispatcherTimer)serviceType.GetField("_idleTimer", PrivateInstance)!.GetValue(service)!;
    using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(5));
    var checkTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
    Exception? failure = null;
    var checkedHold = false;
    void Key(int key, bool down) => update.Invoke(null, new object[] { key, down });
    checkTimer.Tick += (_, _) =>
    {
        checkTimer.Stop();
        try
        {
            var window = (Window?)serviceType.GetField("_window", PrivateInstance)!.GetValue(service);
            Assert(window?.IsVisible == true && !idleTimer.IsEnabled,
                "Holding the shortcut did not show the tuning OSD without a timeout.");
            Key(0xA0, false);
            Key(0x5B, false);
            Dispatcher.UIThread.Post(() =>
            {
                try
                {
                    Assert(window!.IsVisible && idleTimer.IsEnabled,
                        "Releasing the held shortcut did not start the OSD timeout.");
                    checkedHold = true;
                }
                catch (Exception exception) { failure = exception; }
                finally { cancellation.Cancel(); }
            });
        }
        catch (Exception exception)
        {
            failure = exception;
            cancellation.Cancel();
        }
    };
    try
    {
        Dispatcher.UIThread.Post(() =>
        {
            Key(0x5B, true);
            Key(0xA0, true);
            checkTimer.Start();
        });
        Dispatcher.UIThread.MainLoop(cancellation.Token);
        if (failure is not null) throw failure;
        Assert(checkedHold, "The native dispatcher did not complete the hold check.");
    }
    finally
    {
        checkTimer.Stop();
        ((IDisposable)service).Dispose();
        model.Dispose();
    }
    Console.WriteLine("Encoder shortcut hold checks with native dispatcher passed.");
    return;
}

if (args.Contains("--encoder-shortcut-hold-only"))
{
    Assert(OperatingSystem.IsWindows(), "The native OSD check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var model = CreateIsolatedModel();
    model.TuningOsdDurationSeconds = 1;
    var assembly = typeof(MainViewModel).Assembly;
    var serviceType = assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var tracker = assembly.GetType("FTX1Control.Services.EncoderKeyboardStateTracker")!;
    var update = tracker.GetMethod("UpdateKeyState", BindingFlags.Static | BindingFlags.NonPublic)!;
    var notifyEncoder = tracker.GetMethod("NotifyEncoderActivity", BindingFlags.Static | BindingFlags.NonPublic)!;
    var windowField = serviceType.GetField("_window", PrivateInstance)!;
    var idleTimer = (DispatcherTimer)serviceType.GetField("_idleTimer", PrivateInstance)!.GetValue(service)!;
    void Key(int key, bool down) => update.Invoke(null, new object[] { key, down });
    void Wait(int milliseconds)
    {
        Thread.Sleep(milliseconds);
        Dispatcher.UIThread.RunJobs();
    }

    try
    {
        Key(0x5B, true);
        Key(0xA0, true);
        Dispatcher.UIThread.RunJobs();
        Wait(400);
        var window = (Window?)windowField.GetValue(service);
        Assert(window?.IsVisible == true && !idleTimer.IsEnabled,
            $"Holding the shortcut did not open the tuning OSD without an idle timeout: "
            + $"window={window is not null}, visible={window?.IsVisible}, idle={idleTimer.IsEnabled}, "
            + $"hold={serviceType.GetField("_shortcutHoldActive", PrivateInstance)!.GetValue(service)}, "
            + $"timer={((DispatcherTimer)serviceType.GetField("_shortcutHoldTimer", PrivateInstance)!.GetValue(service)!).IsEnabled}.");
        Wait(1500);
        Assert(window!.IsVisible && !idleTimer.IsEnabled,
            "The tuning OSD disappeared while the shortcut remained held.");
        Key(0xA0, false);
        Key(0x5B, false);
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && idleTimer.IsEnabled,
            "Releasing the shortcut did not start the normal OSD timeout.");
        Wait(1200);
        Wait(200);
        Assert(!window.IsVisible, "The OSD did not close after the shortcut was released.");

        Key(0x5B, true);
        Key(0xA0, true);
        Key(0x53, true);
        Key(0x53, false);
        Dispatcher.UIThread.RunJobs();
        Wait(400);
        Assert(!window.IsVisible, "Another shortcut incorrectly opened the tuning OSD.");
        Key(0xA0, false);
        Key(0x5B, false);
        Dispatcher.UIThread.RunJobs();
        Assert(!window.IsVisible, "A cancelled shortcut opened the tuning OSD on release.");

        Key(0x5B, true);
        Key(0xA0, true);
        Key(0xA0, false);
        Key(0x5B, false);
        Dispatcher.UIThread.RunJobs();
        Assert(window.IsVisible && idleTimer.IsEnabled,
            "A short shortcut press did not open the tuning OSD on release.");
        Key(0x1B, true);
        Dispatcher.UIThread.RunJobs();
        Key(0x1B, false);

        Key(0x5B, true);
        Key(0xA0, true);
        Dispatcher.UIThread.RunJobs();
        Wait(400);
        Assert(window.IsVisible, "A second hold did not open the OSD.");
        notifyEncoder.Invoke(null, null);
        Dispatcher.UIThread.RunJobs();
        Assert(idleTimer.IsEnabled, "Encoder activity did not end the shortcut hold.");
        Key(0xA0, false);
        Key(0x5B, false);
        Dispatcher.UIThread.RunJobs();

        Key(0x1B, true);
        Dispatcher.UIThread.RunJobs();
        Key(0x1B, false);
        Assert(!window.IsVisible, "Escape did not close the OSD after a cancelled hold.");
        Key(0x5B, true);
        Key(0xA0, true);
        Dispatcher.UIThread.RunJobs();
        Wait(400);
        Key(0x1B, true);
        Dispatcher.UIThread.RunJobs();
        Assert(!window.IsVisible, "Escape did not close the OSD during a hold.");
        Key(0x1B, false);
        Key(0xA0, false);
        Key(0x5B, false);
        Dispatcher.UIThread.RunJobs();
        Assert(!window.IsVisible, "Releasing a cancelled hold reopened the OSD.");
    }
    finally
    {
        ((IDisposable)service).Dispose();
        model.Dispose();
    }
    Console.WriteLine("Encoder shortcut hold checks passed.");
    return;
}

if (args.Contains("--encoder-shortcut-only"))
{
    var tracker = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderKeyboardStateTracker")!;
    var configure = tracker.GetMethod("ConfigureTuningOsdShortcut", BindingFlags.Static | BindingFlags.NonPublic)!;
    var update = tracker.GetMethod("UpdateKeyState", BindingFlags.Static | BindingFlags.NonPublic)!;
    var notifyEncoder = tracker.GetMethod("NotifyEncoderActivity", BindingFlags.Static | BindingFlags.NonPublic)!;
    var suppressShortcut = tracker.GetMethod("SuppressNextTuningOsdShortcutPress", BindingFlags.Static | BindingFlags.NonPublic)!;
    var shortcutEvent = tracker.GetEvent("TuningOsdShortcutPressed", BindingFlags.Static | BindingFlags.NonPublic)!;
    var modifiersType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderModifiers")!;
    var shortcutCount = 0;
    Action shortcutHandler = () => shortcutCount++;
    shortcutEvent.GetAddMethod(true)!.Invoke(null, new object[] { shortcutHandler });
    void Key(int key, bool down) => update.Invoke(null, new object[] { key, down });
    var winShift = Enum.Parse(modifiersType, "Windows, Shift");
    try
    {
        configure.Invoke(null, new[] { winShift });
        Key(0x5B, true);
        Key(0xA0, true);
        Key(0xA0, true);
        Assert(shortcutCount == 0, "Win+Shift fired before its modifiers were released.");
        Key(0xA0, false);
        Key(0x5B, false);
        Assert(shortcutCount == 1, "Left Win+Shift did not fire exactly once on release.");

        Key(0x5C, true);
        Key(0xA1, true);
        Key(0x5C, false);
        Key(0xA1, false);
        Assert(shortcutCount == 2, "Right Win+Shift did not fire exactly once on release.");

        Key(0x5C, true);
        Key(0xA1, true);
        Key(0x53, true);
        Key(0x53, false);
        Key(0xA1, false);
        Key(0x5C, false);
        Assert(shortcutCount == 2, "Win+Shift+S incorrectly triggered the tuning OSD shortcut.");

        Key(0x5B, true);
        Key(0xA0, true);
        notifyEncoder.Invoke(null, null);
        Key(0x5B, false);
        Key(0xA0, false);
        Assert(shortcutCount == 2, "Encoder use did not cancel the modifier shortcut.");

        Key(0x5B, true);
        Key(0xA0, true);
        suppressShortcut.Invoke(null, null);
        Key(0xA0, false);
        Key(0x5B, false);
        Assert(shortcutCount == 2, "Releasing a held tuning OSD shortcut triggered the press again.");

        configure.Invoke(null, new[] { Enum.Parse(modifiersType, "None") });
        Key(0x5B, true);
        Key(0xA0, true);
        Key(0xA0, false);
        Key(0x5B, false);
        Assert(shortcutCount == 2, "The disabled modifier shortcut still fired.");
    }
    finally
    {
        configure.Invoke(null, new[] { Enum.Parse(modifiersType, "None") });
        shortcutEvent.GetRemoveMethod(true)!.Invoke(null, new object[] { shortcutHandler });
    }

    Console.WriteLine("Encoder modifier shortcut checks passed.");
    return;
}

if (args.Contains("--encoder-audio-health-only"))
{
    var assembly = typeof(MainViewModel).Assembly;
    var stateType = assembly.GetType("FTX1Control.Services.AudioCaptureState")!;
    var snapshotType = assembly.GetType("FTX1Control.Services.AudioCaptureSnapshot")!;
    var serviceType = assembly.GetType("FTX1Control.Services.AudioSpectrumService")!;
    var evaluate = serviceType.GetMethod("EvaluatePresentation", BindingFlags.Static | BindingFlags.NonPublic)!;
    var now = Stopwatch.GetTimestamp();
    object Snapshot(string state, long lastPcm, long lastFft, long started) =>
        Activator.CreateInstance(snapshotType,
            new[] { Enum.Parse(stateType, state), lastPcm, lastFft, started, 7L })!;
    object Presentation(object snapshot) => evaluate.Invoke(null, new[] { snapshot, (object)now })!;
    string Status(object value) => (string)value.GetType().GetProperty("Status")!.GetValue(value)!;
    double Opacity(object value) => (double)value.GetType().GetProperty("SpectrumOpacity")!.GetValue(value)!;

    var silentPcm = Presentation(Snapshot("Active", now - Stopwatch.Frequency, now - Stopwatch.Frequency / 10, now));
    Assert(Status(silentPcm) == string.Empty && Opacity(silentPcm) == 1,
        "Active PCM silence was reported as missing audio.");
    var temporaryFftGap = Presentation(Snapshot("Active", now, now - Stopwatch.Frequency, now));
    Assert(Status(temporaryFftGap) == string.Empty && Opacity(temporaryFftGap) == 1,
        "A temporary FFT gap cleared valid audio status or the last spectrum.");
    var staleFft = Presentation(Snapshot("Active", now, now - Stopwatch.Frequency * 3, now));
    Assert(Status(staleFft) == string.Empty && Math.Abs(Opacity(staleFft) - 0.5) < 0.02,
        "A stale FFT did not fade gradually while PCM remained active.");
    var missingPcm = Presentation(Snapshot("Active", now - Stopwatch.Frequency * 4,
        now - Stopwatch.Frequency * 3, now));
    Assert(Status(missingPcm) == "Brak sygnału audio",
        "A sustained absence of PCM did not produce the missing-audio status.");
    Assert(Status(Presentation(Snapshot("DeviceUnavailable", 0, 0, 0))) == "Urządzenie audio niedostępne"
        && Status(Presentation(Snapshot("CaptureError", 0, 0, 0))) == "Błąd przechwytywania audio"
        && Status(Presentation(Snapshot("NotConfigured", 0, 0, 0))) == "Brak urządzenia audio",
        "Distinct audio capture states were not presented separately.");

    var extract = serviceType.GetMethod("ExtractChannelSamples", BindingFlags.Static | BindingFlags.NonPublic)!;
    var pcmFormat = new WaveFormat(48000, 16, 2);
    var pcmBuffer = new byte[12];
    var left = (short)1234;
    var right = (short)-4321;
    for (var frame = 0; frame < 3; frame++)
    {
        var offset = frame * 4;
        BitConverter.GetBytes(left).CopyTo(pcmBuffer, offset);
        BitConverter.GetBytes(right).CopyTo(pcmBuffer, offset + 2);
    }
    var leftSamples = ((System.Collections.IEnumerable)extract.Invoke(null, new object[]
        { pcmBuffer, pcmBuffer.Length, pcmFormat, 0 })!).Cast<float>().ToArray();
    var rightSamples = ((System.Collections.IEnumerable)extract.Invoke(null, new object[]
        { pcmBuffer, pcmBuffer.Length, pcmFormat, 1 })!).Cast<float>().ToArray();
    Assert(leftSamples.Length == 3 && leftSamples.All(value => Math.Abs(value - left / 32768f) < 0.00001f),
        "PCM stereo extraction did not return only left-channel samples.");
    Assert(rightSamples.Length == 3 && rightSamples.All(value => Math.Abs(value - right / 32768f) < 0.00001f),
        "PCM stereo extraction did not return only right-channel samples.");

    var floatFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
    var floatBuffer = new byte[32 * 8];
    for (var i = 0; i < 32; i++)
    {
        var offset = i * 8;
        BitConverter.GetBytes((float)Math.Sin(2 * Math.PI * 1000 * i / 48000)).CopyTo(floatBuffer, offset);
        BitConverter.GetBytes((float)Math.Sin(2 * Math.PI * 2000 * i / 48000)).CopyTo(floatBuffer, offset + 4);
    }
    var floatLeft = ((System.Collections.IEnumerable)extract.Invoke(null, new object[]
        { floatBuffer, floatBuffer.Length, floatFormat, 0 })!).Cast<float>().ToArray();
    var floatRight = ((System.Collections.IEnumerable)extract.Invoke(null, new object[]
        { floatBuffer, floatBuffer.Length, floatFormat, 1 })!).Cast<float>().ToArray();
    Assert(floatLeft.Length == 32 && floatRight.Length == 32,
        "IEEE float stereo extraction lost complete frames.");

    var tempSettings = Path.Combine(Path.GetTempPath(), $"ftx1-audio-channel-{Guid.NewGuid():N}.json");
    try
    {
        var audioAssembly = typeof(MainViewModel).Assembly;
        var storeType = audioAssembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!;
        var settingsType = audioAssembly.GetType("FTX1Control.Services.EncoderTuningSettings")!;
        var store = Activator.CreateInstance(storeType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            null, new object[] { tempSettings }, null)!;
        var rightSettings = JsonSerializer.Deserialize("{\"AudioChannel\":1}", settingsType)!;
        storeType.GetMethod("Save", BindingFlags.Instance | BindingFlags.Public)!
            .Invoke(store, new[] { rightSettings });
        var loaded = storeType.GetMethod("Load", BindingFlags.Instance | BindingFlags.Public)!
            .Invoke(store, null)!;
        Assert((int)settingsType.GetProperty("AudioChannel")!.GetValue(loaded)! == 1,
            "The selected audio channel was not persisted and loaded.");
        File.WriteAllText(tempSettings, "{}");
        var legacyLoaded = storeType.GetMethod("Load", BindingFlags.Instance | BindingFlags.Public)!
            .Invoke(store, null)!;
        Assert((int)settingsType.GetProperty("AudioChannel")!.GetValue(legacyLoaded)! == 0,
            "Older settings files did not default to the left audio channel.");
    }
    finally
    {
        if (File.Exists(tempSettings)) File.Delete(tempSettings);
    }
    Console.WriteLine("Audio capture health checks passed.");
    return;
}

if (args.Contains("--encoder-spectrum-geometry-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseSkia()
        .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false }).SetupWithoutStarting();
    var spectrumType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.SpectrumControl")!;
    var create = spectrumType.GetMethod("CreateSpectrumGeometries", BindingFlags.Static | BindingFlags.NonPublic)!;
    (StreamGeometry Fill, StreamGeometry Line) Build(float[] samples) =>
        ((StreamGeometry Fill, StreamGeometry Line))create.Invoke(null,
            new object[] { samples, 8000, 3000, 10d, 120d, 110d, 100d })!;

    var (fill, line) = Build(new[] { -50f, -50f, 0f, -50f });
    var pen = new Pen(Brushes.White, 1.5);
    Assert(fill.FillContains(new Point(70, 80)) && fill.FillContains(new Point(20, 108))
        && fill.FillContains(new Point(120, 108))
        && !fill.FillContains(new Point(70, 30)) && !fill.FillContains(new Point(140, 100)),
        "Spectrum fill does not follow the curve down to the horizontal baseline.");
    Assert(line.StrokeContains(pen, new Point(50, 60)) && line.StrokeContains(pen, new Point(90, 10))
        && !line.StrokeContains(pen, new Point(10, 90)) && !line.StrokeContains(pen, new Point(130, 90))
        && !line.StrokeContains(pen, new Point(70, 110)),
        "Spectrum line contains baseline or closing edges, or does not follow the samples.");
    var (nextFill, nextLine) = Build(new[] { -100f, -100f, -100f, -100f });
    Assert(!nextFill.FillContains(new Point(70, 80)) && !nextLine.StrokeContains(pen, new Point(90, 10))
        && nextLine.StrokeContains(pen, new Point(70, 110)),
        "Spectrum geometry retained points from an earlier frame.");
    Console.WriteLine("Encoder spectrum geometry checks passed.");
    return;
}

if (args.Contains("--encoder-spectrum-preservation-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var spectrumType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Views.SpectrumControl")!;
    var spectrum = Activator.CreateInstance(spectrumType, true)!;
    var updateSpectrum = spectrumType.GetMethod("UpdateSpectrum", PrivateInstance)!;
    var updateOverlay = spectrumType.GetMethod("UpdateOverlay", PrivateInstance)!;
    var setStatus = spectrumType.GetMethod("SetAudioStatus", PrivateInstance)!;
    var hasSpectrum = spectrumType.GetProperty("HasSpectrum", PrivateInstance)!;
    var audioStatus = spectrumType.GetProperty("AudioStatus", PrivateInstance)!;
    updateSpectrum.Invoke(spectrum, new object[] { new[] { -100f, -100f, -96f }, 48000 });
    updateOverlay.Invoke(spectrum, new object?[] { '2', null });
    Assert((bool)hasSpectrum.GetValue(spectrum)! && (string)audioStatus.GetValue(spectrum)! == string.Empty,
        "Refreshing tuning/filter overlays discarded valid silent PCM spectrum data.");
    setStatus.Invoke(spectrum, new object[] { "Brak sygnału audio" });
    updateOverlay.Invoke(spectrum, new object?[] { '1', null });
    Assert((bool)hasSpectrum.GetValue(spectrum)!
        && (string)audioStatus.GetValue(spectrum)! == "Brak sygnału audio",
        "Updating the tuning overlay cleared spectrum data or its independent audio status.");
    Console.WriteLine("Encoder spectrum preservation checks passed.");
    return;
}

if (args.Contains("--encoder-keyboard-native-only"))
{
    Assert(OperatingSystem.IsWindows(), "The native keyboard check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var window = new Window();
    window.Show();
    Dispatcher.UIThread.RunJobs();

    var tracker = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderKeyboardStateTracker")!;
    var attach = tracker.GetMethod("Attach", BindingFlags.Static | BindingFlags.NonPublic)!;
    var detach = tracker.GetMethod("Detach", BindingFlags.Static | BindingFlags.NonPublic)!;
    var updateKeyState = tracker.GetMethod("UpdateKeyState", BindingFlags.Static | BindingFlags.NonPublic)!;
    var resynchronize = tracker.GetMethod("Resynchronize", BindingFlags.Static | BindingFlags.NonPublic)!;
    var isRegistered = tracker.GetField("_isRegistered", BindingFlags.Static | BindingFlags.NonPublic)!;
    var isGlobalKeyPressed = typeof(MainViewModel).GetMethod("IsGlobalKeyPressed", BindingFlags.Static | BindingFlags.NonPublic)!;
    try
    {
        attach.Invoke(null, new object[] { window });
        Assert((bool)isRegistered.GetValue(null)!, "Background keyboard input registration failed.");
        var escapeEvent = tracker.GetEvent("EscapePressed", BindingFlags.Static | BindingFlags.NonPublic)!;
        var escapeCount = 0;
        Action escapeHandler = () => escapeCount++;
        escapeEvent.GetAddMethod(true)!.Invoke(null, new object[] { escapeHandler });
        updateKeyState.Invoke(null, new object[] { 0x1B, true });
        updateKeyState.Invoke(null, new object[] { 0x1B, true });
        updateKeyState.Invoke(null, new object[] { 0x1B, false });
        Assert(escapeCount == 1, "Escape did not emit exactly one KeyDown event.");
        escapeEvent.GetRemoveMethod(true)!.Invoke(null, new object[] { escapeHandler });
        updateKeyState.Invoke(null, new object[] { 0xA2, true });
        Assert((bool)isGlobalKeyPressed.Invoke(null, new object[] { 0x11 })!,
            "The encoder did not read the tracked background Ctrl state.");
        resynchronize.Invoke(null, null);
        updateKeyState.Invoke(null, new object[] { 0xA2, false });
        Assert(!(bool)isGlobalKeyPressed.Invoke(null, new object[] { 0x11 })!,
            "The encoder kept a released Ctrl state.");
        detach.Invoke(null, new object[] { window });
        Assert(!(bool)isRegistered.GetValue(null)!, "Background keyboard input was not unregistered.");
    }
    finally
    {
        detach.Invoke(null, new object[] { window });
        window.Close();
        Dispatcher.UIThread.RunJobs();
    }

    Console.WriteLine("Native encoder keyboard checks passed.");
    return;
}

if (args.Contains("--cat-log-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    VerifyCatLogFolder();
    return;
}

if (args.Contains("--proc-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var connectionField = type.GetProperty("_catOperationsCancellation", PrivateInstance)!;
    var cancellation = new CancellationTokenSource();
    var writes = new ConcurrentQueue<int>();
    var apply = type.GetMethod("ApplyAutoInformation", PrivateInstance)!;
    var setOverride = type.GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
    var rotate = type.GetMethod("TryHandleEncoderOverride", PrivateInstance)!;
    var updateMode = type.GetMethod("UpdateMode", PrivateInstance)!;
    var controller = type.GetField("_radioApiController", PrivateInstance)!.GetValue(model)!;
    var stateEvent = controller.GetType().GetEvent("StateChanged")!;
    var snapshots = new List<string>();
    Action<object> capture = state => snapshots.Add(JsonSerializer.Serialize(state,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    var listener = Delegate.CreateDelegate(stateEvent.EventHandlerType!, capture.Target, capture.Method);
    stateEvent.AddEventHandler(controller, listener);
    void Receive(string frame) => apply.Invoke(model, new object[] { frame });
    (bool Success, bool? Active) SetOverride()
    {
        var outcome = setOverride.Invoke(model, new object[] { "proc.level" })!;
        return ((bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!,
            (bool?)outcome.GetType().GetProperty("EncoderOverrideActive")!.GetValue(outcome));
    }
    bool Activate() => SetOverride() is (true, true);
    void Turn(int direction) => Assert((bool)rotate.Invoke(model, new object[] { direction })!, "PROC did not consume encoder motion.");
    void Pump()
    {
        for (var i = 0; i < 400 && (bool)type.GetField("_processorChangeRunning", PrivateInstance)!.GetValue(model)!; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Dispatcher.UIThread.RunJobs();
        Assert(!(bool)type.GetField("_processorChangeRunning", PrivateInstance)!.GetValue(model)!, "PROC queue did not drain.");
    }
    try
    {
        connectionField.SetValue(model, cancellation);
        type.GetField("_setProcessorLevel", PrivateInstance)!.SetValue(model, new Action<int>(writes.Enqueue));
        model.IsConnected = true;
        model.TransmitVfo = 0;
        updateMode.Invoke(model, new object[] { 0, '2', "USB" });
        type.GetMethod("CancelFrequencyRefresh", PrivateInstance)!.Invoke(model, null);
        Assert(model.ProcessorLevel is null && model.ProcessorEnabled is null && !Activate(), "PROC default was treated as confirmed.");
        Receive("PR00");
        Assert(!Activate(), "PROC was available without a known level.");
        Receive("PL000");
        Assert(model.ProcessorEnabled == false && model.ProcessorLevel == 0 && Activate(),
            "The observed PR00/PL000 readback did not allow PROC adjustment from zero.");
        var describe = type.GetMethod("DescribeCatFrame", BindingFlags.Static | BindingFlags.NonPublic)!;
        var offDescription = (string)describe.Invoke(null, new object[] { "[RX] PR00;" })!;
        var onDescription = (string)describe.Invoke(null, new object[] { "[RX] PR01;" })!;
        var levelDescription = (string)describe.Invoke(null, new object[] { "[RX] PL000;" })!;
        Assert((offDescription.Contains("wyłączony", StringComparison.Ordinal) || offDescription.Contains("off", StringComparison.Ordinal))
            && (onDescription.Contains("włączony", StringComparison.Ordinal) || onDescription.Contains("on", StringComparison.Ordinal))
            && levelDescription.Contains("PROC", StringComparison.Ordinal)
            && !levelDescription.Contains("unrecognized", StringComparison.Ordinal)
            && !levelDescription.Contains("nierozpoznana", StringComparison.Ordinal),
            "Observed PROC readbacks were not described in the CAT log.");
        Turn(-1); Pump();
        Assert(writes.IsEmpty, "PROC moved below zero.");
        Turn(1); Pump();
        Assert(writes.SequenceEqual(new[] { 1 }) && model.ProcessorLevel == 1,
            $"PROC did not move from zero to one: writes={string.Join(",", writes)}, level={model.ProcessorLevel}, status={model.StatusMessage}.");
        Receive("PL001");
        Receive("PR01");
        Turn(-1); Pump();
        Assert(writes.SequenceEqual(new[] { 1, 0 }) && model.ProcessorLevel == 0, "PROC did not move from one to zero.");
        Receive("PL000");
        Receive("PR00");
        Turn(1); Pump();
        Assert(writes.SequenceEqual(new[] { 1, 0, 1 }) && model.ProcessorLevel == 1,
            "PROC override did not remain active after switching off.");
        Receive("PL001");
        Receive("PR01");
        writes.Clear();
        using (var started = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        {
            type.GetField("_setProcessorLevel", PrivateInstance)!.SetValue(model, new Action<int>(level =>
            {
                writes.Enqueue(level);
                if (level == 0)
                {
                    started.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("PROC write was not released.");
                }
            }));
            try
            {
                Turn(-1);
                for (var i = 0; i < 400 && !started.IsSet; i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(5);
                }
                Assert(started.IsSet, "PROC zero write did not start.");
                Turn(1);
                Receive("PL000");
                Receive("PR00");
            }
            finally { release.Set(); }
            Pump();
            Assert(writes.SequenceEqual(new[] { 0, 1 }) && model.ProcessorLevel == 1,
                "The OFF readback cancelled a queued adjustment back to ON.");
            type.GetField("_setProcessorLevel", PrivateInstance)!.SetValue(model, new Action<int>(writes.Enqueue));
        }
        Receive("PR01");
        writes.Clear();
        Receive("PL050");
        Assert(model.ProcessorLevel == 50 && model.ProcessorEnabled == true, "PROC initialization failed.");
        Assert(SetOverride() is (true, false)
            && !(bool)rotate.Invoke(model, new object[] { 1 })!,
            "Repeated PROC activation did not disable the override.");
        Assert(Activate(), "PROC could not be reactivated after toggling off.");
        Assert(snapshots.Any(json => json.Contains("\"processorLevel\":50"))
            && snapshots.Any(json => json.Contains("\"processorEnabled\":true")), "PROC CAT changes were not published.");
        type.GetField("_encoderOverrideDeadlineTimestamp", PrivateInstance)!.SetValue(model, 0L);
        Turn(1);
        Assert((long)type.GetField("_encoderOverrideDeadlineTimestamp", PrivateInstance)!.GetValue(model)! > Stopwatch.GetTimestamp(),
            "PROC motion did not renew the shared override timeout.");
        Turn(1); Turn(1); Pump();
        Assert(writes.SequenceEqual(new[] { 53 }) && model.ProcessorLevel == 53, "Fast PROC turns were lost or not coalesced.");
        Turn(-1); Pump();
        Assert(writes.Last() == 52 && model.ProcessorLevel == 52, "Counterclockwise PROC adjustment failed.");
        Receive("PL100");
        Turn(1); Pump();
        Assert(writes.Last() == 52, "PROC exceeded its upper bound.");
        Receive("PL001");
        Turn(-1); Pump();
        Assert(writes.Last() == 0 && model.ProcessorLevel == 0, "PROC did not send OFF at its lower bound.");
        Receive("PL000");
        Assert(model.ProcessorLevel == 0
            && Equals(type.GetField("_encoderOverrideFunction", PrivateInstance)!.GetValue(model), "proc.level"),
            "PROC OFF level was lost or the active override was disabled.");
        Turn(-1); Pump();
        Assert(writes.Last() == 0, "PROC moved below zero.");
        Receive("PL050");
        Receive("PR00");
        Assert(model.ProcessorEnabled == false
            && Equals(type.GetField("_encoderOverrideFunction", PrivateInstance)!.GetValue(model), "proc.level"),
            "PROC availability depended on the PR state.");
        Receive("PR01");
        Turn(1);
        updateMode.Invoke(model, new object[] { 0, '4', "FM" });
        type.GetMethod("CancelFrequencyRefresh", PrivateInstance)!.Invoke(model, null);
        Pump();
        Assert(writes.Last() == 0, "A pending PROC adjustment was sent outside SSB.");
        updateMode.Invoke(model, new object[] { 0, '2', "USB" });
        type.GetMethod("CancelFrequencyRefresh", PrivateInstance)!.Invoke(model, null);
        Assert(Activate(), "PROC could not be reactivated in SSB.");
        var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
        gate.Wait();
        try
        {
            Turn(1);
            for (var i = 0; i < 200 && type.GetField("_sendingProcessorLevel", PrivateInstance)!.GetValue(model) is null; i++)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Assert(type.GetField("_sendingProcessorLevel", PrivateInstance)!.GetValue(model) is not null,
                "PROC adjustment did not wait for the CAT gate.");
            updateMode.Invoke(model, new object[] { 0, '4', "FM" });
            type.GetMethod("CancelFrequencyRefresh", PrivateInstance)!.Invoke(model, null);
            updateMode.Invoke(model, new object[] { 0, '2', "USB" });
            type.GetMethod("CancelFrequencyRefresh", PrivateInstance)!.Invoke(model, null);
            Assert(Activate(), "PROC could not be reactivated while a stale write was queued.");
            Turn(1);
        }
        finally { gate.Release(); }
        Pump();
        Assert(writes.SequenceEqual(new[] { 53, 52, 0, 51 }) && model.ProcessorLevel == 51,
            "A stale queued adjustment survived a mode change or the new adjustment was lost.");
        updateMode.Invoke(model, new object[] { 0, '4', "FM" });
        type.GetMethod("CancelFrequencyRefresh", PrivateInstance)!.Invoke(model, null);
        Assert(!Activate(), "PROC was available outside SSB.");
        updateMode.Invoke(model, new object[] { 0, '1', "LSB" });
        type.GetMethod("CancelFrequencyRefresh", PrivateInstance)!.Invoke(model, null);
        Assert(Activate(), "PROC was unavailable in LSB.");
        var timer = (DispatcherTimer)type.GetField("_encoderOverrideTimer", PrivateInstance)!.GetValue(model)!;
        Assert(timer.IsEnabled, "PROC did not start the shared override timer.");
        type.GetField("_encoderOverrideDeadlineTimestamp", PrivateInstance)!.SetValue(model, 0L);
        type.GetMethod("ExpireEncoderOverrideIfNeeded", PrivateInstance)!.Invoke(model, null);
        Assert(!timer.IsEnabled && !(bool)rotate.Invoke(model, new object[] { 1 })!,
            "PROC override did not expire.");
        model.IsConnected = false;
        Assert(model.ProcessorLevel is null && model.ProcessorEnabled is null, "Disconnect retained PROC readings.");
        model.IsConnected = true;
        Assert(model.ProcessorLevel is null && model.ProcessorEnabled is null, "Reconnect published stale PROC readings.");
        Receive("PL025"); Receive("PR01");
        Assert(model.ProcessorLevel == 25 && model.ProcessorEnabled == true, "Reconnect did not resynchronize PROC.");
        Receive("PL001");
        Assert(Activate(), "PROC could not be activated after reconnect.");
        type.GetField("_setProcessorLevel", PrivateInstance)!.SetValue(model, new Action<int>(level =>
        {
            if (level != 0) throw new InvalidOperationException("Expected a PROC OFF request.");
            throw new InvalidDataException("PROC OFF not confirmed.");
        }));
        Turn(-1); Pump();
        Assert(model.ProcessorLevel is null && model.StatusMessage.Contains("PROC", StringComparison.Ordinal),
            "An unconfirmed PROC OFF was reported as zero or its error was hidden.");
        Receive("PL001");
        Assert(Activate(), "PROC could not be activated after resynchronization.");
        using (var readbackApplied = new ManualResetEventSlim())
        {
            type.GetField("_setProcessorLevel", PrivateInstance)!.SetValue(model, new Action<int>(level =>
            {
                if (level != 0) throw new InvalidOperationException("Expected a PROC OFF request.");
                Dispatcher.UIThread.Post(() =>
                {
                    Receive("PL050");
                    readbackApplied.Set();
                });
                if (!readbackApplied.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("PROC readback was not applied.");
                throw new InvalidDataException("PROC OFF not confirmed.");
            }));
            Turn(-1); Pump();
            Assert(model.ProcessorLevel == 50 && model.StatusMessage.Contains("PROC", StringComparison.Ordinal),
                "A failed PROC OFF discarded the newer confirmed radio level or hid the error.");
        }
        Console.WriteLine("PROC model and encoder checks passed.");
    }
    finally
    {
        cancellation.Cancel();
        stateEvent.RemoveEventHandler(controller, listener);
        model.Dispose();
    }
    return;
}

if (args.Contains("--vfo-swap-ai-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var type = typeof(MainViewModel);
    foreach (var scenario in new[] { "swap", "identical", "queued", "partial", "cancel" })
    {
        var model = CreateIsolatedModel();
        using var connection = new CancellationTokenSource();
        type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, connection);
        var cat = (CatSerialConnection)type.GetField("_cat", PrivateInstance)!.GetValue(model)!;
        var receive = (Action<string>)Delegate.CreateDelegate(typeof(Action<string>), model,
            type.GetMethod("OnAutoInformationReceived", PrivateInstance)!);
        cat.AutoInformationReceived += receive;
        var dispatch = typeof(CatSerialConnection).GetMethod("DispatchReceivedFrame", PrivateInstance)!;
        var writes = new List<string>();
        cat.CatFrameLogged += frame => { if (frame.StartsWith("[TX]", StringComparison.Ordinal)) writes.Add(frame); };
        var sends = 0;
        var main = 14_257_000;
        var sub = scenario == "identical" ? main : 439_527_000;
        var mainPin = new PinnedFrequencyViewModel(main, '2', "USB", () => { }, _ => { });
        var subPin = new PinnedFrequencyViewModel(sub, 'H', "C4FM-DN", () => { }, _ => { });
        model.MainPinnedFrequencies.Add(mainPin);
        model.SubPinnedFrequencies.Add(subPin);
        type.GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(model, main);
        type.GetProperty("_subFrequencyHz", PrivateInstance)!.SetValue(model, sub);
        type.GetMethod("SetAudioGainFromRadio", PrivateInstance)!.Invoke(model, new object[] { 0, 50 });
        type.GetMethod("SetAudioGainFromRadio", PrivateInstance)!.Invoke(model, new object[] { 1, 125 });
        type.GetField("_swapMainSub", PrivateInstance)!.SetValue(model, (Action)(() =>
        {
            Interlocked.Increment(ref sends);
            if (scenario == "cancel")
            {
                connection.Cancel();
                return;
            }
            foreach (var frame in new[]
            {
                $"FA{sub:D9}", $"IF00000{sub:D9}+000000H02002",
                "MD0H", "AG0125", "AG1050", "BC01",
                scenario == "partial" ? "OIinvalid" : $"OI00000{main:D9}+000000200002"
            })
            {
                if (scenario != "queued" && frame.StartsWith("AG", StringComparison.Ordinal)) continue;
                dispatch.Invoke(cat, new object[] { frame });
            }
        }));
        try
        {
            model.IsConnected = true;
            var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
            if (scenario == "queued") gate.Wait();
            var operation = (Task)type.GetMethod("SwapMainSubFromApiAsync", PrivateInstance)!
                .Invoke(model, Array.Empty<object>())!;
            if (scenario == "queued")
            {
                try
                {
                    receive("MD03");
                    Dispatcher.UIThread.RunJobs();
                    Assert((char?)type.GetProperty("_mainModeCode", PrivateInstance)!.GetValue(model) == '3'
                        && sends == 0, "A queued swap suppressed unrelated VFO updates.");
                }
                finally
                {
                    gate.Release();
                }
            }
            var clock = Stopwatch.StartNew();
            while (!operation.IsCompleted && clock.Elapsed < TimeSpan.FromSeconds(6))
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }
            Assert(operation.IsCompleted, $"The {scenario} swap did not finish.");
            operation.GetAwaiter().GetResult();
            var outcome = operation.GetType().GetProperty("Result")!.GetValue(operation)!;
            var success = (bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!;
            var error = (string?)outcome.GetType().GetProperty("ErrorCode")!.GetValue(outcome);
            Dispatcher.UIThread.RunJobs();
            Assert(sends == 1 && writes.Count == 0, "The swap sent extra CAT requests or repeated SV.");
            if (scenario is "swap" or "identical" or "queued")
            {
                Assert(success && (bool?)outcome.GetType().GetProperty("MainSubSwapped")!.GetValue(outcome) == true,
                    "Valid IF/OI Auto Information did not confirm the swap.");
                Assert((int?)type.GetProperty("_mainFrequencyHz", PrivateInstance)!.GetValue(model) == sub
                    && (int?)type.GetProperty("_subFrequencyHz", PrivateInstance)!.GetValue(model) == main
                    && (char?)type.GetProperty("_mainModeCode", PrivateInstance)!.GetValue(model) == 'H'
                    && (char?)type.GetProperty("_subModeCode", PrivateInstance)!.GetValue(model) == '2',
                    "The confirmed swap did not apply the radio-reported frequencies and modes.");
                Assert(model.MainPinnedFrequencies.Single().FrequencyHz == subPin.FrequencyHz
                    && model.MainPinnedFrequencies.Single().ModeCode == subPin.ModeCode
                    && model.SubPinnedFrequencies.Single().FrequencyHz == mainPin.FrequencyHz
                    && model.SubPinnedFrequencies.Single().ModeCode == mainPin.ModeCode,
                    $"The {scenario} swap moved pins more than once.");
                Assert(model.MainVolumeLevel == 125 && model.SubVolumeLevel == 50,
                    $"The {scenario} swap applied incorrect audio gains: {model.MainVolumeLevel}, {model.SubVolumeLevel}.");
            }
            else if (scenario == "partial")
            {
                Assert(!success && error == "confirmation_timeout"
                    && model.CanDismissStatusError, "Missing OI confirmation was not reported.");
                Assert((int?)type.GetProperty("_mainFrequencyHz", PrivateInstance)!.GetValue(model) == sub,
                    "The timeout discarded received VFO state.");
            }
            else
                Assert(!success && error == "radio_busy", "Connection cancellation was ignored.");

            Assert((int)type.GetField("_apiVfoSwapInProgressCount", PrivateInstance)!.GetValue(model)! == 0,
                "Swap cleanup left Auto Information suppressed.");
            receive("FB007100000");
            Dispatcher.UIThread.RunJobs();
            Assert((int?)type.GetProperty("_subFrequencyHz", PrivateInstance)!.GetValue(model) == 7_100_000,
                "VFO Auto Information was still suppressed after the swap.");
        }
        finally
        {
            cat.AutoInformationReceived -= receive;
            model.Dispose();
        }
    }
    Console.WriteLine("VFO swap Auto Information checks passed.");
    return;
}

if (args.Contains("--split-auto-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var window = new MainWindow();
    var model = CreateIsolatedModel();
    window.Show();
    Dispatcher.UIThread.RunJobs();
    window.DataContext = model;
    var indicator = window.FindControl<TextBlock>("SplitIndicator")!;
    var type = typeof(MainViewModel);
    var connectionField = type.GetProperty("_catOperationsCancellation", PrivateInstance)!;
    var connection = new CancellationTokenSource();
    connectionField.SetValue(model, connection);
    var controller = type.GetField("_radioApiController", PrivateInstance)!.GetValue(model)!;
    var stateEvent = controller.GetType().GetEvent("StateChanged")!;
    var snapshots = new List<bool>();
    Action<object> capture = state => snapshots.Add((bool)state.GetType().GetProperty("Split")!.GetValue(state)!);
    var listener = Delegate.CreateDelegate(stateEvent.EventHandlerType!, capture.Target, capture.Method);
    stateEvent.AddEventHandler(controller, listener);
    var received = type.GetMethod("OnAutoInformationReceived", PrivateInstance)!;
    void Receive(string frame)
    {
        Task.Run(() => received.Invoke(model, new object[] { frame })).GetAwaiter().GetResult();
        Dispatcher.UIThread.RunJobs();
    }
    try
    {
        type.GetField("_isInitializingSplit", PrivateInstance)!.SetValue(model, true);
        Receive("ST1");
        Assert(!indicator.IsVisible && snapshots.SequenceEqual(new[] { true }),
            "The initial ST response was not applied while the connection was initializing.");
        model.IsConnected = true;
        type.GetField("_isInitializingSplit", PrivateInstance)!.SetValue(model, false);
        Dispatcher.UIThread.RunJobs();
        Assert(indicator.IsVisible, "The UI did not show the initialized SPLIT state.");
        snapshots.Clear();
        Receive("ST0");
        Assert(!indicator.IsVisible && snapshots.SequenceEqual(new[] { false }),
            "An asynchronous ST0 frame did not update the UI and API.");
        Receive("ST0");
        Assert(snapshots.Count == 1, "An unchanged ST frame produced a duplicate API notification.");
        Receive("ST1");
        Assert(indicator.IsVisible && snapshots.SequenceEqual(new[] { false, true }),
            "An asynchronous ST1 frame did not update the UI and API.");
        Receive("ST2");
        Assert(indicator.IsVisible && snapshots.Count == 2 && model.CanDismissStatusError,
            "An invalid ST frame changed SPLIT or was not reported.");

        Task.Run(() => received.Invoke(model, new object[] { "ST0" })).GetAwaiter().GetResult();
        var newConnection = new CancellationTokenSource();
        connectionField.SetValue(model, newConnection);
        Dispatcher.UIThread.RunJobs();
        Assert(indicator.IsVisible && snapshots.Count == 2, "A stale frame from a previous connection was applied.");
        connection.Dispose();
        connection = newConnection;
        Receive("ST0");
        Assert(!indicator.IsVisible && snapshots.Last() == false, "The new connection did not accept ST frames.");

        model.DismissStatusError();
        var status = model.StatusMessage;
        using var pollingCancellation = new CancellationTokenSource();
        var polling = (Task)type.GetMethod("MonitorSettingConfirmationsAsync", PrivateInstance)!
            .Invoke(model, new object[] { pollingCancellation.Token })!;
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed < TimeSpan.FromMilliseconds(1600))
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        pollingCancellation.Cancel();
        for (var i = 0; i < 200 && !polling.IsCompleted; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        Assert(polling.IsCompletedSuccessfully && model.StatusMessage == status,
            $"The confirmation monitor did not stop cleanly or attempted a SPLIT CAT query: task={polling.Status}, before={status}, after={model.StatusMessage}");
        model.IsConnected = false;
        Receive("ST1");
        Assert(!indicator.IsVisible && !model.IsSplitActive, "An offline ST frame changed the visible SPLIT state.");
        Console.WriteLine("SPLIT Auto Information checks passed.");
    }
    finally
    {
        connection.Cancel();
        stateEvent.RemoveEventHandler(controller, listener);
        window.Close();
        model.Dispose();
    }
    return;
}

if (args.Contains("--pinned-override-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var type = typeof(MainViewModel);
    var writes = new ConcurrentQueue<(int Vfo, int Frequency, char Mode)>();
    var cancellation = new CancellationTokenSource();
    var gate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
    var controller = type.GetField("_radioApiController", PrivateInstance)!.GetValue(model)!;
    var stateEvent = controller.GetType().GetEvent("StateChanged")!;
    var snapshots = new List<string>();
    Action<object> capture = state => snapshots.Add(JsonSerializer.Serialize(state,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    var listener = Delegate.CreateDelegate(stateEvent.EventHandlerType!, capture.Target, capture.Method);
    stateEvent.AddEventHandler(controller, listener);
    var stateMethod = type.GetMethod("GetRadioApiState", PrivateInstance)!;
    var setOverride = type.GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
    var rotate = type.GetMethod("TryHandleEncoderOverride", PrivateInstance)!;
    var updateFrequency = type.GetMethod("UpdateFrequency", PrivateInstance)!;
    var updateMode = type.GetMethod("UpdateMode", PrivateInstance)!;
    var makePin = type.GetMethod("CreatePinnedFrequency", PrivateInstance)!;
    var running = type.GetField("_frequencyChangeRunning", PrivateInstance)!;
    void CancelRefresh() => type.GetMethod("CancelFrequencyRefresh", PrivateInstance)!.Invoke(model, null);
    void Pump()
    {
        for (var i = 0; i < 300 && (bool)running.GetValue(model)!; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(5);
        }
        CancelRefresh();
        Assert(!(bool)running.GetValue(model)!, "Pinned frequency queue did not drain.");
    }
    JsonDocument State() => JsonDocument.Parse(JsonSerializer.Serialize(stateMethod.Invoke(model, null),
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    PinnedFrequencyViewModel Pin(int vfo, int frequency, string callSign)
    {
        var pins = vfo == 0 ? model.MainPinnedFrequencies : model.SubPinnedFrequencies;
        var pin = (PinnedFrequencyViewModel)makePin.Invoke(model, new object[] { vfo, frequency, '2', "USB", pins, callSign })!;
        pins.Add(pin);
        return pin;
    }
    void Turn(int steps)
    {
        Assert((bool)rotate.Invoke(model, new object[] { steps })!, "PINS did not consume the encoder turn.");
        Pump();
    }
    void ExpectLast(int vfo, int frequency)
    {
        Assert(writes.TryPeek(out _) && writes.Last() == (vfo, frequency, '2'), $"Expected pin {vfo}/{frequency}.");
    }
    try
    {
        type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, cancellation);
        type.GetField("_setAndReadFrequencyAndMode", PrivateInstance)!.SetValue(model,
            new Func<int, int, char, int>((vfo, frequency, mode) =>
            {
                writes.Enqueue((vfo, frequency, mode));
                return frequency;
            }));
        model.IsConnected = true;
        model.TransmitVfo = 0;
        updateMode.Invoke(model, new object[] { 0, '2', "USB" });
        updateFrequency.Invoke(model, new object[] { 0, 7_000_000 });
        CancelRefresh();
        var outcome = setOverride.Invoke(model, new object[] { "pinnedFrequency.select" })!;
        Assert((bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)! && writes.IsEmpty,
            "Activating PINS changed frequency or was unavailable with an empty list.");
        type.GetField("_encoderOverrideDeadlineTimestamp", PrivateInstance)!.SetValue(model, 1L);
        Turn(1);
        Assert(writes.IsEmpty && (long)type.GetField("_encoderOverrideDeadlineTimestamp", PrivateInstance)!.GetValue(model)! > 1,
            "An empty list changed frequency or did not renew the timeout.");
        var a = Pin(0, 7_100_000, "SP1XYZ");
        Turn(1);
        ExpectLast(0, 7_100_000);
        var count = writes.Count;
        Turn(-1);
        Assert(writes.Count == count, "A single already-selected pin caused an unnecessary CAT write.");
        var b = Pin(0, 7_200_000, "K1ABC");
        var c = Pin(0, 7_300_000, "");
        Turn(1); ExpectLast(0, 7_200_000);
        Turn(1); ExpectLast(0, 7_300_000);
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedFrequencySelected").GetBoolean()
                && state.RootElement.GetProperty("pinnedCallSign").ValueKind == JsonValueKind.Null
                && state.RootElement.GetProperty("pinnedFrequencyValue").GetString() == "7.3",
                "A selected pin without a callsign was misreported.");
        Turn(1); ExpectLast(0, 7_100_000);
        Turn(-1); ExpectLast(0, 7_300_000);
        Turn(-1); ExpectLast(0, 7_200_000);
        b.CallSign = "N0CALL";
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedCallSign").GetString() == "N0CALL"
                && state.RootElement.GetProperty("pinnedFrequencyValue").GetString() == "N0CALL",
                "Callsign edit was not published.");
        Assert(snapshots.Any(json => json.Contains("\"pinnedCallSign\":\"N0CALL\"")), "Callsign edit did not notify clients.");
        var duplicate = Pin(0, 7_200_000, "DUPLICATE");
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedCallSign").GetString() == "N0CALL", "Duplicate pins did not use the first matching item.");
        model.MainPinnedFrequencies.Remove(duplicate);
        b.RemoveCommand.Execute(null);
        using (var state = State())
            Assert(!state.RootElement.GetProperty("pinnedFrequencySelected").GetBoolean()
                && state.RootElement.GetProperty("pinnedCallSign").ValueKind == JsonValueKind.Null
                && state.RootElement.GetProperty("pinnedFrequencyValue").ValueKind == JsonValueKind.Null
                && state.RootElement.GetProperty("pinnedFrequencyCount").GetInt32() == 2, "Removing a selected pin left stale state.");
        Turn(-1); ExpectLast(0, 7_300_000);
        updateFrequency.Invoke(model, new object[] { 0, 7_050_000 });
        CancelRefresh();
        Turn(1); ExpectLast(0, 7_100_000);
        updateFrequency.Invoke(model, new object[] { 0, 7_050_000 });
        CancelRefresh();
        Turn(-1); ExpectLast(0, 7_300_000);
        model.MainPinnedFrequencies.Move(1, 0);
        Assert(snapshots.Any(json => json.Contains("\"pinnedFrequencyRevision\"")), "Reordering did not publish list state.");
        Turn(1); ExpectLast(0, 7_100_000);
        snapshots.Clear();
        type.GetMethod("ApplyAutoInformation", PrivateInstance)!.Invoke(model, new object[] { "FA007300000" });
        CancelRefresh();
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedFrequencySelected").GetBoolean(),
                "A physical frequency update did not identify a pin.");
        Assert(snapshots.Any(json => json.Contains("\"pinnedFrequencySelected\":true")),
            "A physical CAT frame did not notify clients of the pin selection.");
        a.SelectCommand.Execute(null);
        Pump();
        ExpectLast(0, 7_100_000);
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedCallSign").GetString() == "SP1XYZ",
                "Selecting a pin in the UI did not update published state.");

        var d = Pin(0, 7_400_000, "W1AW");
        Turn(2); ExpectLast(0, 7_300_000);
        Turn(-2); ExpectLast(0, 7_100_000);
        var beforeRapidTurns = writes.Count;
        gate.Wait();
        try
        {
            rotate.Invoke(model, new object[] { 1 });
            rotate.Invoke(model, new object[] { 1 });
            rotate.Invoke(model, new object[] { 1 });
            using var state = State();
            Assert(state.RootElement.GetProperty("pinnedCallSign").GetString() == "SP1XYZ",
                "Unconfirmed queued pins were published as actual radio state.");
        }
        finally { gate.Release(); }
        Pump();
        ExpectLast(0, 7_100_000);
        Assert(writes.Count - beforeRapidTurns == 2, "Rapid turns were not coalesced into one active and one pending CAT operation.");
        var beforeRemoval = writes.Count;
        gate.Wait();
        try
        {
            rotate.Invoke(model, new object[] { 1 });
            model.MainPinnedFrequencies.Remove(d);
        }
        finally { gate.Release(); }
        Pump();
        Assert(writes.Count == beforeRemoval, "A removed queued pin was still written to CAT.");
        model.IsTransmitting = true;
        Turn(1);
        Assert(writes.Count == beforeRemoval, "PINS tuned the transmitting VFO.");
        model.IsTransmitting = false;

        var sub = Pin(1, 145_500_000, "SUB1");
        updateMode.Invoke(model, new object[] { 1, '2', "USB" });
        updateFrequency.Invoke(model, new object[] { 1, 145_000_000 });
        CancelRefresh();
        model.TransmitVfo = 1;
        Turn(1); ExpectLast(1, 145_500_000);
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedCallSign").GetString() == "SUB1"
                && state.RootElement.GetProperty("pinnedFrequencyCount").GetInt32() == 1, "SUB pin state was not independent.");
        model.IsConnected = false;
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedCallSign").ValueKind == JsonValueKind.Null
                && state.RootElement.GetProperty("pinnedFrequencyCount").ValueKind == JsonValueKind.Null
                && !state.RootElement.GetProperty("pinnedFrequencySelected").GetBoolean(), "Disconnected pin state was not cleared.");
        type.GetMethod("ClearRadioReadings", PrivateInstance)!.Invoke(model, null);
        model.IsConnected = true;
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedCallSign").ValueKind == JsonValueKind.Null
                && state.RootElement.GetProperty("pinnedFrequencyCount").ValueKind == JsonValueKind.Null,
                "Reconnect published a pin before the VFO and frequency were observed.");
        model.TransmitVfo = 1;
        updateMode.Invoke(model, new object[] { 1, '2', "USB" });
        updateFrequency.Invoke(model, new object[] { 1, 145_500_000 });
        CancelRefresh();
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedCallSign").GetString() == "SUB1", "Reconnect did not resynchronize pin state.");
        setOverride.Invoke(model, new object[] { "pinnedFrequency.select" });
        var timer = (DispatcherTimer)type.GetField("_encoderOverrideTimer", PrivateInstance)!.GetValue(model)!;
        Assert(timer.IsEnabled, "PINS did not start the existing override timer.");
        type.GetField("_encoderOverrideDeadlineTimestamp", PrivateInstance)!.SetValue(model, 0L);
        type.GetMethod("ExpireEncoderOverrideIfNeeded", PrivateInstance)!.Invoke(model, null);
        Assert(!timer.IsEnabled, "The override timer did not stop after expiration.");
        Assert(!(bool)rotate.Invoke(model, new object[] { 1 })!, "Expired PINS still consumed turns.");
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedCallSign").GetString() == "SUB1"
                && !state.RootElement.GetProperty("encoder").GetProperty("overrideActive").GetBoolean(),
                "Expiration changed the pin or did not clear override state.");

        snapshots.Clear();
        sub.CallSign = "  ";
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedCallSign").ValueKind == JsonValueKind.Null
                && state.RootElement.GetProperty("pinnedFrequencyValue").GetString() == "145.5",
                "Removing a callsign did not publish the frequency.");
        Assert(snapshots.Any(json => json.Contains("\"pinnedFrequencyValue\":\"145.5\"")),
            "Removing a callsign did not notify clients of the fallback.");
        sub.CallSign = "SUB1";
        using (var state = State())
            Assert(state.RootElement.GetProperty("pinnedFrequencyValue").GetString() == "SUB1",
                "A callsign did not take priority over the frequency.");

        var originalCulture = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("pl-PL");
            model.SubPinnedFrequencies.Clear();
            foreach (var (frequency, expected) in new[]
            {
                (3_739_500, "3.7395"), (14_230_000, "14.23"), (145_500_000, "145.5"),
                (7_000_000, "7"), (1, "0.000001"), (0, "0")
            })
            {
                var pin = Pin(1, frequency, "");
                snapshots.Clear();
                type.GetMethod("ApplyAutoInformation", PrivateInstance)!
                    .Invoke(model, new object[] { $"FB{frequency:D9}" });
                CancelRefresh();
                using (var state = State())
                    Assert(state.RootElement.GetProperty("pinnedFrequencyValue").GetString() == expected
                        && state.RootElement.GetProperty("pinnedCallSign").ValueKind == JsonValueKind.Null,
                        $"Unexpected PINS fallback for {frequency} Hz.");
                Assert(snapshots.Any(json => json.Contains($"\"pinnedFrequencyValue\":\"{expected}\"")),
                    $"Frequency fallback for {frequency} Hz was not published.");
                model.SubPinnedFrequencies.Remove(pin);
            }
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = originalCulture; }
        Console.WriteLine("Pinned frequency override checks passed.");
    }
    finally
    {
        cancellation.Cancel();
        stateEvent.RemoveEventHandler(controller, listener);
        model.Dispose();
    }
    return;
}

if (args.Contains("--radio-api-values-only"))
{
    var model = CreateIsolatedModel();
    var controller = typeof(MainViewModel).GetField("_radioApiController", PrivateInstance)!.GetValue(model)!;
    var stateChanged = controller.GetType().GetEvent("StateChanged")!;
    var snapshots = new List<object>();
    Action<object> capture = snapshots.Add;
    var listener = Delegate.CreateDelegate(stateChanged.EventHandlerType!, capture.Target, capture.Method);
    stateChanged.AddEventHandler(controller, listener);
    var apply = typeof(MainViewModel).GetMethod("ApplyAutoInformation", PrivateInstance)!;
    var getState = typeof(MainViewModel).GetMethod("GetRadioApiState", PrivateInstance)!;
    JsonDocument ReadState(object state) => JsonDocument.Parse(JsonSerializer.Serialize(state,
        new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase }));
    try
    {
        model.IsConnected = true;
        using (var state = ReadState(getState.Invoke(model, null)!))
            Assert(state.RootElement.GetProperty("transmitSide").ValueKind == JsonValueKind.Null,
                "Unknown transmit side was exposed as a known value.");
        snapshots.Clear();
        apply.Invoke(model, new object[] { "FT1" });
        using (var state = ReadState(snapshots[^1]))
            Assert(state.RootElement.GetProperty("transmitSide").GetString() == "SUB",
                "An unsolicited FT frame did not publish the transmit side.");
        model.IsTransmitting = true;
        var startToggle = typeof(MainViewModel).GetMethod("StartToggleTransmitSideFromApi", PrivateInstance)!;
        var blocked = startToggle.Invoke(model, null)!;
        Assert(!(bool)blocked.GetType().GetProperty("Accepted")!.GetValue(blocked)!
            && (string?)blocked.GetType().GetProperty("ErrorCode")!.GetValue(blocked) == "radio_transmitting",
            "Transmit side command was accepted while transmitting.");
        model.IsTransmitting = false;
        model.IsConnected = false;
        using (var state = ReadState(getState.Invoke(model, null)!))
            Assert(state.RootElement.GetProperty("transmitSide").ValueKind == JsonValueKind.Null,
                "Disconnected radio exposed a transmit side.");
        model.IsConnected = true;
        using (var initial = ReadState(getState.Invoke(model, null)!))
            foreach (var name in new[] { "mainRfGainLevel", "subRfGainLevel", "mainSquelchLevel", "subSquelchLevel" })
                Assert(initial.RootElement.GetProperty(name).ValueKind == JsonValueKind.Null,
                    $"{name} exposed an unconfirmed initialization value.");
        var functions = typeof(MainViewModel).GetMethod("GetEncoderFunctionsFromApi", PrivateInstance)!;
        using (var metadata = ReadState(functions.Invoke(model, null)!))
            Assert(metadata.RootElement.EnumerateArray().Where(item => item.GetProperty("id").GetString() is
                "main.rfGain" or "sub.rfGain" or "main.squelch" or "sub.squelch")
                .All(item => !item.GetProperty("available").GetBoolean()),
                "An uninitialized receiver function was available.");
        snapshots.Clear();
        apply.Invoke(model, new object[] { "NL0000" });
        apply.Invoke(model, new object[] { "RL003" });
        apply.Invoke(model, new object[] { "SS04-02.5" });
        Assert(snapshots.Count == 3, "CAT updates did not publish each changed parameter.");
        using (var state = ReadState(snapshots[^1]))
        {
            var data = state.RootElement;
            Assert(data.GetProperty("noiseBlankerLevel").GetInt32() == 0
                && !data.GetProperty("noiseBlankerEnabled").GetBoolean()
                && data.GetProperty("digitalNoiseReductionLevel").GetInt32() == 3
                && data.GetProperty("digitalNoiseReductionEnabled").GetBoolean()
                && data.GetProperty("dLevel").GetDecimal() == -2.5m,
                "CAT readings were not mapped correctly to API state.");
        }
        snapshots.Clear();
        model.NoiseBlankerLevel = 5;
        model.DigitalNoiseReductionLevel = 0;
        model.DLevel = 0m;
        model.MainVolumeLevel = 5;
        model.SubRfGainLevel = 130;
        Assert(snapshots.Count == 5, "Local adjustments did not publish API state.");
        using (var state = ReadState(snapshots[^1]))
        {
            var data = state.RootElement;
            Assert(data.GetProperty("noiseBlankerLevel").GetInt32() == 5
                && data.GetProperty("noiseBlankerEnabled").GetBoolean()
                && data.GetProperty("digitalNoiseReductionLevel").GetInt32() == 0
                && !data.GetProperty("digitalNoiseReductionEnabled").GetBoolean()
                && data.GetProperty("dLevel").GetDecimal() == 0m
                && data.GetProperty("mainVolumeLevel").GetDouble() == 5
                && data.GetProperty("subRfGainLevel").GetInt32() == 130,
                "Local adjustment values were not mapped correctly.");
        }
        using (var metadata = ReadState(functions.Invoke(model, null)!))
        {
            var nb = metadata.RootElement.EnumerateArray().Single(item => item.GetProperty("id").GetString() == "nb.level");
            Assert(nb.GetProperty("available").GetBoolean(), "NB at a known level was unavailable.");
        }
        var writes = new ConcurrentQueue<(int Vfo, int Level)>();
        typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
            .SetValue(model, new CancellationTokenSource());
        typeof(MainViewModel).GetField("_setAudioGain", PrivateInstance)!
            .SetValue(model, new Action<int, int>((vfo, level) => writes.Enqueue((vfo, level))));
        typeof(MainViewModel).GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!
            .Invoke(model, new object[] { "main.volume" });
        snapshots.Clear();
        Assert((bool)typeof(MainViewModel).GetMethod("TryHandleEncoderOverride", PrivateInstance)!
            .Invoke(model, new object[] { 1 })!, "Encoder override did not handle rotation.");
        Assert(snapshots.Count == 1, "Encoder rotation did not publish the updated value.");
        using (var state = ReadState(snapshots[0]))
            Assert(state.RootElement.GetProperty("mainVolumeLevel").GetDouble() == 10,
                "Encoder rotation published the wrong AF gain.");
        Assert(SpinWait.SpinUntil(() => !writes.IsEmpty, TimeSpan.FromSeconds(3))
            && writes.TryPeek(out var write) && write == (0, 10), "Encoder rotation did not write AF gain.");
        snapshots.Clear();
        foreach (var frame in new[] { "RG0000", "RG1255", "SQ0255", "SQ1000" })
            apply.Invoke(model, new object[] { frame });
        Assert(snapshots.Count == 4, "Receiver CAT frames did not publish independent values.");
        using (var receiver = ReadState(snapshots[^1]))
        {
            var state = receiver.RootElement;
            Assert(state.GetProperty("mainRfGainLevel").GetInt32() == 0
                && state.GetProperty("subRfGainLevel").GetInt32() == 255
                && state.GetProperty("mainSquelchLevel").GetInt32() == 255
                && state.GetProperty("subSquelchLevel").GetInt32() == 0,
                "Receiver CAT frames were mapped to the wrong side or lost boundary values.");
        }
        var versions = (int[])typeof(MainViewModel).GetField("_receiverLevelVersions", PrivateInstance)!.GetValue(model)!;
        var previousVersion = versions[0];
        apply.Invoke(model, new object[] { "RG0000" });
        Assert(versions[0] == previousVersion + 1 && snapshots.Count == 4,
            "An unchanged CAT observation did not supersede stale reads or caused a duplicate publication.");
        var semaphore = (SemaphoreSlim)typeof(MainViewModel).GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
        var connectionCancellation = (CancellationTokenSource)typeof(MainViewModel)
            .GetProperty("_catOperationsCancellation", PrivateInstance)!.GetValue(model)!;
        semaphore.Wait();
        try
        {
            foreach (var (function, field, steps, expected) in new[]
            {
                ("main.rfGain", "mainRfGainLevel", 1, 5),
                ("sub.rfGain", "subRfGainLevel", -1, 250),
                ("main.squelch", "mainSquelchLevel", -1, 250),
                ("sub.squelch", "subSquelchLevel", 1, 5)
            })
            {
                var result = typeof(MainViewModel).GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!
                    .Invoke(model, new object[] { function })!;
                Assert((bool)result.GetType().GetProperty("Success")!.GetValue(result)!,
                    $"{function} was unavailable after synchronization.");
                snapshots.Clear();
                Assert((bool)typeof(MainViewModel).GetMethod("TryHandleEncoderOverride", PrivateInstance)!
                    .Invoke(model, new object[] { steps })!, $"{function} did not handle encoder rotation.");
                Assert(snapshots.Count == 1, $"{function} did not publish its encoder adjustment.");
                using var updated = ReadState(snapshots[0]);
                Assert(updated.RootElement.GetProperty(field).GetInt32() == expected,
                    $"{function} published an incorrect encoder adjustment.");
            }
        }
        finally
        {
            connectionCancellation.Cancel();
            semaphore.Release();
        }
        model.IsConnected = false;
        using var offline = ReadState(getState.Invoke(model, null)!);
        foreach (var name in new[] { "noiseBlankerLevel", "noiseBlankerEnabled", "digitalNoiseReductionLevel",
            "digitalNoiseReductionEnabled", "dLevel", "mainVolumeLevel", "subRfGainLevel" })
            Assert(offline.RootElement.GetProperty(name).ValueKind == JsonValueKind.Null,
                $"{name} remained available after radio disconnection.");
        using var offlineMetadata = ReadState(functions.Invoke(model, null)!);
        Assert(offlineMetadata.RootElement.EnumerateArray().All(item => !item.GetProperty("available").GetBoolean()),
            "Encoder functions remained available after radio disconnection.");
        model.IsConnected = true;
        using (var reconnected = ReadState(getState.Invoke(model, null)!))
            foreach (var name in new[] { "mainRfGainLevel", "subRfGainLevel", "mainSquelchLevel", "subSquelchLevel" })
                Assert(reconnected.RootElement.GetProperty(name).ValueKind == JsonValueKind.Null,
                    $"{name} retained stale data after reconnection.");
        apply.Invoke(model, new object[] { "RG0064" });
        using var refreshed = ReadState(getState.Invoke(model, null)!);
        Assert(refreshed.RootElement.GetProperty("mainRfGainLevel").GetInt32() == 64
            && refreshed.RootElement.GetProperty("subRfGainLevel").ValueKind == JsonValueKind.Null,
            "Receiver state was not independently resynchronized after reconnection.");
        var oldVersions = (int[])versions.Clone();
        typeof(MainViewModel).GetMethod("ScheduleFrequencyRefresh", PrivateInstance)!
            .Invoke(model, new object[] { 1 });
        Assert(versions[0] == oldVersions[0] && versions[1] == oldVersions[1]
            && versions[2] == oldVersions[2] + 1 && versions[3] == oldVersions[3] + 1,
            "A SUB configuration change did not invalidate only the SUB in-flight reads.");
        typeof(MainViewModel).GetMethod("CancelFrequencyRefresh", PrivateInstance)!.Invoke(model, null);
    }
    finally
    {
        stateChanged.RemoveEventHandler(controller, listener);
        model.Dispose();
    }
    Console.WriteLine("Radio API value checks passed.");
    return;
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
    var settingsWindow = new SettingsWindow(model);
    settingsWindow.AttachOwner(window);
    settingsWindow.Show();
    typeof(SettingsWindow).GetMethod("SelectCategory", PrivateInstance)!
        .Invoke(settingsWindow, new object[] { "Fpga" });
    Dispatcher.UIThread.RunJobs();
    var fpgaSettings = settingsWindow.FindControl<ContentPresenter>("SettingsCategoryContent")!.Content as FpgaSettingsView
        ?? throw new InvalidOperationException("FPGA settings view is missing.");
    var tuneSelector = fpgaSettings.FindControl<ComboBox>("TuneColorSelector")
        ?? throw new InvalidOperationException("TUNE color selector is missing.");
    var frequencySelector = fpgaSettings.FindControl<ComboBox>("TuneFrequencyColorSelector")
        ?? throw new InvalidOperationException("TUNE frequency color selector is missing.");
    var bandGrid = tuneSelector.Parent as Grid
        ?? throw new InvalidOperationException("Band color grid is missing.");
    var colorSection = bandGrid.Parent as StackPanel
        ?? throw new InvalidOperationException("Display color section is missing.");
    var bandIndex = colorSection.Children.IndexOf(bandGrid);
    Assert(bandIndex >= 2
        && colorSection.Children[bandIndex - 2] is TextBlock headingLabel
        && headingLabel.Text == (LanguageService.IsEnglish ? "LCD display colors" : "Kolory wyświetlacza LCD")
        && colorSection.Children[bandIndex - 1] is Grid callsignGrid
        && callsignGrid.Children.OfType<TextBlock>().Any(label =>
            label.Text == (LanguageService.IsEnglish ? "Frequency color" : "Kolor częstotliwości"))
        && callsignGrid.Children.OfType<TextBlock>().Any(label =>
            label.Text == (LanguageService.IsEnglish ? "Suffix" : "Sufiks"))
        && ReferenceEquals(frequencySelector.Parent, bandGrid)
        && Grid.GetRow(tuneSelector) == 0 && Grid.GetRow(frequencySelector) == 1,
        "The callsign, frequency, and band color selectors are not in the expected order.");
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

if (args.Contains("--encoder-modifiers-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var settingsPath = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "encoder.json");
    var assembly = typeof(MainViewModel).Assembly;
    var storeType = assembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!;
    var modifierType = assembly.GetType("FTX1Control.Services.EncoderModifiers")!;
    var store = Activator.CreateInstance(storeType, settingsPath)!;
    var model = CreateModelWithStores(null, store);
    var pressedKeys = new HashSet<int>();
    var window = (MainWindow)Activator.CreateInstance(typeof(MainWindow), PrivateInstance, null,
        new object[] { new Func<int, bool>(pressedKeys.Contains) }, null)!;
    window.DataContext = model;
    var updateCandidate = typeof(EncoderModifierAssignmentViewModel).GetMethod("UpdateCandidate", PrivateInstance)!;
    var assign = typeof(EncoderModifierAssignmentViewModel).GetMethod("Assign", PrivateInstance)!;
    var step = typeof(MainViewModel).GetMethod("GetEncoderStepHz", PrivateInstance)!;
    var refresh = typeof(MainViewModel).GetMethod("RefreshEncoderDial", PrivateInstance)!;
    var encoderInput = typeof(MainViewModel).GetMethod("OnEncoderInput", PrivateInstance)!;
    var tracker = assembly.GetType("FTX1Control.Services.EncoderKeyboardStateTracker")!;
    var trackerRegistered = tracker.GetField("_isRegistered", BindingFlags.Static | BindingFlags.NonPublic)!;
    var keyStates = (bool[])tracker.GetField("KeyDownStates", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
    var wasRegistered = (bool)trackerRegistered.GetValue(null)!;
    var originalControl = keyStates[0x11];
    var originalWindows = keyStates[0x5C];
    var language = LanguageService.IsEnglish ? 1 : 0;
    void Candidate(int index, int flags) =>
        updateCandidate.Invoke(model.EncoderModifierAssignments[index], new[] { Enum.ToObject(modifierType, flags) });
    void Assign(int index) => assign.Invoke(model.EncoderModifierAssignments[index], null);
    int Step(bool alt, bool control, bool shift, bool windows) =>
        (int)step.Invoke(model, new object[] { alt, control, shift, windows })!;
    void Poll(params int[] pressed) =>
        refresh.Invoke(model, new object[] { new Func<int, bool>(pressed.Contains) });
    try
    {
        LanguageService.SetLanguage(0, savePreference: false);
        var powerTarget = typeof(MainViewModel).GetMethod("GetEncoderTxPowerTarget", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var (current, maximum, direction, expected) in new (int, int, int, int?)[]
        {
            (30, 100, 1, 50), (50, 100, -1, 30), (40, 100, 1, 50),
            (40, 100, -1, 30), (30, 49, 1, null), (50, 100, 1, 100),
            (100, 100, 1, null), (5, 100, -1, null)
        })
        {
            var actual = (int?)powerTarget.Invoke(null, new object[] { current, maximum, direction });
            Assert(actual == expected, $"Unexpected encoder power target for {current} W, limit {maximum} W, direction {direction}: {actual}.");
        }
        window.Width = window.MinWidth;
        window.Show();
        var settingsWindow = new SettingsWindow(model);
        settingsWindow.AttachOwner(window);
        settingsWindow.Show();
        typeof(SettingsWindow).GetMethod("SelectCategory", PrivateInstance)!
            .Invoke(settingsWindow, new object[] { "Keyboard" });
        Dispatcher.UIThread.RunJobs();
        var keyboardSettings = settingsWindow.FindControl<ContentPresenter>("SettingsCategoryContent")!.Content as KeyboardSettingsView
            ?? throw new InvalidOperationException("Keyboard settings view is missing.");
        var capture = typeof(KeyboardSettingsView).GetMethod("UpdateCapture", PrivateInstance)!;
        // The settings view reads the process-local tracker instead of MainWindow's injected key state.
        if (OperatingSystem.IsWindows()) trackerRegistered.SetValue(null, true);
        var items = keyboardSettings.FindControl<ItemsControl>("EncoderModifierAssignments")!;
        var fields = items.GetVisualDescendants().OfType<TextBox>().ToArray();
        var buttons = items.GetVisualDescendants().OfType<Button>().Where(button => (string?)button.Content == "Przypisz").ToArray();
        var clearButtons = items.GetVisualDescendants().OfType<Button>().Where(button => (string?)button.Content == "Wyczyść").ToArray();
        Assert(fields.Length == 5 && buttons.Length == 5 && clearButtons.Length == 5 && fields.All(field => field.IsReadOnly),
            "The five modifier fields, assign buttons, and clear buttons were not displayed.");
        Assert(fields[0].Text == "Alt" && fields[1].Text == "Ctrl" && fields[2].Text == "Ctrl + Alt"
            && fields[3].Text == "Alt + Shift" && fields[4].Text == "Ctrl + Shift",
            "Default modifier assignments were not displayed.");
        var shortcutField = keyboardSettings.FindControl<TextBox>("TuningOsdShortcutField")!;
        var shortcutActions = keyboardSettings.FindControl<Grid>("TuningOsdShortcutActions")!;
        var shortcutLabel = keyboardSettings.FindControl<TextBlock>("TuningOsdShortcutLabel")!;
        var settingsScrollViewer = settingsWindow.FindControl<ScrollViewer>("SettingsContentScrollViewer");
        var shortcutClearButton = keyboardSettings.FindControl<Button>("ClearTuningOsdShortcutButton")!;
        var shortcutResetButton = keyboardSettings.FindControl<Button>("ResetTuningOsdShortcutButton")!;
        var shortcutAssignButton = keyboardSettings.FindControl<Button>("AssignTuningOsdShortcutButton")!;
        var defaultButtons = items.GetVisualDescendants().OfType<Button>()
            .Where(button => (string?)button.Content == "Domyślne").ToArray();
        Assert(shortcutField.Text == "Win + Shift",
            "The default tuning OSD shortcut was not Win+Shift.");
        Assert(defaultButtons.Length == 5 && shortcutResetButton.Content?.ToString() == "Domyślne",
            "A default button was not displayed for every encoder modifier assignment.");
        Assert(ReferenceEquals(shortcutLabel.Parent, shortcutActions)
            && ReferenceEquals(shortcutField.Parent, shortcutActions)
            && ReferenceEquals(shortcutAssignButton.Parent, shortcutActions)
            && ReferenceEquals(shortcutClearButton.Parent, shortcutActions)
            && ReferenceEquals(shortcutResetButton.Parent, shortcutActions)
            && shortcutLabel.Bounds.Right <= shortcutField.Bounds.Left
            && shortcutField.Bounds.Right <= shortcutAssignButton.Bounds.Left
            && shortcutAssignButton.Bounds.Right <= shortcutClearButton.Bounds.Left
            && shortcutClearButton.Bounds.Right <= shortcutResetButton.Bounds.Left
            && shortcutResetButton.Bounds.Right <= shortcutActions.Bounds.Width + 0.1
            && settingsScrollViewer?.HorizontalScrollBarVisibility == ScrollBarVisibility.Disabled,
            "The tuning shortcut row was clipped or inconsistent at minimum window width.");
        var defaultFlags = new[] { 8, 10, 12, 8, 14 };
        var defaultTexts = new[] { "Alt", "Ctrl", "Ctrl + Alt", "Alt + Shift", "Ctrl + Shift" };
        for (var index = 0; index < defaultButtons.Length; index++)
        {
            Candidate(index, defaultFlags[index]);
            Assign(index);
            Assert(!model.HasEncoderModifiersError, $"Custom test modifier {index} could not be assigned.");
            defaultButtons[index].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert(model.EncoderModifierAssignments[index].ModifierText == defaultTexts[index],
                $"The default button did not restore encoder modifier assignment {index}.");
        }
        var shortcutAssignment = model.TuningOsdShortcutAssignment;
        updateCandidate.Invoke(shortcutAssignment, new[] { Enum.ToObject(modifierType, 10) });
        assign.Invoke(shortcutAssignment, null);
        Assert(!model.HasEncoderModifiersError && shortcutField.Text == "Ctrl + Win",
            "A custom tuning OSD shortcut could not be assigned.");
        var shortcutReload = CreateModelWithStores(null, store);
        try
        {
            Assert(shortcutReload.TuningOsdShortcutAssignment.ModifierText == "Ctrl + Win",
                "The custom tuning OSD shortcut was not persisted.");
        }
        finally { shortcutReload.Dispose(); }
        shortcutClearButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(shortcutField.Text == "Brak", "The tuning OSD shortcut could not be disabled.");
        shortcutResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(shortcutField.Text == "Win + Shift",
            "The tuning OSD shortcut could not be restored to Win+Shift.");
        updateCandidate.Invoke(shortcutAssignment, new[] { Enum.ToObject(modifierType, 4) });
        assign.Invoke(shortcutAssignment, null);
        Assert(model.HasEncoderModifiersError && shortcutField.Text == "Win + Shift",
            "A tuning OSD shortcut conflicting with an encoder function was accepted.");
        shortcutResetButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        shortcutClearButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        foreach (var (index, labels) in new[]
        {
            (0, new[] { "Szybkie (Hz)", "Normalne (Hz)", "Wolne (Hz)", "Precyzyjne (Hz)" }),
            (1, new[] { "Fast (Hz)", "Normal (Hz)", "Slow (Hz)", "Fine (Hz)" })
        })
        {
            LanguageService.SetLanguage(index, savePreference: false);
            Assert(new[] { "EncoderShiftStep", "EncoderNormalStep", "EncoderControlStep", "EncoderAltStep" }
                .Select(key => (string)Application.Current!.Resources[key]!).SequenceEqual(labels),
                "The precision labels were not localized correctly.");
            Assert((string?)clearButtons[0].Content == (index == 0 ? "Wyczyść" : "Clear"),
                "The clear button was not localized.");
        }
        LanguageService.SetLanguage(0, savePreference: false);
        Assert(fields[0].Focus(), "The modifier field could not receive focus.");
        var captureTimer = (DispatcherTimer)typeof(KeyboardSettingsView).GetField("_timer", PrivateInstance)!.GetValue(keyboardSettings)!;
        Assert(captureTimer.IsEnabled, "Modifier capture did not start on focus.");
        if (OperatingSystem.IsWindows())
        {
            keyStates[0x11] = true;
            keyStates[0x5C] = true;
            capture.Invoke(keyboardSettings, null);
        }
        else Candidate(0, 10);
        Assert(fields[0].Text == "Ctrl + Win", "The focused field did not show the current combination.");
        buttons[0].Focus();
        Assert(!captureTimer.IsEnabled && fields[0].Text == "Alt",
            "Modifier capture did not stop or restore the saved combination on focus loss.");
        keyStates[0x11] = false;
        keyStates[0x5C] = false;

        var savedSettingsBeforeInvalid = File.ReadAllText(settingsPath);
        Candidate(0, 0);
        Assign(0);
        Assert(model.HasEncoderModifiersError && File.ReadAllText(settingsPath) == savedSettingsBeforeInvalid
            && fields[0].Text == "Alt",
            "An empty combination was saved or not restored after rejection.");
        Candidate(0, 2);
        Assign(0);
        Assert(model.HasEncoderModifiersError && File.ReadAllText(settingsPath) == savedSettingsBeforeInvalid
            && Step(true, false, false, false) == 3000,
            "A duplicate combination was saved or applied.");

        fields[0].Focus();
        if (OperatingSystem.IsWindows())
        {
            keyStates[0x11] = true;
            keyStates[0x5C] = true;
            capture.Invoke(keyboardSettings, null);
        }
        else Candidate(0, 10);
        Assert(fields[0].Text == "Ctrl + Win", "Held modifiers were not shown in the field.");
        Assert(Step(false, true, false, true) == 0, "A preview changed the active assignment.");
        if (OperatingSystem.IsWindows())
        {
            buttons[0].Focus();
            buttons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }
        else
        {
            Assign(0);
            buttons[0].Focus();
        }
        keyStates[0x11] = false;
        keyStates[0x5C] = false;
        Assert(!model.HasEncoderModifiersError && File.Exists(settingsPath)
            && Step(false, true, false, true) == 3000 && Step(true, false, false, false) == 0,
            "Assign did not save and apply Ctrl+Win to fast tuning.");
        Candidate(1, 9); Assign(1);
        Candidate(2, 12); Assign(2);
        Candidate(3, 8); Assign(3);
        Candidate(4, 15); Assign(4);
        Assert(!model.HasEncoderModifiersError && Step(false, false, true, true) == 100
            && Step(true, false, false, true) == 10 && Step(false, false, false, false) == 500,
            "Custom fast, slow, fine, or normal tuning did not use the correct step.");
        Poll(0x5C, 0x11);
        Assert(model.EncoderDialText == "ENCODER: Strojenie szybkie", "ENCODER did not show a Windows-based assignment.");
        Poll(0x5B);
        Assert(model.EncoderDialText == "ENCODER: Głośność MAIN", "ENCODER did not show the reassigned MAIN volume.");
        Poll(0x5B, 0x10, 0x11, 0x12);
        Assert(model.EncoderDialText == "ENCODER: Głośność SUB", "ENCODER did not show the reassigned SUB volume.");
        Poll(0x5B, 0x41);
        Assert(model.EncoderDialText == "ENCODER: Nieaktywne", "Other keys did not block a Windows combination.");

        var saved = File.ReadAllText(settingsPath);
        Candidate(3, 10); Assign(3);
        Assert(model.HasEncoderModifiersError && File.ReadAllText(settingsPath) == saved
            && model.EncoderModifierAssignments[3].ModifierText == "Win",
            "A duplicate assignment replaced a saved combination.");
        model.EncoderNormalStepHz = "750";
        model.SaveEncoderTuningSettingsCommand.Execute(null);
        Assert(!model.HasEncoderTuningSettingsError && Step(false, true, false, true) == 3000,
            "Saving steps discarded modifier assignments.");
        var restored = CreateModelWithStores(null, store);
        try
        {
            Assert(restored.EncoderModifierAssignments.Select(item => item.ModifierText).SequenceEqual(
                new[] { "Ctrl + Win", "Win + Shift", "Alt + Win", "Win", "Ctrl + Alt + Win + Shift" })
                && restored.TuningOsdShortcutAssignment.ModifierText == "Brak"
                && (int)step.Invoke(restored, new object[] { false, false, false, false })! == 750,
                "Saved steps and modifier assignments were not restored.");
        }
        finally { restored.Dispose(); }

        var volumeWrites = new ConcurrentQueue<(int Vfo, int Level)>();
        var frequencyWrites = new ConcurrentQueue<(int Vfo, int Frequency)>();
        object StoreField(string name) => typeof(MainViewModel).GetField(name, PrivateInstance)!.GetValue(model)!;
        var volumeModel = (MainViewModel)Activator.CreateInstance(typeof(MainViewModel), PrivateInstance, null, new object?[]
        {
            StoreField("_catLogSettingsStore"), StoreField("_hfPowerWarningSettingsStore"),
            StoreField("_log4OmSettingsStore"), StoreField("_closeAfterPowerOffSettingsStore"),
            StoreField("_callsignSerialSettingsStore"),
            new Func<int, int, int>((vfo, frequency) => { frequencyWrites.Enqueue((vfo, frequency)); return frequency; }), store,
            new Action<int, int>((vfo, level) => volumeWrites.Enqueue((vfo, level)))
        }, null)!;
        typeof(MainViewModel).GetField("_setEncoderFrequency", PrivateInstance)!
            .SetValue(volumeModel, new Action<int, int>((vfo, frequency) => frequencyWrites.Enqueue((vfo, frequency))));
        void PollVolume(params int[] pressed) =>
            refresh.Invoke(volumeModel, new object[] { new Func<int, bool>(pressed.Contains) });
        try
        {
            typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
                .SetValue(volumeModel, new CancellationTokenSource());
            volumeModel.IsConnected = true;
            volumeModel.TransmitVfo = 0;
            typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(volumeModel, 7_100_000);
            var setOverride = typeof(MainViewModel).GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
            var clearOverride = typeof(MainViewModel).GetMethod("ClearEncoderOverrideFromApi", PrivateInstance)!;
            var overrideOutcome = setOverride.Invoke(volumeModel, new object[] { "sub.volume" })!;
            Assert((bool)overrideOutcome.GetType().GetProperty("Success")!.GetValue(overrideOutcome)!
                && volumeModel.EncoderDialText == "ENCODER: Głośność SUB",
                "The WebSocket-selected function was not shown in the DIAL footer.");
            PollVolume(0x5C, 0x11);
            Assert(volumeModel.EncoderDialText == "ENCODER: Strojenie szybkie",
                "The temporary function hid an active keyboard modifier assignment.");
            PollVolume();
            Assert(volumeModel.EncoderDialText == "ENCODER: Głośność SUB",
                "The temporary function was not restored in the DIAL footer after modifier release.");
            clearOverride.Invoke(volumeModel, null);
            Assert(volumeModel.EncoderDialText == "ENCODER: Strojenie",
                "Clearing the temporary function did not restore the default DIAL footer text.");
            volumeModel.MainVolumeLevel = 100;
            volumeModel.SubVolumeLevel = 100;
            encoderInput.Invoke(volumeModel, new object[] { 100, false, false, false, false, true });
            encoderInput.Invoke(volumeModel, new object[] { 100, true, true, true, false, true });
            Assert(volumeModel.MainVolumeLevel == 105 && volumeModel.SubVolumeLevel == 105,
                "Reassigned Windows combinations did not control MAIN and SUB volume.");
            encoderInput.Invoke(volumeModel, new object[] { 1, false, false, false, true, true });
            Assert(volumeModel.MainVolumeLevel == 105, "Another pressed key did not block volume adjustment.");
            encoderInput.Invoke(volumeModel, new object[] { 200, false, true, false, false, true });
            encoderInput.Invoke(volumeModel, new object[] { 2, false, true, false, true, true });
            for (var i = 0; i < 300 && volumeWrites.Count < 2; i++)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
            Assert(volumeWrites.Count == 2
                && volumeWrites.ToArray().SequenceEqual(new[] { (0, 105), (1, 105) }),
                "Reassigned Windows volume controls did not issue the expected CAT commands.");
            for (var i = 0; i < 300 && frequencyWrites.IsEmpty; i++)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(10);
            }
            Assert(frequencyWrites.ToArray().SequenceEqual(new[] { (0, 7_104_000) }),
                "The reassigned fast tuning combination did not issue the expected CAT command.");
        }
        finally { volumeModel.Dispose(); }

        LanguageService.SetLanguage(0, savePreference: false);
        clearButtons[0].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(!model.HasEncoderModifiersError && fields[0].Text == "Brak"
            && Step(false, true, false, true) == 0 && Step(false, false, false, false) == 750,
            "Clearing fast tuning did not disable its assignment or preserve normal tuning.");
        Poll(0x5C, 0x11);
        Assert(model.EncoderDialText == "ENCODER: Nieaktywne", "ENCODER retained a cleared assignment.");
        clearButtons[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert(fields[1].Text == "Brak" && Step(false, false, true, true) == 0,
            "A second assignment could not be cleared.");
        Candidate(2, 10); Assign(2);
        Assert(!model.HasEncoderModifiersError && Step(false, true, false, true) == 10,
            "The freed combination could not be assigned to another function.");
        model.EncoderNormalStepHz = "800";
        model.SaveEncoderTuningSettingsCommand.Execute(null);
        var cleared = CreateModelWithStores(null, store);
        try
        {
            Assert(!cleared.HasEncoderTuningSettingsError
                && cleared.EncoderModifierAssignments.Select(item => item.ModifierText).SequenceEqual(
                    new[] { "Brak", "Brak", "Ctrl + Win", "Win", "Ctrl + Alt + Win + Shift" })
                && (int)step.Invoke(cleared, new object[] { false, false, false, false })! == 800,
                "Cleared assignments or remaining settings were not restored.");
        }
        finally { cleared.Dispose(); }

        File.WriteAllText(settingsPath, "{\"FastModifiers\":2}");
        var invalid = CreateModelWithStores(null, store);
        try { Assert(invalid.HasEncoderTuningSettingsError, "Conflicting saved modifier assignments were accepted."); }
        finally { invalid.Dispose(); }
        File.WriteAllText(settingsPath, "{\"FastModifiers\":16}");
        invalid = CreateModelWithStores(null, store);
        try { Assert(invalid.HasEncoderTuningSettingsError, "Unknown saved modifier bits were accepted."); }
        finally { invalid.Dispose(); }
        var badStore = Activator.CreateInstance(storeType, Path.GetDirectoryName(settingsPath)!)!;
        var unavailable = CreateModelWithStores(null, badStore);
        try
        {
            var row = unavailable.EncoderModifierAssignments[0];
            updateCandidate.Invoke(row, new[] { Enum.ToObject(modifierType, 8) });
            assign.Invoke(row, null);
            Assert(unavailable.HasEncoderModifiersError && row.ModifierText == "Alt"
                && (int)step.Invoke(unavailable, new object[] { true, false, false, false })! == 3000,
                "A failed assignment save changed the active or displayed combination.");
            typeof(EncoderModifierAssignmentViewModel).GetMethod("Clear", PrivateInstance)!.Invoke(row, null);
            Assert(unavailable.HasEncoderModifiersError && row.ModifierText == "Alt"
                && (int)step.Invoke(unavailable, new object[] { true, false, false, false })! == 3000,
                "A failed clear changed the active or displayed combination.");
        }
        finally { unavailable.Dispose(); }
    }
    finally
    {
        keyStates[0x11] = originalControl;
        keyStates[0x5C] = originalWindows;
        trackerRegistered.SetValue(null, wasRegistered);
        LanguageService.SetLanguage(language, savePreference: false);
        window.Close();
        model.Dispose();
        if (File.Exists(settingsPath)) File.Delete(settingsPath);
        var directory = Path.GetDirectoryName(settingsPath)!;
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
    Console.WriteLine("Encoder modifier assignment checks passed.");
    return;
}

if (args.Contains("--ssb-layout-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    model.SdrSsbDetectionEnabled = true;
    model.BottomPanelModeIndex = 1;
    var window = new SettingsWindow(model) { Width = 1280, Height = 1000 };
    window.Show();
    void SelectCategory(string category)
    {
        window.FindControl<Button>(category + "Category")!
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
    }

    SelectCategory("Sdr");
    var sdr = window.FindControl<ContentPresenter>("SettingsCategoryContent")!.Content as SdrSettingsView
        ?? throw new InvalidOperationException("The SDR settings page is missing.");
    sdr.UpdateLayout();
    var tabs = sdr.GetVisualDescendants().OfType<TabControl>().Single();
    for (var index = 0; index < 3; index++)
    {
        tabs.SelectedIndex = index;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        sdr.UpdateLayout();
        Assert(tabs.SelectedItem is TabItem selectedTab && selectedTab.IsEnabled,
            $"SSB settings tab {index} did not become active.");
        Assert(tabs.GetVisualDescendants().OfType<Expander>().Any(expander => expander.IsVisible),
            $"SSB settings tab {index} did not render its sections.");
    }
    tabs.SelectedIndex = 0;
    Dispatcher.UIThread.RunJobs();
    window.UpdateLayout();
    sdr.UpdateLayout();

    var sensitivity = sdr.FindControl<NumericUpDown>("SdrSsbDetectionSensitivityInput")!;
    var preset = sdr.FindControl<ComboBox>("SdrSsbSensitivityPresetInput")!;
    preset.SelectedIndex = 3;
    sensitivity.ApplyTemplate();
    preset.ApplyTemplate();
    window.UpdateLayout();
    sdr.UpdateLayout();
    var numericTextBox = sensitivity.GetVisualDescendants().OfType<TextBox>()
        .FirstOrDefault(control => control.Name == "PART_TextBox")
        ?? throw new InvalidOperationException("The SSB NumericUpDown template did not provide its text box part.");
    var numericSpinner = sensitivity.GetVisualDescendants().OfType<Control>()
        .FirstOrDefault(control => control.Name == "PART_Spinner")
        ?? throw new InvalidOperationException("The SSB NumericUpDown template did not provide its spinner part.");
    Assert(numericTextBox.IsVisible && !string.IsNullOrWhiteSpace(numericTextBox.Text)
        && numericSpinner.IsVisible && numericSpinner.Bounds.Width > 0 && numericSpinner.Bounds.Height > 0,
        "The SSB NumericUpDown value or spinner is not visible after layout.");
    var selectedPreset = preset.SelectedItem as ComboBoxItem
        ?? throw new InvalidOperationException("The selected SSB preset has no ComboBoxItem container.");
    var selectedPresetText = selectedPreset.Content switch
    {
        string text => text,
        TextBlock textBlock => textBlock.Text,
        _ => selectedPreset.Content?.ToString()
    };
    var renderedPresetText = preset.GetVisualDescendants().OfType<TextBlock>()
        .FirstOrDefault(textBlock => textBlock.Text == selectedPresetText)
        ?? throw new InvalidOperationException("The selected SSB preset text was not rendered in the ComboBox.");
    Assert(preset.SelectedIndex == 3
        && selectedPresetText is "Weak signals (DX)" or "Słabe sygnały (DX)"
        && preset.Bounds.Width > 0 && preset.Bounds.Height > 0
        && renderedPresetText.Bounds.Width > 0
        && renderedPresetText.Bounds.Width >= renderedPresetText.DesiredSize.Width - 0.1,
        "The SSB preset ComboBox did not display its full selected item after layout.");
    Assert(Math.Abs(sensitivity.Bounds.Width - preset.Bounds.Width) < 0.1
        && sensitivity.Bounds.Height > 0 && preset.Bounds.Height > 0,
        "SSB input controls do not share the parameter column width or natural height.");
    Assert(sensitivity.HorizontalAlignment.ToString() == "Stretch"
        && sensitivity.VerticalAlignment.ToString() == "Center"
        && sensitivity.VerticalContentAlignment.ToString() == "Center"
        && preset.HorizontalAlignment.ToString() == "Stretch"
        && preset.VerticalAlignment.ToString() == "Center"
        && preset.VerticalContentAlignment.ToString() == "Center",
        "The SSB control alignments do not match the explicit local input styles.");

    var frame = sdr.GetVisualDescendants().OfType<Border>()
        .Single(border => border.Classes.Contains("ssb-detector-frame"));
    var firstExpander = tabs.GetVisualDescendants().OfType<Expander>().First();
    firstExpander.ApplyTemplate();
    window.UpdateLayout();
    var headerBackground = firstExpander.GetVisualDescendants().OfType<Border>()
        .FirstOrDefault(border => border.Name == "ToggleButtonBackground")
        ?? throw new InvalidOperationException("The Fluent Expander header template background was not found.");
    Assert(headerBackground.Background is ISolidColorBrush headerBrush
        && headerBrush.Color == Color.Parse("#1C3244"),
        "The Fluent Expander header template did not resolve its local SSB background resource.");
    Assert(firstExpander.Background is ISolidColorBrush contentBrush
        && contentBrush.Color == Color.Parse("#14212C")
        && firstExpander.BorderBrush is ISolidColorBrush contentBorderBrush
        && contentBorderBrush.Color == Color.Parse("#405462"),
        "The Fluent Expander content did not resolve its local SSB background and border resources.");
    foreach (var (key, color) in new[]
    {
        ("ExpanderHeaderBackground", "#1C3244"),
        ("ExpanderHeaderBackgroundPointerOver", "#254258"),
        ("ExpanderHeaderBackgroundPressed", "#193044"),
        ("ExpanderHeaderBackgroundDisabled", "#1C3244"),
        ("ExpanderHeaderForeground", "#C0DFF2"),
        ("ExpanderHeaderForegroundPointerOver", "#C0DFF2"),
        ("ExpanderHeaderForegroundPressed", "#C0DFF2"),
        ("ExpanderHeaderForegroundDisabled", "#90A5B7"),
        ("ExpanderHeaderBorderBrush", "#405462"),
        ("ExpanderHeaderBorderBrushPointerOver", "#405462"),
        ("ExpanderHeaderBorderBrushPressed", "#405462"),
        ("ExpanderHeaderBorderBrushDisabled", "#405462"),
        ("ExpanderChevronBackground", "#1C3244"),
        ("ExpanderChevronBackgroundPointerOver", "#254258"),
        ("ExpanderChevronBackgroundPressed", "#193044"),
        ("ExpanderChevronBackgroundDisabled", "#1C3244"),
        ("ExpanderChevronForeground", "#C0DFF2"),
        ("ExpanderChevronForegroundPointerOver", "#C0DFF2"),
        ("ExpanderChevronForegroundPressed", "#C0DFF2"),
        ("ExpanderChevronForegroundDisabled", "#90A5B7"),
        ("ExpanderContentBackground", "#14212C"),
        ("ExpanderContentBorderBrush", "#405462")
    })
    {
        Assert(frame.Resources[key] is ISolidColorBrush brush && brush.Color == Color.Parse(color),
            $"The local SSB FluentTheme resource '{key}' has an unexpected value.");
    }
    firstExpander.IsExpanded = false;
    Dispatcher.UIThread.RunJobs();
    window.UpdateLayout();
    Assert(headerBackground.Background is ISolidColorBrush collapsedBrush
        && collapsedBrush.Color == Color.Parse("#1C3244"),
        "The collapsed Fluent Expander header lost its SSB background.");
    firstExpander.IsExpanded = true;
    Dispatcher.UIThread.RunJobs();
    window.UpdateLayout();
    var headerPoint = headerBackground.TranslatePoint(
        new Point(headerBackground.Bounds.Width / 2, headerBackground.Bounds.Height / 2), window)
        ?? throw new InvalidOperationException("The Fluent Expander header could not be positioned in the window.");
    window.MouseMove(headerPoint);
    Dispatcher.UIThread.RunJobs();
    Assert(headerBackground.Background is ISolidColorBrush hoverBrush
        && hoverBrush.Color == Color.Parse("#254258"),
        "The Fluent Expander header did not resolve its SSB pointer-over color.");
    window.MouseDown(headerPoint, MouseButton.Left, RawInputModifiers.LeftMouseButton);
    Dispatcher.UIThread.RunJobs();
    Assert(headerBackground.Background is ISolidColorBrush pressedBrush
        && pressedBrush.Color == Color.Parse("#193044"),
        "The Fluent Expander header did not resolve its SSB pressed color.");
    window.MouseUp(headerPoint, MouseButton.Left, RawInputModifiers.None);
    Dispatcher.UIThread.RunJobs();

    string DescribeLayout(Control control)
    {
        var type = control.GetType();
        return $"Bounds={control.Bounds}, DesiredSize={control.DesiredSize}, "
            + $"HorizontalAlignment={control.HorizontalAlignment}, "
            + $"VerticalAlignment={control.VerticalAlignment}, "
            + $"HorizontalContentAlignment={type.GetProperty("HorizontalContentAlignment")?.GetValue(control)}, "
            + $"VerticalContentAlignment={type.GetProperty("VerticalContentAlignment")?.GetValue(control)}, "
            + $"Width={control.Width}, MinWidth={control.MinWidth}, MaxWidth={control.MaxWidth}, "
            + $"Height={control.Height}, MinHeight={control.MinHeight}, MaxHeight={control.MaxHeight}, "
            + $"Padding={type.GetProperty("Padding")?.GetValue(control)}, Margin={control.Margin}";
    }

    Console.WriteLine("SSB NumericUpDown: " + DescribeLayout(sensitivity));
    Console.WriteLine("SSB PART_TextBox: " + DescribeLayout(numericTextBox));
    Console.WriteLine("SSB PART_Spinner: " + DescribeLayout(numericSpinner));
    Console.WriteLine("SSB preset ComboBox: " + DescribeLayout(preset));

    SelectCategory("Fpga");
    var fpga = window.FindControl<ContentPresenter>("SettingsCategoryContent")!.Content as FpgaSettingsView
        ?? throw new InvalidOperationException("The FPGA settings page is missing.");
    fpga.UpdateLayout();
    var fpgaNumeric = fpga.GetVisualDescendants().OfType<NumericUpDown>()
        .Single(control => control.ShowButtonSpinner && control.AllowSpin
            && control.Minimum == 5 && control.Maximum == 30 && control.Increment == 5);
    fpgaNumeric.ApplyTemplate();
    window.UpdateLayout();
    fpga.UpdateLayout();
    var fpgaTextBox = fpgaNumeric.GetVisualDescendants().OfType<TextBox>()
        .FirstOrDefault(control => control.Name == "PART_TextBox")
        ?? throw new InvalidOperationException("The FPGA NumericUpDown template did not provide its text box part.");
    var fpgaSpinner = fpgaNumeric.GetVisualDescendants().OfType<Control>()
        .FirstOrDefault(control => control.Name == "PART_Spinner")
        ?? throw new InvalidOperationException("The FPGA NumericUpDown template did not provide its spinner part.");
    Assert(fpgaNumeric.IsEffectivelyEnabled && fpgaTextBox.IsVisible && fpgaSpinner.IsVisible
        && fpgaTextBox.Bounds.Height > 0 && fpgaSpinner.Bounds.Height > 0,
        "The FPGA NumericUpDown comparison control did not render its active template parts.");
    Console.WriteLine("FPGA NumericUpDown: " + DescribeLayout(fpgaNumeric));
    Console.WriteLine("FPGA PART_TextBox: " + DescribeLayout(fpgaTextBox));
    Console.WriteLine("FPGA PART_Spinner: " + DescribeLayout(fpgaSpinner));
    var sameNumericHeight = Math.Abs(sensitivity.Bounds.Height - fpgaNumeric.Bounds.Height) < 0.1
        && Math.Abs(sensitivity.DesiredSize.Height - fpgaNumeric.DesiredSize.Height) < 0.1;
    var sameTextBoxHeight = Math.Abs(numericTextBox.Bounds.Height - fpgaTextBox.Bounds.Height) < 0.1
        && Math.Abs(numericTextBox.DesiredSize.Height - fpgaTextBox.DesiredSize.Height) < 0.1;
    var sameSpinnerHeight = Math.Abs(numericSpinner.Bounds.Height - fpgaSpinner.Bounds.Height) < 0.1
        && Math.Abs(numericSpinner.DesiredSize.Height - fpgaSpinner.DesiredSize.Height) < 0.1;
    var naturalControlHeight = double.IsNaN(sensitivity.Height) && double.IsNaN(preset.Height);
    var centeredText = numericTextBox.GetType().GetProperty("VerticalContentAlignment")?
        .GetValue(numericTextBox) is { } textAlignment
        && Equals(textAlignment, sensitivity.VerticalContentAlignment);
    Console.WriteLine($"Layout comparisons: numericHeight={sameNumericHeight}, "
        + $"textBoxHeight={sameTextBoxHeight}, spinnerHeight={sameSpinnerHeight}, "
        + $"naturalHeight={naturalControlHeight}, centeredText={centeredText}");
    Assert(sameNumericHeight && sameTextBoxHeight && sameSpinnerHeight
        && naturalControlHeight && centeredText,
        "SSB NumericUpDown sizing or template-part dimensions differ from the working FPGA control.");
    window.Close();
    Console.WriteLine("SSB runtime layout checks passed.");
    return;
}

if (args.Contains("--ssb-narrowband-settings-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-narrowband-settings-" + Guid.NewGuid().ToString("N"));
    var settingsPath = Path.Combine(directory, "sdr.json");
    Directory.CreateDirectory(directory);
    var storeType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.SdrSpectrumSettingsStore")!;
    var store = Activator.CreateInstance(storeType, settingsPath)!;
    typeof(MainViewModel).GetField("_sdrSpectrumSettingsStore", PrivateInstance)!.SetValue(model, store);
    var previousLanguage = LanguageService.IsEnglish ? 1 : 0;
    var window = new SettingsWindow(model);
    try
    {
        window.Show();
        window.FindControl<Button>("SdrCategory")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        var view = (SdrSettingsView)window.FindControl<ContentPresenter>("SettingsCategoryContent")!.Content!;
        var control = view.FindControl<CheckBox>("SdrSsbContinuousNarrowbandRejectionCheckBox")!;
        var expander = view.FindControl<Expander>("SsbContinuousNarrowbandRejectionExpander")!;
        var scroll = view.FindControl<ScrollViewer>("SsbContinuousNarrowbandListScrollViewer")!;
        Assert(control.IsChecked == false, "Narrowband rejection is not disabled by default.");
        foreach (var languageIndex in new[] { 0, 1 })
        {
            LanguageService.SetLanguage(languageIndex, savePreference: false);
            Dispatcher.UIThread.RunJobs();
            Assert(Equals(((TextBlock)expander.Header!).Text, languageIndex == 0
                    ? "Eliminacja ciągłych emisji wąskopasmowych (eksperymentalna)"
                    : "Continuous narrowband signal rejection (experimental)")
                && Equals(control.Content, languageIndex == 0
                    ? "Włącz eliminację ciągłych emisji wąskopasmowych"
                    : "Enable continuous narrowband signal rejection"),
                "Narrowband section or checkbox label is not localized.");
        }
        Assert(scroll.MaxHeight == 200
            && scroll.VerticalScrollBarVisibility == Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            "Narrowband diagnostics list has incorrect scrolling bounds.");
        var encoderType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
        using var encoder = (IDisposable)Activator.CreateInstance(encoderType, new object[] { model })!;
        var worker = encoderType.GetField("_ssbDetector", PrivateInstance)!.GetValue(encoder)!;
        var recorder = encoderType.GetField("_ssbRecorder", PrivateInstance)!.GetValue(encoder)!;
        foreach (var enabled in new[] { true, false, true })
        {
            control.IsChecked = enabled;
            Dispatcher.UIThread.RunJobs();
            Assert(model.SdrSsbContinuousNarrowbandRejection == enabled, "Checkbox binding failed.");
            Assert(!model.SdrSsbAdjacentEmissionDetectionEnabled,
                "Narrowband rejection changed or required adjacent-emission detection.");
            var stored = storeType.GetMethod("Load")!.Invoke(store, null)!;
            Assert((bool)stored.GetType().GetProperty("SsbContinuousNarrowbandRejection")!.GetValue(stored)! == enabled,
                "Narrowband setting was not persisted.");
            var options = worker.GetType().GetField("_options", PrivateInstance)!.GetValue(worker)!;
            var radio = recorder.GetType().GetField("_radio", PrivateInstance)!.GetValue(recorder)!;
            var recordedOptions = radio.GetType().GetProperty("Options")!.GetValue(radio)!;
            foreach (var current in new[] { options, recordedOptions })
                Assert((bool)current.GetType().GetProperty("ContinuousNarrowbandRejection")!.GetValue(current)! == enabled,
                    "Narrowband setting was not applied live.");
        }
        control.IsChecked = false;
        model.SdrSsbAdjacentEmissionDetectionEnabled = true;
        Dispatcher.UIThread.RunJobs();
        Assert(!model.SdrSsbContinuousNarrowbandRejection,
            "Adjacent-emission detection enabled narrowband rejection.");
        model.SdrSsbAdjacentEmissionDetectionEnabled = false;
        control.IsChecked = true;
        view.FindControl<CheckBox>("SdrSsbDetectionEnabledCheckBox")!.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        view.FindControl<TabControl>("SsbDetectionSettingsTabs")!.SelectedIndex = 0;
        window.UpdateLayout();
        view.UpdateLayout();
        expander.IsExpanded = true;
        model.SdrSsbContinuousNarrowbandRejection = true;
        model.SdrSsbNarrowbandStatisticsText = "14,005,000 Hz; width 48 Hz; presence 100%; mask 14,004,976-14,005,024 Hz";
        model.SdrSsbNarrowbandCount = 1;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        view.UpdateLayout();
        Assert(scroll.Bounds.Height > 0 && scroll.Bounds.Height < 200
            && scroll.Extent.Height <= scroll.Viewport.Height,
            "Short diagnostics list did not size to its content.");
        model.SdrSsbNarrowbandStatisticsText = string.Join(Environment.NewLine,
            Enumerable.Range(0, 80).Select(index => $"{14_000_000 + index * 100} Hz; mask data"));
        model.SdrSsbNarrowbandCount = 80;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        view.UpdateLayout();
        Assert(scroll.Bounds.Height <= 200 && scroll.Bounds.Height > 0
            && scroll.Extent.Height > scroll.Viewport.Height,
            $"Long diagnostics list does not scroll within its maximum height: bounds={scroll.Bounds}, extent={scroll.Extent}, viewport={scroll.Viewport}, visible={scroll.IsEffectivelyVisible}, expanded={expander.IsExpanded}, window={window.Bounds}.");
        var initialWindowHeight = window.Bounds.Height;
        scroll.Offset = new Avalonia.Vector(0, 120);
        Dispatcher.UIThread.RunJobs();
        var savedOffset = scroll.Offset.Y;
        model.SdrSsbNarrowbandStatisticsText = string.Join(Environment.NewLine,
            Enumerable.Range(0, 120).Select(index => $"{14_000_000 + index * 100} Hz; updated mask data"));
        model.SdrSsbNarrowbandCount = 120;
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        view.UpdateLayout();
        Assert(Math.Abs(scroll.Offset.Y - savedOffset) < 0.1
            && Math.Abs(scroll.Bounds.Height - 200) < 0.1
            && Math.Abs(window.Bounds.Height - initialWindowHeight) < 0.1
            && model.SdrSsbNarrowbandScrollOffset.Y == scroll.Offset.Y,
            "Updating a capped diagnostics list changed its scroll position or settings window height.");
        Console.WriteLine("Narrowband settings checks passed.");
    }
    finally
    {
        window.Close();
        LanguageService.SetLanguage(previousLanguage, savePreference: false);
        Directory.Delete(directory, recursive: true);
    }
    return;
}

if (args.Contains("--sdr-settings-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var model = CreateIsolatedModel();
    var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-sdr-settings-" + Guid.NewGuid().ToString("N"));
    var settingsPath = Path.Combine(directory, "sdr.json");
    var storeType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.SdrSpectrumSettingsStore")!;
    Directory.CreateDirectory(directory);
    File.WriteAllText(settingsPath, "{\"Enabled\":true}");
    var store = Activator.CreateInstance(storeType, settingsPath)!;
    var oldSettings = storeType.GetMethod("Load")!.Invoke(store, null)!;
    Assert(!(bool)oldSettings.GetType().GetProperty("SsbDetectionEnabled")!.GetValue(oldSettings)!
        && !(bool)oldSettings.GetType().GetProperty("SsbContinuousNarrowbandRejection")!.GetValue(oldSettings)!
        && (int)oldSettings.GetType().GetProperty("SsbDetectionSensitivity")!.GetValue(oldSettings)! == 50
        && !(bool)oldSettings.GetType().GetProperty("SsbExperimentalSensitivityEnabled")!.GetValue(oldSettings)!
        && (double)oldSettings.GetType().GetProperty("SsbLevelExponent")!.GetValue(oldSettings)! == 1
        && (double)oldSettings.GetType().GetProperty("SsbMinimumMatchScore")!.GetValue(oldSettings)! == 0.18
        && oldSettings.GetType().GetProperty("SsbTemporal")!.GetValue(oldSettings)!.GetType()
            .GetProperty("Mode")!.GetValue(oldSettings.GetType().GetProperty("SsbTemporal")!.GetValue(oldSettings))!.ToString() == "Disabled"
        && oldSettings.GetType().GetProperty("SsbAggregation")!.GetValue(oldSettings)!.ToString() == "Percentile75"
        && (double)oldSettings.GetType().GetProperty("SsbHistorySeconds")!.GetValue(oldSettings)! == 3
        && (double)oldSettings.GetType().GetProperty("SsbHoldSeconds")!.GetValue(oldSettings)! == 5
        && !(bool)oldSettings.GetType().GetProperty("SsbDiagnosticsEnabled")!.GetValue(oldSettings)!
        && (double)oldSettings.GetType().GetProperty("SsbMinimumBandwidthHz")!.GetValue(oldSettings)! == 2500
        && (double)oldSettings.GetType().GetProperty("SsbMaximumBandwidthHz")!.GetValue(oldSettings)! == 3500
        && (double)oldSettings.GetType().GetProperty("SsbSmoothingHz")!.GetValue(oldSettings)! == 200
        && (double)oldSettings.GetType().GetProperty("SsbMinimumEdgeProminenceDb")!.GetValue(oldSettings)! == 3
        && (double)oldSettings.GetType().GetProperty("SsbRequiredAsymmetryDb")!.GetValue(oldSettings)! == 2
        && (double)oldSettings.GetType().GetProperty("SsbLeakageTolerancePercent")!.GetValue(oldSettings)! == 60
        && (double)oldSettings.GetType().GetProperty("SsbCarrierOffsetHz")!.GetValue(oldSettings)! == 0
        && (bool)oldSettings.GetType().GetProperty("SsbSuppressionEnabled")!.GetValue(oldSettings)!
        && (bool)oldSettings.GetType().GetProperty("SsbDirectionalTrackingEnabled")!.GetValue(oldSettings)!
        && (int)oldSettings.GetType().GetProperty("SsbDirectionalTrackingStrength")!.GetValue(oldSettings)! == 50
        && (int)oldSettings.GetType().GetProperty("SsbMinimumSeparationHz")!.GetValue(oldSettings)! == 0
        && oldSettings.GetType().GetProperty("SsbDiagnosticView")!.GetValue(oldSettings)!.ToString() == "MatchScore",
        "Existing SDR settings did not retain the default SSB detection settings.");
    var settingsRecord = oldSettings.GetType();
    var clone = settingsRecord.GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;
    var invalidExponent = clone.Invoke(oldSettings, null)!;
    var exponentProperty = settingsRecord.GetProperty("SsbLevelExponent")!;
    exponentProperty.SetValue(invalidExponent, 0.33);
    var isValidSettings = storeType.GetMethod("IsValid", BindingFlags.Static | BindingFlags.Public)!;
    Assert(!(bool)isValidSettings.Invoke(null, new[] { invalidExponent })!,
        "Settings validation accepted a level exponent outside the 0.05 step.");
    var invalidFloor = clone.Invoke(oldSettings, null)!;
    settingsRecord.GetProperty("SsbMinimumMatchScore")!.SetValue(invalidFloor, 0.115);
    Assert(!(bool)isValidSettings.Invoke(null, new[] { invalidFloor })!,
        "Settings validation accepted a minimum MatchScore outside the 0.01 step.");
    foreach (var invalidStrength in new[] { -1, 101 })
    {
        File.WriteAllText(settingsPath, $"{{\"Enabled\":true,\"SsbDirectionalTrackingStrength\":{invalidStrength}}}");
        var invalidSettings = storeType.GetMethod("Load")!.Invoke(store, null)!;
        Assert(!(bool)invalidSettings.GetType().GetProperty("Enabled")!.GetValue(invalidSettings)!
            && (int)invalidSettings.GetType().GetProperty("SsbDirectionalTrackingStrength")!.GetValue(invalidSettings)! == 50,
            "Out-of-range directional strength was accepted from settings.");
    }
    typeof(MainViewModel).GetField("_sdrSpectrumSettingsStore", PrivateInstance)!
        .SetValue(model, store);
    var window = new SettingsWindow(model);
    var language = LanguageService.IsEnglish ? 1 : 0;
    try
    {
        window.Show();
        void Select(string category)
        {
            window.FindControl<Button>(category + "Category")!
                .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
        }
        SdrSettingsView GetSdrView() =>
            window.FindControl<ContentPresenter>("SettingsCategoryContent")!.Content as SdrSettingsView
            ?? throw new InvalidOperationException("The SDR settings page is missing.");

        foreach (var languageIndex in new[] { 0, 1 })
        {
            LanguageService.SetLanguage(languageIndex, savePreference: false);
            Select("Sdr");
            var title = languageIndex == 0 ? "Integracja z SDR" : "SDR integration";
            Assert(Equals(window.FindControl<Button>("SdrCategory")!.Content, title)
                && window.FindControl<Button>("SdrCategory")!.Classes.Contains("selected")
                && window.FindControl<TextBlock>("CategoryTitle")!.Text == title
                && ReferenceEquals(GetSdrView().DataContext, model)
                && GetSdrView().GetVisualDescendants().OfType<TextBlock>()
                    .Any(text => text.Text == "SDRUno FTX1SpectrumBridge"),
                "The SDR category did not navigate to the correctly titled and bound bridge page.");
            Assert(Equals(GetSdrView().FindControl<CheckBox>("SdrSsbDetectionEnabledCheckBox")!.Content,
                languageIndex == 0 ? "Wykrywanie transmisji SSB" : "Detect SSB transmissions"),
                "The SSB detection setting is not localized.");
            Assert(Equals(GetSdrView().FindControl<CheckBox>("SdrSsbDiagnosticsCheckBox")!.Content,
                languageIndex == 0 ? "Wykres diagnostyczny SSB" : "SSB diagnostic graph"),
                "The SSB diagnostic setting is not localized.");
            Assert(Equals(GetSdrView().FindControl<CheckBox>("SdrSsbDirectionalTrackingEnabledCheckBox")!.Content,
                languageIndex == 0 ? "Kierunkowa stabilizacja nośnej SSB" : "Directional SSB carrier stabilization"),
                "The directional tracking setting is not localized.");
            Assert(Equals(GetSdrView().FindControl<CheckBox>("SdrSsbExperimentalSensitivityCheckBox")!.Content,
                languageIndex == 0 ? "Włącz eksperymentalną regulację czułości" : "Enable experimental sensitivity tuning"),
                "The experimental sensitivity setting is not localized.");
            Assert(Equals(GetSdrView().FindControl<CheckBox>("SdrSsbContinuousNarrowbandRejectionCheckBox")!.Content,
                languageIndex == 0 ? "Eliminacja ciągłych emisji wąskopasmowych (eksperymentalna)"
                    : "Continuous narrowband signal rejection (experimental)"),
                "The narrowband rejection setting is not localized.");
            Assert(GetSdrView().GetVisualDescendants().OfType<TextBlock>()
                    .Any(text => text.Text == (languageIndex == 0
                        ? "Eksperymentalna analiza czasowo-częstotliwościowa"
                        : "Experimental time-frequency analysis"))
                && Equals(((ComboBoxItem)GetSdrView().FindControl<ComboBox>("SdrSsbTemporalModeInput")!
                    .Items[0]!).Content,
                    languageIndex == 0 ? "Wyłączona" : "Disabled"),
                "The temporal-analysis section or mode choices are not localized.");
            Assert(GetSdrView().FindControl<TextBlock>("SdrSsbDirectionalTrackingStrengthLabel")!.Text
                == (languageIndex == 0 ? "Siła stabilizacji kierunkowej" : "Directional Tracking Strength"),
                "The directional tracking strength setting is not localized.");
        }

        var sdr = GetSdrView();
        var enabled = sdr.FindControl<CheckBox>("SdrSpectrumEnabledCheckBox")!;
        var absoluteScale = sdr.FindControl<CheckBox>("SdrAbsoluteFrequencyScaleCheckBox")!;
        var ssbEnabled = sdr.FindControl<CheckBox>("SdrSsbDetectionEnabledCheckBox")!;
        ssbEnabled.IsChecked = true;
        var narrowband = sdr.FindControl<CheckBox>("SdrSsbContinuousNarrowbandRejectionCheckBox")!;
        Assert(narrowband.IsChecked == false, "Narrowband rejection was enabled by default.");
        narrowband.IsChecked = true;
        sdr.FindControl<NumericUpDown>("SdrSsbDetectionSensitivityInput")!.Value = 72;
        sdr.FindControl<ComboBox>("SdrSsbAggregationInput")!.SelectedIndex = 4;
        sdr.FindControl<NumericUpDown>("SdrSsbHistoryInput")!.Value = 1.5m;
        sdr.FindControl<NumericUpDown>("SdrSsbHoldInput")!.Value = 12m;
        sdr.FindControl<CheckBox>("SdrSsbDiagnosticsCheckBox")!.IsChecked = true;
        sdr.FindControl<NumericUpDown>("SdrSsbMinimumBandwidthInput")!.Value = 3000m;
        sdr.FindControl<NumericUpDown>("SdrSsbMaximumBandwidthInput")!.Value = 3200m;
        sdr.FindControl<NumericUpDown>("SdrSsbSmoothingInput")!.Value = 400m;
        sdr.FindControl<NumericUpDown>("SdrSsbEdgeProminenceInput")!.Value = 4.5m;
        sdr.FindControl<NumericUpDown>("SdrSsbAsymmetryInput")!.Value = 3m;
        sdr.FindControl<NumericUpDown>("SdrSsbLeakageInput")!.Value = 75m;
        sdr.FindControl<NumericUpDown>("SdrSsbCarrierOffsetInput")!.Value = 425m;
        var sensitivityEnabled = sdr.FindControl<CheckBox>("SdrSsbExperimentalSensitivityCheckBox")!;
        var levelExponent = sdr.FindControl<Slider>("SdrSsbLevelExponentInput")!;
        var minimumMatchScore = sdr.FindControl<Slider>("SdrSsbMinimumMatchScoreInput")!;
        var temporalMode = sdr.FindControl<ComboBox>("SdrSsbTemporalModeInput")!;
        var temporalHistory = sdr.FindControl<NumericUpDown>("SdrSsbTemporalHistoryInput")!;
        var temporalWindow = sdr.FindControl<NumericUpDown>("SdrSsbTemporalWindowInput")!;
        var temporalOverlap = sdr.FindControl<NumericUpDown>("SdrSsbTemporalOverlapInput")!;
        var temporalSampleRate = sdr.FindControl<NumericUpDown>("SdrSsbTemporalSampleRateInput")!;
        var temporalAggregation = sdr.FindControl<ComboBox>("SdrSsbTemporalAggregationInput")!;
        var temporalResolution = sdr.FindControl<ComboBox>("SdrSsbTemporalResolutionInput")!;
        var temporalTolerance = sdr.FindControl<NumericUpDown>("SdrSsbTemporalFrequencyToleranceInput")!;
        var temporalConfirmations = sdr.FindControl<NumericUpDown>("SdrSsbTemporalConfirmationsInput")!;
        var temporalConfidence = sdr.FindControl<NumericUpDown>("SdrSsbTemporalConfidenceInput")!;
        Assert(!sensitivityEnabled.IsChecked.GetValueOrDefault()
            && levelExponent.Minimum == 0.25 && levelExponent.Maximum == 1 && levelExponent.TickFrequency == 0.05
            && levelExponent.IsSnapToTickEnabled && levelExponent.Value == 1
            && minimumMatchScore.Minimum == 0.05 && minimumMatchScore.Maximum == 0.22
            && minimumMatchScore.TickFrequency == 0.01 && minimumMatchScore.IsSnapToTickEnabled
            && minimumMatchScore.Value == 0.18
            && !levelExponent.IsEffectivelyEnabled && !minimumMatchScore.IsEffectivelyEnabled,
            "Experimental sensitivity controls have incorrect defaults, ranges or step sizes.");
        sensitivityEnabled.IsChecked = true;
        levelExponent.Value = 0.75;
        minimumMatchScore.Value = 0.12;
        temporalMode.SelectedIndex = 2;
        temporalHistory.Value = 6.5m;
        temporalWindow.Value = 750m;
        temporalOverlap.Value = 25m;
        temporalSampleRate.Value = 15m;
        temporalAggregation.SelectedIndex = 4;
        Assert(temporalResolution.SelectedIndex == 2, "Temporal spectrum resolution default was not 100 Hz.");
        temporalResolution.SelectedIndex = 1;
        temporalTolerance.Value = 300m;
        temporalConfirmations.Value = 4m;
        temporalConfidence.Value = 0.75m;
        sdr.FindControl<ComboBox>("SdrSsbMinimumSeparationInput")!.SelectedIndex = 3;
        sdr.FindControl<CheckBox>("SdrSsbSuppressionEnabledCheckBox")!.IsChecked = false;
        var strengthInput = sdr.FindControl<Slider>("SdrSsbDirectionalTrackingStrengthInput")!;
        Assert(strengthInput.Minimum == 0 && strengthInput.Maximum == 100 && strengthInput.TickFrequency == 5
            && strengthInput.IsSnapToTickEnabled && strengthInput.SmallChange == 5 && strengthInput.LargeChange == 5
            && strengthInput.Value == 50 && strengthInput.IsEffectivelyEnabled,
            "The directional strength control has incorrect bounds, step, default or enabled state.");
        strengthInput.Value = 75;
        sdr.FindControl<CheckBox>("SdrSsbDirectionalTrackingEnabledCheckBox")!.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert(!strengthInput.IsEffectivelyEnabled, "Directional strength remained enabled when tracking was disabled.");
        sdr.FindControl<ComboBox>("SdrSsbDiagnosticViewInput")!.SelectedIndex = 1;
        enabled.IsChecked = !model.SdrSpectrumEnabled;
        absoluteScale.IsChecked = !model.SdrAbsoluteFrequencyScale;
        sdr.FindControl<TextBox>("SdrListenAddressInput")!.Text = "127.0.0.2";
        sdr.FindControl<NumericUpDown>("SdrUdpPortInput")!.Value = 49234;
        sdr.FindControl<NumericUpDown>("SdrDataTimeoutInput")!.Value = 1700;
        sdr.FindControl<ComboBox>("SdrViewWidthComboBox")!.SelectedIndex = 7;
        Dispatcher.UIThread.RunJobs();
        Assert(model.SdrSpectrumEnabled == enabled.IsChecked
            && model.SdrAbsoluteFrequencyScale == absoluteScale.IsChecked
            && model.SdrListenAddress == "127.0.0.2" && model.SdrUdpPort == 49234
            && model.SdrDataTimeoutMilliseconds == 1700 && model.SdrViewWidthHz == 24_000
            && model.SdrSsbDetectionEnabled && model.SdrSsbDetectionSensitivity == 72
            && model.SdrSsbContinuousNarrowbandRejection
            && model.SdrSsbExperimentalSensitivityEnabled && model.SdrSsbLevelExponent == 0.75
            && model.SdrSsbMinimumMatchScore == 0.12
            && model.SdrSsbTemporalModeIndex == 2 && model.SdrSsbTemporalHistorySeconds == 6.5
            && model.SdrSsbTemporalWindowMilliseconds == 750 && model.SdrSsbTemporalOverlapPercent == 25
            && model.SdrSsbTemporalSampleRateHz == 15 && model.SdrSsbTemporalAggregationIndex == 4
            && model.SdrSsbTemporalResolutionIndex == 1
            && model.SdrSsbTemporalFrequencyToleranceHz == 300
            && model.SdrSsbTemporalMinimumConfirmations == 4
            && model.SdrSsbTemporalMinimumConfidence == 0.75
            && Math.Abs(model.SdrSsbEffectiveBasicMatchScoreThreshold - 0.148) < 1e-12
            && Math.Abs(model.SdrSsbEffectiveContextualMatchScoreThreshold - 0.188) < 1e-12
            && model.SdrSsbAggregationIndex == 4 && model.SdrSsbHistorySeconds == 1.5
            && model.SdrSsbHoldSeconds == 12 && model.SdrSsbDiagnosticsEnabled
            && model.SdrSsbMinimumBandwidthHz == 3000
            && model.SdrSsbMaximumBandwidthHz == 3200 && model.SdrSsbSmoothingHz == 400
            && model.SdrSsbMinimumEdgeProminenceDb == 4.5 && model.SdrSsbRequiredAsymmetryDb == 3
            && model.SdrSsbLeakageTolerancePercent == 75 && model.SdrSsbCarrierOffsetHz == 425
            && !model.SdrSsbSuppressionEnabled && !model.SdrSsbDirectionalTrackingEnabled
            && model.SdrSsbDirectionalTrackingStrength == 75
            && model.SdrSsbMinimumSeparationHz == 2000
            && model.SdrSsbDiagnosticViewIndex == 1,
            "The moved SDR controls lost their two-way settings bindings.");
        Assert(levelExponent.IsEffectivelyEnabled && minimumMatchScore.IsEffectivelyEnabled,
            "Experimental sensitivity controls did not enable with their opt-in checkbox.");
        var layerChecks = sdr.GetVisualDescendants().OfType<CheckBox>()
            .Where(c => Equals(c.Content, "Live FFT spectrum") || Equals(c.Content, "Diagnostic tooltip")).ToArray();
        Assert(layerChecks.Length == 2 && layerChecks.All(c => c.IsChecked == false),
            "New diagnostic layers were enabled by default.");
        foreach (var check in layerChecks)
            check.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert(model.SdrSsbLayers.LiveFft && model.SdrSsbLayers.Tooltip
            && !model.SdrSsbLayers.Aggregated && !model.SdrSsbLayers.Legend,
            "Diagnostic layer checkboxes were not independent or lost two-way bindings.");
        using (var savedLayers = JsonDocument.Parse(File.ReadAllText(settingsPath)))
        {
            var layers = savedLayers.RootElement.GetProperty("SsbDiagnosticLayers");
            Assert(layers.GetProperty("LiveFft").GetBoolean() && layers.GetProperty("Tooltip").GetBoolean()
                && !layers.GetProperty("Aggregated").GetBoolean(), "Diagnostic layer settings were not saved.");
        }
        var layerSettings = storeType.GetMethod("Load")!.Invoke(store, null)!;
        var restoredLayers = (SsbDiagnosticLayers)layerSettings.GetType().GetProperty("SsbDiagnosticLayers")!.GetValue(layerSettings)!;
        Assert(restoredLayers.LiveFft && restoredLayers.Tooltip && !restoredLayers.Aggregated,
            "Diagnostic layer visibility did not survive settings reload.");
        using (var saved = JsonDocument.Parse(File.ReadAllText(settingsPath)))
            Assert(saved.RootElement.GetProperty("SsbDetectionEnabled").GetBoolean()
                && saved.RootElement.GetProperty("SsbContinuousNarrowbandRejection").GetBoolean()
                && saved.RootElement.GetProperty("SsbDetectionSensitivity").GetInt32() == 72
                    && saved.RootElement.GetProperty("SsbExperimentalSensitivityEnabled").GetBoolean()
                    && saved.RootElement.GetProperty("SsbLevelExponent").GetDouble() == 0.75
                    && saved.RootElement.GetProperty("SsbMinimumMatchScore").GetDouble() == 0.12
                    && saved.RootElement.GetProperty("SsbTemporal").GetProperty("Mode").GetInt32() == 2
                    && saved.RootElement.GetProperty("SsbTemporal").GetProperty("HistorySeconds").GetDouble() == 6.5
                    && saved.RootElement.GetProperty("SsbTemporal").GetProperty("WindowMilliseconds").GetInt32() == 750
                && saved.RootElement.GetProperty("SsbAggregation").GetInt32() == 4
                && saved.RootElement.GetProperty("SsbHistorySeconds").GetDouble() == 1.5
                && saved.RootElement.GetProperty("SsbHoldSeconds").GetDouble() == 12
                && saved.RootElement.GetProperty("SsbDiagnosticsEnabled").GetBoolean()
                && saved.RootElement.GetProperty("SsbMinimumBandwidthHz").GetDouble() == 3000
                && saved.RootElement.GetProperty("SsbMaximumBandwidthHz").GetDouble() == 3200
                && saved.RootElement.GetProperty("SsbSmoothingHz").GetDouble() == 400
                && saved.RootElement.GetProperty("SsbMinimumEdgeProminenceDb").GetDouble() == 4.5
                && saved.RootElement.GetProperty("SsbRequiredAsymmetryDb").GetDouble() == 3
                && saved.RootElement.GetProperty("SsbLeakageTolerancePercent").GetDouble() == 75
                && saved.RootElement.GetProperty("SsbCarrierOffsetHz").GetDouble() == 425
                && !saved.RootElement.GetProperty("SsbSuppressionEnabled").GetBoolean()
                && !saved.RootElement.GetProperty("SsbDirectionalTrackingEnabled").GetBoolean()
                && saved.RootElement.GetProperty("SsbDirectionalTrackingStrength").GetInt32() == 75
                && saved.RootElement.GetProperty("SsbMinimumSeparationHz").GetInt32() == 2000
                && saved.RootElement.GetProperty("SsbDiagnosticView").GetInt32() == 1,
                "SSB detection settings were not persisted.");
        var encoderServiceType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
        var encoderService = Activator.CreateInstance(encoderServiceType, new object[] { model })!;
        try
        {
            var worker = encoderServiceType.GetField("_ssbDetector", PrivateInstance)!.GetValue(encoderService)!;
            var recorder = encoderServiceType.GetField("_ssbRecorder", PrivateInstance)!.GetValue(encoderService)!;
            foreach (var rejectionEnabled in new[] { false, true })
            {
                model.SdrSsbContinuousNarrowbandRejection = rejectionEnabled;
                var options = worker.GetType().GetField("_options", PrivateInstance)!.GetValue(worker)!;
                var radio = recorder.GetType().GetField("_radio", PrivateInstance)!.GetValue(recorder)!;
                var recordedOptions = radio.GetType().GetProperty("Options")!.GetValue(radio)!;
                foreach (var runtimeOptions in new[] { options, recordedOptions })
                    Assert((bool)runtimeOptions.GetType().GetProperty("ContinuousNarrowbandRejection")!
                        .GetValue(runtimeOptions)! == rejectionEnabled,
                        "Narrowband rejection was not propagated live to the worker and recorder.");
            }
            foreach (var experimentalEnabled in new[] { false, true })
            {
                model.SdrSsbExperimentalSensitivityEnabled = experimentalEnabled;
                var options = worker.GetType().GetField("_options", PrivateInstance)!.GetValue(worker)!;
                var radio = recorder.GetType().GetField("_radio", PrivateInstance)!.GetValue(recorder)!;
                var recordedOptions = radio.GetType().GetProperty("Options")!.GetValue(radio)!;
                foreach (var runtimeOptions in new[] { options, recordedOptions })
                    Assert((bool)runtimeOptions.GetType().GetProperty("ExperimentalSensitivityEnabled")!
                            .GetValue(runtimeOptions)! == experimentalEnabled
                        && (double)runtimeOptions.GetType().GetProperty("LevelExponent")!.GetValue(runtimeOptions)! == 0.75
                        && (double)runtimeOptions.GetType().GetProperty("MinimumMatchScore")!.GetValue(runtimeOptions)! == 0.12,
                        "A live sensitivity option was not propagated to the worker or recorder.");
            }
            foreach (var temporalModeIndex in new[] { 1, 0, 2 })
            {
                model.SdrSsbTemporalModeIndex = temporalModeIndex;
                var options = worker.GetType().GetField("_options", PrivateInstance)!.GetValue(worker)!;
                var radio = recorder.GetType().GetField("_radio", PrivateInstance)!.GetValue(recorder)!;
                var recordedOptions = radio.GetType().GetProperty("Options")!.GetValue(radio)!;
                foreach (var runtimeOptions in new[] { options, recordedOptions })
                {
                    var temporal = runtimeOptions.GetType().GetProperty("Temporal")!.GetValue(runtimeOptions)!;
                    Assert(temporal.GetType().GetProperty("Mode")!.GetValue(temporal)!.ToString()
                            == (temporalModeIndex == 0 ? "Disabled"
                                : temporalModeIndex == 1 ? "DiagnosticsOnly" : "AdditionalDetections")
                        && (double)temporal.GetType().GetProperty("HistorySeconds")!.GetValue(temporal)! == 6.5,
                        "A live temporal mode or configuration was not propagated to the worker and recorder.");
                    Assert(temporal.GetType().GetProperty("Resolution")!.GetValue(temporal)!.ToString() == "Hz50",
                        "Temporal resolution was not propagated to the worker and recorder.");
                }
            }
        }
        finally { ((IDisposable)encoderService).Dispose(); }
        var loadedSettings = storeType.GetMethod("Load")!.Invoke(store, null)!;
        Assert((bool)loadedSettings.GetType().GetProperty("SsbDetectionEnabled")!.GetValue(loadedSettings)!
            && (bool)loadedSettings.GetType().GetProperty("SsbContinuousNarrowbandRejection")!.GetValue(loadedSettings)!
            && (int)loadedSettings.GetType().GetProperty("SsbDetectionSensitivity")!.GetValue(loadedSettings)! == 72
            && (bool)loadedSettings.GetType().GetProperty("SsbExperimentalSensitivityEnabled")!.GetValue(loadedSettings)!
            && (double)loadedSettings.GetType().GetProperty("SsbLevelExponent")!.GetValue(loadedSettings)! == 0.75
            && (double)loadedSettings.GetType().GetProperty("SsbMinimumMatchScore")!.GetValue(loadedSettings)! == 0.12
            && loadedSettings.GetType().GetProperty("SsbTemporal")!.GetValue(loadedSettings)!.GetType()
                .GetProperty("Mode")!.GetValue(loadedSettings.GetType().GetProperty("SsbTemporal")!.GetValue(loadedSettings))!.ToString()
                    == "AdditionalDetections"
            && (double)loadedSettings.GetType().GetProperty("SsbTemporal")!.GetValue(loadedSettings)!.GetType()
                .GetProperty("HistorySeconds")!.GetValue(loadedSettings.GetType().GetProperty("SsbTemporal")!.GetValue(loadedSettings))! == 6.5
            && loadedSettings.GetType().GetProperty("SsbTemporal")!.GetValue(loadedSettings)!.GetType()
                .GetProperty("Resolution")!.GetValue(loadedSettings.GetType().GetProperty("SsbTemporal")!.GetValue(loadedSettings))!.ToString() == "Hz50"
            && loadedSettings.GetType().GetProperty("SsbAggregation")!.GetValue(loadedSettings)!.ToString() == "Percentile90"
            && (double)loadedSettings.GetType().GetProperty("SsbHistorySeconds")!.GetValue(loadedSettings)! == 1.5
            && (double)loadedSettings.GetType().GetProperty("SsbHoldSeconds")!.GetValue(loadedSettings)! == 12
            && (bool)loadedSettings.GetType().GetProperty("SsbDiagnosticsEnabled")!.GetValue(loadedSettings)!
            && (double)loadedSettings.GetType().GetProperty("SsbMinimumBandwidthHz")!.GetValue(loadedSettings)! == 3000
            && (double)loadedSettings.GetType().GetProperty("SsbMaximumBandwidthHz")!.GetValue(loadedSettings)! == 3200
            && (double)loadedSettings.GetType().GetProperty("SsbSmoothingHz")!.GetValue(loadedSettings)! == 400
            && (double)loadedSettings.GetType().GetProperty("SsbMinimumEdgeProminenceDb")!.GetValue(loadedSettings)! == 4.5
            && (double)loadedSettings.GetType().GetProperty("SsbRequiredAsymmetryDb")!.GetValue(loadedSettings)! == 3
            && (double)loadedSettings.GetType().GetProperty("SsbLeakageTolerancePercent")!.GetValue(loadedSettings)! == 75
            && (double)loadedSettings.GetType().GetProperty("SsbCarrierOffsetHz")!.GetValue(loadedSettings)! == 425
            && !(bool)loadedSettings.GetType().GetProperty("SsbSuppressionEnabled")!.GetValue(loadedSettings)!
            && !(bool)loadedSettings.GetType().GetProperty("SsbDirectionalTrackingEnabled")!.GetValue(loadedSettings)!
            && (int)loadedSettings.GetType().GetProperty("SsbDirectionalTrackingStrength")!.GetValue(loadedSettings)! == 75
            && (int)loadedSettings.GetType().GetProperty("SsbMinimumSeparationHz")!.GetValue(loadedSettings)! == 2000
            && loadedSettings.GetType().GetProperty("SsbDiagnosticView")!.GetValue(loadedSettings)!.ToString() == "Gradient",
            "SSB detection settings were not restored.");
        sdr.FindControl<Button>("SdrSsbRestoreDefaultsButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert(!model.SdrSsbExperimentalSensitivityEnabled && model.SdrSsbLevelExponent == 1
            && model.SdrSsbMinimumMatchScore == 0.18,
            "The experimental section reset button did not restore its own defaults.");
        sensitivityEnabled.IsChecked = true;
        levelExponent.Value = 0.5;
        minimumMatchScore.Value = 0.1;
        sdr.FindControl<Button>("SdrSsbSensitivityRestoreDefaultsButton")!
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert(!model.SdrSsbExperimentalSensitivityEnabled && model.SdrSsbLevelExponent == 1
            && model.SdrSsbMinimumMatchScore == 0.18,
            "The dedicated experimental sensitivity reset button did not restore defaults.");
        Assert(model.SdrSsbMinimumBandwidthHz == 2500
            && model.SdrSsbMaximumBandwidthHz == 3500 && model.SdrSsbSmoothingHz == 200
            && model.SdrSsbMinimumEdgeProminenceDb == 3 && model.SdrSsbRequiredAsymmetryDb == 2
            && model.SdrSsbLeakageTolerancePercent == 60 && model.SdrSsbCarrierOffsetHz == 0
            && model.SdrSsbSuppressionEnabled && model.SdrSsbDirectionalTrackingEnabled
            && model.SdrSsbDirectionalTrackingStrength == 50 && strengthInput.IsEffectivelyEnabled
            && model.SdrSsbMinimumSeparationHz == 0
            && model.SdrSsbDiagnosticViewIndex == 2 && model.SdrSsbHistorySeconds == 3
            && model.SdrSsbHoldSeconds == 5 && model.SdrSsbAggregationIndex == 2
            && model.SdrSsbDetectionSensitivity == 50,
            "The detector restore-defaults button did not reset its experimental parameters.");
        temporalMode.SelectedIndex = 2;
        temporalHistory.Value = 7m;
        model.SdrSsbLevelExponent = 0.5;
        sdr.FindControl<Button>("SdrSsbTemporalRestoreDefaultsButton")!
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Assert(model.SdrSsbTemporalModeIndex == 0 && model.SdrSsbTemporalHistorySeconds == 5
            && model.SdrSsbTemporalWindowMilliseconds == 500 && model.SdrSsbTemporalOverlapPercent == 50
            && model.SdrSsbTemporalSampleRateHz == 20 && model.SdrSsbTemporalAggregationIndex == 2
            && model.SdrSsbTemporalResolutionIndex == 2
            && model.SdrSsbTemporalFrequencyToleranceHz == 200
            && model.SdrSsbTemporalMinimumConfirmations == 3 && model.SdrSsbTemporalMinimumConfidence == 0.65
            && model.SdrSsbLevelExponent == 0.5,
            "The temporal-analysis reset did not restore its own defaults independently.");
        model.SdrLastHideReason = "SDR settings regression";
        Dispatcher.UIThread.RunJobs();
        Assert(sdr.GetVisualDescendants().OfType<TextBlock>()
            .Any(text => text.Text == "Ostatnia przyczyna ukrycia: SDR settings regression"),
            "The moved waterfall diagnostics no longer update.");

        Select("Osd");
        var osd = (OsdSettingsView)window.FindControl<ContentPresenter>("SettingsCategoryContent")!.Content!;
        Assert(osd.FindControl<CheckBox>("EncoderOsdEnabledCheckBox") is not null
            && osd.FindControl<CheckBox>("TuningSpectrumEnabledCheckBox") is not null
            && !osd.GetVisualDescendants().OfType<TextBlock>()
                .Any(text => text.Text is "Integracja z SDR" or "SDRUno FTX1SpectrumBridge" or "Diagnostyka wodospadu")
            && !osd.GetVisualDescendants().OfType<CheckBox>()
                .Any(box => Equals(box.Content, "Włącz integrację z SDRUno")),
            "The OSD page lost its own controls or retained the moved SDR section.");
        Select("Sdr");
        Assert(GetSdrView().FindControl<NumericUpDown>("SdrUdpPortInput")!.Value == 49234
            && GetSdrView().FindControl<ComboBox>("SdrViewWidthComboBox")!.SelectedIndex == 7,
            "Switching settings pages reset SDR configuration.");
        Console.WriteLine("SDR settings navigation, bindings and diagnostics checks passed.");
    }
    finally
    {
        window.Close();
        model.Dispose();
        LanguageService.SetLanguage(language, savePreference: false);
        if (File.Exists(settingsPath))
            File.Delete(settingsPath);
        if (Directory.Exists(directory))
            Directory.Delete(directory);
    }
    return;
}

if (args.Contains("--ssb-seek-osd-only"))
{
    Assert(OperatingSystem.IsWindows(), "The OSD frequency check requires Windows.");
    AppBuilder.Configure<FTX1Control.App>().UsePlatformDetect().SetupWithoutStarting();
    var path = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "encoder.json");
    var type = typeof(MainViewModel);
    var storeType = type.Assembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!;
    var model = CreateModelWithStores(null, Activator.CreateInstance(storeType, path)!);
    var serviceType = type.Assembly.GetType("FTX1Control.Services.EncoderOsdService")!;
    var service = Activator.CreateInstance(serviceType, new object[] { model })!;
    var input = type.GetMethod("OnEncoderInputAtTimestamp", PrivateInstance)!;
    var radio = type.GetMethod("ApplyAutoInformation", PrivateInstance)!;
    var writes = new ConcurrentQueue<int>();
    using var firstWriteStarted = new ManualResetEventSlim();
    using var releaseFirstWrite = new ManualResetEventSlim();
    long time = Stopwatch.Frequency * 10;
    void Turn(int pulses, bool seek) =>
        input.Invoke(model, new object[] { pulses, 1, ++time, false, false, false, false, seek });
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
    string? FrequencyText()
    {
        Dispatcher.UIThread.RunJobs();
        var window = (Window)serviceType.GetField("_window", PrivateInstance)!.GetValue(service)!;
        return window.FindControl<TextBlock>("TuningFrequencyText")!.Text;
    }
    try
    {
        model.EncoderAutoCenterEnabled = false;
        model.TuningEncoderDivider = 4;
        model.IsConnected = true;
        model.TransmitVfo = 0;
        type.GetField("_sdrSpectrumEnabled", PrivateInstance)!.SetValue(model, true);
        type.GetField("_sdrSsbDetectionEnabled", PrivateInstance)!.SetValue(model, true);
        type.GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(model, 7_100_000);
        type.GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, '2');
        type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, new CancellationTokenSource());
        type.GetField("_setEncoderFrequency", PrivateInstance)!.SetValue(model, new Action<int, int>((_, frequency) =>
        {
            writes.Enqueue(frequency);
            if (writes.Count == 1)
            {
                firstWriteStarted.Set();
                if (!releaseFirstWrite.Wait(TimeSpan.FromSeconds(5)))
                    throw new TimeoutException("Timed out waiting to release the first encoder write.");
            }
        }));
        var assignment = model.EncoderModifierAssignments[5];
        var modifiersType = type.Assembly.GetType("FTX1Control.Services.EncoderModifiers")!;
        typeof(EncoderModifierAssignmentViewModel).GetMethod("UpdateCandidate", PrivateInstance)!
            .Invoke(assignment, new[] { Enum.Parse(modifiersType, "Windows") });
        typeof(EncoderModifierAssignmentViewModel).GetMethod("Assign", PrivateInstance)!.Invoke(assignment, null);
        Assert(!model.HasEncoderModifiersError, "SSB SEEK modifier could not be assigned.");
        type.GetMethod("SetSsbSeekResolver", PrivateInstance)!.Invoke(model,
            new object[] { (Func<long, bool, char?, long?>)((frequency, right, _) => frequency + (right ? 1_000 : -1_000)) });

        Turn(4, true);
        Assert(firstWriteStarted.Wait(TimeSpan.FromSeconds(3)), "The first encoder CAT write did not start.");
        Assert(FrequencyText() == "7.101 000", "SSB SEEK did not immediately display its first target frequency.");
        Turn(8, true);
        Assert(FrequencyText() == "7.103 000", "Rapid SSB SEEK did not display the latest target.");
        radio.Invoke(model, new object[] { "FA007101000" });
        Assert(FrequencyText() == "7.103 000", "A delayed CAT frame replaced the latest SSB SEEK target.");
        Turn(1, false);
        releaseFirstWrite.Set();
        var running = type.GetField("_frequencyChangeRunning", PrivateInstance)!;
        Assert(WaitFor(() => writes.Count == 2 && !(bool)running.GetValue(model)!),
            "The latest SSB SEEK target was not sent.");
        Assert(writes.SequenceEqual(new[] { 7_101_000, 7_103_000 })
            && FrequencyText() == "7.103 000", "An older CAT completion replaced the latest target.");

        model.TuningSpectrumEnabled = false;
        radio.Invoke(model, new object[] { "FA007103020" });
        Assert(FrequencyText() == "7.103 020",
            "A confirmed radio frequency did not refresh SSB SEEK OSD after modifier release.");
        Turn(3, false);
        Assert(FrequencyText() == "7.103 500",
            "Normal tuning did not display its new target after SSB SEEK.");
        Assert(WaitFor(() => writes.Count == 3 && !(bool)running.GetValue(model)!),
            "The normal tuning target was not sent.");
        model.TransmitVfo = null;
        var actionType = type.GetNestedType("EncoderAction", BindingFlags.NonPublic)!;
        var content = type.GetMethod("CreateEncoderOsdContent", PrivateInstance)!.Invoke(model,
            new object?[] { Enum.Parse(actionType, "SsbSeek"), null, 0, null, 99L, false })!;
        var value = content.GetType().GetProperty("Value")!.GetValue(content)!;
        Assert((string)value.GetType().GetProperty("Text")!.GetValue(value)! == "—",
            "SSB SEEK displayed a stale frequency when the tuning VFO was unknown.");
    }
    finally
    {
        releaseFirstWrite.Set();
        ((IDisposable)service).Dispose();
        model.Dispose();
        if (File.Exists(path)) File.Delete(path);
        var directory = Path.GetDirectoryName(path)!;
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
    Console.WriteLine("SSB SEEK OSD frequency checks passed.");
    return;
}

if (args.Contains("--ssb-seek-divider-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var path = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "encoder.json");
    var type = typeof(MainViewModel);
    var storeType = type.Assembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!;
    var model = CreateModelWithStores(null, Activator.CreateInstance(storeType, path)!);
    var actionType = type.GetNestedType("EncoderAction", BindingFlags.NonPublic)!;
    var normal = Enum.Parse(actionType, "Normal");
    var seek = Enum.Parse(actionType, "SsbSeek");
    var apply = type.GetMethod("ApplyEncoderDividerAtTimestamp", PrivateInstance)!;
    var reset = type.GetMethod("ResetEncoderMotionAccumulator", PrivateInstance)!;
    var input = type.GetMethod("OnEncoderInputAtTimestamp", PrivateInstance)!;
    var requested = type.GetMethod("GetRequestedFrequency", PrivateInstance)!;
    var catGate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
    long time = Stopwatch.Frequency * 10;
    int[] Steps(object action, int[] pulses, int multiplier = 1)
    {
        reset.Invoke(model, null);
        return pulses.Select(pulse =>
            (int)apply.Invoke(model, new object?[] { pulse, multiplier, action, null, ++time })!).ToArray();
    }
    int Frequency() => (int)requested.Invoke(model, new object[] { 0 })!;
    void Turn(int pulses, bool modifier) =>
        input.Invoke(model, new object[] { pulses, 1, ++time, false, false, false, false, modifier });
    try
    {
        model.EncoderAutoCenterEnabled = false;
        model.EncoderResolutionDivider = 3;
        foreach (var divider in new[] { 4, 8 })
        {
            model.TuningEncoderDivider = divider;
            int[] pulses = [1, 1, 2, -1, -3, -divider, divider * 3, -divider * 2];
            var tuningSteps = Steps(normal, pulses);
            var seekSteps = Steps(seek, pulses);
            Assert(tuningSteps.SequenceEqual(seekSteps) && tuningSteps.Sum() == seekSteps.Sum(),
                $"SSB SEEK did not match normal tuning with divider {divider}.");
            Assert(Steps(normal, pulses, 3).SequenceEqual(Steps(seek, pulses, 3)),
                "SSB SEEK did not apply accelerated pulses like normal tuning.");
        }

        model.TuningEncoderDivider = 4;
        Assert(Steps(seek, [3, -2, -4, -1, 8]).SequenceEqual(new[] { 0, 0, 0, -1, 2 }),
            "SSB SEEK did not retain signed partial pulses across a direction change.");
        model.IsConnected = true;
        model.TransmitVfo = 0;
        model.SdrSpectrumEnabled = true;
        model.SdrSsbDetectionEnabled = true;
        type.GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(model, 7_100_000);
        type.GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, '2');
        type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, new CancellationTokenSource());
        var assignment = model.EncoderModifierAssignments[5];
        var modifiersType = type.Assembly.GetType("FTX1Control.Services.EncoderModifiers")!;
        typeof(EncoderModifierAssignmentViewModel).GetMethod("UpdateCandidate", PrivateInstance)!
            .Invoke(assignment, new[] { Enum.Parse(modifiersType, "Windows") });
        typeof(EncoderModifierAssignmentViewModel).GetMethod("Assign", PrivateInstance)!.Invoke(assignment, null);
        Assert(!model.HasEncoderModifiersError, "SSB SEEK modifier could not be assigned.");
        int resolverCalls = 0;
        long? Resolve(long frequency, bool right, char? mode)
        {
            resolverCalls++;
            var next = frequency + (right ? 1_000 : -1_000);
            return next is >= 7_095_000 and <= 7_105_000 ? next : null;
        }
        type.GetMethod("SetSsbSeekResolver", PrivateInstance)!
            .Invoke(model, new object[] { (Func<long, bool, char?, long?>)Resolve });
        catGate.Wait();
        try
        {
            Turn(3, false);
            Turn(1, true);
            Assert(resolverCalls == 0 && Frequency() == 7_100_000,
                "Activating SSB SEEK reused normal tuning pulses.");
            Turn(3, true);
            Assert(resolverCalls == 1 && Frequency() == 7_101_000,
                "SSB SEEK did not wait for a complete logical step.");
            Turn(12, true);
            Assert(resolverCalls == 4 && Frequency() == 7_104_000,
                "A fast encoder event did not advance once per logical step.");
            Turn(-8, true);
            Assert(resolverCalls == 6 && Frequency() == 7_102_000,
                "Reverse fast encoder motion did not move by two transmissions.");
            Turn(3, true);
            Turn(1, false);
            Assert(resolverCalls == 6 && Frequency() == 7_102_000,
                "Releasing SSB SEEK reused its partial pulses.");
            Turn(3, false);
            Assert(Frequency() != 7_102_000, "Normal tuning did not resume after releasing SSB SEEK.");
            var beforeSeek = Frequency();
            Turn(3, true);
            Assert(resolverCalls == 6 && Frequency() == beforeSeek,
                "Reactivating SSB SEEK reused normal tuning pulses.");
            Turn(1, true);
            Assert(resolverCalls == 7 && Frequency() == beforeSeek + 1_000,
                "Reactivated SSB SEEK did not advance after four fresh pulses.");

            model.TuningEncoderDivider = 8;
            var beforeChange = Frequency();
            Turn(7, true);
            Assert(resolverCalls == 7 && Frequency() == beforeChange,
                "The changed tuning divider did not apply to SSB SEEK.");
            Turn(1, true);
            Assert(resolverCalls == 8 && Frequency() == beforeChange + 1_000,
                "SSB SEEK did not advance after the changed divider was reached.");
            model.SdrSsbFrequencyRasterHz = 1000;
            model.EncoderNormalStepHz = "1000";
            model.SaveEncoderTuningSettingsCommand.Execute(null);
            var beforeReverse = Frequency();
            Turn(-7, true);
            Assert(resolverCalls == 8 && Frequency() == beforeReverse,
                "Frequency step or SSB raster changed the SEEK pulse threshold.");
            Turn(-1, true);
            Assert(resolverCalls == 9 && Frequency() == beforeReverse - 1_000,
                "SSB SEEK did not use the unchanged divider after step and raster changes.");
        }
        finally
        {
            catGate.Release();
        }
    }
    finally
    {
        model.Dispose();
        if (File.Exists(path)) File.Delete(path);
        var directory = Path.GetDirectoryName(path)!;
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
    Console.WriteLine("SSB SEEK encoder divider checks passed.");
    return;
}

if (args.Contains("--encoder-raw-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var path = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "encoder.json");
    var storeType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!;
    var model = CreateModelWithStores(null, Activator.CreateInstance(storeType, path)!);
    var type = typeof(MainViewModel);
    var actionType = type.GetNestedType("EncoderAction", BindingFlags.NonPublic)!;
    var normal = Enum.Parse(actionType, "Normal");
    var slow = Enum.Parse(actionType, "Slow");
    var apply = type.GetMethod("ApplyEncoderDividerAtTimestamp", PrivateInstance)!;
    var reset = type.GetMethod("ResetEncoderMotionAccumulator", PrivateInstance)!;
    var availability = type.GetMethod("SetEncoderAvailability", PrivateInstance)!;
    var input = type.GetMethod("OnEncoderInputAtTimestamp", PrivateInstance)!;
    var usedEvent = type.GetEvent("EncoderFunctionUsed", PrivateInstance)!;
    var catGate = (SemaphoreSlim)type.GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
    var osdCount = 0;
    Action<object> capture = _ => osdCount++;
    var listener = Delegate.CreateDelegate(usedEvent.EventHandlerType!, capture.Target, capture.Method);
    usedEvent.GetAddMethod(true)!.Invoke(model, new object[] { listener });
    long time = Stopwatch.Frequency * 10;
    int Pulse(int raw, long delayMs = 0, object? action = null, string? function = null)
    {
        time += Stopwatch.Frequency * delayMs / 1000;
        return (int)apply.Invoke(model, new[] { (object)raw, 1, action ?? normal, function, time })!;
    }
    void Reset() => reset.Invoke(model, null);
    try
    {
        model.IsConnected = true;
        model.TransmitVfo = 0;
        type.GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(model, 7_100_000);
        type.GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, new CancellationTokenSource());
        catGate.Wait();
        model.EncoderResolutionDivider = 4;
        model.TuningEncoderDivider = 4;
        Assert((int)apply.Invoke(model, new object?[] { 2, 3, normal, null, time })! == 1
            && Pulse(2) == 1, "Acceleration was not applied to raw counts before division.");
        Reset();
        Assert(Pulse(3) == 0 && Pulse(1, 500) == 1, "Continuous positive pulses or timeout boundary failed.");
        Assert(Pulse(-3, 10) == 0 && Pulse(-1, 10) == -1, "Continuous negative pulses failed.");
        Assert(Pulse(3) == 0 && Pulse(-2) == 0 && Pulse(-4) == 0 && Pulse(-1) == -1,
            "Direction reversal did not retain the signed remainder.");
        foreach (var direction in new[] { 1, -1 })
        {
            Reset();
            Assert(Pulse(3 * direction) == 0 && Pulse(direction, 501) == 0
                && Pulse(2 * direction, 100) == 0 && Pulse(direction, 100) == direction,
                "Idle centering was not symmetric or produced an extra step.");
        }
        Reset();
        for (var i = 0; i < 10; i++)
            Assert(Pulse(1, 501) == 0, "Slow isolated pulses accumulated despite centering.");
        model.EncoderAutoCenterEnabled = false;
        Reset();
        Assert(Pulse(3) == 0 && Pulse(1, 1000) == 1, "Disabling centering lost the remainder.");
        model.EncoderAutoCenterEnabled = true;
        model.EncoderIdleTimeoutMilliseconds = 100;
        Reset();
        Assert(Pulse(3) == 0 && Pulse(1, 101) == 0 && Pulse(3, 10) == 1,
            "A changed timeout did not apply immediately.");
        model.EncoderIdleTimeoutMilliseconds = 500;
        Reset();
        Assert(Pulse(3) == 0 && Pulse(1, 10, slow) == 0 && Pulse(3, 10, slow) == 1,
            "Changing modifier action retained the remainder.");
        Reset();
        Assert(Pulse(3) == 0, "Partial motion was not accumulated before modifier changes.");
        var setAction = type.GetMethod("SetEncoderDialAction", PrivateInstance)!;
        setAction.Invoke(model, new[] { slow });
        setAction.Invoke(model, new[] { normal });
        Assert(Pulse(1) == 0 && Pulse(3) == 1, "A modifier round-trip retained the remainder.");
        Assert(Pulse(3, 10, normal) == 0 && Pulse(1, 10, normal, "main.volume") == 0
            && Pulse(3, 10, normal, "main.volume") == 1, "Changing override retained the remainder.");
        Assert(Pulse(3, 10) == 0, "Partial pulse was not accumulated.");
        model.TuningEncoderDivider = 8;
        Assert(Pulse(1, 10) == 0 && Pulse(7, 10) == 1, "Changing divider retained the remainder.");
        Assert(Pulse(7, 10) == 0, "Partial motion was not accumulated before disconnect.");
        availability.Invoke(model, new object[] { false });
        availability.Invoke(model, new object[] { true });
        Assert(Pulse(1, 10) == 0 && Pulse(7, 10) == 1, "Reconnect retained stale motion.");
        Reset();
        input.Invoke(model, new object[] { 3, 1, time, false, false, false, false, false });
        input.Invoke(model, new object[] { 1, 1, time + Stopwatch.Frequency, false, false, false, false, false });
        Assert(osdCount == 0 && type.GetField("_pendingFrequencyChange", PrivateInstance)!.GetValue(model) is null,
            "Partial raw movement or centering opened the OSD or queued a CAT adjustment.");
        input.Invoke(model, new object[] { 7, 1, time + Stopwatch.Frequency + 1, false, false, false, false, false });
        Assert(osdCount == 1, "A complete logical step did not open the OSD.");
        model.TuningEncoderDivider = 4;
        Reset();
        Assert(Pulse(3) == 0, "Partial motion was not accumulated before override changes.");
        var setOverride = type.GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
        var clearOverride = type.GetMethod("ClearEncoderOverrideFromApi", PrivateInstance)!;
        var outcome = setOverride.Invoke(model, new object[] { "main.volume" })!;
        Assert((bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!, "Override activation failed.");
        clearOverride.Invoke(model, null);
        Assert(Pulse(1) == 0 && Pulse(3) == 1, "An override round-trip retained the remainder.");
    }
    finally
    {
        catGate.Release();
        model.Dispose();
        if (File.Exists(path)) File.Delete(path);
        var directory = Path.GetDirectoryName(path)!;
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
    Console.WriteLine("Raw encoder motion and centering checks passed.");
    return;
}

if (args.Contains("--encoder-settings-only") || args.Contains("--encoder-divider-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var settingsPath = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "encoder.json");
    var storeType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!;
    var store = Activator.CreateInstance(storeType, settingsPath)!;
    var model = CreateModelWithStores(null, store);
    var step = typeof(MainViewModel).GetMethod("GetEncoderStepHz", PrivateInstance)!;
    int Step(MainViewModel target, bool alt, bool control, bool shift = false) =>
        (int)step.Invoke(target, new object[] { alt, control, shift, false })!;
    var window = new MainWindow { DataContext = model };
    try
    {
        Assert(model.EncoderShiftStepHz == "3000" && model.EncoderNormalStepHz == "500"
            && model.EncoderAltStepHz == "10" && model.EncoderControlStepHz == "100"
            && !model.DisableEncoderTuningForDataU && model.EncoderResolutionDivider == 100
            && model.TuningEncoderDivider == 100 && model.EncoderAutoCenterEnabled
            && model.EncoderIdleTimeoutMilliseconds == 500 && model.RfPassbandHighlightIntensity == 15,
            "Default encoder steps were not loaded.");
        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        File.WriteAllText(settingsPath, "{\"NormalHz\":250,\"AltHz\":25,\"AltControlHz\":5}");
        var legacy = CreateModelWithStores(null, store);
        try
        {
            Assert(legacy.EncoderShiftStepHz == "3000" && legacy.EncoderNormalStepHz == "250"
                && legacy.EncoderAltStepHz == "5" && legacy.EncoderControlStepHz == "25"
                && !legacy.DisableEncoderTuningForDataU && legacy.EncoderOsdEnabled && legacy.EncoderResolutionDivider == 100
                && legacy.TuningSpectrumEnabled && legacy.EncoderAutoCenterEnabled
                && legacy.EncoderIdleTimeoutMilliseconds == 500
                && legacy.RfPassbandHighlightIntensity == 15
                && legacy.TuningOsdShortcutAssignment.ModifierText == "Win + Shift"
                && Step(legacy, false, true) == 25 && Step(legacy, true, true) == 5,
                "Existing encoder step values were not retained.");
        }
        finally { legacy.Dispose(); }
        foreach (var (spectrum, automatic, expected) in new[]
        {
            (true, true, true), (true, false, false), (false, true, false), (false, false, false)
        })
        {
            File.WriteAllText(settingsPath,
                $"{{\"TuningSpectrumEnabled\":{spectrum.ToString().ToLowerInvariant()},"
                + $"\"AutomaticFrequencyOsdEnabled\":{automatic.ToString().ToLowerInvariant()}}}");
            var migrated = CreateModelWithStores(null, store);
            try
            {
                Assert(migrated.TuningSpectrumEnabled == expected,
                    "The former OSD settings did not preserve the automatic display preference.");
                migrated.TuningSpectrumEnabled = !expected;
                var reloaded = CreateModelWithStores(null, store);
                try
                {
                    Assert(reloaded.TuningSpectrumEnabled == !expected,
                        "A migrated automatic display setting could not be changed persistently.");
                }
                finally { reloaded.Dispose(); }
            }
            finally { migrated.Dispose(); }
        }
        File.WriteAllText(settingsPath,
            "{\"FastModifiers\":9,\"SlowModifiers\":1,\"FineModifiers\":2,\"MainVolumeModifiers\":3,\"SubVolumeModifiers\":4}");
        var legacyShortcutConflict = CreateModelWithStores(null, store);
        try
        {
            Assert(legacyShortcutConflict.TuningOsdShortcutAssignment.ModifierText == "Brak",
                "A legacy encoder assignment conflicting with the new default shortcut was not preserved safely.");
        }
        finally { legacyShortcutConflict.Dispose(); }
        File.WriteAllText(settingsPath, "{\"ResolutionDivider\":4}");
        var legacyDivider = CreateModelWithStores(null, store);
        try
        {
            Assert(legacyDivider.EncoderResolutionDivider == 4 && legacyDivider.TuningEncoderDivider == 4,
                "A legacy encoder divider was not copied to the tuning divider.");
        }
        finally { legacyDivider.Dispose(); }
        File.WriteAllText(settingsPath,
            "{\"NormalHz\":500,\"AltHz\":100,\"AltControlHz\":10,\"ShiftHz\":3000," +
            "\"FastModifiers\":1,\"SlowModifiers\":2,\"FineModifiers\":4,\"MainVolumeModifiers\":5,\"SubVolumeModifiers\":3}");
        var existing = CreateModelWithStores(null, store);
        try
        {
            Assert(!existing.HasEncoderTuningSettingsError
                && Step(existing, false, false, true) == 3000 && Step(existing, true, false) == 10
                && Step(existing, true, true) == 0,
                "Existing saved modifier assignments were replaced by new defaults.");
        }
        finally { existing.Dispose(); }
        File.Delete(settingsPath);
        window.Show();
        var settingsWindow = new SettingsWindow(model);
        settingsWindow.AttachOwner(window);
        settingsWindow.Show();
        EncoderSettingsView GetEncoderSettingsView() =>
            settingsWindow.FindControl<ContentPresenter>("SettingsCategoryContent")?.Content as EncoderSettingsView
            ?? throw new InvalidOperationException("The Encoder settings view is missing.");
        OsdSettingsView GetOsdSettingsView() =>
            settingsWindow.FindControl<ContentPresenter>("SettingsCategoryContent")?.Content as OsdSettingsView
            ?? throw new InvalidOperationException("The OSD settings view is missing.");
        typeof(SettingsWindow).GetMethod("SelectCategory", PrivateInstance)!
            .Invoke(settingsWindow, new object[] { "Encoder" });
        Dispatcher.UIThread.RunJobs();
        var encoderSettings = GetEncoderSettingsView();
        Assert(ReferenceEquals(encoderSettings.DataContext, model),
            "The Encoder settings view was not bound to the active ViewModel.");
        var normal = encoderSettings.FindControl<TextBox>("EncoderNormalStepInput")!;
        var alt = encoderSettings.FindControl<TextBox>("EncoderAltStepInput")!;
        var control = encoderSettings.FindControl<TextBox>("EncoderControlStepInput")!;
        var shift = encoderSettings.FindControl<TextBox>("EncoderShiftStepInput")!;
        var disableDataUEncoderTuning = encoderSettings.FindControl<CheckBox>("DisableEncoderTuningForDataUCheckBox")!;
        var save = encoderSettings.FindControl<Button>("SaveEncoderTuningButton")!;
        Assert(shift.Text == "3000" && normal.Text == "500" && alt.Text == "10" && control.Text == "100"
            && Grid.GetRow(shift) < Grid.GetRow(normal) && Grid.GetRow(control) < Grid.GetRow(alt),
            "Encoder step inputs did not show their defaults.");
        Assert(disableDataUEncoderTuning.IsChecked == false,
            "The DATA-U encoder tuning checkbox should default to unchecked.");
        typeof(SettingsWindow).GetMethod("SelectCategory", PrivateInstance)!
            .Invoke(settingsWindow, new object[] { "Osd" });
        Dispatcher.UIThread.RunJobs();
        var osdSettings = GetOsdSettingsView();
        Assert(ReferenceEquals(osdSettings.DataContext, model),
            "The OSD settings view was not bound to the active ViewModel.");
        var highlight = osdSettings.FindControl<Slider>("RfPassbandHighlightIntensitySlider")!;
        var highlightValue = osdSettings.FindControl<TextBlock>("RfPassbandHighlightIntensityValue")!;
        Assert(highlight.Minimum == 0 && highlight.Maximum == 100 && highlight.TickFrequency == 5
            && highlight.SmallChange == 5 && highlight.LargeChange == 5 && highlight.IsSnapToTickEnabled
            && highlight.Value == 15 && highlightValue.Text == "15%",
            "The RF passband intensity slider did not display its expected range and default.");
        highlight.Value = 35;
        Dispatcher.UIThread.RunJobs();
        Assert(model.RfPassbandHighlightIntensity == 35 && highlightValue.Text == "35%",
            "The RF passband intensity slider did not update its value and label.");
        var restoredIntensity = CreateModelWithStores(null, store);
        try { Assert(restoredIntensity.RfPassbandHighlightIntensity == 35, "The RF passband intensity was not restored."); }
        finally { restoredIntensity.Dispose(); }
        highlight.Value = 0;
        Dispatcher.UIThread.RunJobs();
        Assert(model.RfPassbandHighlightIntensity == 0 && highlightValue.Text == "0%",
            "The RF passband intensity slider did not accept zero.");
        restoredIntensity = CreateModelWithStores(null, store);
        try { Assert(restoredIntensity.RfPassbandHighlightIntensity == 0, "Zero passband intensity was not restored."); }
        finally { restoredIntensity.Dispose(); }
        var encoderOsd = osdSettings.FindControl<CheckBox>("EncoderOsdEnabledCheckBox")!;
        Assert(encoderOsd.IsChecked == true, "The encoder OSD checkbox should default to checked.");
        var boundaryLines = osdSettings.FindControl<CheckBox>("RfPassbandBoundaryLinesEnabledCheckBox")!;
        Assert(boundaryLines.IsChecked == true && model.RfPassbandBoundaryLinesEnabled,
            "RF passband boundary lines should default to enabled in the UI and model.");
        boundaryLines.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert(!model.RfPassbandBoundaryLinesEnabled,
            "The RF passband boundary lines checkbox did not update its setting.");
        var restoredBoundaryLines = CreateModelWithStores(null, store);
        try
        {
            Assert(!restoredBoundaryLines.RfPassbandBoundaryLinesEnabled,
                "The disabled RF passband boundary lines setting was not restored.");
        }
        finally { restoredBoundaryLines.Dispose(); }
        var colorSchemeCombo = osdSettings.FindControl<ComboBox>("RfPassbandColorSchemeComboBox")!;
        var colorSchemeType = typeof(MainViewModel).Assembly.GetType(
            "FTX1Control.Services.RfPassbandColorScheme")!;
        Assert(colorSchemeCombo.SelectedItem?.Equals(Enum.Parse(colorSchemeType, "Default")) == true
                && model.RfPassbandColorScheme.ToString() == "Default",
            "The RF passband color scheme should default to Default.");
        colorSchemeCombo.SelectedItem = Enum.Parse(colorSchemeType, "Amber");
        Dispatcher.UIThread.RunJobs();
        Assert(model.RfPassbandColorScheme.ToString() == "Amber",
            "The RF passband color scheme ComboBox did not update immediately.");
        var restoredColorScheme = CreateModelWithStores(null, store);
        try
        {
            Assert(restoredColorScheme.RfPassbandColorScheme.ToString() == "Amber",
                "The selected RF passband color scheme was not restored.");
        }
        finally { restoredColorScheme.Dispose(); }
        var automaticFrequencyOsd = osdSettings.FindControl<CheckBox>("TuningSpectrumEnabledCheckBox")!;
        Assert(automaticFrequencyOsd.IsChecked == true && model.TuningSpectrumEnabled,
            "Automatic frequency OSD should default to enabled in the UI and model.");
        automaticFrequencyOsd.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert(!model.TuningSpectrumEnabled, "The automatic frequency OSD checkbox did not update its setting.");
        var restoredAutomaticOsd = CreateModelWithStores(null, store);
        try
        {
            Assert(!restoredAutomaticOsd.TuningSpectrumEnabled,
                "The disabled automatic frequency OSD setting was not restored.");
        }
        finally { restoredAutomaticOsd.Dispose(); }
        model.TuningSpectrumEnabled = true;
        Dispatcher.UIThread.RunJobs();
        Assert(automaticFrequencyOsd.IsChecked == true,
            "The automatic frequency OSD checkbox did not reflect the model setting.");
        restoredAutomaticOsd = CreateModelWithStores(null, store);
        try
        {
            Assert(restoredAutomaticOsd.TuningSpectrumEnabled,
                "The re-enabled automatic frequency OSD setting was not restored.");
        }
        finally { restoredAutomaticOsd.Dispose(); }
        encoderOsd.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert(!model.EncoderOsdEnabled, "The OSD checkbox did not update its setting.");
        encoderOsd.IsChecked = true;
        typeof(SettingsWindow).GetMethod("SelectCategory", PrivateInstance)!
            .Invoke(settingsWindow, new object[] { "Encoder" });
        Dispatcher.UIThread.RunJobs();
        encoderSettings = GetEncoderSettingsView();
        Assert(ReferenceEquals(encoderSettings.DataContext, model),
            "The Encoder settings view was not bound to the active ViewModel.");
        normal = encoderSettings.FindControl<TextBox>("EncoderNormalStepInput")!;
        alt = encoderSettings.FindControl<TextBox>("EncoderAltStepInput")!;
        control = encoderSettings.FindControl<TextBox>("EncoderControlStepInput")!;
        shift = encoderSettings.FindControl<TextBox>("EncoderShiftStepInput")!;
        disableDataUEncoderTuning = encoderSettings.FindControl<CheckBox>("DisableEncoderTuningForDataUCheckBox")!;
        save = encoderSettings.FindControl<Button>("SaveEncoderTuningButton")!;
        var dividerInput = encoderSettings.FindControl<NumericUpDown>("EncoderResolutionDividerInput")!;
        var centerCheck = encoderSettings.FindControl<CheckBox>("EncoderAutoCenterCheckBox")!;
        var idleInput = encoderSettings.FindControl<NumericUpDown>("EncoderIdleTimeoutInput")!;
        Assert(centerCheck.IsChecked == true && idleInput.IsEnabled && idleInput.Value == 500
            && idleInput.Minimum == 100 && idleInput.Maximum == 2000 && idleInput.Increment == 100,
            "Encoder centering controls have incorrect defaults or bounds.");
        centerCheck.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert(!model.EncoderAutoCenterEnabled && !idleInput.IsEnabled, "Disabling centering did not disable timeout.");
        model.EncoderIdleTimeoutMilliseconds = 900;
        var restoredCenter = CreateModelWithStores(null, store);
        try
        {
            Assert(!restoredCenter.EncoderAutoCenterEnabled && restoredCenter.EncoderIdleTimeoutMilliseconds == 900,
                "Encoder centering settings were not persisted.");
        }
        finally { restoredCenter.Dispose(); }
        centerCheck.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert(model.EncoderAutoCenterEnabled && idleInput.IsEnabled, "Re-enabling centering did not enable timeout.");
        model.EncoderIdleTimeoutMilliseconds = 500;
        Assert(dividerInput.Value == 100 && dividerInput.Minimum == 1 && dividerInput.Maximum == 1000,
            "The encoder divider input has incorrect defaults or bounds.");
        Assert(!dividerInput.ShowButtonSpinner && !dividerInput.AllowSpin,
            "The encoder divider input should only allow typing, without spinner controls.");
        dividerInput.Value = 1000;
        Dispatcher.UIThread.RunJobs();
        Assert(model.EncoderResolutionDivider == 1000, "The encoder divider input did not update its setting.");
        var tuningDividerInput = encoderSettings.FindControl<NumericUpDown>("TuningEncoderDividerInput")!;
        Assert(tuningDividerInput.Value == 100 && tuningDividerInput.Minimum == 1
            && tuningDividerInput.Maximum == 1000 && !tuningDividerInput.ShowButtonSpinner
            && !tuningDividerInput.AllowSpin,
            "The tuning encoder divider input has incorrect defaults or bounds.");
        tuningDividerInput.Value = 16;
        Dispatcher.UIThread.RunJobs();
        Assert(model.TuningEncoderDivider == 16 && model.EncoderResolutionDivider == 1000,
            "Changing the tuning divider also changed the regular encoder divider.");
        var restoredDivider = CreateModelWithStores(null, store);
        try
        {
            Assert(restoredDivider.EncoderResolutionDivider == 1000 && restoredDivider.TuningEncoderDivider == 16,
                "The encoder dividers were not restored independently after restarting.");
        }
        finally { restoredDivider.Dispose(); }
        model.EncoderResolutionDivider = 10;
        Dispatcher.UIThread.RunJobs();
        Assert(dividerInput.Value == 10 && tuningDividerInput.Value == 16,
            "Changing the regular divider altered the tuning divider input.");
        model.TuningEncoderDivider = 4;
        Dispatcher.UIThread.RunJobs();
        Assert(model.TuningEncoderDivider == 4 && model.EncoderResolutionDivider == 10,
            "Changing the tuning divider also changed the regular encoder divider.");
        foreach (var invalidDivider in new[] { 0, 1001 })
        {
            try
            {
                model.EncoderResolutionDivider = invalidDivider;
                throw new InvalidOperationException("An out-of-range encoder divider was accepted.");
            }
            catch (ArgumentOutOfRangeException) { }
        }
        var dividerModel = CreateModelWithStores(null, store);
        var encoderInput = typeof(MainViewModel).GetMethod("OnEncoderInput", PrivateInstance)!;
        var requestedFrequency = typeof(MainViewModel).GetMethod("GetRequestedFrequency", PrivateInstance)!;
        var dividerSemaphore = (SemaphoreSlim)typeof(MainViewModel).GetField("_catOperation", PrivateInstance)!
            .GetValue(dividerModel)!;
        var frequencyField = typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!;
        var operationsCancellationField = typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!;
        var activeOverrideField = typeof(MainViewModel).GetField("_encoderOverrideFunction", PrivateInstance)!;
        var deadlineField = typeof(MainViewModel).GetField("_encoderOverrideDeadlineTimestamp", PrivateInstance)!;
        var overrideGenerationField = typeof(MainViewModel).GetField("_encoderOverrideGeneration", PrivateInstance)!;
        var overrideTimer = (DispatcherTimer)typeof(MainViewModel)
            .GetField("_encoderOverrideTimer", PrivateInstance)!.GetValue(dividerModel)!;
        try
        {
            dividerModel.EncoderResolutionDivider = 4;
            dividerModel.TuningEncoderDivider = 16;
            dividerModel.EncoderNormalStepHz = "1";
            dividerModel.EncoderControlStepHz = "1";
            dividerModel.EncoderAltStepHz = "1";
            dividerModel.EncoderShiftStepHz = "1";
            dividerModel.SaveEncoderTuningSettingsCommand.Execute(null);
            dividerModel.IsConnected = true;
            dividerModel.TransmitVfo = 0;
            frequencyField.SetValue(dividerModel, 7_100_000);
            operationsCancellationField.SetValue(dividerModel, new CancellationTokenSource());
            dividerSemaphore.Wait();
            int RequestedFrequency() => (int)requestedFrequency.Invoke(dividerModel, new object[] { 0 })!;
            void Turn(int steps, bool alt = false, bool control = false) =>
                encoderInput.Invoke(dividerModel, new object[] { steps * 4, alt, control, false, false, false });
            foreach (var modifiers in new[] { (Alt: false, Control: false), (Alt: false, Control: true),
                         (Alt: true, Control: true), (Alt: true, Control: false) })
            {
                var before = RequestedFrequency();
                for (var i = 0; i < 3; i++)
                {
                    Turn(1, modifiers.Alt, modifiers.Control);
                    Assert(RequestedFrequency() == before,
                        "A tuning action occurred before 16 physical encoder pulses.");
                }
                Turn(1, modifiers.Alt, modifiers.Control);
                Assert(RequestedFrequency() == before + 1,
                    "A tuning action did not occur after 16 physical encoder pulses.");
                for (var i = 0; i < 3; i++)
                {
                    Turn(-1, modifiers.Alt, modifiers.Control);
                    Assert(RequestedFrequency() == before + 1,
                        "Reverse tuning occurred before 16 physical encoder pulses.");
                }
                Turn(-1, modifiers.Alt, modifiers.Control);
                Assert(RequestedFrequency() == before,
                    "Reverse tuning did not occur after 16 physical encoder pulses.");
            }

            var beforeOverride = RequestedFrequency();
            Turn(1);
            var volumeBefore = dividerModel.MainVolumeLevel;
            var activateOverride = typeof(MainViewModel).GetMethod("SetEncoderOverrideFromApi", PrivateInstance)!;
            var overrideOutcome = activateOverride.Invoke(dividerModel, new object[] { "main.volume" })!;
            Assert((bool)overrideOutcome.GetType().GetProperty("Success")!.GetValue(overrideOutcome)!,
                "The Stream Deck encoder override could not be activated during tuning.");
            Turn(1);
            Assert(dividerModel.MainVolumeLevel == volumeBefore + 5
                && RequestedFrequency() == beforeOverride,
                "An override did not use the regular divider or discard the tuning remainder.");
            deadlineField.SetValue(dividerModel, Stopwatch.GetTimestamp() - 1);
            typeof(MainViewModel).GetMethod("ExpireEncoderOverrideIfNeeded", PrivateInstance)!
                .Invoke(dividerModel, null);
            Assert(activeOverrideField.GetValue(dividerModel) is null,
                "The encoder override did not expire.");
            for (var i = 0; i < 3; i++)
            {
                Turn(1);
                Assert(RequestedFrequency() == beforeOverride,
                    "Tuning resumed using the override's leftover pulses.");
            }
            Turn(1);
            Assert(RequestedFrequency() == beforeOverride + 1,
                "Tuning did not resume after the override expired.");

            bool IsOverrideActive(object outcome) =>
                (bool)outcome.GetType().GetProperty("EncoderOverrideActive")!.GetValue(outcome)!;
            var repeatedOn = activateOverride.Invoke(dividerModel, new object[] { "main.volume" })!;
            var repeatedOff = activateOverride.Invoke(dividerModel, new object[] { "main.volume" })!;
            var repeatedOnAgain = activateOverride.Invoke(dividerModel, new object[] { "main.volume" })!;
            Assert(IsOverrideActive(repeatedOn) && !IsOverrideActive(repeatedOff)
                && IsOverrideActive(repeatedOnAgain)
                && (string?)activeOverrideField.GetValue(dividerModel) == "main.volume",
                "Rapid repeated presses did not toggle the same override on and off.");

            var justBeforeTimeout = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10;
            deadlineField.SetValue(dividerModel, justBeforeTimeout);
            var manuallyCleared = activateOverride.Invoke(dividerModel, new object[] { "main.volume" })!;
            typeof(MainViewModel).GetMethod("ExpireEncoderOverrideIfNeeded", PrivateInstance)!
                .Invoke(dividerModel, null);
            Assert(!IsOverrideActive(manuallyCleared) && activeOverrideField.GetValue(dividerModel) is null
                && !overrideTimer.IsEnabled,
                "Manual deactivation immediately before timeout was not preserved.");
            var refreshAfterToggle = typeof(MainViewModel).GetMethod("RefreshEncoderDial", PrivateInstance)!;
            refreshAfterToggle.Invoke(dividerModel, new object[]
            {
                new Func<int, bool>(key => key is 0x10 or 0x12)
            });
            var dialAction = typeof(MainViewModel).GetField("_encoderDialAction", PrivateInstance)!;
            Assert(dialAction.GetValue(dividerModel)!.ToString() == "MainVolume",
                "Manual deactivation did not restore the assigned keyboard-modifier function.");
            refreshAfterToggle.Invoke(dividerModel, new object[] { new Func<int, bool>(_ => false) });

            activateOverride.Invoke(dividerModel, new object[] { "main.volume" });
            var oldGeneration = (long)overrideGenerationField.GetValue(dividerModel)!;
            var previousDeadline = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 10;
            deadlineField.SetValue(dividerModel, previousDeadline);
            activateOverride.Invoke(dividerModel, new object[] { "sub.volume" });
            var nextDeadline = (long)deadlineField.GetValue(dividerModel)!;
            deadlineField.SetValue(dividerModel, Stopwatch.GetTimestamp() - 1);
            var staleDeactivation = (bool)typeof(MainViewModel)
                .GetMethod("DeactivateEncoderOverride", PrivateInstance)!
                .Invoke(dividerModel, new object?[] { null, oldGeneration, true, false })!;
            Assert(!staleDeactivation && (string?)activeOverrideField.GetValue(dividerModel) == "sub.volume",
                "A stale timer generation cleared the newly selected override.");
            deadlineField.SetValue(dividerModel, nextDeadline);
            typeof(MainViewModel).GetMethod("ExpireEncoderOverrideIfNeeded", PrivateInstance)!
                .Invoke(dividerModel, null);
            Assert((string?)activeOverrideField.GetValue(dividerModel) == "sub.volume"
                && nextDeadline > previousDeadline && overrideTimer.IsEnabled,
                "A delayed timeout from the previous function cleared a newly selected override.");
            typeof(MainViewModel).GetMethod("ClearEncoderOverrideFromApi", PrivateInstance)!
                .Invoke(dividerModel, null);

            var beforeSettingsChange = RequestedFrequency();
            dividerModel.EncoderNormalStepHz = "500";
            dividerModel.EncoderControlStepHz = "100";
            dividerModel.EncoderAltStepHz = "10";
            dividerModel.EncoderShiftStepHz = "3000";
            dividerModel.SaveEncoderTuningSettingsCommand.Execute(null);
            Assert(!dividerModel.HasEncoderTuningSettingsError && RequestedFrequency() == beforeSettingsChange,
                "Saving tuning steps failed or changed the frequency.");
            var beforeFine = RequestedFrequency();
            for (var i = 0; i < 4; i++) Turn(1, alt: true, control: true);
            Assert(RequestedFrequency() == (beforeFine / 10 + 1) * 10,
                "Fine tuning did not align after a complete divided step.");
            var afterFine = RequestedFrequency();
            var refreshDial = typeof(MainViewModel).GetMethod("RefreshEncoderDial", PrivateInstance)!;
            foreach (var keys in new[] { new[] { 0x11, 0x12 }, new[] { 0x12 }, Array.Empty<int>() })
            {
                refreshDial.Invoke(dividerModel, new object[] { new Func<int, bool>(keys.Contains) });
                Assert(RequestedFrequency() == afterFine,
                    "Changing tuning modifiers without motion changed frequency.");
            }
            Turn(0);
            Assert(RequestedFrequency() == afterFine, "Zero encoder motion changed frequency.");
            for (var i = 0; i < 3; i++)
            {
                Turn(1);
                Assert(RequestedFrequency() == afterFine,
                    "Normal tuning aligned before the divider produced a complete step.");
            }
            Turn(1);
            Assert(RequestedFrequency() == (afterFine / 500 + 1) * 500,
                "Normal tuning did not align after the divider produced a complete step.");
            for (var i = 0; i < 4; i++) Turn(1, alt: true, control: true);
            var beforeFast = RequestedFrequency();
            for (var i = 0; i < 4; i++) Turn(1, alt: true);
            Assert(RequestedFrequency() == (beforeFast / 3000 + 1) * 3000,
                "Fast tuning did not align after fine tuning and a complete divided step.");
            for (var i = 0; i < 4; i++) Turn(1, alt: true, control: true);
            var beforeReverse = RequestedFrequency();
            Turn(-8, alt: true);
            Assert(RequestedFrequency() == (beforeReverse / 3000 - 1) * 3000,
                "Accelerated reverse motion did not apply two divided fast-tuning steps.");

            var applyDivider = typeof(MainViewModel).GetMethod("ApplyEncoderDivider", PrivateInstance)!;
            var actionType = typeof(MainViewModel).GetNestedType("EncoderAction", BindingFlags.NonPublic)!;
            var normalAction = Enum.Parse(actionType, "Normal");
            int ApplyOverridePulses(int steps, string function) =>
                (int)applyDivider.Invoke(dividerModel, new[] { (object)(steps * 4), normalAction, function })!;
            foreach (var function in new[]
                     {
                         "tx.power", "main.volume", "sub.volume", "main.rfGain", "sub.rfGain",
                         "main.squelch", "sub.squelch", "nb.level", "dnr.level", "dLevel",
                         "proc.level", "agc.mode", "filter.width", "filter.shift", "pinnedFrequency.select", "future.function"
                     })
            {
                Assert(ApplyOverridePulses(1, function) == 1,
                    $"{function} did not execute after 4 physical encoder pulses.");
                Assert(ApplyOverridePulses(-1, function) == -1,
                    $"Reverse {function} did not execute after 4 physical encoder pulses.");
            }

            foreach (var function in new[] { "filter.notch", "filter.contour" })
            {
                for (var i = 0; i < 3; i++)
                    Assert(ApplyOverridePulses(1, function) == 0,
                        $"{function} executed before 16 physical encoder pulses.");
                Assert(ApplyOverridePulses(1, function) == 1,
                    $"{function} did not use the tuning divider.");
                for (var i = 0; i < 3; i++)
                    Assert(ApplyOverridePulses(-1, function) == 0,
                        $"Reverse {function} executed before 16 physical encoder pulses.");
                Assert(ApplyOverridePulses(-1, function) == -1,
                    $"Reverse {function} did not use the tuning divider.");
                Assert(ApplyOverridePulses(1, function) == 0, "No partial filter step was accumulated.");
            }

            typeof(MainViewModel).GetProperty("_mainModeCode", PrivateInstance)!.SetValue(dividerModel, '2');
            typeof(MainViewModel).GetField("_mainFilterState", PrivateInstance)!.SetValue(dividerModel,
                new ReceiverFilterCatState(1, 0, true, 1950, true, 2450));
            var dialActionField = typeof(MainViewModel).GetField("_encoderDialAction", PrivateInstance)!;
            var getActiveOverride = typeof(MainViewModel).GetMethod("GetActiveEncoderOverrideFunction", PrivateInstance)!;
            int ApplyActivePulses(int steps)
            {
                var action = dialActionField.GetValue(dividerModel)!;
                var function = action.Equals(normalAction) ? getActiveOverride.Invoke(dividerModel, null) : null;
                return (int)applyDivider.Invoke(dividerModel, new[] { (object)(steps * 4), action, function })!;
            }
            foreach (var function in new[] { "filter.notch", "filter.contour" })
            {
                var outcome = activateOverride.Invoke(dividerModel, new object[] { function })!;
                Assert((bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!,
                    $"{function} override could not be activated.");
                refreshDial.Invoke(dividerModel, new object[] { new Func<int, bool>(_ => false) });
                Assert(ApplyActivePulses(1) == 0 && ApplyActivePulses(3) == 1,
                    $"{function} override did not select the tuning divider or retained another function's remainder.");

                dividerModel.TuningEncoderDivider = 8;
                Assert(ApplyActivePulses(1) == 0 && ApplyActivePulses(1) == 1,
                    $"Changing the tuning divider did not affect the active {function} override.");
                Assert(ApplyActivePulses(1) == 0, "No partial override step was accumulated.");
                refreshDial.Invoke(dividerModel, new object[] { new Func<int, bool>(
                    key => key is 0x10 or 0x12) });
                Assert(dialActionField.GetValue(dividerModel)!.Equals(Enum.Parse(actionType, "MainVolume"))
                    && ApplyActivePulses(1) == 1,
                    "MAIN volume modifiers did not use the basic divider while a filter override was active.");
                refreshDial.Invoke(dividerModel, new object[] { new Func<int, bool>(_ => false) });
                Assert(ApplyActivePulses(1) == 0,
                    "Returning to a filter override retained pulses from the modifier function.");
                deadlineField.SetValue(dividerModel, Stopwatch.GetTimestamp() - 1);
                typeof(MainViewModel).GetMethod("ExpireEncoderOverrideIfNeeded", PrivateInstance)!
                    .Invoke(dividerModel, null);
                refreshDial.Invoke(dividerModel, new object[] { new Func<int, bool>(_ => false) });
                Assert(activeOverrideField.GetValue(dividerModel) is null
                    && ApplyActivePulses(1) == 0 && ApplyActivePulses(1) == 1,
                    "Override expiry did not restore normal tuning with a fresh pulse accumulator.");
                outcome = activateOverride.Invoke(dividerModel, new object[] { function })!;
                Assert((bool)outcome.GetType().GetProperty("Success")!.GetValue(outcome)!,
                    $"{function} override could not be reactivated.");
                deadlineField.SetValue(dividerModel, Stopwatch.GetTimestamp() - 1);
                typeof(MainViewModel).GetMethod("ExpireEncoderOverrideIfNeeded", PrivateInstance)!
                    .Invoke(dividerModel, null);
                refreshDial.Invoke(dividerModel, new object[] { new Func<int, bool>(
                    key => key is 0x10 or 0x12) });
                Assert(activeOverrideField.GetValue(dividerModel) is null && ApplyActivePulses(1) == 1,
                    "Override expiry did not restore the basic divider for MAIN volume.");
                dividerModel.TuningEncoderDivider = 16;
            }
        }
        finally
        {
            dividerSemaphore.Release();
            dividerModel.Dispose();
        }
        shift.Text = "4000";
        normal.Text = "250";
        alt.Text = "25";
        control.Text = "5";
        Dispatcher.UIThread.RunJobs();
        Assert(Step(model, false, true) == 100 && Step(model, true, false) == 3000,
            "Unapplied input changed the active encoder step.");
        save.Command!.Execute(save.CommandParameter);
        Assert(!model.HasEncoderTuningSettingsError && File.Exists(settingsPath)
            && Step(model, false, false) == 250 && Step(model, false, true) == 5
            && Step(model, true, true) == 25 && Step(model, true, false) == 4000,
            "Saving did not apply all four encoder steps.");
        disableDataUEncoderTuning.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert(model.DisableEncoderTuningForDataU,
            "The DATA-U encoder tuning checkbox did not update its setting.");
        var restoredDataUSetting = CreateModelWithStores(null, store);
        try
        {
            Assert(restoredDataUSetting.DisableEncoderTuningForDataU,
                "The DATA-U encoder tuning setting was not restored after restarting.");
        }
        finally { restoredDataUSetting.Dispose(); }
        disableDataUEncoderTuning.IsChecked = false;
        Dispatcher.UIThread.RunJobs();
        Assert(!model.DisableEncoderTuningForDataU,
            "Unchecking the DATA-U encoder tuning option did not restore encoder tuning.");
        var saved = File.ReadAllText(settingsPath);
        foreach (var invalid in new[] { "", "0", "-1", "abc", "100001", "999999999" })
        {
            model.EncoderControlStepHz = invalid;
            model.SaveEncoderTuningSettingsCommand.Execute(null);
            Assert(model.HasEncoderTuningSettingsError && Step(model, false, true) == 5
                && File.ReadAllText(settingsPath) == saved,
                $"Invalid encoder step '{invalid}' changed the saved or active settings.");
        }
        var restored = CreateModelWithStores(null, store);
        try
        {
            Assert(restored.EncoderShiftStepHz == "4000" && restored.EncoderNormalStepHz == "250"
                && restored.EncoderAltStepHz == "25" && restored.EncoderControlStepHz == "5"
                && Step(restored, false, true) == 5 && Step(restored, true, false) == 4000,
                "Encoder steps were not restored after restarting.");
        }
        finally { restored.Dispose(); }

        model.EncoderNormalStepHz = "100000";
        model.EncoderAltStepHz = "1";
        model.EncoderControlStepHz = "1";
        model.EncoderShiftStepHz = "100001";
        model.SaveEncoderTuningSettingsCommand.Execute(null);
        Assert(model.HasEncoderTuningSettingsError && Step(model, true, false) == 4000,
            "Out-of-range fast step was accepted.");
        model.EncoderShiftStepHz = "1";
        model.SaveEncoderTuningSettingsCommand.Execute(null);
        Assert(!model.HasEncoderTuningSettingsError && Step(model, false, false) == 100_000
            && Step(model, false, true) == 1 && Step(model, true, false) == 1,
            "Valid step boundaries were rejected.");

        File.WriteAllText(settingsPath, "{\"NormalHz\":100001,\"AltHz\":25,\"AltControlHz\":5}");
        var invalidSaved = CreateModelWithStores(null, store);
        try
        {
            Assert(invalidSaved.HasEncoderTuningSettingsError && Step(invalidSaved, false, false) == 500,
                "Invalid saved encoder steps were not reported.");
        }
        finally { invalidSaved.Dispose(); }

        var badStore = Activator.CreateInstance(storeType, Path.GetDirectoryName(settingsPath)!)!;
        var unavailable = CreateModelWithStores(null, badStore);
        try
        {
            unavailable.EncoderNormalStepHz = "250";
            unavailable.SaveEncoderTuningSettingsCommand.Execute(null);
            Assert(unavailable.HasEncoderTuningSettingsError && Step(unavailable, false, false) == 500,
                "A failed settings save changed the active encoder step or was not reported.");
            unavailable.EncoderResolutionDivider = 250;
            Assert(unavailable.HasEncoderTuningSettingsError && unavailable.EncoderResolutionDivider == 100,
                "A failed divider save changed the active divider or was not reported.");
        }
        finally { unavailable.Dispose(); }
    }
    finally
    {
        window.Close();
        model.Dispose();
        if (File.Exists(settingsPath)) File.Delete(settingsPath);
        var directory = Path.GetDirectoryName(settingsPath)!;
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
    if (args.Contains("--encoder-divider-only"))
    {
        Console.WriteLine("Encoder divider and tuning settings checks passed.");
        return;
    }
    var assembly = typeof(MainViewModel).Assembly;
    var widthMethod = typeof(MainViewModel).GetMethod("GetWidthHz",
        System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
    Assert((int?)widthMethod.Invoke(null, new object?[] { 20, '2' }) == 3000,
        "USB WIDTH code 20 did not map to 3000 Hz.");
    Assert((int?)widthMethod.Invoke(null, new object?[] { 0, '2' }) == 3000,
        "Unread/default USB WIDTH was not kept distinct from a false zero-width state.");
    Assert((int?)widthMethod.Invoke(null, new object?[] { 4, '3' }) == 200,
        "CW WIDTH code 04 did not map to 200 Hz.");
    Assert((int?)widthMethod.Invoke(null, new object?[] { 5, '3' }) == 250,
        "CW WIDTH code 05 did not map to 250 Hz.");
    Console.WriteLine("Encoder tuning settings and WIDTH mapping checks passed.");
    return;
}

if (args.Contains("--dial-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var stores = new[] { "CatLogSettingsStore", "HfPowerWarningSettingsStore", "Log4OmSettingsStore", "CloseAfterPowerOffSettingsStore" }
        .Select(name => Activator.CreateInstance(typeof(MainViewModel).Assembly.GetType("FTX1Control.Services." + name)!,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "settings"))!).ToArray();
    var model = CreateIsolatedModel(stores);
    var window = new MainWindow { DataContext = model };
    var availability = typeof(MainViewModel).GetMethod("SetEncoderAvailability", PrivateInstance)!;
    var update = typeof(MainViewModel).GetMethod("UpdateEncoderDial", PrivateInstance)!;
    var refresh = typeof(MainViewModel).GetMethod("RefreshEncoderDial", PrivateInstance)!;
    var modifierType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderModifiers")!;
    var timer = (DispatcherTimer)typeof(MainViewModel).GetField("_encoderDialTimer", PrivateInstance)!.GetValue(model)!;
    var language = LanguageService.IsEnglish ? 1 : 0;
    void Update(bool alt, bool control, bool shift, bool other) =>
        update.Invoke(model, new[] { Enum.ToObject(modifierType,
            (alt ? 4 : 0) | (control ? 2 : 0) | (shift ? 1 : 0)), (object)other });
    try
    {
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var dial = window.FindControl<TextBlock>("EncoderDialText")!;
        var clock = window.FindControl<TextBlock>("ClockText")!;
        availability.Invoke(model, new object[] { false });
        Assert(!dial.IsVisible && !timer.IsEnabled, "DIAL was visible or polled without an available encoder.");
        availability.Invoke(model, new object[] { true });
        Assert(dial.IsVisible && timer.IsEnabled && !model.IsConnected,
            "DIAL did not appear when the encoder became ready independently of the radio.");
        Assert(dial.FontSize * 3 == clock.FontSize * 2 && dial.FontWeight == FontWeight.Normal,
            "DIAL font size or weight was incorrect.");
        window.Width = 1000;
        window.UpdateLayout();
        var footer = (Grid)dial.Parent!;
        var position = dial.TranslatePoint(new Point(0, 0), footer)!.Value;
        Assert(Math.Abs(position.X + dial.Bounds.Width / 2 - footer.Bounds.Width / 2) < 1,
            "DIAL was not centered in the footer.");
        LanguageService.SetLanguage(0, savePreference: false);
        refresh.Invoke(model, new object[] { new Func<int, bool>(key => key == 0x11) });
        Assert(dial.Text == "ENCODER: Strojenie wolne", "ENCODER did not update from key state without encoder motion.");
        refresh.Invoke(model, new object[] { new Func<int, bool>(key => key is 0x11 or 0x41) });
        Assert(dial.Text == "ENCODER: Nieaktywne", "ENCODER did not detect another key during polling.");

        foreach (var (index, cases) in new[]
        {
            (0, new[] { "Strojenie", "Strojenie wolne", "Strojenie precyzyjne", "Strojenie szybkie",
                "Głośność MAIN", "Głośność SUB", "Nieaktywne" }),
            (1, new[] { "Tuning", "Slow tuning", "Fine tuning", "Fast tuning",
                "MAIN volume", "SUB volume", "Inactive" })
        })
        {
            LanguageService.SetLanguage(index, savePreference: false);
            Update(true, true, true, false);
            foreach (var (alt, control, shift, other, expected) in new[]
            {
                (false, false, false, false, cases[0]),
                (false, false, false, true, cases[0]),
                (false, true, false, false, cases[1]),
                (true, true, false, false, cases[2]),
                (true, false, false, false, cases[3]),
                (true, false, true, false, cases[4]),
                (false, true, true, false, cases[5]),
                (false, false, true, false, cases[6]),
                (true, true, true, false, cases[6]),
                (false, true, true, true, cases[6]),
                (true, false, false, true, cases[6])
            })
            {
                Update(alt, control, shift, other);
                Assert(model.EncoderDialText == "ENCODER: " + expected,
                    $"Incorrect DIAL function for Alt={alt}, Ctrl={control}, Shift={shift}, other={other}.");
                Assert(dial.Text == model.EncoderDialText, "The DIAL footer binding was not updated.");
            }
        }

        availability.Invoke(model, new object[] { false });
        Assert(!dial.IsVisible && !timer.IsEnabled, "DIAL did not hide or stop polling on disconnection.");
        availability.Invoke(model, new object[] { true });
        window.Close();
        Assert(!model.IsEncoderAvailable && !timer.IsEnabled, "DIAL polling was not stopped on disposal.");
        availability.Invoke(model, new object[] { true });
        Assert(!model.IsEncoderAvailable && !timer.IsEnabled, "A late HID notification revived a disposed DIAL.");
    }
    finally
    {
        LanguageService.SetLanguage(language, savePreference: false);
        window.Close();
        model.Dispose();
    }
    Console.WriteLine("DIAL footer checks passed.");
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

    var readConfiguration = encoderType.GetMethod("ReadConfiguration", BindingFlags.Static | BindingFlags.NonPublic)!;
    object ReadConfiguration(FakeEncoderStream stream) =>
        readConfiguration.Invoke(null, new object[] { stream, new byte[64], CancellationToken.None })!;
    var initialConfig = Convert.FromHexString("01006009010064000105000103010401");
    using (var stream = new FakeEncoderStream(initialConfig))
    {
        var config = ReadConfiguration(stream);
        Assert((byte)config.GetType().GetField("Item1")!.GetValue(config)! == 1
            && (bool)config.GetType().GetField("Item2")!.GetValue(config)!
            && (int)config.GetType().GetField("Item3")!.GetValue(config)! == 3,
            "CUSTOM profile or acceleration configuration was not decoded.");
        Assert(stream.Commands.Select(command => command[3]).SequenceEqual(new byte[] { 2 })
            && stream.Config.SequenceEqual(initialConfig), "Reading configuration modified the device.");
    }

    var readProfile = encoderType.GetMethod("TryReadProfile", BindingFlags.Static | BindingFlags.NonPublic)!;
    var notification = new byte[64];
    notification[0] = 3;
    notification[1] = 1;
    notification[3] = 0x80;
    notification[7] = 2;
    notification[8] = 1;
    notification[63] = FakeEncoderStream.Crc8(notification.AsSpan(1, 62));
    var profileArgs = new object[] { notification, notification.Length, (byte)0 };
    Assert((bool)readProfile.Invoke(null, profileArgs)! && (byte)profileArgs[2] == 1,
        "A MEDIA profile notification was not decoded.");
    notification[8] = 0;
    notification[63] = FakeEncoderStream.Crc8(notification.AsSpan(1, 62));
    Assert((bool)readProfile.Invoke(null, profileArgs)! && (byte)profileArgs[2] == 0,
        "A CUSTOM profile notification was not decoded.");
    notification[63] ^= 1;
    try
    {
        readProfile.Invoke(null, profileArgs);
        throw new InvalidOperationException("A corrupt profile notification was accepted.");
    }
    catch (TargetInvocationException exception) when (exception.InnerException is InvalidDataException)
    {
    }
    var processStream = encoderType.GetMethod("ProcessStream", BindingFlags.Static | BindingFlags.NonPublic)!;
    var motionType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderMotion")!;
    var motions = new List<(int Raw, int Multiplier)>();
    Action<object> captureMotion = motion => motions.Add((
        (int)motionType.GetProperty("RawDelta")!.GetValue(motion)!,
        (int)motionType.GetProperty("Multiplier")!.GetValue(motion)!));
    var parameter = Expression.Parameter(motionType);
    var onMotion = Expression.Lambda(typeof(Action<>).MakeGenericType(motionType),
        Expression.Invoke(Expression.Constant(captureMotion), Expression.Convert(parameter, typeof(object))), parameter).Compile();
    var readyConfig = (byte[])initialConfig.Clone();
    readyConfig[4] = 100;
    readyConfig[15] = 0;
    byte[] ProfileNotification(byte profile)
    {
        var data = new byte[64];
        data[0] = 3;
        data[1] = 1;
        data[3] = 0x80;
        data[7] = 2;
        data[8] = profile;
        data[63] = FakeEncoderStream.Crc8(data.AsSpan(1, 62));
        return data;
    }
    using (var stream = new FakeEncoderStream(readyConfig) { DisconnectWhenEmpty = true })
    {
        stream.InputAfterFirstResponse.Add(ProfileNotification(1));
        stream.InputAfterFirstResponse.Add(ProfileNotification(0));
        stream.InputAfterFirstResponse.Add(Convert.FromHexString("0101006400000000000000640000000000000019000000"));
        stream.InputAfterFirstResponse.Add(Convert.FromHexString("010200FEFFFFFF00000000620000000000000058020000"));
        var availabilityChanges = new List<bool>();
        try
        {
            processStream.Invoke(null, new object[] { stream, new byte[64], CancellationToken.None,
                onMotion, new Action<bool>(availabilityChanges.Add) });
            throw new InvalidOperationException("The simulated HID stream did not disconnect.");
        }
        catch (TargetInvocationException exception) when (exception.InnerException is IOException)
        {
        }
        Assert(availabilityChanges.SequenceEqual(new[] { true, false, true, false })
            && motions.SequenceEqual(new[] { (100, 1), (-2, 3) })
            && stream.Commands.Select(command => command[3]).SequenceEqual(new byte[] { 2 }),
            "Raw motion, acceleration, profile switches, or disconnection were handled incorrectly.");
    }
    motions.Clear();
    var noAcceleration = (byte[])readyConfig.Clone();
    noAcceleration[11] = 0;
    using (var stream = new FakeEncoderStream(noAcceleration) { DisconnectWhenEmpty = true })
    {
        stream.InputAfterFirstResponse.Add(Convert.FromHexString("0101000100000000000000010000000000000058020000"));
        try
        {
            processStream.Invoke(null, new object[] { stream, new byte[64], CancellationToken.None,
                onMotion, new Action<bool>(_ => { }) });
            throw new InvalidOperationException("The simulated HID stream did not disconnect.");
        }
        catch (TargetInvocationException exception) when (exception.InnerException is IOException) { }
        Assert(motions.SequenceEqual(new[] { (1, 1) }), "Disabled acceleration multiplied raw motion.");
    }
    using (var stream = new FakeEncoderStream(readyConfig) { CorruptResponse = true })
    {
        var availabilityChanges = new List<bool>();
        try
        {
            processStream.Invoke(null, new object[] { stream, new byte[64], CancellationToken.None,
                onMotion, new Action<bool>(availabilityChanges.Add) });
            throw new InvalidOperationException("A corrupt setup response was accepted.");
        }
        catch (TargetInvocationException exception) when (exception.InnerException is InvalidDataException)
        {
        }
        Assert(availabilityChanges.Count == 0, "Encoder readiness was announced before configuration succeeded.");
    }
    foreach (var faultyStream in new[]
    {
        new FakeEncoderStream(initialConfig) { CorruptResponse = true },
        new FakeEncoderStream(initialConfig) { Status = 5 }
    })
    {
        using (faultyStream)
        {
            try
            {
                ReadConfiguration(faultyStream);
                throw new InvalidOperationException("Invalid encoder setup was accepted.");
            }
            catch (TargetInvocationException exception) when (exception.InnerException is InvalidDataException or InvalidOperationException)
            {
            }
        }
    }

    Assert(Read(report, report.Length, out var steps) && steps == 100, "Raw encoder delta was not decoded.");
    var paddedReport = new byte[64];
    report.CopyTo(paddedReport, 0);
    Assert(Read(paddedReport, paddedReport.Length, out steps) && steps == 100,
        "A padded HID input report was not decoded.");
    report[3] = 0xFE;
    report[4] = report[5] = report[6] = 0xFF;
    report[7] = report[8] = report[9] = report[10] = 0;
    Assert(Read(report, report.Length, out steps) && steps == -2, "Negative encoder delta was not decoded.");
    Assert(!Read(report, 22, out _) && !Read(report, 64, out _), "Invalid report lengths were accepted.");
    report[0] = 3;
    Assert(!Read(report, report.Length, out _), "A command response was treated as encoder motion.");
    report[0] = 1;
    report[22] = 1;
    Assert(!Read(report, report.Length, out _), "A MEDIA profile report was treated as CUSTOM motion.");
    report[22] = 0;
    report[3] = report[4] = report[5] = report[6] = 0;
    report[7] = 1;
    Assert(!Read(report, report.Length, out _), "A zero raw delta was treated as motion.");

    var keyboardTracker = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderKeyboardStateTracker")!;
    var updateKeyState = keyboardTracker.GetMethod("UpdateKeyState", BindingFlags.Static | BindingFlags.NonPublic)!;
    var isTrackedKeyPressed = keyboardTracker.GetMethod("IsTrackedKeyPressed", BindingFlags.Static | BindingFlags.NonPublic)!;
    void SetTrackedKey(int virtualKey, bool isDown) => updateKeyState.Invoke(null, new object[] { virtualKey, isDown });
    bool TrackedKey(int virtualKey) => (bool)isTrackedKeyPressed.Invoke(null, new object[] { virtualKey })!;
    SetTrackedKey(0xA2, true);
    SetTrackedKey(0xA3, true);
    SetTrackedKey(0xA2, false);
    Assert(TrackedKey(0x11), "Releasing one Ctrl key cleared the other held Ctrl key.");
    SetTrackedKey(0xA3, false);
    Assert(!TrackedKey(0x11), "Releasing both Ctrl keys left the generic Ctrl state pressed.");
    SetTrackedKey(0x41, true);
    Assert(TrackedKey(0x41), "A non-modifier key state was not retained.");
    SetTrackedKey(0x41, false);

    var calculate = typeof(MainViewModel).GetMethod("CalculateEncoderFrequency", BindingFlags.Static | BindingFlags.NonPublic)!;
    var readKey = typeof(MainViewModel).GetMethod("IsGlobalKeyPressed", BindingFlags.Static | BindingFlags.NonPublic)!;
    var selectStep = typeof(MainViewModel).GetMethod("GetEncoderStepHz", PrivateInstance)!;
    Assert(readKey.Invoke(null, new object[] { 0x12 }) is bool && readKey.Invoke(null, new object[] { 0x11 }) is bool
        && readKey.Invoke(null, new object[] { 0x10 }) is bool,
        "Global Alt, Ctrl, or Shift state could not be read.");
    var scanOtherKeys = typeof(MainViewModel).GetMethod("HasOtherEncoderKeysPressed", BindingFlags.Static | BindingFlags.NonPublic)!;
    bool OtherKeys(params int[] pressed) => (bool)scanOtherKeys.Invoke(null,
        new object[] { new Func<int, bool>(pressed.Contains) })!;
    Assert(!OtherKeys(0x10, 0x11, 0x12, 0xA0, 0xA1, 0xA2, 0xA3, 0xA4, 0xA5)
        && !OtherKeys(0x01) && !OtherKeys(0x5B, 0x5C) && OtherKeys(0x41) && OtherKeys(0x7B),
        "Additional keyboard keys or modifier aliases were classified incorrectly.");
    var model = CreateIsolatedModel();
    int Step(bool alt, bool control, bool shift = false) =>
        (int)selectStep.Invoke(model, new object[] { alt, control, shift, false })!;
    Assert(Step(false, false) == 500 && Step(false, true) == 100
        && Step(true, false) == 3000 && Step(true, true) == 10
        && Step(false, false, true) == 0 && Step(true, false, true) == 0
        && Step(false, true, true) == 0 && Step(true, true, true) == 0,
        "Default encoder step selection used the wrong modifiers.");
    int Calculate(int frequency, long delta, bool fine = false, bool control = false, bool shift = false) =>
        (int)calculate.Invoke(null, new object[] { frequency, delta, Step(fine || shift, fine || control) })!;
    Assert(Calculate(7_100_000, 2) == 7_101_000 && Calculate(7_100_000, -3) == 7_098_500,
        "Encoder tuning did not apply 500 Hz per signed step.");
    Assert(Calculate(7_100_000, 2, true) == 7_100_020 && Calculate(7_100_000, -3, true) == 7_099_970,
        "Holding Ctrl+Alt did not apply 10 Hz per signed step.");
    Assert(Calculate(7_100_000, 2, false, true) == 7_100_200
        && Calculate(7_100_000, -3, false, true) == 7_099_700,
        "Holding Ctrl did not apply 100 Hz per signed step.");
    Assert(Calculate(7_101_000, 2, false, false, true) == 7_107_000
        && Calculate(7_101_000, -3, false, false, true) == 7_092_000,
        "Holding Alt did not apply 3000 Hz per signed step.");
    foreach (var (alt, control, shift) in new[]
             {
                 (false, false, false), (false, true, false), (true, true, false), (true, false, false)
             })
    {
        var step = Step(alt, control, shift);
        var aligned = 14_310_000 / step * step;
        var offGrid = aligned + step - 1;
        int Snap(int frequency, long delta) => (int)calculate.Invoke(null, new object[] { frequency, delta, step })!;
        Assert(Snap(offGrid, 1) == aligned + step && Snap(offGrid, -1) == aligned
            && Snap(offGrid, 2) == aligned + 2 * step && Snap(offGrid, -2) == aligned - step,
            $"Off-grid tuning failed for step {step}.");
        Assert(Snap(aligned, 1) == aligned + step && Snap(aligned, -1) == aligned - step
            && Snap(offGrid, 0) == offGrid,
            $"Aligned or zero-step tuning failed for step {step}.");
        Assert(Snap(Snap(offGrid, 1), -1) == aligned && Snap(Snap(offGrid, -1), 1) == aligned + step,
            $"Changing tuning direction failed for step {step}.");
    }
    Assert(Calculate(14_310_125, 1) == 14_310_500 && Calculate(14_310_125, -1) == 14_310_000
        && Calculate(14_310_125, 2) == 14_311_000 && Calculate(14_310_125, -2) == 14_309_500,
        "The specified directional snapping examples failed.");
    Assert(Calculate(100, -1) == 0 && Calculate(999_999_900, 1) == 999_999_999,
        "Encoder tuning exceeded the CAT frequency limits.");
    Assert(Calculate(50, -1, false, true) == 0 && Calculate(999_999_950, 1, false, true) == 999_999_999,
        "Fine tuning exceeded the CAT frequency limits.");
    Assert(Calculate(5, -1, true) == 0 && Calculate(999_999_995, 1, true) == 999_999_999,
        "Extra-fine tuning exceeded the CAT frequency limits.");

    var cancellation = new CancellationTokenSource();
    var semaphore = (SemaphoreSlim)typeof(MainViewModel).GetField("_catOperation", PrivateInstance)!.GetValue(model)!;
    var motion = typeof(MainViewModel).GetMethod("OnEncoderMotion", PrivateInstance)!;
    void Move(MainViewModel target, int delta, bool fine = false, bool control = false, bool shift = false) =>
        motion.Invoke(target, new object[] { delta, (int)selectStep.Invoke(target, new object[] { fine || shift, fine || control, false, false })! });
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
        typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(model, 7_100_000);
        typeof(MainViewModel).GetProperty("_subFrequencyHz", PrivateInstance)!.SetValue(model, 145_500_000);
        typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!.SetValue(model, cancellation);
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
        typeof(MainViewModel).GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, 'C');
        model.NoiseBlankerLevel = 1;
        Move(model, 1, true);
        Assert(model.IsMainVfoWarning && !(bool)running.GetValue(model)!,
            "Encoder tuned a VFO blocked by a warning.");
        model.NoiseBlankerLevel = 0;
        var canTuneEncoderVfo = typeof(MainViewModel).GetMethod("CanTuneEncoderVfo", PrivateInstance)!;
        model.DisableEncoderTuningForDataU = true;
        Assert(!(bool)canTuneEncoderVfo.Invoke(model, new object[] { 0 })!,
            "The DATA-U setting did not disable frequency changes through the encoder.");
        typeof(MainViewModel).GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, '2');
        Assert((bool)canTuneEncoderVfo.Invoke(model, new object[] { 0 })!,
            "The DATA-U setting disabled encoder tuning in a non-DATA-U mode.");
        typeof(MainViewModel).GetProperty("_mainModeCode", PrivateInstance)!.SetValue(model, 'C');
        model.DisableEncoderTuningForDataU = false;
        Assert((bool)canTuneEncoderVfo.Invoke(model, new object[] { 0 })!,
            "Unchecking the DATA-U setting did not restore encoder tuning.");

        semaphore.Wait();
        Move(model, 2);
        Move(model, 3, true);
        Move(model, -1);
        Assert((bool)running.GetValue(model)! && Pending(model) == (0, 7_101_000),
            "Mixed fine and normal encoder motions were not coalesced for MAIN.");
        var actionType = typeof(MainViewModel).GetNestedType("EncoderAction", BindingFlags.NonPublic)!;
        var makeContent = typeof(MainViewModel).GetMethod("CreateEncoderOsdContent", PrivateInstance)!;
        foreach (var refreshOnly in new[] { false, true })
        {
            var content = makeContent.Invoke(model, new object?[]
                { Enum.Parse(actionType, "Fine"), null, refreshOnly ? 0 : -1, null, 1L, refreshOnly })!;
            var osdValue = content.GetType().GetProperty("Value")!.GetValue(content)!;
            Assert((string)osdValue.GetType().GetProperty("Text")!.GetValue(osdValue)! == "7.101 000"
                && (string)osdValue.GetType().GetProperty("Unit")!.GetValue(osdValue)! == "MHz",
                "Fine tuning OSD did not show the queued frequency during initial or post-action refresh.");
            Assert((int?)content.GetType().GetProperty("FrequencyHz")!.GetValue(content) == 7_101_000,
                "The RF viewport frequency did not match the queued frequency shown in the tuning header.");
        }
        typeof(MainViewModel).GetProperty("_isSplit", PrivateInstance)!.SetValue(model, true);
        var splitContent = makeContent.Invoke(model, new object?[]
            { Enum.Parse(actionType, "Fine"), null, -1, null, 2L, false })!;
        Assert((int?)splitContent.GetType().GetProperty("FrequencyHz")!.GetValue(splitContent) == 7_101_000,
            "The tuning header and RF viewport did not use the same VFO in SPLIT mode.");
        typeof(MainViewModel).GetProperty("_isSplit", PrivateInstance)!.SetValue(model, false);
        model.DisableEncoderTuningForDataU = true;
        Assert(Pending(model) is null,
            "Enabling the DATA-U setting did not discard queued encoder tuning.");
        model.DisableEncoderTuningForDataU = false;
        Move(model, 2);
        Move(model, 3, true);
        Move(model, -1);
        Assert(Pending(model) == (0, 7_101_000),
            "Encoder tuning did not resume from the confirmed frequency after disabling the DATA-U restriction.");
        model.TransmitVfo = 1;
        Move(model, -4, true);
        Assert(Pending(model) == (1, 145_499_960),
            "Changing TRX VFO did not discard stale pending motion.");
        var subContent = makeContent.Invoke(model, new object?[]
            { Enum.Parse(actionType, "Fine"), null, -1, null, 3L, false })!;
        Assert((int?)subContent.GetType().GetProperty("FrequencyHz")!.GetValue(subContent) == 145_499_960,
            "The RF viewport frequency did not follow the queued SUB VFO frequency.");
        var statusMessageBeforeInvalidation = typeof(MainViewModel)
            .GetField("_statusMessage", PrivateInstance)!.GetValue(model);
        var canDismissStatusBeforeInvalidation = model.CanDismissStatusError;
        model.IsTransmitting = true;
        model.IsTransmitting = false;
        semaphore.Release();
        for (var i = 0; i < 100 && (bool)running.GetValue(model)!; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(!(bool)running.GetValue(model)!
            && Equals(statusMessageBeforeInvalidation,
                typeof(MainViewModel).GetField("_statusMessage", PrivateInstance)!.GetValue(model))
            && model.CanDismissStatusError == canDismissStatusBeforeInvalidation,
            "Queued encoder tuning survived a transmission change or changed status unexpectedly.");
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
    var encoderSettingsPath = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "encoder.json");
    var constructorArgs = storeNames.Select(name =>
        Activator.CreateInstance(typeof(MainViewModel).Assembly.GetType("FTX1Control.Services." + name)!,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "settings"))!)
        .Concat(new object[] { fakeWrite, Activator.CreateInstance(
            typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!,
            encoderSettingsPath)! }).ToArray();
    var connectedModel = (MainViewModel)Activator.CreateInstance(typeof(MainViewModel), PrivateInstance, null, constructorArgs, null)!;
    typeof(MainViewModel).GetField("_setEncoderFrequency", PrivateInstance)!
        .SetValue(connectedModel, new Action<int, int>((vfo, frequency) => fakeWrite(vfo, frequency)));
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
        var encoderConnection = new CancellationTokenSource();
        typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
            .SetValue(connectedModel, encoderConnection);
        typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(connectedModel, 7_100_000);
        typeof(MainViewModel).GetProperty("_subFrequencyHz", PrivateInstance)!.SetValue(connectedModel, 145_500_000);
        var encoderState = typeof(MainViewModel).GetField("_radioTuningState", PrivateInstance)!.GetValue(connectedModel)!;
        encoderState.GetType().GetMethod("BeginRadioConfirmations", PrivateInstance)!
            .Invoke(encoderState, new object?[] { encoderConnection, false, 0, 7_100_000, 145_500_000, null, null });
        connectedModel.IsConnected = true;
        connectedModel.TransmitVfo = 0;
        Move(connectedModel, 2);
        Assert(firstWriteStarted.Wait(TimeSpan.FromSeconds(3)), "The first encoder CAT write did not start.");
        Move(connectedModel, 3, true);
        Move(connectedModel, -1);
        Assert(writes.Count == 1 && Pending(connectedModel) == (0, 7_101_000),
            "A second CAT command was sent before the first readback.");
        var replacedEntry = connectedModel.SetFrequencyFromUserAsync(0, 7_130_000);
        object PendingOrigin()
        {
            var pending = typeof(MainViewModel).GetField("_pendingFrequencyChange", PrivateInstance)!
                .GetValue(connectedModel)!;
            return pending.GetType().GetProperty("Origin")!.GetValue(pending)!;
        }
        Assert(PendingOrigin().ToString() == "Gui", "A GUI frequency command lost its source.");
        var replacedWheel = connectedModel.AdjustFrequencyDigitAsync(0, 6, 1);
        Assert(replacedEntry.IsCompleted && Pending(connectedModel) == (0, 7_130_001),
            "Manual and wheel tuning did not replace the queued frequency.");
        Move(connectedModel, -1, true);
        Assert(replacedWheel.IsCompleted && writes.Count == 1 && Pending(connectedModel) == (0, 7_130_000),
            "Encoder motion did not replace the queued wheel change.");
        Assert(PendingOrigin().ToString() == "Encoder", "A coalesced encoder command lost its source.");
        Move(connectedModel, 2, false, true);
        Assert(writes.Count == 1 && Pending(connectedModel) == (0, 7_130_200),
            "Extra-fine motion did not replace the pending frequency while waiting for confirmation.");
        Move(connectedModel, 1, false, false, true);
        Assert(writes.Count == 1 && Pending(connectedModel) == (0, 7_131_000),
            "Fast motion did not replace the pending frequency while waiting for confirmation.");
        Move(connectedModel, -1, false, false, true);
        Assert(writes.Count == 1 && Pending(connectedModel) == (0, 7_128_000),
            "Reverse fast motion did not adjust the queued frequency.");
        var pendingChanges = typeof(MainViewModel).GetField("_pendingFrequencyChanges", PrivateInstance)!
            .GetValue(connectedModel)!;
        var pendingCount = (int)pendingChanges.GetType().GetProperty("Count")!.GetValue(pendingChanges)!;
        for (var i = 0; i < 2000; i++)
        {
            Move(connectedModel, 1, false, false, true);
        }
        var expectedLatestFrequency = 7_128_000 + 2000 * 3000;
        Assert(writes.Count == 1 && Pending(connectedModel) == (0, expectedLatestFrequency)
            && (int)pendingChanges.GetType().GetProperty("Count")!.GetValue(pendingChanges)! == pendingCount,
            "Thousands of encoder turns were not reduced to one pending latest frequency.");
        releaseFirstWrite.Set();
        Assert(WaitFor(() => writes.Count >= 2 && !(bool)running.GetValue(connectedModel)!),
            "Coalesced encoder motion was not sent.");
        Assert(writes.ToArray().SequenceEqual(new[] { (0, 7_101_000), (0, expectedLatestFrequency) }),
            "The latest queued frequency was not the only frequency sent after readback.");
        var diagnosticCat = (CatSerialConnection)typeof(MainViewModel).GetField("_cat", PrivateInstance)!
            .GetValue(connectedModel)!;
        Assert(diagnosticCat.Diagnostics.GetRecentEvents().Any(item =>
                item.Event == "operation.queued" && item.Source == "Encoder"),
            "The CAT scheduler did not receive the encoder command source.");
        object EncoderSnapshot() => encoderState.GetType().GetProperty("Snapshot", PrivateInstance)!.GetValue(encoderState)!;
        int? ConfirmedEncoderFrequency()
        {
            var snapshot = EncoderSnapshot();
            return (int?)snapshot.GetType().GetProperty("ConfirmedMainFrequencyHz")!.GetValue(snapshot);
        }
        Assert(connectedModel.MainFrequencyHz == expectedLatestFrequency
            && ConfirmedEncoderFrequency() == 7_100_000,
            "An encoder write without radio readback was reported as confirmed.");
        var encoderSession = typeof(MainViewModel).GetField("_radioSession", PrivateInstance)!.GetValue(connectedModel)!;
        var encoderConfirmation = encoderSession.GetType().GetProperty("Confirmations", PrivateInstance)!
            .GetValue(encoderSession)!;
        encoderConfirmation.GetType().GetMethod("ProcessFrame", PrivateInstance)!
            .Invoke(encoderConfirmation, new object[] { encoderConnection, $"FA{expectedLatestFrequency:D9}" });
        typeof(MainViewModel).GetMethod("ApplyAutoInformation", PrivateInstance)!
            .Invoke(connectedModel, new object[] { $"FA{expectedLatestFrequency:D9}" });
        Assert(ConfirmedEncoderFrequency() == expectedLatestFrequency,
            "The encoder target was not confirmed by the corresponding radio frame.");

        connectedModel.EncoderNormalStepHz = "250";
        connectedModel.EncoderAltStepHz = "25";
        connectedModel.EncoderControlStepHz = "5";
        connectedModel.EncoderShiftStepHz = "4000";
        connectedModel.SaveEncoderTuningSettingsCommand.Execute(null);
        Assert(!connectedModel.HasEncoderTuningSettingsError, "Custom encoder settings were not saved.");
        connectedModel.TransmitVfo = 1;
        Move(connectedModel, -1, true);
        Assert(WaitFor(() => writes.Count >= 3 && !(bool)running.GetValue(connectedModel)!),
            "SUB encoder motion was not sent.");
        Assert(writes.Last() == (1, 145_499_975), "Custom fine tuning did not follow the current TRX side.");
        Move(connectedModel, 2, false, false, true);
        Assert(WaitFor(() => writes.Count >= 4 && !(bool)running.GetValue(connectedModel)!)
            && writes.Last() == (1, 145_504_000), "Custom fast tuning was not sent to the TRX side.");
        Move(connectedModel, -1, false, true);
        Assert(WaitFor(() => writes.Count >= 5 && !(bool)running.GetValue(connectedModel)!)
            && writes.Last() == (1, 145_503_995), "Custom Ctrl-only tuning was not sent to the TRX side.");
    }
    finally
    {
        releaseFirstWrite.Set();
        connectedModel.Dispose();
        if (File.Exists(encoderSettingsPath)) File.Delete(encoderSettingsPath);
        var directory = Path.GetDirectoryName(encoderSettingsPath)!;
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }

    var volumeWrites = new ConcurrentQueue<(int Vfo, int Level)>();
    var volumeArgs = constructorArgs.Concat(new object[] { new Action<int, int>((vfo, level) =>
        volumeWrites.Enqueue((vfo, level))) }).ToArray();
    var volumeModel = (MainViewModel)Activator.CreateInstance(typeof(MainViewModel), PrivateInstance, null, volumeArgs, null)!;
    typeof(MainViewModel).GetField("_setEncoderFrequency", PrivateInstance)!
        .SetValue(volumeModel, new Action<int, int>((vfo, frequency) => fakeWrite(vfo, frequency)));
    var encoderInput = typeof(MainViewModel).GetMethod("OnEncoderInput", PrivateInstance)!;
    void Input(int delta, bool alt, bool control, bool shift, bool other) =>
        encoderInput.Invoke(volumeModel, new object[] { delta * 100, alt, control, shift, other, false });
    try
    {
        typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
            .SetValue(volumeModel, new CancellationTokenSource());
        typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!.SetValue(volumeModel, 7_100_000);
        volumeModel.IsConnected = true;
        volumeModel.TransmitVfo = 0;
        volumeModel.MainVolumeLevel = 100;
        volumeModel.SubVolumeLevel = 200;
        var frequencyWrites = writes.Count;
        foreach (var (alt, control, shift, other) in new[]
        {
            (true, false, false, true), (false, true, false, true), (false, false, true, true),
            (false, false, true, false), (true, true, true, false),
            (true, false, true, true), (false, true, true, true)
        })
            Input(1, alt, control, shift, other);
        Assert(writes.Count == frequencyWrites && volumeWrites.IsEmpty
            && volumeModel.MainVolumeLevel == 100 && volumeModel.SubVolumeLevel == 200,
            "An unsupported chord tuned the radio or changed volume.");

        Input(2, true, false, true, false);
        Input(-3, false, true, true, false);
        Assert(volumeModel.MainVolumeLevel == 110 && volumeModel.SubVolumeLevel == 185,
            "Shift+Alt and Shift+Ctrl did not adjust MAIN and SUB independently.");
        Input(-100, true, false, true, false);
        Input(100, false, true, true, false);
        Assert(volumeModel.MainVolumeLevel == 0 && volumeModel.SubVolumeLevel == 255,
            "Encoder volume did not respect the radio's 0–255 limits.");
        Assert(WaitFor(() => volumeWrites.Count == 4)
            && volumeWrites.ToArray().SequenceEqual(new[] { (0, 110), (1, 185), (0, 0), (1, 255) })
            && writes.Count == frequencyWrites,
            "Encoder volume did not send the expected MAIN/SUB CAT commands without tuning.");
        Input(1, false, true, false, false);
        Assert(WaitFor(() => writes.Count == frequencyWrites + 1 && !(bool)running.GetValue(volumeModel)!)
            && writes.Last() == (0, 7_100_100), "Ctrl alone did not send the first slow tuning step.");
        Input(1, true, true, false, false);
        Assert(WaitFor(() => writes.Count == frequencyWrites + 2 && !(bool)running.GetValue(volumeModel)!)
            && writes.Last() == (0, 7_100_110), "Ctrl+Alt did not send the fine tuning step.");
        Input(1, true, false, false, false);
        Assert(WaitFor(() => writes.Count == frequencyWrites + 3 && !(bool)running.GetValue(volumeModel)!)
            && writes.Last() == (0, 7_101_000), "Alt alone did not send the fast tuning step.");
        volumeModel.IsConnected = false;
        Input(1, true, false, true, false);
        Assert(volumeModel.MainVolumeLevel == 0 && volumeWrites.Count == 4,
            "Encoder changed volume while disconnected.");
    }
    finally { volumeModel.Dispose(); }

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
        failureArgs[5] = failingWrite;
        var failureModel = (MainViewModel)Activator.CreateInstance(typeof(MainViewModel), PrivateInstance, null, failureArgs, null)!;
        try
        {
            typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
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

if (args.Contains("--alert-settings-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var path = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "alerts.json");
    var storeType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.AlertSettingsStore")!;
    var store = Activator.CreateInstance(storeType, path)!;
    var model = CreateIsolatedModel(store);
    var type = typeof(MainViewModel);
    var serial = type.GetField("_callsignSerial", PrivateInstance)!.GetValue(model)!;
    var text = serial.GetType().GetField("_alertText", PrivateInstance)!;
    var color = serial.GetType().GetField("_alertColor", PrivateInstance)!;
    var blinking = serial.GetType().GetField("_alertBlinking", PrivateInstance)!;
    var refresh = type.GetMethod("RefreshDisplayAlarm", PrivateInstance)!;
    var swr = type.GetMethod("UpdateSwrReading", PrivateInstance)!;
    var catError = type.GetField("_catErrorAlertActive", PrivateInstance)!;
    var catDisconnect = type.GetField("_catDisconnectAlertActive", PrivateInstance)!;
    var settings = model.AlertSettings;
    var window = new MainWindow { DataContext = model };
    try
    {
        window.Show();
        Dispatcher.UIThread.RunJobs();
        var settingsView = new AlertSettingsView { DataContext = model };
        var settingsWindow = new Window { Content = settingsView };
        settingsWindow.Show();
        Dispatcher.UIThread.RunJobs();
        settingsWindow.Close();
        Assert(settings.Options.All(option => option.Lcd)
            && settings.Power.Trx && settings.Noise.Trx && settings.Sub.Trx && settings.Swr.Osd
            && settings.CatDisconnect.Priority == 1
            && settings.Options.Skip(1).All(option => option.Priority == 0),
            "Alert presentation defaults are incorrect.");

        catError.SetValue(model, true);
        refresh.Invoke(model, null);
        Assert((string?)text.GetValue(serial) == "CAT Error", "CAT error missing.");
        swr.Invoke(model, new object[] { 145 });
        Assert((string?)text.GetValue(serial) == "HI-SWR" && (bool)blinking.GetValue(serial)!,
            "Critical SWR did not precede orange CAT error.");
        settings.CatError.Priority = 1;
        Assert((string?)text.GetValue(serial) == "CAT Error" && !(bool)blinking.GetValue(serial)!,
            "Equal high priorities did not retain the old order or incorrectly enabled blinking.");
        settings.CatError.Lcd = false;
        Assert((string?)text.GetValue(serial) == "HI-SWR", "Disabling LCD did not reveal the next alert.");
        settings.Swr.Lcd = false;
        Assert(text.GetValue(serial) is null && model.SwrMeterValue is > 2.5,
            "Disabling LCD did not clear it or changed SWR telemetry.");
        settings.CatError.Lcd = true;
        Assert((string?)text.GetValue(serial) == "CAT Error", "An active alert did not return after enabling LCD.");
        settings.CatError.Priority = 0;
        settings.Swr.Lcd = true;
        swr.Invoke(model, new object[] { 66 });
        Assert((string?)text.GetValue(serial) == "CAT Error",
            "Orange SWR incorrectly preceded equal-priority CAT error.");
        catError.SetValue(model, false);
        refresh.Invoke(model, null);
        var orange = color.GetValue(serial)!;
        Assert((string?)text.GetValue(serial) == "HI-SWR" && !(bool)blinking.GetValue(serial)!
            && (byte)orange.GetType().GetProperty("Green")!.GetValue(orange)! == 0xA5,
            "Orange SWR level or blinking changed.");
        catDisconnect.SetValue(model, true);
        refresh.Invoke(model, null);
        Assert((string?)text.GetValue(serial) == "CAT Disconnect", "High CAT disconnect did not take priority.");
        catDisconnect.SetValue(model, false);
        refresh.Invoke(model, null);

        settings.Swr.Lcd = false;
        model.TransmitVfo = 0;
        model.IsConnected = true;
        type.GetMethod("UpdateMode", PrivateInstance)!.Invoke(model, new object[] { 0, 'C', "DATA-U" });
        model.NoiseBlankerLevel = 1;
        Assert(model.ShowMainNoiseWarning && (string?)text.GetValue(serial) == " Digi NB DNR",
            "DATA-U noise alert was not presented.");
        settings.Noise.Trx = false;
        Assert(!model.ShowMainNoiseWarning && (string?)text.GetValue(serial) == " Digi NB DNR",
            "Disabling the TRX overlay affected the LCD alert.");
        settings.Noise.Trx = true;
        Assert(model.ShowMainNoiseWarning, "Re-enabling the TRX overlay did not restore the active warning.");
        model.DismissNoiseWarningCommand.Execute(null);
        Assert(!model.ShowMainNoiseWarning && (string?)text.GetValue(serial) == " Digi NB DNR",
            "Dismissing the noise overlay cleared its LCD alert.");
        model.NoiseBlankerLevel = 0;
        model.TransmitVfo = 1;
        type.GetMethod("InitializeStartupTransmitVfoWarning", PrivateInstance)!.Invoke(model, null);
        settings.Sub.Trx = false;
        Assert(model.IsSubStartupWarning && model.ShowSubStartupLcdAcknowledgement && !model.IsSubVfoWarning
            && (string?)text.GetValue(serial) == "TRX ON SUB", "LCD-only SUB warning was not accessible.");
        var acknowledge = window.FindControl<Button>("SubLcdAcknowledgeButton")!;
        Assert(acknowledge.IsVisible && acknowledge.IsEffectivelyEnabled,
            "The LCD-only SUB acknowledgment button was not accessible.");
        window.UpdateLayout();
        var position = acknowledge.TranslatePoint(new Point(acknowledge.Bounds.Width / 2, acknowledge.Bounds.Height / 2), window)!.Value;
        window.MouseDown(position, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(position, MouseButton.Left, RawInputModifiers.None);
        Assert(!model.IsSubStartupWarning && !model.ShowSubStartupLcdAcknowledgement && text.GetValue(serial) is null,
            "LCD-only SUB confirmation did not clear the shared state.");
        model.TransmitVfo = 0;
        model.TransmitVfo = 1;
        type.GetMethod("InitializeStartupTransmitVfoWarning", PrivateInstance)!.Invoke(model, null);
        Assert(!model.IsSubStartupWarning, "SUB startup warning incorrectly rearmed in the same session.");

        settings.Swr.Osd = false;
        Assert(!model.ShowSwrOsdAlert && model.SwrMeterValue is not null,
            "Disabling TX OSD changed telemetry.");
        var saved = CreateIsolatedModel(store);
        try
        {
            Assert(!saved.AlertSettings.Sub.Trx && !saved.AlertSettings.Swr.Lcd && !saved.AlertSettings.Swr.Osd,
                "Independent alert destinations were not persisted.");
            saved.AlertSettings.RestoreDefaultsCommand.Execute(null);
            Assert(saved.AlertSettings.Sub.Trx && saved.AlertSettings.Swr.Lcd && saved.AlertSettings.Swr.Osd
                && saved.AlertSettings.CatDisconnect.Priority == 1, "Restoring defaults failed.");
        }
        finally { saved.Dispose(); }
    }
    finally
    {
        window.Close();
        model.Dispose();
        File.Delete(path);
        Directory.Delete(Path.GetDirectoryName(path)!);
    }
    Console.WriteLine("Alert settings checks passed.");
    return;
}

if (args.Contains("--startup-sub-warning-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var initialize = typeof(MainViewModel).GetMethod("InitializeStartupTransmitVfoWarning", PrivateInstance)!;
    var applyAutoInformation = typeof(MainViewModel).GetMethod("ApplyAutoInformation", PrivateInstance)!;
    var updateMode = typeof(MainViewModel).GetMethod("UpdateMode", PrivateInstance)!;
    var updateFrequency = typeof(MainViewModel).GetMethod("UpdateFrequency", PrivateInstance)!;
    var applyPower = typeof(MainViewModel).GetMethod("ApplyRfPowerFromRadio", PrivateInstance)!;

    void CheckStartup(int initialVfo, bool dismissWithButton)
    {
        var model = CreateIsolatedModel();
        var window = new MainWindow { DataContext = model };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var subFrame = window.FindControl<Border>("SubVfoFrame")!;
            var mainFrame = window.FindControl<Border>("MainVfoFrame")!;
            var subWarning = window.FindControl<Grid>("SubNoiseWarning")!;
            var label = window.FindControl<TextBlock>("SubStartupWarningLabel")!;
            var close = window.FindControl<Button>("SubStartupWarningClose")!;
            var serial = typeof(MainViewModel).GetField("_callsignSerial", PrivateInstance)!.GetValue(model)!;
            var alertText = serial.GetType().GetField("_alertText", PrivateInstance)!;

            model.TransmitVfo = initialVfo;
            model.IsConnected = true;
            Assert(!model.IsSubStartupWarning, "The startup warning appeared before successful initialization.");
            initialize.Invoke(model, null);
            if (initialVfo == 0)
            {
                model.TransmitVfo = 1;
                initialize.Invoke(model, null);
                Assert(!model.IsSubStartupWarning && !subWarning.IsVisible && alertText.GetValue(serial) is null,
                    "Switching to SUB after a MAIN startup showed a startup warning.");
                return;
            }

            Assert(model.IsSubStartupWarning && subWarning.IsVisible && label.IsVisible
                && label.Text == "TRX ON SUB" && close.IsVisible
                && subFrame.Effect is BlurEffect && !subFrame.IsEnabled
                && mainFrame.Effect is null && mainFrame.IsEnabled
                && (string?)alertText.GetValue(serial) == "TRX ON SUB",
                "Startup on SUB did not show the warning on SUB and HDMI.");

            updateMode.Invoke(model, new object[] { 1, 'C', "DATA-U" });
            model.NoiseBlankerLevel = 1;
            Assert(model.IsSubNoiseWarning && !label.IsVisible
                && (string?)alertText.GetValue(serial) == " Digi NB DNR",
                "The DATA-U warning did not take priority over the startup warning.");
            model.DismissNoiseWarningCommand.Execute(null);
            Assert(label.IsVisible && model.IsSubStartupWarning
                && (string?)alertText.GetValue(serial) == " Digi NB DNR",
                "Dismissing the noise overlay did not reveal the pending startup warning.");
            model.NoiseBlankerLevel = 0;
            Assert((string?)alertText.GetValue(serial) == "TRX ON SUB",
                "The HDMI startup warning did not return after the higher-priority alarm cleared.");

            updateFrequency.Invoke(model, new object[] { 1, 7_100_000 });
            applyPower.Invoke(model, new object[] { 26 });
            Assert(model.IsSubPowerWarning && !label.IsVisible
                && (string?)alertText.GetValue(serial) == "DATA-U TX Power",
                "The HF power warning did not take priority over the startup warning.");
            model.DismissPowerWarningCommand.Execute(null);
            Assert(label.IsVisible && (string?)alertText.GetValue(serial) == "DATA-U TX Power",
                "Dismissing the power overlay did not reveal the pending startup warning.");
            applyPower.Invoke(model, new object[] { 25 });
            Assert((string?)alertText.GetValue(serial) == "TRX ON SUB",
                "The HDMI startup warning did not return after the power alarm cleared.");

            model.TransmitVfo = null;
            Assert(!model.IsSubStartupWarning && alertText.GetValue(serial) is null,
                "Unknown TX VFO did not hide the warning.");
            model.TransmitVfo = 1;
            Assert(model.IsSubStartupWarning && (string?)alertText.GetValue(serial) == "TRX ON SUB",
                "A transient unknown TX VFO discarded the pending warning.");

            model.IsConnected = false;
            Assert(!subWarning.IsVisible && alertText.GetValue(serial) is null,
                "The warning remained visible while disconnected.");
            model.IsConnected = true;
            initialize.Invoke(model, null);
            Assert(model.IsSubStartupWarning, "Reconnecting on SUB discarded the pending warning.");

            if (dismissWithButton)
            {
                window.UpdateLayout();
                var position = close.TranslatePoint(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2), window)!.Value;
                window.MouseDown(position, MouseButton.Left, RawInputModifiers.None);
                window.MouseUp(position, MouseButton.Left, RawInputModifiers.None);
            }
            else
            {
                applyAutoInformation.Invoke(model, new object[] { "FT0" });
                Assert(model.TransmitVfo == 0, "The FT Auto Information frame did not select MAIN.");
            }
            Assert(!model.IsSubStartupWarning && !subWarning.IsVisible
                && subFrame.Effect is null && subFrame.IsEnabled && alertText.GetValue(serial) is null,
                "Closing the warning did not restore the SUB panel and clear HDMI.");
            model.TransmitVfo = 0;
            model.TransmitVfo = 1;
            model.IsConnected = false;
            model.IsConnected = true;
            initialize.Invoke(model, null);
            Assert(!model.IsSubStartupWarning && !subWarning.IsVisible && alertText.GetValue(serial) is null,
                "The dismissed startup warning returned later in the session.");
        }
        finally
        {
            window.Close();
            model.Dispose();
        }
    }

    CheckStartup(1, dismissWithButton: true);
    CheckStartup(1, dismissWithButton: false);
    CheckStartup(0, dismissWithButton: false);
    Console.WriteLine("Startup SUB warning checks passed.");
    return;
}

if (args.Contains("--noise-warning-only") || args.Contains("--detector-buttons-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var stores = new[] { "CatLogSettingsStore", "HfPowerWarningSettingsStore", "Log4OmSettingsStore", "CloseAfterPowerOffSettingsStore" }
        .Select(name => Activator.CreateInstance(typeof(MainViewModel).Assembly.GetType("FTX1Control.Services." + name)!,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "settings"))!).ToArray();
    var model = CreateIsolatedModel(stores);
    var window = new MainWindow { DataContext = model };
    window.Show();
    Dispatcher.UIThread.RunJobs();
    if (args.Contains("--detector-buttons-only"))
    {
        var detectorButtons = window.GetVisualDescendants().OfType<Button>()
            .Where(button => button.Classes.Contains("detector")).ToArray();
        foreach (var (command, symbol) in new[]
        {
            (model.DecreaseDLevelCommand, "\u25C0"),
            (model.IncreaseDLevelCommand, "\u25B6"),
            (model.DecreaseNoiseBlankerLevelCommand, "\u25C0"),
            (model.IncreaseNoiseBlankerLevelCommand, "\u25B6"),
            (model.DecreaseDigitalNoiseReductionLevelCommand, "\u25C0"),
            (model.IncreaseDigitalNoiseReductionLevelCommand, "\u25B6")
        })
        {
            Assert(detectorButtons.Single(button => ReferenceEquals(button.Command, command)).Content as string == symbol,
                "A D-LEVEL, NB, or DNR button has an incorrect direction symbol.");
        }
        window.Close();
        model.Dispose();
        Console.WriteLine("Detector button direction checks passed.");
        return;
    }
    using var simulatedCatCancellation = new CancellationTokenSource();
    simulatedCatCancellation.Cancel();
    typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
        .SetValue(model, simulatedCatCancellation);
    var mainFrame = window.FindControl<Border>("MainVfoFrame")!;
    var subFrame = window.FindControl<Border>("SubVfoFrame")!;
    var mainCallSigns = window.FindControl<Control>("MainCallSignDisplays")!;
    var subCallSigns = window.FindControl<Control>("SubCallSignDisplays")!;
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
    model.Dispose();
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
    var mainFrequencyField = typeof(MainViewModel).GetProperty("_mainFrequencyHz", PrivateInstance)!;
    var mainModeField = typeof(MainViewModel).GetProperty("_mainModeCode", PrivateInstance)!;
    applyFuncUpdate.Invoke(model, new object[] { "MD01" });
    var statusBeforeSplitInformation = model.StatusMessage;
    const string splitVfoInformation = "IF00002003710000+0000001P0002";
    applyFuncUpdate.Invoke(model, new object[] { splitVfoInformation });
    Assert((int?)mainFrequencyField.GetValue(model) == 3_710_000
        && (char?)mainModeField.GetValue(model) == '1'
        && model.MainVfoModeLabel == "VFO"
        && model.StatusMessage == statusBeforeSplitInformation,
        "A split-mode IF information frame did not update frequency while preserving the separately reported mode and memory state.");
    applyFuncUpdate.Invoke(model, new object[] { "MD0H" });
    const string splitC4fmInformation = "IF00002439525000+000000HP2002";
    applyFuncUpdate.Invoke(model, new object[] { splitC4fmInformation });
    Assert((int?)mainFrequencyField.GetValue(model) == 439_525_000
        && (char?)mainModeField.GetValue(model) == 'H'
        && model.MainVfoModeLabel == "VFO"
        && model.StatusMessage == statusBeforeSplitInformation,
        "A split-mode IF information frame with C4FM mode did not preserve the independent memory state.");
    var describeCatFrame = typeof(MainViewModel).GetMethod(
        "DescribeCatFrame",
        BindingFlags.Static | BindingFlags.NonPublic)!;
    var mainMeterDescription = (string)describeCatFrame.Invoke(null, new object[] { "[RX] RM1132000;" })!;
    var subMeterDescription = (string)describeCatFrame.Invoke(null, new object[] { "[RX] RM2001000;" })!;
    Assert(mainMeterDescription.Contains("S-metr", StringComparison.Ordinal)
            && mainMeterDescription.Contains("MAIN", StringComparison.Ordinal)
            && !mainMeterDescription.Contains("nierozpoznana ramka CAT", StringComparison.Ordinal)
            && !mainMeterDescription.Contains("unrecognized CAT frame", StringComparison.Ordinal),
        "An RM1 MAIN S-meter frame was still described as unrecognized.");
    Assert(subMeterDescription.Contains("S-metr", StringComparison.Ordinal)
            && subMeterDescription.Contains("SUB", StringComparison.Ordinal)
            && !subMeterDescription.Contains("nierozpoznana ramka CAT", StringComparison.Ordinal)
            && !subMeterDescription.Contains("unrecognized CAT frame", StringComparison.Ordinal),
        "An RM2 SUB S-meter frame was still described as unrecognized.");
    var splitVfoDescription = (string)describeCatFrame.Invoke(null, new object[] { $"[RX] {splitVfoInformation};" })!;
    Assert(splitVfoDescription.Contains("3.710 000", StringComparison.Ordinal)
        && splitVfoDescription.Contains("CAT P", StringComparison.Ordinal)
        && !splitVfoDescription.Contains("unrecognized CAT frame", StringComparison.Ordinal)
        && !splitVfoDescription.Contains("nierozpoznana ramka CAT", StringComparison.Ordinal),
        "A split-mode IF information frame was still described as unrecognized.");
    var splitProperty = typeof(MainViewModel).GetProperty("_isSplit", PrivateInstance)!;
    applyFuncUpdate.Invoke(model, new object[] { "ST1" });
    Assert((bool)splitProperty.GetValue(model)!,
        "An Auto Information ST1 frame did not synchronize the SPLIT state.");
    applyFuncUpdate.Invoke(model, new object[] { "ST0" });
    Assert(!(bool)splitProperty.GetValue(model)!,
        "An Auto Information ST0 frame did not synchronize the SPLIT state.");
    var splitStatusDescription = (string)describeCatFrame.Invoke(null, new object[] { "[RX] ST1;" })!;
    Assert(splitStatusDescription.Contains("SPLIT", StringComparison.Ordinal),
        "An ST1 response was still described as an unrecognized CAT frame.");
    var dualReceiveDescription = (string)describeCatFrame.Invoke(null, new object[] { "[RX] FR00;" })!;
    var singleReceiveDescription = (string)describeCatFrame.Invoke(null, new object[] { "[RX] FR01;" })!;
    Assert((dualReceiveDescription.Contains("podwójny", StringComparison.Ordinal)
            || dualReceiveDescription.Contains("dual", StringComparison.Ordinal))
        && (singleReceiveDescription.Contains("pojedynczy", StringComparison.Ordinal)
            || singleReceiveDescription.Contains("single", StringComparison.Ordinal)),
        "FR00 and FR01 were not described as dual and single receive modes.");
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

static MainViewModel CreateModelWithCallsignStore(object? callsignStore, params object[] stores) =>
    CreateModelWithStores(callsignStore, null, stores);

static MainViewModel CreateModelWithStores(object? callsignStore, object? encoderStore, params object[] stores)
{
    var assembly = typeof(MainViewModel).Assembly;
    var names = new[] { "CatLogSettingsStore", "HfPowerWarningSettingsStore", "Log4OmSettingsStore", "CloseAfterPowerOffSettingsStore" };
    var args = new object?[17];
    for (var i = 0; i < names.Length; i++)
    {
        var type = assembly.GetType("FTX1Control.Services." + names[i])!;
        var supplied = stores.FirstOrDefault(store => type.IsInstanceOfType(store));
        args[i] = supplied ?? Activator.CreateInstance(type, Path.Combine(Path.GetTempPath(), "FTX1Control-tests",
            Guid.NewGuid().ToString("N"), names[i] + ".json"))!;
    }
    args[4] = callsignStore ?? Activator.CreateInstance(assembly.GetType("FTX1Control.Services.CallsignSerialSettingsStore")!,
        Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "display.json"))!;
    args[5] = null;
    args[6] = encoderStore ?? Activator.CreateInstance(assembly.GetType("FTX1Control.Services.EncoderTuningSettingsStore")!,
        Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "encoder.json"))!;
    args[7] = null;
    args[8] = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.LocalApiSettingsStore")!,
        Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "local-api.json"))!;
    args[9] = false;
    var alarmStoreType = assembly.GetType("FTX1Control.Services.SwrAlarmSettingsStore")!;
    args[10] = stores.FirstOrDefault(store => alarmStoreType.IsInstanceOfType(store))
        ?? Activator.CreateInstance(alarmStoreType,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "swr-alarm.txt"))!;
    args[11] = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.SdrSpectrumSettingsStore")!,
        Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "sdr.json"))!;
    args[12] = Activator.CreateInstance(assembly.GetType("FTX1Control.Services.ConnectionSettingsStore")!,
        Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "connection.json"))!;
    args[13] = false;
    var alertStoreType = assembly.GetType("FTX1Control.Services.AlertSettingsStore")!;
    args[14] = stores.FirstOrDefault(store => alertStoreType.IsInstanceOfType(store))
        ?? Activator.CreateInstance(alertStoreType,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "alerts.json"))!;
    var omniRigStoreType = assembly.GetType("FTX1Control.Services.OmniRigSettingsStore")!;
    args[15] = stores.FirstOrDefault(store => omniRigStoreType.IsInstanceOfType(store))
        ?? Activator.CreateInstance(omniRigStoreType,
            Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "omnirig.json"))!;
    var radioStateType = assembly.GetType("FTX1Control.Models.RadioTuningState")!;
    args[16] = stores.FirstOrDefault(store => radioStateType.IsInstanceOfType(store))
        ?? Activator.CreateInstance(radioStateType, nonPublic: true)!;
    return (MainViewModel)Activator.CreateInstance(
        typeof(MainViewModel), PrivateInstance, null, args, null)!;
}

static MainViewModel CreateModel(string settingsPath)
{
    var storeType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.CatLogSettingsStore")!;
    return CreateIsolatedModel(Activator.CreateInstance(storeType, settingsPath)!);
}

if (args.Contains("--log4om-click-only"))
{
    AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
    var window = new MainWindow();
    var storeType = typeof(MainViewModel).Assembly.GetType("FTX1Control.Services.Log4OmSettingsStore")!;
    var settingsPath = Path.Combine(Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "log4om.json");
    var store = Activator.CreateInstance(storeType, settingsPath)!;
    var model = CreateIsolatedModel(store);
    using var listener = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var port = ((IPEndPoint)listener.Client.LocalEndPoint!).Port;
    model.Log4OmHost = "127.0.0.1";
    model.Log4OmPort = port.ToString();
    model.SaveLog4OmSettingsCommand.Execute(null);
    window.DataContext = model;
    var display = window.FindControl<Button>("MainCallSignDisplays")!;
    var subDisplay = window.FindControl<Button>("SubCallSignDisplays")!;
    window.Show();
    Dispatcher.UIThread.RunJobs();
    Assert(!display.IsVisible && !subDisplay.IsVisible,
        "Empty callsign display buttons were visible when no pinned frequency was selected.");
    var oldFrequency = new PinnedFrequencyViewModel(14_074_000, '1', "USB", () => { }, _ => { }, "OLD1")
    {
        IsSelected = true
    };
    var newFrequency = new PinnedFrequencyViewModel(14_075_000, '1', "USB", () => { }, _ => { }, "K1ABC");
    model.MainPinnedFrequencies.Add(oldFrequency);
    model.MainPinnedFrequencies.Add(newFrequency);
    var updatePinnedSelection = typeof(MainViewModel).GetMethod("UpdatePinnedFrequencySelection", PrivateInstance)!;
    void SelectPinnedFrequency(PinnedFrequencyViewModel frequency) =>
        updatePinnedSelection.Invoke(model, new object[] { model.MainPinnedFrequencies, frequency.FrequencyHz, frequency.ModeCode });
    var toast = window.FindControl<Border>("CallSignToast")!;
    var toastText = window.FindControl<TextBlock>("CallSignToastText")!;
    Dispatcher.UIThread.RunJobs();
    var previousLanguage = LanguageService.IsEnglish;
    try
    {
        LanguageService.SetLanguage(1, savePreference: false);
        var transientFrequency = new PinnedFrequencyViewModel(14_076_000, '1', "USB", () => { }, _ => { }, "TEMP");
        model.MainPinnedFrequencies.Add(transientFrequency);
        Dispatcher.UIThread.RunJobs();
        SelectPinnedFrequency(newFrequency);
        Dispatcher.UIThread.RunJobs();
        Assert(display.IsVisible, "The selected pinned callsign button was not shown.");
        window.UpdateLayout();
        var displayPosition = display.TranslatePoint(
            new Point(display.Bounds.Width / 2, display.Bounds.Height / 2), window)!.Value;
        window.MouseDown(displayPosition, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(displayPosition, MouseButton.Left, RawInputModifiers.None);
        var firstRequest = await listener.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var firstXml = XElement.Parse(Encoding.UTF8.GetString(firstRequest.Buffer));
        Assert((string?)firstXml.Element("Callsign") == "K1ABC",
            "The first callsign button click after adding a pinned frequency did not send the selected callsign.");
        var firstReply = new XElement("RemoteControlResponse",
            new XElement("MessageId", (string)firstXml.Element("MessageId")!),
            new XElement("RemoteControlMessage", "SetCallsign"),
            new XElement("Done", true));
        await listener.SendAsync(Encoding.UTF8.GetBytes(firstReply.ToString(SaveOptions.DisableFormatting)), firstRequest.RemoteEndPoint);
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (toastText.Text != "Sent to Log4OM 2: K1ABC" && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(toast.IsVisible && toastText.Text == "Sent to Log4OM 2: K1ABC",
            "The first callsign click after adding a pinned frequency did not show the sent notification.");

        model.MainPinnedFrequencies.Remove(transientFrequency);
        Dispatcher.UIThread.RunJobs();
        SelectPinnedFrequency(oldFrequency);
        Dispatcher.UIThread.RunJobs();
        SelectPinnedFrequency(newFrequency);
        Dispatcher.UIThread.RunJobs();
        Assert(display.IsVisible, "The selected pinned callsign button was not restored after removal.");
        window.UpdateLayout();
        var positionAfterRemoval = display.TranslatePoint(
            new Point(display.Bounds.Width / 2, display.Bounds.Height / 2), window)!.Value;
        window.MouseDown(positionAfterRemoval, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(positionAfterRemoval, MouseButton.Left, RawInputModifiers.None);
        var secondRequest = await listener.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        var secondXml = XElement.Parse(Encoding.UTF8.GetString(secondRequest.Buffer));
        var reply = new XElement("RemoteControlResponse",
            new XElement("MessageId", (string)secondXml.Element("MessageId")!),
            new XElement("RemoteControlMessage", "SetCallsign"),
            new XElement("Done", true));
        await listener.SendAsync(Encoding.UTF8.GetBytes(reply.ToString(SaveOptions.DisableFormatting)), secondRequest.RemoteEndPoint);
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (toastText.Text != "Sent to Log4OM 2: K1ABC" && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(toast.IsVisible && toastText.Text == "Sent to Log4OM 2: K1ABC",
            "The first callsign click after removing a pinned frequency did not confirm successful sending.");

        window.MouseDown(positionAfterRemoval, MouseButton.Left, RawInputModifiers.None);
        window.MouseUp(positionAfterRemoval, MouseButton.Left, RawInputModifiers.None);
        var invalidRequest = await listener.ReceiveAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await listener.SendAsync(Encoding.UTF8.GetBytes("<not-xml"), invalidRequest.RemoteEndPoint);
        deadline = DateTime.UtcNow.AddSeconds(5);
        while (toastText.Text != "Could not confirm sending to Log4OM 2. Check its settings." && DateTime.UtcNow < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        Assert(toast.IsVisible && toastText.Text == "Could not confirm sending to Log4OM 2. Check its settings.",
            "An invalid Log4OM response did not produce a failure notification.");
    }
    finally
    {
        window.Close();
        model.Dispose();
        LanguageService.SetLanguage(previousLanguage ? 1 : 0, savePreference: false);
        if (File.Exists(settingsPath)) File.Delete(settingsPath);
        var directory = Path.GetDirectoryName(settingsPath)!;
        if (Directory.Exists(directory)) Directory.Delete(directory);
    }
    Console.WriteLine("Log4OM click checks passed.");
    return;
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
    if (viewModel.StatusMessage == "Nie wykryto preferowanego portu CAT Enhanced.")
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
    statusError.Invoke(viewModel, new object[] { "Nie wykryto preferowanego portu CAT Enhanced." });
    LanguageService.SetLanguage(1, savePreference: false);
    Assert(viewModel.StatusMessage.StartsWith("The preferred Enhanced", StringComparison.Ordinal)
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
        var connectionCancellation = new CancellationTokenSource();
        typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
            .SetValue(pendingTimeoutModel, connectionCancellation);
        pendingTimeoutModel.IsConnected = true;
        typeof(MainViewModel).GetMethod("HandleCatTimeout", PrivateInstance)!
            .Invoke(pendingTimeoutModel, new object[] { new TimeoutException("Test timeout"), connectionCancellation });
        Assert(pendingTimeoutModel.IsConnected
            && ReferenceEquals(typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
                .GetValue(pendingTimeoutModel), connectionCancellation)
            && !connectionCancellation.IsCancellationRequested,
            "A single CAT query timeout disconnected the radio or cancelled the connection.");
    }
    finally
    {
        pendingTimeoutModel.Dispose();
    }
    var boundedQueueModel = CreateIsolatedModel();
    try
    {
        typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
            .SetValue(boundedQueueModel, new CancellationTokenSource());
        var semaphore = (SemaphoreSlim)typeof(MainViewModel).GetField("_catOperation", PrivateInstance)!
            .GetValue(boundedQueueModel)!;
        var runCatAsync = typeof(MainViewModel).GetMethods(PrivateInstance)
            .Single(method => method.Name == "RunCatAsync" && !method.IsGenericMethod
                && method.GetParameters().Length == 3
                && method.GetParameters()[0].ParameterType == typeof(Action));
        await semaphore.WaitAsync();
        var queuedOperations = new List<Task>();
        try
        {
            for (var index = 0; index < 65; index++)
            {
                queuedOperations.Add((Task)runCatAsync.Invoke(boundedQueueModel,
                    new object[] { (Action)(() => { }), CancellationToken.None, "queue-test" })!);
            }
        }
        finally
        {
            semaphore.Release();
        }
        await Task.WhenAll(queuedOperations.Take(64)).WaitAsync(TimeSpan.FromSeconds(5));
        var overflowWasRejected = false;
        try { await queuedOperations[64]; }
        catch (InvalidOperationException) { overflowWasRejected = true; }
        Assert(overflowWasRejected, "The CAT operation queue accepted more than its configured capacity.");
        Assert(CatWaiterCount(boundedQueueModel) == 0,
            "The CAT operation queue count was not restored after reaching capacity.");
    }
    finally
    {
        boundedQueueModel.Dispose();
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
    typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
        .SetValue(viewModel, new CancellationTokenSource());
    viewModel.IsConnected = true;
    Assert(((ISolidColorBrush)viewModel.ConnectionIndicatorBrush).Color == Color.FromRgb(182, 214, 108)
        && connectionIndicatorChanges == 1, "The connected indicator did not turn green.");
    var run = typeof(MainViewModel).GetMethods(PrivateInstance)
        .Single(method => method.Name == "RunCatAsync" && !method.IsGenericMethod);

    var rejected = (Task)run.Invoke(viewModel, new object[]
    {
        (Action)(() => throw new InvalidDataException("Rejected")),
        CancellationToken.None,
        "rejected-test"
    })!;
    try { await rejected; throw new Exception("Invalid response did not fail."); }
    catch (InvalidDataException) { }
    Assert(viewModel.IsConnected, "A non-timeout error disconnected the radio.");

    var timedOut = (Task)run.Invoke(viewModel, new object[]
    {
        (Action)(() => throw new TimeoutException("Test timeout")),
        CancellationToken.None,
        "timeout-test"
    })!;
    try { await timedOut; throw new Exception("Timeout was not propagated."); }
    catch (TimeoutException) { }

    var disconnect = (Task?)typeof(MainViewModel).GetField("_disconnectTask", PrivateInstance)!.GetValue(viewModel);
    Assert(disconnect is null, "A single timeout started an automatic disconnect.");
    Assert(viewModel.IsConnected && !viewModel.IsConnecting, "A single timeout changed connection state.");

    viewModel.StatusMessage = "A later status";
    Assert(viewModel.StatusMessage == "A later status", "A single timeout changed the normal status.");

    LanguageService.SetLanguage(0, savePreference: false);
    typeof(MainViewModel).GetField("_disconnectTask", PrivateInstance)!.SetValue(viewModel, null);
    typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
        .SetValue(viewModel, new CancellationTokenSource());
    typeof(MainViewModel).GetField("_confirmationMonitorCancellation", PrivateInstance)!
        .SetValue(viewModel, new CancellationTokenSource());
    viewModel.IsConnected = true;
    var startPolling = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task PollWithTimeout()
    {
        await startPolling.Task;
        var operation = (Task)run.Invoke(viewModel, new object[]
        {
            (Action)(() => throw new TimeoutException("Polling timeout")),
            CancellationToken.None,
            "polling-timeout-test"
        })!;
        try { await operation; }
        catch (TimeoutException) { }
    }

    var polling = PollWithTimeout();
    typeof(MainViewModel).GetField("_confirmationMonitorTask", PrivateInstance)!.SetValue(viewModel, polling);
    startPolling.SetResult(true);
    await polling.WaitAsync(TimeSpan.FromSeconds(3));
    var pollingDisconnect = (Task?)typeof(MainViewModel).GetField("_disconnectTask", PrivateInstance)!.GetValue(viewModel);
    Assert(pollingDisconnect is null && viewModel.IsConnected,
        "A polling timeout did not preserve the connection.");

    typeof(MainViewModel).GetMethod("SetCatTimeoutMessage", PrivateInstance)!.Invoke(viewModel, new object?[] { null });
    typeof(MainViewModel).GetField("_disconnectTask", PrivateInstance)!.SetValue(viewModel, null);
    typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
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
        CancellationToken.None,
        "disconnect-timeout-test"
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
    Assert(!viewModel.IsConnected,
        "A timeout during manual disconnect prevented the manual disconnect.");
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
        typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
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
        var warningSerial = typeof(MainViewModel).GetField("_callsignSerial", PrivateInstance)!
            .GetValue(warningModel)!;
        var warningAlertText = warningSerial.GetType().GetField("_alertText", PrivateInstance)!;
        Assert((string?)warningAlertText.GetValue(warningSerial) == "DATA-U TX Power",
            "The DATA-U power alarm was not displayed.");
        warningModel.HfPowerWarningLimit = 100;
        Assert(!warningModel.IsRfPowerWarning && (string?)warningAlertText.GetValue(warningSerial) is null,
            "The maximum limit did not clear the power warning and alarm.");
        warningModel.NoiseBlankerLevel = 1;
        Assert((string?)warningAlertText.GetValue(warningSerial) == " Digi NB DNR",
            "The DATA-U NB/DNR alarm was not displayed.");
        warningModel.NoiseBlankerLevel = 0;
        Assert((string?)warningAlertText.GetValue(warningSerial) is null,
            "The DATA-U NB/DNR alarm did not clear immediately when disabled.");
        warningModel.DigitalNoiseReductionLevel = 1;
        Assert((string?)warningAlertText.GetValue(warningSerial) == " Digi NB DNR",
            "The DATA-U digital noise reduction alarm was not displayed.");
        warningModel.DigitalNoiseReductionLevel = 0;
        Assert((string?)warningAlertText.GetValue(warningSerial) is null,
            "The DATA-U digital noise reduction alarm did not clear immediately when disabled.");
        warningModel.HfPowerWarningLimit = 5;
        Assert((string?)warningAlertText.GetValue(warningSerial) == "DATA-U TX Power",
            "The power alarm did not return when power exceeded the restored limit.");
        warningModel.IsConnected = false;
        Assert(!warningModel.IsRfPowerWarning && (string?)warningAlertText.GetValue(warningSerial) is null,
            "The warning or alarm remained active after disconnecting.");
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
        var callsignSerial = typeof(MainViewModel).GetField("_callsignSerial", PrivateInstance)!
            .GetValue(meterModel)!;
        var alertTextField = callsignSerial.GetType().GetField("_alertText", PrivateInstance)!;
        var alertColorField = callsignSerial.GetType().GetField("_alertColor", PrivateInstance)!;
        var alertBlinkingField = callsignSerial.GetType().GetField("_alertBlinking", PrivateInstance)!;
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
        var setStatusMessage = typeof(MainViewModel).GetMethod("SetStatusMessage", PrivateInstance)!;
        setStatusMessage.Invoke(meterModel, new object[] { "CAT Error", true });
        Assert((string?)alertTextField.GetValue(callsignSerial) == "CAT Error"
            && !(bool)alertBlinkingField.GetValue(callsignSerial)!,
            "The persistent orange CAT Error LCD alert was not displayed.");
        var catErrorColor = alertColorField.GetValue(callsignSerial)!;
        Assert((byte)catErrorColor.GetType().GetProperty("Red")!.GetValue(catErrorColor)! == 0xFF
            && (byte)catErrorColor.GetType().GetProperty("Green")!.GetValue(catErrorColor)! == 0xA5,
            "CAT Error did not use the orange LCD color.");
        setStatusMessage.Invoke(meterModel, new object[] { "CAT ok", false });
        Assert((string?)alertTextField.GetValue(callsignSerial) == null
            || (string?)alertTextField.GetValue(callsignSerial) == "",
            "CAT Error did not clear when the CAT status returned to normal.");
        var catDisconnectField = typeof(MainViewModel).GetField("_catDisconnectAlertActive", PrivateInstance)!;
        catDisconnectField.SetValue(meterModel, true);
        typeof(MainViewModel).GetMethod("RefreshDisplayAlarm", PrivateInstance)!.Invoke(meterModel, null);
        Assert((string?)alertTextField.GetValue(callsignSerial) == "CAT Disconnect"
            && (bool)alertBlinkingField.GetValue(callsignSerial)!,
            "Automatic CAT Disconnect did not display a blinking red LCD alert.");
        catDisconnectField.SetValue(meterModel, false);
        typeof(MainViewModel).GetMethod("RefreshDisplayAlarm", PrivateInstance)!.Invoke(meterModel, null);
        updatePower.Invoke(meterModel, new object[] { 97 });
        Assert(meterModel.PowerOutputMeterValue == 20 && meterModel.PowerOutputReading == "20 W",
            "The PO marker did not follow the calibrated power reading.");
        meterModel.NoiseBlankerLevel = 1;
        Assert((string?)alertTextField.GetValue(callsignSerial) == " Digi NB DNR",
            "The orange DATA-U noise alarm was not displayed.");
        updateSwr.Invoke(meterModel, new object[] { 65 });
        Assert(meterModel.SwrMeterValue == 1.5
            && ((ISolidColorBrush)meterModel.SwrIndicatorBrush).Color == Color.FromRgb(233, 239, 237),
            "SWR 1.5 should remain below the orange threshold.");
        updateSwr.Invoke(meterModel, new object[] { 66 });
        Assert(meterModel.SwrMeterValue > 1.5
            && ((ISolidColorBrush)meterModel.SwrIndicatorBrush).Color == Color.FromRgb(213, 154, 66)
            && (string?)alertTextField.GetValue(callsignSerial) == "HI-SWR",
            "SWR above 1.5 should be orange.");
        updateSwr.Invoke(meterModel, new object[] { 65 });
        Assert((string?)alertTextField.GetValue(callsignSerial) == " Digi NB DNR",
            "The noise warning should precede orange SWR during its hold period.");
        updateSwr.Invoke(meterModel, new object[] { 66 });
        Assert((string?)alertTextField.GetValue(callsignSerial) == "HI-SWR",
            "Reactivated orange SWR did not regain its LCD priority.");
        updateSwr.Invoke(meterModel, new object[] { 113 });
        Assert(meterModel.SwrMeterValue == 2.0
            && ((ISolidColorBrush)meterModel.SwrIndicatorBrush).Color == Color.FromRgb(213, 154, 66),
            "SWR 2.0 should remain orange.");
        updateSwr.Invoke(meterModel, new object[] { 114 });
        Assert(meterModel.SwrMeterValue > 2.0
            && ((ISolidColorBrush)meterModel.SwrIndicatorBrush).Color == Color.FromRgb(229, 57, 53),
            "SWR above 2.0 should be red.");
        Assert(meterModel.SwrAlarmTimeoutSeconds == 15
            && meterModel.SwrAlarmTimeoutOptions.SequenceEqual(Enumerable.Range(5, 26)),
            "The SWR alarm timeout defaults or options are incorrect.");
        var alarmLevelField = typeof(MainViewModel).GetField("_activeSwrAlarmLevel", PrivateInstance)!;
        var alarmClearTimer = (DispatcherTimer)typeof(MainViewModel)
            .GetField("_swrAlarmClearTimer", PrivateInstance)!.GetValue(meterModel)!;
        updateSwr.Invoke(meterModel, new object[] { 144 });
        Assert(alarmLevelField.GetValue(meterModel)!.ToString() == "Orange",
            "SWR 2.5 should trigger the steady orange alarm.");
        updateSwr.Invoke(meterModel, new object[] { 145 });
        Assert(alarmLevelField.GetValue(meterModel)!.ToString() == "Red",
            "SWR above 2.5 should trigger the blinking red alarm.");
        var alertColor = alertColorField.GetValue(callsignSerial)!;
        Assert((string?)alertTextField.GetValue(callsignSerial) == "HI-SWR"
            && (byte)alertColor.GetType().GetProperty("Red")!.GetValue(alertColor)! == 0xFF
            && (byte)alertColor.GetType().GetProperty("Green")!.GetValue(alertColor)! == 0x40
            && (byte)alertColor.GetType().GetProperty("Blue")!.GetValue(alertColor)! == 0x40
            && (bool)alertBlinkingField.GetValue(callsignSerial)!,
            "The red SWR alarm did not take priority over the orange noise alarm.");
        updateSwr.Invoke(meterModel, new object[] { 65 });
        Assert(alarmClearTimer.IsEnabled && alarmLevelField.GetValue(meterModel)!.ToString() == "Red",
            "The alarm did not remain visible during its clear timeout.");
        meterModel.SwrAlarmTimeoutSeconds = 5;
        Assert(meterModel.SwrAlarmTimeoutSeconds == 5 && alarmClearTimer.Interval <= TimeSpan.FromSeconds(5),
            "Changing the alarm timeout did not update the active countdown.");
        try
        {
            meterModel.SwrAlarmTimeoutSeconds = 31;
            throw new InvalidOperationException("An out-of-range SWR alarm timeout was accepted.");
        }
        catch (ArgumentOutOfRangeException) { }
        var alarmSettingsStore = typeof(MainViewModel).GetField("_swrAlarmSettingsStore", PrivateInstance)!
            .GetValue(meterModel)!;
        Assert((int)alarmSettingsStore.GetType().GetMethod("Load")!.Invoke(alarmSettingsStore, null)! == 5,
            "The selected alarm timeout was not saved.");
        typeof(MainViewModel).GetMethod("OnSwrAlarmClearTimerTick", PrivateInstance)!
            .Invoke(meterModel, new object?[] { null, EventArgs.Empty });
        Assert(alarmLevelField.GetValue(meterModel)!.ToString() == "None"
            && (string?)alertTextField.GetValue(callsignSerial) == " Digi NB DNR",
            "The active orange noise alarm did not return when the SWR timeout elapsed.");
        meterModel.NoiseBlankerLevel = 0;
        Assert((string?)alertTextField.GetValue(callsignSerial) is null,
            "The orange noise alarm did not clear immediately after its cause ended.");
        updateAlc.Invoke(meterModel, new object[] { 0 });
        Assert(meterModel.AlcMeterValue == 0 && meterModel.AlcReading == "0%",
            "A zero ALC reading was confused with missing data.");
        updateAlc.Invoke(meterModel, new object[] { 128 });
        Assert(meterModel.AlcMeterValue == 50 && meterModel.AlcReading == "50%",
            "The ALC marker did not follow the converted percentage.");
        typeof(MainViewModel).GetMethod("ClearTransmitMeterReadings", PrivateInstance)!.Invoke(meterModel, null);
        Assert(meterModel.PowerOutputMeterValue is null && meterModel.SwrMeterValue is null
            && meterModel.AlcMeterValue is null, "Transmit meter markers did not clear on RX.");
        updateSwr.Invoke(meterModel, new object[] { 0 });
        Assert(meterModel.SwrMeterValue == 1 && meterModel.SwrReading == $"{1d:0.0}:1",
            "The original calibration for a zero raw SWR reading was not preserved.");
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
    typeof(MainViewModel).GetProperty("_catOperationsCancellation", PrivateInstance)!
        .SetValue(frequencyModel, new CancellationTokenSource());
    var dspReads = new ConcurrentQueue<string>();
    typeof(MainViewModel).GetField("_readDigitalNotchEnabled", PrivateInstance)!.SetValue(frequencyModel,
        (Func<int, bool>)(vfo => { dspReads.Enqueue($"BC{vfo}"); return false; }));
    typeof(MainViewModel).GetField("_readAgcMode", PrivateInstance)!.SetValue(frequencyModel,
        (Func<int, int>)(vfo => { dspReads.Enqueue($"GT{vfo}"); return 0; }));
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
    while ((readErrors.Count < 8 || dspReads.Count < 3) && deadline.Elapsed < TimeSpan.FromSeconds(3))
    {
        await Task.Delay(10);
    }

    var errors = readErrors.ToArray();
    Assert(errors.Length == 8 && errors.All(error => error.Time - lastChange >= 195),
        "Debounced frequency reads did not run once after the final change.");
    Assert(dspReads.OrderBy(command => command).SequenceEqual(new[] { "BC0", "BC1", "GT0" }),
        "Debounced frequency changes did not refresh DNF and the selected receiver's AGC.");
    Assert(errors.Any(error => error.Message.Contains("D-LEVEL", StringComparison.Ordinal))
        && errors.Any(error => error.Message.Contains("NB", StringComparison.Ordinal))
        && errors.Any(error => error.Message.Contains("DNR", StringComparison.Ordinal))
        && errors.Any(error => error.Message.Contains("mocy RF", StringComparison.Ordinal))
        && new[] { "RG0", "RG1", "SQ0", "SQ1" }.All(command =>
            errors.Any(error => error.Message.Contains(command, StringComparison.Ordinal))),
        "The MAIN and SUB changes did not retain all required reads.");

    while (typeof(MainViewModel).GetField("_frequencyRefreshCancellation", PrivateInstance)!.GetValue(frequencyModel) is not null
        && deadline.Elapsed < TimeSpan.FromSeconds(3))
    {
        await Task.Delay(10);
    }
    updateFrequency.Invoke(frequencyModel, new object[] { 0, 50000001 });
    var errorCount = readErrors.Count;
    var disconnect = (Task)typeof(MainViewModel).GetMethod("BeginDisconnectAsync", PrivateInstance)!
        .Invoke(frequencyModel, new object[] { false })!;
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

VerifyCatLogFolder();

void VerifyCatLogFolder()
{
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
        CatDiagnosticsService GetDiagnostics(MainViewModel model) =>
            ((CatSerialConnection)typeof(MainViewModel).GetField("_cat", PrivateInstance)!.GetValue(model)!).Diagnostics;
        void LogFrame(MainViewModel model, string frame) =>
            GetDiagnostics(model).Record("frame", "TX", frame);
        string[] LogFiles(string folder) => Directory.GetFiles(folder, "CAT-session-*.jsonl");
        string ReadLog(string path)
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            return reader.ReadToEnd();
        }
        string WaitForLog(string folder, string frame)
        {
            for (var attempt = 0; attempt < 200; attempt++)
            {
                foreach (var path in LogFiles(folder))
                {
                    try
                    {
                        if (ReadLog(path).Contains(frame, StringComparison.Ordinal))
                        {
                            return path;
                        }
                    }
                    catch (IOException)
                    {
                    }
                }
                Thread.Sleep(10);
            }
            throw new TimeoutException($"CAT diagnostic frame {frame} was not written to {folder}.");
        }

        {
            var model = CreateIsolatedModel();
            logModels.Add(model);
            Assert(!model.HasCatLogFolder, "An isolated test model used the user's CAT log folder.");
        }

        {
            var model = CreateLogModel(settingsPath);
            Assert(!model.HasCatLogFolder && model.IsCatLogFolderUnset,
                "File logging is not disabled by default.");
            LogFrame(model, "FA;");
            Thread.Sleep(100);
            Assert(!File.Exists(settingsPath) && LogFiles(firstFolder).Length == 0,
                "A CAT frame created a file while file logging was disabled.");

            model.SetCatLogFolder(firstFolder);
            Assert(model.CatLogFolder == firstFolder && model.HasCatLogFolder && !model.HasCatLogFileError
                && LogFiles(firstFolder).Length == 0,
                "Selecting a folder created an empty CAT log.");
            LogFrame(model, "FA;");
            var firstLog = WaitForLog(firstFolder, "FA;");
            Assert(ReadLog(firstLog).Contains("\"frame\":\"FA;\"", StringComparison.Ordinal),
                "The CAT frame was not written to the selected folder.");

            model.SetCatLogFolder("relative-folder");
            Assert(model.HasCatLogFileError && model.CatLogFolder == firstFolder
                && File.ReadAllText(settingsPath) == firstFolder,
                "An invalid folder changed the active or saved logging destination.");
            LogFrame(model, "MD;");
            WaitForLog(firstFolder, "MD;");
            Assert(ReadLog(firstLog).Contains("\"frame\":\"FA;\"", StringComparison.Ordinal),
                "A rejected folder stopped the previously active log.");

            var settingsDirectory = Path.GetDirectoryName(settingsPath)!;
            var savedSettingsDirectory = Path.Combine(testRoot, "saved-settings");
            Directory.Move(settingsDirectory, savedSettingsDirectory);
            File.WriteAllText(settingsDirectory, "not a directory");
            try
            {
                model.SetCatLogFolder(secondFolder);
                Assert(model.HasCatLogFileError && model.CatLogFolder == firstFolder,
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
            Assert(LogFiles(secondFolder).Length == 0,
                "Changing folders created an empty CAT log.");
            LogFrame(model, "FB;");
            var secondLog = WaitForLog(secondFolder, "FB;");
            Assert(ReadLog(secondLog).Contains("\"frame\":\"FB;\"", StringComparison.Ordinal)
                && !ReadLog(firstLog).Contains("\"frame\":\"FB;\"", StringComparison.Ordinal) && !model.HasCatLogFileError,
                "Changing folders did not redirect subsequent CAT frames.");
        }

        {
            var model = CreateLogModel(settingsPath);
            var existingLogs = LogFiles(secondFolder).ToHashSet(StringComparer.OrdinalIgnoreCase);
            Assert(model.CatLogFolder == secondFolder && existingLogs.Count == 1,
                "The saved CAT log folder did not retain the prior continuous log.");
            LogFrame(model, "MD;");
            var restartedLog = WaitForLog(secondFolder, "MD;");
            Assert(!existingLogs.Contains(restartedLog)
                && ReadLog(restartedLog).Contains("\"frame\":\"MD;\"", StringComparison.Ordinal),
                "A restarted model did not write the first CAT frame.");
            model.SetCatLogFolder(null);
            LogFrame(model, "PC;");
            Thread.Sleep(100);
            Assert(!model.HasCatLogFolder
                && !ReadLog(restartedLog).Contains("\"frame\":\"PC;\"", StringComparison.Ordinal),
                "Disabling file logging did not stop subsequent writes.");
        }

        {
            var model = CreateLogModel(settingsPath);
            Assert(!model.HasCatLogFolder,
                "The disabled setting was not restored on restart.");
            var missingFolder = Path.Combine(testRoot, "missing");
            model.SetCatLogFolder(missingFolder);
            Assert(model.CatLogFolder == missingFolder && model.HasCatLogFileError,
                "A missing selected folder did not report a log creation error.");
        }

        {
            var model = CreateLogModel(settingsPath);
            Assert(model.HasCatLogFileError,
                "An unavailable saved folder did not report an error on restart.");
            model.SetCatLogFolder(null);
            Assert(!model.HasCatLogFileError, "Disabling file logging did not clear the error.");
        }

        if (args.Contains("--cat-log-only"))
        {
            var model = CreateLogModel(settingsPath);
            var removedFolder = Path.Combine(testRoot, "removed");
            Directory.CreateDirectory(removedFolder);
            model.SetCatLogFolder(removedFolder);
            Assert(!model.HasCatLogFileError,
                "An unused valid log folder was not accepted.");
            Directory.Delete(removedFolder);
            LogFrame(model, "FA;");
            Thread.Sleep(100);
            Dispatcher.UIThread.RunJobs();
            Assert(model.HasCatLogFileError,
                "A first-write failure was not reported.");
            Directory.CreateDirectory(removedFolder);
            LogFrame(model, "FB;");
            Thread.Sleep(100);
            Assert(LogFiles(removedFolder).Length == 0,
                "Logging resumed silently after a write failure.");
            model.SetCatLogFolder(removedFolder);
            LogFrame(model, "PC;");
            var recoveredLog = WaitForLog(removedFolder, "PC;");
            Assert(!model.HasCatLogFileError
                && ReadLog(recoveredLog).Contains("\"frame\":\"PC;\"", StringComparison.Ordinal),
                "Reselecting the folder did not resume logging.");
        }

        var invalidParent = Path.Combine(testRoot, "not-a-directory");
        File.WriteAllText(invalidParent, "test");
        {
            var model = CreateLogModel(Path.Combine(invalidParent, "settings.txt"));
            model.SetCatLogFolder(firstFolder);
            Assert(!model.HasCatLogFolder && model.HasCatLogFileError,
                "Failure to save the folder setting was not reported.");
        }
    }
    finally
    {
        foreach (var model in logModels) model.Dispose();
        Directory.Delete(testRoot, recursive: true);
    }

    Console.WriteLine("CAT log folder checks passed.");
}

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
    public bool DisconnectWhenEmpty { get; set; }
    public List<byte[]> InputAfterFirstResponse { get; } = new();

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
        if (DisconnectWhenEmpty && _responses.Count == 0) return 0;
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
        if (Commands.Count == 1)
            foreach (var input in InputAfterFirstResponse) _responses.Enqueue(input);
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

sealed class QueuedOnlySynchronizationContext : SynchronizationContext
{
    private readonly ConcurrentQueue<(SendOrPostCallback Callback, object? State)> _callbacks = new();

    public override void Post(SendOrPostCallback callback, object? state) => _callbacks.Enqueue((callback, state));
}

static class OsdNativeChecks
{
    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetCursorPos(out Point point);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll", EntryPoint = "SendMessageW")]
    public static extern IntPtr SendMessage(IntPtr window, uint message, IntPtr wParam, IntPtr lParam);

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    public readonly record struct Point(int X, int Y);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern IntPtr GetForegroundWindow();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern IntPtr GetFocus();

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    public static extern IntPtr WindowFromPoint(Point point);

    [System.Runtime.InteropServices.DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    public static extern IntPtr GetWindowLongPtr(IntPtr window, int index);
}
