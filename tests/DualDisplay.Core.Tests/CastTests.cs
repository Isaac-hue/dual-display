using System.Buffers.Binary;
using System.Collections.Concurrent;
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

    [Fact]
    public void CastFrameCrypto_RoundTripsAndMatchesOpenScreenNonceLayout()
    {
        byte[] key = [0x00, 0x11, 0x22, 0x33, 0x44, 0x55, 0x66, 0x77, 0x88, 0x99, 0xAA, 0xBB, 0xCC, 0xDD, 0xEE, 0xFF];
        // Tail bytes 0xFE, 0xFF force a 128-bit counter carry across blocks.
        byte[] ivMask = [0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C, 0x00, 0x00, 0xFE, 0xFF];
        const uint frameId = 0x12345678;

        // Multi-batch payload (> 256 bytes, non-block-aligned length).
        var plaintext = new byte[613];
        for (var i = 0; i < plaintext.Length; i++) plaintext[i] = (byte)((i * 37) & 0xFF);

        using var crypto = new CastFrameCrypto(key, ivMask);
        var ciphertext = crypto.Transform(frameId, plaintext);
        Assert.NotEqual(plaintext, ciphertext);
        Assert.Equal(plaintext, crypto.Transform(frameId, ciphertext));

        // Verify block 0 and block 1 against OpenScreen's exact AES-128-CTR nonce rule:
        // nonce = zeros, BE32(frameId) at bytes 8..11, XOR with ivMask, then increment 128-bit BE per block.
        using var aes = Aes.Create();
        aes.Key = key;
        var expectedNonce0 = (byte[])ivMask.Clone();
        expectedNonce0[8] ^= 0x12;
        expectedNonce0[9] ^= 0x34;
        expectedNonce0[10] ^= 0x56;
        expectedNonce0[11] ^= 0x78;
        var expectedKeystream0 = aes.EncryptEcb(expectedNonce0, PaddingMode.None);

        var expectedNonce1 = (byte[])expectedNonce0.Clone();
        expectedNonce1[15] = 0x00; // 0xFF + 1 wraps to 0x00, carrying into byte 14
        expectedNonce1[14] = 0xFF; // 0xFE + 1 = 0xFF
        var expectedKeystream1 = aes.EncryptEcb(expectedNonce1, PaddingMode.None);

        for (var i = 0; i < 16; i++)
        {
            Assert.Equal((byte)(plaintext[i] ^ expectedKeystream0[i]), ciphertext[i]);
            Assert.Equal((byte)(plaintext[16 + i] ^ expectedKeystream1[i]), ciphertext[16 + i]);
        }
    }

    [Fact]
    public void CastRtpPacketizer_SplitsLargeFramesAndSetsCastHeaderFlags()
    {
        var packetizer = new CastRtpPacketizer(CastRtpPacketizer.VideoPayloadType, senderSsrc: 500_123, maxPacketSize: 100, initialSequenceNumber: 65535);
        var payload = new byte[packetizer.MaxPayloadSize * 2 + 17];
        for (var i = 0; i < payload.Length; i++) payload[i] = (byte)(i & 0xFF);

        var datagrams = packetizer.Packetize(
            frameId: 260,
            referencedFrameId: 260,
            rtpTimestamp: 90_000,
            isKeyFrame: true,
            payload,
            newPlayoutDelayMs: 400);

        Assert.Equal(3, datagrams.Length);
        var reassembled = new List<byte>();
        for (var i = 0; i < datagrams.Length; i++)
        {
            Assert.True(datagrams[i].Length <= 100);
            Assert.True(CastRtpPacketizer.TryParse(datagrams[i], out var parsed));
            Assert.Equal(CastRtpPacketizer.VideoPayloadType, parsed.PayloadType);
            Assert.Equal(i == datagrams.Length - 1, parsed.IsLastPacket);
            Assert.Equal((ushort)(65535 + i), parsed.SequenceNumber);
            Assert.Equal(90_000u, parsed.RtpTimestamp);
            Assert.Equal(500_123u, parsed.SenderSsrc);
            Assert.True(parsed.IsKeyFrame);
            Assert.Equal((byte)(260 & 0xFF), parsed.FrameIdLow8);
            Assert.Equal((byte)(260 & 0xFF), parsed.ReferencedFrameIdLow8);
            Assert.Equal((ushort)i, parsed.PacketId);
            Assert.Equal((ushort)2, parsed.MaxPacketId);
            Assert.Equal(i == 0 ? (ushort)400 : (ushort)0, parsed.PlayoutDelayMs);
            reassembled.AddRange(parsed.EncryptedPayload);
        }
        Assert.Equal(payload, reassembled.ToArray());
    }

    [Fact]
    public void CastRtcp_BuildsSenderReport_AndParsesCompoundFeedback()
    {
        var utc = new DateTimeOffset(2026, 6, 1, 12, 0, 0, 500, TimeSpan.Zero);
        var sr = CastRtcp.BuildSenderReport(senderSsrc: 0x11223344, utc, rtpTimestamp: 0x55667788, sendPacketCount: 42, sendOctetCount: 12345);

        Assert.Equal(CastRtcp.SenderReportSize, sr.Length);
        Assert.Equal(0x80, sr[0]);
        Assert.Equal(CastRtcp.PacketTypeSenderReport, sr[1]);
        Assert.Equal(6, BinaryPrimitives.ReadUInt16BigEndian(sr.AsSpan(2, 2)));
        Assert.Equal(0x11223344u, BinaryPrimitives.ReadUInt32BigEndian(sr.AsSpan(4, 4)));
        var ntp = BinaryPrimitives.ReadUInt64BigEndian(sr.AsSpan(8, 8));
        Assert.Equal((uint)((ulong)utc.ToUnixTimeSeconds() + 2_208_988_800UL), (uint)(ntp >> 32));
        Assert.Equal(0x80000000u, (uint)(ntp & 0xFFFFFFFF)); // exactly 0.5 seconds
        Assert.Equal(0x55667788u, BinaryPrimitives.ReadUInt32BigEndian(sr.AsSpan(16, 4)));
        Assert.Equal(42u, BinaryPrimitives.ReadUInt32BigEndian(sr.AsSpan(20, 4)));
        Assert.Equal(12345u, BinaryPrimitives.ReadUInt32BigEndian(sr.AsSpan(24, 4)));

        // Compound RTCP: dummy Receiver Report (PT=201, 8 bytes) + CAST Feedback (PT=206, FMT=15) + PLI (PT=206, FMT=1).
        byte[] rr = [0x80, CastRtcp.PacketTypeReceiverReport, 0x00, 0x01, 0, 0, 0, 1];
        var castFeedback = CastRtcp.BuildCastFeedback(
            receiverSsrc: 9001,
            senderSsrc: 5001,
            checkpointFrameIdLow8: 10,
            playoutDelayMs: 400,
            lossFields:
            [
                (FrameIdLow8: 11, PacketId: 2, BitMask: 0b0000_0101), // packets 2, 3 (bit 0), 5 (bit 2)
                (FrameIdLow8: 12, PacketId: CastRtcp.AllPacketsLost, BitMask: 0),
            ]);
        byte[] pli = [0x81, CastRtcp.PacketTypePayloadSpecificFeedback, 0x00, 0x02, 0, 0, 0x23, 0x29, 0, 0, 0x13, 0x89];
        byte[] compound = [.. rr, .. castFeedback, .. pli];

        var parsed = CastRtcp.ParseCompound(compound);
        Assert.Equal(2, parsed.Count);

        var fb = parsed[0];
        Assert.False(fb.PictureLossIndicator);
        Assert.Equal(9001u, fb.ReceiverSsrc);
        Assert.Equal(5001u, fb.SenderSsrc);
        Assert.Equal((byte)10, fb.CheckpointFrameIdLow8);
        Assert.Equal((ushort)400, fb.PlayoutDelayMs);
        Assert.Equal(
            [
                new CastPacketNack(11, 2),
                new CastPacketNack(11, 3),
                new CastPacketNack(11, 5),
                new CastPacketNack(12, CastRtcp.AllPacketsLost),
            ],
            fb.Nacks);

        Assert.True(parsed[1].PictureLossIndicator);
        Assert.Equal(9001u, parsed[1].ReceiverSsrc);
        Assert.Equal(5001u, parsed[1].SenderSsrc);
    }

    [Fact]
    public void StreamingOfferAndAnswer_NegotiateVideoAndAudio()
    {
        var (offer, videoOffer, audioOffer) = CastSink.BuildStreamingOffer(seqNum: 1, includeAudio: true);

        Assert.Equal("OFFER", (string?)offer["type"]);
        Assert.Equal(1, (int?)offer["seqNum"]);
        Assert.Equal("mirroring", (string?)offer["offer"]!["castMode"]);
        Assert.NotNull(audioOffer);
        Assert.Equal(0, audioOffer.OfferIndex);
        Assert.Equal(1, videoOffer.OfferIndex);
        Assert.Equal(CastRtpPacketizer.AudioPayloadType, audioOffer.PayloadType);
        Assert.Equal(CastRtpPacketizer.VideoPayloadType, videoOffer.PayloadType);

        var streams = offer["offer"]!["supportedStreams"]!.AsArray();
        Assert.Equal(2, streams.Count);
        Assert.Equal("aac", (string?)streams[0]!["codecName"]);
        Assert.Equal("1/48000", (string?)streams[0]!["timeBase"]);
        Assert.Equal(32, ((string?)streams[0]!["aesKey"])!.Length);
        Assert.Equal("h264", (string?)streams[1]!["codecName"]);
        Assert.Equal("1/90000", (string?)streams[1]!["timeBase"]);

        // Receiver selects both audio (0) and video (1).
        var answerBoth = new JsonObject
        {
            ["type"] = "ANSWER",
            ["seqNum"] = 1,
            ["result"] = "ok",
            ["answer"] = new JsonObject
            {
                ["udpPort"] = 23456,
                ["sendIndexes"] = new JsonArray(0, 1),
                ["ssrcs"] = new JsonArray(1111, 2222),
            },
        };
        Assert.True(CastSink.TryParseStreamingAnswer(answerBoth, videoOffer, audioOffer, out var port, out var negVideo, out var negAudio, out _));
        Assert.Equal(23456, port);
        Assert.Equal(2222u, negVideo.ReceiverSsrc);
        Assert.NotNull(negAudio);
        Assert.Equal(1111u, negAudio.ReceiverSsrc);

        // Receiver selects video only -> still succeeds without audio.
        var answerVideoOnly = new JsonObject
        {
            ["type"] = "ANSWER",
            ["seqNum"] = 1,
            ["result"] = "ok",
            ["answer"] = new JsonObject
            {
                ["udpPort"] = 23457,
                ["sendIndexes"] = new JsonArray(1),
                ["ssrcs"] = new JsonArray(3333),
            },
        };
        Assert.True(CastSink.TryParseStreamingAnswer(answerVideoOnly, videoOffer, audioOffer, out port, out negVideo, out negAudio, out _));
        Assert.Equal(23457, port);
        Assert.Equal(3333u, negVideo.ReceiverSsrc);
        Assert.Null(negAudio);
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
    /// Full Cast Streaming (0F5096E8) path against a fake Android TV: TLS + LAUNCH + OFFER/ANSWER + encrypted
    /// UDP RTP packets + RTCP Sender Reports + NACK retransmission + decrypted H.264 verified by ffprobe.
    /// </summary>
    [RequiresFfmpegFact]
    public async Task Sink_StreamsNativeCast_EncryptsRtp_SendsSenderReports_AndRetransmitsOnNack()
    {
        var encoded = TestMedia.EncodeFrames(30);
        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv", "Sanctuary TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        var sink = new CastSink(receiver)
        {
            AdvertisedAddress = IPAddress.Loopback,
            SenderReportInterval = TimeSpan.FromMilliseconds(80),
        };

        await sink.ConnectAsync(CancellationToken.None);
        Assert.True(sink.UsingNativeStreaming);
        Assert.Null(sink.StreamUrl);

        foreach (var packet in encoded)
        {
            await sink.SendAsync(packet, CancellationToken.None);
            await Task.Delay(1);
        }

        // Wait for the fake TV to receive all 30 video frames and at least one RTCP Sender Report.
        await MirrorEngineTests.WaitUntil(() => device.CompletedVideoFramesCount >= encoded.Count && device.SenderReportCount >= 1);

        // Ask the sender to retransmit frame 0, packet 0 via a CAST RTCP NACK and verify it resends it.
        var initialPacketCount = device.TotalRtpPacketsReceived;
        await device.SendVideoNackAsync(checkpointFrameIdLow8: 29, nackFrameIdLow8: 0, packetId: 0);
        await MirrorEngineTests.WaitUntil(() => sink.StreamingTransport!.PacketsRetransmitted >= 1 && device.TotalRtpPacketsReceived > initialPacketCount);

        // Verify OnStreamReset keeps timestamps advancing cleanly on the next keyframe.
        sink.OnStreamReset();
        await sink.SendAsync(encoded[0] with { Timestamp = TimeSpan.Zero }, CancellationToken.None);
        await MirrorEngineTests.WaitUntil(() => device.CompletedVideoFramesCount >= encoded.Count + 1);

        // Decrypt the first 30 reassembled H.264 access units and verify ffprobe decodes them cleanly.
        var path = Path.Combine(Path.GetTempPath(), $"cast-rtp-{Guid.NewGuid():N}.h264");
        try
        {
            await using (var file = File.Create(path))
                foreach (var frame in device.DecryptVideoFrames(encoded.Count))
                    await file.WriteAsync(frame);

            var probe = TestMedia.Probe(path).Split(',');
            Assert.Equal(["h264", "320", "240"], probe[..3]);
            Assert.Equal(encoded.Count, int.Parse(probe[3]));
        }
        finally
        {
            File.Delete(path);
        }

        await sink.DisposeAsync();
        Assert.Equal(device.SessionId, (string?)(await device.WaitForAsync("STOP"))["sessionId"]);
        await device.WaitForAsync("CLOSE");
    }

    [RequiresFfmpegFact]
    public async Task Sink_StreamsNativeCast_WithAudio_NegotiatesAndStreamsBothTracks()
    {
        var video = TestMedia.EncodeFrames(20);
        var audio = TestMedia.EncodeAudio(seconds: 0.6);

        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv-av", "Sanctuary TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver, includeAudio: true) { AdvertisedAddress = IPAddress.Loopback };

        await sink.ConnectAsync(CancellationToken.None);
        Assert.True(sink.UsingNativeStreaming);

        foreach (var v in video)
        {
            await sink.SendAsync(v, CancellationToken.None);
            await Task.Delay(1);
        }
        foreach (var a in audio)
        {
            await sink.SendAudioAsync(a, CancellationToken.None);
            await Task.Delay(1);
        }

        await MirrorEngineTests.WaitUntil(() =>
            device.CompletedVideoFramesCount >= video.Count &&
            device.CompletedAudioFramesCount >= audio.Count &&
            device.SenderReportSsrcs.Count >= 2);

        // Decrypt the received AAC audio track and confirm ffprobe recognizes it as valid ADTS AAC.
        var path = Path.Combine(Path.GetTempPath(), $"cast-rtp-{Guid.NewGuid():N}.aac");
        try
        {
            await using (var file = File.Create(path))
                foreach (var frame in device.DecryptAudioFrames(audio.Count))
                    await file.WriteAsync(frame);

            Assert.Contains("aac", TestMedia.ProbeCodecs(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Sink_FallsBackToHls_WhenCastStreamingLaunchIsRejected()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.RejectStreamingLaunch);
        var receiver = new Receiver("cast-fallback-1", "Legacy Chromecast", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver) { AdvertisedAddress = IPAddress.Loopback };

        await sink.ConnectAsync(CancellationToken.None);
        Assert.False(sink.UsingNativeStreaming);
        Assert.NotNull(sink.StreamUrl);

        for (var i = 0; i <= CastSink.SegmentsBeforeLoad; i++)
            await sink.SendAsync(new EncodedPacket(new byte[] { 0, 0, 0, 1, 0x65, 0x88 }, TimeSpan.FromSeconds(i), IsKeyFrame: true), CancellationToken.None);

        var load = await device.WaitForAsync("LOAD");
        Assert.Equal(device.SessionId, (string?)load["sessionId"]);
        var playlist = await device.FetchedPlaylist.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("seg0.ts", playlist);
    }

    [Fact]
    public async Task Sink_FallsBackToHls_WhenCastStreamingAnswerIsError()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.RejectStreamingOffer);
        var receiver = new Receiver("cast-fallback-2", "Strict TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver) { AdvertisedAddress = IPAddress.Loopback };

        await sink.ConnectAsync(CancellationToken.None);
        Assert.False(sink.UsingNativeStreaming);
        Assert.NotNull(sink.StreamUrl);

        for (var i = 0; i <= CastSink.SegmentsBeforeLoad; i++)
            await sink.SendAsync(new EncodedPacket(new byte[] { 0, 0, 0, 1, 0x65, 0x88 }, TimeSpan.FromSeconds(i), IsKeyFrame: true), CancellationToken.None);

        await device.WaitForAsync("LOAD");
        var playlist = await device.FetchedPlaylist.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("seg0.ts", playlist);
    }

    [Fact]
    public async Task Sink_NativeCast_FailsWhenStoppedOnTheTv()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv", "Living Room TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver) { AdvertisedAddress = IPAddress.Loopback };
        await sink.ConnectAsync(CancellationToken.None);
        Assert.True(sink.UsingNativeStreaming);

        await device.SendStatusAsync(appId: null);

        await MirrorEngineTests.WaitUntil(() =>
        {
            try { sink.SendAsync(new EncodedPacket(new byte[] { 0, 0, 0, 1, 0x65 }, TimeSpan.Zero, true), CancellationToken.None); return false; }
            catch (IOException) { return true; }
        });
    }

    [Fact]
    public async Task Sink_NativeCast_RetransmitCooldown_SuppressesRapidDuplicateNacks()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv", "Smart TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver)
        {
            AdvertisedAddress = IPAddress.Loopback,
            RetransmitCooldown = TimeSpan.FromMilliseconds(120),
        };
        await sink.ConnectAsync(CancellationToken.None);

        var payload = new byte[4000];
        Array.Fill(payload, (byte)0x5A);
        await sink.SendAsync(new EncodedPacket(payload, TimeSpan.Zero, IsKeyFrame: true), CancellationToken.None);
        await MirrorEngineTests.WaitUntil(() => device.CompletedVideoFramesCount >= 1);

        // Five rapid duplicate NACKs inside the 120 ms cooldown window must produce only 1 retransmit.
        for (var i = 0; i < 5; i++)
            await device.SendVideoNackAsync(checkpointFrameIdLow8: 0xFF, nackFrameIdLow8: 0, packetId: 0);

        await MirrorEngineTests.WaitUntil(() => sink.StreamingTransport!.FeedbackPacketsReceived >= 5);
        Assert.Equal(1, sink.StreamingTransport!.PacketsRetransmitted);

        // After the cooldown elapses, the next NACK is answered again.
        await Task.Delay(160);
        await device.SendVideoNackAsync(checkpointFrameIdLow8: 0xFF, nackFrameIdLow8: 0, packetId: 0);
        await MirrorEngineTests.WaitUntil(() => sink.StreamingTransport!.PacketsRetransmitted >= 2);
        Assert.Equal(2, sink.StreamingTransport!.PacketsRetransmitted);
    }

    [Fact]
    public async Task Sink_NativeCast_AllPacketsLost_AdvancesPastFirstBatch_UsingCooldown()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv", "Smart TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver)
        {
            AdvertisedAddress = IPAddress.Loopback,
            RetransmitCooldown = TimeSpan.FromMilliseconds(500),
        };
        await sink.ConnectAsync(CancellationToken.None);

        // 100-packet keyframe (> MaxRetransmitsPerFeedback = 64); paced so loopback UDP doesn't drop burst tails.
        var payload = new byte[100 * 1417];
        await sink.SendAsync(new EncodedPacket(payload, TimeSpan.Zero, IsKeyFrame: true), CancellationToken.None);
        await MirrorEngineTests.WaitUntil(() => device.CompletedVideoFramesCount >= 1);

        // First AllPacketsLost NACK resends packets 0..63; a second one inside the cooldown moves on to 64..99.
        await device.SendVideoNackAsync(checkpointFrameIdLow8: 0xFF, nackFrameIdLow8: 0, packetId: CastRtcp.AllPacketsLost);
        await MirrorEngineTests.WaitUntil(() => sink.StreamingTransport!.PacketsRetransmitted >= 64);
        Assert.Equal(64, sink.StreamingTransport!.PacketsRetransmitted);

        await device.SendVideoNackAsync(checkpointFrameIdLow8: 0xFF, nackFrameIdLow8: 0, packetId: CastRtcp.AllPacketsLost);
        await MirrorEngineTests.WaitUntil(() => sink.StreamingTransport!.PacketsRetransmitted >= 100);
        Assert.Equal(100, sink.StreamingTransport!.PacketsRetransmitted);
    }

    [Fact]
    public async Task Sink_NativeCast_EnforcesMaxUnackedFrames_AndResumesOnNextKeyframe()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv", "Smart TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver)
        {
            AdvertisedAddress = IPAddress.Loopback,
            MaxUnackedFrames = 5,
            PacingRateBytesPerSec = 0,
        };
        await sink.ConnectAsync(CancellationToken.None);

        byte[] frame = [0, 0, 0, 1, 0x65, 0x88];
        for (var i = 0; i < 8; i++)
            await sink.SendAsync(new EncodedPacket(frame, TimeSpan.FromMilliseconds(i * 16), IsKeyFrame: i == 0), CancellationToken.None);

        // Only 5 unacked frames are sent; the extra 3 are dropped cleanly under backpressure.
        Assert.Equal(5, sink.StreamingTransport!.VideoFramesSent);
        Assert.Equal(3, sink.StreamingTransport!.VideoFramesDroppedBackpressure);
        await MirrorEngineTests.WaitUntil(() => device.CompletedVideoFramesCount >= 5);

        // Receiver catches up to frame 4 -> window reopens.
        await device.SendVideoCheckpointAsync(checkpointFrameIdLow8: 4);
        await MirrorEngineTests.WaitUntil(() => sink.StreamingTransport!.VideoCheckpointFrameId == 4);

        // Non-keyframes are skipped until a recovery keyframe arrives.
        await sink.SendAsync(new EncodedPacket(frame, TimeSpan.FromMilliseconds(200), IsKeyFrame: false), CancellationToken.None);
        Assert.Equal(5, sink.StreamingTransport!.VideoFramesSent);

        // Next keyframe resumes streaming cleanly.
        await sink.SendAsync(new EncodedPacket(frame, TimeSpan.FromMilliseconds(216), IsKeyFrame: true), CancellationToken.None);
        Assert.Equal(6, sink.StreamingTransport!.VideoFramesSent);
    }

    [Fact]
    public async Task Sink_NativeCast_StallWatchdog_FailsSinkWhenCheckpointStopsAdvancing()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv", "Smart TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver)
        {
            AdvertisedAddress = IPAddress.Loopback,
            SenderReportInterval = TimeSpan.FromMilliseconds(40),
            StallTimeout = TimeSpan.FromMilliseconds(160),
            MaxUnackedFrames = 5,
            PacingRateBytesPerSec = 0,
        };
        await sink.ConnectAsync(CancellationToken.None);

        byte[] frame = [0, 0, 0, 1, 0x65, 0x88];
        await sink.SendAsync(new EncodedPacket(frame, TimeSpan.Zero, IsKeyFrame: true), CancellationToken.None);
        await sink.SendAsync(new EncodedPacket(frame, TimeSpan.FromMilliseconds(16), IsKeyFrame: false), CancellationToken.None);
        await MirrorEngineTests.WaitUntil(() => device.CompletedVideoFramesCount >= 2);

        // Receiver acknowledges frame 0, then stalls (never acknowledges frame 1+).
        await device.SendVideoCheckpointAsync(checkpointFrameIdLow8: 0);
        await MirrorEngineTests.WaitUntil(() => sink.StreamingTransport!.VideoCheckpointFrameId == 0);

        // Keep feeding frames as the live encoder does until the stall watchdog trips.
        IOException? caught = null;
        var deadline = DateTime.UtcNow.AddSeconds(5);
        var idx = 2;
        while (DateTime.UtcNow < deadline && caught is null)
        {
            try
            {
                await sink.SendAsync(new EncodedPacket(frame, TimeSpan.FromMilliseconds(idx++ * 16), IsKeyFrame: false), CancellationToken.None);
                await Task.Delay(20);
            }
            catch (IOException ex)
            {
                caught = ex;
            }
        }

        Assert.NotNull(caught);
        Assert.Contains("stalled", caught!.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Sink_NativeCast_Pacer_SpreadsLargeKeyframeBurst()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv", "Smart TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver)
        {
            AdvertisedAddress = IPAddress.Loopback,
            PacingRateBytesPerSec = 1_500_000, // 1.5 MB/s (~12 Mbps): ~85 KB frame takes ~45 ms after initial burst
        };
        await sink.ConnectAsync(CancellationToken.None);

        // 60 packets (~85 KB) -> first ~18 KB bursts immediately, remaining ~67 KB paces over ~44 ms.
        var payload = new byte[60 * 1417];
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await sink.SendAsync(new EncodedPacket(payload, TimeSpan.Zero, IsKeyFrame: true), CancellationToken.None);
        await MirrorEngineTests.WaitUntil(() => device.CompletedVideoFramesCount >= 1);
        sw.Stop();

        Assert.True(sw.ElapsedMilliseconds >= 25, $"Expected large keyframe to be paced, but completed in {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task Sink_NativeCast_DoesNotRetransmitPacketsStillQueuedInPacer()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv", "Smart TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver)
        {
            AdvertisedAddress = IPAddress.Loopback,
            PacingRateBytesPerSec = 400_000, // 400 KB/s so tail packets of a 120-packet frame stay queued ~300 ms
        };
        await sink.ConnectAsync(CancellationToken.None);

        var payload = new byte[120 * 1417];
        await sink.SendAsync(new EncodedPacket(payload, TimeSpan.Zero, IsKeyFrame: true), CancellationToken.None);

        // Wait until the first burst arrives so the fake TV knows the sender UDP endpoint, while tail packet 119 is still queued.
        await MirrorEngineTests.WaitUntil(() => device.TotalRtpPacketsReceived >= 1);
        Assert.Equal(0, device.CompletedVideoFramesCount);

        // NACKing an unsent tail packet must NOT duplicate it onto the priority queue.
        await device.SendVideoNackAsync(checkpointFrameIdLow8: 0xFF, nackFrameIdLow8: 0, packetId: 119);
        await MirrorEngineTests.WaitUntil(() => sink.StreamingTransport!.FeedbackPacketsReceived >= 1);
        Assert.Equal(0, sink.StreamingTransport!.PacketsRetransmitted);

        // Once the frame finishes pacing out onto the wire, a NACK for packet 119 IS answered normally.
        await MirrorEngineTests.WaitUntil(() => device.CompletedVideoFramesCount >= 1);
        await device.SendVideoNackAsync(checkpointFrameIdLow8: 0xFF, nackFrameIdLow8: 0, packetId: 119);
        await MirrorEngineTests.WaitUntil(() => sink.StreamingTransport!.PacketsRetransmitted >= 1);
        Assert.Equal(1, sink.StreamingTransport!.PacketsRetransmitted);
    }

    [Fact]
    public async Task Sink_NativeCast_DistinguishesIdleScreensaverTakeover_FromOtherAppReplacement()
    {
        // Idle/empty applications and Backdrop/isIdleScreen classify as CastIdleInterruptedException for fast reconnect.
        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv", "Smart TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver) { AdvertisedAddress = IPAddress.Loopback };
        await sink.ConnectAsync(CancellationToken.None);

        await device.SendStatusAsync(appId: CastSink.BackdropAppId);

        Exception? caught = null;
        await MirrorEngineTests.WaitUntil(() =>
        {
            try { sink.SendAsync(new EncodedPacket(new byte[] { 0, 0, 0, 1, 0x65 }, TimeSpan.Zero, true), CancellationToken.None); return false; }
            catch (Exception ex) { caught = ex; return true; }
        });

        Assert.IsType<CastIdleInterruptedException>(caught);

        // Non-idle app replacement (e.g. YouTube) must NOT be classified as an idle screensaver takeover.
        var youtubeStatus = new JsonObject
        {
            ["type"] = "RECEIVER_STATUS",
            ["status"] = new JsonObject
            {
                ["applications"] = new JsonArray(new JsonObject
                {
                    ["appId"] = "233637DE",
                    ["displayName"] = "YouTube",
                    ["isIdleScreen"] = false,
                }),
            },
        };
        Assert.False(CastSink.IsIdleOrScreensaver(youtubeStatus));
    }

    [Fact]
    public async Task Sink_NativeCast_SampleHealth_ReportsGoodThenPoorUnderBackpressure()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.NativeStreaming);
        var receiver = new Receiver("cast-tv", "Smart TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver)
        {
            AdvertisedAddress = IPAddress.Loopback,
            MaxUnackedFrames = 5,
            PacingRateBytesPerSec = 0,
        };
        await sink.ConnectAsync(CancellationToken.None);

        byte[] frame = [0, 0, 0, 1, 0x65, 0x88];
        for (var i = 0; i < 4; i++)
            await sink.SendAsync(new EncodedPacket(frame, TimeSpan.FromMilliseconds(i * 16), IsKeyFrame: i == 0), CancellationToken.None);

        var healthy = sink.SampleHealth();
        Assert.Equal(StreamHealthLevel.Good, healthy.Level);
        Assert.Null(healthy.Summary);

        // Push past MaxUnackedFrames so backpressure drops occur -> health reports Poor ("Weak Wi-Fi").
        for (var i = 4; i < 8; i++)
            await sink.SendAsync(new EncodedPacket(frame, TimeSpan.FromMilliseconds(i * 16), IsKeyFrame: false), CancellationToken.None);

        var poor = sink.SampleHealth();
        Assert.Equal(StreamHealthLevel.Poor, poor.Level);
        Assert.Equal("Weak Wi-Fi", poor.Summary);
        Assert.True(poor.VideoFramesDroppedBackpressure > 0);
    }

    /// <summary>
    /// Full HLS fallback Cast path against a fake Chromecast: TLS + Cast V2 framing, CONNECT, LAUNCH of the Default
    /// Media Receiver, CONNECT to the app, LOAD of a playlist the fake device can actually fetch, then STOP and CLOSE.
    /// </summary>
    [Fact]
    public async Task Sink_LaunchesMediaReceiverAndLoadsTheStream()
    {
        await using var device = new FakeCastDevice(FakeCastBehavior.HlsOnly);
        var receiver = new Receiver("cast-1", "Living Room TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        var sink = new CastSink(receiver) { AdvertisedAddress = IPAddress.Loopback, PreferNativeStreaming = false };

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
        await using var device = new FakeCastDevice(FakeCastBehavior.HlsOnly);
        var receiver = new Receiver("cast-1", "Living Room TV", ReceiverProtocol.GoogleCast, IPAddress.Loopback, device.Port);
        await using var sink = new CastSink(receiver) { AdvertisedAddress = IPAddress.Loopback, PreferNativeStreaming = false };
        await sink.ConnectAsync(CancellationToken.None);

        await device.SendStatusAsync(appId: null);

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
        await using var device = new FakeCastDevice(FakeCastBehavior.HlsOnly);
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

    private enum FakeCastBehavior
    {
        HlsOnly,
        NativeStreaming,
        RejectStreamingLaunch,
        RejectStreamingOffer,
    }

    /// <summary>Speaks Cast V2 over TLS (and optionally Cast Streaming UDP RTP/RTCP) to stand in for a Chromecast / Android TV.</summary>
    private sealed class FakeCastDevice : IAsyncDisposable
    {
        private const uint VideoReceiverSsrc = 200_001;
        private const uint AudioReceiverSsrc = 200_002;

        private readonly FakeCastBehavior _behavior;
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly UdpClient? _udp;
        private readonly X509Certificate2 _certificate = CreateCertificate();
        private readonly Channel<(string Type, JsonObject Message)> _received = Channel.CreateUnbounded<(string, JsonObject)>();
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _serve;
        private readonly Task? _udpServe;
        private readonly SemaphoreSlim _writeLock = new(1, 1);

        private SslStream? _tls;
        private IPEndPoint? _senderUdpEndpoint;
        private uint _videoSenderSsrc;
        private uint _audioSenderSsrc;
        private byte[]? _videoAesKey, _videoAesIvMask;
        private byte[]? _audioAesKey, _audioAesIvMask;

        private readonly ConcurrentDictionary<byte, ConcurrentDictionary<ushort, byte[]>> _videoFragments = new();
        private readonly ConcurrentDictionary<byte, int> _videoExpectedPackets = new();
        private readonly ConcurrentDictionary<byte, byte[]> _completedVideoFrames = new();

        private readonly ConcurrentDictionary<byte, ConcurrentDictionary<ushort, byte[]>> _audioFragments = new();
        private readonly ConcurrentDictionary<byte, int> _audioExpectedPackets = new();
        private readonly ConcurrentDictionary<byte, byte[]> _completedAudioFrames = new();

        private long _totalRtpPackets;
        private long _senderReportCount;

        public FakeCastDevice(FakeCastBehavior behavior)
        {
            _behavior = behavior;
            _listener.Start();
            if (behavior == FakeCastBehavior.NativeStreaming)
            {
                _udp = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                _udp.Client.ReceiveBufferSize = 2 * 1024 * 1024;
                _udpServe = Task.Run(ServeUdpAsync);
            }
            _serve = Task.Run(ServeAsync);
        }

        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;
        public string SessionId { get; private set; } = "session-1";
        public string TransportId { get; } = "transport-1";
        public List<string> Log { get; } = [];
        public TaskCompletionSource<string> FetchedPlaylist { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public ConcurrentDictionary<uint, byte> SenderReportSsrcs { get; } = new();
        public int CompletedVideoFramesCount => _completedVideoFrames.Count;
        public int CompletedAudioFramesCount => _completedAudioFrames.Count;
        public long TotalRtpPacketsReceived => Interlocked.Read(ref _totalRtpPackets);
        public long SenderReportCount => Interlocked.Read(ref _senderReportCount);

        public async Task<JsonObject> WaitForAsync(string type)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var (receivedType, message) = await _received.Reader.ReadAsync(timeout.Token);
                if (receivedType == type) return message;
            }
        }

        public Task SendStatusAsync(string? appId, int? requestId = null)
        {
            var applications = new JsonArray();
            if (appId is not null)
                applications.Add(new JsonObject { ["appId"] = appId, ["sessionId"] = SessionId, ["transportId"] = TransportId });
            return SendAsync("receiver-0", CastChannel.ReceiverNamespace,
                new JsonObject { ["type"] = "RECEIVER_STATUS", ["requestId"] = requestId ?? 0, ["status"] = new JsonObject { ["applications"] = applications } });
        }

        public async Task SendVideoNackAsync(byte checkpointFrameIdLow8, byte nackFrameIdLow8, ushort packetId)
        {
            var feedback = CastRtcp.BuildCastFeedback(
                VideoReceiverSsrc,
                _videoSenderSsrc,
                checkpointFrameIdLow8,
                playoutDelayMs: 400,
                [(nackFrameIdLow8, packetId, (byte)0)]);
            await _udp!.SendAsync(feedback, _senderUdpEndpoint!, _cts.Token);
        }

        public async Task SendVideoCheckpointAsync(byte checkpointFrameIdLow8)
        {
            var feedback = CastRtcp.BuildCastFeedback(
                VideoReceiverSsrc,
                _videoSenderSsrc,
                checkpointFrameIdLow8,
                playoutDelayMs: 400,
                []);
            await _udp!.SendAsync(feedback, _senderUdpEndpoint!, _cts.Token);
        }

        public IReadOnlyList<byte[]> DecryptVideoFrames(int count)
        {
            using var crypto = new CastFrameCrypto(_videoAesKey!, _videoAesIvMask!);
            var frames = new List<byte[]>(count);
            for (uint i = 0; i < (uint)count; i++)
                frames.Add(crypto.Transform(i, _completedVideoFrames[(byte)(i & 0xFF)]));
            return frames;
        }

        public IReadOnlyList<byte[]> DecryptAudioFrames(int count)
        {
            using var crypto = new CastFrameCrypto(_audioAesKey!, _audioAesIvMask!);
            var frames = new List<byte[]>(count);
            for (uint i = 0; i < (uint)count; i++)
                frames.Add(crypto.Transform(i, _completedAudioFrames[(byte)(i & 0xFF)]));
            return frames;
        }

        private async Task ServeUdpAsync()
        {
            try
            {
                while (!_cts.IsCancellationRequested)
                {
                    var result = await _udp!.ReceiveAsync(_cts.Token);
                    _senderUdpEndpoint = result.RemoteEndPoint;
                    var data = result.Buffer;

                    // RTCP Sender Report (PT=200) vs Cast RTP (PT=96 video / PT=127 audio).
                    if (data.Length >= CastRtcp.SenderReportSize && data[1] == CastRtcp.PacketTypeSenderReport)
                    {
                        var ssrc = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(4, 4));
                        SenderReportSsrcs[ssrc] = 1;
                        Interlocked.Increment(ref _senderReportCount);
                        continue;
                    }

                    if (!CastRtpPacketizer.TryParse(data, out var packet)) continue;
                    Interlocked.Increment(ref _totalRtpPackets);

                    if (packet.SenderSsrc == _videoSenderSsrc)
                        CollectFragment(packet, _videoFragments, _videoExpectedPackets, _completedVideoFrames);
                    else if (packet.SenderSsrc == _audioSenderSsrc)
                        CollectFragment(packet, _audioFragments, _audioExpectedPackets, _completedAudioFrames);
                }
            }
            catch (OperationCanceledException) { }
            catch (ObjectDisposedException) { }
            catch (SocketException) { }
        }

        private static void CollectFragment(
            CastRtpPacket packet,
            ConcurrentDictionary<byte, ConcurrentDictionary<ushort, byte[]>> fragments,
            ConcurrentDictionary<byte, int> expectedCounts,
            ConcurrentDictionary<byte, byte[]> completed)
        {
            var expected = packet.MaxPacketId + 1;
            expectedCounts[packet.FrameIdLow8] = expected;
            var map = fragments.GetOrAdd(packet.FrameIdLow8, _ => new ConcurrentDictionary<ushort, byte[]>());
            map[packet.PacketId] = packet.EncryptedPayload;
            if (map.Count == expected && !completed.ContainsKey(packet.FrameIdLow8))
            {
                var total = 0;
                for (ushort i = 0; i < expected; i++) total += map[i].Length;
                var assembled = new byte[total];
                var offset = 0;
                for (ushort i = 0; i < expected; i++)
                {
                    map[i].CopyTo(assembled, offset);
                    offset += map[i].Length;
                }
                completed[packet.FrameIdLow8] = assembled;
            }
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

                    if (type == "LAUNCH")
                    {
                        var appId = (string)json["appId"]!;
                        var reqId = (int)json["requestId"]!;
                        if (appId == CastSink.CastStreamingAppId && _behavior == FakeCastBehavior.RejectStreamingLaunch)
                        {
                            await SendAsync("receiver-0", CastChannel.ReceiverNamespace,
                                new JsonObject { ["type"] = "LAUNCH_ERROR", ["requestId"] = reqId, ["reason"] = "NOT_FOUND" });
                        }
                        else
                        {
                            SessionId = appId == CastSink.CastStreamingAppId ? "session-streaming" : "session-1";
                            await SendStatusAsync(appId, reqId);
                        }
                    }
                    else if (type == "OFFER")
                    {
                        var seqNum = (int)json["seqNum"]!;
                        if (_behavior == FakeCastBehavior.RejectStreamingOffer)
                        {
                            await SendAsync(TransportId, CastChannel.WebRtcNamespace, new JsonObject
                            {
                                ["type"] = "ANSWER",
                                ["seqNum"] = seqNum,
                                ["result"] = "error",
                                ["error"] = new JsonObject { ["code"] = 400, ["description"] = "unsupported offer" },
                            });
                        }
                        else
                        {
                            var sendIndexes = new JsonArray();
                            var ssrcs = new JsonArray();
                            foreach (var stream in json["offer"]!["supportedStreams"]!.AsArray().OfType<JsonObject>())
                            {
                                var streamType = (string?)stream["type"];
                                var index = (int)stream["index"]!;
                                var ssrc = (uint)(long)stream["ssrc"]!;
                                var aesKey = Convert.FromHexString((string)stream["aesKey"]!);
                                var aesIvMask = Convert.FromHexString((string)stream["aesIvMask"]!);

                                if (streamType == "video_source")
                                {
                                    _videoSenderSsrc = ssrc;
                                    _videoAesKey = aesKey;
                                    _videoAesIvMask = aesIvMask;
                                    sendIndexes.Add(index);
                                    ssrcs.Add(VideoReceiverSsrc);
                                }
                                else if (streamType == "audio_source")
                                {
                                    _audioSenderSsrc = ssrc;
                                    _audioAesKey = aesKey;
                                    _audioAesIvMask = aesIvMask;
                                    sendIndexes.Add(index);
                                    ssrcs.Add(AudioReceiverSsrc);
                                }
                            }

                            var udpPort = ((IPEndPoint)_udp!.Client.LocalEndPoint!).Port;
                            await SendAsync(TransportId, CastChannel.WebRtcNamespace, new JsonObject
                            {
                                ["type"] = "ANSWER",
                                ["seqNum"] = seqNum,
                                ["result"] = "ok",
                                ["answer"] = new JsonObject
                                {
                                    ["udpPort"] = udpPort,
                                    ["sendIndexes"] = sendIndexes,
                                    ["ssrcs"] = ssrcs,
                                },
                            });
                        }
                    }
                    else if (type == "LOAD")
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
            _cts.Cancel();
            _listener.Stop();
            _udp?.Dispose();
            _tls?.Dispose();
            await _serve.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
            if (_udpServe is not null) await _udpServe.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
            _certificate.Dispose();
            _cts.Dispose();
        }
    }
}
