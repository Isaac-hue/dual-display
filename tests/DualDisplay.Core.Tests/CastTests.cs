using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using System.Threading.Channels;
using DualDisplay.Core.Cast;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;
using Xunit;

namespace DualDisplay.Core.Tests;

public class CastTests
{
    [Fact]
    public void CastMessage_RoundTrips()
    {
        var message = new CastMessage("sender-0", "receiver-0", CastChannel.ReceiverNamespace, """{"type":"LAUNCH","appId":"CC1AD845","requestId":1}""");

        Assert.Equal(message, CastMessage.Decode(message.Encode()));
    }

    [Fact]
    public void CastMessage_MatchesProtobufEncoding()
    {
        // protocol_version=0, source_id="a", destination_id="b", namespace="n", payload_type=0, payload_utf8="{}"
        byte[] expected = [0x08, 0x00, 0x12, 0x01, (byte)'a', 0x1A, 0x01, (byte)'b', 0x22, 0x01, (byte)'n', 0x28, 0x00, 0x32, 0x02, (byte)'{', (byte)'}'];

        Assert.Equal(expected, new CastMessage("a", "b", "n", "{}").Encode());
    }

    [Fact]
    public void Load_AsksForLiveHls()
    {
        var load = CastSink.BuildLoad(new Uri("http://192.168.0.12:5000/live.m3u8"), "abc", 7);

        Assert.Equal("LOAD", (string?)load["type"]);
        Assert.Equal("abc", (string?)load["sessionId"]);
        Assert.Equal("LIVE", (string?)load["media"]!["streamType"]);
        Assert.Equal("application/x-mpegURL", (string?)load["media"]!["contentType"]);
        Assert.Equal("http://192.168.0.12:5000/live.m3u8", (string?)load["media"]!["contentId"]);
    }

    [RequiresFfmpegFact]
    public async Task Hls_ServesPlayableSegments()
    {
        var packets = TestMedia.EncodeFrames(100); // ~3.3 s, keyframes about every half second
        await using var server = new HlsServer(IPAddress.Loopback);
        server.Start();
        foreach (var packet in packets) server.Add(packet);
        Assert.InRange(server.SegmentCount, 4, 8); // ~half-second segments over ~3.3 s

        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };
        using var response = await http.GetAsync(HlsServer.PlaylistPath);
        var playlist = await response.Content.ReadAsStringAsync();
        Assert.Equal("*", response.Headers.GetValues("Access-Control-Allow-Origin").Single());
        Assert.StartsWith("#EXTM3U", playlist);
        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:", playlist); // a live playlist carries a media sequence
        Assert.DoesNotContain("#EXT-X-ENDLIST", playlist);

        var path = Path.Combine(Path.GetTempPath(), $"hls-{Guid.NewGuid():N}.ts");
        try
        {
            await using (var file = File.Create(path))
                foreach (var line in playlist.Split('\n').Where(l => l.EndsWith(".ts", StringComparison.Ordinal)))
                    await file.WriteAsync(await http.GetByteArrayAsync("/" + line));

            var probe = TestMedia.Probe(path).Split(',');
            Assert.Equal(["h264", "320", "240"], probe[..3]);
            Assert.InRange(int.Parse(probe[3]), 60, 99);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Hls_KeepsOnlyRecentSegments()
    {
        await using var server = new HlsServer(IPAddress.Loopback);
        for (var i = 0; i <= 20; i++)
            server.Add(new EncodedPacket(new byte[] { 0, 0, 0, 1, 0x65 }, TimeSpan.FromSeconds(i), IsKeyFrame: true));

        var playlist = server.BuildPlaylist();

        Assert.Contains("#EXT-X-MEDIA-SEQUENCE:15", playlist);
        Assert.Contains("#EXT-X-START:TIME-OFFSET=-", playlist); // keep the TVs near the live edge, not 3 segments back
        Assert.Equal(5, playlist.Split('\n').Count(l => l.StartsWith("seg", StringComparison.Ordinal)));
        Assert.EndsWith("seg19.ts\n", playlist);
    }

    /// <summary>
    /// Full Cast path against a fake Chromecast: TLS + Cast V2 framing, CONNECT, LAUNCH of the Default Media Receiver,
    /// CONNECT to the app, LOAD of a playlist the fake device can actually fetch, then STOP and CLOSE on disconnect.
    /// </summary>
    [Fact]
    public async Task Sink_LaunchesMediaReceiverAndLoadsTheStream()
    {
        await using var device = new FakeCastDevice();
        var receiver = new Receiver("cast-1", "Living Room TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        var sink = new CastSink(receiver) { AdvertisedAddress = IPAddress.Loopback };

        await sink.ConnectAsync(CancellationToken.None);
        for (var i = 0; i <= CastSink.SegmentsBeforeLoad; i++)
            await sink.SendAsync(new EncodedPacket(new byte[] { 0, 0, 0, 1, 0x65, 0x88 }, TimeSpan.FromSeconds(i), IsKeyFrame: true), CancellationToken.None);

        var load = await device.WaitForAsync("LOAD");
        Assert.Equal(device.SessionId, (string?)load["sessionId"]);
        var playlist = await device.FetchedPlaylist.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("seg0.ts", playlist);

        await sink.DisposeAsync();
        Assert.Equal(device.SessionId, (string?)(await device.WaitForAsync("STOP"))["sessionId"]);
        await device.WaitForAsync("CLOSE");
        Assert.Equal(["receiver-0:CONNECT", "receiver-0:LAUNCH", $"{device.TransportId}:CONNECT", $"{device.TransportId}:LOAD", "receiver-0:STOP", "receiver-0:CLOSE"],
            device.Log.Where(l => !l.EndsWith(":PING", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task Sink_FailsWhenStoppedOnTheTv()
    {
        await using var device = new FakeCastDevice();
        var receiver = new Receiver("cast-1", "Living Room TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver) { AdvertisedAddress = IPAddress.Loopback };
        await sink.ConnectAsync(CancellationToken.None);

        await device.SendStatusAsync(withApp: false);

        await MirrorEngineTests.WaitUntil(() =>
        {
            try { sink.SendAsync(new EncodedPacket(new byte[] { 0, 0, 0, 1, 0x65 }, TimeSpan.Zero, true), CancellationToken.None); return false; }
            catch (IOException) { return true; }
        });
    }

    [Fact]
    public void CastMessage_RejectsTruncatedPayloadsAndSkipsFixedWidthFields()
    {
        // Truncated varint (continuation bit set, no following byte).
        Assert.Throws<InvalidDataException>(() => CastMessage.Decode([0x80]));

        // Length-delimited field claiming 50 bytes when only 2 remain.
        Assert.Throws<InvalidDataException>(() => CastMessage.Decode([0x12, 50, (byte)'a', (byte)'b']));

        // Unknown 32-bit fixed field (field 15, wire type 5 → 0x7D) followed by source_id="ok".
        byte[] withUnknownFixed32 = [0x7D, 1, 2, 3, 4, 0x12, 0x02, (byte)'o', (byte)'k'];
        Assert.Equal("ok", CastMessage.Decode(withUnknownFixed32).SourceId);
    }

    [Fact]
    public async Task CastChannel_ClosesWithTimeout_WhenDeviceStopsAnsweringHeartbeats()
    {
        // FakeCastDevice never answers PING with PONG, so a short heartbeat window triggers timeout detection.
        await using var device = new FakeCastDevice();
        var closedError = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var channel = await CastChannel.ConnectAsync(
            "127.0.0.1",
            device.Port,
            pingInterval: TimeSpan.FromMilliseconds(40),
            heartbeatTimeout: TimeSpan.FromMilliseconds(90),
            CancellationToken.None);
        channel.Closed += ex => closedError.TrySetResult(ex);

        var error = await closedError.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.IsType<TimeoutException>(error);
    }

    [Fact]
    public async Task Hls_StartsNewSegmentImmediately_WhenResolutionChanges()
    {
        await using var server = new HlsServer(IPAddress.Loopback);
        server.Add(new EncodedPacket(new byte[] { 0, 0, 0, 1, 0x65 }, TimeSpan.FromMilliseconds(0), IsKeyFrame: true, Width: 320, Height: 240));
        // Only 100 ms later (< MinSegmentDuration = 450 ms), but resolution changed → closes first segment immediately.
        server.Add(new EncodedPacket(new byte[] { 0, 0, 0, 1, 0x65 }, TimeSpan.FromMilliseconds(100), IsKeyFrame: true, Width: 640, Height: 480));

        Assert.Equal(1, server.SegmentCount);
    }

    /// <summary>Speaks just enough Cast V2 over TLS to stand in for a Chromecast.</summary>
    private sealed class FakeCastDevice : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly X509Certificate2 _certificate = CreateCertificate();
        private readonly Channel<(string Type, JsonObject Message)> _received = Channel.CreateUnbounded<(string, JsonObject)>();
        private readonly Task _serve;
        private SslStream? _tls;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        public FakeCastDevice()
        {
            _listener.Start();
            _serve = Task.Run(ServeAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public string SessionId { get; } = "session-1";
        public string TransportId { get; } = "transport-1";
        public List<string> Log { get; } = [];
        public TaskCompletionSource<string> FetchedPlaylist { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<JsonObject> WaitForAsync(string type)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var (receivedType, message) = await _received.Reader.ReadAsync(timeout.Token);
                if (receivedType == type) return message;
            }
        }

        public Task SendStatusAsync(bool withApp, int? requestId = null)
        {
            var applications = new JsonArray();
            if (withApp)
                applications.Add(new JsonObject { ["appId"] = "CC1AD845", ["sessionId"] = SessionId, ["transportId"] = TransportId });
            return SendAsync("receiver-0", CastChannel.ReceiverNamespace,
                new JsonObject { ["type"] = "RECEIVER_STATUS", ["requestId"] = requestId ?? 0, ["status"] = new JsonObject { ["applications"] = applications } });
        }

        private async Task ServeAsync()
        {
            using var socket = await _listener.AcceptTcpClientAsync();
            _tls = new SslStream(socket.GetStream());
            await _tls.AuthenticateAsServerAsync(_certificate);
            var header = new byte[4];
            try
            {
                while (true)
                {
                    await _tls.ReadExactlyAsync(header);
                    var body = new byte[BinaryPrimitives.ReadInt32BigEndian(header)];
                    await _tls.ReadExactlyAsync(body);
                    var message = CastMessage.Decode(body);
                    var json = (JsonObject)JsonNode.Parse(message.Payload)!;
                    var type = (string)json["type"]!;
                    lock (Log) Log.Add($"{message.DestinationId}:{type}");

                    if (type == "LAUNCH") await SendStatusAsync(withApp: true, (int)json["requestId"]!);
                    if (type == "LOAD")
                    {
                        _ = Task.Run(async () =>
                        {
                            using var http = new HttpClient();
                            FetchedPlaylist.TrySetResult(await http.GetStringAsync((string)json["media"]!["contentId"]!));
                        });
                        await SendAsync(TransportId, CastChannel.MediaNamespace,
                            new JsonObject { ["type"] = "MEDIA_STATUS", ["requestId"] = (int)json["requestId"]!, ["status"] = new JsonArray() });
                    }
                    _received.Writer.TryWrite((type, json));
                }
            }
            catch (Exception ex) when (ex is IOException or EndOfStreamException or ObjectDisposedException) { }
        }

        private async Task SendAsync(string source, string ns, JsonObject message)
        {
            var body = new CastMessage(source, "sender-0", ns, message.ToJsonString()).Encode();
            var frame = new byte[4 + body.Length];
            BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
            body.CopyTo(frame, 4);
            await _writeLock.WaitAsync();
            try { await _tls!.WriteAsync(frame); }
            finally { _writeLock.Release(); }
        }

        private static X509Certificate2 CreateCertificate()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=Fake Chromecast", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
            using var certificate = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddDays(1));
            // Round-trip through PFX so Windows' TLS stack can use the private key.
            return new X509Certificate2(certificate.Export(X509ContentType.Pfx));
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            _tls?.Dispose();
            await _serve.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
            _certificate.Dispose();
        }
    }
}
