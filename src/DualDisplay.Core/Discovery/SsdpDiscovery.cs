using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using DualDisplay.Core.Browser;
using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Discovery;

/// <summary>Finds DLNA renderers (most Samsung, LG and Sony smart TVs) with an SSDP M-SEARCH.</summary>
public sealed class SsdpDiscovery : IReceiverDiscovery, IDisposable
{
    public const string MediaRendererTarget = "urn:schemas-upnp-org:device:MediaRenderer:1";

    private static readonly IPEndPoint MulticastEndPoint = new(IPAddress.Parse("239.255.255.250"), 1900);

    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(3) };

    public async Task<IReadOnlyList<Receiver>> DiscoverAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var bindAddresses = BrowserReceiverHost.LocalNetworkAddresses();
        if (bindAddresses.Count == 0) bindAddresses = [IPAddress.Any];

        var mx = Math.Clamp((int)timeout.TotalSeconds, 1, 5);
        var request = Encoding.ASCII.GetBytes(
            "M-SEARCH * HTTP/1.1\r\n" +
            $"HOST: {MulticastEndPoint}\r\n" +
            "MAN: \"ssdp:discover\"\r\n" +
            $"MX: {mx}\r\n" +
            $"ST: {MediaRendererTarget}\r\n\r\n");

        var locations = new ConcurrentDictionary<string, SsdpResponse>(StringComparer.OrdinalIgnoreCase);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        await Task.WhenAll(bindAddresses.Select(addr => ProbeInterfaceAsync(addr, request, locations, cts.Token, cancellationToken))).ConfigureAwait(false);

        var receivers = await Task.WhenAll(locations.Values.Select(r => DescribeAsync(r, cancellationToken))).ConfigureAwait(false);
        return receivers.OfType<Receiver>().ToList();
    }

    private static async Task ProbeInterfaceAsync(
        IPAddress bindAddress,
        byte[] request,
        ConcurrentDictionary<string, SsdpResponse> locations,
        CancellationToken windowToken,
        CancellationToken callerToken)
    {
        try
        {
            using var udp = new UdpClient(AddressFamily.InterNetwork);
            udp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            udp.Client.Bind(new IPEndPoint(bindAddress, 0));
            if (!bindAddress.Equals(IPAddress.Any))
            {
                udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, bindAddress.GetAddressBytes());
            }

            await udp.SendAsync(request, MulticastEndPoint, windowToken).ConfigureAwait(false);
            while (true)
            {
                var result = await udp.ReceiveAsync(windowToken).ConfigureAwait(false);
                if (SsdpResponse.TryParse(Encoding.ASCII.GetString(result.Buffer), out var response))
                    locations.TryAdd(response.Location.ToString(), response);
            }
        }
        catch (OperationCanceledException) when (!callerToken.IsCancellationRequested)
        {
            // Search window closed.
        }
        catch (SocketException)
        {
            // Interface went down or refuses multicast; other interfaces continue.
        }
    }

    private async Task<Receiver?> DescribeAsync(SsdpResponse response, CancellationToken cancellationToken)
    {
        string? name = null, model = null;
        try
        {
            var xml = await _http.GetStringAsync(response.Location, cancellationToken).ConfigureAwait(false);
            (name, model) = DeviceDescription.Parse(xml);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or System.Xml.XmlException)
        {
            // Keep the device with a fallback name; some TVs answer SSDP but are slow to serve XML.
        }

        if (!IPAddress.TryParse(response.Location.Host, out var address)) return null;
        return new Receiver(
            Id: response.Udn ?? response.Location.ToString(),
            Name: name ?? $"DLNA renderer {address}",
            Protocol: ReceiverProtocol.Dlna,
            Address: address,
            Port: response.Location.Port,
            DescriptionUrl: response.Location.ToString(),
            Model: model);
    }

    public void Dispose() => _http.Dispose();
}

/// <summary>The useful headers of an SSDP search response.</summary>
internal sealed record SsdpResponse(Uri Location, string? SearchTarget, string? Udn)
{
    public static bool TryParse(string text, out SsdpResponse response)
    {
        response = null!;
        var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        if (lines.Length == 0 || !lines[0].StartsWith("HTTP/1.1 200", StringComparison.OrdinalIgnoreCase)) return false;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }

        if (!headers.TryGetValue("LOCATION", out var location) || !Uri.TryCreate(location, UriKind.Absolute, out var uri)) return false;

        headers.TryGetValue("ST", out var st);
        string? udn = null;
        if (headers.TryGetValue("USN", out var usn))
        {
            var sep = usn.IndexOf("::", StringComparison.Ordinal);
            udn = sep >= 0 ? usn[..sep] : usn;
        }

        response = new SsdpResponse(uri, st, udn);
        return true;
    }
}

/// <summary>Reads the UPnP device description XML served at an SSDP LOCATION.</summary>
internal static class DeviceDescription
{
    private static readonly XNamespace Ns = "urn:schemas-upnp-org:device-1-0";

    public static (string? FriendlyName, string? Model) Parse(string xml)
    {
        var device = XDocument.Parse(xml).Root?.Element(Ns + "device");
        return (device?.Element(Ns + "friendlyName")?.Value.Trim(), device?.Element(Ns + "modelName")?.Value.Trim());
    }
}
