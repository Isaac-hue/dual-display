using System.Net.Http.Headers;
using System.Security;
using System.Text;
using System.Xml.Linq;

namespace DualDisplay.Core.Dlna;

/// <summary>Tells a DLNA renderer what to play, via the UPnP AVTransport service (SOAP over HTTP).</summary>
public sealed class AvTransportClient(HttpClient http, Uri controlUrl, string serviceType)
{
    private static readonly XNamespace DeviceNs = "urn:schemas-upnp-org:device-1-0";

    public Uri ControlUrl { get; } = controlUrl;

    /// <summary>Reads the renderer's device description and finds its AVTransport control URL.</summary>
    public static async Task<AvTransportClient> CreateAsync(HttpClient http, Uri descriptionUrl, CancellationToken cancellationToken)
    {
        var xml = await http.GetStringAsync(descriptionUrl, cancellationToken).ConfigureAwait(false);
        var (controlUrl, serviceType) = FindAvTransport(xml, descriptionUrl)
            ?? throw new InvalidOperationException("This TV doesn't offer DLNA playback control (no AVTransport service).");
        return new AvTransportClient(http, controlUrl, serviceType);
    }

    internal static (Uri ControlUrl, string ServiceType)? FindAvTransport(string descriptionXml, Uri descriptionUrl)
    {
        var root = XDocument.Parse(descriptionXml).Root;
        if (root is null) return null;

        var baseText = root.Element(DeviceNs + "URLBase")?.Value.Trim();
        var baseUri = Uri.TryCreate(baseText, UriKind.Absolute, out var parsed) ? parsed : descriptionUrl;

        // The service can sit on the root device or on an embedded device.
        var service = root.Descendants(DeviceNs + "service").FirstOrDefault(s =>
            (s.Element(DeviceNs + "serviceType")?.Value ?? "").Contains(":service:AVTransport:", StringComparison.Ordinal));
        var control = service?.Element(DeviceNs + "controlURL")?.Value.Trim();
        if (service is null || string.IsNullOrEmpty(control)) return null;

        return (new Uri(baseUri, control), service.Element(DeviceNs + "serviceType")!.Value.Trim());
    }

    public Task SetUriAsync(Uri streamUrl, string title, CancellationToken cancellationToken) =>
        InvokeAsync("SetAVTransportURI",
        [
            ("InstanceID", "0"),
            ("CurrentURI", streamUrl.ToString()),
            ("CurrentURIMetaData", BuildDidl(streamUrl, title)),
        ], cancellationToken);

    public Task PlayAsync(CancellationToken cancellationToken) =>
        InvokeAsync("Play", [("InstanceID", "0"), ("Speed", "1")], cancellationToken);

    public Task StopAsync(CancellationToken cancellationToken) =>
        InvokeAsync("Stop", [("InstanceID", "0")], cancellationToken);

    private async Task InvokeAsync(string action, IReadOnlyList<(string Name, string Value)> arguments, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, ControlUrl)
        {
            Content = new StringContent(BuildEnvelope(serviceType, action, arguments), Encoding.UTF8),
        };
        request.Content.Headers.ContentType = MediaTypeHeaderValue.Parse("text/xml; charset=\"utf-8\"");
        request.Headers.TryAddWithoutValidation("SOAPACTION", $"\"{serviceType}#{action}\"");

        using var response = await http.SendAsync(request, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            throw new HttpRequestException($"TV rejected {action}: {(int)response.StatusCode} {ExtractUpnpError(body)}".Trim());
        }
    }

    internal static string BuildEnvelope(string serviceType, string action, IReadOnlyList<(string Name, string Value)> arguments)
    {
        var args = string.Concat(arguments.Select(a => $"<{a.Name}>{SecurityElement.Escape(a.Value)}</{a.Name}>"));
        return "<?xml version=\"1.0\" encoding=\"utf-8\"?>" +
               "<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\" s:encodingStyle=\"http://schemas.xmlsoap.org/soap/encoding/\">" +
               $"<s:Body><u:{action} xmlns:u=\"{serviceType}\">{args}</u:{action}></s:Body></s:Envelope>";
    }

    /// <summary>DIDL-Lite metadata. Samsung and LG sets refuse SetAVTransportURI without it.</summary>
    internal static string BuildDidl(Uri streamUrl, string title) =>
        "<DIDL-Lite xmlns=\"urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/\" xmlns:dc=\"http://purl.org/dc/elements/1.1/\" xmlns:upnp=\"urn:schemas-upnp-org:metadata-1-0/upnp/\">" +
        "<item id=\"0\" parentID=\"-1\" restricted=\"1\">" +
        $"<dc:title>{SecurityElement.Escape(title)}</dc:title>" +
        "<upnp:class>object.item.videoItem</upnp:class>" +
        $"<res protocolInfo=\"http-get:*:video/mp2t:{LiveStreamServer.DlnaProfile}\">{SecurityElement.Escape(streamUrl.ToString())}</res>" +
        "</item></DIDL-Lite>";

    private static string ExtractUpnpError(string body)
    {
        try
        {
            var doc = XDocument.Parse(body);
            var code = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "errorCode")?.Value;
            var description = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "errorDescription")?.Value;
            return code is null ? "" : $"(UPnP error {code} {description})";
        }
        catch (System.Xml.XmlException)
        {
            return "";
        }
    }
}
