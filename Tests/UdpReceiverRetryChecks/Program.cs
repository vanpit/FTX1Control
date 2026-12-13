using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Services;

await TestSdrRecovery();
await TestLog4OmRecovery();
await TestCancellationAndReconfiguration();
Console.WriteLine("UDP receiver retry checks passed.");

static UdpClient ReservePort()
{
    var udp = new UdpClient(AddressFamily.InterNetwork);
    udp.Client.ExclusiveAddressUse = true;
    udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, 0));
    return udp;
}

static int Port(UdpClient udp) => ((IPEndPoint)udp.Client.LocalEndPoint!).Port;

static async Task WaitUntil(Func<bool> predicate, string message, int milliseconds = 6000)
{
    var watch = Stopwatch.StartNew();
    while (!predicate())
    {
        if (watch.ElapsedMilliseconds >= milliseconds) throw new Exception(message);
        await Task.Delay(20);
    }
}

static void Assert(bool condition, string message)
{
    if (!condition) throw new Exception(message);
}

static async Task TestSdrRecovery()
{
    using var reservation = ReservePort();
    var port = Port(reservation);
    using var service = new SdrSpectrumService();
    var frame = new TaskCompletionSource<FtxSpectrumFrame>(TaskCreationOptions.RunContinuationsAsynchronously);
    service.FrameReceived += value => frame.TrySetResult(value);
    service.Configure(new SdrSpectrumSettings(Enabled: true, Port: port));
    await WaitUntil(() => service.LastError.Length > 0 && !service.IsListening, "SDR did not report occupied port.");
    reservation.Dispose();
    await WaitUntil(() => service.IsListening && service.LastError.Length == 0, "SDR failed to recover.");

    var packet = new byte[44];
    "FTXS"u8.CopyTo(packet);
    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(4), 1);
    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(6), 1);
    BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(12), 1);
    BinaryPrimitives.WriteUInt64LittleEndian(packet.AsSpan(24), 14_200_000);
    BinaryPrimitives.WriteUInt32LittleEndian(packet.AsSpan(32), 20_000);
    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(36), 4);
    BinaryPrimitives.WriteUInt16LittleEndian(packet.AsSpan(38), 4);
    using var sender = new UdpClient();
    await sender.SendAsync(packet, new IPEndPoint(IPAddress.Loopback, port));
    var received = await frame.Task.WaitAsync(TimeSpan.FromSeconds(3));
    Assert(received.CenterFrequencyHz == 14_200_000, "Recovered SDR receiver did not deliver the frame.");
    Console.WriteLine("SDR occupied-port recovery and reception passed.");
}

static async Task TestLog4OmRecovery()
{
    using var reservation = ReservePort();
    var port = Port(reservation);
    var errors = 0;
    var listening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var received = new TaskCompletionSource<Log4OmAdifContact>(TaskCreationOptions.RunContinuationsAsynchronously);
    using var receiver = new Log4OmAdifReceiver(port, value => received.TrySetResult(value),
        _ => Interlocked.Increment(ref errors), () => listening.TrySetResult());
    await WaitUntil(() => Volatile.Read(ref errors) == 1, "Log4OM did not report occupied port.");
    await Task.Delay(3200);
    Assert(Volatile.Read(ref errors) == 1, "Repeated Log4OM bind failures were reported repeatedly.");
    reservation.Dispose();
    await listening.Task.WaitAsync(TimeSpan.FromSeconds(5));
    using var sender = new UdpClient();
    var adif = Encoding.ASCII.GetBytes("<CALL:5>K1ABC<BAND:3>20m<MODE:3>FT8<EOR>");
    await sender.SendAsync(adif, new IPEndPoint(IPAddress.Loopback, port));
    Assert(await received.Task.WaitAsync(TimeSpan.FromSeconds(3)) == new Log4OmAdifContact("K1ABC", "20m FT8"),
        "Recovered Log4OM receiver did not deliver the contact.");
    Console.WriteLine("Log4OM occupied-port recovery and reception passed.");
}

static async Task TestCancellationAndReconfiguration()
{
    using var reservation = ReservePort();
    var blockedPort = Port(reservation);
    using var replacementReservation = ReservePort();
    var replacementPort = Port(replacementReservation);
    replacementReservation.Dispose();
    using var service = new SdrSpectrumService();
    service.Configure(new SdrSpectrumSettings(Enabled: true, Port: blockedPort));
    await WaitUntil(() => service.LastError.Length > 0, "SDR cancellation setup failed.");
    service.Configure(new SdrSpectrumSettings(Enabled: true, Port: replacementPort));
    await WaitUntil(() => service.IsListening && service.LastError.Length == 0, "SDR reconfiguration failed.");

    using var stoppedReservation = ReservePort();
    var stoppedPort = Port(stoppedReservation);
    using var stoppedService = new SdrSpectrumService();
    stoppedService.Configure(new SdrSpectrumSettings(Enabled: true, Port: stoppedPort));
    await WaitUntil(() => stoppedService.LastError.Length > 0, "SDR stop setup failed.");
    stoppedService.Configure(new SdrSpectrumSettings(Enabled: false, Port: stoppedPort));
    stoppedReservation.Dispose();

    var errors = 0;
    var listens = 0;
    var receiver = new Log4OmAdifReceiver(blockedPort, _ => { },
        _ => Interlocked.Increment(ref errors), () => Interlocked.Increment(ref listens));
    await WaitUntil(() => Volatile.Read(ref errors) == 1, "Log4OM cancellation setup failed.");
    var watch = Stopwatch.StartNew();
    receiver.Dispose();
    Assert(watch.Elapsed < TimeSpan.FromSeconds(1), "Log4OM retry cancellation blocked shutdown.");
    reservation.Dispose();
    await Task.Delay(3400);
    Assert(service.IsListening && service.LastError.Length == 0, "Cancelled SDR worker corrupted the new state.");
    Assert(Volatile.Read(ref listens) == 0 && Volatile.Read(ref errors) == 1,
        "Disposed Log4OM receiver retried.");
    using var portCheck = new UdpClient(new IPEndPoint(IPAddress.Loopback, blockedPort));
    using var stoppedPortCheck = new UdpClient(new IPEndPoint(IPAddress.Loopback, stoppedPort));
    Assert(!stoppedService.IsListening, "Stopped SDR receiver retried.");
    service.Configure(new SdrSpectrumSettings(Enabled: false, Port: replacementPort));
    Assert(!service.IsListening, "SDR stop did not clear listening state.");
    Console.WriteLine("Retry cancellation, reconfiguration, and shutdown passed.");
}
