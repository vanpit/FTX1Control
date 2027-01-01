using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.IO.Ports;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Models;
using FTX1Control.Services;

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
}

static byte[][] NonAlertWrites(SerialPort port)
{
    var writes = port.AllByteWrites;
    var initialClear = Array.FindIndex(writes, frame => frame.SequenceEqual(CallsignSerialConnection.CreateClearAlertFrame()));
    return writes.Where((frame, index) => index != initialClear
        && !IsAsciiCommand(frame, 0x15)).ToArray();
}

static Task DisplayWorker(CallsignSerialConnection display) =>
    (Task)typeof(CallsignSerialConnection).GetField("_worker",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(display)!;

if (args.Contains("--display-long-outage-only"))
{
    SerialPort.AvailablePorts = Array.Empty<string>();
    var errors = new ConcurrentQueue<string>();
    var display = new CallsignSerialConnection();
    display.ErrorChanged += errors.Enqueue;
    display.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitFor(() => errors.Any(error => error.Contains("niedostępny", StringComparison.Ordinal)));
    using var process = Process.GetCurrentProcess();
    var cpuStart = process.TotalProcessorTime;
    var elapsed = Stopwatch.StartNew();
    await Task.Delay(TimeSpan.FromMinutes(3));
    var cpuUsed = process.TotalProcessorTime - cpuStart;
    Assert(cpuUsed < TimeSpan.FromSeconds(10), $"Excessive CPU use during outage: {cpuUsed}.");
    SerialPort.AvailablePorts = new[] { "COM12" };
    var deadline = Stopwatch.StartNew();
    while (SerialPort.Last is not { IsOpen: true } port
        || !port.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))))
    {
        if (deadline.Elapsed > TimeSpan.FromSeconds(5))
            throw new TimeoutException("The terminal did not reconnect after the long outage.");
        await Task.Delay(20);
    }
    display.Dispose();
    var worker = (Task)typeof(CallsignSerialConnection).GetField("_worker",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(display)!;
    await worker;
    Console.WriteLine($"Long outage recovered after {elapsed.Elapsed.TotalSeconds:F1} s; CPU {cpuUsed.TotalSeconds:F2} s.");
    return;
}

if (args.Contains("--display-recovery-only"))
{
    static async Task WaitForRecovery(Func<bool> condition)
    {
        var deadline = Stopwatch.StartNew();
        while (!condition())
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(5))
                throw new TimeoutException("Display recovery condition was not reached.");
            await Task.Delay(10);
        }
    }

    Assert(FpgaWaterfallProtocol.CreateDisplayEnableFrame(false).SequenceEqual(
            Convert.FromHexString("A50115010061"))
        && FpgaWaterfallProtocol.CreateDisplayEnableFrame(true).SequenceEqual(
            Convert.FromHexString("A50115010166")),
        "DISPLAY_ENABLE frames or their CRC did not match the protocol.");

    SerialPort.AvailablePorts = new[] { "COM12", "COM13" };
    using (var display = new CallsignSerialConnection(healthCheckInterval: TimeSpan.FromMilliseconds(150)))
    {
        var states = new ConcurrentQueue<bool>();
        display.ConnectionStateChanged += states.Enqueue;
        display.Update("COM12", 115200, "K1ABC", 7_100_000);
        await WaitForRecovery(() => states.Contains(true)
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))));
        var port = SerialPort.Last;
        SerialPort.AvailablePorts = Array.Empty<string>();
        await Task.Delay(500);
        Assert(ReferenceEquals(port, SerialPort.Last) && port.IsOpen && states.Last(),
            "A transient empty port list disconnected a responsive terminal.");
        Assert(port.ByteWrites.Count(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))) >= 2,
            "A successful health check did not refresh the display after a silent terminal restart.");
        SerialPort.AvailablePorts = new[] { "COM12" };
        SerialPort.DeviceIdResponse = null;
        await WaitForRecovery(() => states.Last() == false && !port.IsOpen);
        SerialPort.DeviceIdResponse = CreateTerminalIdResponse("TANG-HDMI-RADIO-TERM");
        display.Update("COM12", 115200, "K2XYZ", 14_200_000);
        await WaitForRecovery(() => !ReferenceEquals(port, SerialPort.Last) && states.Last()
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K2XYZ")))
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(14_200_000))));
        display.Dispose();
        await DisplayWorker(display);
    }

    SerialPort.AvailablePorts = new[] { "COM12" };
    using (var display = new CallsignSerialConnection(healthCheckInterval: TimeSpan.FromSeconds(1)))
    {
        var spectrum = FpgaSpectrumProtocol.CreateConfiguration(true, '2', null);
        var waterfall = new HdmiWaterfallConfiguration(
            HdmiBottomPanelMode.SdrWaterfall, 20, 20_000, 14_200_000, '2',
            new ReceiverFilterOsdState(1200, 0), true, true, 15, 500);
        display.Update("COM12", 3000000, "K1ABC", 14_200_000,
            spectrumConfiguration: spectrum, waterfallConfiguration: waterfall);
        await WaitForRecovery(() => SerialPort.Last is { IsOpen: true } port
            && port.ByteWrites.Any(frame => IsAsciiCommand(frame, 0x10, 0)));
        var port = SerialPort.Last;
        var samples = new byte[2304];
        display.SubmitWaterfallFrame(CreateSdrFrame(14_200_000, samples.Length, 1000, samples),
            new SdrWaterfallLevels());
        await WaitForRecovery(() => port.ByteWrites.Any(IsWaterfallLine));
        await WaitForRecovery(() => port.ByteWrites.Count(frame =>
            frame.SequenceEqual(CallsignSerialConnection.CreateDeviceIdRequestFrame())) >= 2
            && port.ByteWrites.Count(frame => IsAsciiCommand(frame, 0x10, 1)) >= 2);
        var writes = port.ByteWrites;
        var check = Array.FindLastIndex(writes, frame =>
            frame.SequenceEqual(CallsignSerialConnection.CreateDeviceIdRequestFrame()));
        Assert(writes.Skip(check + 1).Any(frame => IsAsciiCommand(frame, 0x12))
            && writes.Skip(check + 1).Any(frame => IsAsciiCommand(frame, 0x11))
            && writes.Skip(check + 1).Any(frame => IsAsciiCommand(frame, 0x10, 1))
            && !writes.Skip(check + 1).Any(frame => IsAsciiCommand(frame, 0x10, 0)),
            "The health refresh did not preserve and restore the active waterfall mode.");
        display.Dispose();
        await DisplayWorker(display);
    }

    SerialPort.AvailablePorts = new[] { "COM12" };
    using (var closeEntered = new ManualResetEventSlim())
    using (var releaseClose = new ManualResetEventSlim())
    using (var display = new CallsignSerialConnection(TimeSpan.FromMilliseconds(100), TimeSpan.FromMilliseconds(20)))
    {
        var errors = new ConcurrentQueue<string>();
        var states = new ConcurrentQueue<bool>();
        display.ErrorChanged += errors.Enqueue;
        display.ConnectionStateChanged += states.Enqueue;
        display.Update("COM12", 115200, "K1ABC", 7_100_000);
        await WaitFor(() => states.Contains(true));
        var port = SerialPort.Last;
        port.LifecycleEvent = operation =>
        {
            if (operation != "close") return;
            closeEntered.Set();
            releaseClose.Wait();
        };
        port.BeforeByteWrite = _ => throw new IOException("write failed");
        display.Update("COM12", 115200, "K2XYZ", 7_100_000);
        try
        {
            await WaitFor(() => closeEntered.IsSet);
            await WaitFor(() => errors.Any(error => error.Contains("zbyt długo", StringComparison.Ordinal)));
            Assert(states.Last() == false && ReferenceEquals(port, SerialPort.Last),
                "A blocked close did not report disconnection or started a competing connection.");
        }
        finally { releaseClose.Set(); }
        await WaitForRecovery(() => !ReferenceEquals(port, SerialPort.Last)
            && states.Last() && SerialPort.Last.IsOpen);
        display.Dispose();
        await DisplayWorker(display);
    }

    using (var closeEntered = new ManualResetEventSlim())
    using (var releaseClose = new ManualResetEventSlim())
    {
        var display = new CallsignSerialConnection();
        display.Update("COM12", 115200, "K1ABC", 7_100_000);
        await WaitForRecovery(() => SerialPort.Last is { IsOpen: true } port
            && port.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))));
        var port = SerialPort.Last;
        port.LifecycleEvent = operation =>
        {
            if (operation != "close") return;
            closeEntered.Set();
            releaseClose.Wait();
        };
        port.BeforeByteWrite = _ => throw new IOException("write failed during shutdown test");
        display.Update("COM12", 115200, "K2XYZ", 7_100_000);
        await WaitForRecovery(() => closeEntered.IsSet);
        var timer = Stopwatch.StartNew();
        try
        {
            display.Dispose();
            Assert(timer.Elapsed < TimeSpan.FromMilliseconds(250),
                "Shutdown blocked on the driver while reconnecting.");
        }
        finally { releaseClose.Set(); }
        await DisplayWorker(display);
        Assert(ReferenceEquals(port, SerialPort.Last) && !port.IsOpen,
            "Shutdown left the failed port open or started another connection.");
    }

    var folder = Path.Combine(TestDiagnosticsRoot.Path, "fpga");
    var failingDisplay = new CallsignSerialConnection();
    failingDisplay.EnableDiagnostics(folder);
    var cleanupErrors = new ConcurrentQueue<string>();
    failingDisplay.ErrorChanged += cleanupErrors.Enqueue;
    failingDisplay.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitFor(() => SerialPort.Last is { IsOpen: true } port
        && port.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))));
    var failedPort = SerialPort.Last;
    var closeFailures = 0;
    failedPort.LifecycleEvent = operation =>
    {
        if (operation == "close" && Interlocked.Increment(ref closeFailures) == 1)
            throw new IOException("close failed");
    };
    failedPort.BeforeByteWrite = _ => throw new IOException("write failed");
    failingDisplay.Update("COM12", 115200, "K2XYZ", 7_100_000);
    await WaitFor(() => cleanupErrors.Any(error => error.Contains("bezpiecznie zwolnić", StringComparison.Ordinal)));
    await Task.Delay(500);
    Assert(ReferenceEquals(failedPort, SerialPort.Last),
        "A cleanup failure allowed another owner to open the port.");
    await WaitForRecovery(() => !ReferenceEquals(failedPort, SerialPort.Last)
        && SerialPort.Last.IsOpen
        && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K2XYZ"))));
    failingDisplay.Dispose();
    await DisplayWorker(failingDisplay);
    var logFiles = Directory.GetFiles(folder, "CAT-session-*.jsonl");
    var log = string.Join("\n", logFiles.Select(File.ReadAllText));
    Assert(log.Contains("fpga.connection.failed", StringComparison.Ordinal)
        && log.Contains("fpga.cleanup.failed", StringComparison.Ordinal)
        && log.Contains("close failed", StringComparison.Ordinal),
        "Persistent diagnostics did not retain the write and cleanup errors.");

    using (var display = new CallsignSerialConnection())
    {
        var errors = new ConcurrentQueue<string>();
        display.ErrorChanged += errors.Enqueue;
        display.Update("COM12", 115200, "K1ABC", 7_100_000);
        await WaitFor(() => !ReferenceEquals(failedPort, SerialPort.Last) && SerialPort.Last.IsOpen
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))));
        var port = SerialPort.Last;
        port.BeforeByteWrite = _ => throw new NotSupportedException("unexpected failure");
        display.Update("COM12", 115200, "K2XYZ", 7_100_000);
        await WaitFor(() => errors.Any(error => error.Contains("unexpected failure", StringComparison.Ordinal)));
        await WaitForRecovery(() => !ReferenceEquals(port, SerialPort.Last) && SerialPort.Last.IsOpen
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K2XYZ"))));
        display.Dispose();
        await DisplayWorker(display);
    }

    SerialPort.DeviceIdResponse = null;
    using (var display = new CallsignSerialConnection())
    {
        var errors = new ConcurrentQueue<string>();
        display.ErrorChanged += errors.Enqueue;
        display.Update("COM12", 115200, "K1ABC", 7_100_000);
        await WaitForRecovery(() => errors.Any(error => error.Contains("Brak odpowiedzi", StringComparison.Ordinal)));
        SerialPort.DeviceIdResponse =
            new byte[] { 0xA5, 0x01, 0x84, 0x14, 0x54, 0x41, 0x4E, 0x47, 0x2D, 0x48, 0x44, 0x4D, 0x49, 0x2D, 0x52, 0x41, 0x44, 0x49, 0x4F, 0x2D, 0x54, 0x45, 0x52, 0x4D, 0xD0 };
        await WaitForRecovery(() => SerialPort.Last.IsOpen
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))));
        display.Dispose();
        await DisplayWorker(display);
    }

    SerialPort.AvailablePorts = Array.Empty<string>();
    var unavailableDisplay = new CallsignSerialConnection();
    var unavailableErrors = new ConcurrentQueue<string>();
    unavailableDisplay.ErrorChanged += unavailableErrors.Enqueue;
    unavailableDisplay.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitForRecovery(() => unavailableErrors.Any(error => error.Contains("niedostępny", StringComparison.Ordinal)));
    await Task.Delay(2200);
    SerialPort.AvailablePorts = new[] { "COM12" };
    await WaitForRecovery(() => SerialPort.Last.IsOpen
        && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))));
    var reconnected = SerialPort.Last;
    for (var index = 0; index < 3; index++)
    {
        reconnected.LoseConnection();
        unavailableDisplay.Update("COM12", 115200, "K1ABC", 7_100_000);
        var previous = reconnected;
        await WaitForRecovery(() => !ReferenceEquals(previous, SerialPort.Last)
            && SerialPort.Last.IsOpen
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))));
        reconnected = SerialPort.Last;
    }
    reconnected.LoseConnection();
    SerialPort.AvailablePorts = Array.Empty<string>();
    unavailableDisplay.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitForRecovery(() => unavailableErrors.Any(error => error.Contains("niedostępny", StringComparison.Ordinal)));
    var shutdownTimer = Stopwatch.StartNew();
    var beforeUnavailableShutdown = SerialPort.Last;
    unavailableDisplay.Dispose();
    Assert(shutdownTimer.Elapsed < TimeSpan.FromMilliseconds(250), "Shutdown blocked while reconnecting.");
    await DisplayWorker(unavailableDisplay);
    await Task.Delay(600);
    Assert(ReferenceEquals(beforeUnavailableShutdown, SerialPort.Last),
        "Shutdown started a new COM connection while the FPGA was unavailable.");

    SerialPort.AvailablePorts = new[] { "COM12" };
    var shutdownDisplay = new CallsignSerialConnection();
    shutdownDisplay.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitForRecovery(() => SerialPort.Last.IsOpen
        && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))));
    var shutdownPort = SerialPort.Last;
    shutdownDisplay.Dispose();
    await DisplayWorker(shutdownDisplay);
    var clearFrame = CallsignSerialConnection.CreateCommandFrame(0x03, Array.Empty<byte>());
    var displayOffFrame = FpgaWaterfallProtocol.CreateDisplayEnableFrame(false);
    Assert(!shutdownPort.IsOpen && shutdownPort.AllByteWrites.Any(frame => frame.SequenceEqual(clearFrame))
        && shutdownPort.AllByteWrites.Last().SequenceEqual(displayOffFrame),
        "Asynchronous shutdown did not clear the terminal, send HDMI OFF and release the port.");

    using (var radioStartup = new CallsignSerialConnection())
    {
        radioStartup.SetRadioConnected(true);
        radioStartup.Update("COM12", 115200, "K1ABC", 7_100_000);
        await WaitForRecovery(() => SerialPort.Last is { IsOpen: true } port
            && port.AllByteWrites.Any(frame =>
                frame.SequenceEqual(FpgaWaterfallProtocol.CreateDisplayEnableFrame(true)))
            && port.ByteWrites.Any(frame =>
                frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))));
        radioStartup.SetRadioConnected(false);
        radioStartup.SetRadioConnected(true);
        await WaitForRecovery(() => SerialPort.Last.AllByteWrites.Count(frame =>
            frame.SequenceEqual(FpgaWaterfallProtocol.CreateDisplayEnableFrame(true))) >= 1);
        radioStartup.BeginShutdown();
        await DisplayWorker(radioStartup);
    }

    long hdmiTicks = 0;
    using (var display = new CallsignSerialConnection(
        healthCheckInterval: TimeSpan.FromMilliseconds(100),
        hdmiTimestamp: () => Interlocked.Read(ref hdmiTicks)))
    {
        var displayOnFrame = FpgaWaterfallProtocol.CreateDisplayEnableFrame(true);
        display.SetSuspended(true);
        display.SetHdmiAutoOffMinutes(1);
        display.SetRadioConnected(false);
        display.Update("COM12", 115200, "K1ABC", 7_100_000);
        await WaitForRecovery(() => SerialPort.Last is { IsOpen: true } port
            && port.AllByteWrites.Any(frame => frame.SequenceEqual(displayOnFrame)));
        var port = SerialPort.Last;
        await WaitForRecovery(() => port.AllByteWrites.Any(frame => frame.SequenceEqual(clearFrame)));

        display.SetRadioConnected(true);
        display.SetRadioConnected(false);
        hdmiTicks = Stopwatch.Frequency * 30L;
        display.SetRadioConnected(false);
        Assert(!port.AllByteWrites.Any(frame => frame.SequenceEqual(displayOffFrame)),
            "The HDMI countdown expired before the configured minute.");
        display.SetRadioConnected(true);
        hdmiTicks = Stopwatch.Frequency * 45L;
        display.SetRadioConnected(false);
        hdmiTicks = Stopwatch.Frequency * 104L;
        display.SetRadioConnected(false);
        Assert(!port.AllByteWrites.Any(frame => frame.SequenceEqual(displayOffFrame)),
            "Reconnecting the radio did not cancel and restart the HDMI countdown.");
        display.SetHdmiAutoOffMinutes(0);
        display.SetRadioConnected(false);
        Assert(!port.AllByteWrites.Any(frame => frame.SequenceEqual(displayOffFrame)),
            "Setting zero did not cancel the active countdown.");
        display.SetHdmiAutoOffMinutes(1);
        hdmiTicks = Stopwatch.Frequency * 105L;
        display.SetRadioConnected(false);
        await WaitForRecovery(() => port.AllByteWrites.Any(frame => frame.SequenceEqual(displayOffFrame)));
        await WaitForRecovery(() => port.AllByteWrites.Count(frame =>
            frame.SequenceEqual(CallsignSerialConnection.CreateDeviceIdRequestFrame())) >= 2
            && port.AllByteWrites.Count(frame => frame.SequenceEqual(displayOffFrame)) >= 2);

        display.SetHdmiAutoOffMinutes(2);
        await WaitForRecovery(() => port.AllByteWrites.Any(frame => frame.SequenceEqual(displayOnFrame)));
        hdmiTicks = Stopwatch.Frequency * 164L;
        display.SetRadioConnected(false);
        var lastOn = Array.FindLastIndex(port.AllByteWrites, frame => frame.SequenceEqual(displayOnFrame));
        Assert(!port.AllByteWrites.Skip(lastOn + 1).Any(frame => frame.SequenceEqual(displayOffFrame)),
            "Extending the timeout did not restore HDMI before its new deadline.");
        hdmiTicks = Stopwatch.Frequency * 165L;
        display.SetRadioConnected(false);
        await WaitForRecovery(() => port.AllByteWrites.Last().SequenceEqual(displayOffFrame));

        display.SetHdmiAutoOffMinutes(0);
        await WaitForRecovery(() => port.AllByteWrites.Last().SequenceEqual(displayOnFrame));
        hdmiTicks = Stopwatch.Frequency * 500L;
        display.SetRadioConnected(false);
        lastOn = Array.FindLastIndex(port.AllByteWrites, frame => frame.SequenceEqual(displayOnFrame));
        Assert(!port.AllByteWrites.Skip(lastOn + 1).Any(frame => frame.SequenceEqual(displayOffFrame)),
            "A zero-minute timeout did not keep HDMI enabled.");

        display.BeginShutdown();
        await DisplayWorker(display);
        Assert(port.AllByteWrites.Last().SequenceEqual(displayOffFrame),
            "Shutdown did not send HDMI OFF while display-data output was suspended.");
    }

    long restartTicks = 0;
    using (var display = new CallsignSerialConnection(
        healthCheckInterval: TimeSpan.FromMilliseconds(100),
        hdmiTimestamp: () => Interlocked.Read(ref restartTicks)))
    {
        var displayOnFrame = FpgaWaterfallProtocol.CreateDisplayEnableFrame(true);
        display.SetHdmiAutoOffMinutes(2);
        display.SetRadioConnected(false);
        display.Update("COM12", 115200, "K1ABC", 7_100_000);
        await WaitForRecovery(() => SerialPort.Last is { IsOpen: true } port
            && port.AllByteWrites.Any(frame => frame.SequenceEqual(displayOnFrame)));
        var firstPort = SerialPort.Last;
        restartTicks = Stopwatch.Frequency * 60L;
        firstPort.LoseConnection();
        display.SetRadioConnected(false);
        await WaitForRecovery(() => !ReferenceEquals(firstPort, SerialPort.Last)
            && SerialPort.Last.IsOpen
            && SerialPort.Last.AllByteWrites.Any(frame => frame.SequenceEqual(displayOnFrame)));
        var recoveredPort = SerialPort.Last;
        restartTicks = Stopwatch.Frequency * 120L;
        display.SetRadioConnected(false);
        await WaitForRecovery(() => recoveredPort.AllByteWrites.Any(frame =>
            frame.SequenceEqual(FpgaWaterfallProtocol.CreateDisplayEnableFrame(false))));
        recoveredPort.LoseConnection();
        display.SetRadioConnected(false);
        await WaitForRecovery(() => !ReferenceEquals(recoveredPort, SerialPort.Last)
            && SerialPort.Last.IsOpen
            && SerialPort.Last.AllByteWrites.Any(frame =>
                frame.SequenceEqual(FpgaWaterfallProtocol.CreateDisplayEnableFrame(false))));
        display.BeginShutdown();
        await DisplayWorker(display);
    }

    SerialPort.AvailablePorts = new[] { "COM12" };
    using (var shutdownEntered = new ManualResetEventSlim())
    using (var releaseShutdown = new ManualResetEventSlim())
    {
        var display = new CallsignSerialConnection();
        display.Update("COM12", 115200, "K1ABC", 7_100_000);
        await WaitForRecovery(() => SerialPort.Last is { IsOpen: true } port
            && port.AllByteWrites.Any(frame =>
                frame.SequenceEqual(FpgaWaterfallProtocol.CreateDisplayEnableFrame(true))));
        var port = SerialPort.Last;
        port.BeforeByteWrite = frame =>
        {
            if (!frame.SequenceEqual(FpgaWaterfallProtocol.CreateDisplayEnableFrame(false))) return;
            shutdownEntered.Set();
            releaseShutdown.Wait();
        };
        var shutdownStarted = Stopwatch.StartNew();
        display.BeginShutdown();
        Assert(shutdownStarted.Elapsed < TimeSpan.FromMilliseconds(250),
            "Requesting HDMI shutdown blocked the caller on the COM driver.");
        await WaitForRecovery(() => shutdownEntered.IsSet);
        var shutdownWaitTimedOut = false;
        try { await display.WaitForShutdownAsync(TimeSpan.FromMilliseconds(50)); }
        catch (TimeoutException) { shutdownWaitTimedOut = true; }
        finally { releaseShutdown.Set(); }
        Assert(shutdownWaitTimedOut, "A blocked COM write was not bounded by the asynchronous shutdown wait.");
        await DisplayWorker(display);
        Assert(port.AllByteWrites.Last().SequenceEqual(FpgaWaterfallProtocol.CreateDisplayEnableFrame(false)),
            "The worker did not finish sending HDMI OFF after the blocked write was released.");
    }

    SerialPort.AvailablePorts = Array.Empty<string>();
    foreach (var file in Directory.GetFiles(folder)) File.Delete(file);
    Directory.Delete(folder);
    Directory.Delete(TestDiagnosticsRoot.Path);
    Console.WriteLine("Display recovery checks passed.");
    return;
}

if (args.Contains("--display-suspend-only"))
{
    foreach (var baudRate in new[] { 115200, 3000000 })
    {
        SerialPort.AvailablePorts = new[] { "COM12" };
        using var display = new CallsignSerialConnection();
        display.SetAlert("CAT Error", new FrequencyColor(255, 0, 0), false);
        display.Update("COM12", baudRate, "K1ABC", 7_100_000);
        await WaitFor(() => SerialPort.Last is { IsOpen: true } port
            && port.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateAlertFrame("CAT Error"))));
        var firstPort = SerialPort.Last;
        var clear = baudRate == 3000000
            ? CallsignSerialConnection.CreateClearAllFrame()
            : CallsignSerialConnection.CreateCommandFrame(0x03, Array.Empty<byte>());
        display.SetSuspended(true);
        await WaitFor(() => firstPort.ByteWrites.Any(frame => frame.SequenceEqual(clear)));
        display.Update("COM12", baudRate, "K2XYZ", 14_200_000);
        display.SetAlert("NEW ALERT", new FrequencyColor(255, 0, 0), false);
        display.RequestResend();
        await Task.Delay(250);
        Assert(firstPort.ByteWrites.Last().SequenceEqual(clear)
            && firstPort.ByteWrites.Count(frame => frame.SequenceEqual(clear)) == 1,
            "A suspended display was repopulated or cleared repeatedly.");

        SerialPort.AvailablePorts = Array.Empty<string>();
        firstPort.LoseConnection();
        display.RequestResend();
        await WaitFor(() => !firstPort.IsOpen);
        SerialPort.AvailablePorts = new[] { "COM12" };
        display.RequestResend();
        await WaitFor(() => !ReferenceEquals(SerialPort.Last, firstPort)
            && SerialPort.Last.IsOpen && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(clear)));
        var reopened = SerialPort.Last;
        Assert(reopened.ByteWrites.Last().SequenceEqual(clear),
            "A reconnected display was repopulated while the radio was powered off.");
        display.SetSuspended(false);
        await WaitFor(() => reopened.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K2XYZ")))
            && reopened.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateAlertFrame("NEW ALERT"))));
        var clearCount = reopened.ByteWrites.Count(frame => frame.SequenceEqual(clear));
        display.SetSuspended(true);
        display.SetSuspended(false);
        await WaitFor(() =>
        {
            var writes = reopened.ByteWrites;
            var clearIndex = Array.FindLastIndex(writes, frame => frame.SequenceEqual(clear));
            return writes.Count(frame => frame.SequenceEqual(clear)) > clearCount
                && writes.Skip(clearIndex + 1).Any(frame =>
                    frame.SequenceEqual(CallsignSerialConnection.CreateAlertFrame("NEW ALERT")));
        });
        var sync = typeof(CallsignSerialConnection).GetField("_sync",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(display)!;
        var pendingWaterfall = typeof(CallsignSerialConnection).GetField("_pendingWaterfallFrame",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        lock (sync)
        {
            var oldFrame = new FtxSpectrumFrame(1, 1, 1, 1, 0, 7_100_000, 250_000, 512, new byte[512], true);
            display.SubmitWaterfallFrame(oldFrame, new SdrWaterfallLevels(), receivedTimestamp: 1);
            Assert(pendingWaterfall.GetValue(display) is null,
                "A waterfall frame from before CAT reconnection was queued.");
        }
    }
    SerialPort.AvailablePorts = Array.Empty<string>();
    Console.WriteLine("Display suspension checks passed.");
    return;
}

if (args.Contains("--tuner-ai-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    cat.Connect("COM1", 4800);
    var port = SerialPort.Last;
    var frames = new ConcurrentQueue<string>();
    cat.AutoInformationReceived += frames.Enqueue;
    cat.EnableAutoInformation();
    port.AfterWrite = frame =>
    {
        if (frame == "EX030704;") _ = port.Inject("EX0307040;");
        if (frame == "EX030701;") _ = port.Inject("EX0307010;");
        if (frame == "EX030702;") _ = port.Inject("EX0307022;");
        if (frame == "AC;") _ = port.Inject("AC100;");
    };
    await Task.Run(cat.RequestInitialTunerState);
    await port.Inject("AC101;AC103;AC100;EX0307041;");
    await WaitFor(() => frames.Count == 8);
    Assert(frames.SequenceEqual(new[] { "EX0307040", "EX0307010", "EX0307022",
        "AC100", "AC101", "AC103", "AC100", "EX0307041" }),
        "Initial tuner reading and AI changes were not delivered in wire order.");
    Assert(port.Writes.SequenceEqual(new[] { "AI1;", "EX030704;", "EX030701;", "EX030702;", "AC;" }),
        "Tuner state was polled or initialization did not read the active antenna and tuner types.");
    Assert(CatSerialConnection.TryParseTunerState("AC100", out var off) && off == false
        && CatSerialConnection.TryParseTunerState("AC101", out var on) && on == true
        && CatSerialConnection.TryParseTunerState("AC103", out var tuning) && tuning is null
        && CatSerialConnection.TryParseTunerState("AC120", out var atas) && atas is null
        && !CatSerialConnection.TryParseTunerState("AC102", out _)
        && !CatSerialConnection.TryParseTunerState("AC1000", out _),
        "Tuner on/off, tuning, ATAS or malformed frames were misinterpreted.");
    Assert(CatSerialConnection.TryParseTunerConfiguration("EX0307041", out var item, out var value)
        && item == 4 && value == 1
        && !CatSerialConnection.TryParseTunerConfiguration("EX0307042", out _, out _)
        && !CatSerialConnection.TryParseTunerConfiguration("EX0307014", out _, out _),
        "Invalid tuner configuration was accepted.");
    Console.WriteLine("Tuner CAT and AI checks passed.");
    return;
}

if (args.Contains("--sdrconnect-fpga-hardware"))
{
    SerialPort.AvailablePorts = new[] { "COM12" };
    using var display = new CallsignSerialConnection();
    using var source = new SdrConnectSpectrumSource();
    var config = FpgaSpectrumProtocol.CreateConfiguration(true, '1', null);
    var waterfall = new HdmiWaterfallConfiguration(
        HdmiBottomPanelMode.SdrWaterfall, 20, 20_000, 7_100_000, '1', null,
        true, true, 15, 5000);
    display.Update("COM12", 3000000, null, 7_100_000,
        spectrumConfiguration: config, waterfallConfiguration: waterfall);
    await WaitFor(() => SerialPort.Last is { IsOpen: true });
    var port = SerialPort.Last;
    var levels = new SdrWaterfallLevels(true);
    var fftFrames = 0;
    source.FrameReceived += frame =>
    {
        if (frame.FftSize != 32768)
            return;
        levels.Observe(frame);
        display.SubmitWaterfallFrame(frame, levels);
        Interlocked.Increment(ref fftFrames);
    };
    source.SetSampleRate(250_000);
    source.SetPanoramaCenter(7_110_700);
    source.SetVfoFrequency(7_100_000);
    source.Configure(new SdrConnectSettings(Enabled: true));
    var watch = Stopwatch.StartNew();
    while (!port.ByteWrites.Any(IsWaterfallLine) && watch.Elapsed < TimeSpan.FromSeconds(30))
        await Task.Delay(20);
    var line = port.ByteWrites.FirstOrDefault(IsWaterfallLine)
        ?? throw new InvalidOperationException("Real SDRconnect IQ frames did not produce an FPGA waterfall line.");
    Assert(Volatile.Read(ref fftFrames) > 0, "The FPGA line did not originate from an IQ FFT.");
    var packet = DecodeCobs(line.AsSpan(1, line.Length - 2));
    Assert(packet.Length == 1166 && packet[1] == 0x11 && packet[10] == 0x80 && packet[11] == 0x04
        && FpgaSpectrumProtocol.CalculateCrc16(packet.AsSpan(0, packet.Length - 2))
            == BitConverter.ToUInt16(packet, packet.Length - 2)
        && packet.AsSpan(12, 1152).ToArray().Distinct().Count() > 1,
        "The FPGA line did not preserve valid, varying real SDR data.");
    Console.WriteLine($"Real RSPdx-R2: {fftFrames} high-resolution FFT frames; FPGA line: "
        + $"1152 samples, CRC valid; serial transport simulated.");
    SerialPort.AvailablePorts = Array.Empty<string>();
    return;
}

if (args.Contains("--cat-frequency-recovery-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    var state = new RadioTuningState();
    var session = new RadioSession(state, cat, gate, (_, _) => { });
    var connection = session.Begin();
    cat.Connect("COM1", 4800);
    var port = SerialPort.Last;
    port.ReadTimeout = 60;
    cat.EnableAutoInformation();
    port.AfterWrite = frame =>
    {
        if (frame == "FA003736000;") _ = port.Inject("FA003736000;");
    };
    Assert(cat.SetAndReadFrequency(0, 3_736_000) == 3_736_000
        && port.Writes.TakeLast(1).SequenceEqual(new[] { "FA003736000;" }),
        "A matching AI confirmation did not replace the FA query.");
    var snapshot = state.SnapshotForConnection(connection)!.Value;
    Assert(session.Commands.IsFrequencyConfirmed(0, 3_736_000, snapshot.ConfirmedMainFrequencyHz, "test"),
        "The AI-confirmed frequency was not recognized.");
    var queued = new object();
    session.Commands.TrackFrequencyRequest(0, queued);
    Assert(!session.Commands.IsConfirmedWriteRedundant("frequency:0", 3_736_000,
            snapshot.ConfirmedMainFrequencyHz, "test")
        && !session.Commands.IsFrequencyConfirmed(0, 3_736_000, snapshot.ConfirmedMainFrequencyHz, "test"),
        "A queued frequency request was ignored when checking a cached value.");
    Assert(session.Commands.IsFrequencyConfirmed(0, 3_736_000, snapshot.ConfirmedMainFrequencyHz, "test", queued),
        "A request blocked its own confirmed-frequency check.");
    session.Commands.CompleteFrequencyRequest(0, queued);
    cat.SetFrequencyNoReadback(0, 3_742_500);
    Assert(!session.Commands.IsFrequencyConfirmed(0, 3_736_000, snapshot.ConfirmedMainFrequencyHz, "test"),
        "An older confirmed frequency was trusted after a conflicting write.");
    await Task.Delay(1100);
    Assert(!session.Commands.IsFrequencyConfirmed(0, 3_736_000,
        snapshot.ConfirmedMainFrequencyHz, "test")
        && !session.Commands.IsConfirmedWriteRedundant("frequency:0", 3_736_000,
            snapshot.ConfirmedMainFrequencyHz, "test"),
        "Expired pending writes made an old frequency confirmation valid.");
    await port.Inject("FA003742500;");
    Assert(session.Commands.IsFrequencyConfirmed(0, 3_742_500,
        state.SnapshotForConnection(connection)!.Value.ConfirmedMainFrequencyHz, "test"),
        "A fresh confirmation did not restore frequency cache validity.");

    port.AfterWrite = frame =>
    {
        if (frame == "FA003750000;") _ = port.Inject("FB003750000;FA003750000;FA003749999;");
        if (frame == "FA;") _ = port.Inject("FA003750000;");
    };
    var start = Stopwatch.StartNew();
    Assert(cat.SetAndReadFrequency(0, 3_750_000) == 3_750_000
        && port.Writes.TakeLast(2).SequenceEqual(new[] { "FA003750000;", "FA;" })
        && start.ElapsedMilliseconds >= 140,
        "Incorrect AI was accepted, or the fallback query was sent without the AI wait.");

    port.AfterWrite = null;
    try { cat.SetAndReadFrequency(0, 3_760_000); throw new InvalidOperationException("Expected timeout."); }
    catch (TimeoutException) { }
    var before = port.Writes.Length;
    try { cat.SetFrequencyNoReadback(0, 3_770_000); throw new InvalidOperationException("Expected recovery timeout."); }
    catch (TimeoutException) { }
    Assert(port.Writes.Skip(before).SequenceEqual(new[] { "ID;" }),
        "A frequency SET was sent before a failed resynchronization.");
    port.AfterWrite = frame => { if (frame == "ID;") _ = port.Inject("ID0840;"); };
    before = port.Writes.Length;
    cat.SetFrequencyNoReadback(0, 3_770_000);
    Assert(port.Writes.Skip(before).SequenceEqual(new[] { "ID;", "FA003770000;" })
        && cat.GetCommunicationSnapshot().Resynchronizations == 1,
        "A successful resynchronization did not precede the frequency SET.");

    port.AfterWrite = frame =>
    {
        if (frame == "FA003742500;") _ = port.Inject("IF00000003742500+000000102002;");
    };
    before = port.Writes.Length;
    Assert(cat.SetAndReadFrequency(0, 3_742_500) == 3_742_500
        && port.Writes.Skip(before).SequenceEqual(new[] { "FA003742500;" }),
        "A matching IF Auto Information frame did not confirm the frequency.");

    state.IsConnected = true;
    await port.Inject("RI00000000;FT0;ST0;");
    port.AfterWrite = null;
    try { cat.SetAndReadFrequency(0, 3_780_000); throw new InvalidOperationException("Expected timeout."); }
    catch (TimeoutException) { }
    port.AfterWrite = frame => { if (frame == "ID;") _ = port.Inject("TX1;ID0840;"); };
    before = port.Writes.Length;
    var bridge = session.CreateOmniRigBridge();
    Assert(!await Task.Run(() => bridge.SetFrequency(OmniRigCommandSource.Rig1, 0, 3_790_000))
        && port.Writes.Skip(before).SequenceEqual(new[] { "ID;" }),
        "A frequency write was not cancelled when TX began during resynchronization.");
    session.Dispose();
    Console.WriteLine("CAT frequency confirmation and recovery checks passed.");
    return;
}

if (args.Contains("--cat-reconnect-lifecycle-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    var transports = new List<ProbeCatTransport>();
    using var cat = new CatSerialConnection(diagnostics, (name, rate) =>
    {
        var transport = new ProbeCatTransport { PortName = name };
        transports.Add(transport);
        return transport;
    });
    var received = new List<string>();
    cat.AutoInformationReceived += received.Add;
    Action? stale = null;
    foreach (var port in new[] { "COM1", "COM1", "COM1", "COM2" })
    {
        cat.Connect(port, 4800);
        var current = transports[^1];
        Assert(current.PortName == port, "The wrong port was opened.");
        current.Buffer("FA014074000;");
        stale?.Invoke();
        Assert(received.Count == transports.Count - 1, "An old receive callback consumed the new session's data.");
        current.Notify();
        Assert(received.Count == transports.Count, "The current session did not receive its frame.");
        cat.EnableAutoInformation();
        stale = current.CaptureNotification();
        current.OnDispose = () =>
        {
            var callback = Task.Run(stale!);
            Assert(callback.Wait(TimeSpan.FromSeconds(2)), "Transport disposal blocked a receive callback.");
        };
        cat.Disconnect();
        Assert(current.Disposed && current.Writes.SequenceEqual(new[] { "AI1;", "AI0;" }),
            "The previous transport or its Auto Information state was not closed.");
        Assert(current.CaptureNotification() is null, "The previous receive subscription was retained.");
    }
    Console.WriteLine("CAT reconnect transport lifecycle checks passed.");
    return;
}

if (args.Contains("--cat-transport-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    var transport = new ProbeCatTransport();
    using var cat = new CatSerialConnection(diagnostics, (name, rate) =>
    {
        Assert(name == "SIMULATOR" && rate == 4800, "Transport factory received incorrect connection settings.");
        return transport;
    });
    string? information = null;
    cat.AutoInformationReceived += frame => information = frame;
    cat.Connect("SIMULATOR", 4800);
    transport.Inject("FA014074000;");
    Assert(information == "FA014074000", "Injected transport did not deliver the AI frame.");
    cat.SetFrequencyNoReadback(0, 14_150_000);
    Assert(transport.Writes.SequenceEqual(new[] { "FA014150000;" }), "CAT write did not reach the injected transport.");
    cat.Disconnect();
    Assert(transport.Disposed && !cat.IsPortOpen, "Disconnect did not dispose the injected transport.");
    Console.WriteLine("Injected CAT transport checks passed.");
    return;
}

if (args.Contains("--omnirig-ptt-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using (var priorityGate = new SemaphoreSlim(1, 1))
    using (var priorityConnection = new CancellationTokenSource())
    {
        var priorityScheduler = new CatOperationScheduler(priorityGate, diagnostics, (_, _) => { });
        var blockerStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseBlocker = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var order = new ConcurrentQueue<string>();
        var blocker = priorityScheduler.RunAsync(async () =>
        {
            blockerStarted.SetResult(true);
            await releaseBlocker.Task;
            order.Enqueue("blocker");
            return true;
        }, priorityConnection, CancellationToken.None, null, "PTT priority blocker");
        await blockerStarted.Task;
        var ordinary = priorityScheduler.RunAsync(() =>
        {
            order.Enqueue("ordinary");
            return Task.FromResult(true);
        }, priorityConnection, CancellationToken.None, null, "ordinary CAT operation");
        await Task.Delay(20);
        var urgent = priorityScheduler.RunAsync(() =>
        {
            order.Enqueue("priority");
            return Task.FromResult(true);
        }, priorityConnection, CancellationToken.None, null, "PTT release", priority: true);
        await Task.Delay(20);
        releaseBlocker.SetResult(true);
        await Task.WhenAll(blocker, urgent, ordinary);
        Assert(order.SequenceEqual(new[] { "blocker", "priority", "ordinary" }),
            "A priority CAT PTT release did not overtake queued ordinary CAT operations.");
    }

    using var gate = new SemaphoreSlim(1, 1);
    var arbiter = new RadioCommandArbiter();
    var state = new RadioTuningState();
    var radio = new RadioSession(state, cat, gate, (_, _) => { }, arbiter, () => true, () => 10);
    try
    {
        Console.WriteLine("PTT setup");
        radio.Begin();
        cat.Connect("COM1", 4800);
        var port = SerialPort.Last;
        radio.SetConnected(true);
        await port.Inject("FT0;ST0;TX0;FA014074000;FB007100000;MD02;MD17;");
        Console.WriteLine("PTT state confirmed");
        var first = radio.CreateOmniRigServer(arbiter,
            OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
        var second = radio.CreateOmniRigServer(new RadioCommandArbiter(),
            OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
        var writesBefore = port.Writes.Length;

        Assert(first.Rig1.IsParamWriteable(OmniRigRigParam.Tx)
            && first.Rig2.IsParamWriteable(OmniRigRigParam.Tx)
            && first.Rig1.IsParamReadable(OmniRigRigParam.Tx),
            "The full-transceiver profile did not advertise writable CAT PTT.");
        first.Rig1.Tx = OmniRigRigParam.Tx;
        Console.WriteLine("PTT command sent");
        first.Rig2.Tx = OmniRigRigParam.Tx;
        Assert(port.Writes.Skip(writesBefore).SequenceEqual(new[] { "TX1;" })
            && first.Rig1.Tx == OmniRigRigParam.Rx && first.Rig2.Tx == OmniRigRigParam.Rx,
            "Duplicate rig requests were not deduplicated or TX was reported before radio confirmation.");
        try
        {
            second.Rig1.Tx = OmniRigRigParam.Tx;
            throw new InvalidOperationException("A second COM session acquired the shared CAT transmitter.");
        }
        catch (COMException) { }
        try
        {
            first.Rig2.FreqA = 14_150_000;
            throw new InvalidOperationException("A frequency write was accepted while CAT PTT owned the transmitter.");
        }
        catch (COMException) { }
        Assert(port.Writes.Length == writesBefore + 1,
            "A rejected PTT conflict produced an unexpected CAT command.");

        await port.Inject("TX1;");
        Console.WriteLine("PTT AI TX received");
        Assert(first.Rig1.Tx == OmniRigRigParam.Tx
            && state.Snapshot.ConfirmedTransmitOrigin == RadioTransmitOrigin.CatPtt,
            "CAT-origin TX was not confirmed through Auto Information.");
        first.Rig2.Tx = OmniRigRigParam.Rx;
        Console.WriteLine("PTT release command sent");
        Assert(port.Writes.Last() == "TX0;" && first.Rig1.Tx == OmniRigRigParam.Tx,
            "RX release was not sent, or it was reported before radio confirmation.");
        await port.Inject("TX0;");
        Assert(first.Rig2.Tx == OmniRigRigParam.Rx
            && state.Snapshot.ConfirmedTransmitOrigin == RadioTransmitOrigin.Receive,
            "CAT-origin RX was not confirmed through Auto Information.");

        await port.Inject("TX2;");
        Console.WriteLine("Physical TX received");
        Assert(state.Snapshot.ConfirmedTransmitOrigin == RadioTransmitOrigin.PhysicalPtt,
            "Physical-radio TX was not distinguished from CAT PTT.");
        writesBefore = port.Writes.Length;
        try
        {
            first.Rig1.Tx = OmniRigRigParam.Rx;
            throw new InvalidOperationException("A physical transmit state was reported as released by CAT.");
        }
        catch (COMException) { }
        Assert(port.Writes.Length == writesBefore,
            "CAT TX0 was sent while transmission was confirmed as physical PTT.");

        await port.Inject("TX0;");
        first.Rig1.Tx = OmniRigRigParam.Tx;
        Assert(radio.ReleaseCatPttSession(first.Session.Id) && port.Writes.Last() == "TX0;",
            "The COM session rundown did not release its CAT PTT.");
        Console.WriteLine("Session rundown released PTT");
        await port.Inject("TX0;");

        writesBefore = port.Writes.Length;
        first.Rig1.Tx = OmniRigRigParam.Tx;
        Console.WriteLine("Watchdog PTT command sent");
        await port.Inject("TX1;");
        Assert(SpinWait.SpinUntil(() => port.Writes.Skip(writesBefore).Contains("TX0;"),
                TimeSpan.FromSeconds(15)),
            "The CAT PTT watchdog did not send the priority TX0 release.");
        Assert(SpinWait.SpinUntil(() => !radio.IsCatPttActive, TimeSpan.FromSeconds(5)),
            "The watchdog did not release the shared transmitter lease.");
        await port.Inject("TX0;");
        Assert(first.Rig1.Tx == OmniRigRigParam.Rx,
            "The watchdog release was treated as a radio confirmation before TX0 Auto Information.");

        using var callerLifetime = new CancellationTokenSource();
        using var callerPtt = new OmniRigCatPttController(radio.Commands, cat,
            new OmniRigRadioState(state, cat).GetSnapshot, () => 10);
        var callerId = Guid.NewGuid();
        var parentId = Guid.NewGuid();
        Assert(callerPtt.SetTransmit(callerId, "test caller", true, callerLifetime.Token, parentId, clientManaged: true),
            "The live caller could not acquire PTT.");
        await port.Inject("TX1;");
        writesBefore = port.Writes.Length;
        callerPtt.OnClientSessionReleased(parentId);
        Assert(SpinWait.SpinUntil(() => port.Writes.Skip(writesBefore).Contains("TX0;")
            && !callerPtt.IsActive, TimeSpan.FromSeconds(5)),
            "The original COM parent did not release its caller-owned PTT.");
        await port.Inject("TX0;");
        Assert(callerPtt.SetTransmit(callerId, "test caller", true, callerLifetime.Token, parentId, clientManaged: true),
            "The caller could not reacquire PTT.");
        await port.Inject("TX1;");
        callerLifetime.Cancel();
        writesBefore = port.Writes.Length;
        Assert(callerPtt.ReleaseClientOwnedBy(callerId)
            && port.Writes.Skip(writesBefore).SequenceEqual(new[] { "TX0;" }),
            "Process rundown did not release caller-owned PTT.");
        await port.Inject("TX0;");
        writesBefore = port.Writes.Length;
        Assert(!callerPtt.SetTransmit(callerId, "exited caller", true, callerLifetime.Token, parentId, clientManaged: true)
            && port.Writes.Length == writesBefore,
            "An exited caller was able to enable PTT.");
        using var queuedLifetime = new CancellationTokenSource();
        await gate.WaitAsync();
        try
        {
            writesBefore = port.Writes.Length;
            var queuedTx = Task.Run(() =>
            {
                try { return callerPtt.SetTransmit(callerId, "queued caller", true, queuedLifetime.Token, parentId, clientManaged: true); }
                catch (OperationCanceledException) { return false; }
            });
            Assert(SpinWait.SpinUntil(() => radio.Scheduler.WaiterCount > 0, TimeSpan.FromSeconds(5)),
                "The PTT request did not reach the scheduler.");
            queuedLifetime.Cancel();
            gate.Release();
            Assert(!await queuedTx && port.Writes.Length == writesBefore && !callerPtt.IsActive,
                "A caller that exited in the CAT queue caused a TX command.");
        }
        finally { if (gate.CurrentCount == 0) gate.Release(); }
        Assert(callerPtt.SetTransmit(callerId, "compatibility", true, sessionOwner: callerId),
            "The compatibility session could not acquire PTT.");
        await port.Inject("TX1;");
        writesBefore = port.Writes.Length;
        Assert(callerPtt.ReleaseClientOwnedBy(callerId) && callerPtt.IsActive
            && port.Writes.Length == writesBefore,
            "Client-policy cleanup interrupted compatibility-mode PTT.");
        Assert(callerPtt.ReleaseOwnedBy(callerId) && port.Writes.Last() == "TX0;",
            "The compatibility session could not release its PTT.");
        await port.Inject("TX0;");
        Console.WriteLine("OmniRig CAT PTT and watchdog checks passed using only the simulated serial port.");
    }
    finally
    {
        radio.Dispose();
        if (cat.IsPortOpen) cat.Disconnect("PTT simulator test");
    }
    return;
}

[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
static (Guid Id, WeakReference Session) CreateSessionPolicyProbe(RadioSession radio, RadioCommandArbiter arbiter)
{
    var parent = radio.CreateOmniRigServer(arbiter, OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
    Assert(radio.TrySetOmniRigSessionPriority(parent.Session.Id, 99), "Could not set the active session priority.");
    var sessionClient = new RadioCommandClient("OmniRig", parent.Session.Id,
        "COM session", parent.Session.Priority);
    Assert(arbiter.TryReserveFrequency(1, 7_150_000, null, "Rig1", out var ticket, out _,
            client: sessionClient)
        && ticket is not null && arbiter.TryStart(ticket, out _), "Could not start the session-policy probe.");
    arbiter.Complete(ticket!, true);
    return (parent.Session.Id, new WeakReference(parent.Session));
}

if (args.Contains("--isolated-cat-com-host"))
{
    if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException("The COM host requires Windows.");
    Environment.ExitCode = IsolatedCatComHost.Run();
    return;
}

if (args.Contains("--omnirig-unknown-policy-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    var arbiter = new RadioCommandArbiter { ArbitrationEnabled = true };
    var state = new RadioTuningState();
    var radio = new RadioSession(state, cat, gate, (_, _) => { }, arbiter, () => true,
        clientProfiles: OmniRigClientProfiles.Default);
    try
    {
        radio.Begin();
        cat.Connect("COM1", 4800);
        var port = SerialPort.Last;
        radio.SetConnected(true);
        await port.Inject("FT0;ST0;TX0;FA014074000;FB007100000;MD02;MD17;");
        var rig = radio.CreateOmniRigServer(arbiter, OmniRigRigProfile.FullTransceiver,
            OmniRigRigProfile.FullTransceiver).Rig1;
        Assert(rig.FreqA == 14_074_000, "Unknown clients could not read radio state.");
        Assert(rig.ReadableParams != 0 && rig.WriteableParams == 0 && !rig.IsParamWriteable(OmniRigRigParam.Tx),
            "The unknown client's advertised writable capabilities did not match its permissions.");
        var before = port.Writes.Length;
        static void Denied(Action operation)
        {
            try { operation(); }
            catch (COMException exception) when (exception.ErrorCode == unchecked((int)0x80070005)) { return; }
            throw new InvalidOperationException("The unknown client bypassed its conservative permissions.");
        }
        Denied(() => rig.FreqA = 14_150_000);
        Denied(() => rig.Mode = OmniRigRigParam.CwUpper);
        Denied(() => rig.Split = OmniRigRigParam.SplitOn);
        Denied(() => rig.Tx = OmniRigRigParam.Tx);
        rig.Tx = OmniRigRigParam.Rx;
        Assert(port.Writes.Length == before, "A denied request or safe RX generated a CAT write.");
        foreach (var allowed in new[] { "frequency", "mode", "routing", "ptt" })
        {
            var profile = new OmniRigClientProfile(allowed, 30, allowed == "frequency",
                allowed == "mode", allowed == "routing", allowed == "ptt");
            radio.UpdateOmniRigClientProfiles(new(profile, Array.Empty<OmniRigExecutableProfile>()));
            Assert(rig.IsParamWriteable(OmniRigRigParam.FreqA) == profile.CanTuneFrequency
                && rig.IsParamWriteable(OmniRigRigParam.CwUpper) == profile.CanChangeMode
                && rig.IsParamWriteable(OmniRigRigParam.SplitOn) == profile.CanChangeRouting
                && rig.IsParamWriteable(OmniRigRigParam.Tx) == profile.CanControlPtt,
                $"Advertised permissions were incorrect for the {allowed} profile.");
            if (!profile.CanTuneFrequency) Denied(() => rig.FreqA = 14_150_000);
            if (!profile.CanChangeMode) Denied(() => rig.Mode = OmniRigRigParam.CwUpper);
            if (!profile.CanChangeRouting) Denied(() => rig.Split = OmniRigRigParam.SplitOn);
            if (!profile.CanControlPtt) Denied(() => rig.Tx = OmniRigRigParam.Tx);
            Denied(() => rig.SetSimplexMode(14_150_000));
            Denied(() => rig.SetSplitMode(14_150_000, 7_200_000));
            Denied(() => rig.SendCustomCommand("TX1;", 0, ""));
            rig.Tx = OmniRigRigParam.Rx;
        }
        Assert(port.Writes.Length == before, "A denied selective-profile operation generated a CAT write.");
        arbiter.ArbitrationEnabled = false;
        Assert(rig.IsParamWriteable(OmniRigRigParam.Tx) && rig.IsParamWriteable(OmniRigRigParam.FreqA),
            "Compatibility mode did not restore its existing writable capabilities.");
        rig.FreqA = 14_150_000;
        Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FA014150000;" }),
            "The unknown profile changed Compatibility-mode behavior.");
        Console.WriteLine("OmniRig unknown-client permissions and Compatibility checks passed.");
    }
    finally
    {
        radio.Dispose();
        if (cat.IsPortOpen) cat.Disconnect("OmniRig unknown-client simulator test");
    }
    return;
}

if (args.Contains("--omnirig-caller-arbitration-only"))
{
    var arbiter = new RadioCommandArbiter { ArbitrationEnabled = true };
    var sharedParent = new OmniRigClientSession();
    var first = new RadioCommandClient("OmniRig", Guid.NewGuid(), "client one", 80);
    var second = new RadioCommandClient("OmniRig", Guid.NewGuid(), "client two", 20);
    Assert(arbiter.TryReserveFrequency(0, 14_100_000, null, "Rig1",
        out var firstTicket, out _, client: first),
        "The first process could not reserve the frequency.");
    Assert(!arbiter.TryReserveFrequency(0, 14_110_000, null, "Rig1",
        out _, out _, client: second),
        "A different process using the same parent bypassed the reservation.");
    Assert(arbiter.TryReserveFrequency(0, 14_120_000, null, "Rig2",
        out var movedTicket, out _, client: first)
        && !arbiter.IsCurrent(firstTicket!, out _),
        "The same process could not replace its reservation using the other rig.");
    arbiter.ReleaseClientReservations(first.Id);
    Assert(!arbiter.IsCurrent(movedTicket!, out _), "The exited caller's queued reservation remained active.");
    using var runningLifetime = new CancellationTokenSource();
    var runningCaller = second with { Lifetime = runningLifetime.Token };
    Assert(arbiter.TryReserveFrequency(0, 14_110_000, null, "Rig1",
        out var secondTicket, out _, client: runningCaller),
        "Releasing one caller did not free its queued reservation.");
    Assert(arbiter.TryStart(secondTicket!, out _), "The second caller could not start.");
    runningLifetime.Cancel();
    Assert(!arbiter.IsCurrent(secondTicket!, out _), "A running reservation was reported as queued.");
    arbiter.ReleaseClientReservations(second.Id);
    Assert(!arbiter.TryReserveFrequency(0, 14_130_000, null, "Rig1",
        out _, out _, client: first),
        "A running command was incorrectly removed during caller cleanup.");
    arbiter.Complete(secondTicket!, true);
    Assert(arbiter.TryReserveFrequency(0, 14_130_000, null, "Rig1",
        out var finalTicket, out _, client: first),
        "The terminated caller retained a completed reservation.");
    arbiter.Complete(finalTicket!, false);
    using var lifetime = new CancellationTokenSource();
    var exited = new RadioCommandClient("OmniRig", Guid.NewGuid(), "exiting client", 50, lifetime.Token);
    Assert(arbiter.TryReserveFrequency(0, 14_135_000, null, "Rig1",
        out var exitingTicket, out _, client: exited),
        "A live process could not reserve a resource.");
    lifetime.Cancel();
    Assert(!arbiter.TryStart(exitingTicket!, out _)
        && !arbiter.TryReserveFrequency(0, 14_135_000, null, "Rig1",
            out _, out _, client: exited),
        "A terminated caller could reserve or start a queued command.");

    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    using var connection = new CancellationTokenSource();
    cat.Connect("COM1", 4800);
    var scheduler = new CatOperationScheduler(gate, diagnostics, (_, _) => { });
    var commands = new RadioCommandService(scheduler, arbiter, () => true, diagnostics) { Connection = connection };
    var snapshot = new OmniRigRadioSnapshot(OmniRigRigStatus.Online, true, 14_000_000, 7_000_000,
        false, OmniRigRigParam.VfoA, OmniRigRigParam.SsbUpper, false, "Online", "FTX-1", IsTransmitStateKnown: true);
    var lower = new OmniRigRadioBridge(commands, cat, () => snapshot, session: sharedParent, caller: second);
    var higher = new OmniRigRadioBridge(commands, cat, () => snapshot, session: sharedParent, caller: first);
    var port = SerialPort.Last;
    await gate.WaitAsync();
    try
    {
        var lowCommand = Task.Run(() => lower.SetFrequency(OmniRigCommandSource.Rig1, 0, 14_140_000));
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
            "The lower-priority caller did not enter the scheduler.");
        var highCommand = Task.Run(() => higher.SetFrequency(OmniRigCommandSource.Rig1, 0, 14_150_000));
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 2, TimeSpan.FromSeconds(5)),
            "The higher-priority caller did not enter the scheduler.");
        gate.Release();
        Assert(!await lowCommand && await highCommand && port.Writes.SequenceEqual(new[] { "FA014150000;" }),
            "Caller context was not preserved through the CAT scheduler.");
    }
    finally { if (gate.CurrentCount == 0) gate.Release(); }
    Assert(diagnostics.GetRecentEvents().Any(item => item.Source is string source
        && source.Contains(first.Id.ToString("N"), StringComparison.Ordinal)),
        "The caller identity was absent from scheduler diagnostics.");
    Console.WriteLine("OmniRig per-caller resource arbitration checks passed.");
    return;
}

if (args.Contains("--omnirig-session-arbitration-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    var arbiter = new RadioCommandArbiter { ArbitrationEnabled = true };
    var state = new RadioTuningState();
    var enabled = true;
    var radio = new RadioSession(state, cat, gate, (_, _) => { }, arbiter, () => enabled);
    radio.Begin();
    try
    {
        cat.Connect("COM1", 4800);
        var port = SerialPort.Last;
        radio.SetConnected(true);
        await port.Inject("RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;");
        var first = radio.CreateOmniRigServer(arbiter, OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
        var second = radio.CreateOmniRigServer(arbiter, OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
        Assert(first.Session.Id != Guid.Empty && second.Session.Id != Guid.Empty && first.Session.Id != second.Session.Id,
            "Separate parents did not receive distinct session identities.");
        var bridgeField = typeof(OmniRigComRig).GetField("_bridge",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var firstBridge = (IOmniRigRadioBridge)bridgeField.GetValue(first.Rig1)!;
        Assert(ReferenceEquals(firstBridge, bridgeField.GetValue(first.Rig2)),
            "Both rigs of one parent do not share its session bridge.");
        Assert(radio.GetOmniRigSessions().Contains(first.Session.Id)
            && radio.TrySetOmniRigSessionPriority(second.Session.Id, 60),
            "The active parent was not available for session-priority configuration.");
        Assert(first.Session.Priority is null && second.Session.Priority == 60,
            "A session priority changed a different parent.");
        static bool SetFrequency(IRigX rig, int frequency)
        {
            try { rig.FreqA = frequency; return true; }
            catch (COMException) { return false; }
        }
        enabled = false;
        var noArbitrationWrites = port.Writes.Length;
        Assert(!SetFrequency(first.Rig1, 14_140_000)
            && !radio.Commands.TryReserveFrequency(0, 14_140_000, null, "Rig1", out _, out _,
                client: new RadioCommandClient("OmniRig", first.Session.Id, "COM session", first.Session.Priority))
            && port.Writes.Length == noArbitrationWrites,
            "An enhanced COM command bypassed inactive arbitration.");
        enabled = true;
        var foreignArbiter = new RadioCommandArbiter
            { ArbitrationEnabled = true };
        var foreign = radio.CreateOmniRigServer(foreignArbiter, OmniRigRigProfile.FullTransceiver,
            OmniRigRigProfile.FullTransceiver);
        Assert(!radio.TrySetOmniRigSessionPriority(foreign.Session.Id, 90)
            && !SetFrequency(foreign.Rig1, 14_140_000) && port.Writes.Length == noArbitrationWrites,
            "A parent with a different arbiter bypassed arbitration or changed its session priority.");
        arbiter.ArbitrationEnabled = false;
        Assert(SetFrequency(first.Rig1, 14_130_000) && port.Writes.Length > noArbitrationWrites,
            "Disabling arbitration changed compatibility-mode writes.");
        arbiter.ArbitrationEnabled = true;
        await gate.WaitAsync();
        var before = port.Writes.Length;
        try
        {
            var lower = Task.Run(() => SetFrequency(first.Rig1, 14_150_000));
            Assert(SpinWait.SpinUntil(() => radio.Scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
                "The first session did not queue its command.");
            var higher = Task.Run(() => SetFrequency(second.Rig1, 14_160_000));
            Assert(SpinWait.SpinUntil(() => radio.Scheduler.WaiterCount == 2, TimeSpan.FromSeconds(5)),
                "The higher priority session did not queue its command.");
            Assert(!await Task.Run(() => SetFrequency(first.Rig1, 14_170_000)),
                "A lower-priority session preempted the other parent of the same rig.");
            gate.Release();
            Assert(!await lower && await higher
                && port.Writes.Skip(before).SequenceEqual(new[] { "FA014160000;" }),
                "The higher-priority parent did not exclusively control the VFO.");
        }
        finally { if (gate.CurrentCount == 0) gate.Release(); }
        Assert(diagnostics.GetRecentEvents().Any(item => item.Source is string source
            && source.Contains(second.Session.Id.ToString("N"), StringComparison.Ordinal)),
            "The session identity was missing from command diagnostics.");
        Assert(radio.TrySetOmniRigSessionPriority(second.Session.Id, null), "Could not clear the session priority.");
        var third = radio.CreateOmniRigServer(arbiter, OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
        Assert(second.Session.Priority is null && third.Session.Priority is null && third.Session.Id != second.Session.Id,
            "A session policy persisted into a different parent.");
        var abandoned = CreateSessionPolicyProbe(radio, arbiter);
        for (var i = 0; i < 5 && abandoned.Session.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        Assert(!abandoned.Session.IsAlive && !radio.GetOmniRigSessions().Contains(abandoned.Id)
            && !radio.TrySetOmniRigSessionPriority(abandoned.Id, 50),
            "The session priority policy retained an abandoned parent session.");
        Console.WriteLine("OmniRig session identity and priority arbitration checks passed.");
    }
    finally
    {
        radio.Cancel();
        radio.End();
        radio.SetConnected(false);
    }
    return;
}

if (args.Contains("--mode-swap-arbitration-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    using var connection = new CancellationTokenSource();
    cat.Connect("COM1", 4800);
    var arbiter = new RadioCommandArbiter { ArbitrationEnabled = true };
    var scheduler = new CatOperationScheduler(gate, diagnostics, (_, _) => { });
    var commands = new RadioCommandService(scheduler, arbiter, () => true, diagnostics) { Connection = connection };
    var snapshot = new OmniRigRadioSnapshot(OmniRigRigStatus.Online, true, 14_000_000, 7_000_000,
        false, OmniRigRigParam.VfoA, OmniRigRigParam.SsbUpper, false, "Online", "FTX-1", IsTransmitStateKnown: true);
    var bridge = new OmniRigRadioBridge(commands, cat, () => snapshot);
    var port = SerialPort.Last;
    await gate.WaitAsync();
    var before = port.Writes.Length;
    var mode = Task.Run(() => bridge.SetMode(OmniRigCommandSource.Rig2, 0, OmniRigRigParam.CwUpper, snapshot));
    try
    {
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)), "Mode was not queued.");
        Assert(commands.TryReserveFrequency(0, 14_200_000, '2', "Gui", out var pin, out _),
            "Frequency plus mode could not preempt the mode request.");
        commands.CompleteFrequency(pin, false);
    }
    finally { gate.Release(); }
    Assert(!await mode && port.Writes.Length == before, "Preempted mode reached CAT.");

    arbiter.ArbitrationEnabled = false;
    arbiter.ArbitrationEnabled = true;
    Assert(commands.TryReserveFrequency(0, 14_200_000, null, "Gui", out var frequency, out _),
        "Could not reserve frequency-only target.");
    Assert(bridge.SetMode(OmniRigCommandSource.Rig2, 0, OmniRigRigParam.CwUpper, snapshot),
        "Frequency and mode resources collided.");
    Assert(commands.IsFrequencyCurrent(frequency), "Mode preempted an independent frequency-only request.");
    commands.CompleteFrequency(frequency, false);

    arbiter.ArbitrationEnabled = false;
    arbiter.ArbitrationEnabled = true;
    Assert(commands.TryReserveSwap("LocalApi", out var swap, out _), "Could not reserve swap resources.");
    Assert(commands.TryReserveFrequency(1, 7_200_000, '2', "Gui", out var higher, out _),
        "Pin could not preempt a queued swap.");
    Assert(!commands.IsFrequencyCurrent(swap), "Partially preempted swap remained current.");
    Assert(commands.TryReserveRouting("Rig2", "split", out var routing, out _),
        "Preempted swap left routing reserved.");
    Assert(commands.TryReserveFrequency(0, 14_300_000, '3', "Rig2", out var other, out _),
        "Preempted swap left VFO resources reserved.");
    commands.CompleteFrequency(higher, false);
    commands.CompleteFrequency(routing, false);
    commands.CompleteFrequency(other, false);

    arbiter.ArbitrationEnabled = false;
    arbiter.ArbitrationEnabled = true;
    Assert(commands.TryReserveSwap("LocalApi", out swap, out _), "Could not reserve running swap.");
    Assert(await commands.RunAsync(() => Task.FromResult(cat.RunSynchronized(() =>
        commands.TryStartFrequency(swap))), CancellationToken.None,
        () => commands.IsFrequencyCurrent(swap), "LocalApi.Swap"), "Could not start swap atomically.");
    await Task.Delay(900);
    foreach (var vfo in new[] { 0, 1 })
        Assert(!commands.TryReserveFrequency(vfo, 7_100_000, '2', "Gui", out _, out _)
            && !commands.TryReserveMode(vfo, '2', "Gui", out _), "Running swap lost VFO resources.");
    Assert(!commands.TryReserveRouting("Gui", "split", out _, out _), "Running swap lost routing.");
    commands.CompleteFrequency(swap, false);
    Assert(commands.TryReserveSwap("LocalApi", out var fresh, out _), "Completed swap left resources reserved.");
    commands.CompleteFrequency(fresh, false);
    Console.WriteLine("Typed VFO mode and swap arbitration CAT checks passed.");
    return;
}

if (args.Contains("--routing-arbitration-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    cat.Connect("COM1", 4800);
    var port = SerialPort.Last;
    var arbiter = new RadioCommandArbiter { ArbitrationEnabled = true };
    var radioState = new RadioTuningState();
    var session = new RadioSession(radioState, cat, gate, (_, _) => { }, arbiter, () => true);
    session.Begin();
    var commands = session.Commands;
    var snapshot = new OmniRigRadioSnapshot(OmniRigRigStatus.Online, true, 14_000_000, 7_000_000,
        false, OmniRigRigParam.VfoA, OmniRigRigParam.SsbUpper, false, "Online", "FTX-1",
        IsTransmitStateKnown: true);
    var bridge = new OmniRigRadioBridge(commands, cat, () => Volatile.Read(ref snapshot));
    var split = false;
    port.AfterWrite = frame =>
    {
        if (frame == "ST1;") split = true;
        if (frame == "ST0;") split = false;
        if (frame == "ST;") _ = port.Inject(split ? "ST1;" : "ST0;");
    };
    void Reset()
    {
        arbiter.ArbitrationEnabled = false;
        arbiter.ArbitrationEnabled = true;
    }
    bool Local(out RadioCommandArbiter.FrequencyReservation? ticket) =>
        commands.TryReserveRouting("LocalApi", "toggle-split", out ticket, out _);
    void WaitQueued() => Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount > 0,
        TimeSpan.FromSeconds(5)), "Routing request did not reach the CAT gate.");
    try
    {
        await gate.WaitAsync();
        var before = port.Writes.Length;
        var sequence = Task.Run(() => bridge.SetSplitMode(OmniRigCommandSource.Rig2, snapshot,
            1, 7_100_000, 0, 14_200_000));
        try
        {
            WaitQueued();
            Assert(Local(out var local), "LocalApi could not preempt queued split routing.");
            Assert(commands.TryReserveFrequency(0, 14_300_000, null, "Rig2", out var a, out _),
                "Preempting routing left VFO A reserved.");
            Assert(commands.TryReserveFrequency(1, 7_300_000, null, "Rig2", out var b, out _),
                "Preempting routing left VFO B reserved.");
            commands.CompleteFrequency(a, false);
            commands.CompleteFrequency(b, false);
            commands.CompleteFrequency(local, false);
        }
        finally { gate.Release(); }
        Assert(!await sequence && port.Writes.Length == before, "Preempted split reached CAT.");

        Reset();
        Assert(Local(out var blocker), "Could not reserve LocalApi routing.");
        before = port.Writes.Length;
        Assert(!bridge.SetSplit(OmniRigCommandSource.Rig2, true, snapshot)
            && !bridge.SetTransmitVfo(OmniRigCommandSource.Rig2, 1, snapshot)
            && !bridge.SetMode(OmniRigCommandSource.Rig2, 0, OmniRigRigParam.CwUpper, snapshot)
            && !bridge.SetFrequency(OmniRigCommandSource.Rig2, 0, 14_250_000, snapshot, true)
            && port.Writes.Length == before, "A routing-dependent bridge command bypassed LocalApi.");
        Assert(bridge.SetFrequency(OmniRigCommandSource.Rig2, 0, 14_260_000, snapshot)
            && port.Writes.Skip(before).SequenceEqual(new[] { "FA014260000;" }),
            "An explicit-VFO frequency incorrectly depended on routing.");
        commands.CompleteFrequency(blocker, false);

        foreach (var txState in new bool?[] { null, true })
        {
            Reset();
            await gate.WaitAsync();
            before = port.Writes.Length;
            var pending = Task.Run(() => bridge.SetSplit(OmniRigCommandSource.Rig2, true, snapshot));
            try
            {
                WaitQueued();
                Volatile.Write(ref snapshot, snapshot with
                {
                    IsTransmitStateKnown = txState.HasValue,
                    IsTransmitting = txState.GetValueOrDefault(),
                    TransmitRevision = snapshot.TransmitRevision + 1
                });
            }
            finally { gate.Release(); }
            Assert(!await pending && port.Writes.Length == before, "Unsafe or unknown TX reached CAT.");
            Volatile.Write(ref snapshot, snapshot with { IsTransmitStateKnown = true, IsTransmitting = false });
        }

        Reset();
        using (var entered = new ManualResetEventSlim())
        using (var release = new ManualResetEventSlim())
        {
            var held = Task.Run(() => cat.RunSynchronized(() =>
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Transport was not released.");
                return true;
            }));
            Assert(entered.Wait(TimeSpan.FromSeconds(5)), "Transport was not held.");
            before = port.Writes.Length;
            var pending = Task.Run(() => bridge.SetMode(OmniRigCommandSource.Rig2, 0,
                OmniRigRigParam.CwUpper, snapshot));
            try
            {
                Assert(SpinWait.SpinUntil(() => gate.CurrentCount == 0, TimeSpan.FromSeconds(5)),
                    "Mode request did not reach the transport lock.");
                Volatile.Write(ref snapshot, snapshot with { TransmitRevision = snapshot.TransmitRevision + 2 });
            }
            finally { release.Set(); }
            Assert(await held && !await pending && port.Writes.Length == before,
                "A TX transition while waiting for transport reached CAT.");
        }

        Reset();
        await gate.WaitAsync();
        before = port.Writes.Length;
        var expired = Task.Run(() => bridge.SetSplit(OmniRigCommandSource.Rig2, true, snapshot));
        try { WaitQueued(); await Task.Delay(900); }
        finally { gate.Release(); }
        Assert(!await expired && port.Writes.Length == before, "An expired routing ticket reached CAT.");
        Assert(Local(out var afterExpiry), "An expired routing ticket remained reserved.");
        commands.CompleteFrequency(afterExpiry, false);

        Reset();
        await gate.WaitAsync();
        before = port.Writes.Length;
        var obsolete = Task.Run(() => bridge.SetSplit(OmniRigCommandSource.Rig2, true, snapshot));
        try { WaitQueued(); session.Cancel(); session.End(); session.Begin(); }
        finally { gate.Release(); }
        Assert(!await obsolete && port.Writes.Length == before, "A routing request survived reconnect.");
        Assert(Local(out var afterReconnect), "A routing request left a reservation after reconnect.");
        commands.CompleteFrequency(afterReconnect, false);

        Reset();
        session.SetConnected(true);
        var foreignSession = new object();
        radioState.BeginRadioConfirmations(foreignSession, false, 0, 14_000_000, 7_000_000, '2', '2');
        radioState.ConfirmSplitForConnection(foreignSession, false);
        var actualBridge = session.CreateOmniRigBridge();
        before = port.Writes.Length;
        Assert(!actualBridge.SetSplit(OmniRigCommandSource.Rig1, true, actualBridge.GetSnapshot())
            && port.Writes.Length == before,
            "Confirmed TX state from another session authorized a routing write.");
        Assert(diagnostics.GetRecentEvents().Any(e => e.Event == "omnirig.rejected"
            && e.Reason!.Contains("not confirmed for this connection")),
            "Cross-session transmit-state rejection was not diagnosed.");

        arbiter.ArbitrationEnabled = false;
        before = port.Writes.Length;
        Assert(bridge.SetSplit(OmniRigCommandSource.Rig2, true, snapshot)
            && port.Writes.Skip(before).SequenceEqual(new[] { "ST1;", "ST;" }),
            "Disabled arbitration changed the split CAT sequence.");
        Console.WriteLine("Routing arbitration CAT integration checks passed.");
    }
    finally { session.Cancel(); session.End(); }
    return;
}

if (args.Contains("--omnirig-sequence-arbitration-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    cat.Connect("COM1", 4800);
    var port = SerialPort.Last;
    var arbiter = new RadioCommandArbiter { ArbitrationEnabled = true };
    var session = new RadioSession(new RadioTuningState(), cat, gate, (_, _) => { }, arbiter, () => true);
    session.Begin();
    var commands = session.Commands;
    var snapshot = new OmniRigRadioSnapshot(OmniRigRigStatus.Online, true, 14_000_000, 7_000_000,
        false, OmniRigRigParam.VfoA, OmniRigRigParam.SsbUpper, false, "Online", "FTX-1",
        IsTransmitStateKnown: true);
    var bridge = new OmniRigRadioBridge(commands, cat, () => Volatile.Read(ref snapshot));
    var split = false;
    port.AfterWrite = frame =>
    {
        if (frame == "ST1;") split = true;
        if (frame == "ST0;") split = false;
        if (frame == "ST;") _ = port.Inject(split ? "ST1;" : "ST0;");
    };
    void Reset()
    {
        arbiter.ArbitrationEnabled = false;
        arbiter.ArbitrationEnabled = true;
    }
    bool Reserve(int vfo, string source, out RadioCommandArbiter.FrequencyReservation? ticket) =>
        commands.TryReserveFrequency(vfo, vfo == 0 ? 14_300_000 : 7_300_000, null, source, out ticket, out _);
    Task<bool> Split(OmniRigCommandSource source) => Task.Run(() =>
        bridge.SetSplitMode(source, snapshot, 1, 7_100_000, 0, 14_200_000));
    Task<bool> Simplex(OmniRigCommandSource source) => Task.Run(() =>
        bridge.SetSimplexMode(source, snapshot, 0, 14_200_000));
    void WaitQueued() => Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount > 0,
        TimeSpan.FromSeconds(5)), "Sequence did not reach the CAT gate.");
    void AssertFree()
    {
        Assert(Reserve(0, "Rig2", out var a), "VFO A remained reserved.");
        Assert(Reserve(1, "Rig2", out var b), "VFO B remained reserved.");
        commands.CompleteFrequency(a, false);
        commands.CompleteFrequency(b, false);
    }

    try
    {
        Assert(Reserve(1, "Rig2", out var low), "Could not reserve the first test VFO.");
        Assert(Reserve(0, "Gui", out var high), "Could not reserve the second test VFO.");
        var before = port.Writes.Length;
        Assert(!await Split(OmniRigCommandSource.Rig1)
            && commands.IsFrequencyCurrent(low) && commands.IsFrequencyCurrent(high)
            && port.Writes.Length == before,
            "A rejected split partially preempted existing reservations or wrote CAT.");
        commands.CompleteFrequency(low, false);
        commands.CompleteFrequency(high, false);

        foreach (var preemptedVfo in new[] { 0, 1 })
        {
            Reset();
            await gate.WaitAsync();
            before = port.Writes.Length;
            var queued = Split(OmniRigCommandSource.Rig2);
            try
            {
                WaitQueued();
                Assert(!await Split(OmniRigCommandSource.Rig2), "Duplicate queued split was accepted.");
                Assert(Reserve(preemptedVfo, "Gui", out var winner), "Could not preempt split.");
                Assert(Reserve(1 - preemptedVfo, "Rig2", out var other),
                    "Partial preemption left the other VFO reserved.");
                commands.CompleteFrequency(winner, false);
                commands.CompleteFrequency(other, false);
            }
            finally { gate.Release(); }
            Assert(!await queued && port.Writes.Length == before, "Preempted split reached CAT.");
            AssertFree();
        }

        Reset();
        using (var transportEntered = new ManualResetEventSlim())
        using (var releaseTransport = new ManualResetEventSlim())
        {
            var transport = Task.Run(() => cat.RunSynchronized(() =>
            {
                transportEntered.Set();
                if (!releaseTransport.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Transport was not released.");
                return true;
            }));
            Assert(transportEntered.Wait(TimeSpan.FromSeconds(5)), "Transport was not held.");
            before = port.Writes.Length;
            var waitingTransport = Split(OmniRigCommandSource.Rig2);
            try
            {
                Assert(SpinWait.SpinUntil(() => gate.CurrentCount == 0, TimeSpan.FromSeconds(5)),
                    "Split did not acquire the CAT gate.");
                Assert(Reserve(1, "Gui", out var winner), "Split could not be preempted while waiting for transport.");
                commands.CompleteFrequency(winner, false);
            }
            finally { releaseTransport.Set(); }
            Assert(await transport && !await waitingTransport && port.Writes.Length == before,
                "A split preempted at the transport lock reached CAT.");
            AssertFree();
        }

        Reset();
        await gate.WaitAsync();
        before = port.Writes.Length;
        var expired = Split(OmniRigCommandSource.Rig2);
        try { WaitQueued(); await Task.Delay(900); }
        finally { gate.Release(); }
        Assert(!await expired && port.Writes.Length == before, "Expired split reached CAT.");
        AssertFree();

        Reset();
        await gate.WaitAsync();
        before = port.Writes.Length;
        var oldMode = Split(OmniRigCommandSource.Rig2);
        try { WaitQueued(); Reset(); }
        finally { gate.Release(); }
        Assert(!await oldMode && port.Writes.Length == before, "Split survived mode change.");
        AssertFree();

        await gate.WaitAsync();
        before = port.Writes.Length;
        var oldConnection = Split(OmniRigCommandSource.Rig2);
        RadioCommandArbiter.FrequencyReservation? newA = null;
        RadioCommandArbiter.FrequencyReservation? newB = null;
        try
        {
            WaitQueued();
            session.Cancel();
            session.End();
            session.Begin();
            Assert(Reserve(0, "Gui", out newA) && Reserve(1, "Gui", out newB),
                "Could not reserve both VFOs after reconnect.");
        }
        finally { gate.Release(); }
        Assert(!await oldConnection && port.Writes.Length == before, "Split survived reconnect.");
        Assert(commands.IsFrequencyCurrent(newA) && commands.IsFrequencyCurrent(newB),
            "Cleanup of the old split removed a new session's reservation.");
        commands.CompleteFrequency(newA, false);
        commands.CompleteFrequency(newB, false);
        AssertFree();

        Reset();
        await gate.WaitAsync();
        before = port.Writes.Length;
        var simplex = Simplex(OmniRigCommandSource.Rig2);
        try
        {
            WaitQueued();
            Assert(Reserve(1, "Gui", out var independent), "Simplex reserved the unrelated VFO.");
            Assert(Reserve(0, "Gui", out var winner), "Simplex could not be preempted.");
            commands.CompleteFrequency(independent, false);
            commands.CompleteFrequency(winner, false);
        }
        finally { gate.Release(); }
        Assert(!await simplex && port.Writes.Length == before, "Preempted simplex reached CAT.");
        AssertFree();

        Reset();
        before = port.Writes.Length;
        Assert(await Simplex(OmniRigCommandSource.Rig1)
            && port.Writes.Skip(before).SequenceEqual(new[] { "ST0;", "ST;", "FA014200000;" }),
            "Simplex did not complete its serialized CAT sequence.");

        Reset();
        before = port.Writes.Length;
        Assert(await Split(OmniRigCommandSource.Rig1)
            && port.Writes.Skip(before).SequenceEqual(
                new[] { "FB007100000;", "FA014200000;", "ST1;", "ST;" }),
            "Split did not complete its serialized CAT sequence.");
        Assert(!Reserve(0, "Rig2", out _) && !Reserve(1, "Rig2", out _),
            "Completed split did not retain both priority leases.");
        Assert(Reserve(0, "Gui", out var leaseWinner), "Could not replace the completed split lease.");
        Assert(Reserve(1, "Rig2", out var releasedLease), "Replacing one VFO orphaned the other split lease.");
        commands.CompleteFrequency(leaseWinner, false);
        commands.CompleteFrequency(releasedLease, false);

        Reset();
        before = port.Writes.Length;
        port.AfterWrite = frame =>
        {
            if (frame == "FB007100000;")
                Volatile.Write(ref snapshot, snapshot with { IsTransmitting = true });
        };
        Assert(!await Split(OmniRigCommandSource.Rig2)
            && port.Writes.Skip(before).SequenceEqual(new[] { "FB007100000;" }),
            "Split ignored an observed TX transition.");
        Volatile.Write(ref snapshot, snapshot with { IsTransmitting = false });
        AssertFree();

        Reset();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        port.AfterWrite = frame =>
        {
            if (frame == "FB007100000;")
            {
                entered.Set();
                if (!release.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Split was not released.");
            }
            if (frame == "ST1;") split = true;
            if (frame == "ST;") _ = port.Inject(split ? "ST1;" : "ST0;");
        };
        before = port.Writes.Length;
        var slow = Split(OmniRigCommandSource.Rig2);
        try
        {
            Assert(entered.Wait(TimeSpan.FromSeconds(5)), "Split did not begin.");
            await Task.Delay(900);
            Assert(!Reserve(0, "Gui", out _) && !Reserve(1, "Gui", out _),
                "A running split lost protection of either VFO.");
            Reset();
            Assert(!Reserve(0, "Gui", out _) && !Reserve(1, "Gui", out _),
                "A mode change released a running split.");
        }
        finally { release.Set(); }
        Assert(await slow && port.Writes.Skip(before).SequenceEqual(
            new[] { "FB007100000;", "FA014200000;", "ST1;", "ST;" }),
            "Slow split was preempted or interleaved.");
        AssertFree();
        Assert(diagnostics.GetRecentEvents().Any(e => e.Event == "arbitration.rejected"
            && e.Reason!.Contains("conflict with running")), "Running conflict was not diagnosed.");

        Reset();
        using var reconnectEntered = new ManualResetEventSlim();
        using var reconnectRelease = new ManualResetEventSlim();
        port.AfterWrite = frame =>
        {
            if (frame == "FB007100000;")
            {
                reconnectEntered.Set();
                if (!reconnectRelease.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Split was not released.");
            }
        };
        before = port.Writes.Length;
        var reconnecting = Split(OmniRigCommandSource.Rig2);
        try
        {
            Assert(reconnectEntered.Wait(TimeSpan.FromSeconds(5)), "Split did not start before reconnect.");
            session.Cancel();
            session.End();
            session.Begin();
            Volatile.Write(ref snapshot, snapshot with { TransmitRevision = snapshot.TransmitRevision + 1 });
            Assert(!Reserve(0, "Gui", out _) && !Reserve(1, "Gui", out _),
                "Reconnect released resources of an executing split.");
        }
        finally { reconnectRelease.Set(); }
        Assert(!await reconnecting && port.Writes.Skip(before).SequenceEqual(new[] { "FB007100000;" }),
            "Split continued after a transmit revision change during reconnect.");
        AssertFree();
        Console.WriteLine("OmniRig sequence frequency arbitration checks passed.");
    }
    finally
    {
        session.Cancel();
        session.End();
    }
    return;
}

if (args.Contains("--frequency-arbitration-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    using var cancellation = new CancellationTokenSource();
    cat.Connect("COM1", 4800);
    var port = SerialPort.Last;
    var arbiter = new RadioCommandArbiter { ArbitrationEnabled = true };
    var enabled = true;
    var scheduler = new CatOperationScheduler(gate, diagnostics, (_, _) => { });
    var commands = new RadioCommandService(scheduler, arbiter, () => enabled, diagnostics) { Connection = cancellation };
    var reflectedService = (RadioCommandService)Activator.CreateInstance(typeof(RadioCommandService),
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic, null,
        new object[] { scheduler }, null)!;
    reflectedService.Connection = cancellation;
    Assert(await reflectedService.RunAsync(() => Task.FromResult(42), CancellationToken.None, null, "reflection") == 42,
        "The one-argument reflection constructor did not produce a working command service.");
    var snapshot = new OmniRigRadioSnapshot(OmniRigRigStatus.Online, true, 14_000_000, 7_000_000,
        false, OmniRigRigParam.VfoA, OmniRigRigParam.SsbUpper, false, "Online", "FTX-1",
        IsTransmitStateKnown: true);
    var bridge = new OmniRigRadioBridge(commands, cat, () => snapshot);

    Task<bool> Local(string source, int vfo, int frequency, char? mode = null)
    {
        if (!commands.TryReserveFrequency(vfo, frequency, mode, source, out var ticket, out _))
            return Task.FromResult(false);
        return Run();
        async Task<bool> Run()
        {
            var success = false;
            try
            {
                success = await commands.RunAsync(() => Task.FromResult(cat.RunSynchronized(() =>
                {
                    if (!commands.IsFrequencyCurrent(ticket)) return false;
                    if (!commands.TryStartFrequency(ticket)) return false;
                    if (mode is char code) cat.SetFrequencyAndMode(vfo, frequency, code);
                    else cat.SetFrequencyNoReadback(vfo, frequency);
                    return true;
                })), CancellationToken.None, () => commands.IsFrequencyCurrent(ticket), source);
                return success;
            }
            catch (OperationCanceledException) { return false; }
            finally { commands.CompleteFrequency(ticket, success); }
        }
    }

    await gate.WaitAsync();
    var before = port.Writes.Length;
    var rig2 = Task.Run(() => bridge.SetFrequency(OmniRigCommandSource.Rig2, 0, 14_100_000));
    try
    {
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)), "RIG2 was not queued.");
        var gui = Local("Gui", 0, 14_200_000);
        Assert(!await Local("SsbDetector", 0, 14_300_000), "Detector preempted the GUI.");
        Assert(!await Local("Gui", 0, 14_200_000), "Duplicate GUI request was not suppressed.");
        var rig1 = Task.Run(() => bridge.SetFrequency(OmniRigCommandSource.Rig1, 1, 7_100_000));
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 3, TimeSpan.FromSeconds(5)), "Independent VFO was not queued.");
        gate.Release();
        Assert(!await rig2 && await gui && await rig1, "Priority or independent VFO arbitration failed.");
        Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FA014200000;", "FB007100000;" }),
            "A preempted command reached CAT or independent VFO writes were lost.");
    }
    finally { if (gate.CurrentCount == 0) gate.Release(); }

    await Task.Delay(800);
    await gate.WaitAsync();
    before = port.Writes.Length;
    var earlierRig2 = Task.Run(() => bridge.SetFrequency(OmniRigCommandSource.Rig2, 0, 14_150_000));
    try
    {
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)), "RIG2 was not queued.");
        var higherRig1 = Task.Run(() => bridge.SetFrequency(OmniRigCommandSource.Rig1, 0, 14_160_000));
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 2, TimeSpan.FromSeconds(5)), "RIG1 was not queued.");
        Assert(!await Task.Run(() => bridge.SetFrequency(OmniRigCommandSource.Rig2, 0, 14_170_000)),
            "RIG2 preempted RIG1.");
        gate.Release();
        Assert(!await earlierRig2 && await higherRig1
            && port.Writes.Skip(before).SequenceEqual(new[] { "FA014160000;" }),
            "RIG1 did not preempt the stale RIG2 request.");
    }
    finally { if (gate.CurrentCount == 0) gate.Release(); }

    await Task.Delay(800);
    arbiter.SetDefaultPriorities(5, 70);
    await gate.WaitAsync();
    before = port.Writes.Length;
    var lowerRig1 = Task.Run(() => bridge.SetFrequency(OmniRigCommandSource.Rig1, 0, 14_180_000));
    try
    {
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)), "RIG1 was not queued.");
        var higherRig2 = Task.Run(() => bridge.SetFrequency(OmniRigCommandSource.Rig2, 0, 14_190_000));
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 2, TimeSpan.FromSeconds(5)), "RIG2 was not queued.");
        gate.Release();
        Assert(!await lowerRig1 && await higherRig2
            && port.Writes.Skip(before).SequenceEqual(new[] { "FA014190000;" }),
            "Configured RIG2 priority did not preempt RIG1.");
    }
    finally { if (gate.CurrentCount == 0) gate.Release(); }
    Assert(commands.TryReserveFrequency(0, 14_195_000, null, "Rig2", out var previousPriority, out _),
        "Could not reserve a request before changing rig priorities.");
    arbiter.SetDefaultPriorities(30, 20);
    Assert(!commands.IsFrequencyCurrent(previousPriority),
        "A queued request survived a rig priority change.");

    await Task.Delay(800);
    using var transportEntered = new ManualResetEventSlim();
    using var releaseTransport = new ManualResetEventSlim();
    var transport = Task.Run(() => cat.RunSynchronized(() =>
    {
        transportEntered.Set();
        if (!releaseTransport.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Transport was not released.");
        return true;
    }));
    Assert(transportEntered.Wait(TimeSpan.FromSeconds(5)), "Transport was not held.");
    before = port.Writes.Length;
    var encoder = Local("Encoder", 0, 14_210_000);
    Task<bool>? preemptingGui = null;
    try
    {
        Assert(SpinWait.SpinUntil(() => gate.CurrentCount == 0, TimeSpan.FromSeconds(5)), "Encoder did not reach transport.");
        preemptingGui = Local("Gui", 0, 14_220_000);
    }
    finally { releaseTransport.Set(); }
    Assert(await transport && !await encoder && preemptingGui is not null && await preemptingGui
        && port.Writes.Skip(before).SequenceEqual(new[] { "FA014220000;" }),
        "A command preempted while waiting for transport reached CAT.");

    await Task.Delay(800);
    using var slowEntered = new ManualResetEventSlim();
    using var releaseSlow = new ManualResetEventSlim();
    port.AfterWrite = frame =>
    {
        if (frame == "FA014600000;")
        {
            slowEntered.Set();
            if (!releaseSlow.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Slow write was not released.");
        }
    };
    before = port.Writes.Length;
    var slow = Task.Run(() => Local("Rig2", 0, 14_600_000, '2'));
    try
    {
        Assert(slowEntered.Wait(TimeSpan.FromSeconds(5)), "Multi-step write did not start.");
        await Task.Delay(900);
        Assert(!await Local("Gui", 0, 14_610_000),
            "A higher-priority request preempted an expired running operation.");
        Assert(!await Local("Rig2", 0, 14_620_000), "A running operation was replaced by the same source.");
    }
    finally { releaseSlow.Set(); }
    Assert(await slow && port.Writes.Skip(before).SequenceEqual(new[] { "FA014600000;", "MD02;" }),
        "The running multi-step operation did not complete without interleaving.");
    port.AfterWrite = null;
    Assert(!await Local("SsbDetector", 0, 14_610_000),
        "The priority lease did not start at completion of the slow operation.");
    await Task.Delay(800);
    Assert(await Local("SsbDetector", 0, 14_610_000),
        "The completed priority lease did not expire.");

    await gate.WaitAsync();
    before = port.Writes.Length;
    var expired = Local("Encoder", 1, 7_200_000);
    try
    {
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)), "Encoder was not queued.");
        await Task.Delay(900);
    }
    finally { gate.Release(); }
    Assert(!await expired && port.Writes.Length == before, "Expired work reached CAT.");

    enabled = false;
    before = port.Writes.Length;
    Assert(await Local("Gui", 0, 14_400_000) && await Local("Gui", 0, 14_400_000)
        && port.Writes.Skip(before).SequenceEqual(new[] { "FA014400000;", "FA014400000;" }),
        "Disabled arbitration changed frequency behavior.");
    enabled = true;
    Assert(commands.TryReserveFrequency(0, 14_500_000, null, "Gui", out var obsolete, out _),
        "Could not reserve a request for invalidation.");
    enabled = false;
    commands.InvalidateFrequencyReservations();
    enabled = true;
    Assert(!commands.IsFrequencyCurrent(obsolete), "A ticket revived after arbitration was disabled and re-enabled.");
    Assert(commands.TryReserveFrequency(0, 14_500_000, null, "Gui", out var previousMode, out _),
        "Could not reserve a request before mode change.");
    arbiter.ArbitrationEnabled = false;
    arbiter.ArbitrationEnabled = true;
    Assert(!commands.IsFrequencyCurrent(previousMode), "A queued ticket revived after a mode change.");
    Assert(commands.TryReserveFrequency(0, 14_500_000, null, "Gui", out var previousSetting, out _),
        "Could not reserve a request before arbitration setting change.");
    arbiter.ArbitrationEnabled = false;
    arbiter.ArbitrationEnabled = true;
    Assert(!commands.IsFrequencyCurrent(previousSetting), "A queued ticket revived after the setting changed.");
    Assert(commands.TryReserveFrequency(0, 14_500_000, null, "Gui", out var runningMode, out _)
        && commands.TryStartFrequency(runningMode), "Could not start a request before mode change.");
    arbiter.ArbitrationEnabled = false;
    arbiter.ArbitrationEnabled = true;
    Assert(!commands.TryReserveFrequency(0, 14_510_000, null, "Gui", out _, out _),
        "A running ticket lost its conflict protection after a mode change.");
    commands.CompleteFrequency(runningMode, true);
    Assert(commands.TryReserveFrequency(0, 14_520_000, null, "Rig2", out var freshMode, out _),
        "A completed ticket from an old mode retained its priority lease.");
    commands.CompleteFrequency(freshMode, false);
    Assert(commands.TryReserveFrequency(0, 14_530_000, null, "Gui", out var completedMode, out _)
        && commands.TryStartFrequency(completedMode), "Could not complete a request before mode change.");
    commands.CompleteFrequency(completedMode, true);
    arbiter.ArbitrationEnabled = false;
    arbiter.ArbitrationEnabled = true;
    Assert(commands.TryReserveFrequency(0, 14_540_000, null, "Rig2", out var afterMode, out _),
        "A completed priority lease survived a mode change.");
    commands.CompleteFrequency(afterMode, false);
    var session = new RadioSession(new RadioTuningState(), cat, gate, (_, _) => { }, arbiter, () => enabled);
    session.Begin();
    Assert(session.Commands.TryReserveFrequency(0, 14_510_000, null, "Gui", out var previousConnection, out _),
        "Could not reserve a request before reconnect.");
    session.Cancel();
    session.End();
    session.Begin();
    Assert(!session.Commands.IsFrequencyCurrent(previousConnection), "A ticket revived after reconnect.");
    session.Cancel();
    session.End();
    var events = diagnostics.GetRecentEvents();
    Assert(events.Any(e => e.Event == "arbitration.rejected" && e.Reason!.Contains("conflict"))
        && events.Any(e => e.Event == "arbitration.rejected" && e.Reason == "duplicate target")
        && events.Any(e => e.Event == "arbitration.rejected" && e.Reason!.Contains("conflict with running"))
        && events.Any(e => e.Event == "arbitration.rejected" && e.Reason == "preempted or superseded")
        && events.Any(e => e.Event == "arbitration.rejected" && e.Reason == "expired"),
        "Arbitration rejection diagnostics were incomplete.");
    Console.WriteLine("Frequency arbitration CAT integration checks passed.");
    return;
}

if (args.Contains("--radio-status-events-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    using var slowStatusEntered = new ManualResetEventSlim();
    using var releaseSlowStatus = new ManualResetEventSlim();
    var state = new RadioTuningState();
    var session = new RadioSession(state, cat, gate, (_, _) => { });
    var server = session.CreateOmniRigServer(new RadioCommandArbiter(),
        OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.Disabled);
    var second = session.CreateOmniRigServer(new RadioCommandArbiter(),
        OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
    var slow = session.CreateOmniRigServer(new RadioCommandArbiter(),
        OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.Disabled);
    var eventId = typeof(IOmniRigXEvents).GUID;
    server.FindConnectionPoint(ref eventId, out IConnectionPoint point);
    second.FindConnectionPoint(ref eventId, out IConnectionPoint secondPoint);
    slow.FindConnectionPoint(ref eventId, out IConnectionPoint slowPoint);
    var statuses = new ConcurrentQueue<(int Rig, OmniRigRigStatus Status)>();
    var secondStatuses = new ConcurrentQueue<(int Rig, OmniRigRigStatus Status)>();
    var slowStatuses = new ConcurrentQueue<OmniRigRigStatus>();
    var sink = new CatEventSink((_, _) => throw new InvalidOperationException("Unexpected parameter event."),
        rig => statuses.Enqueue((rig, rig == 1 ? server.Rig1.Status : server.Rig2.Status)));
    var secondSink = new CatEventSink((_, _) => throw new InvalidOperationException("Unexpected parameter event."),
        rig => secondStatuses.Enqueue((rig, rig == 1 ? second.Rig1.Status : second.Rig2.Status)));
    var slowSink = new CatEventSink((_, _) => throw new InvalidOperationException("Unexpected parameter event."),
        _ =>
        {
            slowStatuses.Enqueue(slow.Rig1.Status);
            if (slowStatuses.Count == 1)
            {
                slowStatusEntered.Set();
                if (!releaseSlowStatus.Wait(TimeSpan.FromSeconds(10)))
                    throw new TimeoutException("Slow status sink was not released.");
            }
        });
    point.Advise(sink, out var cookie);
    secondPoint.Advise(secondSink, out var secondCookie);
    slowPoint.Advise(slowSink, out var slowCookie);
    try
    {
        session.SetConnected(true);
        session.SetConnected(false);
        await Task.Delay(100);
        Assert(statuses.IsEmpty && secondStatuses.IsEmpty,
            "A closed CAT port produced a fictitious online status event.");
        session.Begin();
        cat.Connect("COM1", 4800);
        session.SetConnected(true);
        Assert(SpinWait.SpinUntil(() => statuses.Count == 1 && secondStatuses.Count == 2, TimeSpan.FromSeconds(5)),
            "Connection did not produce status events for all enabled rigs.");
        Assert(slowStatusEntered.Wait(TimeSpan.FromSeconds(5)), "The slow status sink was not entered.");
        Assert(statuses.TryDequeue(out var first) && first == (1, OmniRigRigStatus.Online),
            "The enabled rig did not report the actual online status.");
        Assert(secondStatuses.All(item => item.Status == OmniRigRigStatus.Online)
            && secondStatuses.Select(item => item.Rig).OrderBy(rig => rig).SequenceEqual(new[] { 1, 2 }),
            "Both logical rigs did not report online.");
        while (secondStatuses.TryDequeue(out _)) { }
        session.SetConnected(true);
        await Task.Delay(100);
        Assert(statuses.IsEmpty && secondStatuses.IsEmpty, "Unchanged connection state produced a status event.");
        session.Cancel();
        session.End();
        cat.Disconnect("test disconnect");
        session.SetConnected(false);
        Assert(SpinWait.SpinUntil(() => statuses.Count == 1 && secondStatuses.Count == 2, TimeSpan.FromSeconds(5)),
            "Disconnection did not produce status events for all enabled rigs.");
        Assert(statuses.TryDequeue(out var disconnected) && disconnected == (1, OmniRigRigStatus.NotResponding),
            "The enabled rig did not report the actual disconnected status.");
        Assert(secondStatuses.All(item => item.Status == OmniRigRigStatus.NotResponding),
            "Both logical rigs did not report disconnection.");
        while (secondStatuses.TryDequeue(out _)) { }
        session.Begin();
        cat.Connect("COM1", 4800);
        session.SetConnected(true);
        Assert(SpinWait.SpinUntil(() => statuses.Count == 1 && secondStatuses.Count == 2, TimeSpan.FromSeconds(5)),
            "Reconnection did not produce status events.");
        Assert(statuses.TryDequeue(out var reconnected) && reconnected == (1, OmniRigRigStatus.Online),
            "The enabled rig did not report the actual reconnected status.");
        releaseSlowStatus.Set();
        Assert(SpinWait.SpinUntil(() => slowStatuses.Count == 2, TimeSpan.FromSeconds(5))
            && slowStatuses.All(status => status == OmniRigRigStatus.Online),
            "The slow sink received an obsolete status or missed the latest status.");
        slowPoint.Unadvise(slowCookie);
        slowCookie = 0;
        point.Unadvise(cookie);
        cookie = 0;
        session.Cancel();
        session.End();
        cat.Disconnect("test disconnect");
        session.SetConnected(false);
        await Task.Delay(100);
        Assert(statuses.IsEmpty, "Unadvised sink received a status event.");
    }
    finally
    {
        releaseSlowStatus.Set();
        if (cookie != 0) point.Unadvise(cookie);
        secondPoint.Unadvise(secondCookie);
        if (slowCookie != 0) slowPoint.Unadvise(slowCookie);
        session.Cancel();
        session.End();
    }
    Console.WriteLine("Radio status event checks passed.");
    return;
}

if (args.Contains("--radio-state-events-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    using var slowEntered = new ManualResetEventSlim();
    using var releaseSlow = new ManualResetEventSlim();
    using var replacementEntered = new ManualResetEventSlim();
    using var releaseReplacement = new ManualResetEventSlim();
    var state = new RadioTuningState();
    var session = new RadioSession(state, cat, gate, (_, _) => { });
    session.Begin();
    cat.Connect("COM1", 4800);
    var port = SerialPort.Last;
    state.IsConnected = true;
    await port.Inject("RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;");
    var slowServer = session.CreateOmniRigServer(new RadioCommandArbiter(),
        OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
    var fastServer = session.CreateOmniRigServer(new RadioCommandArbiter(),
        OmniRigRigProfile.MainReceiver, OmniRigRigProfile.SubReceiver);
    var fullServer = session.CreateOmniRigServer(new RadioCommandArbiter(),
        OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
    var replacementServer = session.CreateOmniRigServer(new RadioCommandArbiter(),
        OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver);
    var eventId = typeof(IOmniRigXEvents).GUID;
    slowServer.FindConnectionPoint(ref eventId, out IConnectionPoint slowPoint);
    fastServer.FindConnectionPoint(ref eventId, out IConnectionPoint fastPoint);
    fullServer.FindConnectionPoint(ref eventId, out IConnectionPoint fullPoint);
    replacementServer.FindConnectionPoint(ref eventId, out IConnectionPoint replacementPoint);
    var slowCalls = 0;
    var fastMasks = new int[2];
    var fullMasks = new int[2];
    var replacementCalls = 0;
    var slowSink = new CatEventSink((_, _) =>
    {
        Interlocked.Increment(ref slowCalls);
        slowEntered.Set();
        if (!releaseSlow.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Slow sink was not released.");
    });
    var fastSink = new CatEventSink((rig, mask) => Interlocked.Or(ref fastMasks[rig - 1], mask));
    var fullSink = new CatEventSink((rig, mask) => Interlocked.Or(ref fullMasks[rig - 1], mask));
    var blockedReplacement = new CatEventSink((_, _) =>
    {
        replacementEntered.Set();
        if (!releaseReplacement.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("Replacement sink was not released.");
    });
    var newSink = new CatEventSink((_, _) => Interlocked.Increment(ref replacementCalls));
    slowPoint.Advise(slowSink, out var slowCookie);
    fastPoint.Advise(fastSink, out var fastCookie);
    fullPoint.Advise(fullSink, out var fullCookie);
    replacementPoint.Advise(blockedReplacement, out var replacementCookie);
    try
    {
        await port.Inject("FA014075000;");
        Assert(slowEntered.Wait(TimeSpan.FromSeconds(5)), "The slow event sink was not entered.");
        Assert(replacementEntered.Wait(TimeSpan.FromSeconds(5)), "The replacement event sink was not entered.");
        await port.Inject("FB007101000;" + string.Concat(Enumerable.Range(0, 200)
            .Select(i => $"FA{14_076_000 + i:D9};")));
        Assert(SpinWait.SpinUntil(() => (Volatile.Read(ref fastMasks[0]) & 6) == 6
                && (Volatile.Read(ref fastMasks[1]) & 10) == 10, TimeSpan.FromSeconds(5)),
            "A slow subscriber blocked another subscriber or receiver-profile events were wrong.");
        Assert((Volatile.Read(ref fastMasks[0]) & 8) == 0 && (Volatile.Read(ref fastMasks[1]) & 4) == 0,
            "Receiver profile events reported the other receiver's frequency.");
        await port.Inject("MD03;MD14;FT1;ST1;TX1;");
        var fullExpected = (int)(OmniRigRigParam.CwUpper | OmniRigRigParam.Fm
            | OmniRigRigParam.VfoA | OmniRigRigParam.VfoB | OmniRigRigParam.SplitOn | OmniRigRigParam.Tx);
        Assert(SpinWait.SpinUntil(() => (Volatile.Read(ref fullMasks[0]) & fullExpected) == fullExpected
                && (Volatile.Read(ref fullMasks[1]) & fullExpected) == fullExpected
                && (Volatile.Read(ref fastMasks[0]) & (int)OmniRigRigParam.CwUpper) != 0
                && (Volatile.Read(ref fastMasks[1]) & (int)OmniRigRigParam.Fm) != 0, TimeSpan.FromSeconds(5)),
            "Confirmed mode, routing or transmit changes did not produce the expected profile event masks.");
        replacementPoint.Unadvise(replacementCookie);
        replacementCookie = 0;
        replacementPoint.Advise(newSink, out replacementCookie);
        releaseReplacement.Set();
        await Task.Delay(200);
        Assert(Volatile.Read(ref replacementCalls) == 0,
            "A replacement sink received queued events from the previous subscription.");
        await port.Inject("FA014300000;");
        Assert(SpinWait.SpinUntil(() => Volatile.Read(ref replacementCalls) > 0, TimeSpan.FromSeconds(5)),
            "The replacement sink did not receive a new confirmed change.");
        session.Cancel();
        session.End();
        releaseSlow.Set();
        await Task.Delay(200);
        Assert(Volatile.Read(ref slowCalls) == 1,
            "Queued events from an ended session were delivered to a blocked subscriber.");
    }
    finally
    {
        releaseSlow.Set();
        releaseReplacement.Set();
        slowPoint.Unadvise(slowCookie);
        fastPoint.Unadvise(fastCookie);
        fullPoint.Unadvise(fullCookie);
        if (replacementCookie != 0) replacementPoint.Unadvise(replacementCookie);
        session.Cancel();
        session.End();
    }
    Console.WriteLine("Radio state event isolation checks passed.");
    return;
}

if (args.Contains("--omnirig-com-diagnostics-only"))
{
    if (OperatingSystem.IsWindows())
    {
        var failingDispatchSink = new DispatchFailureSink();
        try
        {
            OmniRigDispatchEventInvoker.Invoke(failingDispatchSink, 4, out _, 1, 6);
            throw new InvalidOperationException("The failing IDispatch sink returned success.");
        }
        catch (COMException exception)
        {
            Assert(exception.ErrorCode == unchecked((int)0x80020009)
                && exception.Message.Contains("EXCEPINFO.wCode=7", StringComparison.Ordinal)
                && exception.Message.Contains("EXCEPINFO.source=Simulated COM sink", StringComparison.Ordinal)
                && exception.Message.Contains("EXCEPINFO.description=Simulated dispatch exception", StringComparison.Ordinal)
                && exception.Message.Contains("EXCEPINFO.scode=0x8004BEEF", StringComparison.Ordinal)
                && exception.Message.Contains("puArgErr=1", StringComparison.Ordinal),
                $"The IDispatch failure details were not preserved (HRESULT=0x{exception.ErrorCode:X8}; {exception.Message}).");
        }
        Assert(failingDispatchSink.InvokeCount == 1, "The raw IDispatch failure sink was not invoked.");
    }

    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    var radioState = new RadioTuningState();
    var session = new RadioSession(radioState, cat, gate, (_, _) => { });
    session.Begin();
    cat.Connect("COM1", 4800);
    var port = SerialPort.Last;
    radioState.IsConnected = true;
    await port.Inject("RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;");
    var arbiter = new RadioCommandArbiter();
    var parents = Enumerable.Range(0, 3).Select(_ => session.CreateOmniRigServer(arbiter,
        OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver)).ToArray();
    var subscriptions = new List<(IConnectionPoint Point, int Cookie)>();
    var callbacks = 0;
    try
    {
        var rig = parents[0].Rig1;
        Assert(rig.RigType == "Yaesu FTX-1" && rig.ReadableParams != 0 && rig.WriteableParams != 0
            && rig.Status == OmniRigRigStatus.Online && rig.Freq == 14_074_000
            && rig.FreqA == 14_074_000 && rig.FreqB == 7_100_000
            && rig.Mode == OmniRigRigParam.SsbUpper && rig.GetRxFrequency() == 14_074_000
            && rig.GetTxFrequency() == 14_074_000,
            "The instrumented COM properties returned unexpected confirmed state.");
        for (var index = 0; index < parents.Length; index++)
        {
            var iid = typeof(IOmniRigXEvents).GUID;
            parents[index].FindConnectionPoint(ref iid, out IConnectionPoint point);
            IOmniRigXEvents sink = index == 2
                ? new FailingEventSink()
                : new CatEventSink((_, _) => Interlocked.Increment(ref callbacks));
            point.Advise(sink, out var cookie);
            subscriptions.Add((point, cookie));
        }
        await port.Inject("FA014075000;");
        Assert(SpinWait.SpinUntil(() => diagnostics.GetRecentEvents().Count(item =>
                item.Event == "omnirig.event.delivery" && item.Frame!.StartsWith("ParamsChange;Rig=1",
                    StringComparison.Ordinal)) >= 3, TimeSpan.FromSeconds(5)),
            "The three independent event subscriptions did not each produce a delivery result.");
        var entries = diagnostics.GetRecentEvents();
        var deliveries = entries.Where(item => item.Event == "omnirig.event.delivery"
            && item.Frame!.StartsWith("ParamsChange;Rig=1", StringComparison.Ordinal)).ToArray();
        Assert(deliveries.Count(item => item.Reason!.Contains("HRESULT=0x00000000", StringComparison.Ordinal)) == 2
            && deliveries.Count(item => item.Reason!.Contains("HRESULT=0x80004005", StringComparison.Ordinal)) == 1,
            "Successful and failed callback HRESULTs were not preserved.");
        Assert(deliveries.All(item => item.Reason!.Contains("Invocation=Managed", StringComparison.Ordinal)),
            "Managed event sinks did not use the managed callback path.");
        Assert(callbacks >= 2 && entries.Count(item => item.Event == "omnirig.com.session.created") >= 3
            && entries.Count(item => item.Event == "omnirig.com.activation") >= 3
            && entries.Count(item => item.Event == "omnirig.com.find_connection_point") >= 3
            && entries.Count(item => item.Event == "omnirig.com.advise") >= 3
            && entries.Any(item => item.Event == "omnirig.com.read" && item.Frame == "Freq=14074000")
            && entries.Any(item => item.Event == "omnirig.com.read" && item.Frame == "FreqA=14074000")
            && entries.Any(item => item.Event == "omnirig.com.read" && item.Frame == "FreqB=7100000")
            && entries.Any(item => item.Event == "omnirig.com.read" && item.Frame == "Mode=SsbUpper")
            && entries.Any(item => item.Event == "omnirig.com.read" && item.Frame!.StartsWith("ReadableParams=",
                StringComparison.Ordinal))
            && entries.Any(item => item.Event == "omnirig.com.read" && item.Frame!.StartsWith("WriteableParams=",
                StringComparison.Ordinal))
            && entries.Any(item => item.Event == "omnirig.com.read" && item.Frame == "Status=Online")
            && entries.Any(item => item.Event == "omnirig.com.read" && item.Frame == "GetRxFrequency=14074000")
            && entries.Any(item => item.Event == "omnirig.com.read" && item.Frame == "GetTxFrequency=14074000")
            && deliveries.Select(item => item.Source).Distinct().Count() == 3,
            "COM activation, subscriptions, reads or independent callback sources were not fully diagnosed.");
    }
    finally
    {
        foreach (var (point, cookie) in subscriptions) point.Unadvise(cookie);
        session.Dispose();
    }
    Assert(diagnostics.GetRecentEvents().Count(item => item.Event == "omnirig.com.unadvise") == 3,
        "Unadvise calls were not recorded.");
    Console.WriteLine("OmniRig COM read, subscription, mask and callback-HRESULT diagnostics checks passed.");
    return;
}

if (args.Contains("--omnirig-feedback-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    var state = new RadioTuningState();
    var session = new RadioSession(state, cat, gate, (_, _) => { });
    session.Begin();
    cat.Connect("COM1", 4800);
    var port = SerialPort.Last;
    var traceFeedback = args.Contains("--trace-feedback");
    void TraceFeedback(string name, string? frame = null, string? detail = null)
    {
        if (traceFeedback)
            diagnostics.Record("test." + name, frame: frame,
                reason: $"thread={Environment.CurrentManagedThreadId}; {detail}", inheritOperationContext: false);
    }
    if (traceFeedback)
    {
        port.TraceEvent = (name, value) => TraceFeedback("cat." + name, value);
        cat.RadioStateFrameReceived += frame =>
            TraceFeedback("state.confirmed", frame, state.Snapshot.ToString());
    }
    state.IsConnected = true;
    await port.Inject("RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;");
    var arbiter = new RadioCommandArbiter();
    var parents = Enumerable.Range(0, 2).Select(_ => session.CreateOmniRigServer(arbiter,
        OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver)).ToArray();
    var failures = new System.Collections.Concurrent.ConcurrentQueue<Exception>();
    var callbacks = 0;
    using var delivery = new ManualResetEventSlim(true);
    var points = new List<(IConnectionPoint Point, int Cookie)>();
    var eventQueue = typeof(RadioSession).GetField("_events", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(session)!;
    var queueSync = eventQueue.GetType().GetField("_sync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(eventQueue)!;
    var subscribers = (System.Collections.IEnumerable)eventQueue.GetType()
        .GetField("_subscribers", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(eventQueue)!;
    void WaitForFeedbackIdle()
    {
        Assert(SpinWait.SpinUntil(() =>
        {
            lock (queueSync)
            {
                foreach (var subscriber in subscribers)
                {
                    var type = subscriber.GetType();
                    var sync = type.GetField("_sync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                        .GetValue(subscriber)!;
                    lock (sync)
                    {
                        if ((bool)type.GetField("_scheduled", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
                            .GetValue(subscriber)!) return false;
                    }
                }
                return true;
            }
        }, TimeSpan.FromSeconds(5)), "Echoing OmniRig clients did not finish their queued callbacks.");
    }
    foreach (var parent in parents)
    {
        var iid = typeof(IOmniRigXEvents).GUID;
        parent.FindConnectionPoint(ref iid, out IConnectionPoint point);
        point.Advise(new CatEventSink((number, mask) =>
        {
            try
            {
                TraceFeedback("callback.wait", detail: $"rig={number}; mask={mask}");
                if (!delivery.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Event delivery was not resumed.");
                var rig = number == 1 ? parent.Rig1 : parent.Rig2;
                void Echo<T>(string parameter, Func<T> get, Action<T> set)
                {
                    var value = get();
                    TraceFeedback("callback.read", detail: $"rig={number}; {parameter}={value}; {state.Snapshot}");
                    set(value);
                    TraceFeedback("callback.write", detail: $"rig={number}; {parameter}={value}; {state.Snapshot}");
                }
                Echo("Freq", () => rig.Freq, value => rig.Freq = value);
                Echo("FreqA", () => rig.FreqA, value => rig.FreqA = value);
                Echo("FreqB", () => rig.FreqB, value => rig.FreqB = value);
                Echo("Mode", () => rig.Mode, value => rig.Mode = value);
                Echo("Split", () => rig.Split, value => rig.Split = value);
                Echo("Vfo", () => rig.Vfo, value => rig.Vfo = value);
                Interlocked.Increment(ref callbacks);
            }
            catch (Exception exception)
            {
                TraceFeedback("callback.error", detail: exception.ToString());
                failures.Enqueue(exception);
            }
        }), out var cookie);
        points.Add((point, cookie));
    }
    try
    {
        var before = port.Writes.Length;
        foreach (var frequency in new[] { 14_182_200, 14_182_600, 14_182_200, 14_179_600, 14_179_400, 14_179_000 })
        {
            var previous = Volatile.Read(ref callbacks);
            await port.Inject($"FA{frequency:D9};");
            WaitForFeedbackIdle();
            Assert(Volatile.Read(ref callbacks) >= previous + 4 && failures.IsEmpty,
                "The echoing COM client did not receive ParamsChange: " + string.Join("; ", failures));
        }
        delivery.Reset();
        try
        {
            await port.Inject(string.Concat(Enumerable.Range(0, 100).Select(i => $"FA{14_200_000 + i:D9};"))
                + "IF00000014182200+000000200002;FA014200099;MD03;MD14;FT1;ST1;");
        }
        finally { delivery.Set(); }
        WaitForFeedbackIdle();
        Assert(failures.IsEmpty && port.Writes.Length == before,
            "ParamsChange echoes, delayed IF, rapid tuning or a second client generated CAT writes: "
                + string.Join(", ", port.Writes.Skip(before)) + "; " + string.Join("; ", failures));

        var rig1 = parents[0].Rig1;
        var rig2 = parents[1].Rig2;
        await gate.WaitAsync();
        Task queued;
        try
        {
            queued = Task.Run(() => rig1.FreqA = 14_210_000);
            Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
                "The write did not enter the scheduler.");
            await port.Inject("FA014210000;");
        }
        finally { gate.Release(); }
        await queued;
        WaitForFeedbackIdle();
        Assert(port.Writes.Length == before, "The scheduler failed to recheck newly confirmed frequency.");

        rig1.FreqA = 14_220_000;
        rig2.FreqA = 14_220_000;
        Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FA014220000;" }),
            "Two clients repeated a write awaiting confirmation.");
        rig2.FreqA = 14_230_000;
        rig1.FreqA = 14_220_000;
        delivery.Reset();
        try { await port.Inject("FA014220000;IF00000014210000+000000200002;FA014230000;"); }
        finally { delivery.Set(); }
        WaitForFeedbackIdle();
        Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FA014220000;", "FA014230000;" }),
            "Delayed confirmations replayed an old value or blocked a different valid request.");

        before = port.Writes.Length;
        await gate.WaitAsync();
        Task earlier;
        Task later;
        try
        {
            earlier = Task.Run(() => rig1.FreqA = 14_231_000);
            Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
                "The earlier tuning request was not queued.");
            later = Task.Run(() => rig2.FreqA = 14_232_000);
            Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount == 2, TimeSpan.FromSeconds(5)),
                "The newer tuning request was not queued.");
        }
        finally { gate.Release(); }
        await Task.WhenAll(earlier, later);
        Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FA014232000;" }),
            "A superseded queued request replayed an obsolete tuning value.");
        await port.Inject("FA014232000;");
        WaitForFeedbackIdle();

        before = port.Writes.Length;
        rig1.FreqA = 14_240_000;
        rig2.FreqA = 14_240_000;
        await Task.Delay(1100);
        rig2.FreqA = 14_240_000;
        Assert(port.Writes.Length == before + 2, "A timed-out pending write could not be retried: "
            + string.Join(", ", port.Writes.Skip(before)));
        await port.Inject("FA014240000;");
        WaitForFeedbackIdle();

        before = port.Writes.Length;
        var failNextFrequencyWrite = 1;
        port.AfterWrite = frame =>
        {
            if (frame == "FA014250000;" && Interlocked.Exchange(ref failNextFrequencyWrite, 0) == 1)
                throw new IOException("Simulated CAT write failure");
            if (frame == "ID;") _ = port.Inject("ID0840;");
        };
        var rejected = false;
        try { rig1.FreqA = 14_250_000; }
        catch (System.Runtime.InteropServices.COMException) { rejected = true; }
        rig2.FreqA = 14_250_000;
        Assert(rejected && port.Writes.Skip(before).SequenceEqual(
            new[] { "FA014250000;", "ID;", "FA014250000;" }),
            "A failed write retained its duplicate marker or was retried before recovery.");
        port.AfterWrite = null;
        await port.Inject("FA014250000;");
        WaitForFeedbackIdle();

        before = port.Writes.Length;
        rig1.Mode = OmniRigRigParam.Am;
        rig2.Mode = OmniRigRigParam.Am;
        Assert(port.Writes.Skip(before).SequenceEqual(new[] { "MD05;" }),
            "Mode writes awaiting confirmation were not deduplicated.");
        await port.Inject("MD05;");
        WaitForFeedbackIdle();
        Assert(failures.IsEmpty && port.Writes.Length == before + 1, "Confirmed mode/routing echoes sent CAT.");

        await gate.WaitAsync();
        try
        {
            queued = Task.Run(() => rig1.Split = OmniRigRigParam.SplitOff);
            Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
                "The split write did not enter the scheduler.");
            await port.Inject("ST0;");
        }
        finally { gate.Release(); }
        await queued;
        WaitForFeedbackIdle();
        Assert(port.Writes.Length == before + 1, "A confirmed queued routing request still sent CAT.");

        before = port.Writes.Length;
        rig1.Vfo = rig1.Vfo;
        rig2.Split = rig2.Split;
        Assert(port.Writes.Length == before, "Confirmed routing writes generated queries or writes.");

        rig1.FreqB = 14_250_000;
        Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FB014250000;" }),
            "Frequency equality on MAIN incorrectly suppressed a different SUB write.");
        await port.Inject("FB014250000;");
        WaitForFeedbackIdle();
        before = port.Writes.Length;
        await gate.WaitAsync();
        try
        {
            queued = Task.Run(() => rig1.Mode = OmniRigRigParam.Am);
            Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
                "The mode write did not enter the scheduler.");
            await port.Inject("MD15;");
        }
        finally { gate.Release(); }
        await queued;
        WaitForFeedbackIdle();
        Assert(port.Writes.Length == before, "The scheduler failed to recheck newly confirmed SUB mode.");

        delivery.Reset();
        try
        {
            rig1.FreqA = 14_270_000;
            session.Cancel();
            session.End();
            session.Begin();
            await port.Inject("RI00000000;FT0;ST0;FA014250000;FB007100000;MD02;MD17;");
            rig2.FreqA = 14_270_000;
        }
        finally { delivery.Set(); }
        WaitForFeedbackIdle();
        Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FA014270000;", "FA014270000;" }),
            "A pending duplicate marker survived reconnect.");
        Assert(failures.IsEmpty, "A feedback client callback failed: " + string.Join("; ", failures));
        var events = diagnostics.GetRecentEvents();
        Assert(events.Any(e => e.Event == "omnirig.command")
            && events.Any(e => e.Event == "omnirig.cat.confirmation")
            && events.Any(e => e.Event == "omnirig.event.queued")
            && events.Any(e => e.Event == "omnirig.duplicate"),
            "Command, confirmation, event and duplicate diagnostics were not distinguishable.");
    }
    finally
    {
        delivery.Set();
        foreach (var (point, cookie) in points) point.Unadvise(cookie);
        session.Dispose();
        if (traceFeedback)
        {
            port.TraceEvent = null;
            foreach (var item in diagnostics.GetRecentEvents().OrderBy(item => item.Sequence))
                Console.WriteLine("FEEDBACK_TRACE " + System.Text.Json.JsonSerializer.Serialize(item));
        }
    }
    Console.WriteLine("OmniRig feedback-loop checks passed using only simulated CAT and two echoing COM clients.");
    return;
}

if (args.Contains("--radio-session-bridge-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var cat = new CatSerialConnection(diagnostics);
    using var gate = new SemaphoreSlim(1, 1);
    var state = new RadioTuningState();
    var session = new RadioSession(state, cat, gate, (_, _) => { });
    var token = session.Begin();
    cat.Connect("COM1", 4800);
    var port = SerialPort.Last;
    state.IsConnected = true;
    await port.Inject("RI00000000;FT0;ST0;FA014074000;FB007100000;MD02;MD17;");
    var bridge = session.CreateOmniRigBridge();
    var initial = bridge.GetSnapshot();
    Assert(initial.Status == OmniRigRigStatus.Online && initial.MainFrequencyHz == 14_074_000
        && initial.SubFrequencyHz == 7_100_000 && initial.IsTransmitStateKnown && !initial.IsTransmitting
        && initial.MainMode == OmniRigRigParam.SsbUpper && initial.SubMode == OmniRigRigParam.CwLower,
        "Independent session bridge did not expose CAT-confirmed state.");
    var writesBeforeReads = port.Writes.Length;
    for (var i = 0; i < 1000; i++) _ = bridge.GetSnapshot();
    Assert(port.Writes.Length == writesBeforeReads, "Bridge state reads generated CAT traffic.");
    Assert(bridge.SetFrequency(OmniRigCommandSource.Rig1, 0, 14_075_000),
        "The independent session rejected a valid frequency command.");
    Assert(port.Writes.Skip(writesBeforeReads).SequenceEqual(new[] { "FA014075000;" })
        && bridge.GetSnapshot().MainFrequencyHz == 14_074_000,
        "The bridge did not send exactly one CAT command or exposed an unconfirmed value.");
    await port.Inject("FA014075000;");
    Assert(bridge.GetSnapshot().MainFrequencyHz == 14_075_000,
        "CAT Auto Information did not confirm the requested frequency.");
    var rig = session.CreateOmniRigServer(new RadioCommandArbiter(),
        OmniRigRigProfile.FullTransceiver, OmniRigRigProfile.FullTransceiver).Rig1;
    async Task VerifyStaleRoutingRejected(Action command, string changedRouting = "FT1;", bool becomesConfirmed = false)
    {
        await port.Inject("FT0;ST0;");
        var writesBefore = port.Writes.Length;
        await gate.WaitAsync();
        Task<bool> queued;
        try
        {
            queued = Task.Run(() =>
            {
                try { command(); return false; }
                catch (System.Runtime.InteropServices.COMException) { return true; }
            });
            Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
                "The route-dependent command was not queued.");
            await port.Inject(changedRouting);
        }
        finally { gate.Release(); }
        Assert(await queued.WaitAsync(TimeSpan.FromSeconds(5)) == !becomesConfirmed && port.Writes.Length == writesBefore,
            "A command based on stale receive routing reached CAT.");
    }
    await VerifyStaleRoutingRejected(() => rig.Freq = 14_076_000);
    await VerifyStaleRoutingRejected(() => rig.Freq = 14_076_000, "FT1;FT0;");
    await VerifyStaleRoutingRejected(() => rig.Mode = OmniRigRigParam.SsbLower);
    await VerifyStaleRoutingRejected(() => rig.Vfo = OmniRigRigParam.VfoB, becomesConfirmed: true);
    async Task VerifyTransmitTransitionRejected(bool transmitAtRequest)
    {
        await port.Inject(transmitAtRequest ? "TX1;" : "RX;");
        var writesBefore = port.Writes.Length;
        await gate.WaitAsync();
        Task<bool> queued;
        try
        {
            queued = Task.Run(() =>
            {
                try { rig.FreqA = 14_077_000; return false; }
                catch (System.Runtime.InteropServices.COMException) { return true; }
            });
            Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
                "The TX safety test command was not queued.");
            await port.Inject(transmitAtRequest ? "RX;" : "TX1;RX;");
        }
        finally { gate.Release(); }
        Assert(await queued.WaitAsync(TimeSpan.FromSeconds(5)) && port.Writes.Length == writesBefore,
            "A command queued across an observed transmit transition reached CAT.");
    }
    await VerifyTransmitTransitionRejected(false);
    await VerifyTransmitTransitionRejected(true);
    await port.Inject("FT0;ST0;RX;");
    var beforeDuplicate = port.Writes.Length;
    await gate.WaitAsync();
    Task duplicateSafe;
    try
    {
        duplicateSafe = Task.Run(() => rig.FreqA = 14_078_000);
        Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
            "The duplicate-frame test command was not queued.");
        await port.Inject("RX;FT0;ST0;");
    }
    finally { gate.Release(); }
    await duplicateSafe.WaitAsync(TimeSpan.FromSeconds(5));
    Assert(port.Writes.Length == beforeDuplicate + 1,
        "Unchanged confirmations incorrectly invalidated a queued command.");
    var beforeExpiry = port.Writes.Length;
    await gate.WaitAsync();
    Task<bool> expired;
    try
    {
        expired = Task.Run(() =>
        {
            try { rig.FreqA = 14_079_000; return false; }
            catch (System.Runtime.InteropServices.COMException) { return true; }
        });
        Assert(SpinWait.SpinUntil(() => session.Scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
            "The expiring command was not queued.");
        await Task.Delay(900);
    }
    finally { gate.Release(); }
    Assert(await expired.WaitAsync(TimeSpan.FromSeconds(5)) && port.Writes.Length == beforeExpiry,
        "An expired OmniRig command reached CAT.");
    session.Cancel();
    Assert(token.IsCancellationRequested, "Ending the session did not cancel its command token.");
    session.End();
    state.IsConnected = false;
    Assert(bridge.GetSnapshot().MainFrequencyHz == 0
        && bridge.GetSnapshot().Status == OmniRigRigStatus.NotResponding,
        "The bridge retained confirmed state after the session ended.");
    var existing = new object();
    session.Confirmations.Begin(existing);
    try
    {
        session.Begin();
        throw new InvalidOperationException("A duplicate confirmation session was accepted.");
    }
    catch (InvalidOperationException exception) when (exception.Message == "Radio state confirmation is already active.")
    {
    }
    Assert(session.Commands.Connection is null, "A failed session start retained the command connection.");
    session.Confirmations.End(existing);
    Console.WriteLine("Independent radio session and CAT bridge checks passed.");
    return;
}

if (args.Contains("--radio-startup-confirmation-only"))
{
    using var connection = new CatSerialConnection(new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path));
    var state = new RadioTuningState();
    var confirmation = new RadioStateConfirmation(state, connection);
    var session = new object();
    confirmation.Begin(session);
    try
    {
        confirmation.Begin(new object());
        throw new InvalidOperationException("Duplicate confirmation session was accepted.");
    }
    catch (InvalidOperationException exception) when (exception.Message == "Radio state confirmation is already active.")
    {
    }
    connection.Connect("COM1", 4800);
    var port = SerialPort.Last;
    port.AfterWrite = frame =>
    {
        var response = frame switch
        {
            "RI0;" => "RI00000000;TX1;",
            "FA;" => "FA014074000;FA014075000;",
            "FB;" => "FB007100000;",
            "FT;" => "FT0;FT1;",
            "MD0;" => "MD02;MD03;",
            "MD1;" => "MD17;",
            _ => throw new InvalidOperationException($"Unexpected startup command: {frame}")
        };
        _ = port.Inject(response);
    };
    var readings = await Task.Run(connection.ReadRadioState);
    var transmitVfo = await Task.Run(connection.ReadTransmitVfo);
    var modes = await Task.Run(connection.ReadVfoModes);
    var snapshot = state.Snapshot;
    Assert(readings.MainFrequencyHz == 14_074_000 && !readings.IsTransmitting && transmitVfo == 0 && modes.Main == '2',
        "Startup readback did not return the initial query responses.");
    Assert(snapshot.ConfirmedMainFrequencyHz == 14_075_000 && snapshot.ConfirmedSubFrequencyHz == 7_100_000
        && snapshot.ConfirmedTransmitVfo == 1 && snapshot.ConfirmedIsTransmitting == true
        && snapshot.ConfirmedMainModeCode == '3' && snapshot.ConfirmedSubModeCode == '7',
        "Newer startup CAT frames did not win over earlier query responses.");
    confirmation.End(session);
    Assert(state.Snapshot.ConfirmedMainFrequencyHz is null && state.Snapshot.ConfirmedTransmitVfo is null,
        "Startup confirmation state survived disconnect.");
    Console.WriteLine("Radio startup confirmation ordering checks passed.");
    return;
}

if (args.Contains("--radio-state-frames-only"))
{
    using var connection = new CatSerialConnection(new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path));
    connection.Connect("COM1", 4800);
    var port = SerialPort.Last;
    var observed = new ConcurrentQueue<string>();
    var automatic = new ConcurrentQueue<string>();
    var state = new RadioTuningState();
    var confirmation = new RadioStateConfirmation(state, connection);
    var session = new object();
    confirmation.Begin(session);
    connection.RadioStateFrameReceived += observed.Enqueue;
    connection.AutoInformationReceived += automatic.Enqueue;
    port.AfterWrite = frame =>
    {
        if (frame == "ST;") _ = port.Inject("ST0;FA014074000;MD02;ST1;FB007100000;MD17;");
    };
    Assert(!await Task.Run(connection.ReadSplitState), "The matching split response was not returned.");
    Assert(SpinWait.SpinUntil(() => observed.Count == 6 && automatic.Count == 5, TimeSpan.FromSeconds(5)),
        "The CAT frame notifications were not delivered.");
    Assert(observed.SequenceEqual(new[] { "ST0", "FA014074000", "MD02", "ST1", "FB007100000", "MD17" })
        && automatic.SequenceEqual(new[] { "FA014074000", "MD02", "ST1", "FB007100000", "MD17" }),
        "Query and Auto Information frames were not observed in wire order.");
    var snapshot = state.Snapshot;
    Assert(snapshot.ConfirmedSplit == true && snapshot.ConfirmedMainFrequencyHz == 14_074_000
        && snapshot.ConfirmedSubFrequencyHz == 7_100_000 && snapshot.ConfirmedMainModeCode == '2'
        && snapshot.ConfirmedSubModeCode == '7',
        "CAT frames did not update independent confirmed state in wire order.");
    confirmation.ProcessFrame(session, "MD0Z");
    Assert(state.Snapshot == snapshot, "An invalid mode changed independent confirmed state.");
    var replacement = new object();
    confirmation.End(session);
    confirmation.Begin(replacement);
    confirmation.ProcessFrame(session, "FA014200000");
    Assert(state.Snapshot.ConfirmedMainFrequencyHz is null,
        "An obsolete session changed independent confirmed state.");
    confirmation.ProcessFrame(replacement, "FA014250000");
    Assert(state.Snapshot.ConfirmedMainFrequencyHz == 14_250_000,
        "The current session did not update independent confirmed state.");
    confirmation.End(session);
    Assert(state.Snapshot.ConfirmedMainFrequencyHz == 14_250_000,
        "Ending an obsolete session cleared the current session.");
    confirmation.End(replacement);
    await port.Inject("FA014300000;");
    Assert(state.Snapshot.ConfirmedMainFrequencyHz is null,
        "A frame revived state after confirmation was unsubscribed.");
    Console.WriteLine("Radio state frame ordering checks passed.");
    return;
}

if (args.Contains("--omnirig-sequence-only"))
{
    using var diagnostics = new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path);
    using var connection = new CatSerialConnection(diagnostics);
    connection.Connect("COM1", 4800);
    var port = SerialPort.Last;
    using var gate = new SemaphoreSlim(1, 1);
    using var cancellation = new CancellationTokenSource();
    var scheduler = new CatOperationScheduler(gate, diagnostics, (_, _) => { });
    var commands = new RadioCommandService(scheduler) { Connection = cancellation };
    var snapshot = new OmniRigRadioSnapshot(OmniRigRigStatus.Online, true, 14_250_000, 7_050_000,
        false, OmniRigRigParam.VfoA, OmniRigRigParam.SsbUpper, false, "Online", "FTX-1",
        IsTransmitStateKnown: true);
    var bridge = new OmniRigRadioBridge(commands, connection, () => Volatile.Read(ref snapshot));
    var split = false;
    using var entered = new ManualResetEventSlim();
    using var resume = new ManualResetEventSlim();
    var holdFirst = true;
    port.AfterWrite = frame =>
    {
        if (frame == "ST1;") split = true;
        if (frame == "ST0;") split = false;
        if (frame == "ST;") _ = port.Inject(split ? "ST1;" : "ST0;");
        if (holdFirst && frame == "FB007100000;")
        {
            holdFirst = false;
            entered.Set();
            if (!resume.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Sequence test timed out.");
        }
    };
    var before = port.Writes.Length;
    var operation = Task.Run(() => bridge.SetSplitMode(OmniRigCommandSource.Rig2, snapshot,
        1, 7_100_000, 0, 14_200_000));
    Assert(entered.Wait(TimeSpan.FromSeconds(5)), "Split sequence did not start.");
    var competing = commands.RunAsync(() =>
    {
        connection.SetFrequencyNoReadback(0, 14_300_000);
        return Task.FromResult(true);
    }, CancellationToken.None, null, "local");
    try
    {
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
            "The local command did not wait for the full split sequence.");
    }
    finally { resume.Set(); }
    Assert(await operation && await competing, "The split sequence or competing command failed.");
    Assert(port.Writes.Skip(before).SequenceEqual(new[]
        { "FB007100000;", "FA014200000;", "ST1;", "ST;", "FA014300000;" }),
        "Another CAT operation interleaved with the split sequence.");

    snapshot = snapshot with { IsSplit = true, Vfo = OmniRigRigParam.VfoB };
    before = port.Writes.Length;
    Assert(bridge.SetSimplexMode(OmniRigCommandSource.Rig1, snapshot, 0, 14_220_000),
        "The simplex sequence failed.");
    Assert(port.Writes.Skip(before).SequenceEqual(new[] { "ST0;", "ST;", "FA014220000;" }),
        "The simplex sequence sent incorrect frames.");

    before = port.Writes.Length;
    var expected = snapshot;
    port.AfterWrite = frame =>
    {
        if (frame == "ST0;")
            Volatile.Write(ref snapshot, snapshot with { IsSplit = false, Vfo = OmniRigRigParam.VfoB });
        if (frame == "ST;") _ = port.Inject("ST0;");
    };
    Assert(!bridge.SetSimplexMode(OmniRigCommandSource.Rig1, expected, 0, 14_220_000),
        "The simplex sequence ignored a changed transmit VFO.");
    Assert(port.Writes.Skip(before).SequenceEqual(new[] { "ST0;", "ST;" }),
        "The simplex sequence sent a frequency after the transmit VFO changed.");

    expected = snapshot;
    await gate.WaitAsync();
    var gateHeld = true;
    try
    {
        before = port.Writes.Length;
        var stale = Task.Run(() => bridge.SetSplitMode(OmniRigCommandSource.Rig1, expected,
            0, 7_100_000, 1, 14_200_000));
        Assert(SpinWait.SpinUntil(() => scheduler.WaiterCount == 1, TimeSpan.FromSeconds(5)),
            "The stale request did not reach the CAT queue.");
        Volatile.Write(ref snapshot, snapshot with { Vfo = OmniRigRigParam.VfoA });
        gate.Release();
        gateHeld = false;
        Assert(!await stale && port.Writes.Length == before,
            "A sequence with outdated routing sent CAT frames.");
    }
    finally { if (gateHeld) gate.Release(); }

    expected = snapshot;
    before = port.Writes.Length;
    port.AfterWrite = frame =>
    {
        if (frame.StartsWith("FB", StringComparison.Ordinal))
            Volatile.Write(ref snapshot, snapshot with { IsTransmitting = true });
    };
    Assert(!bridge.SetSplitMode(OmniRigCommandSource.Rig1, expected, 1, 7_100_000, 0, 14_200_000),
        "A sequence continued after observing transmit.");
    Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FB007100000;" }),
        "The sequence sent further frames after observing transmit.");
    before = port.Writes.Length;
    Assert(!bridge.SetSplitMode(OmniRigCommandSource.Rig1, snapshot, 1, 7_100_000, 0, 14_200_000)
        && port.Writes.Length == before, "A sequence started while transmit was observed.");
    Volatile.Write(ref snapshot, snapshot with { IsTransmitting = false });
    Assert(!bridge.SetSplitMode(OmniRigCommandSource.Rig1, snapshot, 0, 7_100_000, 1, 14_200_000)
        && port.Writes.Length == before, "A sequence accepted VFOs inconsistent with its snapshot.");
    Volatile.Write(ref snapshot, snapshot with { IsSplit = true, Vfo = OmniRigRigParam.VfoB });
    port.AfterWrite = frame => { if (frame == "ST;") _ = port.Inject("ST1;"); };
    Assert(!bridge.SetSimplexMode(OmniRigCommandSource.Rig1, snapshot, 0, 14_220_000),
        "An unconfirmed simplex change was accepted.");
    Assert(port.Writes.Skip(before).SequenceEqual(new[] { "ST0;", "ST;" }),
        "A frequency was sent after the radio rejected simplex.");
    foreach (var txState in new bool?[] { null, true })
    {
        Volatile.Write(ref snapshot, snapshot with
        {
            IsTransmitStateKnown = txState.HasValue,
            IsTransmitting = txState.GetValueOrDefault()
        });
        before = port.Writes.Length;
        Assert(!bridge.SetFrequency(OmniRigCommandSource.Rig1, 0, 14_220_000)
            && !bridge.SetMode(OmniRigCommandSource.Rig2, 1, OmniRigRigParam.CwUpper)
            && !bridge.SetSplit(OmniRigCommandSource.Rig1, false)
            && !bridge.SetTransmitVfo(OmniRigCommandSource.Rig2, 0)
            && !bridge.SetSimplexMode(OmniRigCommandSource.Rig1, snapshot, 0, 14_220_000)
            && !bridge.SetSplitMode(OmniRigCommandSource.Rig2, snapshot, 1, 7_100_000, 0, 14_200_000)
            && port.Writes.Length == before,
            "A tuning command sent CAT traffic while TX was active or unknown.");
    }
    Volatile.Write(ref snapshot, snapshot with { IsTransmitStateKnown = true, IsTransmitting = false });
    before = port.Writes.Length;
    Assert(bridge.SetFrequency(OmniRigCommandSource.Rig1, 0, 14_220_000)
        && bridge.SetMode(OmniRigCommandSource.Rig2, 1, OmniRigRigParam.CwUpper)
        && port.Writes.Skip(before).SequenceEqual(new[] { "FA014220000;", "MD13;" }),
        "Safe tuning commands failed or added CAT polling.");
    foreach (var (mode, frame) in new[]
    {
        (OmniRigRigParam.SsbLower, "MD01;"), (OmniRigRigParam.SsbUpper, "MD02;"),
        (OmniRigRigParam.CwUpper, "MD03;"), (OmniRigRigParam.Fm, "MD04;"),
        (OmniRigRigParam.Am, "MD05;"), (OmniRigRigParam.CwLower, "MD07;"),
        (OmniRigRigParam.DigitalLower, "MD08;"), (OmniRigRigParam.DigitalUpper, "MD0C;")
    })
    {
        before = port.Writes.Length;
        Assert(bridge.SetMode(OmniRigCommandSource.Rig1, 0, mode)
            && port.Writes.Skip(before).SequenceEqual(new[] { frame }),
            $"Incorrect CAT frame for OmniRig mode {mode}.");
    }
    before = port.Writes.Length;
    Assert(!bridge.SetMode(OmniRigCommandSource.Rig1, 0, OmniRigRigParam.Unknown)
        && port.Writes.Length == before, "An unsupported OmniRig mode sent a CAT frame.");
    using var transportHeld = new ManualResetEventSlim();
    using var releaseTransport = new ManualResetEventSlim();
    var heldTransport = Task.Run(() => connection.RunSynchronized(() =>
    {
        transportHeld.Set();
        if (!releaseTransport.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Transport test timed out.");
        Volatile.Write(ref snapshot, snapshot with { IsTransmitting = true });
        return true;
    }));
    Assert(transportHeld.Wait(TimeSpan.FromSeconds(5)), "The simulated transport lock was not held.");
    before = port.Writes.Length;
    var pendingWrite = Task.Run(() => bridge.SetFrequency(OmniRigCommandSource.Rig2, 0, 14_230_000));
    try
    {
        Assert(SpinWait.SpinUntil(() => diagnostics.GetRecentEvents().Any(item => item.Event == "operation.started"
                && item.Source == "OmniRig.Rig2.SetFrequency"), TimeSpan.FromSeconds(5)),
            "The tuning command did not reach the scheduler.");
    }
    finally { releaseTransport.Set(); }
    Assert(await heldTransport && !await pendingWrite && port.Writes.Length == before,
        "A write passed the TX guard before acquiring the transport lock.");
    Volatile.Write(ref snapshot, snapshot with { IsTransmitting = false });
    using var expiryTransportEntered = new ManualResetEventSlim();
    using var releaseExpiryTransport = new ManualResetEventSlim();
    var expiryTransport = Task.Run(() => connection.RunSynchronized(() =>
    {
        expiryTransportEntered.Set();
        if (!releaseExpiryTransport.Wait(TimeSpan.FromSeconds(5))) throw new TimeoutException("Transport test timed out.");
        return true;
    }));
    Assert(expiryTransportEntered.Wait(TimeSpan.FromSeconds(5)), "The transport lock was not held for expiry.");
    before = port.Writes.Length;
    var expiredWrite = Task.Run(() => bridge.SetFrequency(OmniRigCommandSource.Rig2, 0, 14_230_000));
    try
    {
        Assert(SpinWait.SpinUntil(() => gate.CurrentCount == 0, TimeSpan.FromSeconds(5)),
            "The expiring operation did not acquire the scheduler gate.");
        await Task.Delay(900);
    }
    finally { releaseExpiryTransport.Set(); }
    Assert(await expiryTransport && !await expiredWrite && port.Writes.Length == before,
        "A command expired while waiting for the transport lock but still reached CAT.");
    Assert(diagnostics.GetRecentEvents().Any(item => item.Event == "omnirig.rejected"
            && item.Reason!.Contains("transmit is active"))
        && diagnostics.GetRecentEvents().Any(item => item.Event == "omnirig.rejected"
            && item.Reason!.Contains("routing"))
        && diagnostics.GetRecentEvents().Any(item => item.Event == "omnirig.rejected"
            && item.Reason!.Contains("expired")),
        "TX, routing and expiry rejections were not diagnosed.");
    Console.WriteLine("OmniRig serialized sequence checks passed.");
    return;
}

if (args.Contains("--omnirig-mode-only"))
{
    using var connection = new CatSerialConnection(new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path));
    connection.Connect("COM1", 4800);
    var port = SerialPort.Last;
    var before = port.Writes.Length;
    connection.SetModeNoReadback(0, 'c');
    connection.SetModeNoReadback(1, '2');
    Assert(port.Writes.Skip(before).SequenceEqual(new[] { "MD0C;", "MD12;" }),
        "Setting a mode must not write a frequency or request a readback.");
    before = port.Writes.Length;
    foreach (var (vfo, mode) in new[] { (-1, '1'), (2, '1'), (0, '0'), (1, 'G') })
    {
        try
        {
            connection.SetModeNoReadback(vfo, mode);
            throw new InvalidOperationException("Invalid direct mode command was accepted.");
        }
        catch (ArgumentOutOfRangeException)
        {
        }
    }
    Assert(port.Writes.Length == before, "Invalid mode input sent a CAT command.");
    Console.WriteLine("OmniRig mode-only CAT checks passed.");
    return;
}

if (args.Contains("--omnirig-vfo-only"))
{
    using var connection = new CatSerialConnection(new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path));
    connection.Connect("COM1", 4800);
    var port = SerialPort.Last;
    var side = 0;
    var transmitting = false;
    var ignoreWrite = false;
    port.AfterWrite = frame =>
    {
        if (frame == "FT;") _ = port.Inject($"FT{side};");
        if (frame == "RI0;") _ = port.Inject(transmitting ? "RI00010000;" : "RI00000000;");
        if (!ignoreWrite && frame == "FT0;") side = 0;
        if (!ignoreWrite && frame == "FT1;") side = 1;
    };
    var before = port.Writes.Length;
    Assert(connection.SetTransmitVfo(0) == 0, "Setting the current VFO was not a no-op.");
    Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FT;" }),
        "Setting the current VFO sent an unnecessary write.");
    before = port.Writes.Length;
    Assert(connection.SetTransmitVfo(1) == 1, "The requested transmit VFO was not confirmed.");
    Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FT;", "RI0;", "FT1;", "FT;" }),
        "Setting the transmit VFO did not use the expected safety and confirmation queries.");
    transmitting = true;
    before = port.Writes.Length;
    Assert(connection.SetTransmitVfo(1) == 1, "Setting the current VFO failed during transmission.");
    try
    {
        connection.SetTransmitVfo(0);
        throw new InvalidOperationException("A transmit VFO change was accepted during transmission.");
    }
    catch (InvalidOperationException exception) when (exception.Message == "Transmit VFO cannot be changed while transmitting.")
    {
    }
    Assert(port.Writes.Skip(before).SequenceEqual(new[] { "FT;", "FT;", "RI0;" }),
        "A VFO write was sent while transmitting.");
    transmitting = false;
    ignoreWrite = true;
    Assert(connection.SetTransmitVfo(0) == 1, "A rejected VFO write was not detected.");
    before = port.Writes.Length;
    try
    {
        connection.SetTransmitVfo(2);
        throw new InvalidOperationException("An invalid transmit VFO was accepted.");
    }
    catch (ArgumentOutOfRangeException)
    {
    }
    Assert(port.Writes.Length == before, "An invalid transmit VFO sent a CAT command.");
    Console.WriteLine("OmniRig absolute transmit VFO checks passed.");
    return;
}

if (args.Contains("--tx-waterfall-only"))
{
    await TestTxWaterfallTransitions();
    TestWaterfallProtocol();
    TestWaterfallProcessing();
    await TestWaterfallSerialIntegration();
    Console.WriteLine("TX waterfall transition checks passed.");
    return;
}
if (args.Contains("--display-protocol-only")) goto DisplayProtocolChecks;
if (args.Contains("--display-extended-only")) goto DisplayExtendedChecks;
if (args.Contains("--display-shutdown-only")) goto DisplayShutdownChecks;
if (args.Contains("--alert-reconnect-only"))
{
    foreach (var baudRate in new[] { 115200, 3000000 })
    {
        SerialPort.AvailablePorts = new[] { "COM12" };
        using var display = new CallsignSerialConnection();
        display.Update("COM12", baudRate, "K1ABC", 7_100_000);
        await WaitFor(() => SerialPort.Last is { IsOpen: true }
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateClearAlertFrame())));
        var firstPort = SerialPort.Last;
        SerialPort.AvailablePorts = Array.Empty<string>();
        firstPort.LoseConnection();
        display.Update("COM12", baudRate, "K1ABC", 7_100_000);
        await WaitFor(() => !firstPort.IsOpen);
        SerialPort.AvailablePorts = new[] { "COM12" };
        display.Update("COM12", baudRate, "K1ABC", 7_100_000);
        await WaitFor(() => !ReferenceEquals(SerialPort.Last, firstPort) && SerialPort.Last.IsOpen
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateClearAlertFrame())));
        var alertColor = new FrequencyColor(0xFF, 0x40, 0x40);
        display.SetAlert("HI-SWR", alertColor, true);
        await WaitFor(() => SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateAlertFrame("HI-SWR"))));
        var secondPort = SerialPort.Last;
        SerialPort.AvailablePorts = Array.Empty<string>();
        secondPort.LoseConnection();
        display.Update("COM12", baudRate, "K1ABC", 7_100_000);
        await WaitFor(() => !secondPort.IsOpen);
        SerialPort.AvailablePorts = new[] { "COM12" };
        display.Update("COM12", baudRate, "K1ABC", 7_100_000);
        await WaitFor(() => !ReferenceEquals(SerialPort.Last, secondPort) && SerialPort.Last.IsOpen
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateAlertFrame("HI-SWR")))
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateAlertStyleFrame(alertColor, true))));
        Assert(!SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateClearAlertFrame())),
            $"Reconnecting at {baudRate} baud with an active alert unexpectedly cleared it.");
    }
    Console.WriteLine("LCD alert reconnect checks passed.");
    return;
}

await VerifyTransmitMeterAutoInformation();
if (args.Contains("--transmit-meter-ai-only"))
{
    Console.WriteLine("CAT transmit meter Auto Information checks passed.");
    return;
}
if (args.Contains("--cat-only")) goto CatChecks;

{
    var snapshot = new HdmiStatusPanelSnapshot(
        "50 W", "USB", true, 8, true, 25, 45, 0.5m, 0,
        30, 20, 5, 4, 2400, 100, true, 200,
        true, 300, false, null, null);
    var settings = new HdmiStatusPanelSettings(
        Enabled: true,
        FieldCount: 5,
        ParameterIds: HdmiStatusPanelCatalog.DefaultIds.ToArray(),
        AutoScale: true,
        AutoShortenLabels: true,
        LabelScale: 2,
        ValueScale: 4,
        LeftMargin: 16,
        RightMargin: 16,
        TopMargin: 16,
        VerticalGap: 8,
        HorizontalGap: 16,
        LayoutMode: HdmiStatusLayoutMode.Equal);
    var fields = HdmiStatusPanelCatalog.DefaultIds
        .Select(HdmiStatusPanelCatalog.Find)
        .Where(parameter => parameter is not null)
        .Select(parameter => parameter!)
        .ToList();
    var layout = HdmiStatusPanelLayout.Calculate(settings, fields, snapshot);
    Assert(layout.Valid, "Default status panel layout was rejected.");
    Assert(layout.Objects.Count == 10, "Default status panel did not create label/value pairs.");
    Assert(layout.Objects.All(item => item.X >= 16 && item.X + 6 * item.Scale * item.Text.Length <= 1040),
        "Status panel layout escaped the safe horizontal area.");
    for (var i = 0; i < layout.Objects.Count; i++)
    {
        var item = layout.Objects[i];
        for (var j = i + 1; j < layout.Objects.Count; j++)
        {
            var other = layout.Objects[j];
            var overlap = item.X < other.X + 6 * other.Scale * other.Text.Length
                && other.X < item.X + 6 * item.Scale * item.Text.Length
                && item.Y < other.Y + 7 * other.Scale
                && other.Y < item.Y + 7 * item.Scale;
            Assert(!overlap, "Status panel text rectangles overlap.");
        }
    }

    var frame = HdmiStatusPanelProtocol.CreateFrame(layout.Objects, true, 7);
    Assert(frame[0] == 0 && frame[^1] == 0, "Status panel frame lacks COBS framing.");
    var decoded = DecodeCobs(frame.AsSpan(1, frame.Length - 2));
    Assert(decoded[0] == 1 && decoded[1] == 0x20, "Status panel protocol version or type is incorrect.");
    Assert(decoded[2] == 0x12 && decoded[3] == 0x01, "Status panel payload length encoding is incorrect.");
    Assert(decoded[4] == 7 && decoded[5] == 0, "Status panel sequence encoding is incorrect.");
    Assert(decoded[8] == 10, "Status panel object count encoding is incorrect.");

    var empty = HdmiStatusPanelProtocol.CreateFrame(Array.Empty<HdmiStatusTextObject>(), false, 8);
    Assert(DecodeCobs(empty.AsSpan(1, empty.Length - 2))[2] == 4
        && DecodeCobs(empty.AsSpan(1, empty.Length - 2))[3] == 0,
        "Empty status panel frame did not contain the four-byte payload header.");

    var procOff = HdmiStatusPanelCatalog.Find("proc")!.GetValue(
        snapshot with { ProcessorEnabled = false, ProcessorLevel = 99 });
    Assert(procOff.Text == "OFF" && procOff.Active == false,
        "PROC showed a saved level even when disabled.");
    var dnrOff = HdmiStatusPanelCatalog.Find("dnr")!.GetValue(
        snapshot with { DnrEnabled = false, DnrLevel = 9 });
    Assert(dnrOff.Text == "OFF" && dnrOff.Active == false,
        "DNR showed a saved level even when disabled.");
    var unavailable = HdmiStatusPanelCatalog.Find("temp")!.GetValue(snapshot);
    Assert(unavailable.Text == "--" && !unavailable.Available,
        "Unavailable status data was not represented by --.");

    var sMeter = HdmiStatusPanelCatalog.Find("s-meter")!;
    Assert(!HdmiStatusPanelCatalog.DefaultIds.Contains(sMeter.Id),
        "S-meter should not change the default status panel.");
    Assert(sMeter.GetValue(snapshot with { SMeter = "S5" }).Text == "S5"
        && sMeter.GetValue(snapshot with { SMeter = "S9" }).Text == "S9"
        && sMeter.GetValue(snapshot with { SMeter = "S9+1 dB" }).Text == "+1DB"
        && sMeter.GetValue(snapshot with { SMeter = "S9+5 dB" }).Text == "+5DB"
        && sMeter.GetValue(snapshot with { SMeter = "S9+10 dB" }).Text == "+10DB"
        && sMeter.GetValue(snapshot with { SMeter = "S9+20 dB" }).Text == "+20DB"
        && sMeter.GetValue(snapshot with { SMeter = "S9+40 dB" }).Text == "+40DB"
        && sMeter.GetValue(snapshot with { SMeter = "S9+60 dB" }).Text == "+60DB",
        "S-meter status text has an incorrect format.");
    Assert(sMeter.GetValue(snapshot with { SMeter = null }).Text == "--"
        && !sMeter.GetValue(snapshot with { SMeter = null }).Available,
        "Unavailable S-meter data was not represented by --.");

    var meterFields = new[] { sMeter }.Concat(fields.Skip(1)).ToList();
    var s9Layout = HdmiStatusPanelLayout.Calculate(settings, meterFields,
        snapshot with { SMeter = "S9", SMeterRaw = HdmiStatusPanelCatalog.SMeterS9MaximumRaw });
    var aboveS9Layout = HdmiStatusPanelLayout.Calculate(settings, meterFields,
        snapshot with { SMeter = "S9+0 dB", SMeterRaw = HdmiStatusPanelCatalog.SMeterS9MaximumRaw + 1 });
    var returnedToS9Layout = HdmiStatusPanelLayout.Calculate(settings, meterFields,
        snapshot with { SMeter = "S9", SMeterRaw = HdmiStatusPanelCatalog.SMeterS9MaximumRaw });
    Assert(s9Layout.Valid && aboveS9Layout.Valid && returnedToS9Layout.Valid
        && s9Layout.Objects[0].Color == HdmiStatusColor.LightGray
        && s9Layout.Objects[1].Color == HdmiStatusColor.Cyan
        && aboveS9Layout.Objects[0].Color == s9Layout.Objects[0].Color
        && aboveS9Layout.Objects[1].Color == new HdmiStatusColor(74, 222, 128)
        && returnedToS9Layout.Objects[1].Color == HdmiStatusColor.Cyan,
        "S-meter color did not change above S9 and return to its original color at S9.");
    var lowLayout = HdmiStatusPanelLayout.Calculate(settings, meterFields, snapshot with { SMeter = "S5" });
    var highLayout = HdmiStatusPanelLayout.Calculate(settings, meterFields, snapshot with { SMeter = "S9+60 dB" });
    Assert(lowLayout.Valid && highLayout.Valid
        && lowLayout.Objects.Skip(2).SequenceEqual(highLayout.Objects.Skip(2)),
        "S-meter value changes moved the other status panel fields.");
    var tenLayout = HdmiStatusPanelLayout.Calculate(settings, meterFields, snapshot with { SMeter = "S9+10 dB" });
    Assert(tenLayout.Valid && tenLayout.Objects[1].Text == "+10DB",
        "S-meter layout did not preserve the plus sign.");
    var meterFrame = HdmiStatusPanelProtocol.CreateFrame(tenLayout.Objects, true, 9);
    Assert(meterFrame[0] == 0 && meterFrame[^1] == 0
        && meterFrame.AsSpan().IndexOf(new byte[] { 0x2B, 0x31, 0x30, 0x44, 0x42 }) >= 0,
        "UART frame did not preserve the exact ASCII bytes for +10DB.");
    var meterDecoded = DecodeCobs(meterFrame.AsSpan(1, meterFrame.Length - 2));
    var meterObjectOffset = 6 + 4 + 27;
    Assert(meterDecoded[meterObjectOffset] == 1 && meterDecoded[meterObjectOffset + 10] == 5
        && meterDecoded.AsSpan(meterObjectOffset + 11, 5)
            .SequenceEqual(new byte[] { 0x2B, 0x31, 0x30, 0x44, 0x42 }),
        "Decoded S-meter object did not contain exactly +10DB in ASCII.");
    var meterCrc = FpgaSpectrumProtocol.CalculateCrc16(meterDecoded.AsSpan(0, meterDecoded.Length - 2));
    Assert(meterDecoded[^2] == (byte)meterCrc && meterDecoded[^1] == (byte)(meterCrc >> 8),
        "S-meter status panel frame CRC was invalid.");

    var narrowFields = new[] { sMeter, fields[1], fields[1], fields[1] };
    var narrowLow = HdmiStatusPanelLayout.Calculate(settings, narrowFields, snapshot with { SMeter = "S5" });
    var narrowHigh = HdmiStatusPanelLayout.Calculate(settings, narrowFields, snapshot with { SMeter = "S9+60 dB" });
    Assert(narrowLow.Valid && narrowHigh.Valid && narrowLow.ValueScale == 6
        && narrowLow.ValueScale == narrowHigh.ValueScale,
        "S-meter auto scaling did not reserve space for the longest reading.");

    var window = new HdmiStatusSMeterPeakWindow();
    var second = Stopwatch.Frequency;
    var start = 10 * second;
    window.Observe(100, start);
    window.Observe(60, start + second / 2);
    window.Observe(90, start + second);
    window.Expire(start + 2 * second - 1);
    Assert(window.Peak == 100, "S-meter peak expired before two seconds.");
    Assert(window.GetPeak(start + 2 * second) == 90 && window.Peak == 100,
        "Reading the current peak altered the pending expiration.");
    window.Expire(start + 2 * second);
    Assert(window.Peak == 90, "S-meter did not fall to the next peak after two seconds.");
    window.Observe(90, start + 2 * second);
    window.Expire(start + 3 * second);
    Assert(window.Peak == 90, "A repeated peak did not extend its two-second window.");
    window.Expire(start + 4 * second);
    Assert(window.Peak is null && window.NextExpiration is null,
        "S-meter peak remained after all readings expired.");
    window.Observe(42, start + 4 * second);
    window.Clear();
    Assert(window.Peak is null, "S-meter peak survived clearing.");
}

if (args.Contains("--status-panel-only"))
{
    Console.WriteLine("Status panel checks passed.");
    return;
}

static async Task WaitFor(Func<bool> condition)
{
    for (var i = 0; i < 200; i++)
    {
        if (condition()) return;
        await Task.Delay(5);
    }

    throw new TimeoutException("Test condition was not reached.");
}

static byte[] CreateTerminalIdResponse(string deviceId)
{
    var payload = Encoding.ASCII.GetBytes(deviceId);
    if (payload.Length != 20) throw new ArgumentException("Terminal ID must be 20 bytes.", nameof(deviceId));
    var frame = new byte[25];
    frame[0] = 0xA5;
    frame[1] = 0x01;
    frame[2] = 0x84;
    frame[3] = 0x14;
    payload.CopyTo(frame, 4);
    byte crc = 0;
    for (var i = 1; i < frame.Length - 1; i++)
    {
        crc ^= frame[i];
        for (var bit = 0; bit < 8; bit++)
            crc = (byte)((crc & 0x80) != 0 ? (crc << 1) ^ 0x07 : crc << 1);
    }

    frame[^1] = crc;
    return frame;
}

static byte[] DecodeCobs(ReadOnlySpan<byte> encoded)
{
    var decoded = new List<byte>();
    var index = 0;
    while (index < encoded.Length)
    {
        var code = encoded[index++];
        if (code == 0 || index + code - 1 > encoded.Length)
            throw new InvalidDataException("Invalid test COBS frame.");
        for (var i = 1; i < code; i++)
            decoded.Add(encoded[index++]);
        if (code < 0xff && index < encoded.Length)
            decoded.Add(0);
    }
    return decoded.ToArray();
}

static void TestSpectrumGain()
{
    var offProcessor = new SpectrumGainProcessor();
    var offSpectrum = Enumerable.Repeat(-42f, 64).ToArray();
    var originalOffSpectrum = offSpectrum.ToArray();
    offProcessor.Apply(offSpectrum, new SpectrumGainConfiguration(SpectrumGainMode.Off), Stopwatch.Frequency);
    Assert(offSpectrum.SequenceEqual(originalOffSpectrum), "OFF mode changed the legacy dB spectrum.");

    var noiseProcessor = new SpectrumGainProcessor();
    var noise = Enumerable.Range(0, 2048).Select(index => -58f + index % 5).ToArray();
    for (var frame = 1; frame <= 60; frame++)
    {
        var frameSpectrum = noise.ToArray();
        noiseProcessor.Apply(frameSpectrum, new SpectrumGainConfiguration(), Stopwatch.Frequency + frame * Stopwatch.Frequency / 30);
        Assert(frameSpectrum.All(value => value <= -54),
            "AUTO expanded a noise-only spectrum.");
    }

    var singleBinProcessor = new SpectrumGainProcessor();
    var singleBin = Enumerable.Repeat(-70f, 2048).ToArray();
    singleBin[100] = -20f;
    singleBinProcessor.Apply(singleBin, new SpectrumGainConfiguration(), Stopwatch.Frequency);
    Assert(singleBin[100] == -20, "A single anomalous FFT bin controlled AUTO gain.");

    var autoProcessor = new SpectrumGainProcessor();
    var timestamp = Stopwatch.Frequency;
    var weakSignal = Enumerable.Repeat(-70f, 2048).ToArray();
    weakSignal[100] = weakSignal[101] = weakSignal[102] = -40;
    for (var frame = 0; frame < 60; frame++)
    {
        autoProcessor.Apply(weakSignal.ToArray(), new SpectrumGainConfiguration(), timestamp);
        timestamp += Stopwatch.Frequency / 30;
    }
    var weakFrame = weakSignal.ToArray();
    autoProcessor.Apply(weakFrame, new SpectrumGainConfiguration(), timestamp);
    Assert(weakFrame[101] > -30, "AUTO did not raise gain for sustained weak signal.");

    var strongSignal = Enumerable.Repeat(-70f, 2048).ToArray();
    strongSignal[100] = strongSignal[101] = strongSignal[102] = -10;
    float[] strongFrame = Array.Empty<float>();
    for (var frame = 0; frame < 3; frame++)
    {
        strongFrame = strongSignal.ToArray();
        autoProcessor.Apply(strongFrame, new SpectrumGainConfiguration(), timestamp);
        timestamp += Stopwatch.Frequency / 30;
    }
    var gainAfterStrongSignal = strongFrame[101] + 10;
    Assert(gainAfterStrongSignal is > 0 and < 8,
        "AUTO did not reduce gain quickly after a strong signal appeared.");

    weakFrame = weakSignal.ToArray();
    autoProcessor.Apply(weakFrame, new SpectrumGainConfiguration(), timestamp);
    var gainAfterWeakSignalReturns = weakFrame[101] + 40;
    Assert(gainAfterWeakSignalReturns > gainAfterStrongSignal && gainAfterWeakSignalReturns - gainAfterStrongSignal < 2,
        "AUTO did not increase gain smoothly after signal level fell.");
    timestamp += Stopwatch.Frequency / 30;

    autoProcessor.Reset();
    var signalAfterSourceChange = weakSignal.ToArray();
    autoProcessor.Apply(signalAfterSourceChange, new SpectrumGainConfiguration(), timestamp);
    Assert(signalAfterSourceChange[101] == -40,
        "AUTO gain state was not cleared when the audio source or channel changed.");

    var noSignal = Enumerable.Repeat(-100f, 2048).ToArray();
    for (var frame = 0; frame < 60; frame++)
    {
        autoProcessor.Apply(noSignal.ToArray(), new SpectrumGainConfiguration(), timestamp);
        timestamp += Stopwatch.Frequency / 30;
    }
    var signalAfterSilence = weakSignal.ToArray();
    autoProcessor.Apply(signalAfterSilence, new SpectrumGainConfiguration(), timestamp);
    Assert(signalAfterSilence[101] < -39,
        "AUTO did not promptly return to minimum gain after signal loss.");

    var cappedAutoProcessor = new SpectrumGainProcessor();
    timestamp = Stopwatch.Frequency;
    float[] cappedFrame = Array.Empty<float>();
    for (var frame = 0; frame < 300; frame++)
    {
        cappedFrame = weakSignal.ToArray();
        cappedAutoProcessor.Apply(
            cappedFrame, new SpectrumGainConfiguration(SpectrumGainMode.Auto, 6, 6), timestamp);
        timestamp += Stopwatch.Frequency / 30;
    }
    Assert(cappedFrame[101] > -34.1 && cappedFrame[101] < -33.9,
        "AUTO did not honor a reduced +6 dB maximum gain.");

    var manualProcessor = new SpectrumGainProcessor();
    var manual = Enumerable.Repeat(-40f, 32).ToArray();
    manualProcessor.Apply(manual, new SpectrumGainConfiguration(SpectrumGainMode.Manual, 6), Stopwatch.Frequency);
    Assert(manual.All(value => value == -34), "MANUAL +6 dB was not applied as a dB offset.");
    Array.Fill(manual, -40f);
    manualProcessor.Apply(manual, new SpectrumGainConfiguration(SpectrumGainMode.Manual, 30), Stopwatch.Frequency + 1);
    Assert(manual.All(value => value == -10), "MANUAL gain did not honor its +30 dB limit.");

    var bounded = new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 5f };
    manualProcessor.Apply(bounded, new SpectrumGainConfiguration(SpectrumGainMode.Manual, 6), Stopwatch.Frequency + 2);
    Assert(bounded.SequenceEqual(new[] { -94f, -94f, -94f, 0f }) && bounded.All(float.IsFinite),
        "Gain processing allowed non-finite or out-of-range values.");

    var sharedSpectrum = Enumerable.Repeat(-30f, 2048).ToArray();
    new SpectrumGainProcessor().Apply(
        sharedSpectrum, new SpectrumGainConfiguration(SpectrumGainMode.Manual, 6), Stopwatch.Frequency);
    var osdHeightFraction = (sharedSpectrum[0] + 100f) / 100f;
    var fpgaSpectrum = FpgaSpectrumProtocol.ResampleSpectrum(sharedSpectrum, 48000, 0, 4000);
    Assert(Math.Abs(osdHeightFraction - 0.76f) < 0.001f && fpgaSpectrum[0] == 194,
        "OSD and FPGA did not receive identical gain-adjusted dB data before FPGA quantization.");

    var settingsDirectory = Path.Combine(Path.GetTempPath(), "FTX1Control-SpectrumGain-" + Guid.NewGuid().ToString("N"));
    var settingsPath = Path.Combine(settingsDirectory, "settings.json");
    try
    {
        var store = new EncoderTuningSettingsStore(settingsPath);
        var defaults = store.Load();
        Assert(defaults.SpectrumGainMode == SpectrumGainMode.Auto
            && defaults.ManualSpectrumGainDb == 6
            && defaults.AutoSpectrumMaxGainDb == 18,
            "New spectrum gain settings do not use the requested defaults.");
        Directory.CreateDirectory(settingsDirectory);
        File.WriteAllText(settingsPath, "{}");
        var existingConfiguration = store.Load();
        Assert(existingConfiguration.SpectrumGainMode == SpectrumGainMode.Auto
            && existingConfiguration.ManualSpectrumGainDb == 6
            && existingConfiguration.AutoSpectrumMaxGainDb == 18,
            "An older settings file did not acquire the new spectrum gain defaults.");
        var savedSettings = new EncoderTuningSettings(
            SpectrumGainMode: SpectrumGainMode.Manual,
            ManualSpectrumGainDb: 12,
            AutoSpectrumMaxGainDb: 24);
        store.Save(savedSettings);
        Assert(store.Load() == savedSettings, "Spectrum gain settings did not round-trip.");
        Assert(!EncoderTuningSettingsStore.IsValid(savedSettings with { ManualSpectrumGainDb = 31 })
            && !EncoderTuningSettingsStore.IsValid(savedSettings with { SpectrumGainMode = (SpectrumGainMode)99 }),
            "Invalid spectrum gain settings were accepted.");
    }
    finally
    {
        if (File.Exists(settingsPath))
            File.Delete(settingsPath);
        if (Directory.Exists(settingsDirectory))
            Directory.Delete(settingsDirectory);
    }
}

static (CatSerialConnection Connection, SerialPort Port, List<string> Received) Create()
{
    var connection = new CatSerialConnection(new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path));
    var received = new List<string>();
    connection.AutoInformationReceived += value => { lock (received) received.Add(value); };
    connection.Connect("COM1", 4800);
    connection.EnableAutoInformation();
    return (connection, SerialPort.Last, received);
}

static async Task VerifyTransmitMeterAutoInformation()
{
    var (connection, port, received) = Create();
    using (connection)
    {
        foreach (var (frame, code, value, additional) in new[]
        {
            ("RM0097128", 0, 97, 128), ("RM1128000", 1, 128, 0), ("RM2065000", 2, 65, 0),
            ("RM4128000", 4, 128, 0), ("RM5097999", 5, 97, 999), ("RM6065001", 6, 65, 1)
        })
        {
            Assert(CatSerialConnection.TryParseMeterReading(frame, out var actualCode, out var actualValue, out var actualAdditional)
                && actualCode == code && actualValue == value && actualAdditional == additional,
                $"Valid meter frame {frame} was not parsed.");
        }
        foreach (var frame in new[] { "RM4128", "RM4256000", "RM4+01000", "RM5 97000", "RM6065x00", "RM60650000" })
            Assert(!CatSerialConnection.TryParseMeterReading(frame, out _, out _, out _),
                $"Invalid meter frame {frame} was accepted.");

        await port.Inject("RM4128");
        lock (received) Assert(received.Count == 0, "An incomplete CAT frame was dispatched.");
        await port.Inject("000;RM5097999;RM6065001;RM0097128;");
        lock (received)
            Assert(received.SequenceEqual(new[] { "RM0097128" }),
                "Unsolicited transmit meter frames were not suppressed or unrelated AI was lost.");
        Assert(port.Writes.SequenceEqual(new[] { "AI1;" }), "Receiving AI sent a meter request.");
    }

    (connection, port, received) = Create();
    using (connection)
    {
        var function = Task.Run(connection.ReadFuncKnobFunction);
        await WaitFor(() => port.Writes.Contains("SF0;"));
        await port.Inject("RM4001000;RM5002000;RM6003000;");
        Assert(!function.IsCompleted, "Unsolicited meters completed an unrelated CAT query.");
        await port.Inject("SF01;");
        Assert(await function == 1, "The FUNC query did not receive its response.");
        lock (received)
            Assert(received.Count == 0,
                "Unsolicited transmit meters or the query response were dispatched as AI.");
    }

    (connection, port, received) = Create();
    using (connection)
    {
        var readings = new List<string>();
        connection.TransmitMeterReceived += (frame, _) => { lock (readings) readings.Add(frame); };
        foreach (var (code, response) in new[] { (4, "RM4128000"), (5, "RM5097000"), (6, "RM6065000") })
        {
            var request = Task.Run(() => connection.RequestTransmitMeterReading(code, CancellationToken.None));
            await WaitFor(() => port.Writes.Contains($"RM{code};"));
            await port.Inject("BC01;RM1128000;");
            await port.Inject(response[..5]);
            Assert(!request.IsCompleted, "An incomplete meter response completed the query.");
            await port.Inject(response[5..] + ";");
            await request;
        }
        lock (readings)
            Assert(readings.SequenceEqual(new[] { "RM4128000", "RM5097000", "RM6065000" }),
                "Requested ALC, PO and SWR responses were not dispatched in order.");
        lock (received)
            Assert(received.SequenceEqual(new[] { "BC01", "RM1128000", "BC01", "RM1128000", "BC01", "RM1128000" }),
                "Unrelated AI was lost while polling transmit meters.");
        Assert(port.Writes.SequenceEqual(new[] { "AI1;", "RM4;", "RM5;", "RM6;" }),
            "Meter polling sent incorrect CAT requests.");
        using var cancellation = new CancellationTokenSource();
        var cancelled = Task.Run(() => connection.RequestTransmitMeterReading(4, cancellation.Token));
        await WaitFor(() => port.Writes.Count(write => write == "RM4;") == 2);
        cancellation.Cancel();
        await port.Inject("RM4001000;");
        try { await cancelled; throw new InvalidOperationException("The cancelled meter request completed successfully."); }
        catch (OperationCanceledException) { }
        lock (readings)
            Assert(readings.Count == 3, "A cancelled transmit meter response was dispatched.");
        var invalid = Task.Run(() => connection.RequestTransmitMeterReading(6, CancellationToken.None));
        await WaitFor(() => port.Writes.Count(write => write == "RM6;") == 2);
        await port.Inject("RM6256000;");
        try { await invalid; throw new InvalidOperationException("An invalid meter response was accepted."); }
        catch (InvalidDataException) { }
        lock (readings)
            Assert(readings.Count == 3, "An invalid transmit meter response was dispatched.");
    }

    var previousDiagnosticSetting = Environment.GetEnvironmentVariable("FTX1_CAT_METER_DIAGNOSTICS");
    Environment.SetEnvironmentVariable("FTX1_CAT_METER_DIAGNOSTICS", "1");
    try
    {
        var folder = Path.Combine(TestDiagnosticsRoot.Path, "meter-capture");
        Directory.CreateDirectory(folder);
        (connection, port, received) = Create();
        using (connection)
        {
            connection.Diagnostics.SetContinuousLogFolder(folder);
            await port.Inject(" RM4128");
            await port.Inject("000;RX;");
            var chunks = connection.Diagnostics.GetRecentEvents()
                .Where(entry => entry.Event == "meter.rx_chunk").ToArray();
            Assert(chunks.Select(entry => entry.Frame).SequenceEqual(new[] { " RM4128", "000;RX;" })
                && chunks.All(entry => entry.Direction == "RX" && entry.Source == "radio")
                && chunks[0].Sequence < chunks[1].Sequence,
                "Meter diagnostics did not preserve the exact received serial chunks and their order.");
            Assert(port.Writes.SequenceEqual(new[] { "AI1;" }),
                "Enabling meter diagnostics changed CAT traffic.");
        }
        var persistedChunks = Directory.GetFiles(folder, "CAT-session-*.jsonl")
            .SelectMany(File.ReadAllLines)
            .Select(line =>
            {
                using var document = System.Text.Json.JsonDocument.Parse(line);
                return document.RootElement.Clone();
            })
            .Where(entry => entry.GetProperty("event").GetString() == "meter.rx_chunk")
            .Select(entry => entry.GetProperty("frame").GetString()).ToArray();
        Assert(persistedChunks.SequenceEqual(new[] { " RM4128", "000;RX;" }),
            "Meter diagnostic serial chunks were not persisted intact.");
        foreach (var path in Directory.GetFiles(folder, "CAT-session-*.jsonl")) File.Delete(path);
        Directory.Delete(folder);
    }
    finally
    {
        Environment.SetEnvironmentVariable("FTX1_CAT_METER_DIAGNOSTICS", previousDiagnosticSetting);
    }
}

static FtxSpectrumFrame CreateSdrFrame(ulong centerHz, int bins, uint binWidthHz, byte[] samples, uint sequence = 1) =>
    new(1, 1, sequence, 1, sequence, centerHz, (uint)(bins * binWidthHz),
        (ushort)bins, samples, true);

static void TestWaterfallProtocol()
{
    Assert(FpgaWaterfallProtocol.CreateDisplayModeFrame(HdmiBottomPanelMode.AudioSpectrum)
            .SequenceEqual(Convert.FromHexString("A501100100A1"))
        && FpgaWaterfallProtocol.CreateDisplayModeFrame(HdmiBottomPanelMode.SdrWaterfall)
            .SequenceEqual(Convert.FromHexString("A501100101A6"))
        && FpgaWaterfallProtocol.CreateClearFrame().SequenceEqual(Convert.FromHexString("A501130003")),
        "Waterfall mode or clear frames differ from the documented vectors.");

    Assert(FpgaWaterfallProtocol.CreateOverlayFrame(0x0F, 0x50, 0x8000, -0x4000, 0x14000)
            .SequenceEqual(Convert.FromHexString("A501110E0F500080000000C0FFFF0040010043")),
        "The signed Q16.16 overlay frame differs from the documented vector.");
    var scale = FpgaWaterfallProtocol.CreateScaleFrame(1, "14.100 MHz", "14.200 MHz", "14.300 MHz");
    Assert(scale.SequenceEqual(Convert.FromHexString(
            "A5011237010000000A31342E313030204D487A2020202020200A31342E323030204D487A2020202020200A31342E333030204D487A202020202020C2")),
        "The scale frame differs from the documented vector.");
    Assert(SdrWaterfallPresenter.CreateScaleFrame(1, new SdrWaterfallRange(14_100_000, 14_300_000))
            .SequenceEqual(scale),
        "Scale labels were not derived from the actual range endpoints.");
    Assert(FpgaWaterfallProtocol.ToQ16_16(0) == 0
        && FpgaWaterfallProtocol.ToQ16_16(1) == 65536
        && FpgaWaterfallProtocol.ToQ16_16(-0.5) == -32768
        && FpgaWaterfallProtocol.ToQ16_16(1.5) == 98304,
        "Q16.16 coordinates were clamped to the visible range or encoded incorrectly.");

    Assert(FpgaSpectrumProtocol.CalculateCrc16(Encoding.ASCII.GetBytes("123456789")) == 0x29B1
        && FpgaSpectrumProtocol.CobsEncode(new byte[] { 0, 0x11, 0x22, 0, 0x33 })
            .SequenceEqual(new byte[] { 1, 3, 0x11, 0x22, 2, 0x33 }),
        "CRC-16/CCITT-FALSE or COBS failed its standard check vector.");

    var samples = new byte[FpgaWaterfallProtocol.SampleCount];
    var line = FpgaWaterfallProtocol.CreateLineFrame(1, 1, samples);
    var decoded = DecodeCobs(line.AsSpan(1, line.Length - 2));
    Assert(line.Length == 1169
        && line.AsSpan(0, 14).SequenceEqual(Convert.FromHexString("0006011186040102010101038004"))
        && line[0] == 0 && line[^1] == 0
        && decoded.Length == 1166
        && decoded[0] == 1 && decoded[1] == 0x11
        && decoded[2] == 0x86 && decoded[3] == 0x04
        && decoded[4] == 1 && decoded[6] == 1
        && decoded[10] == 0x80 && decoded[11] == 0x04
        && decoded.AsSpan(12, 1152).IndexOfAnyExcept((byte)0) < 0
        && FpgaSpectrumProtocol.CalculateCrc16(decoded.AsSpan(0, 1164)) == 0xF4BD
        && decoded[1164] == 0xBD && decoded[1165] == 0xF4,
        "The complete COBS/CRC-16 waterfall-line frame differs from the documented vector.");
    try
    {
        FpgaWaterfallProtocol.CreateLineFrame(0, 0, samples.AsSpan(1));
        throw new InvalidOperationException("A short waterfall line was accepted.");
    }
    catch (ArgumentException) { }
}

static void TestWaterfallProcessing()
{
    var levels = new SdrWaterfallLevels();
    var presenter = new SdrWaterfallPresenter();
    var data = new byte[2304];
    data[1000] = 255;
    var frame = CreateSdrFrame(14_200_000, data.Length, 1000, data);
    Assert(presenter.TrySelectRange(frame, 14_200_000, FpgaWaterfallProtocol.FullSdrRange, out var fullRange)
        && fullRange == new SdrWaterfallRange(13_048_000, 15_352_000),
        "Full SDR range did not follow the source data limits.");
    var output = new byte[FpgaWaterfallProtocol.SampleCount];
    SdrWaterfallPresenter.Resample(frame, fullRange, levels, output);
    Assert(output.Length == 1152 && output.Contains(byte.MaxValue),
        "Maximum aggregation did not retain a narrow signal while reducing bin count.");
    var connectLevels = new SdrWaterfallLevels(true);
    Array.Fill(data, (byte)90);
    data[1000] = 220;
    var identityMap = Enumerable.Range(0, 256).Select(i => (byte)i).ToArray();
    frame = frame with { SpectrumData = data };
    SdrWaterfallPresenter.Resample(frame, fullRange, connectLevels, output, identityMap);
    Assert(output[0] == 90 && output.Contains((byte)220),
        "SDRconnect FPGA resampling did not preserve calibrated background and narrow peaks.");

    data = new byte[2304];
    data[1152] = 255;
    data[1100] = 255;
    frame = CreateSdrFrame(1_000_000, data.Length, 1000, data);
    presenter = new SdrWaterfallPresenter();
    Assert(presenter.TrySelectRange(frame, 1_000_000, 20_000, out var croppedRange)
        && croppedRange == new SdrWaterfallRange(990_000, 1_010_000),
        "The selected HDMI width was not centered independently of OSD width.");
    SdrWaterfallPresenter.Resample(frame, croppedRange, levels, output);
    Assert(output.Contains(byte.MaxValue), "The selected spectrum crop lost its in-range signal.");
    data[1152] = 0;
    SdrWaterfallPresenter.Resample(frame with { SpectrumData = data }, croppedRange, levels, output);
    Assert(!output.Contains(byte.MaxValue),
        "A strong signal outside the selected HDMI crop leaked into the transmitted line.");

    var narrowData = Enumerable.Range(0, 576).Select(index => (byte)(100 + index / 6)).ToArray();
    var narrowFrame = CreateSdrFrame(14_200_000, narrowData.Length, 1000, narrowData);
    presenter = new SdrWaterfallPresenter();
    Assert(presenter.TrySelectRange(narrowFrame, 14_200_000, 500_000, out var interpolatedRange)
        && interpolatedRange.WidthHz == 500_000,
        "A width narrower than the available source was not applied.");
    Assert(presenter.TrySelectRange(narrowFrame, 14_200_000, 1_000_000, out var cappedRange)
        && cappedRange.WidthHz == 576_000,
        "A requested width larger than the source was not capped to available SDR data.");
    SdrWaterfallPresenter.Resample(narrowFrame, interpolatedRange, levels, output);
    Assert(output[100] < output[1000],
        "Interpolation did not preserve the increasing source signal across the output line.");
    Assert(!presenter.TrySelectRange(narrowFrame, 14_500_001, 20_000, out _),
        "An RF range outside the source data was treated as available.");

    presenter = new SdrWaterfallPresenter();
    Assert(presenter.TrySelectRange(narrowFrame, 14_200_000, 20_000, out var initial)
        && presenter.TrySelectRange(narrowFrame, 14_202_000, 20_000, out var stable)
        && stable == initial
        && presenter.TrySelectRange(narrowFrame, 14_210_000, 20_000, out var moved)
        && moved != initial,
        "Range tracking did not preserve a stable scope for small tuning or recenter when needed.");

    var overlayConfiguration = new HdmiWaterfallConfiguration(
        HdmiBottomPanelMode.SdrWaterfall, 20, 20_000, 150_000, '2',
        new ReceiverFilterOsdState(1200, -100_000), true, true, 50, 2000);
    var overlay = SdrWaterfallPresenter.CreateOverlayFrame(
        overlayConfiguration, new SdrWaterfallRange(100_000, 200_000));
    Assert(overlay[4] == 0x0F && overlay[5] == 128
        && BitConverter.ToInt32(overlay, 6) == 32768
        && BitConverter.ToInt32(overlay, 10) > 65536
        && BitConverter.ToInt32(overlay, 14) > BitConverter.ToInt32(overlay, 10),
        "Passband bounds outside the selected range were clipped or overlay flags were incorrect.");
    overlay = SdrWaterfallPresenter.CreateOverlayFrame(
        overlayConfiguration with { Filters = new ReceiverFilterOsdState(1200, 100_000) },
        new SdrWaterfallRange(100_000, 200_000));
    Assert(BitConverter.ToInt32(overlay, 10) < 0 && BitConverter.ToInt32(overlay, 14) < 0,
        "Passband bounds below the selected range were clipped.");

    var settingsDirectory = Path.Combine(Path.GetTempPath(), "FTX1Control-Waterfall-" + Guid.NewGuid().ToString("N"));
    var settingsPath = Path.Combine(settingsDirectory, "display.json");
    try
    {
        var store = new CallsignSerialSettingsStore(settingsPath);
        var defaults = store.Load();
        Assert(defaults.BottomPanelMode == HdmiBottomPanelMode.AudioSpectrum
            && defaults.WaterfallFramesPerSecond == 20
            && defaults.WaterfallWidthHz == 20_000
            && defaults.HdmiAutoOffMinutes == 0,
            "Existing or absent settings did not use backward-compatible audio and default waterfall values.");
        Directory.CreateDirectory(settingsDirectory);
        File.WriteAllText(settingsPath, "{}");
        Assert(store.Load().BottomPanelMode == HdmiBottomPanelMode.AudioSpectrum,
            "An old display settings file did not acquire the audio default.");
        var configured = defaults with
        {
            BottomPanelMode = HdmiBottomPanelMode.SdrWaterfall,
            WaterfallFramesPerSecond = 30,
            WaterfallWidthHz = 500_000,
            HdmiAutoOffMinutes = 60
        };
        store.Save(configured);
        Assert(store.Load() == configured
            && !CallsignSerialSettingsStore.IsValid(configured with { WaterfallFramesPerSecond = 21 })
            && !CallsignSerialSettingsStore.IsValid(configured with { WaterfallWidthHz = 12_000 })
            && !CallsignSerialSettingsStore.IsValid(configured with { HdmiAutoOffMinutes = 61 }),
            "Waterfall settings did not persist independently or reject invalid values.");
    }
    finally
    {
        if (File.Exists(settingsPath))
            File.Delete(settingsPath);
        if (Directory.Exists(settingsDirectory))
            Directory.Delete(settingsDirectory);
    }
}

static bool IsAsciiCommand(byte[] frame, byte command, byte? firstPayloadByte = null) =>
    frame.Length >= 5 && frame[0] == 0xA5 && frame[2] == command
    && (firstPayloadByte is null || frame[4] == firstPayloadByte);

static bool IsWaterfallLine(byte[] frame) =>
    frame.Length > 1000 && frame[0] == 0 && frame[^1] == 0;

static void TestMatrixRainGeometry()
{
    var generator = new TxMatrixWaterfall(23456);
    var image = new byte[1600][];
    for (var y = 0; y < image.Length; y++)
    {
        image[y] = new byte[FpgaWaterfallProtocol.SampleCount];
        generator.NextLine(image[y]);
    }
    var left = Enumerable.Range(0, 150).First(x =>
        image.Any(row => row[x] is >= 68 and <= 148));
    var glyphs = new System.Collections.Generic.HashSet<ulong>();
    var completeCharacters = 0;
    var continuedGradient = 0;
    var previousEnd = -1000;
    var previousIntensity = 0;
    var yPosition = 0;
    while (yPosition < image.Length)
    {
        bool IsInk(int y) => image[y].AsSpan(left, 10).ToArray().Any(pixel => pixel is >= 68 and <= 148);
        if (!IsInk(yPosition))
        {
            yPosition++;
            continue;
        }
        var start = yPosition;
        while (yPosition < image.Length && IsInk(yPosition))
            yPosition++;
        if (start == 0 || yPosition == image.Length)
            continue;
        Assert(yPosition - start == 14, "A Matrix character had missing or extra bitmap rows.");
        var intensity = image[start].AsSpan(left, 10).ToArray().Max();
        ulong glyph = 0;
        for (var y = 0; y < 14; y += 2)
        {
            for (var x = 0; x < 10; x += 2)
            {
                var pixel = image[start + y][left + x];
                var ink = pixel is >= 68 and <= 148;
                Assert(ink == (image[start + y + 1][left + x] is >= 68 and <= 148)
                    && ink == (image[start + y][left + x + 1] is >= 68 and <= 148)
                    && (!ink || (pixel == intensity
                        && image[start + y + 1][left + x] == intensity
                        && image[start + y][left + x + 1] == intensity)),
                    "A Matrix character changed shape or brightness within its bitmap.");
                glyph = (glyph << 1) | (ink ? 1UL : 0UL);
            }
        }
        if (start - previousEnd == 2)
        {
            Assert(intensity >= previousIntensity, "Rain did not brighten towards its head.");
            continuedGradient++;
        }
        else if (previousEnd >= 0)
            Assert(start - previousEnd >= 32, "Rain columns lacked the prepared gap between drops.");
        previousEnd = yPosition;
        previousIntensity = intensity;
        glyphs.Add(glyph);
        completeCharacters++;
    }
    Assert(completeCharacters > 30 && glyphs.Count > 10 && continuedGradient > 15,
        "Matrix rain lacked distinct characters or a continuous brightness gradient.");
}

static async Task TestTxWaterfallTransitions()
{
    TestMatrixRainGeometry();
    var bitmap = new TxMatrixWaterfall(12345);
    var duplicate = new TxMatrixWaterfall(12345);
    var rows = new byte[180][];
    var repeat = new byte[FpgaWaterfallProtocol.SampleCount];
    for (var index = 0; index < rows.Length; index++)
    {
        rows[index] = new byte[FpgaWaterfallProtocol.SampleCount];
        bitmap.NextLine(rows[index]);
        duplicate.NextLine(repeat);
        Assert(rows[index].SequenceEqual(repeat), "A seeded TX waterfall was not reproducible.");
    }
    Assert(rows.All(row => row.Any(pixel => pixel is >= 6 and <= 22)
            && row.Any(pixel => pixel is >= 68 and <= 148))
        && rows.All(row => row.Count(pixel => pixel is >= 68 and <= 148) < 400)
        && rows.Skip(42).Take(48).All(row => !row.Contains((byte)172))
        && rows.Take(90).Zip(rows.Skip(90)).All(pair =>
            pair.First.Select(pixel => pixel == 172).SequenceEqual(pair.Second.Select(pixel => pixel == 172)))
        && rows.Take(90).Zip(rows.Skip(90)).Any(pair => !pair.First.SequenceEqual(pair.Second)),
        "Matrix background, rain density or repeating text mask was incorrect.");
    var rainIntensities = rows.SelectMany(row => row).Where(pixel => pixel is >= 68 and <= 148).Distinct().Count();
    Assert(rainIntensities >= 20 && rows.SelectMany(row => row).Max() == 172,
        "The rain did not have a varied gradient below the green message intensity.");
    var expected = new[]
    {
        "11110 11111 11111 00000 01110 10001 00000 00000 00000 11111 10001 00000 01110 10001 00000 11110 11110 01110 01110 11110 11111 01111 01111",
        "10001 00100 00100 00000 10001 11001 00000 00000 00000 00100 10001 00000 00100 11001 00000 10001 10001 10001 10001 10001 10000 10000 10000",
        "10001 00100 00100 00000 10001 10101 00000 00000 00000 00100 01010 00000 00100 10101 00000 10001 10001 10001 10000 10001 10000 10000 10000",
        "11110 00100 00100 00000 10001 10011 00000 11111 00000 00100 00100 00000 00100 10011 00000 11110 11110 10001 10111 11110 11110 01110 01110",
        "10000 00100 00100 00000 10001 10001 00000 00000 00000 00100 01010 00000 00100 10001 00000 10000 10100 10001 10001 10100 10000 00001 00001",
        "10000 00100 00100 00000 10001 10001 00000 00000 00000 00100 10001 00000 00100 10001 00000 10000 10010 10001 10001 10010 10000 00001 00001",
        "10000 00100 00100 00000 01110 10001 00000 00000 00000 00100 10001 00000 01110 10001 00000 10000 10001 01110 01111 10001 11111 11110 11110"
    };
    var start = (FpgaWaterfallProtocol.SampleCount - 23 * 6 * 6) / 2;
    for (var y = 0; y < 7; y++)
    {
        var glyphs = expected[y].Split(' ');
        for (var character = 0; character < glyphs.Length; character++)
            for (var x = 0; x < 5; x++)
                for (var dy = 0; dy < 6; dy++)
                    for (var dx = 0; dx < 6; dx++)
                        Assert(rows[(6 - y) * 6 + dy][start + (character * 6 + x) * 6 + dx]
                            == 172 == (glyphs[character][x] == '1'),
                            "TX waterfall bitmap did not spell the expected message.");
    }

    foreach (var mode in new[] { HdmiBottomPanelMode.AudioSpectrum, HdmiBottomPanelMode.SdrWaterfall })
    foreach (var sdrAvailable in new[] { false, true })
    {
        SerialPort.AvailablePorts = new[] { "COM12" };
        using var display = new CallsignSerialConnection();
        var config = FpgaSpectrumProtocol.CreateConfiguration(true, '2', null);
        var waterfall = new HdmiWaterfallConfiguration(mode, 30, 20_000, 14_200_000, '2',
            null, true, true, 15, 500);
        var levels = new SdrWaterfallLevels();
        var samples = Enumerable.Repeat((byte)100, 2304).ToArray();
        void Update(bool transmitting) => display.Update("COM12", 3000000, "K1ABC", 14_200_000,
            spectrumConfiguration: config, isTransmitting: transmitting, waterfallConfiguration: waterfall);
        Update(false);
        await WaitFor(() => SerialPort.Last is { IsOpen: true }
            && SerialPort.Last.ByteWrites.Any(item => IsAsciiCommand(item, 0x10, 0)));
        var port = SerialPort.Last;
        if (sdrAvailable)
        {
            display.SubmitWaterfallFrame(CreateSdrFrame(14_200_000, samples.Length, 1000, samples), levels);
            if (mode == HdmiBottomPanelMode.SdrWaterfall)
                await WaitFor(() => port.ByteWrites.Any(IsWaterfallLine));
        }
        if (!sdrAvailable)
            display.SetAlert("NO SDR DATA", new FrequencyColor(255, 165, 0), false);
        var txStart = port.ByteWrites.Length;
        Update(true);
        await WaitFor(() => port.ByteWrites.Skip(txStart).Any(item => IsAsciiCommand(item, 0x10, 1))
            && port.ByteWrites.Skip(txStart).Count(IsWaterfallLine) >= 3);
        var txWrites = port.ByteWrites.Skip(txStart).ToArray();
        var scale = txWrites.First(item => IsAsciiCommand(item, 0x12));
        var rangeId = BitConverter.ToUInt32(scale, 4);
        Assert(txWrites.Any(item => item.SequenceEqual(FpgaWaterfallProtocol.CreateOverlayFrame(0, 0, 0, 0, 0)))
            && rangeId != 0 && scale[8] == 0 && scale[25] == 0 && scale[42] == 0,
            "TX did not initialize a separate unlabelled waterfall without RF overlays.");
        if (!sdrAvailable)
        {
            await Task.Delay(5300);
            Assert(port.ByteWrites.Skip(txStart).Count(IsWaterfallLine) > 100
                && !port.ByteWrites.Skip(txStart).Any(item => IsAsciiCommand(item, 0x10, 0)),
                "Missing SDR data interrupted TX waterfall after the fallback timeout.");
        }
        ushort sequence = 0;
        foreach (var packet in port.ByteWrites.Skip(txStart).Where(IsWaterfallLine))
        {
            var decoded = DecodeCobs(packet.AsSpan(1, packet.Length - 2));
            Assert(BitConverter.ToUInt32(decoded, 6) == rangeId
                && BitConverter.ToUInt16(decoded, 4) == sequence
                && decoded.AsSpan(12, repeat.Length).ToArray().Select(pixel => pixel == 172)
                    .SequenceEqual(rows[sequence % 90].Select(pixel => pixel == 172))
                && decoded.AsSpan(12, repeat.Length).ToArray().Any(pixel => pixel is >= 68 and <= 148),
                "TX sent an invalid, missing or duplicated Matrix waterfall line.");
            sequence++;
        }
        var rxStart = port.ByteWrites.Length;
        Update(false);
        if (sdrAvailable)
            display.SubmitWaterfallFrame(CreateSdrFrame(14_200_000, samples.Length, 1000, samples, 2), levels);
        if (mode == HdmiBottomPanelMode.SdrWaterfall && sdrAvailable)
        {
            await WaitFor(() => port.ByteWrites.Skip(rxStart).Any(item => IsAsciiCommand(item, 0x10, 1))
                && port.ByteWrites.Skip(rxStart).Any(IsWaterfallLine));
            Assert(!port.ByteWrites.Skip(rxStart).Any(item => IsAsciiCommand(item, 0x10, 0)),
                "RX unnecessarily switched to audio despite a fresh SDR source.");
            var rxLine = port.ByteWrites.Skip(rxStart).Last(IsWaterfallLine);
            var decoded = DecodeCobs(rxLine.AsSpan(1, rxLine.Length - 2));
            Assert(BitConverter.ToUInt32(decoded, 6) != rangeId
                && decoded.AsSpan(12, FpgaWaterfallProtocol.SampleCount).ToArray().Distinct().Count() == 1,
                "RX did not restore the real SDR source and its range.");
        }
        else
        {
            await WaitFor(() => port.ByteWrites.Skip(rxStart).Any(item => IsAsciiCommand(item, 0x10, 0)));
            var spectrumStart = port.ByteWrites.Length;
            display.SubmitSpectrum(Enumerable.Repeat(-40f, 512).ToArray(), 48000, Stopwatch.GetTimestamp());
            await WaitFor(() => port.ByteWrites.Skip(spectrumStart).Any(item =>
            {
                if (!IsWaterfallLine(item)) return false;
                var decoded = DecodeCobs(item.AsSpan(1, item.Length - 2));
                return decoded[1] == 0x01;
            }));
            var count = port.ByteWrites.Count(IsWaterfallLine);
            await Task.Delay(150);
            Assert(port.ByteWrites.Count(IsWaterfallLine) == count,
                "Synthetic waterfall lines continued after returning to RX.");
        }
        Assert(waterfall.Mode == mode, "TX changed the user's selected panel mode.");
        display.Update(null, 3000000, null, null, spectrumConfiguration: config,
            waterfallConfiguration: waterfall);
        await WaitFor(() => !port.IsOpen);
        SerialPort.AvailablePorts = Array.Empty<string>();
    }
}

static async Task TestWaterfallSerialIntegration()
{
    SerialPort.AvailablePorts = new[] { "COM12" };
    using var display = new CallsignSerialConnection();
    var config = FpgaSpectrumProtocol.CreateConfiguration(true, '2', null);
    var waterfallConfiguration = new HdmiWaterfallConfiguration(
        HdmiBottomPanelMode.SdrWaterfall, 20, 20_000, 14_200_000, '2',
        new ReceiverFilterOsdState(1200, 0), true, true, 15, 500);
    display.Update("COM12", 3000000, "K1ABC", 14_200_000,
        spectrumConfiguration: config, waterfallConfiguration: waterfallConfiguration);
    await WaitFor(() => SerialPort.Last is { IsOpen: true }
        && SerialPort.Last.ByteWrites.Any(frame => IsAsciiCommand(frame, 0x10, 0)));
    var port = SerialPort.Last;
    var levels = new SdrWaterfallLevels();
    var samples = new byte[2304];
    var frame = CreateSdrFrame(14_200_000, samples.Length, 1000, samples);
    display.SubmitWaterfallFrame(frame, levels);
    await WaitFor(() => port.ByteWrites.Any(IsWaterfallLine));
    var firstWrites = port.ByteWrites;
    var scaleIndex = Array.FindIndex(firstWrites, item => IsAsciiCommand(item, 0x12));
    var overlayIndex = Array.FindIndex(firstWrites, item => IsAsciiCommand(item, 0x11));
    var waterfallModeIndex = Array.FindIndex(firstWrites, item => IsAsciiCommand(item, 0x10, 1));
    var lineIndex = Array.FindIndex(firstWrites, IsWaterfallLine);
    Assert(scaleIndex >= 0 && overlayIndex > scaleIndex && waterfallModeIndex > overlayIndex
        && lineIndex > waterfallModeIndex,
        $"Waterfall initialization order was incorrect: scale={scaleIndex}, overlay={overlayIndex}, "
        + $"mode={waterfallModeIndex}, line={lineIndex}; frames={string.Join("|", firstWrites.Select(item => item.Length > 2 && item[0] == 0xA5 ? item[2].ToString("X2") : item.Length > 1000 ? "LINE" : "other"))}");
    var unchangedRange = new SdrWaterfallRange(14_190_000, 14_210_000);
    var clearsBeforeModeChange = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x13));
    var linesBeforeModeChange = port.ByteWrites.Count(IsWaterfallLine);
    waterfallConfiguration = waterfallConfiguration with { ModeCode = '1' };
    var lsbOverlay = SdrWaterfallPresenter.CreateOverlayFrame(waterfallConfiguration, unchangedRange);
    display.Update("COM12", 3000000, "K1ABC", 14_200_000,
        spectrumConfiguration: config, waterfallConfiguration: waterfallConfiguration);
    await WaitFor(() => port.ByteWrites.Any(item => item.SequenceEqual(lsbOverlay)));
    Assert(port.ByteWrites.Count(item => IsAsciiCommand(item, 0x13)) == clearsBeforeModeChange
        && port.ByteWrites.Count(IsWaterfallLine) == linesBeforeModeChange,
        "Changing modulation without new RF data cleared history or required another waterfall line.");

    waterfallConfiguration = waterfallConfiguration with
    {
        Filters = new ReceiverFilterOsdState(1200, 200)
    };
    var shiftedLsbOverlay = SdrWaterfallPresenter.CreateOverlayFrame(waterfallConfiguration, unchangedRange);
    display.Update("COM12", 3000000, "K1ABC", 14_200_000,
        spectrumConfiguration: config, waterfallConfiguration: waterfallConfiguration);
    await WaitFor(() => port.ByteWrites.Any(item => item.SequenceEqual(shiftedLsbOverlay)));
    Assert(port.ByteWrites.Count(item => IsAsciiCommand(item, 0x13)) == clearsBeforeModeChange
        && port.ByteWrites.Count(IsWaterfallLine) == linesBeforeModeChange,
        "Changing SHIFT without changing the RF scope cleared history or required another waterfall line.");

    var sequence = 2u;
    var audioModesBeforeGap = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0));
    var scalesBeforeGap = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x12));
    await Task.Delay(750);
    Assert(port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0)) == audioModesBeforeGap,
        "A short source-data gap switched the bottom panel to audio.");
    var linesBeforeGapRecovery = port.ByteWrites.Count(IsWaterfallLine);
    display.SubmitWaterfallFrame(
        CreateSdrFrame(14_200_000, samples.Length, 1000, samples, sequence++), levels);
    await WaitFor(() => port.ByteWrites.Count(IsWaterfallLine) > linesBeforeGapRecovery);
    var linesAfterGapRecovery = port.ByteWrites.Count(IsWaterfallLine);
    Assert(port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0)) == audioModesBeforeGap
        && port.ByteWrites.Count(item => IsAsciiCommand(item, 0x12)) == scalesBeforeGap,
        "A short data gap caused a mode switch or an unnecessary scale reset.");
    await Task.Delay(100);
    Assert(port.ByteWrites.Count(IsWaterfallLine) == linesAfterGapRecovery,
        "The same SDR frame was retransmitted as multiple waterfall lines.");

    waterfallConfiguration = waterfallConfiguration with { FramesPerSecond = 5 };
    display.Update("COM12", 3000000, "K1ABC", 14_200_000,
        spectrumConfiguration: config, waterfallConfiguration: waterfallConfiguration);
    for (var index = 0; index < 15; index++)
    {
        display.SubmitWaterfallFrame(
            CreateSdrFrame(14_200_000, samples.Length, 1000, samples, sequence++), levels);
        await Task.Delay(20);
    }
    await Task.Delay(300);
    Assert(port.ByteWrites.Count(IsWaterfallLine) is >= 2 and <= 4,
        "The configured line rate was not enforced with latest-frame coalescing.");

    var scalesBeforeFastTuning = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x12));
    var audioModesBeforeFastTuning = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0));
    for (var index = 1; index <= 5; index++)
    {
        var frequency = 14_200_000L + index * 100_000;
        waterfallConfiguration = waterfallConfiguration with { ReceiveFrequencyHz = frequency };
        display.Update("COM12", 3000000, "K1ABC", (int)frequency,
            spectrumConfiguration: config, waterfallConfiguration: waterfallConfiguration);
        display.SubmitWaterfallFrame(
            CreateSdrFrame((ulong)frequency, samples.Length, 1000, samples, sequence++), levels);
        await Task.Delay(15);
    }
    await Task.Delay(300);
    Assert(port.ByteWrites.Count(item => IsAsciiCommand(item, 0x12)) - scalesBeforeFastTuning <= 1,
        "Rapid tuning queued multiple outdated RF scale changes.");
    Assert(port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0)) == audioModesBeforeFastTuning,
        "Rapid range updates caused unnecessary audio-mode transitions.");

    var scalesBeforeSdrunoRangeChange = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x12));
    var audioModesBeforeSdrunoRangeChange = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0));
    var waterfallModesBeforeSdrunoRangeChange = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 1));
    waterfallConfiguration = waterfallConfiguration with { ReceiveFrequencyHz = 16_000_000 };
    display.Update("COM12", 3000000, "K1ABC", 16_000_000,
        spectrumConfiguration: config, waterfallConfiguration: waterfallConfiguration);
    var linesDuringInvalidScope = port.ByteWrites.Count(IsWaterfallLine);
    await Task.Delay(200);
    Assert(port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0)) == audioModesBeforeSdrunoRangeChange,
        "A temporary SDRuno scope mismatch switched the HDMI panel to audio.");
    Assert(port.ByteWrites.Count(IsWaterfallLine) == linesDuringInvalidScope,
        "Waterfall lines from the previous SDRuno scope were sent during a range transition.");
    var linesBeforeNewSdrunoRange = port.ByteWrites.Count(IsWaterfallLine);
    var newSdrunoRangeFrame = CreateSdrFrame(16_000_000, samples.Length, 1000, samples, sequence++);
    Assert(new SdrWaterfallPresenter().TrySelectRange(
            newSdrunoRangeFrame, 16_000_000, waterfallConfiguration.WidthHz, out _),
        "The SDRuno test frame did not cover its selected receive frequency.");
    display.SubmitWaterfallFrame(newSdrunoRangeFrame, levels);
    try
    {
        await WaitFor(() => port.ByteWrites.Count(item => IsAsciiCommand(item, 0x12))
            > scalesBeforeSdrunoRangeChange);
    }
    catch (TimeoutException exception)
    {
        var frames = string.Join("|", port.ByteWrites.Select(item =>
            item.Length > 2 && item[0] == 0xA5 ? item[2].ToString("X2")
            : IsWaterfallLine(item) ? "LINE" : "other"));
        throw new InvalidOperationException(
            $"SDRuno scope did not update: scale-before={scalesBeforeSdrunoRangeChange}, "
            + $"scale-now={port.ByteWrites.Count(item => IsAsciiCommand(item, 0x12))}, "
            + $"audio={port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0))}, frames={frames}",
            exception);
    }
    await WaitFor(() => port.ByteWrites.Count(IsWaterfallLine) > linesBeforeNewSdrunoRange);
    Assert(port.ByteWrites.Count(item => IsAsciiCommand(item, 0x12))
        <= scalesBeforeSdrunoRangeChange + 2,
        "A pending SDRuno range change produced more than one extra scale update.");
    Assert(port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0)) == audioModesBeforeSdrunoRangeChange
        && port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 1)) == waterfallModesBeforeSdrunoRangeChange,
        "A recovered SDRuno scope caused redundant display-mode commands.");

    var scalesBeforeWidthChange = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x12));
    waterfallConfiguration = waterfallConfiguration with
    {
        WidthHz = 5_000,
        ReceiveFrequencyHz = 14_700_000
    };
    display.Update("COM12", 3000000, "K1ABC", 14_700_000,
        spectrumConfiguration: config, waterfallConfiguration: waterfallConfiguration);
    var linesBeforeWidthChange = port.ByteWrites.Count(IsWaterfallLine);
    var widthChangeFrame = CreateSdrFrame(14_700_000, samples.Length, 1000, samples, sequence++);
    display.SubmitWaterfallFrame(widthChangeFrame, levels);
    await WaitFor(() => port.ByteWrites.Count(item => IsAsciiCommand(item, 0x12)) == scalesBeforeWidthChange + 1
        && port.ByteWrites.Count(IsWaterfallLine) > linesBeforeWidthChange);

    var clearsBeforeAudio = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x13));
    waterfallConfiguration = waterfallConfiguration with { Mode = HdmiBottomPanelMode.AudioSpectrum };
    display.Update("COM12", 3000000, "K1ABC", 14_700_000,
        spectrumConfiguration: config, waterfallConfiguration: waterfallConfiguration);
    await WaitFor(() => port.ByteWrites.Any(item => IsAsciiCommand(item, 0x10, 0))
        && port.ByteWrites.Count(item => IsAsciiCommand(item, 0x13)) == clearsBeforeAudio);
    var linesBeforeAudioFrame = port.ByteWrites.Count(IsWaterfallLine);
    display.SubmitWaterfallFrame(
        CreateSdrFrame(14_700_000, samples.Length, 1000, samples, sequence++), levels);
    await Task.Delay(100);
    Assert(port.ByteWrites.Count(IsWaterfallLine) == linesBeforeAudioFrame
        && port.ByteWrites.Count(item => IsAsciiCommand(item, 0x13)) == clearsBeforeAudio,
        "Audio mode sent RF lines or cleared the retained waterfall history.");

    waterfallConfiguration = waterfallConfiguration with { Mode = HdmiBottomPanelMode.SdrWaterfall };
    display.Update("COM12", 3000000, "K1ABC", 14_700_000,
        spectrumConfiguration: config, waterfallConfiguration: waterfallConfiguration);
    var linesBeforeResume = port.ByteWrites.Count(IsWaterfallLine);
    var restoredFrame = CreateSdrFrame(14_700_000, samples.Length, 1000, samples, sequence++);
    display.SubmitWaterfallFrame(restoredFrame, levels);
    try
    {
        await WaitFor(() => port.ByteWrites.Any(item => IsAsciiCommand(item, 0x10, 1))
            && port.ByteWrites.Count(IsWaterfallLine) > linesBeforeResume);
    }
    catch (TimeoutException exception)
    {
        var frames = string.Join("|", port.ByteWrites.Select(item =>
            item.Length > 2 && item[0] == 0xA5 ? item[2].ToString("X2")
            : IsWaterfallLine(item) ? "LINE" : "other"));
        throw new InvalidOperationException(
            $"Waterfall did not resume; lines-before={linesBeforeResume}, lines-now={port.ByteWrites.Count(IsWaterfallLine)}, "
            + $"frames={frames}", exception);
    }
    var lineCountBeforeLoss = port.ByteWrites.Count(IsWaterfallLine);
    var audioModesBeforeLoss = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0));
    var clearsBeforeLoss = port.ByteWrites.Count(item => IsAsciiCommand(item, 0x13));
    var duplicateFrame = restoredFrame;
    for (var index = 0; index < 6
        && port.ByteWrites.Count(item => IsAsciiCommand(item, 0x13)) == clearsBeforeLoss; index++)
    {
        await Task.Delay(100);
        display.SubmitWaterfallFrame(duplicateFrame, levels);
    }
    await Task.Delay(4100);
    Assert(port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0)) == audioModesBeforeLoss,
        "A real SDR loss fell back to audio before five seconds.");
    await Task.Delay(600);
    Assert(port.ByteWrites.Any(item => IsAsciiCommand(item, 0x13))
        && port.ByteWrites.Count(item => IsAsciiCommand(item, 0x10, 0)) > audioModesBeforeLoss,
        "A sustained SDR loss did not fall back to audio after five seconds.");
    Assert(port.ByteWrites.Count(IsWaterfallLine) == lineCountBeforeLoss,
        "The transmitter repeated the last RF line while the SDRuno stream was lost.");

    display.SubmitWaterfallFrame(
        CreateSdrFrame(14_700_000, samples.Length, 1000, samples, sequence++), levels);
    await WaitFor(() => port.ByteWrites.Any(item => IsAsciiCommand(item, 0x10, 1))
        && port.ByteWrites.Count(IsWaterfallLine) > lineCountBeforeLoss);

    SerialPort.AvailablePorts = Array.Empty<string>();
    port.LoseConnection();
    await WaitFor(() => !port.IsOpen);
    SerialPort.AvailablePorts = new[] { "COM12" };
    display.Update("COM12", 3000000, "K1ABC", 14_700_000,
        spectrumConfiguration: config, waterfallConfiguration: waterfallConfiguration);
    display.SubmitWaterfallFrame(
        CreateSdrFrame(14_700_000, samples.Length, 1000, samples, sequence++), levels);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, port)
        && SerialPort.Last.ByteWrites.Any(item => IsAsciiCommand(item, 0x12))
        && SerialPort.Last.ByteWrites.Any(IsWaterfallLine));
    var reconnectedPort = SerialPort.Last;
    var reconnectScale = Array.FindIndex(reconnectedPort.ByteWrites, item => IsAsciiCommand(item, 0x12));
    var reconnectOverlay = Array.FindIndex(reconnectedPort.ByteWrites, item => IsAsciiCommand(item, 0x11));
    var reconnectMode = Array.FindIndex(reconnectedPort.ByteWrites, item => IsAsciiCommand(item, 0x10, 1));
    var reconnectLine = Array.FindIndex(reconnectedPort.ByteWrites, IsWaterfallLine);
    Assert(reconnectScale >= 0 && reconnectOverlay > reconnectScale
        && reconnectMode > reconnectOverlay && reconnectLine > reconnectMode,
        "Reinitialization did not resend a complete ordered waterfall configuration.");
    display.Update(null, 3000000, null, null, spectrumConfiguration: config,
        waterfallConfiguration: waterfallConfiguration);
    await WaitFor(() => !reconnectedPort.IsOpen);
    SerialPort.AvailablePorts = Array.Empty<string>();
}

{
    SerialPort.AvailablePorts = new[] { "COM12" };
    var display = new CallsignSerialConnection();
    var statusSettings = new HdmiStatusPanelSettings(
        Enabled: true, FieldCount: 5,
        ParameterIds: HdmiStatusPanelCatalog.DefaultIds.ToArray(),
        AutoScale: true, AutoShortenLabels: true,
        LabelScale: 2, ValueScale: 4,
        LeftMargin: 16, RightMargin: 16, TopMargin: 16,
        VerticalGap: 8, HorizontalGap: 16,
        LayoutMode: HdmiStatusLayoutMode.Equal);
    var snapshot = new HdmiStatusPanelSnapshot(
        "50 W", "USB", true, 8, true, 25, 45, 0.5m, 0,
        30, 20, 5, 4, 2400, 100, true, 200,
        true, 300, false, null, null);
    var spectrumConfiguration = FpgaSpectrumProtocol.CreateConfiguration(true, '2', null);
    bool IsVisibleStatusFrame(byte[] frame)
    {
        if (frame.Length < 4 || frame[0] != 0 || frame[^1] != 0) return false;
        var packet = DecodeCobs(frame.AsSpan(1, frame.Length - 2));
        return packet.Length >= 12 && packet[0] == 1 && packet[1] == 0x20
            && packet[6] == 1 && packet[7] == 1 && packet[8] == 10;
    }

    try
    {
        display.SetAlert("HI-SWR", new FrequencyColor(0xFF, 0x40, 0x40), true);
        display.Update("COM12", 3_000_000, "K1ABC", 7_100_000,
            spectrumConfiguration: spectrumConfiguration,
            statusPanelSettings: statusSettings, statusPanelSnapshot: snapshot);
        await WaitFor(() => SerialPort.Last is { IsOpen: true }
            && SerialPort.Last.ByteWrites.Any(IsVisibleStatusFrame)
            && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateAlertFrame("HI-SWR"))));
        var port = SerialPort.Last;
        var clearFrame = Convert.FromHexString("A501140068");
        Assert(CallsignSerialConnection.CreateClearAllFrame().SequenceEqual(clearFrame),
            "CLEAR_ALL does not match the command and CRC expected by the protocol.");
        var lifecycle = new ConcurrentQueue<string>();
        port.LifecycleEvent = operation =>
        {
            lifecycle.Enqueue(operation + (port.IsOpen ? ":open" : ":closed"));
            if (operation == "write" && port.ByteWrites[^1].SequenceEqual(clearFrame))
            {
                display.Update("COM12", 3_000_000, "K2XYZ", 14_200_000,
                    statusPanelSettings: statusSettings, statusPanelSnapshot: snapshot);
                display.SetAlert("NEW ALERT", new FrequencyColor(0xFF, 0, 0), true);
                display.RequestResend();
                display.SubmitSpectrum(new float[2048], 48000, Stopwatch.GetTimestamp());
                display.SubmitWaterfallFrame(CreateSdrFrame(7_100_000, 2304, 1000, new byte[2304]),
                    new SdrWaterfallLevels());
            }
        };
        display.Dispose();
        await DisplayWorker(display);
        var writes = port.AllByteWrites;
        var offFrame = FpgaWaterfallProtocol.CreateDisplayEnableFrame(false);
        Assert(!port.IsOpen && writes.Count(frame => frame.SequenceEqual(clearFrame)) == 1
            && writes[^1].SequenceEqual(offFrame),
            "Shutdown did not clear the display once and end with HDMI OFF.");
        Assert(lifecycle.TakeLast(5).SequenceEqual(new[]
            { "write:open", "flush:open", "write:open", "flush:open", "close:open" }),
            "CLEAR_ALL and HDMI OFF were not flushed before closing the open port.");
        var worker = (Task)typeof(CallsignSerialConnection).GetField("_worker",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(display)!;
        Assert(worker.IsCompletedSuccessfully, "The shutdown worker did not complete successfully.");

        display.Dispose();
        display.Update("COM12", 3_000_000, "K1ABC", 7_100_000,
            statusPanelSettings: statusSettings, statusPanelSnapshot: snapshot);
        Assert(port.AllByteWrites.Length == writes.Length && lifecycle.Last() == "close:open",
            "Repeated shutdown or an update restarted status-panel output.");

        using var reactivated = new CallsignSerialConnection();
        reactivated.Update("COM12", 3_000_000, "K1ABC", 7_100_000,
            statusPanelSettings: statusSettings, statusPanelSnapshot: snapshot);
        await WaitFor(() => !ReferenceEquals(SerialPort.Last, port)
            && SerialPort.Last.IsOpen
            && SerialPort.Last.ByteWrites.Any(IsVisibleStatusFrame)
            && SerialPort.Last.ByteWrites.Any(frame =>
                frame.SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))));
        var reactivatedPort = SerialPort.Last;
        reactivated.Dispose();
        await DisplayWorker(reactivated);
        var reactivatedWrites = reactivatedPort.AllByteWrites;
        Assert(!reactivatedPort.IsOpen
            && reactivatedWrites.Count(frame => frame.SequenceEqual(clearFrame)) == 1
            && reactivatedWrites[^1].SequenceEqual(offFrame),
            "Reactivated display did not clear once and send HDMI OFF on shutdown.");
        reactivated.Dispose();
        Assert(reactivatedPort.AllByteWrites.Length == reactivatedWrites.Length,
            "Repeated shutdown cleared the reactivated display more than once.");
    }
    finally
    {
        display.Dispose();
        SerialPort.AvailablePorts = Array.Empty<string>();
    }
}

{
    TestSpectrumGain();
    TestWaterfallProtocol();
    TestWaterfallProcessing();
    await TestWaterfallSerialIntegration();
    Assert(FpgaSpectrumProtocol.CalculateCrc16(Encoding.ASCII.GetBytes("123456789")) == 0x29B1,
        "CRC-16/CCITT-FALSE failed its standard check vector.");
    Assert(FpgaSpectrumProtocol.CobsEncode(new byte[] { 0, 0x11, 0x22, 0, 0x33 })
            .SequenceEqual(new byte[] { 1, 3, 0x11, 0x22, 2, 0x33 }),
        "COBS encoding does not match the protocol test vector.");

    var testAmplitudes = Enumerable.Range(0, FpgaSpectrumProtocol.PointCount)
        .Select(index => (byte)(index & 0xff)).ToArray();
    var spectrumPacket = FpgaSpectrumProtocol.CreateSpectrumPacket(testAmplitudes, 0x1234);
    Assert(spectrumPacket.Length == 1039 && spectrumPacket[0] == 0 && spectrumPacket[^1] == 0
        && Convert.ToHexString(SHA256.HashData(spectrumPacket)).Equals(
            "79B3F10DD681B62059F17481CD10ACA0E490F88221D0C29122E8382E51CF246A",
            StringComparison.Ordinal),
        "Complete spectrum packet differs from the Python hardware-test reference.");
    var decodedSpectrum = DecodeCobs(spectrumPacket.AsSpan(1, spectrumPacket.Length - 2));
    Assert(decodedSpectrum.Length == 1032 && decodedSpectrum[0] == 1 && decodedSpectrum[1] == 1
        && decodedSpectrum[2] == 0 && decodedSpectrum[3] == 4
        && decodedSpectrum[4] == 0x34 && decodedSpectrum[5] == 0x12
        && decodedSpectrum.AsSpan(6, 1024).SequenceEqual(testAmplitudes)
        && FpgaSpectrumProtocol.CalculateCrc16(decodedSpectrum.AsSpan(0, 1030)) == 0x5140
        && decodedSpectrum[1030] == (byte)FpgaSpectrumProtocol.CalculateCrc16(decodedSpectrum.AsSpan(0, 1030))
        && decodedSpectrum[1031] == (byte)(FpgaSpectrumProtocol.CalculateCrc16(decodedSpectrum.AsSpan(0, 1030)) >> 8),
        "Binary packet fields, little-endian order, payload, or CRC are incorrect.");

    var constantSpectrum = Enumerable.Repeat(-50f, 2048).ToArray();
    var resampled = FpgaSpectrumProtocol.ResampleSpectrum(constantSpectrum, 48000, 0, 4000);
    Assert(resampled.Length == 1024 && resampled.All(value => value == 128),
        "FFT amplitudes were not resampled and scaled on the OSD's fixed -100..0 dB scale.");
    constantSpectrum[0] = float.NaN;
    constantSpectrum[1] = float.PositiveInfinity;
    constantSpectrum[2] = float.NegativeInfinity;
    var sanitizedSpectrum = FpgaSpectrumProtocol.ResampleSpectrum(constantSpectrum, 48000, 0, 4000);
    Assert(sanitizedSpectrum[0] == 0
        && sanitizedSpectrum.All(value => value <= byte.MaxValue),
        "Non-finite FFT values were not bounded to valid byte amplitudes.");
    var lowRateSpectrum = FpgaSpectrumProtocol.ResampleSpectrum(
        Enumerable.Repeat(-20f, 2048).ToArray(), 4000, 0, 4000);
    Assert(lowRateSpectrum[100] > 0 && lowRateSpectrum[^1] == 0,
        "Spectrum frequencies above the audio input's Nyquist limit were not treated as silence.");

    var width2400 = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(2400, 0), '2');
    var width1800 = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(1800, 0), '2');
    var width1200 = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(1200, 0), '2');
    var usbPositiveShift = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(1200, 200), '2');
    var usbNegativeShift = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(1200, -200), '2');
    var lsbPositiveShift = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(1200, 200), '1');
    var lsbNegativeShift = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(1200, -200), '1');
    Assert(width2400 == (300d, 2700d) && width1800 == (600d, 2400d)
        && width1200 == (900d, 2100d)
        && usbPositiveShift == (700d, 1900d) && usbNegativeShift == (1100d, 2300d)
        && lsbPositiveShift == (1100d, 2300d) && lsbNegativeShift == (700d, 1900d)
        && width1200 is { } baseline1200
        && usbPositiveShift is { } usbShiftedRight
        && lsbPositiveShift is { } lsbShiftedRight
        && usbShiftedRight.LeftHz - baseline1200.LeftHz == -200d
        && usbShiftedRight.RightHz - baseline1200.RightHz == -200d
        && lsbShiftedRight.LeftHz - baseline1200.LeftHz == 200d
        && lsbShiftedRight.RightHz - baseline1200.RightHz == 200d,
        "Graphical SHIFT was not reversed on both passband edges, or WIDTH changed asymmetrically.");

    var width2800BeforeBoundary = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(2800, 0), '2');
    var width3000AtBoundary = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(3000, 0), '2');
    var width3400BeyondBoundary = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(3400, 0), '2');
    var width3000Returning = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(3000, 0), '2');
    var width2800Returning = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(2800, 0), '2');
    Assert(width2800BeforeBoundary == (100d, 2900d)
        && width3000AtBoundary == (0d, 3000d)
        && width3400BeyondBoundary == (0d, 3400d)
        && width3000Returning == (0d, 3000d)
        && width2800Returning == (100d, 2900d)
        && width2800BeforeBoundary is { } beforeBoundary
        && width3000AtBoundary is { } atBoundary
        && width3400BeyondBoundary is { } beyondBoundary
        && width3000Returning is { } returningAtBoundary
        && width2800Returning is { } returningBelowBoundary
        && atBoundary.LeftHz - beforeBoundary.LeftHz == -100d
        && beyondBoundary.LeftHz == atBoundary.LeftHz
        && beyondBoundary.RightHz - atBoundary.RightHz == 400d
        && returningBelowBoundary.RightHz - returningAtBoundary.RightHz == -100d,
        "WIDTH did not clamp its unshifted lower edge at 0 Hz consistently while widening and narrowing.");

    var width2400PositiveEffectiveShift = SpectrumFilterMapping.GetPassband(
        new ReceiverFilterOsdState(2400, -200), '2');
    var width2800PositiveEffectiveShift = SpectrumFilterMapping.GetPassband(
        new ReceiverFilterOsdState(2800, -200), '2');
    var width3000PositiveEffectiveShift = SpectrumFilterMapping.GetPassband(
        new ReceiverFilterOsdState(3000, -200), '2');
    var width3400PositiveEffectiveShift = SpectrumFilterMapping.GetPassband(
        new ReceiverFilterOsdState(3400, -200), '2');
    var width4000PositiveEffectiveShift = SpectrumFilterMapping.GetPassband(
        new ReceiverFilterOsdState(4000, -200), '2');
    var positiveShiftVisible = SpectrumFilterMapping.GetVisiblePassband(
        new ReceiverFilterOsdState(4000, -200), '2');
    var width3000NegativeEffectiveShift = SpectrumFilterMapping.GetPassband(
        new ReceiverFilterOsdState(3000, 200), '2');
    var negativeShiftVisible = SpectrumFilterMapping.GetVisiblePassband(
        new ReceiverFilterOsdState(3000, 200), '2');
    Assert(width2400PositiveEffectiveShift == (500d, 2900d)
        && width2800PositiveEffectiveShift == (300d, 3100d)
        && width3000PositiveEffectiveShift == (200d, 3200d)
        && width3400PositiveEffectiveShift == (200d, 3600d)
        && width4000PositiveEffectiveShift == (200d, 4200d)
        && positiveShiftVisible == (200d, 4000d)
        && width3000NegativeEffectiveShift == (-200d, 2800d)
        && negativeShiftVisible == (0d, 2800d)
        && width3000PositiveEffectiveShift is { } positiveShiftedBoundary
        && width3000NegativeEffectiveShift is { } negativeShiftedBoundary
        && positiveShiftedBoundary.RightHz - positiveShiftedBoundary.LeftHz == 3000d
        && negativeShiftedBoundary.RightHz - negativeShiftedBoundary.LeftHz == 3000d,
        "SHIFT was applied more than once, the lower-width boundary ignored SHIFT, or visible clipping changed actual WIDTH.");

    var cwUpper = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(500, 0), '3');
    var cwLowerShifted = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(500, 200), '7');
    var rttyUpper = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(500, 0), '9');
    var amPassband = SpectrumFilterMapping.GetPassband(new ReceiverFilterOsdState(9000, 0), '5');
    var amVisible = SpectrumFilterMapping.GetVisiblePassband(new ReceiverFilterOsdState(9000, 0), '5');
    Assert(cwUpper == (450d, 950d) && cwLowerShifted == (650d, 1150d)
        && rttyUpper == (1875d, 2375d)
        && amPassband == (0d, 9000d) && amVisible == (0d, 8000d),
        "Mode-specific passband centers, reversed graphical SHIFT, or display clipping are incorrect.");
    var usbRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(1200, 0), '2');
    var lsbRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(1200, 0), '1');
    var shiftedUsbRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(1200, 200), '2');
    var shiftedLsbRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(1200, 200), '1');
    var cwRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(500, 0), '3');
    var cwReverseRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(500, 0), '7');
    var rttyLowerRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(500, 0), '6');
    var rttyUpperRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(500, 0), '9');
    var amRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(9000, 0), '5');
    var fmRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(9000, 0), '4');
    var dataLowerRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(1200, 0), '8');
    var dataUpperRf = SpectrumFilterMapping.GetRfPassbandOffsets(new ReceiverFilterOsdState(1200, 0), 'C');
    Assert(usbRf == (900d, 2100d) && lsbRf == (-2100d, -900d)
        && shiftedUsbRf == (700d, 1900d) && shiftedLsbRf == (-2300d, -1100d)
        && cwRf == (450d, 950d) && cwReverseRf == (-950d, -450d)
        && rttyLowerRf == (-2375d, -1875d) && rttyUpperRf == (1875d, 2375d)
        && amRf == (-4500d, 4500d) && fmRf == (-4500d, 4500d)
        && dataLowerRf == (-2100d, -900d) && dataUpperRf == (900d, 2100d),
        "RF passband offsets do not follow sideband orientation, symmetric modes, or WIDTH/SHIFT.");

    var geometricConfiguration = new HdmiWaterfallConfiguration(
        HdmiBottomPanelMode.SdrWaterfall, 20, 20_000, 14_200_000, '2',
        new ReceiverFilterOsdState(1200, 0), true, true, 15, 500);
    var wideHdmiRange = new SdrWaterfallRange(14_190_000, 14_210_000);
    var narrowHdmiRange = new SdrWaterfallRange(14_199_000, 14_201_000);
    var usbOverlay = SdrWaterfallPresenter.CreateOverlayFrame(geometricConfiguration, wideHdmiRange);
    var lsbOverlay = SdrWaterfallPresenter.CreateOverlayFrame(
        geometricConfiguration with { ModeCode = '1' }, wideHdmiRange);
    var narrowUsbOverlay = SdrWaterfallPresenter.CreateOverlayFrame(
        geometricConfiguration, narrowHdmiRange);
    Assert(BitConverter.ToInt32(usbOverlay, 6) == 32768
        && BitConverter.ToInt32(usbOverlay, 10) > 32768
        && BitConverter.ToInt32(lsbOverlay, 14) < 32768
        && BitConverter.ToInt32(lsbOverlay, 6) == BitConverter.ToInt32(usbOverlay, 6)
        && !usbOverlay.SequenceEqual(lsbOverlay)
        && BitConverter.ToInt32(narrowUsbOverlay, 10) == FpgaWaterfallProtocol.ToQ16_16(0.95)
        && BitConverter.ToInt32(narrowUsbOverlay, 14) == FpgaWaterfallProtocol.ToQ16_16(1.55),
        "HDMI passband Q16.16 coordinates ignored the mode or its independent display range.");

    var filters = new ReceiverFilterOsdState(3000, 200, true, 1950, true, 2500, null, 64);
    var spectrumConfiguration = FpgaSpectrumProtocol.CreateConfiguration(true, '2', filters);
    var visiblePassband = SpectrumFilterMapping.GetVisiblePassband(filters, '2');
    Assert(spectrumConfiguration.RangeLowHz == 0 && spectrumConfiguration.RangeHighHz == 4000
        && spectrumConfiguration.PassbandEnabled && spectrumConfiguration.PassbandLeft == 0
        && spectrumConfiguration.PassbandRight == 716
        && visiblePassband is { } visible
        && spectrumConfiguration.PassbandLeft == SpectrumFilterMapping.FrequencyToPoint(visible.LeftHz, 0, 4000)
        && spectrumConfiguration.PassbandRight == SpectrumFilterMapping.FrequencyToPoint(visible.RightHz, 0, 4000)
        && spectrumConfiguration.NotchEnabled && spectrumConfiguration.NotchPosition == 499
        && spectrumConfiguration.NotchRight == 503
        && spectrumConfiguration.ContourEnabled && spectrumConfiguration.ContourPosition == 639
        && spectrumConfiguration.WidthText == "3.0 kHz"
        && spectrumConfiguration.ShiftText == "+200 Hz"
        && spectrumConfiguration.NotchText == "1950 Hz"
        && spectrumConfiguration.ContourText == "2500 Hz",
        "Spectrum range, filter locations, or text do not use the OSD state.");
    Assert(spectrumConfiguration != FpgaSpectrumProtocol.CreateConfiguration(true, '1', filters, 0)
        && spectrumConfiguration != FpgaSpectrumProtocol.CreateConfiguration(true, '2', filters, 1),
        "A modulation or receiver change with the same graph range would not invalidate queued FFT data.");
    var offscreenConfiguration = FpgaSpectrumProtocol.CreateConfiguration(true, '2',
        new ReceiverFilterOsdState(500, 4000, true, 4500, false, null));
    Assert(!offscreenConfiguration.PassbandEnabled && !offscreenConfiguration.NotchEnabled
        && offscreenConfiguration.NotchText == "4500 Hz",
        "A filter entirely outside the displayed range was clamped onto the graph edge.");
    var configurationFrames = FpgaSpectrumProtocol.CreateConfigurationFrames(spectrumConfiguration);
    Assert(configurationFrames.Select(frame => frame[2]).SequenceEqual(new byte[] { 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x0A })
        && configurationFrames[0][3] == 4 && configurationFrames[4][3] == 68
        && configurationFrames[5][4] == 1,
        "Spectrum ASCII configuration frames are out of order or have incorrect lengths.");

}

DisplayProtocolChecks:
{
    var expectedDeviceIdRequest = new byte[] { 0xA5, 0x01, 0x04, 0x00, 0x3F };
    var expected = new byte[] { 0xA5, 0x01, 0x01, 0x06, 0x53, 0x51, 0x38, 0x4D, 0x53, 0x58, 0x1F };
    var expectedFrequency = new byte[] { 0xA5, 0x01, 0x02, 0x0B, 0x31, 0x34, 0x34, 0x2E, 0x33, 0x30, 0x30, 0x20, 0x4D, 0x48, 0x7A, 0x87 };
    Assert(CallsignSerialConnection.CreateDeviceIdRequestFrame().SequenceEqual(expectedDeviceIdRequest),
        "Device ID request does not match the protocol example.");
    Assert(CallsignSerialConnection.CreateAlertFrame("ALERT")
            .SequenceEqual(Convert.FromHexString("A5010705414C4552549F"))
        && CallsignSerialConnection.CreateAlertStyleFrame(new FrequencyColor(0xFF, 0x00, 0x00), blinking: true)
            .SequenceEqual(Convert.FromHexString("A5010804FF000001C9"))
        && CallsignSerialConnection.CreateClearAlertFrame()
            .SequenceEqual(Convert.FromHexString("A5010900D6")),
        "Alert frames do not match the protocol examples.");
    Assert(CallsignSerialConnection.CreateFrame("sq8msx").SequenceEqual(expected),
        "Callsign frame does not match the protocol example.");
    Assert(CallsignSerialConnection.CreateFrame("20M").SequenceEqual(
            Convert.FromHexString("A501010332304D5B"))
        && CallsignSerialConnection.CreateFrame("70CM").SequenceEqual(
            Convert.FromHexString("A50101043730434DD3"))
        && CallsignSerialConnection.CreateFrame("--").SequenceEqual(
            Convert.FromHexString("A50101022D2D26")),
        "Band frames did not match the original terminal protocol.");
    var frequencyExample = CallsignSerialConnection.CreateFrequencyFrame(144_300_000);
    Assert(frequencyExample.SequenceEqual(expectedFrequency),
        $"Frequency frame does not match the protocol example: {Convert.ToHexString(frequencyExample)}.");
    var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
    try
    {
        System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.GetCultureInfo("pl-PL");
        var frame = CallsignSerialConnection.CreateFrequencyFrame(7_100_001);
        Assert(System.Text.Encoding.ASCII.GetString(frame, 4, frame[3]) == "7.100001 MHz",
            "Frequency formatting lost Hz precision or used a localized decimal separator.");
    }
    finally { System.Globalization.CultureInfo.CurrentCulture = previousCulture; }
    foreach (var invalid in new[] { "", "AB C", "BAND 20x", "BAND m", "BAND 20m?", "é", "12345678901234567" })
    {
        try
        {
            CallsignSerialConnection.CreateFrame(invalid);
            throw new InvalidOperationException("Invalid callsign was accepted.");
        }
        catch (ArgumentException) { }
    }

    SerialPort.AvailablePorts = Array.Empty<string>();
    using var display = new CallsignSerialConnection();
    var errors = new ConcurrentQueue<string>();
    display.ErrorChanged += errors.Enqueue;
    display.Update("COM12", 115200, "sq8msx", 144_300_000);
    await WaitFor(() => errors.Any(error => error.Contains("COM12", StringComparison.Ordinal)));
    SerialPort.AvailablePorts = new[] { "COM12" };
    display.Update("COM12", 115200, "sq8msx", 144_300_000);
    await WaitFor(() => SerialPort.Last is { PortName: "COM12" } && NonAlertWrites(SerialPort.Last).Length == 4);
    var firstPort = SerialPort.Last;
    Assert(NonAlertWrites(firstPort)[0].SequenceEqual(expectedDeviceIdRequest),
        "The device ID was not checked before sending display data.");
    Assert(NonAlertWrites(firstPort)[1].SequenceEqual(expected), "Incorrect callsign bytes were sent.");
    Assert(NonAlertWrites(firstPort)[2].SequenceEqual(expectedFrequency), "Incorrect frequency bytes were sent.");
    Assert(NonAlertWrites(firstPort)[3].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(FrequencyColor.Default)),
        "Default frequency color was not sent after connecting.");
    display.Update("COM12", 115200, "K1ABC", 7_100_001);
    await WaitFor(() => NonAlertWrites(firstPort).Length == 6);
    Assert(NonAlertWrites(firstPort)[4].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && NonAlertWrites(firstPort)[5].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_100_001)),
        "Changing the selection did not send both current values.");
    display.Update("COM12", 115200, "BAD CALL", 7_200_000);
    await WaitFor(() => errors.Any(error => error.Contains("A-Z", StringComparison.Ordinal)));
    Assert(NonAlertWrites(firstPort).Length == 7
        && NonAlertWrites(firstPort)[6].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_200_000)),
        "An invalid callsign prevented sending the frequency or was sent itself.");
    display.Update("COM12", 115200, null, 7_300_000);
    await WaitFor(() => NonAlertWrites(firstPort).Length == 9);
    Assert(NonAlertWrites(firstPort)[7].SequenceEqual(CallsignSerialConnection.CreateFrame("--"))
        && NonAlertWrites(firstPort)[8].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_300_000)),
        "Hiding the callsign did not show TUNE and the current frequency.");
    display.Update("COM12", 115200, null, 7_400_000);
    await WaitFor(() => NonAlertWrites(firstPort).Length == 10);
    Assert(NonAlertWrites(firstPort)[9].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_400_000)),
        "TUNE frequency updates were not displayed.");
    display.Update("COM12", 115200, "K1ABC", 7_100_001);
    await WaitFor(() => NonAlertWrites(firstPort).Length == 12);
    SerialPort.AvailablePorts = Array.Empty<string>();
    firstPort.LoseConnection();
    display.Update("COM12", 115200, "K1ABC", 7_100_001);
    await WaitFor(() => !firstPort.IsOpen);
    SerialPort.AvailablePorts = new[] { "COM12" };
    display.Update("COM12", 115200, "K1ABC", 7_100_001);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, firstPort) && NonAlertWrites(SerialPort.Last).Length == 4);
    var secondPort = SerialPort.Last;
    Assert(NonAlertWrites(secondPort)[1].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && NonAlertWrites(secondPort)[2].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_100_001)),
        "Current callsign and frequency were not resent after reconnecting.");
    display.Update("COM12", 115200, null, null);
    await WaitFor(() => NonAlertWrites(secondPort).Length == 6);
    Assert(NonAlertWrites(secondPort)[4].SequenceEqual(CallsignSerialConnection.CreateFrame("--"))
        && NonAlertWrites(secondPort)[5].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("-- MHz")),
        "Deselecting did not show TUNE with an unknown frequency.");
    SerialPort.AvailablePorts = Array.Empty<string>();
    secondPort.LoseConnection();
    display.Update("COM12", 115200, null, null);
    await WaitFor(() => !secondPort.IsOpen);
    SerialPort.AvailablePorts = new[] { "COM12" };
    display.Update("COM12", 115200, null, null);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, secondPort) && NonAlertWrites(SerialPort.Last).Length == 4);
    var thirdPort = SerialPort.Last;
    Assert(NonAlertWrites(thirdPort)[0].SequenceEqual(expectedDeviceIdRequest)
        && NonAlertWrites(thirdPort)[1].SequenceEqual(CallsignSerialConnection.CreateFrame("--"))
        && NonAlertWrites(thirdPort)[2].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("-- MHz")),
        "Reconnect did not restore the TUNE state.");
    display.Update("COM12", 115200, "K1ABC", 7_100_001);
    await WaitFor(() => NonAlertWrites(thirdPort).Length == 6);
    Assert(NonAlertWrites(thirdPort)[4].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && NonAlertWrites(thirdPort)[5].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_100_001)),
        "Restoring the same selection after TUNE did not resend both entries.");
    display.RequestResend();
    await WaitFor(() => NonAlertWrites(thirdPort).Length == 9);
    Assert(NonAlertWrites(thirdPort)[6].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && NonAlertWrites(thirdPort)[7].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_100_001)),
        "An explicit resend did not resend both unchanged entries.");
    thirdPort.BeforeByteWrite = _ => throw new System.IO.IOException("TUNE write failed");
    display.Update("COM12", 115200, null, null);
    await WaitFor(() => !thirdPort.IsOpen);
    display.Update("COM12", 115200, null, null);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, thirdPort) && NonAlertWrites(SerialPort.Last).Length == 4);
    var fourthPort = SerialPort.Last;
    Assert(NonAlertWrites(fourthPort)[0].SequenceEqual(expectedDeviceIdRequest)
        && NonAlertWrites(fourthPort)[1].SequenceEqual(CallsignSerialConnection.CreateFrame("--")),
        "Failed TUNE update was not retried after device verification.");
    display.Update(null, 115200, null, null);
    await WaitFor(() => !fourthPort.IsOpen);
    SerialPort.AvailablePorts = Array.Empty<string>();

    SerialPort.AvailablePorts = new[] { "COM12" };
    SerialPort.DeviceIdResponse = CreateTerminalIdResponse("TANG-HDMI-RADIO-TEST");
    var wrongDeviceDisplay = new CallsignSerialConnection();
    var wrongDeviceErrors = new ConcurrentQueue<string>();
    var wrongDeviceConnected = false;
    wrongDeviceDisplay.ErrorChanged += wrongDeviceErrors.Enqueue;
    wrongDeviceDisplay.ConnectionStateChanged += connected => wrongDeviceConnected = connected;
    wrongDeviceDisplay.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitFor(() => wrongDeviceErrors.Any(error => error.Contains("TANG-HDMI-RADIO-TEST", StringComparison.Ordinal)));
    var wrongDevicePort = SerialPort.Last;
    Assert(!wrongDeviceConnected && NonAlertWrites(wrongDevicePort).Length == 1
        && NonAlertWrites(wrongDevicePort)[0].SequenceEqual(expectedDeviceIdRequest),
        "A different terminal was accepted or received display commands.");
    wrongDeviceDisplay.Dispose();
    SerialPort.DeviceIdResponse =
        new byte[] { 0xA5, 0x01, 0x84, 0x14, 0x54, 0x41, 0x4E, 0x47, 0x2D, 0x48, 0x44, 0x4D, 0x49, 0x2D, 0x52, 0x41, 0x44, 0x49, 0x4F, 0x2D, 0x54, 0x45, 0x52, 0x4D, 0xD0 };
    SerialPort.AvailablePorts = Array.Empty<string>();
}

{
    SerialPort.AvailablePorts = new[] { "COM12" };
    using var display = new CallsignSerialConnection();
    display.SetAlert("HI-SWR", new FrequencyColor(0xFF, 0xA5, 0x00), blinking: false);
    display.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && SerialPort.Last.ByteWrites.Length == 6);
    var port = SerialPort.Last;
    Assert(port.ByteWrites[4].SequenceEqual(CallsignSerialConnection.CreateAlertFrame("HI-SWR"))
        && port.ByteWrites[5].SequenceEqual(
            CallsignSerialConnection.CreateAlertStyleFrame(new FrequencyColor(0xFF, 0xA5, 0x00), blinking: false)),
        "The orange SWR alarm was not sent without blinking.");
    display.SetAlert("HI-SWR", new FrequencyColor(0xFF, 0x40, 0x40), blinking: true);
    await WaitFor(() => port.ByteWrites.Length == 7);
    Assert(port.ByteWrites[6].SequenceEqual(
            CallsignSerialConnection.CreateAlertStyleFrame(new FrequencyColor(0xFF, 0x40, 0x40), blinking: true)),
        "The critical SWR alarm was not set to blinking light red.");
    display.ClearAlert();
    await WaitFor(() => port.ByteWrites.Length == 8);
    Assert(port.ByteWrites[7].SequenceEqual(CallsignSerialConnection.CreateClearAlertFrame()),
        "Clearing an alarm did not send the clear-alert command.");
    display.Update(null, 115200, null, null);
    await WaitFor(() => !port.IsOpen);
    SerialPort.AvailablePorts = Array.Empty<string>();
}

if (args.Contains("--display-protocol-only"))
{
    Console.WriteLine("LCD protocol and alert checks passed.");
    return;
}

{
    SerialPort.AvailablePorts = new[] { "COM12" };
    using var display = new CallsignSerialConnection();
    var config = FpgaSpectrumProtocol.CreateConfiguration(false, '2', null);
    display.Update("COM12", 115200, "K1ABC", 7_100_000, spectrumConfiguration: config);
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && NonAlertWrites(SerialPort.Last).Length == 5);
    var port = SerialPort.Last;
    Assert(NonAlertWrites(port)[4].SequenceEqual(FpgaSpectrumProtocol.CreateAsciiFrame(0x0A, new byte[] { 0 })),
        "The spectrum disable command was not sent with the legacy UART speed.");
    display.SubmitSpectrum(Enumerable.Repeat(-50f, 2048).ToArray(), 48000, Stopwatch.GetTimestamp());
    await Task.Delay(100);
    Assert(NonAlertWrites(port).Length == 5,
        "A spectrum packet was sent when the external spectrum setting was inactive at 115200 baud.");
    display.Update(null, 115200, null, null, spectrumConfiguration: config);
    await WaitFor(() => !port.IsOpen);
    SerialPort.AvailablePorts = Array.Empty<string>();
}

DisplayShutdownChecks:
{
    var clear = new byte[] { 0xA5, 0x01, 0x03, 0x00, 0x54 };
    SerialPort.AvailablePorts = new[] { "COM12" };
    var display = new CallsignSerialConnection();
    display.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitFor(() => SerialPort.Last is { PortName: "COM12", IsOpen: true }
        && NonAlertWrites(SerialPort.Last).Length == 4
        && SerialPort.Last.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateClearAlertFrame())));
    var port = SerialPort.Last;
    var lifecycle = new ConcurrentQueue<string>();
    port.LifecycleEvent = operation => lifecycle.Enqueue(operation + (port.IsOpen ? ":open" : ":closed"));
    display.Dispose();
    await DisplayWorker(display);
    Assert(!port.IsOpen && NonAlertWrites(port).Length == 5 && NonAlertWrites(port)[4].SequenceEqual(clear),
        "Closing did not send the clear frame before closing the port.");
    Assert(lifecycle.SequenceEqual(new[]
        { "write:open", "flush:open", "write:open", "flush:open", "close:open" }),
        "Legacy clear was not written and flushed before closing the open port.");
    display.Dispose();
    Assert(NonAlertWrites(port).Length == 5, "Disposing twice sent another clear frame.");

    var emptyDisplay = new CallsignSerialConnection();
    emptyDisplay.Update("COM12", 115200, null, null);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, port) && NonAlertWrites(SerialPort.Last).Length == 4);
    var emptyPort = SerialPort.Last;
    emptyDisplay.Dispose();
    await DisplayWorker(emptyDisplay);
    Assert(!emptyPort.IsOpen && NonAlertWrites(emptyPort).Length == 5 && NonAlertWrites(emptyPort)[4].SequenceEqual(clear),
        "Closing a TUNE display did not send a clear frame.");

    var pendingDisplay = new CallsignSerialConnection();
    pendingDisplay.Update("COM12", 115200, "K1ABC", 7_100_000);
    pendingDisplay.Dispose();
    await DisplayWorker(pendingDisplay);
    var pendingPort = SerialPort.Last;
    Assert(ReferenceEquals(pendingPort, emptyPort)
        || (!pendingPort.IsOpen && NonAlertWrites(pendingPort).Last().SequenceEqual(clear)),
        "Closing while connection was pending left an opened display uncleared.");

    var failedDisplay = new CallsignSerialConnection();
    var errors = new ConcurrentQueue<string>();
    failedDisplay.ErrorChanged += errors.Enqueue;
    failedDisplay.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, pendingPort) && NonAlertWrites(SerialPort.Last).Length == 4);
    var failedPort = SerialPort.Last;
    failedPort.BeforeByteWrite = _ => throw new System.IO.IOException("Shutdown clear failed");
    failedDisplay.Dispose();
    await DisplayWorker(failedDisplay);
    Assert(!failedPort.IsOpen && errors.Any(error => error.Contains("Shutdown clear failed", StringComparison.Ordinal)),
        "Failure to clear on shutdown was not reported.");
    SerialPort.AvailablePorts = Array.Empty<string>();
}

if (args.Contains("--display-shutdown-only"))
{
    Console.WriteLine("LCD shutdown checks passed.");
    return;
}

DisplayExtendedChecks:
{
    var colors = new CallsignColors(0xE0, 0x1C, 0x03);
    var expected = new byte[] { 0xA5, 0x01, 0x05, 0x06, 0xE0, 0xE0, 0x1C, 0x03, 0x03, 0x03, 0x74 };
    Assert(CallsignSerialConnection.CreateColorFrame(" sq8msx ", colors).SequenceEqual(expected),
        "Grouped color frame has incorrect payload or CRC.");
    var extended = CallsignSerialConnection.CreateColorFrame("SQ12MSX/P", colors);
    Assert(extended.Skip(4).Take(9).SequenceEqual(new byte[] { 0xE0, 0xE0, 0x1C, 0x1C, 0x03, 0x03, 0x03, 0x03, 0x03 }),
        "Multi-digit callsign or suffix punctuation was assigned the wrong colors.");
    Assert(CallsignSerialConnection.CreateColorFrame("ABC", colors).Skip(4).Take(3).All(color => color == 0xE0),
        "A callsign without digits should use the first color.");
    Assert(CallsignSerialConnection.CreateColorFrame("12ABC3XYZ", colors).Skip(4).Take(9)
        .SequenceEqual(new byte[] { 0xE0, 0xE0, 0xE0, 0xE0, 0xE0, 0x1C, 0x03, 0x03, 0x03 }),
        "Leading digits and letters before the region were not colored as the prefix.");
    Assert(CallsignSerialConnection.CreateColorFrame("123", colors).Skip(4).Take(3).All(color => color == 0xE0),
        "Digits without any letters should use the prefix color.");
    Assert(CallsignSerialConnection.CreateColorFrame("A1B", new CallsignColors(0xA5, 0x00, 0xFF))
        .Skip(4).Take(3).SequenceEqual(new byte[] { 0xA5, 0x00, 0xFF }),
        "Binary color bytes were not preserved.");

    SerialPort.AvailablePorts = new[] { "COM12" };
    using var display = new CallsignSerialConnection();
    display.Update("COM12", 115200, "SQ8MSX", 144_300_000, colors);
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && NonAlertWrites(SerialPort.Last).Length == 5);
    var port = SerialPort.Last;
    Assert(NonAlertWrites(port)[1].SequenceEqual(CallsignSerialConnection.CreateFrame("SQ8MSX"))
        && NonAlertWrites(port)[2].SequenceEqual(expected), "Colors were not sent after the callsign.");

    var updatedColors = colors with { Digits = 0xFF };
    display.Update("COM12", 115200, "SQ8MSX", 144_300_000, updatedColors);
    await WaitFor(() => NonAlertWrites(port).Length == 6);
    Assert(NonAlertWrites(port)[5].SequenceEqual(CallsignSerialConnection.CreateColorFrame("SQ8MSX", updatedColors)),
        "Changing a color did not update the terminal.");
    display.Update("COM12", 115200, "SQ8MSX", 144_300_000, CallsignColors.White);
    await WaitFor(() => NonAlertWrites(port).Length == 7);
    Assert(NonAlertWrites(port)[6].SequenceEqual(CallsignSerialConnection.CreateColorFrame("SQ8MSX", CallsignColors.White)),
        "Changing back to white did not update the terminal.");

    display.Update("COM12", 115200, "K12ABC", 7_100_000, colors);
    await WaitFor(() => NonAlertWrites(port).Length == 10);
    Assert(NonAlertWrites(port)[7].SequenceEqual(CallsignSerialConnection.CreateFrame("K12ABC"))
        && NonAlertWrites(port)[8].SequenceEqual(CallsignSerialConnection.CreateColorFrame("K12ABC", colors)),
        "Changed callsign was not followed by its color frame.");
    display.RequestResend();
    await WaitFor(() => NonAlertWrites(port).Length == 14);
    Assert(NonAlertWrites(port)[10].SequenceEqual(CallsignSerialConnection.CreateFrame("K12ABC"))
        && NonAlertWrites(port)[11].SequenceEqual(CallsignSerialConnection.CreateColorFrame("K12ABC", colors)),
        "Resending a callsign did not restore its colors.");
    SerialPort.AvailablePorts = Array.Empty<string>();
    port.LoseConnection();
    display.Update("COM12", 115200, "K12ABC", 7_100_000, colors);
    await WaitFor(() => !port.IsOpen);
    SerialPort.AvailablePorts = new[] { "COM12" };
    display.Update("COM12", 115200, "K12ABC", 7_100_000, colors);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, port) && NonAlertWrites(SerialPort.Last).Length == 5);
    Assert(NonAlertWrites(SerialPort.Last)[1].SequenceEqual(CallsignSerialConnection.CreateFrame("K12ABC"))
        && NonAlertWrites(SerialPort.Last)[2].SequenceEqual(CallsignSerialConnection.CreateColorFrame("K12ABC", colors)),
        "Reconnecting did not restore callsign colors.");
    display.Update(null, 115200, null, null, colors);
    await WaitFor(() => !SerialPort.Last.IsOpen);
    SerialPort.AvailablePorts = Array.Empty<string>();
}

{
    Assert(Log4OmAdifReceiver.TryParse(
        "Header <ADIF_VER:5>3.1.4<EOH><COMMENT:9><CALL:99><call:6>sq8msx<band:3>20m<mode:3>FT8<eor>",
        out var contact) && contact == new Log4OmAdifContact("SQ8MSX", "20m FT8"),
        "ADIF fields, lengths, header, or case were not parsed correctly.");
    foreach (var invalid in new[]
    {
        "<CALL:5>K1ABC<BAND:3>20m<MODE:3>FT8",
        "<CALL:5>K1ABC<BAND:3>20m<EOR>",
        "<CALL:9>K1ABC<EOR>",
        "<CALL:5>K1 AB<BAND:3>20m<MODE:3>FT8<EOR>",
        "<CALL:5>K1ABC<BAND:3>20m<MODE:3>F\t8<EOR>"
    })
        Assert(!Log4OmAdifReceiver.TryParse(invalid, out _), "Invalid ADIF was accepted.");

    using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
    var portNumber = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
    reservation.Dispose();
    var received = new TaskCompletionSource<Log4OmAdifContact>(TaskCreationOptions.RunContinuationsAsynchronously);
    using (var receiver = new Log4OmAdifReceiver(portNumber, item => received.TrySetResult(item),
        error => received.TrySetException(error)))
    using (var sender = new UdpClient())
    {
        var invalid = Encoding.ASCII.GetBytes("<CALL:2>K1<EOR>");
        await sender.SendAsync(invalid, new IPEndPoint(IPAddress.Loopback, portNumber));
        var valid = Encoding.ASCII.GetBytes("<CALL:5>K1ABC<BAND:3>40m<MODE:3>SSB<EOR>");
        await sender.SendAsync(valid, new IPEndPoint(IPAddress.Loopback, portNumber));
        Assert(await received.Task.WaitAsync(TimeSpan.FromSeconds(5)) == new Log4OmAdifContact("K1ABC", "40m SSB"),
            "The localhost UDP listener did not deliver the valid ADIF record.");
    }
    using var rebound = new UdpClient(new IPEndPoint(IPAddress.Loopback, portNumber));

    SerialPort.AvailablePorts = new[] { "COM12" };
    using var display = new CallsignSerialConnection();
    var colors = new CallsignColors(0xE0, 0x1C, 0x03);
    var frequencyColor = new FrequencyColor(0xFF, 0, 0);
    display.Update("COM12", 115200, "K1ABC", null, colors, frequencyColor, "40m SSB");
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && NonAlertWrites(SerialPort.Last).Length == 5);
    var terminal = SerialPort.Last;
    Assert(NonAlertWrites(terminal)[1].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && NonAlertWrites(terminal)[2].SequenceEqual(CallsignSerialConnection.CreateColorFrame("K1ABC", colors))
        && NonAlertWrites(terminal)[3].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("40m SSB"))
        && NonAlertWrites(terminal)[4].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(frequencyColor)),
        "ADIF terminal data or its configured colors were not sent.");
    display.Update("COM12", 115200, "K1ABC", null, colors, frequencyColor, "20m FT8");
    await WaitFor(() => NonAlertWrites(terminal).Length == 6);
    Assert(NonAlertWrites(terminal)[5].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("20m FT8")),
        "Changing BAND/MODE did not update the terminal.");
    display.Update(null, 115200, null, null);
    await WaitFor(() => !terminal.IsOpen);
    SerialPort.AvailablePorts = Array.Empty<string>();
}

{
    SerialPort.AvailablePorts = new[] { "COM12" };
    var display = new CallsignSerialConnection();
    var tuneColors = new CallsignColors(0x1F, 0x1F, 0x1F);
    var normalColors = new CallsignColors(0xE0, 0x1C, 0x03);
    var tuneFrequency = new FrequencyColor(0, 0xFF, 0);
    var normalFrequency = new FrequencyColor(0xFF, 0, 0);
    display.Update("COM12", 115200, "40M", 7_100_000, tuneColors, tuneFrequency, "7.100 000 MHz");
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && NonAlertWrites(SerialPort.Last).Length == 5);
    var terminal = SerialPort.Last;
    Assert(NonAlertWrites(terminal)[1].SequenceEqual(CallsignSerialConnection.CreateFrame("40M"))
        && NonAlertWrites(terminal)[2].SequenceEqual(CallsignSerialConnection.CreateColorFrame("40M", tuneColors))
        && NonAlertWrites(terminal)[3].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("7.100 000 MHz"))
        && NonAlertWrites(terminal)[4].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(tuneFrequency)),
        "TUNE text, frequency, or their independent colors were not sent.");
    display.Update("COM12", 115200, "K1ABC", 7_200_000, normalColors, normalFrequency);
    await WaitFor(() => NonAlertWrites(terminal).Length == 9);
    Assert(NonAlertWrites(terminal)[5].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && NonAlertWrites(terminal)[6].SequenceEqual(CallsignSerialConnection.CreateColorFrame("K1ABC", normalColors))
        && NonAlertWrites(terminal)[7].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_200_000))
        && NonAlertWrites(terminal)[8].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(normalFrequency)),
        "A callsign did not replace TUNE with its own colors.");
    display.Update("COM12", 115200, "40M", 7_100_500, tuneColors, tuneFrequency, "7.100 500 MHz");
    await WaitFor(() => NonAlertWrites(terminal).Length == 13);
    Assert(NonAlertWrites(terminal)[9].SequenceEqual(CallsignSerialConnection.CreateFrame("40M"))
        && NonAlertWrites(terminal)[10].SequenceEqual(CallsignSerialConnection.CreateColorFrame("40M", tuneColors))
        && NonAlertWrites(terminal)[11].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("7.100 500 MHz"))
        && NonAlertWrites(terminal)[12].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(tuneFrequency))
        && NonAlertWrites(terminal).All(frame => frame[2] != 3),
        "Returning to TUNE did not restore its colors or unexpectedly cleared the display.");
    display.Update("COM12", 115200, "70CM", 435_000_000, tuneColors, tuneFrequency, "435.000 000 MHz");
    await WaitFor(() => NonAlertWrites(terminal).Length == 16);
    Assert(NonAlertWrites(terminal)[13].SequenceEqual(CallsignSerialConnection.CreateFrame("70CM"))
        && NonAlertWrites(terminal)[14].SequenceEqual(CallsignSerialConnection.CreateColorFrame("70CM", tuneColors))
        && NonAlertWrites(terminal)[14][3] == 4 && NonAlertWrites(terminal)[14].Skip(4).Take(4).All(color => color == 0x1F)
        && NonAlertWrites(terminal)[15].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("435.000 000 MHz")),
        "Changing bands did not preserve the label case, color, and frequency.");
    display.Dispose();
    await DisplayWorker(display);
    Assert(NonAlertWrites(terminal).Last()[2] == 3, "Shutdown did not clear the TUNE display.");
    SerialPort.AvailablePorts = Array.Empty<string>();
}

foreach (var sendDatagram in new[] { false, true })
{
    var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var thread = new Thread(() =>
    {
        SynchronizationContext.SetSynchronizationContext(new UnpumpedSynchronizationContext());
        try
        {
            using var reservation = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            var port = ((IPEndPoint)reservation.Client.LocalEndPoint!).Port;
            reservation.Dispose();
            using var received = new ManualResetEventSlim();
            using (var receiver = new Log4OmAdifReceiver(port, _ => received.Set(),
                error => completed.TrySetException(error)))
            {
                if (sendDatagram)
                {
                    using var sender = new UdpClient();
                    var message = Encoding.ASCII.GetBytes("<CALL:5>K1ABC<BAND:3>20m<MODE:3>FT8<EOR>");
                    sender.Send(message, message.Length, new IPEndPoint(IPAddress.Loopback, port));
                    if (!received.Wait(TimeSpan.FromSeconds(3)))
                        throw new TimeoutException("The UDP receiver stalled on the UI synchronization context.");
                }
            }
            using var rebound = new UdpClient(new IPEndPoint(IPAddress.Loopback, port));
            completed.TrySetResult();
        }
        catch (Exception exception)
        {
            completed.TrySetException(exception);
        }
    }) { IsBackground = true };
    thread.Start();
    await completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
}

{
    var red = new FrequencyColor(0xFF, 0x00, 0x00);
    var green = new FrequencyColor(0x00, 0xFF, 0x00);
    Assert(CallsignSerialConnection.CreateFrequencyColorFrame(red)
        .SequenceEqual(new byte[] { 0xA5, 0x01, 0x06, 0x03, 0xFF, 0x00, 0x00, 0x73 }),
        "Frequency color frame does not match the protocol example.");
    Assert(CallsignSerialConnection.CreateFrequencyColorFrame(new FrequencyColor(0xA5, 0x00, 0xFF))
        .Skip(4).Take(3).SequenceEqual(new byte[] { 0xA5, 0x00, 0xFF }),
        "Frequency color frame did not preserve binary RGB888 components.");

    SerialPort.AvailablePorts = new[] { "COM12" };
    using var display = new CallsignSerialConnection();
    display.Update("COM12", 115200, "K1ABC", 7_100_000, frequencyColor: red);
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && NonAlertWrites(SerialPort.Last).Length >= 4);
    var port = SerialPort.Last;
    Assert(NonAlertWrites(port)[3].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(red)),
        "The selected frequency color was not sent on connection.");
    display.Update("COM12", 115200, "K1ABC", 7_100_000, frequencyColor: green);
    await WaitFor(() => NonAlertWrites(port).Length == 5);
    Assert(NonAlertWrites(port)[4].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(green)),
        "Changing only the frequency color did not send its frame.");
    display.Update("COM12", 115200, "K2ABC", 7_200_000, frequencyColor: green);
    await WaitFor(() => NonAlertWrites(port).Length == 7);
    Assert(NonAlertWrites(port)[5].SequenceEqual(CallsignSerialConnection.CreateFrame("K2ABC"))
        && NonAlertWrites(port)[6].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_200_000)),
        "Changing the callsign and frequency unexpectedly reset the frequency color.");
    display.Update("COM12", 115200, null, null, frequencyColor: green);
    await WaitFor(() => NonAlertWrites(port).Length == 9);
    display.Update("COM12", 115200, null, null, frequencyColor: red);
    await WaitFor(() => NonAlertWrites(port).Length == 10);
    Assert(NonAlertWrites(port)[9].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(red)),
        "Changing TUNE frequency color did not send its frame.");
    display.Update("COM12", 115200, "K2ABC", 7_200_000, frequencyColor: red);
    await WaitFor(() => NonAlertWrites(port).Length == 12);
    Assert(NonAlertWrites(port)[10].SequenceEqual(CallsignSerialConnection.CreateFrame("K2ABC"))
        && NonAlertWrites(port)[11].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_200_000)),
        "The callsign and frequency were not restored after TUNE.");
    SerialPort.AvailablePorts = Array.Empty<string>();
    port.LoseConnection();
    display.Update("COM12", 115200, "K2ABC", 7_200_000, frequencyColor: green);
    await WaitFor(() => !port.IsOpen);
    SerialPort.AvailablePorts = new[] { "COM12" };
    display.Update("COM12", 115200, "K2ABC", 7_200_000, frequencyColor: green);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, port) && NonAlertWrites(SerialPort.Last).Length == 4);
    var reconnected = SerialPort.Last;
    Assert(NonAlertWrites(reconnected)[3].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(green)),
        "The frequency color was not restored after reconnecting.");
    display.Update("COM12", 115200, "K2ABC", 7_200_000, frequencyColor: FrequencyColor.Default);
    await WaitFor(() => NonAlertWrites(reconnected).Length == 5);
    Assert(NonAlertWrites(reconnected)[4].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(FrequencyColor.Default)),
        "Restoring the default frequency color did not send its frame.");
    display.Update(null, 115200, null, null);
    await WaitFor(() => !reconnected.IsOpen);
    SerialPort.AvailablePorts = Array.Empty<string>();
}

if (args.Contains("--display-extended-only"))
{
    Console.WriteLine("LCD extended display checks passed.");
    return;
}

{
    SerialPort.AvailablePorts = new[] { "COM12" };
    SerialPort.RejectedBaudRate = null;
    using var display = new CallsignSerialConnection();
    var errors = new ConcurrentQueue<string>();
    display.ErrorChanged += errors.Enqueue;
    display.Update("COM12", 3_000_000, "K1ABC", 7_100_000);
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && SerialPort.Last.ByteWrites.Length >= 4);
    var highSpeedPort = SerialPort.Last;
    Assert(highSpeedPort.BaudRate == 3_000_000 && highSpeedPort.Parity == Parity.None
        && highSpeedPort.DataBits == 8 && highSpeedPort.StopBits == StopBits.One,
        "The selected 3000000 baud rate was not opened with 8N1.");

    display.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, highSpeedPort)
        && SerialPort.Last is { IsOpen: true } && SerialPort.Last.ByteWrites.Length >= 4);
    Assert(SerialPort.Last.BaudRate == 115200,
        "Changing the display baud rate did not reconnect using 115200.");

    SerialPort.RejectedBaudRate = 3_000_000;
    display.Update("COM12", 3_000_000, "K1ABC", 7_100_000);
    await WaitFor(() => errors.Any(error => error.Contains("3000000 baud", StringComparison.Ordinal)));
    Assert(errors.Any(error => error.Contains("sterownik może nie obsługiwać tej prędkości", StringComparison.Ordinal)),
        "A driver rejection at 3000000 baud did not produce a readable error.");
    SerialPort.RejectedBaudRate = null;
    display.Update(null, 115200, null, null);
    SerialPort.AvailablePorts = Array.Empty<string>();
}

{
    var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "FTX1Control-tests", Guid.NewGuid().ToString("N"), "display.json");
    var settings = new CallsignSerialSettingsStore(path);
    Assert(settings.Load() == new CallsignSerialSettings(null, 115200), "Default display settings are incorrect.");
    System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(path)!);
    System.IO.File.WriteAllText(path, "{\"PortName\":\"COM12\",\"BaudRate\":9600}");
    Assert(settings.Load() == new CallsignSerialSettings("COM12", 9600),
        "Older settings did not default to white.");
    System.IO.File.WriteAllText(path, "{\"PortName\":\"COM12\",\"BaudRate\":9600,\"PrefixColor\":224,\"DigitsColor\":28,\"SuffixColor\":3}");
    Assert(settings.Load() == new CallsignSerialSettings("COM12", 9600, 0xE0, 0x1C, 0x03),
        "Existing callsign color settings did not retain the default frequency color.");
    settings.Save(new CallsignSerialSettings("COM12", 9600, 0xE0, 0x1C, 0x03));
    Assert(settings.Load() == new CallsignSerialSettings("COM12", 9600, 0xE0, 0x1C, 0x03),
        "Callsign colors did not round-trip.");
    settings.Save(new CallsignSerialSettings("COM12", 9600, 0xE0, 0x1C, 0x03, 0x1C));
    Assert(settings.Load() == new CallsignSerialSettings("COM12", 9600, 0xE0, 0x1C, 0x03, 0x1C),
        "Frequency color did not round-trip.");
    settings.Save(new CallsignSerialSettings("COM12", 9600, 0xE0, 0x1C, 0x03, 0x1C, 0x1F, 0xF0));
    Assert(settings.Load() == new CallsignSerialSettings("COM12", 9600, 0xE0, 0x1C, 0x03, 0x1C, 0x1F, 0xF0),
        "Independent TUNE colors did not round-trip.");
    settings.Save(new CallsignSerialSettings("COM12", 9600));
    Assert(settings.Load() == new CallsignSerialSettings("COM12", 9600), "Display settings did not round-trip.");
    settings.Save(new CallsignSerialSettings(null, 9600));
    Assert(settings.Load() == new CallsignSerialSettings(null, 9600), "Disabled display settings did not round-trip.");
    settings.Save(new CallsignSerialSettings("COM12", 3_000_000, ExternalSpectrumEnabled: true));
    Assert(settings.Load().ExternalSpectrumEnabled, "External spectrum setting did not round-trip.");
    System.IO.File.WriteAllText(path, "{\"PortName\":\"COM12\",\"BaudRate\":9600}");
    Assert(!settings.Load().ExternalSpectrumEnabled,
        "Legacy display settings did not default external spectrum to disabled.");
    System.IO.File.Delete(path);
    System.IO.Directory.Delete(System.IO.Path.GetDirectoryName(path)!);
}

{
    SerialPort.AvailablePorts = new[] { "COM12" };
    using var display = new CallsignSerialConnection();
    var config = FpgaSpectrumProtocol.CreateConfiguration(
        true, '2', new ReceiverFilterOsdState(3000, 200, true, 1950, true, 2500, null, 64));
    display.Update("COM12", 3_000_000, "K1ABC", 7_100_000,
        spectrumConfiguration: config);
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && SerialPort.Last.ByteWrites.Length >= 10);
    var port = SerialPort.Last;
    Assert(port.ByteWrites.Where(frame => frame.Length > 3 && frame[0] == 0xA5)
            .Skip(1).Where(frame => frame[2] is 0x0B or 0x0C or 0x0D or 0x0E or 0x0F or 0x0A)
            .Select(frame => frame[2])
            .SequenceEqual(new byte[] { 0x0B, 0x0C, 0x0D, 0x0E, 0x0F, 0x0A }),
        "Spectrum configuration was not serialized after ordinary display controls.");

    using var packetStarted = new ManualResetEventSlim();
    using var releasePacket = new ManualResetEventSlim();
    port.BeforeByteWrite = bytes =>
    {
        if (bytes.Length > 1000 && bytes[0] == 0 && bytes[^1] == 0)
        {
            packetStarted.Set();
            if (!releasePacket.Wait(TimeSpan.FromSeconds(2)))
                throw new TimeoutException("Test did not release the active binary packet.");
        }
    };
    display.SubmitSpectrum(Enumerable.Repeat(-50f, 2048).ToArray(), 48000, Stopwatch.GetTimestamp());
    Assert(packetStarted.Wait(TimeSpan.FromSeconds(2)), "The shared display worker did not send the pending spectrum.");
    display.Update("COM12", 3_000_000, "K1ABC", 7_200_000,
        spectrumConfiguration: config);
    releasePacket.Set();
    await WaitFor(() => port.ByteWrites.Length >= 12);
    Assert(port.ByteWrites.Any(frame => frame.Length > 1000 && frame[0] == 0 && frame[^1] == 0)
        && port.ByteWrites.Any(frame => frame.SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_200_000))),
        "A control frame was interleaved with a binary spectrum packet or lost its priority at the next packet boundary.");
    display.Update(null, 3_000_000, null, null, spectrumConfiguration: config);
    await WaitFor(() => !port.IsOpen);
    SerialPort.AvailablePorts = Array.Empty<string>();
}

CatChecks:
{
    var (connection, port, _) = Create();
    var frames = new List<string>();
    connection.CatFrameLogged += frames.Add;
    port.AfterWrite = frame =>
    {
        if (frame == "PS0;") port.LoseConnection();
    };
    connection.PowerOff();
    connection.Disconnect();
    Assert(port.Writes.SequenceEqual(new[] { "AI1;", "PS0;" }) && frames.Contains("[TX] PS0;"),
        "Power-off did not send PS0 as the last CAT command before port loss.");
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        await port.Inject("ST1;");
        port.AfterWrite = frame =>
        {
            if (frame == "ST;") _ = port.Inject("ST0;ST1;ST0;");
        };
        await Task.Run(connection.RequestInitialSplitState);
        await WaitFor(() => { lock (received) return received.Count >= 4; });
        lock (received)
            Assert(received.SequenceEqual(new[] { "ST1", "ST0", "ST1", "ST0" }),
                "The initial SPLIT response and asynchronous ST frames were not dispatched in wire order.");
        Assert(port.Writes.Count(frame => frame == "ST;") == 1,
            "Initial SPLIT synchronization did not send exactly one ST query.");
        port.AfterWrite = frame => { if (frame == "ST;") _ = port.Inject("ST2;"); };
        try
        {
            await Task.Run(connection.RequestInitialSplitState);
            throw new InvalidOperationException("An invalid initial SPLIT response was accepted.");
        }
        catch (System.IO.InvalidDataException) { }
        lock (received)
            Assert(received.Count == 4, "An invalid initial SPLIT response was published.");

        connection.Disconnect();
        connection.Connect("COM1", 4800);
        connection.EnableAutoInformation();
        var reconnectedPort = SerialPort.Last;
        reconnectedPort.AfterWrite = frame => { if (frame == "ST;") _ = reconnectedPort.Inject("ST1;"); };
        await Task.Run(connection.RequestInitialSplitState);
        await WaitFor(() => { lock (received) return received.Count == 5; });
        lock (received) Assert(received.Last() == "ST1", "Reconnect did not resynchronize SPLIT.");
        Assert(reconnectedPort.Writes.Count(frame => frame == "ST;") == 1,
            "Reconnect did not perform exactly one initial SPLIT read.");
    }
}

{
    var (connection, port, _) = Create();
    port.AfterWrite = frame =>
    {
        if (frame == "PS0;") throw new System.IO.IOException("Power-off write failed");
    };
    try
    {
        connection.PowerOff();
        throw new InvalidOperationException("A failed power-off write was accepted.");
    }
    catch (System.IO.IOException)
    {
    }
    connection.Disconnect();
    Assert(port.Writes.Last() == "AI0;", "Failed power-off disabled normal disconnect cleanup.");
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        port.AfterWrite = frame =>
        {
            if (frame == "PR1;") _ = port.Inject("PR10;");
        };
        var before = port.Writes.Length;
        await Task.Run(connection.RequestMicrophoneEqualizerEnabled);
        await WaitFor(() => { lock (received) return received.Count == 1; });
        lock (received)
            Assert(received[0] == "PR10"
                && CatSerialConnection.TryParseMicrophoneEqualizerEnabled(received[0], out var enabled) && !enabled,
                "Initial PR10 response was not dispatched as MIC EQ OFF.");
        Assert(port.Writes.Skip(before).SequenceEqual(new[] { "PR1;" }),
            "Initial MIC EQ read sent an unexpected CAT command.");
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        port.AfterWrite = frame =>
        {
            if (frame == "AO;") _ = port.Inject("PR11;AO050;");
            if (frame == "PR1;") _ = port.Inject("PR02;PR10;");
        };
        await Task.Run(connection.RequestAmcLevel);
        await Task.Run(connection.RequestMicrophoneEqualizerEnabled);
        await WaitFor(() => { lock (received) return received.Count >= 4; });
        lock (received)
            Assert(received.SequenceEqual(new[] { "PR11", "AO050", "PR02", "PR10" }),
                "AI frames were not dispatched independently of the active AO/PR1 query.");
        Assert(port.Writes.TakeLast(2).SequenceEqual(new[] { "AO;", "PR1;" }), "Initialization changed a setting.");
        foreach (var invalid in new[] { "AO000", "AO101", "AO-01", "AO50", "AO0010" })
            Assert(!CatSerialConnection.TryParseAmcLevel(invalid, out _), $"Invalid AMC frame {invalid}.");
        Assert(CatSerialConnection.TryParseAmcLevel("AO001", out var low) && low == 1
            && CatSerialConnection.TryParseAmcLevel("AO100", out var high) && high == 100
            && CatSerialConnection.TryParseMicrophoneEqualizerEnabled("PR10", out var off) && !off
            && CatSerialConnection.TryParseMicrophoneEqualizerEnabled("PR11", out var on) && on
            && !CatSerialConnection.TryParseMicrophoneEqualizerEnabled("PR12", out _)
            && !CatSerialConnection.TryParseMicrophoneEqualizerEnabled("PR02", out _)
            && !CatSerialConnection.TryParseProcessorEnabled("PR11", out _),
            "AMC bounds or PR selector/state parsing is incorrect.");
        connection.SetAmcLevel(1);
        connection.SetAmcLevel(50);
        connection.SetAmcLevel(100);
        connection.SetMicrophoneEqualizerEnabled(false);
        connection.SetMicrophoneEqualizerEnabled(true);
        Assert(port.Writes.TakeLast(5).SequenceEqual(new[] { "AO001;", "AO050;", "AO100;", "PR10;", "PR11;" }),
            "AMC/MIC EQ SET encoding is incorrect.");
        var before = port.Writes.Length;
        foreach (var invalid in new[] { 0, 101 })
        {
            try { connection.SetAmcLevel(invalid); throw new InvalidOperationException("Invalid AMC level accepted."); }
            catch (ArgumentOutOfRangeException) { }
        }
        Assert(port.Writes.Length == before, "Invalid AMC level was written.");
        port.AfterWrite = frame =>
        {
            if (frame == "AO;") _ = port.Inject("AO000;");
            if (frame == "PR1;") _ = port.Inject("PR12;");
        };
        foreach (var read in new Action[] { connection.RequestAmcLevel, connection.RequestMicrophoneEqualizerEnabled })
        {
            try { await Task.Run(read); throw new InvalidOperationException("Invalid response accepted."); }
            catch (InvalidDataException) { }
        }
        lock (received) Assert(received.Count == 4, "Invalid query response was published.");
        connection.Disconnect();
        connection.Connect("COM1", 4800);
        connection.EnableAutoInformation();
        var reconnect = SerialPort.Last;
        reconnect.AfterWrite = frame =>
        {
            if (frame == "AO;") _ = reconnect.Inject("AO099;");
            if (frame == "PR1;") _ = reconnect.Inject("PR11;");
        };
        await Task.Run(connection.RequestAmcLevel);
        await Task.Run(connection.RequestMicrophoneEqualizerEnabled);
        await WaitFor(() => { lock (received) return received.Count >= 6; });
        lock (received) Assert(received.TakeLast(2).SequenceEqual(new[] { "AO099", "PR11" }), "Reconnect did not resynchronize.");
        Assert(reconnect.Writes.Count(frame => frame == "AO;") == 1 && reconnect.Writes.Count(frame => frame == "PR1;") == 1,
            "Reconnect issued unexpected queries.");
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        port.AfterWrite = frame =>
        {
            if (frame == "MG;") _ = port.Inject("MG042;");
        };
        Assert(await Task.Run(connection.ReadMicrophoneGain) == 42,
            "MIC GAIN readback did not return the radio's current value.");
        await WaitFor(() => { lock (received) return received.Contains("MG042"); });
        Assert(CatSerialConnection.TryParseMicrophoneGain("MG000", out var minimum) && minimum == 0
            && CatSerialConnection.TryParseMicrophoneGain("MG100", out var maximum) && maximum == 100
            && !CatSerialConnection.TryParseMicrophoneGain("MG101", out _)
            && !CatSerialConnection.TryParseMicrophoneGain("MG-01", out _)
            && !CatSerialConnection.TryParseMicrophoneGain("MG42", out _),
            "MIC GAIN parsing did not validate the documented format and bounds.");
        connection.SetMicrophoneGain(0);
        connection.SetMicrophoneGain(43);
        connection.SetMicrophoneGain(100);
        Assert(port.Writes.TakeLast(3).SequenceEqual(new[] { "MG000;", "MG043;", "MG100;" })
            && !port.Writes.Any(frame => frame.StartsWith("MX", StringComparison.Ordinal)),
            "MIC GAIN writes used incorrect CAT frames or changed transmit state.");
        var writesBeforeInvalid = port.Writes.Length;
        foreach (var invalid in new[] { -1, 101 })
        {
            try { connection.SetMicrophoneGain(invalid); throw new InvalidOperationException("Invalid MIC GAIN accepted."); }
            catch (ArgumentOutOfRangeException) { }
        }
        Assert(port.Writes.Length == writesBeforeInvalid, "An invalid MIC GAIN setting sent a CAT command.");
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        port.AfterWrite = frame =>
        {
            if (frame == "PL;") _ = port.Inject("PL000;PL100;");
            if (frame == "PR0;") _ = port.Inject("PR00;PR01;PR02;");
        };
        await Task.Run(connection.RequestProcessorLevel);
        await Task.Run(connection.RequestProcessorEnabled);
        await WaitFor(() => { lock (received) return received.Count >= 5; });
        lock (received)
            Assert(received.SequenceEqual(new[] { "PL000", "PL100", "PR00", "PR01", "PR02" }),
                "Initial and unsolicited PROC frames were not dispatched in wire order.");
        Assert(port.Writes.TakeLast(2).SequenceEqual(new[] { "PL;", "PR0;" }),
            "PROC initialization sent a setting command.");
        Assert(CatSerialConnection.TryParseProcessorLevel("PL000", out var zero) && zero == 0
            && CatSerialConnection.TryParseProcessorLevel("PL100", out var max) && max == 100
            && !CatSerialConnection.TryParseProcessorLevel("PL101", out _)
            && !CatSerialConnection.TryParseProcessorLevel("PL-01", out _)
            && CatSerialConnection.TryParseProcessorEnabled("PR00", out var off) && !off
            && CatSerialConnection.TryParseProcessorEnabled("PR01", out var on) && on
            && CatSerialConnection.TryParseProcessorEnabled("PR02", out var documentedOn) && documentedOn
            && !CatSerialConnection.TryParseProcessorEnabled("PR12", out _)
            && !CatSerialConnection.TryParseProcessorEnabled("PR03", out _),
            "PROC CAT parsing did not validate the level boundaries and PR selector.");
        connection.SetProcessorLevel(1);
        connection.SetProcessorLevel(100);
        Assert(port.Writes.TakeLast(2).SequenceEqual(new[] { "PL001;", "PL100;" }),
            "PROC level writes used incorrect CAT frames.");
        foreach (var invalid in new[] { -1, 101 })
        {
            try { connection.SetProcessorLevel(invalid); throw new InvalidOperationException("Invalid PROC level accepted."); }
            catch (ArgumentOutOfRangeException) { }
        }
        port.AfterWrite = frame =>
        {
            if (frame == "PL;") _ = port.Inject("PL101;");
            if (frame == "PR0;") _ = port.Inject("PR03;");
        };
        foreach (var request in new Action[] { connection.RequestProcessorLevel, connection.RequestProcessorEnabled })
        {
            try { await Task.Run(request); throw new InvalidOperationException("Invalid PROC readback accepted."); }
            catch (System.IO.InvalidDataException) { }
        }
        lock (received) Assert(received.Count == 5, "Invalid PROC readbacks were published.");
        connection.Disconnect();
        connection.Connect("COM1", 4800);
        connection.EnableAutoInformation();
        var reconnect = SerialPort.Last;
        reconnect.AfterWrite = frame =>
        {
            if (frame == "PL;") _ = reconnect.Inject("PL045;");
            if (frame == "PR0;") _ = reconnect.Inject("PR02;");
        };
        await Task.Run(connection.RequestProcessorLevel);
        await Task.Run(connection.RequestProcessorEnabled);
        await WaitFor(() => { lock (received) return received.Count >= 7; });
        lock (received) Assert(received.TakeLast(2).SequenceEqual(new[] { "PL045", "PR02" }),
            "PROC did not resynchronize on reconnect.");
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        port.AfterWrite = frame =>
        {
            if (frame == "PR0;") _ = port.Inject("PR00;");
            if (frame == "PL;") _ = port.Inject("?;");
        };
        await Task.Run(() => connection.SetProcessorLevel(0));
        Assert(port.Writes.TakeLast(2).SequenceEqual(new[] { "PR00;", "PR0;" }) && !port.Writes.Contains("PL;"),
            "PROC OFF must be confirmed through the switch even when the radio rejects PL reads.");
        await WaitFor(() => { lock (received) return received.Contains("PR00"); });

        port.AfterWrite = frame =>
        {
            if (frame == "PR0;") _ = port.Inject("PR01;");
        };
        try
        {
            await Task.Run(() => connection.SetProcessorLevel(0));
            throw new InvalidOperationException("Unapplied PROC OFF was accepted.");
        }
        catch (System.IO.InvalidDataException) { }
        await WaitFor(() => { lock (received) return received.Contains("PR01"); });

        port.AfterWrite = frame =>
        {
            if (frame == "PR00;") _ = port.Inject("?;");
        };
        try
        {
            await Task.Run(() => connection.SetProcessorLevel(0));
            throw new InvalidOperationException("Rejected PROC OFF was accepted.");
        }
        catch (System.IO.InvalidDataException) { }
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        port.AfterWrite = frame =>
        {
            var response = frame switch
            {
                "RG0;" => "RG0000;",
                "RG1;" => "RG1255;",
                "SQ0;" => "SQ0255;",
                "SQ1;" => "SQ1000;",
                _ => null
            };
            if (response is not null) _ = port.Inject(response);
        };
        Assert(connection.ReadReceiverLevel("RG", 0) == 0
            && connection.ReadReceiverLevel("RG", 1) == 255
            && connection.ReadReceiverLevel("SQ", 0) == 255
            && connection.ReadReceiverLevel("SQ", 1) == 0,
            "Receiver reads lost boundary values or mixed MAIN and SUB.");
        Assert(port.Writes.TakeLast(4).SequenceEqual(new[] { "RG0;", "RG1;", "SQ0;", "SQ1;" }),
            "Receiver initialization did not use read-only CAT commands.");
        connection.SetRfGain(0, 5);
        connection.SetRfGain(1, 250);
        connection.SetSquelch(0, 250);
        connection.SetSquelch(1, 5);
        Assert(port.Writes.TakeLast(4).SequenceEqual(new[] { "RG0005;", "RG1250;", "SQ0250;", "SQ1005;" }),
            "Encoder adjustment CAT writes used an incorrect side or value.");
        Assert(CatSerialConnection.TryParseReceiverLevel("RG1128", "RG", out var vfo, out var level)
            && vfo == 1 && level == 128
            && CatSerialConnection.TryParseReceiverLevel("SQ0000", "SQ", out vfo, out level)
            && vfo == 0 && level == 0,
            "Receiver Auto Information parsing failed.");
        foreach (var invalid in new[] { "RG2255", "RG0256", "RG0-01", "RG001", "SQ0128" })
            Assert(!CatSerialConnection.TryParseReceiverLevel(invalid, "RG", out _, out _),
                $"Invalid receiver frame was accepted: {invalid}.");
        port.AfterWrite = frame => { if (frame == "RG0;") _ = port.Inject("RG0256;"); };
        try
        {
            connection.ReadReceiverLevel("RG", 0);
            throw new InvalidOperationException("Out-of-range receiver readback was accepted.");
        }
        catch (System.IO.InvalidDataException) { }
    }
}

{
    var (connection, port, _) = Create();
    using (connection)
    {
        port.AfterWrite = frame =>
        {
            if (frame == "VM0;") _ = port.Inject("VM011;");
            if (frame == "VM1;") _ = port.Inject("VM100;");
        };
        var memoryModes = connection.ReadVfoMemoryModes();
        Assert(memoryModes.Main && !memoryModes.Sub,
            "VFO/Memory readback did not preserve the independent MAIN and SUB modes.");
        Assert(port.Writes.TakeLast(2).SequenceEqual(new[] { "VM0;", "VM1;" }),
            "VFO/Memory mode readback did not query both CAT sides.");
        foreach (var (frame, side, mode) in new[]
        {
            ("IF00000144900000+000000H20002", 0, 'H'),
            ("IF00000144900000+000000B20002", 0, 'B'),
            ("OI00000144900000+000000B20002", 1, 'B')
        })
        {
            Assert(RadioCatParser.TryParseVfoInformation(frame, out var vfo, out var frequency, out var code, out var source)
                && vfo == side && frequency == 144900000 && code == mode
                && source == RadioCatParser.VfoSource.MemoryTune,
                $"Memory Tune was not parsed correctly for {frame}.");
        }

        Assert(CatSerialConnection.TryParseVfoMemoryMode("VM111", out var memoryVfo, out var isMemory)
            && memoryVfo == 1 && isMemory,
            "A SUB Memory-mode Auto Information frame was not parsed.");
        Assert(!CatSerialConnection.TryParseVfoMemoryMode("VM012", out _, out _),
            "An unsupported VFO/Memory mode was accepted.");
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        var side = 0;
        var transmitting = false;
        var ignoreWrite = false;
        var invalidSide = false;
        port.AfterWrite = frame =>
        {
            if (frame == "FT;") _ = port.Inject(invalidSide ? "FT2;" : $"FT{side};");
            if (frame == "RI0;") _ = port.Inject(transmitting ? "RI00010000;" : "RI00000000;");
            if (!ignoreWrite && frame == "FT0;") side = 0;
            if (!ignoreWrite && frame == "FT1;") side = 1;
        };
        var start = port.Writes.Length;
        Assert(connection.ToggleTransmitVfo() == (false, 1, 1)
            && connection.ToggleTransmitVfo() == (false, 0, 0),
            "Transmit side did not toggle and confirm in both directions.");
        side = 1;
        Assert(connection.ToggleTransmitVfo() == (false, 0, 0),
            "Toggle ignored a side changed directly on the radio.");
        transmitting = true;
        Assert(connection.ToggleTransmitVfo() == (true, 0, 0),
            "Transmit side toggle was not blocked during transmission.");
        transmitting = false;
        ignoreWrite = true;
        Assert(connection.ToggleTransmitVfo() == (false, 1, 0),
            "A rejected transmit side write was not detected.");
        invalidSide = true;
        try
        {
            connection.ToggleTransmitVfo();
            throw new InvalidOperationException("Invalid transmit side was accepted.");
        }
        catch (InvalidDataException) { }
        Assert(port.Writes.Skip(start).SequenceEqual(new[] {
            "FT;", "RI0;", "FT1;", "FT;",
            "FT;", "RI0;", "FT0;", "FT;",
            "FT;", "RI0;", "FT0;", "FT;",
            "FT;", "RI0;",
            "FT;", "RI0;", "FT1;", "FT;",
            "FT;"
        }), "Transmit side toggle sent unexpected CAT commands.");
        lock (received)
            Assert(received.SequenceEqual(new[] {
                "FT0", "RI00000000", "FT1", "FT1", "RI00000000", "FT0",
                "FT1", "RI00000000", "FT0", "FT0", "RI00010000",
                "FT0", "RI00000000", "FT0"
            }), "Transmit side and status responses were not dispatched in CAT wire order.");
    }
}

{
    var (connection, port, _) = Create();
    using (connection)
    {
        var split = false;
        var ignoreSplitEnable = false;
        port.AfterWrite = frame =>
        {
            if (frame == "ST1;" && !ignoreSplitEnable) split = true;
            if (frame == "ST0;") split = false;
            if (frame == "ST;") _ = port.Inject($"ST{(split ? 1 : 0)};");
        };

        Assert(!connection.ReadSplitState(), "ST; did not report disabled SPLIT.");
        Assert(connection.SetSplitState(true), "ST1; was not confirmed by ST; readback.");
        Assert(!connection.SetSplitState(false), "ST0; was not confirmed by ST; readback.");
        ignoreSplitEnable = true;
        Assert(!connection.SetSplitState(true), "A rejected ST1; command was not detected by ST; readback.");
        connection.SwapMainSub();

        Assert(port.Writes.TakeLast(8).SequenceEqual(
            new[] { "ST;", "ST1;", "ST;", "ST0;", "ST;", "ST1;", "ST;", "SV;" }),
            "SPLIT set/readback or MAIN/SUB swap sent unexpected CAT commands.");
        Assert(CatSerialConnection.TryParseSplitState("ST1", out var enabled) && enabled
            && CatSerialConnection.TryParseSplitState("ST0", out var disabled) && !disabled
            && !CatSerialConnection.TryParseSplitState("ST2", out _)
            && !CatSerialConnection.TryParseSplitState("ST", out _),
            "SPLIT CAT response parsing accepted an invalid state.");
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        port.AfterWrite = frame =>
        {
            if (frame == "FA;") _ = port.Inject("FA014074000;");
            if (frame == "FB;") _ = port.Inject("FB145500001;");
        };
        Assert(connection.SetAndReadFrequency(0, 14_074_000) == 14_074_000,
            "MAIN frequency readback was incorrect.");
        Assert(connection.SetAndReadFrequency(1, 145_500_000) == 145_500_001,
            "Frequency readback did not report the actual value returned by the radio.");
        Assert(port.Writes.TakeLast(4).SequenceEqual(new[] { "FA014074000;", "FA;", "FB145500000;", "FB;" }),
            "Direct frequency entry did not set and read the correct VFOs without changing mode.");
        port.AfterWrite = null;
        port.ReadTimeout = 50;
        try
        {
            connection.SetAndReadFrequency(0, 7_100_000);
            throw new InvalidOperationException("The missing frequency response did not time out.");
        }
        catch (TimeoutException)
        {
        }
        port.ReadTimeout = 1000;
        port.AfterWrite = frame =>
        {
            if (frame == "ID;") _ = port.Inject("FA007100000;ID0840;");
            if (frame == "FA;") _ = port.Inject("FA007100000;");
        };
        Assert(connection.SetAndReadFrequency(0, 7_100_000) == 7_100_000,
            "A valid frequency response was blocked after recovery from a previous timeout.");
        Assert(port.Writes.TakeLast(3).SequenceEqual(new[] { "ID;", "FA007100000;", "FA;" }),
            "A CAT synchronization query was not completed before the next frequency transaction.");
        lock (received)
        {
            Assert(received.Contains("FA007100000"),
                "A late frequency response was not dispatched as asynchronous state during resynchronization.");
        }
        var communication = connection.GetCommunicationSnapshot();
        Assert(communication.TotalTimeouts == 1 && communication.Resynchronizations == 1
            && communication.QueriesSent == 5 && communication.FramesReceived >= 5
            && communication.AverageResponseMilliseconds > 0
            && communication.MaximumResponseMilliseconds >= communication.AverageResponseMilliseconds,
            "CAT communication diagnostics did not record timeout recovery and response metrics.");
        var count = port.Writes.Length;
        foreach (var (vfo, frequency) in new[] { (-1, 1), (2, 1), (0, -1), (1, 1_000_000_000) })
        {
            try
            {
                connection.SetAndReadFrequency(vfo, frequency);
                throw new InvalidOperationException("Invalid direct frequency entry was accepted.");
            }
            catch (ArgumentOutOfRangeException)
            {
            }
        }
        Assert(port.Writes.Length == count, "Invalid direct frequency entry sent a CAT command.");
        port.AfterWrite = frame =>
        {
            if (frame == "FA;") _ = port.Inject("?;");
        };
        try
        {
            connection.SetAndReadFrequency(0, 7_100_000);
            throw new InvalidOperationException("Rejected frequency command was accepted.");
        }
        catch (System.IO.InvalidDataException)
        {
        }
        port.AfterWrite = null;
        await Task.Run(() => connection.SetFrequencyAndMode(0, 14_074_000, 'C'));
        Assert(port.Writes.Contains("FA014074000;") && port.Writes.Contains("MD0C;"),
            "Selecting a pinned frequency did not restore its frequency and emission.");
        port.AfterWrite = frame =>
        {
            if (frame == "FB;") _ = port.Inject("FB145500000;");
        };
        Assert(await Task.Run(() => connection.SetAndReadFrequencyAndMode(1, 145_500_000, '2')) == 145_500_000,
            "Pinned frequency selection did not read back the radio frequency.");
        Assert(port.Writes.TakeLast(3).SequenceEqual(new[] { "FB145500000;", "MD12;", "FB;" }),
            "Pinned frequency selection did not wait for the corresponding VFO readback.");
    }
}

{
    using var connection = new CatSerialConnection(new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path));
    var frames = new List<string>();
    connection.CatFrameLogged += frames.Add;
    connection.Connect("COM1", 4800);
    var port = SerialPort.Last;
    var identification = Task.Run(connection.VerifyRadioIdentification);
    await WaitFor(() => port.Writes.Contains("ID;"));
    await port.Inject("ID08");
    Assert(!identification.IsCompleted, "An incomplete identification was accepted.");
    await port.Inject("40;");
    await identification;
    Assert(frames.Contains("[TX] ID;") && frames.Contains("[RX] ID0840;"),
        "The identification exchange was not logged.");
}

foreach (var response in new[] { "ID1234", "ID084", "ID08400" })
{
    using var connection = new CatSerialConnection(new CatDiagnosticsService(defaultLogsFolder: TestDiagnosticsRoot.Path));
    connection.Connect("COM1", 4800);
    var port = SerialPort.Last;
    var identification = Task.Run(connection.VerifyRadioIdentification);
    await WaitFor(() => port.Writes.Contains("ID;"));
    await port.Inject(response + ";");
    try
    {
        await identification;
        throw new InvalidOperationException("An incorrect identification was accepted.");
    }
    catch (UnsupportedRadioException exception)
    {
        Assert(exception.Message.Contains(response, StringComparison.Ordinal)
            && exception.Message.Contains("ID0840", StringComparison.Ordinal),
            "The identification error did not include both actual and expected IDs.");
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        var first = Task.Run(connection.RequestDLevel);
        await WaitFor(() => port.Writes.Contains("SS04;"));
        var second = Task.Run(connection.RequestNoiseBlankerLevel);
        var write = Task.Run(() => connection.SetAudioGain(0, 100));
        await Task.Delay(50);
        Assert(!port.Writes.Contains("NL0;") && !port.Writes.Contains("AG0100;"),
            "Another command was sent before the D-LEVEL response.");
        _ = port.Inject("FA000014074;SS04+01.0;");
        await first;
        await WaitFor(() => port.Writes.Contains("NL0;"));
        var third = Task.Run(connection.RequestDigitalNoiseReductionLevel);
        await Task.Delay(50);
        Assert(!port.Writes.Contains("RL0;"), "DNR was queried before the NB response.");
        _ = port.Inject("NL0005;");
        await second;
        await WaitFor(() => port.Writes.Contains("RL0;"));
        _ = port.Inject("RL005;");
        await Task.WhenAll(third, write);
        lock (received)
        {
            Assert(received.Contains("FA000014074") && received.Contains("SS04+01.0")
                && received.Contains("NL0005") && received.Contains("RL005"),
                "A query or unsolicited response was not dispatched.");
        }
    }
}

foreach (var isPeak in new[] { false, true })
{
    var (connection, port, received) = Create();
    using (connection)
    {
        var clock = new Stopwatch();
        long queryDelay = -1;
        var setCommand = $"EX030513{(isPeak ? '1' : '0')};";
        connection.CatFrameLogged += frame =>
        {
            if (frame == $"[TX] {setCommand}") clock.Start();
            if (frame == "[TX] EX030513;") queryDelay = clock.ElapsedMilliseconds;
        };
        var change = Task.Run(() => connection.SetAndRequestMeterDetector(isPeak));
        await WaitFor(() => port.Writes.Contains(setCommand));
        var otherCommand = Task.Run(() => connection.SetAudioGain(0, 42));
        await WaitFor(() => port.Writes.Contains("EX030513;"));
        Assert(queryDelay >= 200, "The detector was queried before the radio had time to apply the setting.");
        Assert(!port.Writes.Contains("AG0042;"), "Another command interrupted the detector change.");
        _ = port.Inject(setCommand);
        await Task.WhenAll(change, otherCommand);
        lock (received)
        {
            Assert(received.Contains(setCommand.TrimEnd(';')), "The detector readback was not dispatched.");
        }
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        Assert(CatSerialConnection.TryParseTuningSpeed("FN0", out var normalSpeed) && normalSpeed == 0,
            "The normal tuning speed was not parsed.");
        Assert(CatSerialConnection.TryParseTuningSpeed("FN1", out var slowSpeed) && slowSpeed == 1,
            "The slow tuning speed was not parsed.");
        Assert(CatSerialConnection.TryParseTuningSpeed("FN2", out var fastSpeed) && fastSpeed == 2,
            "The fast tuning speed was not parsed.");
        Assert(!CatSerialConnection.TryParseTuningSpeed("FN3", out _)
            && !CatSerialConnection.TryParseTuningSpeed("FN", out _)
            && !CatSerialConnection.TryParseTuningSpeed("EX0306010", out _),
            "An unsupported or malformed tuning speed was accepted.");

        var read = Task.Run(connection.ReadTuningSpeed);
        await WaitFor(() => port.Writes.Contains("FN;"));
        _ = port.Inject("FN2;");
        Assert(await read == 2, "The CAT tuning speed query returned the wrong value.");

        connection.SetTuningSpeed(1);
        Assert(port.Writes.Last() == "FN1;", "The slow tuning speed command was incorrect.");
        _ = port.Inject("FN0;");
        await WaitFor(() =>
        {
            lock (received) return received.Contains("FN0");
        });

        try
        {
            connection.SetTuningSpeed(3);
            throw new InvalidOperationException("An unsupported tuning speed was accepted.");
        }
        catch (ArgumentOutOfRangeException) { }
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        var frames = new List<string>();
        connection.CatFrameLogged += frame => { lock (frames) frames.Add(frame); };
        var initialWriteCount = port.Writes.Length;
        var rejected = Task.Run(connection.ReadFuncKnobFunction);
        await WaitFor(() => port.Writes.Contains("SF0;"));
        _ = port.Inject("?;");
        Assert(await rejected is null, "A rejected FUNC query did not leave the function unknown.");
        lock (frames) Assert(frames.Contains("[RX] ?;"), "The rejected FUNC query was not logged.");
        Assert(port.Writes.Length == initialWriteCount + 1, "The rejected FUNC query changed the radio setting.");

        var deferredRejected = Task.Run(() => connection.ReadFuncKnobFunction(classifyRejected: true));
        await WaitFor(() => port.Writes.Length == initialWriteCount + 2);
        _ = port.Inject("?;");
        try
        {
            await deferredRejected;
            throw new InvalidOperationException("A classified FUNC rejection did not expose its retry disposition.");
        }
        catch (CatCommandRejectedException) { }

        var malformed = Task.Run(connection.ReadFuncKnobFunction);
        await WaitFor(() => port.Writes.Length == initialWriteCount + 3);
        _ = port.Inject("SF0Z;");
        try
        {
            await malformed;
            throw new InvalidOperationException("An invalid FUNC response was accepted.");
        }
        catch (System.IO.InvalidDataException) { }

        var otherQuery = Task.Run(connection.ReadTuningSpeed);
        await WaitFor(() => port.Writes.Contains("FN;"));
        _ = port.Inject("?;");
        try
        {
            await otherQuery;
            throw new InvalidOperationException("A rejected non-FUNC query was accepted.");
        }
        catch (System.IO.InvalidDataException) { }

        await port.Inject("SF0D;");
        await WaitFor(() => { lock (received) return received.Contains("SF0D"); });
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        var detector = Task.Run(connection.RequestMeterDetector);
        await WaitFor(() => port.Writes.Contains("EX030513;"));
        var power = Task.Run(connection.RequestRfPower);
        await Task.Delay(50);
        Assert(!port.Writes.Contains("PC;"), "Power was queried before the detector response.");
        _ = port.Inject("EX0305131;");
        await detector;
        await WaitFor(() => port.Writes.Contains("PC;"));
        _ = port.Inject("PC2005;");
        await power;
        lock (received)
        {
            Assert(received.Contains("EX0305131") && received.Contains("PC2005"), "Readback responses were not dispatched.");
        }
    }
}

{
    var (connection, port, _) = Create();
    using (connection)
    {
        var request = Task.Run(connection.RequestRfPower);
        await WaitFor(() => port.Writes.Contains("PC;"));
        try { await request; throw new InvalidOperationException("Missing response did not time out."); }
        catch (TimeoutException) { }
        port.AfterWrite = frame => { if (frame == "ID;") _ = port.Inject("ID0840;"); };
        connection.SetAudioGain(0, 10);
        Assert(port.Writes.TakeLast(2).SequenceEqual(new[] { "ID;", "AG0010;" }),
            "A setting command was not preceded by recovery after a timeout.");
        connection.Disconnect();
        Assert(!port.IsOpen, "The serial port remained open after disconnect.");
        Assert(port.Writes.Contains("AI0;"), "Normal disconnect did not disable Auto Information.");
        connection.Connect("COM1", 4800);
        connection.SetAudioGain(0, 10);
        Assert(SerialPort.Last.Writes.Contains("AG0010;"), "Reconnection did not clear the fault.");
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        await port.Inject("NL0");
        var query = Task.Run(connection.ReadFuncKnobFunction);
        await WaitFor(() => port.Writes.Contains("SF0;"));
        var notification = port.Inject("005;SF01;");
        Assert(await query == 1, "The FUNC query returned the wrong value.");
        await notification;
        lock (received) Assert(received.Contains("NL0005"), "A fragmented unsolicited response was lost.");
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        port.AfterWrite = frame =>
        {
            if (frame == "FN;")
            {
                _ = port.Inject(string.Concat(Enumerable.Repeat("RM0000000;", 2000)) + "FN2;");
            }
        };
        Assert(await Task.Run(connection.ReadTuningSpeed) == 2,
            "A query response was lost while dispatching a burst of Auto Information frames.");
        await WaitFor(() =>
        {
            lock (received) return received.Count == 2000;
        });
        lock (received)
        {
            Assert(received.All(frame => frame == "RM0000000"),
                "The CAT reader corrupted or reordered Auto Information frames in a burst.");
        }
    }
}

{
    var (connection, port, received) = Create();
    using (connection)
    {
        await port.Inject("TX2;TX0;BI1;");
        await WaitFor(() => received.Count >= 3);
        lock (received)
        {
            Assert(received.Contains("TX2") && received.Contains("TX0") && received.Contains("BI1"),
                "Transmit or band-information Auto Information frames were lost.");
        }
    }
}

{
    var (connection, port, _) = Create();
    using (connection)
    {
        var settings = Task.Run(connection.ReadRfPowerSettings);
        await WaitFor(() => port.Writes.Contains("PC;"));
        _ = port.Inject("PC2005;");
        await WaitFor(() => port.Writes.Contains("EX030705;"));
        try { await settings; throw new InvalidOperationException("Missing power-limit response did not time out."); }
        catch (TimeoutException) { }
        Assert(!port.Writes.Contains("EX030706;"), "The next power-limit query followed a timeout.");
    }
}

{
    var (connection, port, _) = Create();
    var query = Task.Run(connection.ReadTuningSpeed);
    await WaitFor(() => port.Writes.Contains("FN;"));
    connection.Disconnect();
    try
    {
        await query;
        throw new InvalidOperationException("Disconnect did not cancel the active CAT transaction.");
    }
    catch (InvalidOperationException exception) when (exception.Message.Contains("CAT connection was closed.", StringComparison.Ordinal))
    {
    }
    Assert(!port.IsOpen, "Disconnect left the port open while a CAT transaction was pending.");
    connection.Dispose();
}

{
    var folder = Path.Combine(TestDiagnosticsRoot.Path, "ordering");
    Directory.CreateDirectory(folder);
    var diagnostics = new CatDiagnosticsService(
        defaultLogsFolder: Path.Combine(TestDiagnosticsRoot.Path, "ordering-default"),
        maxFileBytes: 900,
        maxTotalBytes: 32 * 1024);
    diagnostics.SetContinuousLogFolder(folder);
    for (var index = 0; index < 30; index++)
    {
        diagnostics.Record("test.frame", direction: "TX", frame: new string((char)('A' + index % 20), 90));
    }
    diagnostics.Dispose();

    var paths = Directory.GetFiles(folder, "CAT-session-*.jsonl");
    Assert(paths.Length > 1, "The continuous CAT log did not rotate at the configured size.");
    Assert(paths.All(path => new FileInfo(path).Length <= 900),
        "A rotated continuous CAT file exceeded its configured size.");
    var events = paths.SelectMany(path => File.ReadAllLines(path))
        .Select(line => System.Text.Json.JsonDocument.Parse(line))
        .Select(document => new
        {
            Sequence = document.RootElement.GetProperty("sequence").GetInt64(),
            Timestamp = document.RootElement.GetProperty("timestampUtc").GetDateTimeOffset(),
            Monotonic = document.RootElement.GetProperty("monotonicMilliseconds").GetDouble(),
            Direction = document.RootElement.GetProperty("direction").GetString(),
            NullFieldsOmitted = !document.RootElement.TryGetProperty("reason", out _)
                && !document.RootElement.TryGetProperty("expectedResponse", out _)
                && !document.RootElement.TryGetProperty("continuousLogFolder", out _)
        })
        .OrderBy(item => item.Sequence)
        .ToArray();
    Assert(events.Length == 30
        && events.Zip(events.Skip(1), (left, right) =>
            left.Sequence < right.Sequence && left.Monotonic < right.Monotonic
            && left.Timestamp <= right.Timestamp).All(value => value)
        && events.All(item => item.Direction == "TX" && item.NullFieldsOmitted),
        "CAT diagnostic timestamps, directions, or event ordering were incorrect.");
}

{
    var firstFolder = Path.Combine(TestDiagnosticsRoot.Path, "session-metadata-first");
    var secondFolder = Path.Combine(TestDiagnosticsRoot.Path, "session-metadata-second");
    Directory.CreateDirectory(firstFolder);
    Directory.CreateDirectory(secondFolder);
    var diagnostics = new CatDiagnosticsService(
        defaultLogsFolder: Path.Combine(TestDiagnosticsRoot.Path, "session-metadata-default"));
    diagnostics.SetContinuousLogFolder(firstFolder);
    var sessionId = Guid.NewGuid();
    diagnostics.SetSession(sessionId);
    diagnostics.Record("test.frame", direction: "TX", frame: "FA;");
    diagnostics.SetContinuousLogFolder(secondFolder);
    diagnostics.Record("test.frame", direction: "RX", frame: "FA0000710000;");
    diagnostics.Dispose();

    var entries = Directory.GetFiles(firstFolder, "CAT-session-*.jsonl")
        .Concat(Directory.GetFiles(secondFolder, "CAT-session-*.jsonl"))
        .SelectMany(path => File.ReadAllLines(path))
        .Select(line => System.Text.Json.JsonDocument.Parse(line).RootElement.Clone())
        .ToArray();
    var metadata = entries.Where(entry => entry.GetProperty("event").GetString() == "session.metadata").ToArray();
    Assert(metadata.Length == 2
        && metadata.All(entry => entry.GetProperty("sessionId").GetString() == sessionId.ToString("N"))
        && metadata.Select(entry => entry.GetProperty("sessionMetadata").GetProperty("continuousLogFolder").GetString())
            .OrderBy(path => path, StringComparer.OrdinalIgnoreCase)
            .SequenceEqual(new[] { firstFolder, secondFolder }.OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
        && entries.All(entry => !entry.TryGetProperty("continuousLogFolder", out _))
        && entries.Where(entry => entry.GetProperty("event").GetString() == "test.frame")
            .All(entry => !entry.TryGetProperty("reason", out _)
                && !entry.TryGetProperty("sessionMetadata", out _)),
        "Continuous log-folder metadata was repeated on each event or null fields were serialized.");
}

{
    var folder = Path.Combine(TestDiagnosticsRoot.Path, "bounded-total");
    var secondFolder = Path.Combine(TestDiagnosticsRoot.Path, "bounded-total-second");
    var defaultLogs = Path.Combine(TestDiagnosticsRoot.Path, "bounded-default");
    Directory.CreateDirectory(folder);
    Directory.CreateDirectory(secondFolder);
    var userFile = Path.Combine(folder, "user-data.txt");
    File.WriteAllText(userFile, "preserve");
    var diagnostics = new CatDiagnosticsService(
        defaultLogsFolder: defaultLogs,
        maxFileBytes: 700,
        maxTotalBytes: 1400);
    diagnostics.SetContinuousLogFolder(folder);
    for (var index = 0; index < 80; index++)
    {
        diagnostics.Record("test.frame", direction: "RX", frame: new string('X', 120));
    }
    diagnostics.Dispose();
    var secondDiagnostics = new CatDiagnosticsService(
        defaultLogsFolder: defaultLogs,
        maxFileBytes: 700,
        maxTotalBytes: 1400);
    secondDiagnostics.SetContinuousLogFolder(secondFolder);
    for (var index = 0; index < 80; index++)
    {
        secondDiagnostics.Record("test.frame", direction: "RX", frame: new string('Y', 120));
    }
    secondDiagnostics.Dispose();
    var files = Directory.GetFiles(folder, "CAT-session-*.jsonl")
        .Concat(Directory.GetFiles(secondFolder, "CAT-session-*.jsonl"))
        .ToArray();
    Assert(files.Length > 0 && files.Sum(path => new FileInfo(path).Length) <= 1400
        && File.Exists(userFile),
        "The CAT diagnostics total storage budget did not cover changed folders or deleted unrelated data.");
}

{
    var defaultLogs = Path.Combine(TestDiagnosticsRoot.Path, "incident-default");
    var diagnostics = new CatDiagnosticsService(defaultLogsFolder: defaultLogs,
        incidentTail: TimeSpan.FromMilliseconds(100));
    diagnostics.Record("before.failure", reason: "ring context");
    diagnostics.Record("query.timeout", transactionId: 7, expectedResponse: "FA",
        reason: "simulated timeout", critical: true);
    await Task.Delay(35);
    diagnostics.Record("transport.error", reason: "related transport failure", critical: true);
    await Task.Delay(35);
    diagnostics.Record("after.failure", reason: "recovery context");
    diagnostics.Dispose();

    var incidentFiles = Directory.GetFiles(Path.Combine(defaultLogs, "Incidents"), "CAT-incident-*.json");
    Assert(incidentFiles.Length == 1, "A query timeout without continuous logging did not create an incident report.");
    var report = File.ReadAllText(incidentFiles[0]);
    Assert(report.Contains("simulated timeout", StringComparison.Ordinal)
        && report.Contains("related transport failure", StringComparison.Ordinal)
        && report.Contains("before.failure", StringComparison.Ordinal)
        && report.Contains("after.failure", StringComparison.Ordinal)
        && report.Contains("triggeredAtUtc", StringComparison.Ordinal),
        "The incident report did not preserve its reason, trigger timestamp, and pre/post-error events.");
}

{
    var diagnostics = new CatDiagnosticsService(
        defaultLogsFolder: Path.Combine(TestDiagnosticsRoot.Path, "ring-default"),
        maxRingEvents: 3,
        maxRingBytes: 16 * 1024,
        ringWindow: TimeSpan.FromMilliseconds(100));
    for (var index = 0; index < 5; index++)
    {
        diagnostics.Record("ring.event", frame: index.ToString());
    }

    var bounded = diagnostics.GetRecentEvents();
    Assert(bounded.Count == 3 && bounded.Select(entry => entry.Frame).SequenceEqual(new[] { "2", "3", "4" }),
        "The CAT diagnostics ring did not enforce its event-count limit in sequence order.");
    await Task.Delay(120);
    diagnostics.Record("ring.fresh");
    Assert(diagnostics.GetRecentEvents().Count == 1,
        "The CAT diagnostics ring retained events older than its configured time window.");
    diagnostics.Dispose();
}

{
    var folder = Path.Combine(TestDiagnosticsRoot.Path, "failed-storage");
    Directory.CreateDirectory(folder);
    var storageError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
    var diagnostics = new CatDiagnosticsService(
        defaultLogsFolder: Path.Combine(TestDiagnosticsRoot.Path, "failed-storage-default"),
        openWrite: _ => throw new IOException("Simulated storage failure."));
    diagnostics.StorageError += exception => storageError.TrySetResult(exception);
    diagnostics.SetContinuousLogFolder(folder);
    var started = Stopwatch.StartNew();
    diagnostics.Record("transport.error", reason: "radio transport remains independent", critical: true);
    Assert(started.Elapsed < TimeSpan.FromMilliseconds(100),
        "A storage failure blocked the CAT diagnostics producer.");
    Assert((await storageError.Task.WaitAsync(TimeSpan.FromSeconds(5))).Message.Contains(
            "Simulated storage failure.", StringComparison.Ordinal),
        "A diagnostics writer failure was not surfaced.");
    Assert(diagnostics.GetRecentEvents().Any(entry => entry.Event == "transport.error"),
        "A failed file writer prevented the in-memory diagnostic ring from recording an event.");
    diagnostics.Dispose();
}

{
    var defaultLogs = Path.Combine(TestDiagnosticsRoot.Path, "fallback-default");
    var unavailableFolder = Path.Combine(TestDiagnosticsRoot.Path, "unavailable", "selected");
    var diagnostics = new CatDiagnosticsService(defaultLogsFolder: defaultLogs);
    diagnostics.SetContinuousLogFolder(unavailableFolder);
    var storageError = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
    diagnostics.StorageError += exception => storageError.TrySetResult(exception);
    diagnostics.Record("query.timeout", expectedResponse: "ID0840",
        reason: "fallback test", critical: true);
    await storageError.Task.WaitAsync(TimeSpan.FromSeconds(5));
    diagnostics.Dispose();
    Assert(!Directory.Exists(unavailableFolder)
        && Directory.GetFiles(Path.Combine(defaultLogs, "Incidents"), "CAT-incident-*.json").Length == 1,
        "An unavailable user log folder was not bypassed in favor of the default incident directory.");
}

{
    var folder = Path.Combine(TestDiagnosticsRoot.Path, "slow-storage");
    var defaultLogs = Path.Combine(TestDiagnosticsRoot.Path, "slow-default");
    Directory.CreateDirectory(folder);
    using var releaseWriter = new ManualResetEventSlim();
    var slowStreamEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    Stream OpenForTest(string path) => path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)
        ? new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read,
            4096, FileOptions.Asynchronous)
        : new BlockingWriteStream(releaseWriter, slowStreamEntered);

    var diagnostics = new CatDiagnosticsService(defaultLogsFolder: defaultLogs,
        routineCapacity: 1, criticalCapacity: 1, maxFileBytes: 64 * 1024,
        maxTotalBytes: 256 * 1024, openWrite: OpenForTest);
    diagnostics.SetContinuousLogFolder(folder);
    diagnostics.Record("writer.warmup");
    await slowStreamEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));

    for (var index = 0; index < 20; index++)
    {
        diagnostics.Record("test.backpressure", frame: index.ToString());
    }
    diagnostics.Record("query.timeout", expectedResponse: "FN",
        reason: "critical event under storage backpressure", critical: true);

    var connection = new CatSerialConnection(diagnostics);
    connection.Connect("COM1", 4800);
    var port = SerialPort.Last;
    port.AfterWrite = frame =>
    {
        if (frame == "FN;") _ = port.Inject("FN2;");
    };
    var staleEnqueuedUtc = DateTimeOffset.UtcNow.AddMinutes(-5);
    Task<int> responseTask;
    using (diagnostics.BeginOperation("ConnectAsync", 0, staleEnqueuedUtc, 0))
    {
        responseTask = Task.Run(connection.ReadTuningSpeed);
    }
    var response = await responseTask.WaitAsync(TimeSpan.FromMilliseconds(500));
    Assert(response == 2, "A blocked CAT diagnostics file write caused a healthy CAT query to time out.");
    using (diagnostics.BeginOperation("ConnectAsync", 0, staleEnqueuedUtc, 0))
    {
        await port.Inject("RM4001000;");
    }
    var recent = diagnostics.GetRecentEvents();
    var matchedResponse = recent.Single(entry => entry.Event == "query.response.matched");
    var autoInformation = recent.Single(entry => entry.Event == "autoinformation.dispatched");
    Assert(diagnostics.DroppedRoutineEvents > 0
        && recent.Any(entry => entry.Event == "diagnostics.queue_overflow")
        && matchedResponse.TransactionId is not null && matchedResponse.SessionId is not null
        && matchedResponse.SentUtc is not null && matchedResponse.EnqueuedUtc is null
        && matchedResponse.Source == "radio"
        && autoInformation.TransactionId is null && autoInformation.SessionId is not null
        && autoInformation.EnqueuedUtc is null && autoInformation.Source == "radio"
        && autoInformation.Frame == "RM4001000;",
        "Diagnostic backpressure/loss reporting or CAT/Auto Information correlation was incorrect.");

    releaseWriter.Set();
    connection.Dispose();
}

{
    var (connection, _, _) = Create();
    var diagnostics = connection.Diagnostics;
    connection.Disconnect("test reconnect");
    connection.Connect("COM2", 4800);
    var sessions = diagnostics.GetRecentEvents()
        .Where(entry => entry.Event == "connection.connected")
        .Select(entry => entry.SessionId)
        .ToArray();
    Assert(sessions.Length == 2 && sessions[0] is not null && sessions[1] is not null
        && !string.Equals(sessions[0], sessions[1], StringComparison.Ordinal),
        "Repeated CAT reconnects did not receive distinct diagnostic session identifiers.");
    connection.Dispose();
}

Assert(CatSerialConnection.TryParseWidth("SH010;", 0, out var widthCode) == false,
    "WIDTH parser incorrectly accepted a semicolon-bearing query response.");
Assert(CatSerialConnection.TryParseWidth("SH0008", 0, out widthCode) && widthCode == 8,
    "WIDTH parser did not decode a valid SH MAIN response.");
Assert(CatSerialConnection.TryParseIfShift("IS00-0400", 0, out var shiftHz) && shiftHz == -400,
    "IF SHIFT parser did not decode a valid negative shift.");
Assert(CatSerialConnection.TryParseManualNotch("BP00001", 0, out var notchEnabled, out _) && notchEnabled,
    "Manual NOTCH parser did not decode ON.");
Assert(CatSerialConnection.TryParseManualNotchFrequency("BP01195", 0, out var notchHz) && notchHz == 1950,
    "Manual NOTCH frequency parser did not decode 10 Hz units.");
Assert(CatSerialConnection.TryParseContour("CO000001", 0, out var contourEnabled, out _) && contourEnabled,
    "CONTOUR parser did not decode ON.");
Assert(CatSerialConnection.TryParseContourFrequency("CO010120", 0, out var contourHz) && contourHz == 120,
    "CONTOUR frequency parser did not decode the frequency.");
Assert(CatSerialConnection.TryParseContourLevel("EX030305-20", out var contourLevel) && contourLevel == -20,
    "CONTOUR level parser did not decode a signed menu value.");
Assert(CatSerialConnection.TryParseContourWidth("EX03030607", out var contourWidth) && contourWidth == 7,
    "CONTOUR width parser did not decode the menu width.");

{
    var modeBits = new[] { "00", "10", "01", "11" };
    for (var vfo = 0; vfo < 2; vfo++)
    {
        for (var mode = 0; mode < 4; mode++)
        {
            var frame = $"CF{vfo}00{modeBits[mode]}000";
            Assert(CatSerialConnection.FormatClarifierSet(vfo, 0, mode) == frame + ";"
                && CatSerialConnection.TryParseClarifier(frame, out var side, out var kind, out var value)
                && side == vfo && kind == 0 && value == mode, "CLAR mode round-trip failed.");
        }
        foreach (var offset in new[] { -9990, -150, 0, 150, 9990 })
        {
            var frame = CatSerialConnection.FormatClarifierSet(vfo, 1, offset);
            Assert(CatSerialConnection.TryParseClarifier(frame.TrimEnd(';'), out var side, out var kind, out var value)
                && side == vfo && kind == 1 && value == offset, "CLAR offset round-trip failed.");
        }
    }
    Assert(CatSerialConnection.FormatClarifierSet(0, 1, 150) == "CF001+0150;"
        && CatSerialConnection.TryParseClarifier("CF101-0000", out _, out _, out var zero) && zero == 0
        && CatSerialConnection.TryParseClarifier("CF001+9999", out _, out _, out var maximum) && maximum == 9999,
        "CLAR signed offset decoding failed.");
    foreach (var frame in new[] { "CF000", "CF00010000;", "CF00012000", "CF00010001",
        "CF001 0150", "CF201+0150", "CF011+0150", "CF001+01X0" })
        Assert(!CatSerialConnection.TryParseClarifier(frame, out _, out _, out _), $"Invalid CF accepted: {frame}");
    foreach (var invalid in new Action[] { () => CatSerialConnection.FormatClarifierSet(0, 0, 4),
        () => CatSerialConnection.FormatClarifierSet(0, 1, 9991), () => CatSerialConnection.FormatClarifierSet(0, 1, -9991),
        () => CatSerialConnection.FormatClarifierSet(2, 0, 0), () => CatSerialConnection.FormatClarifierSet(0, 2, 0) })
    {
        try { invalid(); throw new InvalidOperationException("Invalid CLAR input accepted."); }
        catch (ArgumentOutOfRangeException) { }
    }
    var (connection, port, received) = Create();
    try
    {
        port.AfterWrite = frame =>
        {
            if (frame == "CF000;") _ = port.Inject("CF101-0150;CF00010000;");
            if (frame == "CF001;") _ = port.Inject("CF001+0150;");
            if (frame == "CF100;") _ = port.Inject("CF10011000;");
            if (frame == "CF101;") _ = port.Inject("CF101+0000;");
        };
        connection.RequestClarifier(0, 0);
        connection.RequestClarifier(0, 1);
        connection.RequestClarifier(1, 0);
        connection.RequestClarifier(1, 1);
        connection.SetClarifier(0, 1, 150);
        _ = port.Inject("CF10001000;");
        Assert(SpinWait.SpinUntil(() => { lock (received) return received.Count >= 6; }, 2000),
            "CF AI frames were not dispatched.");
        lock (received)
            Assert(received.Contains("CF101-0150") && received.Contains("CF00010000")
                && received.Contains("CF101+0000") && received.Contains("CF10001000"),
                "CF query selectors or unsolicited dispatch were incorrect.");
        Assert(port.Writes.TakeLast(5).SequenceEqual(new[] { "CF000;", "CF001;", "CF100;", "CF101;", "CF001+0150;" }),
            "CLAR read/write commands were encoded incorrectly.");
    }
    finally { connection.Dispose(); }
}

{
    for (var vfo = 0; vfo <= 1; vfo++)
    {
        Assert(CatSerialConnection.TryParseDigitalNotch($"BC{vfo}1", vfo, out var enabled) && enabled
            && CatSerialConnection.TryParseDigitalNotch($"BC{vfo}0", vfo, out enabled) && !enabled,
            "DNF parser did not decode the receiver switch.");
        for (var response = 0; response <= 6; response++)
            Assert(CatSerialConnection.TryParseAgcMode($"GT{vfo}{response}", vfo, out var mode)
                && mode == Math.Min(response, 4), "AGC response mapping failed.");
    }
    Assert(!CatSerialConnection.TryParseDigitalNotch("BC10", 0, out _)
        && !CatSerialConnection.TryParseDigitalNotch("BC02", 0, out _)
        && !CatSerialConnection.TryParseAgcMode("GT17", 1, out _)
        && !CatSerialConnection.TryParseAgcMode("GT00;", 0, out _),
        "Invalid DNF/AGC frames were accepted.");
    var (connection, port, _) = Create();
    try
    {
        port.AfterWrite = frame =>
        {
            if (frame == "BC0;") _ = port.Inject("BC01;");
            if (frame == "GT1;") _ = port.Inject("GT16;");
        };
        Assert(connection.ReadDigitalNotchEnabled(0) && connection.ReadAgcMode(1) == 4,
            "DNF/AGC reads did not use the correct receiver or normalize AUTO.");
        connection.SetDigitalNotchEnabled(1, false);
        for (var mode = 0; mode <= 4; mode++) connection.SetAgcMode(0, mode);
        Assert(port.Writes.TakeLast(8).SequenceEqual(new[]
        {
            "BC0;", "GT1;", "BC10;", "GT00;", "GT01;", "GT02;", "GT03;", "GT04;"
        }), "DNF/AGC CAT encoding was incorrect.");
        foreach (var invalid in new Action[]
        {
            () => connection.SetAgcMode(0, 5), () => connection.SetAgcMode(1, 6),
            () => connection.SetDigitalNotchEnabled(2, true), () => connection.ReadAgcMode(-1)
        })
        {
            try { invalid(); throw new InvalidOperationException("Invalid DNF/AGC input accepted."); }
            catch (ArgumentOutOfRangeException) { }
        }
    }
    finally { connection.Dispose(); }
}

{
    var (connection, port, _) = Create();
    var log = new ConcurrentQueue<string>();
    connection.CatFrameLogged += log.Enqueue;
    port.ReadTimeout = 100;
    port.AfterWrite = frame =>
    {
        if (frame == "ID;") _ = port.Inject("ID0840;");
        if (frame == "BC0;") _ = port.Inject("BC01;");
    };
    try
    {
        try { connection.ReadAgcMode(1); throw new InvalidOperationException("GT1 without a response was accepted."); }
        catch (CatSettingUnavailableException exception)
        {
            Assert(exception.Command == "GT1;", "Unavailable AGC did not identify its query.");
        }
        Assert(connection.GetCommunicationSnapshot().ConsecutiveTimeoutCount == 0
            && connection.Diagnostics.GetRecentEvents().Any(entry => entry.Event == "query.unavailable"
                && entry.ExpectedResponse == "GT1")
            && log.Any(frame => frame.Contains("UNAVAILABLE command=GT1", StringComparison.Ordinal)),
            "An unavailable setting was reported as a connection timeout rather than informational state.");
        Assert(connection.ReadDigitalNotchEnabled(0),
            "CAT did not resynchronize before the next query after an unavailable setting.");
        try { connection.ReadDigitalNotchEnabled(1); throw new InvalidOperationException("BC1 without a response was accepted."); }
        catch (CatSettingUnavailableException exception)
        {
            Assert(exception.Command == "BC1;", "Unavailable DNF did not identify its query.");
        }
        Assert(connection.GetCommunicationSnapshot().ConsecutiveTimeoutCount == 0,
            "Unavailable DNF affected the connection timeout count.");
        port.AfterWrite = null;
        try { connection.ReadAgcMode(1); throw new InvalidOperationException("Failed resynchronization was accepted."); }
        catch (TimeoutException) { }
        Assert(connection.GetCommunicationSnapshot().ConsecutiveTimeoutCount == 1
            && connection.Diagnostics.GetRecentEvents().Any(entry => entry.Event == "query.timeout"
                && entry.ExpectedResponse == "ID"),
            "A real connection failure during resynchronization was treated as an unavailable setting.");
    }
    finally { connection.Dispose(); }
}

{
    var (connection, _, _) = Create();
    try
    {
        connection.SetReceiverFilterWidth(0, 23);
        connection.SetIfShift(1, 1200);
        connection.SetManualNotchFrequency(0, 1950);
        connection.SetManualNotchEnabled(0, true);
        connection.SetManualNotchEnabled(0, false);
        connection.SetContourFrequency(1, 3200);
        connection.SetContourEnabled(1, true);
        connection.SetContourEnabled(1, false);
        var frames = connection.Diagnostics.GetRecentEvents()
            .Where(entry => entry.Event == "frame" && entry.Direction == "TX")
            .Select(entry => entry.Frame)
            .Where(frame => frame is not null
                && (frame.StartsWith("SH", StringComparison.Ordinal)
                    || frame.StartsWith("IS", StringComparison.Ordinal)
                    || frame.StartsWith("BP", StringComparison.Ordinal)
                    || frame.StartsWith("CO", StringComparison.Ordinal)))
            .ToArray();
        Assert(frames.SequenceEqual(new[]
        {
            "SH0023;", "IS10+1200;", "BP01195;", "BP00001;", "BP00000;",
            "CO113200;", "CO100001;", "CO100000;"
        }), "Receiver filter setters emitted incorrect CAT frames or ordering.");

        foreach (var invalid in new Action[]
        {
            () => connection.SetReceiverFilterWidth(0, 24),
            () => connection.SetIfShift(0, 1210),
            () => connection.SetManualNotchFrequency(0, 0),
            () => connection.SetContourFrequency(1, 3201)
        })
        {
            try { invalid(); throw new InvalidOperationException("An invalid receiver filter value was accepted."); }
            catch (ArgumentOutOfRangeException) { }
        }
    }
    finally
    {
        connection.Dispose();
    }
}

{
    var (connection, port, _) = Create();
    try
    {
        var initialWriteCount = port.Writes.Length;
        port.AfterWrite = frame =>
        {
            var response = frame switch
            {
                "SH0;" => "SH0020;",
                "IS1;" => "IS10-0020;",
                "BP00;" => "BP00000;",
                "CO10;" => "CO100000;",
                _ => null
            };
            if (response is not null) _ = port.Inject(response);
        };
        Assert(connection.ReadReceiverFilterValue(0, "filter.width") == 20
            && connection.ReadReceiverFilterValue(1, "filter.shift") == -20
            && connection.ReadReceiverFilterValue(0, "filter.notch") == 0
            && connection.ReadReceiverFilterValue(1, "filter.contour") == 0,
            "Targeted filter reads did not parse the selected receiver's response.");
        Assert(port.Writes.Skip(initialWriteCount).SequenceEqual(new[] { "SH0;", "IS1;", "BP00;", "CO10;" }),
            "Targeted filter reads queried unrelated parameters.");
        port.AfterWrite = frame => { if (frame == "BP00;") _ = port.Inject("BP00002;"); };
        try { connection.ReadReceiverFilterValue(0, "filter.notch"); throw new InvalidOperationException("Invalid filter response was accepted."); }
        catch (InvalidDataException) { }
    }
    finally { connection.Dispose(); }
}

Console.WriteLine("CAT command sequencing and receiver-filter parsing checks passed.");
if (Directory.Exists(TestDiagnosticsRoot.Path))
{
    Directory.Delete(TestDiagnosticsRoot.Path, recursive: true);
}

sealed class UnpumpedSynchronizationContext : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state) { }
}

sealed class ProbeCatTransport : ICatSerialTransport
{
    private string _input = string.Empty;
    public bool IsOpen { get; private set; }
    public int ReadTimeout => 1000;
    public bool Disposed { get; private set; }
    public string? PortName { get; init; }
    public Action? OnDispose { get; set; }
    public List<string> Writes { get; } = new();
    public event Action? DataReceived;
    public void Open() => IsOpen = true;
    public string ReadExisting()
    {
        var input = _input;
        _input = string.Empty;
        return input;
    }
    public void Write(string frame) => Writes.Add(frame);
    public void Inject(string frame)
    {
        Buffer(frame);
        Notify();
    }
    public void Buffer(string frame) => _input += frame;
    public void Notify() => DataReceived?.Invoke();
    public Action? CaptureNotification() => DataReceived;
    public void Dispose()
    {
        OnDispose?.Invoke();
        IsOpen = false;
        Disposed = true;
    }
}

static class TestDiagnosticsRoot
{
    public static string Path { get; } = System.IO.Path.Combine(
        System.IO.Path.GetTempPath(), "FTX1Control-cat-diagnostics-tests-" + Guid.NewGuid().ToString("N"));
}

sealed class BlockingWriteStream(ManualResetEventSlim release, TaskCompletionSource entered) : Stream
{
    private readonly MemoryStream _buffer = new();
    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _buffer.Length;
    public override long Position { get => _buffer.Position; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override Task FlushAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => WriteCore(buffer.AsMemory(offset, count));
    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();
    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        entered.TrySetResult();
        await Task.Run(() => release.Wait(cancellationToken), cancellationToken);
        _buffer.Write(buffer.Span);
    }
    private void WriteCore(ReadOnlyMemory<byte> buffer)
    {
        entered.TrySetResult();
        release.Wait();
        _buffer.Write(buffer.Span);
    }
    protected override void Dispose(bool disposing)
    {
        if (disposing) _buffer.Dispose();
        base.Dispose(disposing);
    }
}
