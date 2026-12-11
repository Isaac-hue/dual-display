using DualDisplay.Core.Cast;
using DualDisplay.Core.Dlna;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Video;
using Xunit;

namespace DualDisplay.Core.Tests;

public class AudioTests
{
    [Fact]
    public void AdtsSplitter_ReassemblesWholeFrames_EvenAcrossReads()
    {
        byte[] first = MakeAdts(20, 0xAA);
        byte[] second = MakeAdts(35, 0xBB);
        byte[] stream = [.. first, .. second];
        var splitter = new AdtsSplitter();

        var frames = new List<byte[]>();
        foreach (var chunk in stream.Chunk(3)) frames.AddRange(splitter.Push(chunk).Select(f => f.ToArray()));

        Assert.Equal(2, frames.Count);
        Assert.Equal(first, frames[0]);
        Assert.Equal(second, frames[1]);
    }

    [Fact]
    public void AdtsSplitter_HoldsBackAPartialTrailingFrame()
    {
        byte[] whole = MakeAdts(24, 0x11);
        var splitter = new AdtsSplitter();

        // One full frame plus the first few bytes of the next: only the full one comes out.
        var partial = MakeAdts(24, 0x22).AsSpan(0, 5);
        var produced = splitter.Push([.. whole, .. partial]).ToList();

        Assert.Single(produced);
        Assert.Equal(whole, produced[0].ToArray());
    }

    [RequiresFfmpegFact]
    public void AacEncoder_ProducesPlayableAac()
    {
        var frames = TestMedia.EncodeAudio(seconds: 1.0);
        Assert.NotEmpty(frames);

        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-{Guid.NewGuid():N}.aac");
        try
        {
            using (var file = File.Create(path))
                foreach (var frame in frames) file.Write(frame.Data.Span);

            Assert.Contains("aac", TestMedia.ProbeCodecs(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [RequiresFfmpegFact]
    public void AacEncoder_Resamples44100Input_To48000Hz()
    {
        var frames = TestMedia.EncodeAudio(seconds: 0.5, sampleRate: 44100, channels: 2);
        Assert.NotEmpty(frames);

        // ISO/IEC 14496-3 sampling_frequency_index 3 = 48000 Hz (bits 5..2 of ADTS header byte 2).
        foreach (var frame in frames)
        {
            var span = frame.Data.Span;
            Assert.True(span.Length >= 7);
            var sampleRateIndex = (span[2] >> 2) & 0x0F;
            Assert.Equal(3, sampleRateIndex);
        }

        // Frame timestamps must advance by 1024 / 48000 seconds per AAC frame.
        Assert.True(frames.Count >= 2);
        var expectedStep = TimeSpan.FromSeconds(1024.0 / FfmpegAacEncoder.OutputSampleRate);
        Assert.InRange(Math.Abs((frames[1].Timestamp - frames[0].Timestamp - expectedStep).TotalMilliseconds), 0, 0.01);
    }

    [RequiresFfmpegFact]
    public void Muxer_WithAudio_CarriesBothVideoAndAudio()
    {
        var video = TestMedia.EncodeFrames(60);          // ~2s of 320x240 h264
        var audio = TestMedia.EncodeAudio(seconds: 2.0); // ~2s of AAC
        var muxer = new TsMuxer(hasAudio: true);

        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-{Guid.NewGuid():N}.ts");
        try
        {
            using (var file = File.Create(path))
                foreach (var chunk in Interleave(video, audio, muxer))
                {
                    Assert.Equal(0, chunk.Length % TsMuxer.PacketSize);
                    file.Write(chunk);
                }

            var codecs = TestMedia.ProbeCodecs(path);
            Assert.Contains("h264", codecs);
            Assert.Contains("aac", codecs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [RequiresFfmpegFact]
    public async Task HlsServer_WithAudio_SegmentsCarryBothStreams()
    {
        var video = TestMedia.EncodeFrames(90);          // ~3s so a couple of segments close
        var audio = TestMedia.EncodeAudio(seconds: 3.0);

        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-{Guid.NewGuid():N}.ts");
        try
        {
            // Feed one keyframe to open the first segment, then interleave the rest with audio.
            await using var server = new HlsServer(System.Net.IPAddress.Loopback, hasAudio: true);
            var videoByTime = video.Select(v => (Time: v.Timestamp, Video: (EncodedPacket?)v, Audio: (EncodedAudio?)null));
            var audioByTime = audio.Select(a => (Time: a.Timestamp, Video: (EncodedPacket?)null, Audio: (EncodedAudio?)a));
            foreach (var item in videoByTime.Concat(audioByTime).OrderBy(x => x.Time))
            {
                if (item.Video is { } v) server.Add(v);
                else if (item.Audio is { } a) server.AddAudio(a);
            }

            Assert.True(server.SegmentCount > 0, "No segments were produced.");
            var segment = server.DebugFirstSegment();
            File.WriteAllBytes(path, segment);

            var codecs = TestMedia.ProbeCodecs(path);
            Assert.Contains("h264", codecs);
            Assert.Contains("aac", codecs);
        }
        finally
        {
            File.Delete(path);
        }
    }

    /// <summary>Merges video and audio into muxed TS chunks in timestamp order, as the engine's fan-out would.</summary>
    private static IEnumerable<byte[]> Interleave(IReadOnlyList<EncodedPacket> video, IReadOnlyList<EncodedAudio> audio, TsMuxer muxer)
    {
        var merged = video.Select(v => (Time: v.Timestamp, Video: (EncodedPacket?)v, Audio: (EncodedAudio?)null))
            .Concat(audio.Select(a => (Time: a.Timestamp, Video: (EncodedPacket?)null, Audio: (EncodedAudio?)a)))
            .OrderBy(x => x.Time);
        foreach (var item in merged)
            yield return item.Video is { } v ? muxer.Mux(v) : muxer.MuxAudio(item.Audio!);
    }

    /// <summary>Builds a minimal but structurally valid ADTS frame of the given total length.</summary>
    private static byte[] MakeAdts(int length, byte fill)
    {
        var frame = new byte[length];
        frame[0] = 0xFF;
        frame[1] = 0xF1; // sync (12 bits), MPEG-4, protection absent
        frame[2] = 0x50; // profile + sampling frequency index (arbitrary, unused by the splitter)
        frame[3] = (byte)((0x40 & 0xFC) | ((length >> 11) & 0x03)); // frame_length high 2 bits
        frame[4] = (byte)((length >> 3) & 0xFF);                    // frame_length middle 8 bits
        frame[5] = (byte)(((length & 0x07) << 5) | 0x1F);          // frame_length low 3 bits + buffer fullness
        frame[6] = 0xFC;
        for (var i = 7; i < length; i++) frame[i] = fill;
        return frame;
    }
}
