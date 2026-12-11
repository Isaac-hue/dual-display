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

    /// <summary>
    /// The full browser path end to end: once a viewer is connected, BrowserSink sends a playable video track
    /// and an AAC audio track, and a mid-stream quality change (OnStreamReset) re-sends a fresh video init so the
    /// page can rebuild its player instead of freezing on a broken timeline. Reassembles the real wire bytes and
    /// checks each track decodes with ffprobe.
    /// </summary>
    [RequiresFfmpegFact]
    public async Task Viewer_GetsVideoAndAudio_AndReinitsOnAQualitySwitch()
    {
        await using var host = new BrowserReceiverHost(IPAddress.Loopback, 0);
        host.Start();
        var joined = new TaskCompletionSource<BrowserViewer>();
        host.ViewerJoined += v => joined.TrySetResult(v);

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Port}/ws"), CancellationToken.None);
        var viewer = await joined.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var video = TestMedia.EncodeFrames(20);
        var audio = TestMedia.EncodeAudio(seconds: 0.5);
        var sink = new BrowserSink(viewer);
        await sink.ConnectAsync(CancellationToken.None);

        foreach (var p in video) await sink.SendAsync(p, CancellationToken.None);
        foreach (var a in audio) await sink.SendAudioAsync(a, CancellationToken.None);
        sink.OnStreamReset();                                   // the quality switch: encoders restart at time zero
        foreach (var p in video) await sink.SendAsync(p, CancellationToken.None);

        var (texts, frames) = await DrainAsync(socket, TimeSpan.FromSeconds(5));

        // Control messages: start, a video config, an audio config, then a second video config after the reset.
        Assert.Equal("""{"type":"start"}""", texts[0]);
        Assert.Equal(2, texts.Count(t => t.Contains("\"config\"")));
        Assert.Contains(texts, t => t.Contains("audioConfig"));

        // Two video init segments (type 0) — one per stream — prove the reset re-initialised the player.
        var videoInits = frames.Select((f, i) => (f, i)).Where(x => x.f[0] == 0).Select(x => x.i).ToList();
        Assert.Equal(2, videoInits.Count);
        Assert.Contains(frames, f => f[0] == 2); // one audio init segment

        // First video stream (its init + fragments up to the second init) must decode as H.264.
        var firstVideo = frames.Skip(videoInits[0]).Take(videoInits[1] - videoInits[0]).Where(f => f[0] is 0 or 1);
        await ProbeTrackAsync(firstVideo, "h264");
        // The audio init + its fragments must decode as AAC.
        var audioTrack = frames.Where(f => f[0] is 2 or 3);
        await ProbeTrackAsync(audioTrack, "aac");
    }

    /// <summary>
    /// Sound must sit on the same media timeline as the picture. The sink drops audio until the first video
    /// keyframe, so the first audio frame it forwards is already into the stream; it must be placed at that
    /// true offset (measured from the shared video start), not collapsed back to zero — otherwise the audio
    /// plays out of sync with the picture, which is the lag heard on the iPad.
    /// </summary>
    [RequiresFfmpegFact]
    public async Task Audio_IsPlacedOnTheVideoTimeline_NotItsOwnZero()
    {
        await using var host = new BrowserReceiverHost(IPAddress.Loopback, 0);
        host.Start();
        var joined = new TaskCompletionSource<BrowserViewer>();
        host.ViewerJoined += v => joined.TrySetResult(v);

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Port}/ws"), CancellationToken.None);
        var viewer = await joined.Task.WaitAsync(TimeSpan.FromSeconds(5));

        const int sampleRate = 48000;
        var offset = TimeSpan.FromMilliseconds(300); // audio produced before the first video keyframe is dropped
        var video = TestMedia.EncodeFrames(20);
        var audio = TestMedia.EncodeAudio(seconds: 0.3, sampleRate: sampleRate)
            .Select(a => new EncodedAudio(a.Data, a.Timestamp + offset)).ToList();

        var sink = new BrowserSink(viewer);
        await sink.ConnectAsync(CancellationToken.None);
        foreach (var p in video) await sink.SendAsync(p, CancellationToken.None); // video starts the shared timeline at 0
        foreach (var a in audio) await sink.SendAudioAsync(a, CancellationToken.None);

        var (_, frames) = await DrainAsync(socket, TimeSpan.FromSeconds(5));

        var firstAudioFragment = frames.First(f => f[0] == 3);
        var baseMediaDecodeTime = (long)ReadTfdtBaseTime(firstAudioFragment);

        // The first forwarded audio frame is ~300 ms in, so it must land near 0.3 s on the timeline, not at 0.
        var expected = (long)(offset.TotalSeconds * sampleRate); // 14400 samples
        Assert.True(Math.Abs(baseMediaDecodeTime - expected) <= 1024,
            $"audio placed at {baseMediaDecodeTime}, expected ~{expected} (one AAC frame tolerance)");
    }

    /// <summary>Reads the 64-bit baseMediaDecodeTime out of a fragment's tfdt box.</summary>
    private static ulong ReadTfdtBaseTime(byte[] fragment)
    {
        for (var i = 0; i + 16 <= fragment.Length; i++)
        {
            if (fragment[i] != (byte)'t' || fragment[i + 1] != (byte)'f' || fragment[i + 2] != (byte)'d' || fragment[i + 3] != (byte)'t') continue;
            var p = i + 8; // skip the "tfdt" fourcc (4) + version (1) + flags (3)
            ulong value = 0;
            for (var b = 0; b < 8; b++) value = (value << 8) | fragment[p + b];
            return value;
        }
        throw new InvalidOperationException("no tfdt box in the audio fragment");
    }

    private static async Task ProbeTrackAsync(IEnumerable<byte[]> messages, string expectedCodec)
    {
        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-{Guid.NewGuid():N}.mp4");
        try
        {
            await File.WriteAllBytesAsync(path, messages.SelectMany(f => f.Skip(1)).ToArray());
            Assert.Contains(expectedCodec, TestMedia.ProbeCodecs(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Reads every queued message until the stream goes briefly idle or the overall budget runs out.</summary>
    private static async Task<(List<string> Texts, List<byte[]> Frames)> DrainAsync(ClientWebSocket socket, TimeSpan budget)
    {
        var texts = new List<string>();
        var binaries = new List<byte[]>();
        var buffer = new byte[4 << 20];
        var deadline = DateTime.UtcNow + budget;
        while (DateTime.UtcNow < deadline)
        {
            using var idle = new CancellationTokenSource(TimeSpan.FromMilliseconds(600));
            var length = 0;
            try
            {
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(length), idle.Token);
                    length += result.Count;
                } while (!result.EndOfMessage);

                if (result.MessageType == WebSocketMessageType.Text) texts.Add(Encoding.UTF8.GetString(buffer, 0, length));
                else binaries.Add(buffer[..length]);
            }
            catch (OperationCanceledException) { break; } // no more messages arriving
        }
        return (texts, binaries);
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

    [Fact]
    public async Task WebSocketFrames_RejectsOverflowing64BitPayloadLength()
    {
        // FIN + binary opcode (0x82), masked + 64-bit extended length (0xFF), followed by 0x8000_0000_0000_0010
        // which overflows to a negative signed long if unchecked.
        byte[] malicious = [0x82, 0xFF, 0x80, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x10, 1, 2, 3, 4];
        using var stream = new MemoryStream(malicious);

        var frame = await WebSocketFrames.ReadAsync(stream, CancellationToken.None);
        Assert.Null(frame);
    }

    [Fact]
    public async Task HttpHeaderReader_PreservesPipelinedRequestsAndTrailingBytes()
    {
        var bytes = Encoding.ASCII.GetBytes(
            "GET /live.m3u8 HTTP/1.1\r\nHost: localhost\r\n\r\n" +
            "GET /seg0.ts HTTP/1.1\r\nHost: localhost\r\n\r\n" +
            "TAIL");
        using var stream = new MemoryStream(bytes);
        var reader = new HttpHeaderReader(stream);

        var first = await reader.ReadAsync(CancellationToken.None);
        var second = await reader.ReadAsync(CancellationToken.None);
        Assert.Equal("/live.m3u8", first?.Path);
        Assert.Equal("/seg0.ts", second?.Path);

        using var tailReader = new StreamReader(reader.AsStream(), Encoding.ASCII);
        Assert.Equal("TAIL", await tailReader.ReadToEndAsync());
    }

    [RequiresFfmpegFact]
    public async Task Viewer_ReinitsAutomatically_WhenResolutionChangesMidStream()
    {
        await using var host = new BrowserReceiverHost(IPAddress.Loopback, 0);
        host.Start();
        var joined = new TaskCompletionSource<BrowserViewer>();
        host.ViewerJoined += v => joined.TrySetResult(v);

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Port}/ws"), CancellationToken.None);
        var viewer = await joined.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var packets = new List<EncodedPacket>();
        using (var encoder = new FfmpegEncoder(FfmpegLocator.FindFfmpeg()!, "libx264"))
        {
            encoder.PacketReady += p => { lock (packets) packets.Add(p); };
            for (var i = 0; i < 10; i++) encoder.Submit(TestMedia.Frame(i, width: 320, height: 240));
            for (var i = 10; i < 20; i++) encoder.Submit(TestMedia.Frame(i, width: 480, height: 360));
        }

        var sink = new BrowserSink(viewer);
        await sink.ConnectAsync(CancellationToken.None);
        foreach (var p in packets) await sink.SendAsync(p, CancellationToken.None);

        var (texts, frames) = await DrainAsync(socket, TimeSpan.FromSeconds(5));
        Assert.Equal(2, texts.Count(t => t.Contains("\"config\"")));

        var inits = frames.Select((f, i) => (f, i)).Where(x => x.f[0] == 0).Select(x => x.i).ToList();
        Assert.Equal(2, inits.Count);

        var resizedStream = frames.Skip(inits[1]).Where(f => f[0] is 0 or 1);
        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-resized-{Guid.NewGuid():N}.mp4");
        try
        {
            await File.WriteAllBytesAsync(path, resizedStream.SelectMany(f => f.Skip(1)).ToArray());
            Assert.Equal("h264,480,360,10", TestMedia.Probe(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [RequiresFfmpegFact]
    public async Task AudioBeforeFirstVideoKeyframe_IsSkippedRatherThanClampedToZero()
    {
        await using var host = new BrowserReceiverHost(IPAddress.Loopback, 0);
        host.Start();
        var joined = new TaskCompletionSource<BrowserViewer>();
        host.ViewerJoined += v => joined.TrySetResult(v);

        using var socket = new ClientWebSocket();
        await socket.ConnectAsync(new Uri($"ws://127.0.0.1:{host.Port}/ws"), CancellationToken.None);
        var viewer = await joined.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var videoOffset = TimeSpan.FromMilliseconds(500);
        var video = TestMedia.EncodeFrames(10).Select(v => v with { Timestamp = v.Timestamp + videoOffset }).ToList();
        var audio = TestMedia.EncodeAudio(seconds: 0.8, sampleRate: 48000); // spans 0..800 ms (some < 500 ms, some >= 500 ms)

        var sink = new BrowserSink(viewer);
        await sink.ConnectAsync(CancellationToken.None);
        foreach (var v in video) await sink.SendAsync(v, CancellationToken.None);
        foreach (var a in audio) await sink.SendAudioAsync(a, CancellationToken.None);

        var (_, frames) = await DrainAsync(socket, TimeSpan.FromSeconds(5));
        var audioFragments = frames.Where(f => f[0] == 3).ToList();
        Assert.NotEmpty(audioFragments);

        // No two audio fragments should be stacked at tfdt == 0; timestamps must strictly advance.
        var times = audioFragments.Select(ReadTfdtBaseTime).ToList();
        Assert.True(times.Zip(times.Skip(1)).All(pair => pair.Second > pair.First));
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

    [Theory]
    [InlineData(3, 2)]  // 48 kHz, stereo
    [InlineData(4, 1)]  // 44.1 kHz, mono
    public void AdtsFrame_ReadsSampleRateIndexAndChannels(int freqIndex, int channels)
    {
        // Build an ADTS header carrying the given sample-rate index and channel config.
        byte[] frame = [0xFF, 0xF1, (byte)(0x40 | (freqIndex << 2) | (channels >> 2)), (byte)((channels & 0x03) << 6), 0, 0, 0xFC, 0xAA];
        Assert.True(AdtsFrame.TryParse(frame, out var header));
        Assert.Equal(7, header.HeaderLength);
        Assert.Equal(freqIndex, header.SampleRateIndex);
        Assert.Equal(channels, header.ChannelConfig);
    }

    /// <summary>The audio init segment plus its fragments must be an MP4 ffprobe decodes as AAC — what the second browser buffer plays.</summary>
    [RequiresFfmpegFact]
    public void AudioFmp4_IsReadByFfprobe()
    {
        var audio = TestMedia.EncodeAudio(seconds: 2.0, sampleRate: 48000, channels: 2);
        Assert.True(AdtsFrame.TryParse(audio[0].Data.Span, out var first));

        var muxer = new Fmp4Muxer();
        var bytes = new List<byte>(Fmp4Muxer.AudioInitSegment(48000, first.SampleRateIndex, first.ChannelConfig));
        foreach (var a in audio)
        {
            Assert.True(AdtsFrame.TryParse(a.Data.Span, out var header));
            var raw = a.Data.ToArray()[header.HeaderLength..];
            bytes.AddRange(muxer.AudioFragment(raw, (long)(a.Timestamp.TotalSeconds * 48000), 1024));
        }

        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-{Guid.NewGuid():N}.mp4");
        try
        {
            File.WriteAllBytes(path, bytes.ToArray());
            Assert.Contains("aac", TestMedia.ProbeCodecs(path));
        }
        finally
        {
            File.Delete(path);
        }
    }
}
