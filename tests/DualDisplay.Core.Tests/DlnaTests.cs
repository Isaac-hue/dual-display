using System.Net;
using System.Net.Sockets;
using System.Text;
using DualDisplay.Core.Dlna;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;
using Xunit;

namespace DualDisplay.Core.Tests;

public class DlnaTests
{
    private const string Description = """
        <?xml version="1.0"?>
        <root xmlns="urn:schemas-upnp-org:device-1-0">
          <device>
            <friendlyName>[TV] Test</friendlyName>
            <deviceList>
              <device>
                <serviceList>
                  <service>
                    <serviceType>urn:schemas-upnp-org:service:RenderingControl:1</serviceType>
                    <controlURL>/rc</controlURL>
                  </service>
                  <service>
                    <serviceType>urn:schemas-upnp-org:service:AVTransport:1</serviceType>
                    <controlURL>upnp/control/AVTransport1</controlURL>
                  </service>
                </serviceList>
              </device>
            </deviceList>
          </device>
        </root>
        """;

    [Fact]
    public void FindsAvTransportOnEmbeddedDevice_RelativeToDescription()
    {
        var found = AvTransportClient.FindAvTransport(Description, new Uri("http://192.168.1.40:9197/dmr/desc.xml"));

        Assert.NotNull(found);
        Assert.Equal(new Uri("http://192.168.1.40:9197/dmr/upnp/control/AVTransport1"), found.Value.ControlUrl);
        Assert.Equal("urn:schemas-upnp-org:service:AVTransport:1", found.Value.ServiceType);
    }

    [Fact]
    public void SoapEnvelope_EscapesDidlMetadata()
    {
        var didl = AvTransportClient.BuildDidl(new Uri("http://10.0.0.2:5000/stream.ts"), "A & B");
        var envelope = AvTransportClient.BuildEnvelope("urn:schemas-upnp-org:service:AVTransport:1", "SetAVTransportURI", [("CurrentURIMetaData", didl)]);

        Assert.Contains("A &amp; B", didl);
        Assert.Contains("&lt;DIDL-Lite", envelope);
        Assert.Contains("<u:SetAVTransportURI xmlns:u=\"urn:schemas-upnp-org:service:AVTransport:1\">", envelope);
    }

    [Fact]
    public async Task StreamServer_StartsEachClientAtAKeyframe()
    {
        await using var server = new LiveStreamServer(IPAddress.Loopback);
        server.Start();

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("GET /stream.ts HTTP/1.1\r\nHost: x\r\n\r\n"));

        var head = await ReadUntilAsync(stream, "\r\n\r\n");
        Assert.Contains("Content-Type: video/mp2t", head);
        Assert.Contains("transferMode.dlna.org: Streaming", head);

        await WaitUntil(() => server.ClientCount == 1);
        server.Broadcast("P1"u8.ToArray(), isKeyFrame: false);
        server.Broadcast("K1"u8.ToArray(), isKeyFrame: true);
        server.Broadcast("P2"u8.ToArray(), isKeyFrame: false);

        Assert.Equal("K1P2", await ReadUntilAsync(stream, "P2"));
    }

    /// <summary>
    /// Full DLNA path against a fake TV: the sink must find AVTransport, send SetAVTransportURI and Play,
    /// and the stream the "TV" then pulls must be valid, playable H.264 MPEG-TS.
    /// </summary>
    [RequiresFfmpegFact]
    public async Task Sink_DrivesFakeTv_AndTvReceivesPlayableStream()
    {
        await using var tv = new FakeDlnaTv();
        var receiver = new Receiver("uuid:fake", "Fake TV", ReceiverProtocol.Dlna, IPAddress.Loopback, tv.Port, tv.DescriptionUrl);
        using var http = new HttpClient();
        var sink = new DlnaSink(receiver, http);

        await sink.ConnectAsync(CancellationToken.None);
        Assert.Equal(["SetAVTransportURI", "Play"], tv.Actions);
        Assert.Equal(sink.StreamUrl, tv.PlayedUri);

        var received = tv.PullStreamAsync();
        await WaitUntil(() => tv.Connected);
        foreach (var packet in TestMedia.EncodeFrames(60))
            await sink.SendAsync(packet, CancellationToken.None);
        await WaitUntil(() => sink.BytesQueued > 0 && tv.BytesReceived >= sink.BytesQueued);
        await sink.DisposeAsync();

        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-{Guid.NewGuid():N}.ts");
        try
        {
            await File.WriteAllBytesAsync(path, await received);
            Assert.Equal("h264,320,240,60", TestMedia.Probe(path));
            Assert.Contains("Stop", tv.Actions);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Sink_FailsAfterIdleTimeout_WhenTvStopsPullingStream()
    {
        await using var tv = new FakeDlnaTv();
        var receiver = new Receiver("uuid:fake", "Fake TV", ReceiverProtocol.Dlna, IPAddress.Loopback, tv.Port, tv.DescriptionUrl);
        using var http = new HttpClient();
        await using var sink = new DlnaSink(receiver, http) { IdleTimeout = TimeSpan.FromMilliseconds(120) };

        await sink.ConnectAsync(CancellationToken.None);

        // Connect briefly like a TV, then hang up.
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, sink.StreamUrl!.Port);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes($"GET {LiveStreamServer.StreamPath} HTTP/1.1\r\nHost: x\r\n\r\n"));
            _ = await ReadUntilAsync(stream, "\r\n\r\n");
        }

        // Wait past IdleTimeout with zero connected clients: SendAsync must fail so auto-reconnect triggers.
        await Task.Delay(220);
        await Assert.ThrowsAsync<IOException>(async () =>
            await sink.SendAsync(new EncodedPacket(new byte[] { 0, 0, 0, 1, 0x65 }, TimeSpan.Zero, IsKeyFrame: true), CancellationToken.None));
    }

    private static async Task<string> ReadUntilAsync(NetworkStream stream, string marker)
    {
        var text = new StringBuilder();
        var buffer = new byte[1];
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (!text.ToString().EndsWith(marker, StringComparison.Ordinal))
        {
            if (await stream.ReadAsync(buffer, timeout.Token) == 0) break;
            text.Append((char)buffer[0]);
        }
        return text.ToString();
    }

    private static async Task WaitUntil(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < deadline, "Timed out.");
            await Task.Delay(10);
        }
    }

    /// <summary>Minimal DLNA renderer: serves a description, records SOAP actions, and pulls the stream on request.</summary>
    private sealed class FakeDlnaTv : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _loop;
        private readonly List<string> _actions = [];

        public FakeDlnaTv()
        {
            Port = FreePort();
            _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
            _listener.Start();
            _loop = Task.Run(LoopAsync);
        }

        public int Port { get; }
        public string DescriptionUrl => $"http://127.0.0.1:{Port}/dmr/desc.xml";
        public IReadOnlyList<string> Actions { get { lock (_actions) return [.. _actions]; } }
        public Uri? PlayedUri { get; private set; }
        private long _bytesReceived;
        public bool Connected { get; private set; }
        public long BytesReceived => Interlocked.Read(ref _bytesReceived);

        public async Task<byte[]> PullStreamAsync()
        {
            using var http = new HttpClient();
            using var response = await http.GetAsync(PlayedUri, HttpCompletionOption.ResponseHeadersRead);
            Connected = true;
            using var body = new MemoryStream();
            try
            {
                await using var stream = await response.Content.ReadAsStreamAsync();
                var buffer = new byte[16 * 1024];
                int read;
                while ((read = await stream.ReadAsync(buffer)) > 0)
                {
                    body.Write(buffer, 0, read);
                    Interlocked.Add(ref _bytesReceived, read);
                }
            }
            catch (Exception ex) when (ex is IOException or HttpRequestException) { } // Server closed the stream.
            return body.ToArray();
        }

        private async Task LoopAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try { context = await _listener.GetContextAsync(); }
                catch (Exception) { return; }

                var response = context.Response;
                if (context.Request.HttpMethod == "GET")
                {
                    await response.OutputStream.WriteAsync(Encoding.UTF8.GetBytes(Description));
                }
                else
                {
                    var soapAction = context.Request.Headers["SOAPACTION"]!.Trim('"');
                    var action = soapAction[(soapAction.IndexOf('#') + 1)..];
                    var body = await new StreamReader(context.Request.InputStream).ReadToEndAsync();
                    if (action == "SetAVTransportURI")
                    {
                        var start = body.IndexOf("<CurrentURI>", StringComparison.Ordinal) + "<CurrentURI>".Length;
                        PlayedUri = new Uri(body[start..body.IndexOf("</CurrentURI>", StringComparison.Ordinal)]);
                    }
                    lock (_actions) _actions.Add(action);
                }
                response.Close();
            }
        }

        private static int FreePort()
        {
            var listener = new TcpListener(IPAddress.Loopback, 0);
            listener.Start();
            var port = ((IPEndPoint)listener.LocalEndpoint).Port;
            listener.Stop();
            return port;
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _loop;
            _listener.Close();
        }
    }
}
