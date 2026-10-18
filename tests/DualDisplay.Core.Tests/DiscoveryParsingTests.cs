using System.Net;
using DualDisplay.Core.Discovery;
using DualDisplay.Core.Receivers;
using Xunit;

namespace DualDisplay.Core.Tests;

public class DiscoveryParsingTests
{
    [Fact]
    public void SsdpResponse_ReadsLocationAndUdn()
    {
        const string text =
            "HTTP/1.1 200 OK\r\n" +
            "CACHE-CONTROL: max-age=1800\r\n" +
            "LOCATION: http://192.168.1.40:9197/dmr\r\n" +
            "ST: urn:schemas-upnp-org:device:MediaRenderer:1\r\n" +
            "USN: uuid:0a1b2c3d-1111-2222-3333-444455556666::urn:schemas-upnp-org:device:MediaRenderer:1\r\n\r\n";

        Assert.True(SsdpResponse.TryParse(text, out var response));
        Assert.Equal(new Uri("http://192.168.1.40:9197/dmr"), response.Location);
        Assert.Equal("uuid:0a1b2c3d-1111-2222-3333-444455556666", response.Udn);
    }

    [Fact]
    public void SsdpResponse_RejectsNotifyAndMissingLocation()
    {
        Assert.False(SsdpResponse.TryParse("NOTIFY * HTTP/1.1\r\nLOCATION: http://x/\r\n\r\n", out _));
        Assert.False(SsdpResponse.TryParse("HTTP/1.1 200 OK\r\nST: foo\r\n\r\n", out _));
    }

    [Fact]
    public void DeviceDescription_ReadsFriendlyNameAndModel()
    {
        const string xml = """
            <?xml version="1.0"?>
            <root xmlns="urn:schemas-upnp-org:device-1-0">
              <device>
                <friendlyName>[TV] Living Room</friendlyName>
                <modelName>QN65Q80C</modelName>
              </device>
            </root>
            """;

        Assert.Equal(("[TV] Living Room", "QN65Q80C"), DeviceDescription.Parse(xml));
    }

    [Fact]
    public void Mdns_MapsGoogleCastTxtRecord()
    {
        var txt = new Dictionary<string, string> { ["id"] = "abc123", ["fn"] = "Bedroom TV", ["md"] = "Google TV" };

        var receiver = MdnsDiscovery.ToReceiver("Chromecast-abc._googlecast._tcp.local.", "Chromecast-abc", IPAddress.Parse("192.168.1.50"), 8009, txt);

        Assert.NotNull(receiver);
        Assert.Equal(ReceiverProtocol.GoogleCast, receiver.Protocol);
        Assert.Equal("Bedroom TV", receiver.Name);
        Assert.Equal("abc123", receiver.Id);
    }

    [Fact]
    public void Mdns_IgnoresUnknownServices()
    {
        Assert.Null(MdnsDiscovery.ToReceiver("printer._ipp._tcp.local.", "printer", IPAddress.Loopback, 631, new Dictionary<string, string>()));
    }
}
