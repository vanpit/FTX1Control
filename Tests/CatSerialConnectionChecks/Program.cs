using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Ports;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using FTX1Control.Models;
using FTX1Control.Services;

static void Assert(bool condition, string message)
{
    if (!condition) throw new InvalidOperationException(message);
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

static (CatSerialConnection Connection, SerialPort Port, List<string> Received) Create()
{
    var connection = new CatSerialConnection();
    var received = new List<string>();
    connection.AutoInformationReceived += value => { lock (received) received.Add(value); };
    connection.Connect("COM1", 4800);
    connection.EnableAutoInformation();
    return (connection, SerialPort.Last, received);
}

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
    await WaitFor(() => SerialPort.Last is { PortName: "COM12" } && SerialPort.Last.ByteWrites.Length == 4);
    var firstPort = SerialPort.Last;
    Assert(firstPort.ByteWrites[0].SequenceEqual(expectedDeviceIdRequest),
        "The device ID was not checked before sending display data.");
    Assert(firstPort.ByteWrites[1].SequenceEqual(expected), "Incorrect callsign bytes were sent.");
    Assert(firstPort.ByteWrites[2].SequenceEqual(expectedFrequency), "Incorrect frequency bytes were sent.");
    Assert(firstPort.ByteWrites[3].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(FrequencyColor.Default)),
        "Default frequency color was not sent after connecting.");
    display.Update("COM12", 115200, "K1ABC", 7_100_001);
    await WaitFor(() => firstPort.ByteWrites.Length == 6);
    Assert(firstPort.ByteWrites[4].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && firstPort.ByteWrites[5].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_100_001)),
        "Changing the selection did not send both current values.");
    display.Update("COM12", 115200, "BAD CALL", 7_200_000);
    await WaitFor(() => errors.Any(error => error.Contains("A-Z", StringComparison.Ordinal)));
    Assert(firstPort.ByteWrites.Length == 7
        && firstPort.ByteWrites[6].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_200_000)),
        "An invalid callsign prevented sending the frequency or was sent itself.");
    display.Update("COM12", 115200, null, 7_300_000);
    await WaitFor(() => firstPort.ByteWrites.Length == 9);
    Assert(firstPort.ByteWrites[7].SequenceEqual(CallsignSerialConnection.CreateFrame("--"))
        && firstPort.ByteWrites[8].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_300_000)),
        "Hiding the callsign did not show TUNE and the current frequency.");
    display.Update("COM12", 115200, null, 7_400_000);
    await WaitFor(() => firstPort.ByteWrites.Length == 10);
    Assert(firstPort.ByteWrites[9].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_400_000)),
        "TUNE frequency updates were not displayed.");
    display.Update("COM12", 115200, "K1ABC", 7_100_001);
    await WaitFor(() => firstPort.ByteWrites.Length == 12);
    SerialPort.AvailablePorts = Array.Empty<string>();
    display.Update("COM12", 115200, "K1ABC", 7_100_001);
    await WaitFor(() => !firstPort.IsOpen);
    SerialPort.AvailablePorts = new[] { "COM12" };
    display.Update("COM12", 115200, "K1ABC", 7_100_001);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, firstPort) && SerialPort.Last.ByteWrites.Length == 4);
    var secondPort = SerialPort.Last;
    Assert(secondPort.ByteWrites[1].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && secondPort.ByteWrites[2].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_100_001)),
        "Current callsign and frequency were not resent after reconnecting.");
    display.Update("COM12", 115200, null, null);
    await WaitFor(() => secondPort.ByteWrites.Length == 6);
    Assert(secondPort.ByteWrites[4].SequenceEqual(CallsignSerialConnection.CreateFrame("--"))
        && secondPort.ByteWrites[5].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("-- MHz")),
        "Deselecting did not show TUNE with an unknown frequency.");
    SerialPort.AvailablePorts = Array.Empty<string>();
    display.Update("COM12", 115200, null, null);
    await WaitFor(() => !secondPort.IsOpen);
    SerialPort.AvailablePorts = new[] { "COM12" };
    display.Update("COM12", 115200, null, null);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, secondPort) && SerialPort.Last.ByteWrites.Length == 4);
    var thirdPort = SerialPort.Last;
    Assert(thirdPort.ByteWrites[0].SequenceEqual(expectedDeviceIdRequest)
        && thirdPort.ByteWrites[1].SequenceEqual(CallsignSerialConnection.CreateFrame("--"))
        && thirdPort.ByteWrites[2].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("-- MHz")),
        "Reconnect did not restore the TUNE state.");
    display.Update("COM12", 115200, "K1ABC", 7_100_001);
    await WaitFor(() => thirdPort.ByteWrites.Length == 6);
    Assert(thirdPort.ByteWrites[4].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && thirdPort.ByteWrites[5].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_100_001)),
        "Restoring the same selection after TUNE did not resend both entries.");
    display.RequestResend();
    await WaitFor(() => thirdPort.ByteWrites.Length == 9);
    Assert(thirdPort.ByteWrites[6].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && thirdPort.ByteWrites[7].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_100_001)),
        "An explicit resend did not resend both unchanged entries.");
    thirdPort.BeforeByteWrite = _ => throw new System.IO.IOException("TUNE write failed");
    display.Update("COM12", 115200, null, null);
    await WaitFor(() => !thirdPort.IsOpen);
    display.Update("COM12", 115200, null, null);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, thirdPort) && SerialPort.Last.ByteWrites.Length == 4);
    var fourthPort = SerialPort.Last;
    Assert(fourthPort.ByteWrites[0].SequenceEqual(expectedDeviceIdRequest)
        && fourthPort.ByteWrites[1].SequenceEqual(CallsignSerialConnection.CreateFrame("--")),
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
    Assert(!wrongDeviceConnected && wrongDevicePort.ByteWrites.Length == 1
        && wrongDevicePort.ByteWrites[0].SequenceEqual(expectedDeviceIdRequest),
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

{
    var clear = new byte[] { 0xA5, 0x01, 0x03, 0x00, 0x54 };
    SerialPort.AvailablePorts = new[] { "COM12" };
    var display = new CallsignSerialConnection();
    display.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitFor(() => SerialPort.Last is { PortName: "COM12", IsOpen: true } && SerialPort.Last.ByteWrites.Length == 4);
    var port = SerialPort.Last;
    display.Dispose();
    Assert(!port.IsOpen && port.ByteWrites.Length == 5 && port.ByteWrites[4].SequenceEqual(clear),
        "Closing did not send the clear frame before closing the port.");
    display.Dispose();
    Assert(port.ByteWrites.Length == 5, "Disposing twice sent another clear frame.");

    var emptyDisplay = new CallsignSerialConnection();
    emptyDisplay.Update("COM12", 115200, null, null);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, port) && SerialPort.Last.ByteWrites.Length == 4);
    var emptyPort = SerialPort.Last;
    emptyDisplay.Dispose();
    Assert(!emptyPort.IsOpen && emptyPort.ByteWrites.Length == 5 && emptyPort.ByteWrites[4].SequenceEqual(clear),
        "Closing a TUNE display did not send a clear frame.");

    var pendingDisplay = new CallsignSerialConnection();
    pendingDisplay.Update("COM12", 115200, "K1ABC", 7_100_000);
    pendingDisplay.Dispose();
    var pendingPort = SerialPort.Last;
    Assert(!ReferenceEquals(pendingPort, emptyPort) && !pendingPort.IsOpen
        && pendingPort.ByteWrites.Last().SequenceEqual(clear),
        "Closing while connection was pending did not clear the display.");

    var failedDisplay = new CallsignSerialConnection();
    var errors = new ConcurrentQueue<string>();
    failedDisplay.ErrorChanged += errors.Enqueue;
    failedDisplay.Update("COM12", 115200, "K1ABC", 7_100_000);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, pendingPort) && SerialPort.Last.ByteWrites.Length == 4);
    var failedPort = SerialPort.Last;
    failedPort.BeforeByteWrite = _ => throw new System.IO.IOException("Shutdown clear failed");
    failedDisplay.Dispose();
    Assert(!failedPort.IsOpen && errors.Any(error => error.Contains("Shutdown clear failed", StringComparison.Ordinal)),
        "Failure to clear on shutdown was not reported.");
    SerialPort.AvailablePorts = Array.Empty<string>();
}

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
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && SerialPort.Last.ByteWrites.Length == 5);
    var port = SerialPort.Last;
    Assert(port.ByteWrites[1].SequenceEqual(CallsignSerialConnection.CreateFrame("SQ8MSX"))
        && port.ByteWrites[2].SequenceEqual(expected), "Colors were not sent after the callsign.");

    var updatedColors = colors with { Digits = 0xFF };
    display.Update("COM12", 115200, "SQ8MSX", 144_300_000, updatedColors);
    await WaitFor(() => port.ByteWrites.Length == 6);
    Assert(port.ByteWrites[5].SequenceEqual(CallsignSerialConnection.CreateColorFrame("SQ8MSX", updatedColors)),
        "Changing a color did not update the terminal.");
    display.Update("COM12", 115200, "SQ8MSX", 144_300_000, CallsignColors.White);
    await WaitFor(() => port.ByteWrites.Length == 7);
    Assert(port.ByteWrites[6].SequenceEqual(CallsignSerialConnection.CreateColorFrame("SQ8MSX", CallsignColors.White)),
        "Changing back to white did not update the terminal.");

    display.Update("COM12", 115200, "K12ABC", 7_100_000, colors);
    await WaitFor(() => port.ByteWrites.Length == 10);
    Assert(port.ByteWrites[7].SequenceEqual(CallsignSerialConnection.CreateFrame("K12ABC"))
        && port.ByteWrites[8].SequenceEqual(CallsignSerialConnection.CreateColorFrame("K12ABC", colors)),
        "Changed callsign was not followed by its color frame.");
    display.RequestResend();
    await WaitFor(() => port.ByteWrites.Length == 14);
    Assert(port.ByteWrites[10].SequenceEqual(CallsignSerialConnection.CreateFrame("K12ABC"))
        && port.ByteWrites[11].SequenceEqual(CallsignSerialConnection.CreateColorFrame("K12ABC", colors)),
        "Resending a callsign did not restore its colors.");
    SerialPort.AvailablePorts = Array.Empty<string>();
    display.Update("COM12", 115200, "K12ABC", 7_100_000, colors);
    await WaitFor(() => !port.IsOpen);
    SerialPort.AvailablePorts = new[] { "COM12" };
    display.Update("COM12", 115200, "K12ABC", 7_100_000, colors);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, port) && SerialPort.Last.ByteWrites.Length == 5);
    Assert(SerialPort.Last.ByteWrites[1].SequenceEqual(CallsignSerialConnection.CreateFrame("K12ABC"))
        && SerialPort.Last.ByteWrites[2].SequenceEqual(CallsignSerialConnection.CreateColorFrame("K12ABC", colors)),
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
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && SerialPort.Last.ByteWrites.Length == 5);
    var terminal = SerialPort.Last;
    Assert(terminal.ByteWrites[1].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && terminal.ByteWrites[2].SequenceEqual(CallsignSerialConnection.CreateColorFrame("K1ABC", colors))
        && terminal.ByteWrites[3].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("40m SSB"))
        && terminal.ByteWrites[4].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(frequencyColor)),
        "ADIF terminal data or its configured colors were not sent.");
    display.Update("COM12", 115200, "K1ABC", null, colors, frequencyColor, "20m FT8");
    await WaitFor(() => terminal.ByteWrites.Length == 6);
    Assert(terminal.ByteWrites[5].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("20m FT8")),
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
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && SerialPort.Last.ByteWrites.Length == 5);
    var terminal = SerialPort.Last;
    Assert(terminal.ByteWrites[1].SequenceEqual(CallsignSerialConnection.CreateFrame("40M"))
        && terminal.ByteWrites[2].SequenceEqual(CallsignSerialConnection.CreateColorFrame("40M", tuneColors))
        && terminal.ByteWrites[3].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("7.100 000 MHz"))
        && terminal.ByteWrites[4].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(tuneFrequency)),
        "TUNE text, frequency, or their independent colors were not sent.");
    display.Update("COM12", 115200, "K1ABC", 7_200_000, normalColors, normalFrequency);
    await WaitFor(() => terminal.ByteWrites.Length == 9);
    Assert(terminal.ByteWrites[5].SequenceEqual(CallsignSerialConnection.CreateFrame("K1ABC"))
        && terminal.ByteWrites[6].SequenceEqual(CallsignSerialConnection.CreateColorFrame("K1ABC", normalColors))
        && terminal.ByteWrites[7].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_200_000))
        && terminal.ByteWrites[8].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(normalFrequency)),
        "A callsign did not replace TUNE with its own colors.");
    display.Update("COM12", 115200, "40M", 7_100_500, tuneColors, tuneFrequency, "7.100 500 MHz");
    await WaitFor(() => terminal.ByteWrites.Length == 13);
    Assert(terminal.ByteWrites[9].SequenceEqual(CallsignSerialConnection.CreateFrame("40M"))
        && terminal.ByteWrites[10].SequenceEqual(CallsignSerialConnection.CreateColorFrame("40M", tuneColors))
        && terminal.ByteWrites[11].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("7.100 500 MHz"))
        && terminal.ByteWrites[12].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(tuneFrequency))
        && terminal.ByteWrites.All(frame => frame[2] != 3),
        "Returning to TUNE did not restore its colors or unexpectedly cleared the display.");
    display.Update("COM12", 115200, "70CM", 435_000_000, tuneColors, tuneFrequency, "435.000 000 MHz");
    await WaitFor(() => terminal.ByteWrites.Length == 16);
    Assert(terminal.ByteWrites[13].SequenceEqual(CallsignSerialConnection.CreateFrame("70CM"))
        && terminal.ByteWrites[14].SequenceEqual(CallsignSerialConnection.CreateColorFrame("70CM", tuneColors))
        && terminal.ByteWrites[14][3] == 4 && terminal.ByteWrites[14].Skip(4).Take(4).All(color => color == 0x1F)
        && terminal.ByteWrites[15].SequenceEqual(CallsignSerialConnection.CreateFrequencyTextFrame("435.000 000 MHz")),
        "Changing bands did not preserve the label case, color, and frequency.");
    display.Dispose();
    Assert(terminal.ByteWrites.Last()[2] == 3, "Shutdown did not clear the TUNE display.");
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
    await WaitFor(() => SerialPort.Last is { IsOpen: true } && SerialPort.Last.ByteWrites.Length == 4);
    var port = SerialPort.Last;
    Assert(port.ByteWrites[3].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(red)),
        "The selected frequency color was not sent on connection.");
    display.Update("COM12", 115200, "K1ABC", 7_100_000, frequencyColor: green);
    await WaitFor(() => port.ByteWrites.Length == 5);
    Assert(port.ByteWrites[4].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(green)),
        "Changing only the frequency color did not send its frame.");
    display.Update("COM12", 115200, "K2ABC", 7_200_000, frequencyColor: green);
    await WaitFor(() => port.ByteWrites.Length == 7);
    Assert(port.ByteWrites[5].SequenceEqual(CallsignSerialConnection.CreateFrame("K2ABC"))
        && port.ByteWrites[6].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_200_000)),
        "Changing the callsign and frequency unexpectedly reset the frequency color.");
    display.Update("COM12", 115200, null, null, frequencyColor: green);
    await WaitFor(() => port.ByteWrites.Length == 9);
    display.Update("COM12", 115200, null, null, frequencyColor: red);
    await WaitFor(() => port.ByteWrites.Length == 10);
    Assert(port.ByteWrites[9].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(red)),
        "Changing TUNE frequency color did not send its frame.");
    display.Update("COM12", 115200, "K2ABC", 7_200_000, frequencyColor: red);
    await WaitFor(() => port.ByteWrites.Length == 12);
    Assert(port.ByteWrites[10].SequenceEqual(CallsignSerialConnection.CreateFrame("K2ABC"))
        && port.ByteWrites[11].SequenceEqual(CallsignSerialConnection.CreateFrequencyFrame(7_200_000)),
        "The callsign and frequency were not restored after TUNE.");
    SerialPort.AvailablePorts = Array.Empty<string>();
    display.Update("COM12", 115200, "K2ABC", 7_200_000, frequencyColor: green);
    await WaitFor(() => !port.IsOpen);
    SerialPort.AvailablePorts = new[] { "COM12" };
    display.Update("COM12", 115200, "K2ABC", 7_200_000, frequencyColor: green);
    await WaitFor(() => !ReferenceEquals(SerialPort.Last, port) && SerialPort.Last.ByteWrites.Length == 4);
    var reconnected = SerialPort.Last;
    Assert(reconnected.ByteWrites[3].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(green)),
        "The frequency color was not restored after reconnecting.");
    display.Update("COM12", 115200, "K2ABC", 7_200_000, frequencyColor: FrequencyColor.Default);
    await WaitFor(() => reconnected.ByteWrites.Length == 5);
    Assert(reconnected.ByteWrites[4].SequenceEqual(CallsignSerialConnection.CreateFrequencyColorFrame(FrequencyColor.Default)),
        "Restoring the default frequency color did not send its frame.");
    display.Update(null, 115200, null, null);
    await WaitFor(() => !reconnected.IsOpen);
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
    System.IO.File.Delete(path);
    System.IO.Directory.Delete(System.IO.Path.GetDirectoryName(path)!);
}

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
            if (frame == "PL;") _ = port.Inject("PL000;");
        };
        await Task.Run(() => connection.SetProcessorLevel(0));
        Assert(port.Writes.TakeLast(2).SequenceEqual(new[] { "PR00;", "PL;" }),
            "PROC OFF did not use the observed switch value followed by a level readback.");
        await WaitFor(() => { lock (received) return received.Contains("PL000"); });

        port.AfterWrite = frame =>
        {
            if (frame == "PL;") _ = port.Inject("PL050;");
        };
        try
        {
            await Task.Run(() => connection.SetProcessorLevel(0));
            throw new InvalidOperationException("Unapplied PROC OFF was accepted.");
        }
        catch (System.IO.InvalidDataException) { }
        await WaitFor(() => { lock (received) return received.Contains("PL050"); });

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
    var (connection, port, _) = Create();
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
        Assert(CatSerialConnection.TryParseVfoMemoryMode("VM111", out var memoryVfo, out var isMemory)
            && memoryVfo == 1 && isMemory,
            "A SUB Memory-mode Auto Information frame was not parsed.");
        Assert(!CatSerialConnection.TryParseVfoMemoryMode("VM012", out _, out _),
            "An unsupported VFO/Memory mode was accepted.");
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
    var (connection, port, _) = Create();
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
    using var connection = new CatSerialConnection();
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
    using var connection = new CatSerialConnection();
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
    var (connection, port, _) = Create();
    using (connection)
    using (var cancellation = new CancellationTokenSource())
    {
        var meter = Task.Run(() => connection.RequestTransmitMeterReading(4, cancellation.Token));
        await WaitFor(() => port.Writes.Contains("RM4;"));
        cancellation.Cancel();
        var next = Task.Run(() => connection.SetAudioGain(0, 42));
        await Task.Delay(50);
        Assert(!port.Writes.Contains("AG0042;"), "Cancellation released an unanswered request.");
        _ = port.Inject("RM4001000;");
        await Task.WhenAll(meter, next);
        Assert(port.Writes.Contains("AG0042;"), "A command did not continue after the meter response.");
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

        var malformed = Task.Run(connection.ReadFuncKnobFunction);
        await WaitFor(() => port.Writes.Length == initialWriteCount + 2);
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
        var meter = Task.Run(() => connection.RequestTransmitMeterReading(4, CancellationToken.None));
        await WaitFor(() => port.Writes.Contains("RM4;"));
        var function = Task.Run(connection.ReadFuncKnobFunction);
        _ = port.Inject("RM5002000;");
        await Task.Delay(50);
        Assert(!port.Writes.Contains("SF0;") && !meter.IsCompleted, "An unrelated meter response released the query.");
        _ = port.Inject("RM4001000;");
        await meter;
        await WaitFor(() => port.Writes.Contains("SF0;"));
        _ = port.Inject("SF01;");
        Assert(await function == 1, "The FUNC query did not receive its response.");
        lock (received)
        {
            Assert(received.Contains("RM4001000") && !received.Contains("RM5002000"), "Unexpected meter dispatch.");
        }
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
        connection.SetAudioGain(0, 10);
        Assert(port.Writes.Contains("AG0010;"), "A setting command was blocked after a single timeout.");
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

Console.WriteLine("CAT command sequencing checks passed.");

sealed class UnpumpedSynchronizationContext : SynchronizationContext
{
    public override void Post(SendOrPostCallback d, object? state) { }
}
