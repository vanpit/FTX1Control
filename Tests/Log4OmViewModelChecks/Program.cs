using System;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Headless;
using Avalonia.Threading;
using FTX1Control.ViewModels;

AppBuilder.Configure<FTX1Control.App>().UseHeadless(new AvaloniaHeadlessPlatformOptions()).SetupWithoutStarting();
var directory = Path.Combine(Path.GetTempPath(), "FTX1Control-log4om-" + Guid.NewGuid().ToString("N"));
var model = (MainViewModel)typeof(MainViewModel)
    .GetMethod("CreateIsolatedComProbe", BindingFlags.Static | BindingFlags.NonPublic)!
    .Invoke(null, new object?[] { directory, null })!;

void WaitUntil(Func<bool> condition, string message, int timeoutMilliseconds = 7000)
{
    var watch = Stopwatch.StartNew();
    while (!condition())
    {
        Dispatcher.UIThread.RunJobs();
        if (watch.ElapsedMilliseconds >= timeoutMilliseconds) throw new Exception(message);
        Thread.Sleep(10);
    }
    Dispatcher.UIThread.RunJobs();
}

UdpClient Reserve()
{
    var socket = new UdpClient(AddressFamily.InterNetwork);
    socket.Client.ExclusiveAddressUse = true;
    socket.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    return socket;
}

int Port(UdpClient socket) => ((IPEndPoint)socket.Client.LocalEndPoint!).Port;

void SetReceiver(bool enabled, int port)
{
    model.Log4OmReceivePort = port.ToString();
    model.Log4OmReceiveEnabled = enabled;
    model.SaveLog4OmSettingsCommand.Execute(null);
    if (model.HasLog4OmSettingsError) throw new Exception("Could not save Log4OM test settings.");
}

try
{
    using var blocker = Reserve();
    var port = Port(blocker);
    SetReceiver(true, port);
    if (!model.HasLog4OmReceiverError) throw new Exception("Busy port was not reported immediately.");
    SetReceiver(true, port);
    if (!model.HasLog4OmReceiverError) throw new Exception("Re-saving settings cleared the error.");
    blocker.Dispose();
    WaitUntil(() => !model.HasLog4OmReceiverError, "Retry did not clear the error after binding.");

    string? callsign = null;
    model.Log4OmMessageReceived += value => callsign = value;
    using var sender = new UdpClient();
    var adif = Encoding.ASCII.GetBytes("<CALL:5>K1ABC<BAND:3>20m<MODE:3>FT8<EOR>");
    sender.Send(adif, adif.Length, new IPEndPoint(IPAddress.Loopback, port));
    WaitUntil(() => callsign == "K1ABC", "Recovered receiver did not deliver ADIF.");

    using var oldBlocker = Reserve();
    var oldPort = Port(oldBlocker);
    SetReceiver(true, oldPort);
    if (!model.HasLog4OmReceiverError) throw new Exception("Changed busy port was not reported.");
    using var nextReservation = Reserve();
    var nextPort = Port(nextReservation);
    nextReservation.Dispose();
    SetReceiver(true, nextPort);
    WaitUntil(() => !model.HasLog4OmReceiverError, "New port did not start.");
    oldBlocker.Dispose();
    var pause = Stopwatch.StartNew();
    WaitUntil(() => pause.ElapsedMilliseconds >= 3400, "Retry wait timed out.", 5000);
    using var probe = new UdpClient(new IPEndPoint(IPAddress.Loopback, oldPort));
    if (model.HasLog4OmReceiverError) throw new Exception("An obsolete retry changed the current status.");
    SetReceiver(false, nextPort);
    Console.WriteLine("Log4OM view-model error, recovery, reception, and reconfiguration passed.");
}
finally
{
    model.Dispose();
    if (Directory.Exists(directory)) Directory.Delete(directory, true);
}
