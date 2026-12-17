using System;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;

namespace FTX1Control.Services;

internal static class Log4OmRemoteControl
{
    public static async Task SetCallsignAsync(Log4OmSettings settings, string callsign)
    {
        await SendAsync(settings, "SetCallsign", callsign);
    }

    public static async Task<bool> IsAliveAsync(Log4OmSettings settings)
    {
        try
        {
            await SendAsync(settings, "Alive", null);
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (SocketException exception) when (exception.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionRefused)
        {
            return false;
        }
    }

    private static async Task SendAsync(Log4OmSettings settings, string message, string? callsign)
    {
        var id = Guid.NewGuid();
        var request = new XElement("RemoteControlRequest",
            new XElement("MessageId", id),
            new XElement("RemoteControlMessage", message));
        if (callsign is not null)
            request.Add(new XElement("Callsign", callsign));
        var payload = Encoding.UTF8.GetBytes(request.ToString(SaveOptions.DisableFormatting));

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var addresses = await Dns.GetHostAddressesAsync(settings.Host.Trim('[', ']'), timeout.Token);
        var address = addresses.FirstOrDefault(candidate => candidate.AddressFamily == AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault(candidate => candidate.AddressFamily == AddressFamily.InterNetworkV6)
            ?? throw new SocketException((int)SocketError.HostNotFound);
        using var udp = new UdpClient(address.AddressFamily);
        udp.Connect(new IPEndPoint(address, settings.Port));
        await udp.SendAsync(payload, timeout.Token);

        while (true)
        {
            var response = await udp.ReceiveAsync(timeout.Token);
            XElement root;
            try
            {
                root = XElement.Parse(Encoding.UTF8.GetString(response.Buffer));
            }
            catch (XmlException exception)
            {
                throw new InvalidDataException("Invalid Log4OM response.", exception);
            }

            if (!Guid.TryParse((string?)root.Element("MessageId"), out var responseId) || responseId != id)
            {
                continue;
            }

            if (root.Name != "RemoteControlResponse"
                || (string?)root.Element("RemoteControlMessage") != message
                || !bool.TryParse((string?)root.Element("Done"), out var done))
            {
                throw new InvalidDataException("Invalid Log4OM response.");
            }

            if (!done)
            {
                throw new InvalidOperationException((string?)root.Element("ErrorMessage") ?? "Log4OM rejected the request.");
            }

            return;
        }
    }
}
