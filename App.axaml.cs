using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using FTX1Control.Models;
using FTX1Control.Services;
using FTX1Control.ViewModels;
using FTX1Control.Views;
using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;

namespace FTX1Control;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (desktop.Args is { Length: 3 } args
                && (args[0] is "--omnirig-isolated-test" or "--omnirig-cat-probe"
                    or "--omnirig-arbitration-probe" or "--omnirig-profiles-probe"
                    or "--omnirig-connection-probe" or "--omnirig-pid-probe"))
            {
                if (Program.Instance is not null)
                    throw new InvalidOperationException("The isolated COM probe cannot use the application instance coordinator.");
                StartIsolatedOmniRigTest(desktop, args[1], args[2],
                    new Guid("F1DAAF13-692C-4D09-A1BD-89B31C24C4E1"), coordinated: false,
                    simulateCat: args[0] is not ("--omnirig-isolated-test" or "--omnirig-pid-probe"),
                    enableArbitration: args[0] == "--omnirig-arbitration-probe",
                    receiverProfiles: args[0] == "--omnirig-profiles-probe",
                    applicationConnection: args[0] == "--omnirig-connection-probe",
                    pidProbe: args[0] == "--omnirig-pid-probe");
                base.OnFrameworkInitializationCompleted();
                return;
            }
            if (desktop.Args is { Length: 4 or 5 } activation && activation[0] == "--omnirig-activation-probe")
            {
                StartIsolatedOmniRigTest(desktop, activation[1], activation[2],
                    Guid.Parse(activation[3]), coordinated: true);
                base.OnFrameworkInitializationCompleted();
                return;
            }
            var guiProbe = desktop.Args is { Length: 4 or 5 } probe && probe[0] == "--omnirig-gui-probe";
            MainViewModel viewModel;
            Guid probeClassId = default;
            string? probeLibrary = null;
            if (guiProbe)
            {
                var probeArgs = desktop.Args!;
                var settingsDirectory = Path.GetFullPath(probeArgs[1]);
                var existingSettings = Directory.Exists(settingsDirectory)
                    ? Directory.EnumerateFileSystemEntries(settingsDirectory).ToArray()
                    : Array.Empty<string>();
                var hasOnlyOmniRigSettings = existingSettings.All(path => File.Exists(path)
                    && (string.Equals(Path.GetFileName(path), "omnirig.json", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(Path.GetFileName(path), "arbitration.json", StringComparison.OrdinalIgnoreCase)))
                    && existingSettings.Any(path =>
                        string.Equals(Path.GetFileName(path), "omnirig.json", StringComparison.OrdinalIgnoreCase)
                        && File.Exists(path));
                if (!Directory.Exists(settingsDirectory) || existingSettings.Length != 0 && !hasOnlyOmniRigSettings)
                    throw new InvalidOperationException("The isolated COM test allows only its isolated OmniRig settings file.");
                probeClassId = Guid.Parse(probeArgs[3]);
                probeLibrary = Path.GetFullPath(probeArgs[2]);
                viewModel = MainViewModel.CreateIsolatedComProbe(settingsDirectory, new IsolatedCatTransport());
            }
            else viewModel = new MainViewModel();
            var window = new MainWindow
            {
                DataContext = viewModel,
                IsolatedProbe = guiProbe,
            };
            OmniRigApplicationHost? host = null;
            void StopHost()
            {
                if (!OperatingSystem.IsWindows()) return;
                Program.Instance?.SetHostReady(false);
                host?.Dispose();
                host = null;
                if (!guiProbe) viewModel.SetOmniRigHostActive(false);
            }
            void StartHost(bool installRegistration)
            {
                var registrationInstalled = false;
                try
                {
                    if (!OperatingSystem.IsWindows())
                        throw new PlatformNotSupportedException("The OmniRig COM server requires Windows.");
                    var executable = Environment.ProcessPath
                        ?? throw new InvalidOperationException("The application executable path is unavailable.");
                    var classId = guiProbe ? probeClassId : new Guid(OmniRigRegistration.OmniRigClsId);
                    var library = probeLibrary ?? Path.Combine(AppContext.BaseDirectory, "OmniRig-independent.tlb");
                    var probeArguments = guiProbe
                        ? $"--omnirig-gui-probe \"{desktop.Args![1]}\" \"{desktop.Args[2]}\" {desktop.Args[3]}"
                        : null;
                    var isRegistered = guiProbe
                        ? OmniRigRegistration.IsRegisteredForExecutable(classId, executable, probeArguments)
                        : OmniRigRegistration.IsCompleteRegistrationForExecutable(executable, library);
                    if (!isRegistered)
                    {
                        if (!installRegistration || guiProbe)
                            throw new InvalidOperationException("COM registration does not point to this FTX1Control executable.");
                        new OmniRigRegistration().Install(executable);
                        registrationInstalled = true;
                    }
                    if (!guiProbe) new OmniRigRegistration().EnsureNoCompetingServer();
                    viewModel.SetOmniRigHostActive(true);
                    host = new OmniRigApplicationHost(viewModel, classId, library);
                    if (!guiProbe)
                    {
                        viewModel.ReportOmniRigRegistrationStatus("Per-user COM registration is active");
                        viewModel.SaveOmniRigSettings();
                    }
                    Program.Instance?.SetHostReady(true);
                }
                catch (Exception exception)
                {
                    try { host?.Dispose(); }
                    catch (Exception disposeError) { Trace.TraceError($"Unable to stop failed OmniRig host: {disposeError}"); }
                    host = null;
                    if (registrationInstalled)
                    {
                        try { new OmniRigRegistration().RestoreLatest(); }
                        catch (Exception restoreError)
                        {
                            Trace.TraceError($"Unable to roll back failed OmniRig registration: {restoreError}");
                            viewModel.ReportOmniRigRegistrationStatus("Registration rollback needs recovery");
                        }
                    }
                    if (!guiProbe) viewModel.SetOmniRigHostActive(false);
                    Trace.TraceError($"Unable to start the OmniRig host: {exception}");
                    viewModel.ReportOmniRigHostError(exception.Message);
                }
            }
            void HandleServerToggle(bool enabled)
            {
                if (!OperatingSystem.IsWindows())
                {
                    viewModel.SetOmniRigHostActive(false);
                    viewModel.ReportOmniRigToggleError("The OmniRig COM server requires Windows.");
                    return;
                }
                if (enabled)
                {
                    StartHost(installRegistration: true);
                    if (host is null) return;
                    viewModel.SetOmniRigHostActive(true);
                    viewModel.SaveOmniRigSettings();
                    return;
                }

                if (viewModel.GetBlockingOmniRigSessions().Length != 0)
                {
                    viewModel.SetOmniRigHostActive(true);
                    viewModel.ReportOmniRigToggleError("Close all OmniRig clients before disabling the server.");
                    return;
                }

                if (viewModel.IsOmniRigCatPttActive
                    && (!viewModel.ReleaseOmniRigCatPtt() || !viewModel.HasConfirmedReceiveState))
                {
                    viewModel.SetOmniRigHostActive(true);
                    viewModel.ReportOmniRigToggleError("Wait for the radio to confirm RX before disabling the server.");
                    return;
                }

                try
                {
                    if (host is not null && !host.TryStop(() => viewModel.GetBlockingOmniRigSessions().Length == 0))
                    {
                        viewModel.SetOmniRigHostActive(true);
                        viewModel.ReportOmniRigToggleError("Close all OmniRig clients before disabling the server.");
                        return;
                    }
                    StopHost();
                    new OmniRigRegistration().RestoreLatest();
                    viewModel.SetOmniRigHostActive(false);
                    viewModel.SaveOmniRigSettings();
                    viewModel.ReportOmniRigRegistrationStatus("Previous per-user COM registration restored");
                    viewModel.ReportOmniRigToggleError(string.Empty);
                }
                catch (Exception exception)
                {
                    Trace.TraceError($"Unable to restore the previous OmniRig registration: {exception}");
                    if (host is null) StartHost(installRegistration: false);
                    if (host is not null) viewModel.SetOmniRigHostActive(true);
                    viewModel.ReportOmniRigToggleError($"Cannot safely disable OmniRig server: {exception.Message}");
                }
            }
            if (!guiProbe) viewModel.OmniRigServerActivationRequested += HandleServerToggle;
            if (OperatingSystem.IsWindows() && (guiProbe || viewModel.IsOmniRigHostRequested))
                StartHost(installRegistration: !guiProbe);
            if ((Program.IsEmbedding || guiProbe) && host is null)
            {
                viewModel.Dispose();
                throw new InvalidOperationException("OmniRig COM activation is unavailable: " + viewModel.OmniRigSettingsError);
            }
            var wasEmbedding = Program.IsEmbedding;
            var startInTray = OperatingSystem.IsWindows() && viewModel.StartMinimizedToSystemTray;
            var explicitWindowLifetime = wasEmbedding || startInTray;
            var windowClosing = false;
            ConfigureInitialWindow(desktop, window, explicitWindowLifetime, startInTray);
            window.ShutdownStarting = () =>
            {
                StopHost();
                windowClosing = true;
            };
            if (OperatingSystem.IsWindows())
            {
                Program.Instance?.StartListening(() => Dispatcher.UIThread.Post(() =>
                {
                    window.RestoreFromSystemTray();
                }));
            }
            EncoderOsdService? encoderOsd = null;
            SystemTrayController? systemTray = null;
            if (System.OperatingSystem.IsWindows() && !guiProbe)
            {
                var osdService = new EncoderOsdService(viewModel);
                encoderOsd = osdService;
                try
                {
                    systemTray = new SystemTrayController(this, window, viewModel, osdService);
                }
                catch
                {
                    osdService.Dispose();
                    throw;
                }
                window.Closed += (_, _) => osdService.Dispose();
            }
            if (explicitWindowLifetime)
                window.Closed += (_, _) =>
                {
                    if (windowClosing) desktop.Shutdown();
                };
            desktop.Exit += (_, _) =>
            {
                StopHost();
                systemTray?.Dispose();
                if (explicitWindowLifetime && !windowClosing)
                {
                    encoderOsd?.Dispose();
                    viewModel.Dispose();
                }
            };
            if (guiProbe)
            {
                var stop = new EventWaitHandle(false, EventResetMode.ManualReset,
                    $@"Local\FTX1Control-ComProbe-{probeClassId:N}.stop");
                stop.Reset();
                new Thread(() =>
                {
                    using (stop) stop.WaitOne();
                    Dispatcher.UIThread.Post(() =>
                    {
                        if (desktop.MainWindow is null) desktop.Shutdown();
                        else window.Close();
                    });
                }) { IsBackground = true, Name = "GUI COM probe shutdown" }.Start();
            }
            window.InitializeBackgroundServices();
            if (!startInTray)
                window.Show();
            if (guiProbe)
            {
                Console.WriteLine("READY isolated application COM host");
                Console.WriteLine(window.IsVisible ? "WINDOW_VISIBLE" : "WINDOW_HIDDEN");
            }
        }

        base.OnFrameworkInitializationCompleted();
    }

    internal static void ConfigureInitialWindow(IClassicDesktopStyleApplicationLifetime desktop, MainWindow window,
        bool explicitWindowLifetime, bool startInTray)
    {
        if (explicitWindowLifetime)
            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        else
            desktop.MainWindow = window;

        if (startInTray)
            window.ShowInTaskbar = false;
    }

    private static void StartIsolatedOmniRigTest(IClassicDesktopStyleApplicationLifetime desktop,
        string settingsDirectory, string libraryPath, Guid classId, bool coordinated, bool simulateCat = false,
        bool enableArbitration = false, bool receiverProfiles = false, bool applicationConnection = false,
        bool pidProbe = false)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        settingsDirectory = Path.GetFullPath(settingsDirectory);
        if (!Directory.Exists(settingsDirectory) || Directory.EnumerateFileSystemEntries(settingsDirectory).Any())
            throw new InvalidOperationException("The isolated COM test requires an empty settings directory.");
        libraryPath = Path.GetFullPath(libraryPath);
        if (!File.Exists(libraryPath)) throw new FileNotFoundException("Independent type library not found.", libraryPath);

        OmniRigRpcCallProbe.Enabled = pidProbe;
        if (pidProbe)
        {
            OmniRigRpcCallProbe.Tracker = new OmniRigClientProcessTracker(_ => { });
            OmniRigRpcCallProbe.Record(OmniRigRpcCallProbe.Capture("OutsideRpc"));
        }
        if (enableArbitration || receiverProfiles)
        {
            new OmniRigSettingsStore(Path.Combine(settingsDirectory, "omnirig.json")).Save(
                new OmniRigSettings(Enabled: true,
                    Rig1Profile: receiverProfiles ? OmniRigRigProfile.MainReceiver : OmniRigRigProfile.FullTransceiver,
                    Rig2Profile: receiverProfiles ? OmniRigRigProfile.SubReceiver : OmniRigRigProfile.FullTransceiver));
            if (enableArbitration)
                new ArbitrationSettingsStore(Path.Combine(settingsDirectory, "arbitration.json"))
                    .Save(new ArbitrationSettings(Enabled: true));
        }
        var transport = simulateCat ? new IsolatedCatTransport(applicationConnection) : null;
        var viewModel = MainViewModel.CreateIsolatedComProbe(settingsDirectory, transport);
        OmniRigApplicationHost host;
        EventWaitHandle? stop = null;
        try
        {
            if (enableArbitration || receiverProfiles) viewModel.SetOmniRigHostActive(true);
            if (transport is not null && !applicationConnection) viewModel.ConnectIsolatedCatProbe();
            if (coordinated)
            {
                stop = new EventWaitHandle(false, EventResetMode.ManualReset, $@"Local\FTX1Control-ComProbe-{classId:N}.stop");
                stop.Reset();
            }
            host = new OmniRigApplicationHost(viewModel, classId, libraryPath);
        }
        catch
        {
            stop?.Dispose();
            viewModel.Dispose();
            throw;
        }
        desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        desktop.Exit += (_, _) =>
        {
            try
            {
                try
                {
                    if (OperatingSystem.IsWindows() && coordinated) Program.Instance?.SetHostReady(false);
                }
                finally { if (OperatingSystem.IsWindows()) host.Dispose(); }
            }
            finally
            {
                viewModel.Dispose();
                OmniRigRpcCallProbe.Tracker?.Dispose();
                OmniRigRpcCallProbe.Tracker = null;
            }
        };
        var shutdown = new Thread(() =>
        {
            if (pidProbe)
            {
                string? command;
                while ((command = Console.In.ReadLine()) is not null && command != "STOP")
                {
                    if (command == "PIDRESULTS")
                        Console.WriteLine("PIDRESULTS " + System.Text.Json.JsonSerializer.Serialize(OmniRigRpcCallProbe.Snapshot()));
                    else if (command == "PIDCLIENTS")
                        Console.WriteLine("PIDCLIENTS " + System.Text.Json.JsonSerializer.Serialize(OmniRigRpcCallProbe.Tracker!.Snapshot()));
                    else if (command == "PIDARM")
                    {
                        OmniRigRpcCallProbe.ArmBlockedRead();
                        Console.WriteLine("PIDARM OK");
                    }
                    else if (command == "PIDWAIT")
                        Console.WriteLine(OmniRigRpcCallProbe.WaitForBlockedRead() ? "PIDWAIT OK" : "PIDWAIT TIMEOUT");
                    else if (command == "PIDCONTINUE")
                    {
                        OmniRigRpcCallProbe.ContinueBlockedRead();
                        Console.WriteLine("PIDCONTINUE OK");
                    }
                    else throw new InvalidOperationException("Unexpected PID probe command.");
                }
            }
            else if (transport is not null)
            {
                string? command;
                while ((command = Console.In.ReadLine()) is not null && command != "STOP")
                {
                    if (command.StartsWith("FRAME ", StringComparison.Ordinal))
                    {
                        transport.Inject(command[6..]);
                        Console.WriteLine("OK FRAME");
                    }
                    else if (command == "WRITES")
                        Console.WriteLine("WRITES " + string.Join("|", transport.GetWrites()));
                    else if (command == "ATTACHGUI")
                    {
                        Dispatcher.UIThread.InvokeAsync(viewModel.AttachIsolatedAutoInformationProbe).GetAwaiter().GetResult();
                        Console.WriteLine("OK ATTACHGUI");
                    }
                    else if (command == "GUIFREQUENCY")
                    {
                        var frequency = Dispatcher.UIThread.InvokeAsync(() => viewModel.MainFrequencyHz).GetAwaiter().GetResult();
                        Console.WriteLine("GUIFREQUENCY " + frequency);
                    }
                    else if (command == "SESSIONS")
                    {
                        GC.Collect();
                        GC.WaitForPendingFinalizers();
                        GC.Collect();
                        Console.WriteLine("SESSIONS " + viewModel.GetOmniRigSessions().Length);
                    }
                    else if (command == "BLOCKING")
                        Console.WriteLine("BLOCKING " + viewModel.GetBlockingOmniRigSessions().Length);
                    else if (command == "RESERVATIONS")
                        Console.WriteLine("RESERVATIONS " + viewModel.GetOmniRigReservationCountForProbe());
                    else if (command == "STOPHOST")
                    {
                        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                        Console.WriteLine(host.TryStop(() => viewModel.GetBlockingOmniRigSessions().Length == 0)
                            ? "STOPHOST OK" : "STOPHOST BLOCKED");
                    }
                    else if (command == "STARTHOST")
                    {
                        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
                        host = new OmniRigApplicationHost(viewModel, classId, libraryPath);
                        Console.WriteLine("STARTHOST OK");
                    }
                    else if (enableArbitration && command == "SESSIONIDS")
                        Console.WriteLine("SESSIONIDS " + string.Join(" ", viewModel.GetOmniRigSessions()));
                    else if (enableArbitration && command.StartsWith("PRIORITY ", StringComparison.Ordinal))
                    {
                        var parts = command.Split(' ');
                        if (parts.Length != 3) throw new InvalidOperationException("Invalid priority command.");
                        var updated = viewModel.TrySetOmniRigSessionPriority(Guid.Parse(parts[1]), int.Parse(parts[2]));
                        Console.WriteLine(updated ? "PRIORITY SET" : "PRIORITY MISSING");
                    }
                    else if (enableArbitration && command.StartsWith("CLIENTPROFILES ", StringComparison.Ordinal))
                    {
                        var json = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(command[15..]));
                        var profiles = System.Text.Json.JsonSerializer.Deserialize<OmniRigClientProfiles>(json)
                            ?? throw new InvalidOperationException("The client profile probe data is empty.");
                        var store = new OmniRigClientProfilesStore(Path.Combine(settingsDirectory, "omnirig-client-profiles.json"));
                        store.Save(profiles);
                        viewModel.UpdateOmniRigClientProfilesForProbe(store.Load());
                        Console.WriteLine("CLIENTPROFILES OK");
                    }
                    else if (enableArbitration && command.StartsWith("SAVECLIENTTUNE ", StringComparison.Ordinal))
                    {
                        var parts = command.Split(' ');
                        if (parts.Length != 3) throw new InvalidOperationException("Invalid client profile command.");
                        var processId = int.Parse(parts[1]);
                        var canTune = bool.Parse(parts[2]);
                        var client = Dispatcher.UIThread.InvokeAsync(
                            () => viewModel.SaveOmniRigClientTuneProfileForProbe(processId, canTune))
                            .GetAwaiter().GetResult();
                        Console.WriteLine("CLIENTPERMISSIONS " + client.Permissions);
                    }
                    else if (enableArbitration && command.StartsWith("GUIREJECT ", StringComparison.Ordinal))
                    {
                        var frequency = int.Parse(command[10..]);
                        var request = Dispatcher.UIThread.InvokeAsync<System.Threading.Tasks.Task>(
                            () => viewModel.SetFrequencyFromUserAsync(0, frequency)).GetAwaiter().GetResult();
                        try
                        {
                            request.GetAwaiter().GetResult();
                            throw new InvalidOperationException("The conflicting GUI request was accepted.");
                        }
                        catch (InvalidOperationException exception) when (
                            exception.Message.StartsWith("Frequency request rejected: conflict with OmniRig:", StringComparison.Ordinal)
                            && exception.Message.Contains(" client=", StringComparison.Ordinal)
                            && exception.Message.EndsWith("priority 60.", StringComparison.Ordinal))
                        {
                            Console.WriteLine("GUIREJECT OK");
                        }
                    }
                    else if (command == "DISCONNECT")
                    {
                        Dispatcher.UIThread.InvokeAsync(viewModel.DisconnectIsolatedCatProbe).GetAwaiter().GetResult();
                        Console.WriteLine("OK DISCONNECT");
                    }
                    else if (command == "CONNECT")
                    {
                        Dispatcher.UIThread.InvokeAsync(viewModel.ConnectIsolatedCatProbe).GetAwaiter().GetResult();
                        Console.WriteLine("OK CONNECT");
                    }
                    else if (applicationConnection && command == "CONNECTNORMAL")
                    {
                        var connect = Dispatcher.UIThread.InvokeAsync<System.Threading.Tasks.Task>(
                            viewModel.ConnectIsolatedThroughApplicationAsync).GetAwaiter().GetResult();
                        connect.GetAwaiter().GetResult();
                        Console.WriteLine("OK CONNECTNORMAL");
                    }
                    else if (applicationConnection && command == "DISCONNECTNORMAL")
                    {
                        var disconnect = Dispatcher.UIThread.InvokeAsync<System.Threading.Tasks.Task>(
                            viewModel.DisconnectIsolatedThroughApplicationAsync).GetAwaiter().GetResult();
                        disconnect.GetAwaiter().GetResult();
                        Console.WriteLine("OK DISCONNECTNORMAL");
                    }
                    else throw new InvalidOperationException("Unexpected simulated CAT probe command.");
                }
            }
            else if (stop is null) Console.In.ReadLine();
            else
            {
                using (stop) stop.WaitOne();
            }
            Dispatcher.UIThread.Post(() => desktop.Shutdown());
        }) { IsBackground = true, Name = "Isolated COM test shutdown" };
        shutdown.Start();
        if (coordinated) Program.Instance!.SetHostReady(true);
        Console.WriteLine("READY isolated application COM host");
    }
}