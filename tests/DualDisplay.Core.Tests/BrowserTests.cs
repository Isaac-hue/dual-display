using System.Net;
using System.Net.WebSockets;
using System.Text;
using DualDisplay.Core.Browser;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Video;
using Xunit;

namespace DualDisplay.Core.Tests;

public class BrowserTests
{
    [Fact]
    public void AcceptKey_MatchesRfcExample()
    {
        Assert.Equal("s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", WebSocketFrames.AcceptKey("dGhlIHNhbXBsZSBub25jZQ=="));
    }

    [Fact]
    public void Frame_UsesExtendedLengthForLargePayloads()
    {
        Assert.Equal(new byte[] { 0x82, 3, 1, 2, 3 }, WebSocketFrames.Frame(WebSocketFrames.OpBinary, [1, 2, 3]));
        Assert.Equal(126, WebSocketFrames.Frame(WebSocketFrames.OpBinary, new byte[300])[1]);
        Assert.Equal(127, WebSocketFrames.Frame(WebSocketFrames.OpBinary, new byte[70_000])[1]);
    }

    [Fact]
    public void CodecString_ComesFromSps()
    {
        byte[] keyframe = [0, 0, 0, 1, 0x09, 0xF0, 0, 0, 0, 1, 0x67, 0x64, 0x00, 0x28, 0xAC, 0, 0, 1, 0x65];
        Assert.Equal("avc1.640028", H264Info.CodecString(keyframe));
    }

    [Theory]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 14_5) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/17.5 Safari/605.1.15", "Mac", "Safari")]
    [InlineData("Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/126.0 Safari/537.36 Edg/126.0", "Windows PC", "Edge")]
    [InlineData("Mozilla/5.0 (SMART-TV; Linux; Tizen 6.5) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/85.0 TV Safari/537.36", "Smart TV", "Chrome")]
    public void UserAgent_GivesAReadableDeviceName(string ua, string device, string browser)
    {
        Assert.Equal((device, browser), BrowserViewer.DescribeUserAgent(ua));
    }

    [Fact]
    public async Task Host_ServesTheViewerPage()
    {
        await using var host = new BrowserReceiverHost(IPAddress.Loopback, 0);
        host.Start();
        using var http = new HttpClient();

        var html = await http.GetStringAsync($"http://127.0.0.1:{host.Port}/");

        Assert.Contains("MediaSource", html);
        Assert.Contains("Dual Display", html);
    }

    /// <summary>
    /// A browser opens the page, shows up as a viewer named after its device, and once connected receives
    /// start, config and then H.264 frames that decode to a valid video.
    /// </summary>
    [RequiresFfmpegFact]
    public async Task Viewer_ReceivesPlayableStream()
    {
        await using var host = new BrowserReceiverHost(IPAddress.Loopback, 0) { NameResolver = _ => "Living room Mac" };
        host.Start();
        var joined = new TaskCompletionSource<BrowserViewer>();
        host.ViewerJoined += v => joined.TrySetResult(v);

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Port}/ws"), CancellationToken.None);
        var viewer = await joined.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal("Living room Mac", viewer.Receiver.Name);

        var capture = new MirrorEngineTests.FakeCapture();
        var encoder = new FfmpegEncoder(FfmpegLocator.FindFfmpeg()!, "libx264");
        await using var engine = new MirrorEngine(() => capture, () => encoder);
        await engine.AddAsync(new BrowserSink(viewer));

        // Frames go straight to the encoder: the fake capture has no pixels for ffmpeg.
        // The last frame stays inside the encoder until the next one arrives, so expect 29 of 30.
        var messages = ReceiveAsync(socket, frames: 29); // init + 28 fragments
        for (var i = 0; i < 30; i++) encoder.Submit(TestMedia.Frame(i));
        var (texts, frames) = await messages.WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("""{"type":"start"}""", texts[0]);
        Assert.StartsWith("""{"type":"config","mime":"video/mp4; codecs=\"avc1.""", texts[1]);
        Assert.Equal(0, frames[0][0]); // init segment
        Assert.All(frames.Skip(1), f => Assert.Equal(1, f[0]));

        // The init segment plus fragments, concatenated, must be a valid MP4 that ffprobe can decode.
        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-{Guid.NewGuid():N}.mp4");
        try
        {
            await File.WriteAllBytesAsync(path, frames.SelectMany(f => f.Skip(1)).ToArray());
            Assert.Equal("h264,320,240,28", TestMedia.Probe(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task ClosingThePage_RemovesTheViewer()
    {
        await using var host = new BrowserReceiverHost(IPAddress.Loopback, 0);
        host.Start();
        var left = new TaskCompletionSource<BrowserViewer>();
        host.ViewerLeft += v => left.TrySetResult(v);

        using (var socket = new ClientWebSocket())
        {
            await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Port}/ws"), CancellationToken.None);
            await MirrorEngineTests.WaitUntil(() => host.Viewers.Count == 1);
            await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", CancellationToken.None);
        }

        var viewer = await left.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(viewer.IsConnected);
        Assert.Empty(host.Viewers);
    }

    private static async Task<(List<string> Texts, List<byte[]> Frames)> ReceiveAsync(ClientWebSocket socket, int frames)
    {
        var texts = new List<string>();
        var binaries = new List<byte[]>();
        var buffer = new byte[4 << 20];
        while (binaries.Count < frames)
        {
            var length = 0;
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(length), CancellationToken.None);
                length += result.Count;
            } while (!result.EndOfMessage);

            if (result.MessageType == WebSocketMessageType.Text) texts.Add(Encoding.UTF8.GetString(buffer, 0, length));
            else binaries.Add(buffer[..length]);
        }
        return (texts, binaries);
    }
}

public class Fmp4MuxerTests
{
    [Fact]
    public void SplitNals_HandlesThreeAndFourByteStartCodes()
    {
        byte[] data = [0, 0, 0, 1, 0x09, 0xF0, 0, 0, 1, 0x67, 0x64, 0, 0, 0, 1, 0x65, 0xAA];
        var nals = Fmp4Muxer.SplitNals(data);
        Assert.Equal(3, nals.Count);
        Assert.Equal<byte[]>([0x67, 0x64], nals[1]);
        Assert.Equal<byte[]>([0x65, 0xAA], nals[2]);
    }

    [Fact]
    public void Fragment_DataOffsetPointsAtTheSample()
    {
        byte[] frame = [0, 0, 0, 1, 0x09, 0xF0, 0, 0, 0, 1, 0x41, 0x11, 0x22];
        var fragment = new Fmp4Muxer().Fragment(frame, 0, 3000, isKeyFrame: false);

        var moofSize = System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(fragment);
        Assert.Equal("mdat", System.Text.Encoding.ASCII.GetString(fragment, moofSize + 4, 4));
        // AUD dropped; the slice is stored with a 4-byte length prefix.
        Assert.Equal<byte[]>([0, 0, 0, 3, 0x41, 0x11, 0x22], fragment[(moofSize + 8)..]);
    }

    [RequiresFfmpegFact]
    public void MuxedFile_IsReadByFfprobe()
    {
        var packets = TestMedia.EncodeFrames(30);
        var muxer = new Fmp4Muxer();
        var bytes = new List<byte>(Fmp4Muxer.InitSegment(packets[0].Data.Span, 320, 240)!);
        foreach (var p in packets) bytes.AddRange(muxer.Fragment(p.Data.Span, (long)(p.Timestamp.TotalSeconds * Fmp4Muxer.Timescale), 3000, p.IsKeyFrame));

        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-{Guid.NewGuid():N}.mp4");
        try
        {
            File.WriteAllBytes(path, bytes.ToArray());
            Assert.Equal("h264,320,240,30", TestMedia.Probe(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
