using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using FTX1Control.ViewModels;

AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
var type = typeof(MainViewModel);
const BindingFlags privateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-local-api-" + Guid.NewGuid().ToString("N"));
var model = (MainViewModel)type.GetMethod("CreateIsolatedComProbe", BindingFlags.Static | BindingFlags.NonPublic)!
    .Invoke(null, new object?[] { directory, null })!;
var settingsType = type.Assembly.GetType("FTX1Control.Services.LocalApiSettings")!;
var settingsField = type.GetField("_localApiSettings", privateInstance)!;
var reconfigure = type.GetMethod("ReconfigureLocalApiAsync", privateInstance)!;
var disposed = false;

void PumpUntil(Func<bool> predicate, string error, int timeoutMilliseconds = 7000)
{
    var watch = Stopwatch.StartNew();
    while (!predicate())
    {
        Dispatcher.UIThread.RunJobs();
        if (watch.ElapsedMilliseconds > timeoutMilliseconds) throw new Exception(error);
        Thread.Sleep(10);
    }
    Dispatcher.UIThread.RunJobs();
}

void Configure(bool enabled, int port)
{
    settingsField.SetValue(model, Activator.CreateInstance(settingsType, enabled, port));
    var task = (Task)reconfigure.Invoke(model, null)!;
    PumpUntil(() => task.IsCompleted, "Local API reconfiguration timed out.");
    task.GetAwaiter().GetResult();
}

TcpListener Block()
{
    var listener = new TcpListener(IPAddress.Loopback, 0);
    listener.Start();
    return listener;
}

int Port(TcpListener listener) => ((IPEndPoint)listener.LocalEndpoint).Port;

try
{
    var blocker = Block();
    var port = Port(blocker);
    Configure(true, port);
    PumpUntil(() => model.HasLocalApiSettingsError, "Busy API port was not reported.");
    blocker.Stop();
    PumpUntil(() => !model.HasLocalApiSettingsError && model.LocalApiStatus == "Serwer uruchomiony",
        "Local API did not recover after the port was freed.");

    var blockedAgain = Block();
    var oldPort = Port(blockedAgain);
    Configure(true, oldPort);
    PumpUntil(() => model.HasLocalApiSettingsError, "Busy API port was not reported during reconfiguration.");
    var newReservation = Block();
    var newPort = Port(newReservation);
    newReservation.Stop();
    Configure(true, newPort);
    PumpUntil(() => !model.HasLocalApiSettingsError && model.LocalApiStatus == "Serwer uruchomiony",
        "Local API did not start on the replacement port.");
    blockedAgain.Stop();
    var pause = Stopwatch.StartNew();
    PumpUntil(() => pause.ElapsedMilliseconds >= 3400, "Retry wait timed out.", 5000);
    var probe = new TcpListener(IPAddress.Loopback, oldPort);
    probe.Start();
    probe.Stop();
    if (model.LocalApiStatus != "Serwer uruchomiony") throw new Exception("Stale retry changed API status.");

    var stopBlocker = Block();
    var stopPort = Port(stopBlocker);
    Configure(true, stopPort);
    PumpUntil(() => model.HasLocalApiSettingsError, "Stop test did not encounter occupied port.");
    Configure(false, stopPort);
    stopBlocker.Stop();
    pause.Restart();
    PumpUntil(() => pause.ElapsedMilliseconds >= 3400, "Stop wait timed out.", 5000);
    probe = new TcpListener(IPAddress.Loopback, stopPort);
    probe.Start();
    probe.Stop();
    if (model.LocalApiStatus != "Serwer wyłączony") throw new Exception("Stopped API restarted.");
    var shutdownBlocker = Block();
    var shutdownPort = Port(shutdownBlocker);
    Configure(true, shutdownPort);
    PumpUntil(() => model.HasLocalApiSettingsError, "Shutdown test did not encounter occupied port.");
    var shutdown = model.DisposeAsync();
    PumpUntil(() => shutdown.IsCompleted, "View-model shutdown timed out.");
    shutdown.GetAwaiter().GetResult();
    disposed = true;
    shutdownBlocker.Stop();
    pause.Restart();
    PumpUntil(() => pause.ElapsedMilliseconds >= 3400, "Shutdown wait timed out.", 5000);
    probe = new TcpListener(IPAddress.Loopback, shutdownPort);
    probe.Start();
    probe.Stop();
    Console.WriteLine("Local API view-model recovery, reconfiguration, and stop passed.");
}
finally
{
    if (!disposed)
    {
        var dispose = model.DisposeAsync();
        PumpUntil(() => dispose.IsCompleted, "View-model shutdown timed out.");
        dispose.GetAwaiter().GetResult();
    }
    if (Directory.Exists(directory)) Directory.Delete(directory, true);
}
