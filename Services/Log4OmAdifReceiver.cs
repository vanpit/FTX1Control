using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace FTX1Control.Services;

internal sealed record Log4OmAdifContact(string Callsign, string FrequencyText);

internal sealed class Log4OmAdifReceiver : IDisposable
{
    private readonly UdpClient _udp;
    private readonly CancellationTokenSource _cancellation = new();
    private readonly Task _worker;

    public Log4OmAdifReceiver(int port, Action<Log4OmAdifContact> received, Action<Exception> failed)
    {
        _udp = new UdpClient(AddressFamily.InterNetwork);
        var bound = false;
        try
        {
            _udp.Client.ExclusiveAddressUse = true;
            _udp.Client.Bind(new IPEndPoint(IPAddress.Loopback, port));
            bound = true;
        }
        finally
        {
            if (!bound) _udp.Dispose();
        }
        _worker = ReceiveAsync(received, failed);
    }

    private async Task ReceiveAsync(Action<Log4OmAdifContact> received, Action<Exception> failed)
    {
        try
        {
            while (true)
            {
                var datagram = await _udp.ReceiveAsync(_cancellation.Token).ConfigureAwait(false);
                var text = Encoding.Latin1.GetString(datagram.Buffer);
                if (TryParse(text, out var contact))
                    received(contact!);
                else
                    Trace.TraceWarning("Ignored invalid or incomplete Log4OM ADIF datagram.");
            }
        }
        catch (OperationCanceledException) when (_cancellation.IsCancellationRequested) { }
        catch (ObjectDisposedException) when (_cancellation.IsCancellationRequested) { }
        catch (SocketException exception)
        {
            failed(exception);
        }
    }

    internal static bool TryParse(string adif, out Log4OmAdifContact? contact)
    {
        contact = null;
        string? callsign = null, band = null, mode = null;
        var index = 0;
        while (index < adif.Length)
        {
            var start = adif.IndexOf('<', index);
            if (start < 0) break;
            var end = adif.IndexOf('>', start + 1);
            if (end < 0) return false;
            var tag = adif.Substring(start + 1, end - start - 1);
            index = end + 1;
            if (tag.Equals("EOH", StringComparison.OrdinalIgnoreCase))
            {
                callsign = band = mode = null;
                continue;
            }
            if (tag.Equals("EOR", StringComparison.OrdinalIgnoreCase))
            {
                if (callsign is null || band is null || mode is null) return false;
                var frequency = band + " " + mode;
                if (callsign.Length is < 1 or > 16 || frequency.Length > 255
                    || !IsCallsign(callsign) || !IsDisplayText(band) || !IsDisplayText(mode))
                    return false;
                contact = new Log4OmAdifContact(callsign.ToUpperInvariant(), frequency);
                return true;
            }
            var parts = tag.Split(':');
            if (parts.Length is < 2 or > 3
                || !int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var length)
                || length < 0 || length > adif.Length - index)
                return false;
            var value = adif.Substring(index, length);
            index += length;
            if (parts[0].Equals("CALL", StringComparison.OrdinalIgnoreCase)) callsign = value;
            else if (parts[0].Equals("BAND", StringComparison.OrdinalIgnoreCase)) band = value;
            else if (parts[0].Equals("MODE", StringComparison.OrdinalIgnoreCase)) mode = value;
        }
        return false;
    }

    private static bool IsCallsign(string value)
    {
        foreach (var character in value.ToUpperInvariant())
            if (!(character is >= 'A' and <= 'Z' or >= '0' and <= '9' or '/' or '-')) return false;
        return true;
    }

    private static bool IsDisplayText(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return false;
        foreach (var character in value)
            if (character is < ' ' or > '~') return false;
        return true;
    }

    public void Dispose()
    {
        _cancellation.Cancel();
        _udp.Dispose();
        _worker.GetAwaiter().GetResult();
        _cancellation.Dispose();
    }
}
