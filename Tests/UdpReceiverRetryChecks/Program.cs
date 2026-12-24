using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Services;

if (args.Length == 1 && args[0] == "--sdrconnect-owned-process-helper")
{
    await Task.Delay(Timeout.InfiniteTimeSpan);
    return;
}
if (args.Length == 1 && args[0] == "--sdrconnect-ownership-only")
{
    await TestSdrConnectProcessOwnership();
    return;
}
if (args.Length == 1 && args[0] == "--sdrconnect-sockets-only")
{
    await TestSdrConnectSuspensionSockets();
    return;
}
if (args.Length == 1 && args[0] == "--sdruno-hardware")
{
    await TestSdRunoHardware();
    return;
}
if (args.Length == 1 && args[0] == "--sdrconnect-benchmark-hardware")
{
    await TestSdrConnectBenchmarkHardware();
    return;
}
if (args.Length == 1 && args[0] == "--sdrconnect-hardware")
{
    await TestSdrConnectHardware();
    return;
}
if (args.Length == 1 && args[0] == "--sdrconnect-band-rates-hardware")
{
    await TestSdrConnectBandRatesHardware();
    return;
}
if (args.Length == 1 && args[0] == "--sdrconnect-reconnect-hardware")
{
    await TestSdrConnectReconnectHardware();
    return;
}
if (args.Length == 1 && args[0] == "--sdrconnect-iq-hardware")
{
    await TestSdrConnectIqHardware();
    return;
}

await TestSdrRecovery();
await TestLog4OmRecovery();
await TestCancellationAndReconfiguration();
TestExternalSdrFrames();
TestSdrConnectSpectrumDecoding();
TestSdrConnectIqSpectrum();
TestSdrConnectFftSettings();
TestSdrConnectWaterfallCalibration();
TestSdrConnectTuningWindows();
await TestSdrConnectAudioProperties();
await TestLatestValueCommandPump();
await TestSdrConnectProcessOwnership();
await TestSdrConnectSuspensionSockets();
Console.WriteLine("UDP receiver retry checks passed.");

static async Task TestSdrConnectSuspensionSockets()
{
    var reserved = new TcpListener(IPAddress.Loopback, 0);
    reserved.Start();
    var port = ((IPEndPoint)reserved.LocalEndpoint).Port;
    reserved.Stop();
    using var listener = new HttpListener();
    listener.Prefixes.Add($"http://127.0.0.1:{port}/");
    listener.Start();
    using var stopping = new CancellationTokenSource();
    var handlers = new ConcurrentBag<Task>();
    var accepted = 0;
    var closed = 0;
    var acceptLoop = Task.Run(async () =>
    {
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var context = await listener.GetContextAsync().WaitAsync(stopping.Token);
                var websocket = await context.AcceptWebSocketAsync(null);
                Interlocked.Increment(ref accepted);
                handlers.Add(Task.Run(async () =>
                {
                    using var socket = websocket.WebSocket;
                    try
                    {
                        var buffer = new byte[4096];
                        while (socket.State == WebSocketState.Open)
                        {
                            var result = await socket.ReceiveAsync(buffer.AsMemory(), stopping.Token);
                            if (result.MessageType == WebSocketMessageType.Close)
                                break;
                        }
                    }
                    catch (WebSocketException) { }
                    catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
                    finally { Interlocked.Increment(ref closed); }
                }));
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested) { }
        catch (HttpListenerException) when (stopping.IsCancellationRequested) { }
    });
    try
    {
        using var source = new SdrConnectSpectrumSource();
        var settings = new SdrConnectSettings(Enabled: true, Host: "127.0.0.1",
            Port: port, AutoStart: false, AutoReconnect: true);
        for (var cycle = 1; cycle <= 5; cycle++)
        {
            source.Configure(settings);
            await WaitUntil(() => source.IsConnected && Volatile.Read(ref accepted) >= cycle,
                "SDRconnect did not reconnect to the test server.");
            source.Configure(settings with { Enabled = false }, stopOwnedOnDisable: false);
            await (source.TransitionTask ?? throw new InvalidOperationException("Missing SDR transition task."));
            await WaitUntil(() => Volatile.Read(ref closed) >= cycle,
                "Suspension left a WebSocket connection open.");
            await Task.Delay(cycle == 1 ? 1300 : 100);
            Assert(Volatile.Read(ref accepted) == cycle && !source.IsConnected,
                "SDRconnect retried or retained a connection during suspension.");
        }
        for (var cycle = 0; cycle < 10; cycle++)
        {
            source.Configure(settings);
            source.Configure(settings with { Enabled = false }, stopOwnedOnDisable: false);
        }
        await (source.TransitionTask ?? throw new InvalidOperationException("Missing SDR transition task."));
        await WaitUntil(() => Volatile.Read(ref closed) == Volatile.Read(ref accepted),
            "Rapid SDRconnect transitions left a WebSocket connection open.");
        Assert(!source.IsConnected, "Rapid SDRconnect transitions left the source connected.");
    }
    finally
    {
        stopping.Cancel();
        listener.Stop();
        await acceptLoop;
        await Task.WhenAll(handlers);
    }
    Console.WriteLine("SDRconnect repeated suspension and WebSocket cleanup checks passed.");
}

static async Task TestSdrConnectProcessOwnership()
{
    Process StartHelper()
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Missing test executable path.");
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
        if (string.Equals(Path.GetFileNameWithoutExtension(executable), "dotnet", StringComparison.OrdinalIgnoreCase))
            info.ArgumentList.Add(System.Reflection.Assembly.GetExecutingAssembly().Location);
        info.ArgumentList.Add("--sdrconnect-owned-process-helper");
        return Process.Start(info) ?? throw new InvalidOperationException("Unable to start test helper.");
    }

    using var owned = StartHelper();
    using var independent = StartHelper();
    try
    {
        using var source = new SdrConnectSpectrumSource();
        typeof(SdrConnectSpectrumSource).GetField("_ownedProcess",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .SetValue(source, Process.GetProcessById(owned.Id));
        var settings = new SdrConnectSettings(Enabled: false, Port: 5455);
        source.Configure(settings, stopOwnedOnDisable: false);
        var runTask = typeof(SdrConnectSpectrumSource).GetField("_runTask",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        await (Task)runTask.GetValue(source)!;
        Assert(!owned.HasExited && !independent.HasExited, "Suspension without release terminated a process.");
        source.Configure(settings, stopOwnedOnDisable: true);
        await (Task)runTask.GetValue(source)!;
        Assert(owned.HasExited && !independent.HasExited,
            "SDRconnect suspension failed to stop only the owned process.");
        var local = typeof(SdrConnectSpectrumSource).GetMethod("IsLocalHost",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        Assert((bool)local.Invoke(null, new object[] { "127.0.0.1" })!
            && !(bool)local.Invoke(null, new object[] { "192.0.2.1" })!,
            "Remote SDRconnect was treated as a locally managed process.");

        using var failingSource = new SdrConnectSpectrumSource();
        using var invalidProcess = new Process();
        var ownedField = typeof(SdrConnectSpectrumSource).GetField("_ownedProcess",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        ownedField.SetValue(failingSource, invalidProcess);
        failingSource.Configure(settings, stopOwnedOnDisable: true);
        var failed = false;
        try { await (failingSource.TransitionTask ?? throw new InvalidOperationException("Missing transition task.")); }
        catch (InvalidOperationException) { failed = true; }
        Assert(failed && !string.IsNullOrWhiteSpace(failingSource.LastError),
            "A failure to stop the owned process was not reported.");
        ownedField.SetValue(failingSource, null);
    }
    finally
    {
        if (!owned.HasExited) { owned.Kill(); await owned.WaitForExitAsync(); }
        if (!independent.HasExited) { independent.Kill(); await independent.WaitForExitAsync(); }
    }
    Console.WriteLine("SDRconnect owned-process suspension checks passed.");
}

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

static void TestSdrConnectTuningWindows()
{
    const int viewportWidthHz = 24_000;
    var expectedPresets = new Dictionary<string, (long Center, uint Rate)>
    {
        ["80 m"] = (3_650_000, 1_000_000),
        ["40 m"] = (7_100_000, 500_000),
        ["20 m"] = (14_175_000, 1_000_000),
        ["15 m"] = (21_225_000, 1_000_000),
        ["10 m"] = (28_850_000, 2_000_000)
    };
    foreach (var band in SdrConnectBandPlan.Bands)
    {
        var config = new SdrConnectTuningWindow().Update(band.DefaultFrequencyHz, viewportWidthHz);
        Assert(config.CenterFrequencyHz == expectedPresets[band.Name].Center
            && config.SampleRateHz == expectedPresets[band.Name].Rate,
            $"{band.Name} preset center or sample rate changed.");
    }

    foreach (var (name, lower, upper, center, rate) in new[]
    {
        ("80 m", 3_500_000L, 3_800_000L, 3_650_000L, 1_000_000u),
        ("40 m", 7_000_000L, 7_200_000L, 7_100_000L, 500_000u),
        ("20 m", 14_000_000L, 14_350_000L, 14_175_000L, 1_000_000u),
        ("15 m", 21_000_000L, 21_450_000L, 21_225_000L, 1_000_000u)
    })
    {
        var window = new SdrConnectTuningWindow();
        var initial = window.Update(center, viewportWidthHz);
        Assert(initial == new SdrConnectTuningConfiguration(center, rate),
            $"{name} did not retain its predefined center and sample rate.");
        foreach (var frequency in new[] { lower - 1, upper, lower, upper + 1, lower - 1 })
        {
            var crossed = window.Update(frequency, viewportWidthHz);
            Assert(crossed == initial,
                $"{name} reconfigured at a HAM boundary while the visible viewport still fit.");
        }
    }

    var presetWindow = new SdrConnectTuningWindow();
    presetWindow.Update(14_200_000, viewportWidthHz);
    Assert(presetWindow.Update(7_100_000, viewportWidthHz)
        == new SdrConnectTuningConfiguration(7_100_000, 500_000),
        "Switching to the 40 m preset did not apply its panorama.");
    Assert(presetWindow.Update(7_200_001, viewportWidthHz)
        == new SdrConnectTuningConfiguration(7_100_000, 500_000),
        "Leaving a preset caused an unnecessary center-frequency change.");
    var tenMeterWindow = new SdrConnectTuningWindow();
    Assert(tenMeterWindow.Update(28_850_000, viewportWidthHz)
            == new SdrConnectTuningConfiguration(28_850_000, 2_000_000)
        && tenMeterWindow.Update(29_700_001, viewportWidthHz).CenterFrequencyHz == 29_700_001
        && tenMeterWindow.Update(29_701_000, viewportWidthHz).CenterFrequencyHz == 29_700_001,
        "The confirmed 10 m rate did not preserve the safety margin beyond its supported range.");

    var outside = new SdrConnectTuningWindow();
    var stable = outside.Update(6_000_000, viewportWidthHz);
    Assert(stable == new SdrConnectTuningConfiguration(6_000_000, 250_000)
        && outside.Update(6_050_000, viewportWidthHz) == stable
        && outside.Update(5_950_000, viewportWidthHz) == stable,
        "Out-of-preset tuning did not retain a stable receive window.");
    Assert(outside.Update(6_088_000, viewportWidthHz) == stable,
        "The 10% nominal sample-edge margin was not included in the coverage limit.");
    var shifted = outside.Update(6_088_001, viewportWidthHz);
    Assert(shifted.CenterFrequencyHz == 6_088_001 && shifted.SampleRateHz == stable.SampleRateHz
        && outside.Update(6_089_000, viewportWidthHz).CenterFrequencyHz == 6_088_001
        && outside.Update(6_087_000, viewportWidthHz).CenterFrequencyHz == 6_088_001,
        "The spectrum-edge shift or its hysteresis was incorrect.");
    Console.WriteLine("SDRconnect preset edges, out-of-band windows and spectrum hysteresis passed.");
}

static async Task TestLatestValueCommandPump()
{
    var sent = new ConcurrentQueue<(string Property, string Value)>();
    var firstStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var pump = new LatestValueCommandPump(async (property, value) =>
    {
        sent.Enqueue((property, value));
        if (property == "vfo" && value == "1")
        {
            firstStarted.TrySetResult();
            await releaseFirst.Task;
        }
    });

    pump.Enqueue("vfo", "1");
    await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(2));
    pump.Enqueue("vfo", "2");
    pump.Enqueue("vfo", "3");
    pump.Enqueue("center", "7100000");
    pump.Enqueue("center", "7200000");
    releaseFirst.TrySetResult();
    await WaitUntil(() => sent.Count == 3, "Latest-wins property commands did not drain.");
    Assert(sent.ToArray().SequenceEqual(new[]
        { ("vfo", "1"), ("vfo", "3"), ("center", "7200000") }),
        "The control queue sent stale frequency values instead of coalescing pending commands.");
    Console.WriteLine("SDRconnect pending property commands coalesce to the latest values.");
}

static async Task TestSdrConnectAudioProperties()
{
    using var source = new SdrConnectSpectrumSource();
    var process = typeof(SdrConnectSpectrumSource).GetMethod("ProcessTextAsync",
        System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
    async Task Receive(string property, string value)
    {
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            event_type = "get_property_response", property, value
        });
        await (Task)process.Invoke(source, new object[] { Encoding.UTF8.GetBytes(json), CancellationToken.None })!;
    }

    static async Task TestSdrConnectAudioRestore()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        using var source = new SdrConnectSpectrumSource();
        source.InitializeAudioSettings(true, 64);
        source.SetVfoFrequency(7_100_000);
        source.SetAntennaPreset("B");
        source.Configure(new SdrConnectSettings(Enabled: true, Port: port, AutoStart: false));

        async Task<(TcpClient Client, WebSocket Socket)> Accept()
        {
            var client = await listener.AcceptTcpClientAsync(timeout.Token);
            var stream = client.GetStream();
            var header = new StringBuilder();
            var one = new byte[1];
            while (!header.ToString().EndsWith("\r\n\r\n", StringComparison.Ordinal))
            {
                if (await stream.ReadAsync(one, timeout.Token) != 1)
                    throw new IOException("Incomplete WebSocket handshake.");
                header.Append((char)one[0]);
            }
            var key = header.ToString().Split("\r\n")
                .Single(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase))
                .Substring("Sec-WebSocket-Key:".Length).Trim();
            var accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(
                key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
            var response = Encoding.ASCII.GetBytes("HTTP/1.1 101 Switching Protocols\r\n"
                + "Upgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n");
            await stream.WriteAsync(response, timeout.Token);
            return (client, WebSocket.CreateFromStream(stream, true, null, TimeSpan.FromSeconds(30)));
        }

        async Task Send(WebSocket socket, string property, string value)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(new { event_type = "property_changed", property, value });
            await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, timeout.Token);
        }

        async Task ReadRestore(WebSocket socket, string expectedMute, string expectedVolume, string? expectedAntenna = null)
        {
            var received = new Dictionary<string, string>();
            var buffer = new byte[4096];
            while (received.Count < (expectedAntenna is null ? 2 : 3))
            {
                var message = await socket.ReceiveAsync(buffer, timeout.Token);
                Assert(message.MessageType == WebSocketMessageType.Text && message.EndOfMessage,
                    "Unexpected SDRconnect test message.");
                using var json = System.Text.Json.JsonDocument.Parse(buffer.AsMemory(0, message.Count));
                var root = json.RootElement;
                if (root.GetProperty("event_type").GetString() != "set_property")
                    continue;
                var property = root.GetProperty("property").GetString();
                if (property is "audio_mute" or "audio_volume_percent"
                    || (property == "active_antenna" && expectedAntenna is not null))
                    received[property] = root.GetProperty("value").GetString()!;
            }
            Assert(received["audio_mute"] == expectedMute && received["audio_volume_percent"] == expectedVolume,
                "SDRconnect audio settings were not restored with the expected values.");
            if (expectedAntenna is not null)
                Assert(received["active_antenna"] == expectedAntenna,
                    "SDRconnect antenna preset was not restored.");
        }

        async Task ReadAntenna(WebSocket socket, string expected)
        {
            var buffer = new byte[4096];
            while (true)
            {
                var message = await socket.ReceiveAsync(buffer, timeout.Token);
                using var json = System.Text.Json.JsonDocument.Parse(buffer.AsMemory(0, message.Count));
                var root = json.RootElement;
                if (root.GetProperty("event_type").GetString() == "set_property"
                    && root.GetProperty("property").GetString() == "active_antenna")
                {
                    Assert(root.GetProperty("value").GetString() == expected, "Unexpected antenna command.");
                    return;
                }
            }
        }

        async Task ReadVfoCorrection(WebSocket socket)
        {
            var buffer = new byte[4096];
            while (true)
            {
                var message = await socket.ReceiveAsync(buffer, timeout.Token);
                Assert(message.MessageType == WebSocketMessageType.Text && message.EndOfMessage,
                    "Unexpected SDRconnect VFO correction message.");
                using var json = System.Text.Json.JsonDocument.Parse(buffer.AsMemory(0, message.Count));
                var root = json.RootElement;
                if (root.GetProperty("event_type").GetString() != "set_property"
                    || root.GetProperty("property").GetString() != "device_vfo_frequency")
                    continue;
                Assert(root.GetProperty("value").GetString() == "7100000",
                    "SDRconnect did not correct a VFO change back to FTX-1 MAIN.");
                return;
            }
        }

        var first = await Accept();
        using (first.Client)
        using (first.Socket)
        {
            await Send(first.Socket, "valid_antennas", "A, B, C");
            await WaitUntil(() => source.ValidAntennas.SequenceEqual(new[] { "A", "B", "C" }),
                "SDRconnect antenna list was not parsed.");
            await Send(first.Socket, "started", "true");
            await ReadRestore(first.Socket, "true", "32", "B");
            source.SetAntennaPreset("missing");
            Assert(source.AntennaError.Contains("missing"), "Unavailable antenna was not reported.");
            source.SetAntennaPreset("C");
            await ReadAntenna(first.Socket, "C");
            await Send(first.Socket, "device_vfo_frequency", "7200000");
            await ReadVfoCorrection(first.Socket);
            source.SetAudioMute(false);
            source.SetAudioVolumePercent(20);
            await ReadRestore(first.Socket, "false", "10");
        }
        var second = await Accept();
        using (second.Client)
        using (second.Socket)
        {
            await Send(second.Socket, "started", "true");
            await ReadRestore(second.Socket, "false", "10", "C");
        }
        Console.WriteLine("SDRconnect audio restore on start and reconnect passed.");
    }

    Assert(source.AudioMute is null && source.AudioVolumePercent is null,
        "Unknown SDRconnect audio state was reported as a default value.");
    Assert(SdrConnectSpectrumSource.ToDeviceAudioVolume(0) == 0
        && SdrConnectSpectrumSource.ToDeviceAudioVolume(50) == 25
        && SdrConnectSpectrumSource.ToDeviceAudioVolume(100) == 50,
        "SDRconnect volume commands did not map 0–100% to 0–50.");
    await Receive("audio_mute", "true");
    await Receive("audio_volume_percent", "32");
    Assert(source.AudioMute == true && source.AudioVolumePercent == 64,
        "SDRconnect audio properties were not read.");
    await Receive("audio_mute", "false");
    await Receive("audio_volume_percent", "0");
    Assert(source.AudioMute == false && source.AudioVolumePercent == 0,
        "SDRconnect audio property updates were not applied.");
    await Receive("audio_volume_percent", "50");
    Assert(source.AudioVolumePercent == 100, "SDRconnect volume 50 did not map to 100%.");
    await Receive("audio_volume_percent", "51");
    Assert(source.AudioVolumePercent == 100 && source.LastError.Contains("audio_volume_percent"),
        "Invalid SDRconnect audio volume was not rejected and reported.");
    Console.WriteLine("SDRconnect audio property state checks passed.");
    await TestSdrConnectAudioRestore();
}

static void TestExternalSdrFrames()
{
    using var service = new SdrSpectrumService();
    var detections = 0;
    var recordings = 0;
    service.FrameReceived += _ => detections++;
    service.RecordingFrameReceived += (_, _) => recordings++;
    service.Configure(new SdrSpectrumSettings { ActiveSource = SdrDataSource.SdrConnect });
    var frame = new FtxSpectrumFrame(1, 1, 1, 42, 0, 7_100_000, 250_000, 512, new byte[512], true);
    service.AcceptFrame(frame, SdrDataSource.SdRuno);
    Assert(!service.HasCurrentValidData(out _), "Inactive SDRuno frame was accepted.");
    service.AcceptFrame(frame, SdrDataSource.SdrConnect);
    Assert(service.TryGetCurrentPresentation(out var current, out var history) && current == frame
        && history.Count == 1 && detections == 1 && recordings == 1,
        "SDRconnect frame did not reach all common SDR consumers.");
    service.InvalidateExternalFrames();
    Assert(service.IsExternalReconfigurationPending && !service.HasCurrentValidData(out _),
        "External SDR reconfiguration retained old presentation data or did not enter its waiting state.");
    service.AcceptFrame(frame with { SequenceNumber = 2 }, SdrDataSource.SdrConnect);
    Assert(!service.IsExternalReconfigurationPending
        && service.TryGetCurrentPresentation(out current, out history) && history.Count == 1,
        "A fresh external SDR frame did not restore normal presentation.");
    service.Configure(new SdrSpectrumSettings());
    service.AcceptFrame(frame, SdrDataSource.SdrConnect);
    Assert(!service.HasCurrentValidData(out _) && detections == 2,
        "Stopped source left stale data or accepted a late frame.");
    Console.WriteLine("External SDR common pipeline and source isolation passed.");
}

static void TestSdrConnectSpectrumDecoding()
{
    using var source = new SdrConnectSpectrumSource();
    var type = typeof(SdrConnectSpectrumSource);
    const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
    type.GetField("_started", flags)!.SetValue(source, true);
    type.GetField("_centerFrequencyHz", flags)!.SetValue(source, 7_100_000L);
    type.GetField("_sampleRateHz", flags)!.SetValue(source, 250_000u);
    type.GetField("_spectrumBase", flags)!.SetValue(source, -120d);
    type.GetField("_spectrumReference", flags)!.SetValue(source, -40d);
    var decode = type.GetMethod("ProcessBinary", flags)!;
    FtxSpectrumFrame? received = null;
    source.FrameReceived += frame => received = frame;
    decode.Invoke(source, new object[] { new byte[] { 4, 0, 0, 0 } });
    decode.Invoke(source, new object[] { new byte[] { 3, 0 } });
    Assert(received is null && source.RejectedFrames == 1, "Invalid spectrum payload was not rejected.");
    decode.Invoke(source, new object[] { new byte[] { 3, 0, 0, 128, 255 } });
    Assert(received is { } frame && frame.FftSize == 3 && frame.SpectrumData.Length == 3
        && frame.SpectrumData[0] == 80 && frame.SpectrumData[1] == 160 && frame.SpectrumData[2] == 239
        && frame.CenterFrequencyHz == 7_100_000 && frame.SampleRateHz == 250_000 && !frame.HasSdrConnectIqFft,
        "SDRconnect unsigned FFT decoding, scaling or metadata was incorrect.");
    var coarse = new byte[514];
    coarse[0] = 3;
    decode.Invoke(source, new object[] { coarse });
    var iq = new byte[(SdrConnectIqSpectrum.DefaultFftSize + 12500) * 4 + 2];
    iq[0] = 2;
    decode.Invoke(source, new object[] { iq });
    var publish = type.GetMethod("PublishIqIfReady", flags)!;
    publish.Invoke(source, null);
    Assert(received is { FftSize: SdrConnectIqSpectrum.DefaultFftSize, HasSdrConnectIqFft: true },
        "IQ did not replace the coarse spectrum or identify its FFT.");
    var fine = received!.Value;
    var fineStream = fine.StreamId;
    var rawPower = new double[fine.FftSize];
    Assert(source.TryReadHarmonicSpectrum(fine, rawPower, default, out var time) && time > 0
        && !source.TryReadHarmonicSpectrum(fine with { SampleRateHz = 500_000 }, rawPower, default, out _)
        && !source.TryReadHarmonicSpectrum(fine with { CenterFrequencyHz = 7_200_000 }, rawPower, default, out _),
        "HCE accepted analysis data with stale or mismatched RF metadata.");
    var iqTime = type.GetField("_lastIqTimestamp", flags)!;
    var activeIqTimestamp = iqTime.GetValue(source);
    iqTime.SetValue(source, Stopwatch.GetTimestamp() - Stopwatch.Frequency);
    Assert(!source.TryReadHarmonicSpectrum(fine, rawPower, default, out _),
        "The SDRconnect reader reused a fine FFT after IQ input stopped.");
    iqTime.SetValue(source, activeIqTimestamp);
    type.GetField("_lastFineSpectrumTimestamp", flags)!.SetValue(source,
        Stopwatch.GetTimestamp() - Stopwatch.Frequency * 2);
    decode.Invoke(source, new object[] { coarse });
    Assert(received is { FftSize: 512, HasSdrConnectIqFft: false } fallback && fallback.StreamId != fineStream
        && !source.TryReadHarmonicSpectrum(fine, rawPower, default, out _),
        "Loss of IQ did not switch to a new coarse stream.");
    var fallbackStream = received!.Value.StreamId;
    decode.Invoke(source, new object[] { iq });
    publish.Invoke(source, null);
    Assert(received is { FftSize: SdrConnectIqSpectrum.DefaultFftSize } resumed
        && resumed.StreamId != fallbackStream, "IQ did not resume on a new stream.");
    Assert(source.TryReadHarmonicSpectrum(received!.Value, rawPower, default, out var resumedTime)
        && resumedTime > time, "Restarted IQ did not establish a new sample clock.");
    var iqPackets = 0;
    source.IqSamplesReceived += (_, _, _, _, _) => iqPackets++;
    source.SetSpectrumProcessingEnabled(false);
    received = null;
    decode.Invoke(source, new object[] { coarse });
    decode.Invoke(source, new object[] { iq });
    publish.Invoke(source, null);
    Assert(received is null && iqPackets == 1 && source.HasCurrentIqData,
        "RX2-only mode did not retain IQ while suppressing spectrum processing.");
    source.SetSpectrumProcessingEnabled(true);
    decode.Invoke(source, new object[] { coarse });
    decode.Invoke(source, new object[] { iq });
    publish.Invoke(source, null);
    Assert(received is { FftSize: SdrConnectIqSpectrum.DefaultFftSize } fresh
        && fresh.StreamId != fallbackStream, "Spectrum processing did not resume with fresh data.");
    Console.WriteLine("SDRconnect unsigned spectrum decoding passed.");
}

static void TestSdrConnectIqSpectrum()
{
    foreach (var size in new[] { 8192, 16384, 32768 })
    {
        var processor = new SdrConnectIqSpectrum(size);
        var reference = new byte[512];
        Array.Fill(reference, (byte)120);
        processor.SetReference(reference);
        var samples = new byte[(size + 12500) * 4];
        var random = new Random(42);
        const int toneBin = 1234;
        for (var i = 0; i < size + 12500; i++)
        {
            var angle = 2 * Math.PI * toneBin * i / size;
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(i * 4), (short)(10000 * Math.Cos(angle) + random.Next(-3000, 3001)));
            BinaryPrimitives.WriteInt16LittleEndian(samples.AsSpan(i * 4 + 2), (short)(10000 * Math.Sin(angle) + random.Next(-3000, 3001)));
        }
        processor.AppendIq(samples.AsSpan(0, 10000), 250_000);
        Assert(!processor.TryGenerate(250_000, out _, out _), "Incomplete IQ window was accepted.");
        processor.AppendIq(samples.AsSpan(10000), 250_000);
        Assert(processor.TryGenerate(250_000, out var spectrum, out _) && spectrum is not null,
            "Complete IQ window did not produce a spectrum.");
        var peak = Array.IndexOf(spectrum!, (byte)System.Linq.Enumerable.Max(spectrum!));
        Assert(spectrum!.Length == size && peak == size / 2 + toneBin && spectrum[peak] > spectrum[peak + 100] + 30,
            $"IQ FFT {size} did not preserve the tone frequency and resolution (peak {peak}).");
        var otherRate = new SdrConnectIqSpectrum(size, 15);
        otherRate.SetReference(reference);
        otherRate.AppendIq(samples, 250_000);
        Assert(otherRate.TryGenerate(250_000, out var sameWindow, out _)
            && sameWindow is not null && sameWindow.SequenceEqual(spectrum),
            "Changing target FPS altered the raw FFT for the same IQ window.");
        processor.Reset();
        processor.SetReference(reference);
        processor.AppendIq(samples.AsSpan(0, 10000), 250_000);
        Assert(!processor.TryGenerate(250_000, out _, out _), "Reset retained old IQ samples.");
    }
    foreach (var size in new[] { 8192, 16384 })
    {
        var processor = new SdrConnectIqSpectrum(size, 60);
        var reference = new byte[512];
        Array.Fill(reference, (byte)120);
        processor.SetReference(reference);
        Assert(processor.AppendIq(new byte[(size + 25000) * 4], 250_000), "IQ input was not accepted.");
        var positions = new List<long>();
        while (processor.TryGenerate(250_000, out var output, out var end))
        {
            Assert(output?.Length == size, "A paced FFT has an invalid size.");
            positions.Add(end);
        }
        Assert(positions.Count >= 3 && positions.Zip(positions.Skip(1), (a, b) => b - a)
            .All(step => step is 4166 or 4167),
            "One IQ packet did not produce multiple distinct, correctly spaced FFT windows.");
        Assert(!processor.TryGenerate(250_000, out _, out _),
            "The IQ buffer generated FFT without new window samples.");
        Assert(processor.AppendIq(new byte[400_000], 250_000), "IQ overflow input was rejected.");
        Assert(processor.TryGenerate(250_000, out var recovered, out var recoveredEnd)
            && recovered?.Length == size && recoveredEnd > positions[^1]
            && processor.SkippedWindows > 0,
            "An overloaded bounded IQ buffer did not skip obsolete windows and recover.");
    }
    try
    {
        new SdrConnectIqSpectrum().AppendIq(new byte[4], uint.MaxValue);
        throw new InvalidOperationException("An excessive IQ sample rate was accepted.");
    }
    catch (ArgumentOutOfRangeException) { }
    Console.WriteLine("SDRconnect selectable IQ spectrum sizes passed.");
}

static void TestSdrConnectFftSettings()
{
    var path = Path.GetTempFileName();
    try
    {
        var store = new SdrSpectrumSettingsStore(path);
        foreach (var size in new[] { 8192, 16384, 32768 })
        foreach (var rate in new[] { 15, 25, 30, 40, 50, 60 })
        {
            store.Save(new SdrSpectrumSettings { SdrConnect = new SdrConnectSettings(FftSize: size, FftFramesPerSecond: rate) });
            var saved = store.Load().SdrConnect;
            Assert(saved.FftSize == size && saved.FftFramesPerSecond == rate,
                $"FFT size/rate {size}/{rate} was not persisted.");
        }
        File.WriteAllText(path, "{\"SdrConnect\":{}}");
        Assert(store.Load().SdrConnect.FftSize == 32768, "Old settings did not retain the default FFT size.");
        Assert(store.Load().SdrConnect.FftFramesPerSecond == 50, "Old settings did not receive the default FFT rate.");
        Assert(store.Load().SdrConnect.AudioMuted is null && store.Load().SdrConnect.AudioVolumePercent is null,
            "Old settings unexpectedly override SDRconnect audio.");
        store.Save(new SdrSpectrumSettings { SdrConnect = new SdrConnectSettings(AudioMuted: true, AudioVolumePercent: 64) });
        Assert(store.Load().SdrConnect.AudioMuted == true && store.Load().SdrConnect.AudioVolumePercent == 64,
            "SDRconnect audio settings were not persisted.");
        Assert(!SdrSpectrumSettingsStore.IsValid(new SdrSpectrumSettings
            { SdrConnect = new SdrConnectSettings(AudioVolumePercent: 101) }),
            "Invalid saved SDRconnect audio volume was accepted.");
        Assert(store.Load().SdrConnectWaterfall == new SdrConnectWaterfallSettings(),
            "Old settings did not retain the default SDRconnect waterfall settings.");
        File.WriteAllText(path,
            "{\"SdrConnectWaterfall\":{\"Automatic\":false,\"BrightnessDb\":7,\"DynamicRangeDb\":45,"
            + "\"Gamma\":1.5,\"PanoramaLinesPerSecond\":20,\"TuningLinesPerSecond\":40}}");
        var oldWaterfallSettings = store.Load().SdrConnectWaterfall;
        Assert(oldWaterfallSettings == new SdrConnectWaterfallSettings(false, 45, 1.5, 20, 40),
            "Legacy global brightness was not ignored when loading old settings.");
        Assert(oldWaterfallSettings.FrequencySmoothingPercent == 15
            && oldWaterfallSettings.TemporalSmoothingPercent == 20,
            "Pre-smoothing settings did not retain the default smoothing values.");
        var waterfall = new SdrConnectWaterfallSettings(false, 45, 1.5);
        store.Save(new SdrSpectrumSettings
        {
            SdrConnectWaterfall = waterfall,
            WaterfallBrightnessByBand = new Dictionary<string, double> { ["40 m"] = 7 }
        });
        Assert(store.Load().SdrConnectWaterfall == waterfall
            && store.Load().WaterfallBrightnessByBand["40 m"] == 7,
            "SDRconnect waterfall settings or per-band brightness were not persisted.");
        Assert(!File.ReadAllText(path).Contains("\"BrightnessDb\"", StringComparison.Ordinal),
            "Global brightness was still written to settings.");
        Assert(!SdrSpectrumSettingsStore.IsValid(new SdrSpectrumSettings
            {
                SdrConnectWaterfall = waterfall with { FrequencySmoothingPercent = 31 }
            }), "Out-of-range frequency smoothing was accepted.");
        Assert(!SdrSpectrumSettingsStore.IsValid(new SdrSpectrumSettings
            {
                SdrConnectWaterfall = waterfall with { TemporalSmoothingPercent = 81 }
            }), "Out-of-range temporal smoothing was accepted.");
        Assert(!SdrSpectrumSettingsStore.IsValid(new SdrSpectrumSettings
            { SdrConnect = new SdrConnectSettings(FftSize: 4096) }), "Unsupported FFT size was accepted.");
        Assert(!SdrSpectrumSettingsStore.IsValid(new SdrSpectrumSettings
            { SdrConnect = new SdrConnectSettings(FftFramesPerSecond: 100) }), "Unsupported FFT rate was accepted.");
    }
    finally { File.Delete(path); }
    Console.WriteLine("SDRconnect FFT settings persistence passed.");
}

static void TestSdrConnectWaterfallCalibration()
{
    foreach (var rate in new[] { 15, 25, 30, 40, 50, 60 })
    {
        var estimator = new SdrWaterfallLevels(true);
        var samples = new byte[8192];
        Array.Fill(samples, (byte)80);
        var frame = new FtxSpectrumFrame(1, 1, 1, 1, 0, 7_100_000, 250_000, 8192, samples, true);
        var start = Stopwatch.Frequency;
        estimator.Observe(frame, start);
        var initial = estimator.NoiseDb!.Value;
        Array.Fill(samples, (byte)100);
        for (var i = 1; i <= 7 * rate; i++)
            estimator.Observe(frame, start + i * Stopwatch.Frequency / rate);
        var expected = (20 * 128d / 255) * (1 - Math.Exp(-1));
        Assert(Math.Abs(estimator.NoiseDb!.Value - initial - expected) < 0.01,
            $"Noise calibration time constant changed at {rate} FPS.");
    }
    foreach (var size in new[] { 8192, 16384, 32768 })
    {
        var levels = new SdrWaterfallLevels(true);
        var data = new byte[size];
        Array.Fill(data, (byte)80);
        for (var i = 0; i < size / 100; i++) data[i] = 255;
        var frame = new FtxSpectrumFrame(1, 1, 1, 1, 0, 7_100_000, 250_000, (ushort)size, data, true);
        var start = Stopwatch.Frequency;
        levels.Observe(frame, start);
        var initial = levels.NoiseDb!.Value;
        Assert(Math.Abs(initial - (-160 + 80 * 128d / 255)) < 0.001,
            "Strong signals corrupted the 20th percentile.");
        var oldMap = levels.GetIntensitySnapshot();
        Array.Fill(data, (byte)100);
        for (var i = 1; i <= 7; i++)
            levels.Observe(frame with { CenterFrequencyHz = 7_110_000 }, start + i * Stopwatch.Frequency);
        var elapsedChange = levels.NoiseDb!.Value - initial;
        var expectedChange = (20 * 128d / 255) * (1 - Math.Exp(-1));
        Assert(Math.Abs(elapsedChange - expectedChange) < 0.01,
            "Calibration did not smooth over seven seconds or reset on ordinary tuning.");
        Assert(oldMap[80] != levels.GetIntensitySnapshot()[80], "History mapping did not remain a snapshot.");
        var beforeGap = levels.NoiseDb;
        Array.Fill(data, (byte)150);
        levels.Observe(frame with { CenterFrequencyHz = 7_110_000 }, start + 10 * Stopwatch.Frequency);
        Assert(levels.NoiseDb == beforeGap, "Calibration adapted over a data gap.");
        levels.PauseSdrConnect();
        levels.Observe(frame with { CenterFrequencyHz = 7_110_000 }, start + 11 * Stopwatch.Frequency);
        Assert(levels.NoiseDb == beforeGap, "Calibration included time spent in TX.");
        Array.Fill(data, (byte)100);
        levels.Observe(frame with { CenterFrequencyHz = 14_175_000 }, start + 12 * Stopwatch.Frequency);
        Assert(Math.Abs(levels.NoiseDb!.Value - (-160 + 100 * 128d / 255)) < 0.001,
            "Changing band did not promptly reset calibration.");
        Array.Fill(data, (byte)110);
        levels.Observe(frame with { CenterFrequencyHz = 14_175_000, SampleRateHz = 500_000 },
            start + 13 * Stopwatch.Frequency);
        Assert(Math.Abs(levels.NoiseDb!.Value - (-160 + 110 * 128d / 255)) < 0.001,
            "Changing sample rate did not promptly reset calibration.");
        var otherSize = size == 8192 ? 16384 : 8192;
        var otherData = new byte[otherSize];
        Array.Fill(otherData, (byte)120);
        var otherFrame = frame with { CenterFrequencyHz = 14_175_000, SampleRateHz = 500_000,
            FftSize = (ushort)otherSize, SpectrumData = otherData };
        levels.Observe(otherFrame,
            start + 14 * Stopwatch.Frequency);
        Assert(Math.Abs(levels.NoiseDb!.Value - (-160 + 120 * 128d / 255)) < 0.001,
            "Changing FFT size did not promptly reset calibration.");
        levels.ConfigureSdrConnect(new SdrConnectWaterfallSettings(false, 40, 2));
        Assert(levels.DynamicRangeDb == 40 && levels.MaximumDb - levels.MinimumDb == 40
            && levels.NormalizeIntensity(120) == levels.GetIntensitySnapshot()[120],
            "Manual range or gamma did not apply consistently.");
        var heldNoise = levels.NoiseDb;
        Array.Fill(otherData, (byte)150);
        levels.Observe(otherFrame, start + 15 * Stopwatch.Frequency);
        Assert(levels.NoiseDb == heldNoise, "Disabled auto calibration changed the noise estimate.");
        var mapping = levels.GetIntensitySnapshot();
        var palette = levels.GetWaterfallPalette();
        var colors = levels.GetPaletteSnapshot().Colors;
        for (var i = 0; i < 256; i++)
            Assert(colors[i] == palette[mapping[i]], "FPGA intensity and waterfall colors disagree.");
    }

    using var service = new SdrSpectrumService();
    service.Configure(new SdrSpectrumSettings { ActiveSource = SdrDataSource.SdrConnect });
    var raw = new byte[8192];
    Array.Fill(raw, (byte)80);
    var input = new FtxSpectrumFrame(1, 1, 1, 1, 0, 7_100_000, 250_000, 8192, raw, true);
    byte[]? detector = null;
    byte[]? recording = null;
    service.FrameReceived += frame => detector = frame.SpectrumData;
    service.RecordingFrameReceived += (frame, _) => recording = frame.SpectrumData;
    service.AcceptFrame(input, SdrDataSource.SdrConnect);
    Assert(service.TryGetCurrentPresentation(out _, out _, out _, out _, out var frameMapping)
        && frameMapping is not null, "SDRconnect presentation did not capture its intensity map.");
    service.Configure(new SdrSpectrumSettings { ActiveSource = SdrDataSource.SdrConnect,
        SdrConnectWaterfall = new SdrConnectWaterfallSettings(true, 60, 1) });
    Assert(service.TryGetCurrentPresentation(out _, out _, out _, out _, out var savedMapping)
        && ReferenceEquals(frameMapping, savedMapping)
        && !ReferenceEquals(savedMapping, service.Levels.GetIntensitySnapshot()),
        "Queued FPGA presentation did not retain the map captured with its frame.");
    var beforeTx = service.Levels.NoiseDb;
    service.SetTransmitting(true);
    Array.Fill(raw, (byte)180);
    service.AcceptFrame(input, SdrDataSource.SdrConnect);
    Assert(service.Levels.NoiseDb == beforeTx, "Noise adaptation continued during TX.");
    Assert(ReferenceEquals(detector, raw) && ReferenceEquals(recording, raw) && raw[0] == 180,
        "Waterfall normalization modified raw detector or recording data.");
    Console.WriteLine("SDRconnect adaptive levels, TX freeze, raw data and geometry passed.");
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

static async Task TestSdRunoHardware()
{
    using var service = new SdrSpectrumService();
    var processed = 0;
    var recorded = 0;
    service.FrameReceived += _ => Interlocked.Increment(ref processed);
    service.RecordingFrameReceived += (_, _) => Interlocked.Increment(ref recorded);
    service.Configure(new SdrSpectrumSettings(Enabled: true, Port: 49160)
    {
        ActiveSource = SdrDataSource.SdRuno
    });
    await WaitUntil(() => service.HasCurrentValidData(out _) && Volatile.Read(ref processed) > 10,
        "No valid SDRuno frames reached the common SDR pipeline.", 15000);
    Assert(service.TryGetCurrentPresentation(out var frame, out var history) && frame is not null
        && history.Count > 1 && Volatile.Read(ref recorded) > 10,
        "SDRuno frames did not reach presentation, detection and recording subscribers.");
    Console.WriteLine($"SDRuno hardware: center={frame!.Value.CenterFrequencyHz}, "
        + $"rate={frame.Value.SampleRateHz}, bins={frame.Value.FftSize}, "
        + $"presented={history.Count}, detection={processed}, recording={recorded}.");
}

static async Task TestSdrConnectHardware()
{
    using var service = new SdrSpectrumService();
    using var source = new SdrConnectSpectrumSource();
    var processed = 0;
    var recorded = 0;
    service.FrameReceived += _ => Interlocked.Increment(ref processed);
    service.RecordingFrameReceived += (_, _) => Interlocked.Increment(ref recorded);
    service.Configure(new SdrSpectrumSettings { ActiveSource = SdrDataSource.SdrConnect });
    source.FrameReceived += frame => service.AcceptFrame(frame, SdrDataSource.SdrConnect);
    source.Configure(new SdrConnectSettings(Enabled: true));
    await WaitUntil(() => service.HasCurrentValidData(out _),
        "Real SDRconnect frames did not reach the common pipeline: " + source.LastError, 30000);
    await Task.Delay(1500);
    Assert(source.Started && source.ActiveDevice.StartsWith("RSP", StringComparison.OrdinalIgnoreCase),
        "A physical RSP was not started.");
    Assert(service.TryGetCurrentPresentation(out var current, out var history) && current is not null
        && history.Count > 1 && processed > 1 && recorded > 1,
        "Real SDR frames did not reach presentation, detector and recording subscribers.");
    Console.WriteLine($"SDRconnect hardware: API={source.ApiVersion}, device={source.ActiveDevice}, "
        + $"frames={source.FrameCount}, bins={source.BinCount}, rate={source.SampleRateHz}, "
        + $"center={source.CenterFrequencyHz}, fps={source.FrameRate:F1}, "
        + $"presented={history.Count}, detection={processed}, recording={recorded}.");
    var realBins = current!.Value.SpectrumData.OrderBy(value => value).ToArray();
    var p20 = realBins[(realBins.Length - 1) / 5];
    var contaminated = (byte[])realBins.Clone();
    for (var i = 0; i < contaminated.Length / 100; i++) contaminated[i] = 255;
    Array.Sort(contaminated);
    var contaminatedP20 = contaminated[(contaminated.Length - 1) / 5];
    Assert((contaminatedP20 - p20) * 128d / 255 <= 2,
        "The 20th percentile on live RSP data was sensitive to 1% strong bins.");
    Console.WriteLine($"RSPdx-R2 20th percentile={-160 + p20 * 128d / 255:F1} dB; "
        + $"with 1% injected strong bins={-160 + contaminatedP20 * 128d / 255:F1} dB.");
    foreach (var fftSize in new[] { 8192, 16384, 32768 })
    {
        source.Configure(new SdrConnectSettings(Enabled: true, FftSize: fftSize));
        await WaitUntil(() => source.HasCurrentData && source.BinCount == fftSize,
            $"SDRconnect did not resume with {fftSize} bins.", 30000);
        Assert(service.TryGetCurrentPresentation(out var sizedFrame, out _)
            && sizedFrame is { } currentFrame && currentFrame.FftSize == fftSize,
            $"The common pipeline did not receive {fftSize} bins.");
        Console.WriteLine($"IQ FFT size: {fftSize}, {source.SampleRateHz / (double)fftSize:F2} Hz/bin");
    }
    foreach (var band in SdrConnectBandPlan.Bands)
    {
        var sampleRate = band.Name switch
        {
            "80 m" or "20 m" or "15 m" => 1_000_000u,
            "40 m" => 500_000u,
            "10 m" => 2_000_000u,
            _ => 500_000u
        };
        source.SetSampleRate(sampleRate);
        source.SetPanoramaCenter(band.PanoramaCenterHz);
        source.SetVfoFrequency(band.DefaultFrequencyHz);
        await WaitUntil(() => source.CenterFrequencyHz == band.PanoramaCenterHz
            && source.SampleRateHz == sampleRate && source.VfoFrequencyHz == band.DefaultFrequencyHz,
            $"SDRconnect did not confirm {band.Name} configuration.", 10000);
        var before = source.FrameCount;
        await Task.Delay(2000);
        var received = source.FrameCount - before;
        Assert(received > 0, $"No FFT frames on {band.Name}.");
        Console.WriteLine($"{band.Name}: center={source.CenterFrequencyHz}, vfo={source.VfoFrequencyHz}, "
            + $"rate={source.SampleRateHz}, bins={source.BinCount}, hz/bin={source.SampleRateHz / (double)source.BinCount:F2}, fps={received / 2d:F1}");
    }
    Assert(service.TryGetCurrentPresentation(out var previousFrame, out _) && previousFrame is not null,
        "No previous frame available before high-rate reconfiguration.");
    var previousStream = previousFrame!.Value.StreamId;
    source.Configure(new SdrConnectSettings(Enabled: false, FftSize: 32768, FftFramesPerSecond: 60));
    await WaitUntil(() => !source.IsConnected, "SDRconnect did not disconnect before the high-rate test.", 10000);
    source.Configure(new SdrConnectSettings(Enabled: true, FftSize: 32768, FftFramesPerSecond: 60));
    await WaitUntil(() => source.IsConnected && source.HasCurrentData && source.SampleRateHz == 2_000_000
        && source.BinCount == 32768 && source.IqSamplesPerSecond > 1_500_000
        && service.TryGetCurrentPresentation(out var freshFrame, out _)
        && freshFrame is { } currentFrame && currentFrame.StreamId != previousStream,
        "SDRconnect did not resume high-rate IQ FFT after reconfiguration.", 30000);
    var beforeHighRate = source.FrameCount;
    await Task.Delay(3000);
    var highRateFps = (source.FrameCount - beforeHighRate) / 3d;
    Assert(source.BinCount == 32768 && source.IqSamplesPerSecond > 1_500_000 && highRateFps >= 30,
        $"High-rate IQ FFT was not sustained: {highRateFps:F1} fps, {source.IqSamplesPerSecond:F0} samples/s, {source.BinCount} bins.");
    Console.WriteLine($"High-rate IQ: target=60 fps, published={highRateFps:F1} fps, "
        + $"packets={source.IqPacketsPerSecond:F1}/s, samples={source.IqSamplesPerSecond:F0}/s, "
        + $"fft={source.FftCalculationsPerSecond:F1}/s, bins={source.BinCount}, skipped={source.SkippedFftWindows}.");
}

static async Task TestSdrConnectBandRatesHardware()
{
    using var source = new SdrConnectSpectrumSource();
    var observedFrames = new List<FtxSpectrumFrame>();
    var observedGate = new object();
    source.FrameReceived += frame =>
    {
        lock (observedGate)
        {
            if (observedFrames.Count == 256)
                observedFrames.RemoveAt(0);
            observedFrames.Add(frame);
        }
    };
    source.Configure(new SdrConnectSettings(Enabled: true, FftSize: 32768, FftFramesPerSecond: 50));
    await WaitUntil(() => source.IsConnected && source.HasCurrentData,
        "SDRconnect Headless did not provide initial data: " + source.LastError, 30000);
    Assert(source.Started && source.ActiveDevice.StartsWith("RSP", StringComparison.OrdinalIgnoreCase),
        "A physical RSP was not started for the sample-rate comparison.");
    Console.WriteLine($"SDRconnect Headless API={source.ApiVersion}, device={source.ActiveDevice}, "
        + $"initial rate={source.SampleRateHz} S/s.");

    var app = Process.GetCurrentProcess();
    var server = (Process?)typeof(SdrConnectSpectrumSource)
        .GetField("_ownedProcess", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(source) ?? throw new InvalidOperationException(
            "The benchmark requires the SDRconnect Headless process started by this source.");
    foreach (var band in SdrConnectBandPlan.Bands)
    {
        var oldRate = band.Name switch
        {
            "40 m" => 250_000u,
            "10 m" => 2_000_000u,
            _ => 500_000u
        };
        var requestedRate = band.Name switch
        {
            "80 m" or "20 m" or "15 m" => 1_000_000u,
            "40 m" => 500_000u,
            "10 m" => 4_000_000u,
            _ => 500_000u
        };
        var oldEdgeDelta = double.NaN;
        var newEdgeDelta = double.NaN;
        foreach (var rate in new[] { oldRate, requestedRate }.Distinct())
        {
            source.SetSampleRate(rate);
            source.SetPanoramaCenter(band.PanoramaCenterHz);
            source.SetVfoFrequency(band.DefaultFrequencyHz);
            var applicationWatch = Stopwatch.StartNew();
            var applied = false;
            while (applicationWatch.Elapsed < TimeSpan.FromSeconds(10))
            {
                if (source.SampleRateHz == rate && source.CenterFrequencyHz == band.PanoramaCenterHz
                    && source.VfoFrequencyHz == band.DefaultFrequencyHz)
                {
                    lock (observedGate)
                        applied = observedFrames.Any(frame => frame.SampleRateHz == rate
                            && frame.CenterFrequencyHz == (ulong)band.PanoramaCenterHz);
                }
                if (applied)
                    break;
                await Task.Delay(20);
            }
            if (!applied)
            {
                if (rate == oldRate)
                    throw new InvalidOperationException($"Headless did not apply baseline {rate} S/s on {band.Name}: "
                        + $"device={source.ActiveDevice}, reported rate={source.SampleRateHz}, "
                        + $"center={source.CenterFrequencyHz}, VFO={source.VfoFrequencyHz}, "
                        + $"frames={source.FrameCount}, IQ={source.IqSamplesPerSecond:F0} samples/s, "
                        + $"error={source.LastError}.");
                Console.WriteLine($"UNSUPPORTED {band.Name} {rate / 1000} kS/s: Headless "
                    + $"reported {source.SampleRateHz} S/s and continued at {source.IqSamplesPerSecond:F0} IQ samples/s.");
                continue;
            }

            await Task.Delay(500);
            lock (observedGate)
                observedFrames.Clear();
            var frameCount = source.FrameCount;
            app.Refresh();
            var appCpuStart = app.TotalProcessorTime;
            server.Refresh();
            var serverCpuStart = server.TotalProcessorTime;
            var timer = Stopwatch.StartNew();
            await Task.Delay(2000);
            timer.Stop();
            app.Refresh();
            server.Refresh();
            var elapsed = timer.Elapsed.TotalSeconds;
            var frameRate = (source.FrameCount - frameCount) / elapsed;
            var appCpu = (app.TotalProcessorTime - appCpuStart).TotalMilliseconds / (elapsed * 1000) * 100;
            var serverCpu = (server.TotalProcessorTime - serverCpuStart).TotalMilliseconds / (elapsed * 1000) * 100;
            FtxSpectrumFrame[] frames;
            lock (observedGate)
                frames = observedFrames.Where(frame => frame.SampleRateHz == rate
                    && frame.CenterFrequencyHz == (ulong)band.PanoramaCenterHz).ToArray();
            Assert(frameRate > 0 && frames.Length > 0 && source.SampleRateHz == rate
                && frames.All(frame => frame.SampleRateHz == rate),
                $"Headless did not sustain FFT frames at the applied {rate} S/s on {band.Name}.");
            var lowerEdgeDb = MedianSpectrumLevelDb(frames, band.LowerHz, band.LowerHz + 10_000);
            var upperEdgeDb = MedianSpectrumLevelDb(frames, band.UpperHz - 10_000, band.UpperHz);
            var centerDb = MedianSpectrumLevelDb(frames, band.PanoramaCenterHz - 10_000,
                band.PanoramaCenterHz + 10_000);
            var worstEdgeDelta = Math.Min(lowerEdgeDb, upperEdgeDb) - centerDb;
            if (rate == oldRate)
                oldEdgeDelta = worstEdgeDelta;
            else
                newEdgeDelta = worstEdgeDelta;
            Console.WriteLine($"{band.Name} {rate / 1000} kS/s: applied={source.SampleRateHz}, "
                + $"FFT={frameRate:F1} fps ({source.FftCalculationsPerSecond:F1}/s), "
                + $"IQ={source.IqSamplesPerSecond:F0} samples/s, buffer-lag={source.IqBufferLagMilliseconds:F1} ms, "
                + $"IQ-to-FFT={source.IqToFftMilliseconds:F1} ms, CPU app/Headless={appCpu:F1}/{serverCpu:F1}%, "
                + $"edge/center median={lowerEdgeDb:F1}/{upperEdgeDb:F1}/{centerDb:F1} dB, "
                + $"worst-edge delta={worstEdgeDelta:+0.0;-0.0;0.0} dB.");
            Assert(source.IqSamplesPerSecond >= rate * 0.75 && source.IqSamplesPerSecond <= rate * 1.25,
                $"IQ throughput did not match the confirmed {rate} S/s setting on {band.Name}: "
                + $"{source.IqSamplesPerSecond:F0} samples/s.");
        }
        if (double.IsFinite(newEdgeDelta))
            Console.WriteLine($"{band.Name} edge change (new-old): "
                + $"{newEdgeDelta - oldEdgeDelta:+0.0;-0.0;0.0} dB.");
        else
            Console.WriteLine($"{band.Name} edge comparison unavailable: requested rate was not applied.");
    }

    static double MedianSpectrumLevelDb(IReadOnlyList<FtxSpectrumFrame> frames, double startHz, double endHz)
    {
        var values = new List<byte>();
        foreach (var frame in frames)
        {
            if (frame.FftSize == 0 || frame.SampleRateHz == 0 || frame.SpectrumData.Length == 0)
                continue;
            var binWidth = frame.SampleRateHz / (double)frame.FftSize;
            var first = Math.Clamp((int)Math.Floor((startHz - frame.LowerEdgeHz) / binWidth),
                0, frame.SpectrumData.Length);
            var last = Math.Clamp((int)Math.Ceiling((endHz - frame.LowerEdgeHz) / binWidth),
                0, frame.SpectrumData.Length);
            for (var i = first; i < last; i++)
                values.Add(frame.SpectrumData[i]);
        }
        if (values.Count == 0)
            throw new InvalidOperationException($"No FFT bins covered {startHz:F0}–{endHz:F0} Hz.");
        values.Sort();
        var middle = values.Count / 2;
        var median = values.Count % 2 == 0 ? (values[middle - 1] + values[middle]) / 2d : values[middle];
        return -160 + median * 128d / 255;
    }
}

static async Task TestSdrConnectBenchmarkHardware()
{
    using var source = new SdrConnectSpectrumSource();
    using var app = Process.GetCurrentProcess();
    var received = new ConcurrentQueue<long>();
    source.FrameReceived += _ => received.Enqueue(Stopwatch.GetTimestamp());
    source.SetSampleRate(250_000);
    source.SetPanoramaCenter(7_100_000);
    source.SetVfoFrequency(7_100_000);
    foreach (var size in new[] { 8192, 16384, 32768 })
    foreach (var target in new[] { 15, 25, 30, 40, 50, 60 })
    {
        source.Configure(new SdrConnectSettings(Enabled: true, FftSize: size, FftFramesPerSecond: target));
        await WaitUntil(() => source.HasCurrentData && source.BinCount == size
            && source.SampleRateHz == 250_000 && source.CenterFrequencyHz == 7_100_000,
            $"Hardware unavailable for FFT {size}/{target}: {source.LastError}", 30000);
        await Task.Delay(1000);
        while (received.TryDequeue(out _)) { }
        var count = source.FrameCount;
        app.Refresh();
        var cpuStart = app.TotalProcessorTime;
        var server = (Process?)typeof(SdrConnectSpectrumSource)
            .GetField("_ownedProcess", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .GetValue(source);
        server?.Refresh();
        var serverCpuStart = server?.TotalProcessorTime;
        var timer = Stopwatch.StartNew();
        await Task.Delay(3000);
        timer.Stop();
        app.Refresh();
        server?.Refresh();
        var fps = (source.FrameCount - count) / timer.Elapsed.TotalSeconds;
        var cpu = (app.TotalProcessorTime - cpuStart).TotalMilliseconds / timer.Elapsed.TotalMilliseconds * 100;
        var serverCpu = serverCpuStart.HasValue && server is not null
            ? (server.TotalProcessorTime - serverCpuStart.Value).TotalMilliseconds / timer.Elapsed.TotalMilliseconds * 100 : 0;
        var stamps = received.ToArray();
        var intervals = stamps.Zip(stamps.Skip(1), (a, b) => (b - a) * 1000d / Stopwatch.Frequency)
            .OrderBy(x => x).ToArray();
        Assert(intervals.Length > 0, "No publication intervals were recorded.");
        Console.WriteLine($"FFT size={size} target={target} published={fps:F1} fps "
            + $"iq={source.IqPacketsPerSecond:F1} packets/s {source.IqSamplesPerSecond:F0} samples/s "
            + $"calc={source.FftCalculationsPerSecond:F1}/s fft={source.FftCalculationMilliseconds:F2} ms "
            + $"interval min/p95/max={intervals[0]:F1}/{intervals[(int)(0.95 * (intervals.Length - 1))]:F1}/{intervals[^1]:F1} ms "
            + $"iq_lag={source.IqBufferLagMilliseconds:F1} ms iq_to_fft={source.IqToFftMilliseconds:F1} ms skipped={source.SkippedFftWindows} "
            + $"cpu_app/server={cpu:F1}/{serverCpu:F1}% ram_app/server={app.WorkingSet64 / 1048576d:F1}/{(server?.WorkingSet64 ?? 0) / 1048576d:F1} MiB");
        Assert(fps > 0, $"No live FFT for {size}/{target}.");
    }
}

static async Task TestSdrConnectReconnectHardware()
{
    using var source = new SdrConnectSpectrumSource();
    var disconnects = 0;
    var armed = 0;
    var reconnected = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    source.StateChanged += () =>
    {
        if (Volatile.Read(ref armed) == 0)
            return;
        if (!source.IsConnected)
            Interlocked.Increment(ref disconnects);
        else if (Volatile.Read(ref disconnects) > 0 && source.HasCurrentData
            && source.BinCount == SdrConnectIqSpectrum.DefaultFftSize)
            reconnected.TrySetResult();
    };
    source.Configure(new SdrConnectSettings(Enabled: true));
    await WaitUntil(() => source.HasCurrentData && source.BinCount == SdrConnectIqSpectrum.DefaultFftSize,
        "Initial high-resolution hardware data unavailable.", 30000);
    var process = (Process?)typeof(SdrConnectSpectrumSource)
        .GetField("_ownedProcess", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
        .GetValue(source);
    Assert(process is not null, "Test requires an SDRconnect process started by this source.");
    Volatile.Write(ref armed, 1);
    Console.WriteLine($"READY_PID={process!.Id}");
    Console.Out.Flush();
    await reconnected.Task.WaitAsync(TimeSpan.FromSeconds(45));
    Assert(source.FrameCount > 0 && source.Started && source.BinCount == SdrConnectIqSpectrum.DefaultFftSize,
        "High-resolution SDR data did not resume after restart.");
    Console.WriteLine($"RECONNECTED device={source.ActiveDevice} frames={source.FrameCount} bins={source.BinCount}");
}

static async Task TestSdrConnectIqHardware()
{
    using var source = new SdrConnectSpectrumSource();
    source.SetSampleRate(250_000);
    source.SetPanoramaCenter(7_110_700);
    source.SetVfoFrequency(7_100_000);
    source.Configure(new SdrConnectSettings(Enabled: true));
    await WaitUntil(() => source.HasCurrentData, "Initial hardware data unavailable.", 30000);
    using var socket = new ClientWebSocket();
    await socket.ConnectAsync(new Uri("ws://127.0.0.1:5454"), CancellationToken.None);
    await socket.SendAsync(Encoding.UTF8.GetBytes("{\"event_type\":\"iq_stream_enable\",\"value\":\"true\"}"),
        WebSocketMessageType.Text, true, CancellationToken.None);
    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(7));
    var buffer = new byte[1024 * 1024];
    long bytes = 0;
    var messages = 0;
    var stopwatch = Stopwatch.StartNew();
    while (stopwatch.Elapsed < TimeSpan.FromSeconds(5))
    {
        var length = 0;
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, length, buffer.Length - length), timeout.Token);
            length += result.Count;
        } while (!result.EndOfMessage && length < buffer.Length);
        if (result.MessageType == WebSocketMessageType.Binary && length >= 2
            && BinaryPrimitives.ReadUInt16LittleEndian(buffer) == 2)
        {
            bytes += length - 2;
            messages++;
        }
    }
    Console.WriteLine($"IQ hardware: sampleRate={source.SampleRateHz}, center={source.CenterFrequencyHz}, "
        + $"messages={messages}, bytes={bytes}, complexSamplesPerSecond={bytes / 4d / stopwatch.Elapsed.TotalSeconds:F0}");
    Assert(bytes > 0, "SDRconnect did not supply IQ data.");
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
