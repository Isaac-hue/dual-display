using DualDisplay.Core.Dlna;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Video;
using Xunit;

namespace DualDisplay.Core.Tests;

public class VideoTests
{
    private static readonly byte[] Aud = [0, 0, 0, 1, 0x09, 0xF0];
    private static readonly byte[] Idr = [0, 0, 1, 0x65, 0xAA, 0xBB];
    private static readonly byte[] PSlice = [0, 0, 1, 0x41, 0xCC];

    [Fact]
    public void Splitter_CutsAtEachDelimiter_EvenAcrossReads()
    {
        byte[] stream = [.. Aud, .. Idr, .. Aud, .. PSlice, .. Aud, .. PSlice];
        var splitter = new AnnexBSplitter();

        var units = new List<AccessUnit>();
        foreach (var chunk in stream.Chunk(3)) units.AddRange(splitter.Push(chunk));
        units.Add(splitter.Flush()!);

        Assert.Equal(3, units.Count);
        Assert.Equal([true, false, false], units.Select(u => u.IsKeyFrame));
        Assert.Equal<byte[]>([.. Aud, .. Idr], units[0].Data);
        Assert.Equal<byte[]>([.. Aud, .. PSlice], units[2].Data);
    }

    [Fact]
    public void EncoderArguments_UseLowLatencySettings()
    {
        var args = FfmpegEncoder.BuildArguments("h264_nvenc", 1920, 1080, 30, 8000);

        Assert.Contains("1920x1080", args);
        Assert.Contains("h264_metadata=aud=insert", args);
        Assert.Equal("0", args[args.ToList().IndexOf("-bf") + 1]);
        Assert.Contains("ull", args);
    }

    [Fact]
    public void EncoderArguments_RespectKeyFrameIntervalSeconds()
    {
        var halfSec60 = FfmpegEncoder.BuildArguments("h264_nvenc", 1920, 1080, 60, 10000);
        Assert.Equal("30", halfSec60[halfSec60.ToList().IndexOf("-g") + 1]);

        var oneSec60 = FfmpegEncoder.BuildArguments("h264_nvenc", 1920, 1080, 60, 10000, keyFrameIntervalSeconds: 1.0);
        Assert.Equal("60", oneSec60[oneSec60.ToList().IndexOf("-g") + 1]);

        var oneSec30 = FfmpegEncoder.BuildArguments("h264_nvenc", 1920, 1080, 30, 6000, keyFrameIntervalSeconds: 1.0);
        Assert.Equal("30", oneSec30[oneSec30.ToList().IndexOf("-g") + 1]);
    }

    [Fact]
    public void Encoder_IdentifiesHostShutdownExitCodes()
    {
        Assert.True(FfmpegEncoder.IsHostShutdownExitCode(1073807364)); // 0x40010004 DBG_TERMINATE_PROCESS
        Assert.True(FfmpegEncoder.IsHostShutdownExitCode(unchecked((int)0xC000013A))); // STATUS_CONTROL_C_EXIT
        Assert.False(FfmpegEncoder.IsHostShutdownExitCode(1));
        Assert.False(FfmpegEncoder.IsHostShutdownExitCode(-1));
    }

    [Fact]
    public void Crc32Mpeg_MatchesKnownValue()
    {
        // Standard CRC-32/MPEG-2 check value for "123456789".
        Assert.Equal(0x0376E6E7u, TsMuxer.Crc32Mpeg("123456789"u8));
    }

    [RequiresFfmpegFact]
    public void Encoder_ProducesOnePacketPerFrame_StartingWithKeyframe()
    {
        var packets = TestMedia.EncodeFrames(45);

        Assert.Equal(45, packets.Count);
        Assert.True(packets[0].IsKeyFrame);
        Assert.True(packets[15].IsKeyFrame); // half-second keyframe interval (keyframe twice a second at 30 fps)
        Assert.True(packets[30].IsKeyFrame);
        Assert.False(packets[1].IsKeyFrame);
    }

    [RequiresFfmpegFact]
    public void Encoder_KeepsRealTime_WhenFramesArriveSlowerThanNominal()
    {
        // A PC that can't sustain the nominal rate delivers fewer frames, spaced further apart. The stream has to
        // follow that real clock: timing it by counting frames would make it run slow, and the TVs would fall
        // further behind real time every second and eventually starve.
        var packets = new List<EncodedPacket>();
        using (var encoder = new FfmpegEncoder(FfmpegLocator.FindFfmpeg()!, "libx264", frameRate: 30))
        {
            encoder.PacketReady += p => { lock (packets) packets.Add(p); };
            for (var i = 0; i < 30; i++) encoder.Submit(TestMedia.Frame(i, frameRate: 15)); // half the nominal rate
        }

        Assert.Equal(30, packets.Count);
        // ~1.93 s of real time (29/15), not the 0.97 s (29/30) a frame counter would have produced.
        Assert.Equal(29.0 / 15, packets[^1].Timestamp.TotalSeconds, 2);
        Assert.True(packets.Zip(packets.Skip(1)).All(p => p.Second.Timestamp > p.First.Timestamp), "timestamps must advance");
    }

    [RequiresFfmpegFact]
    public void Muxer_OutputPlaysInFfprobe()
    {
        var muxer = new TsMuxer();
        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-{Guid.NewGuid():N}.ts");
        try
        {
            using (var file = File.Create(path))
            {
                foreach (var packet in TestMedia.EncodeFrames(60))
                {
                    var bytes = muxer.Mux(packet);
                    Assert.Equal(0, bytes.Length % TsMuxer.PacketSize);
                    file.Write(bytes);
                }
            }

            Assert.Equal("h264,320,240,60", TestMedia.Probe(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [RequiresFfmpegFact]
    public void Encoder_HandlesOddWindowDimensions_ByPaddingToEvenSize()
    {
        var packets = new List<EncodedPacket>();
        using (var encoder = new FfmpegEncoder(FfmpegLocator.FindFfmpeg()!, "libx264"))
        {
            encoder.PacketReady += p => { lock (packets) packets.Add(p); };
            for (var i = 0; i < 15; i++) encoder.Submit(TestMedia.Frame(i, width: 321, height: 241));
        }

        Assert.Equal(15, packets.Count);
        Assert.True(packets[0].IsKeyFrame);
        Assert.All(packets, p =>
        {
            Assert.Equal(322, p.Width);
            Assert.Equal(242, p.Height);
        });

        var muxer = new TsMuxer();
        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-odd-{Guid.NewGuid():N}.ts");
        try
        {
            using (var file = File.Create(path))
                foreach (var p in packets) file.Write(muxer.Mux(p));

            Assert.Equal("h264,322,242,15", TestMedia.Probe(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [RequiresFfmpegFact]
    public void Encoder_RestartsAutomatically_WhenFrameResolutionChanges()
    {
        var packets = new List<EncodedPacket>();
        using (var encoder = new FfmpegEncoder(FfmpegLocator.FindFfmpeg()!, "libx264"))
        {
            encoder.PacketReady += p => { lock (packets) packets.Add(p); };
            for (var i = 0; i < 10; i++) encoder.Submit(TestMedia.Frame(i, width: 320, height: 240));
            for (var i = 10; i < 20; i++) encoder.Submit(TestMedia.Frame(i, width: 480, height: 360));
        }

        Assert.Equal(20, packets.Count);
        Assert.All(packets.Take(10), p => Assert.Equal((320, 240), (p.Width, p.Height)));
        Assert.All(packets.Skip(10), p => Assert.Equal((480, 360), (p.Width, p.Height)));
        Assert.True(packets[10].IsKeyFrame, "first packet at the new resolution must be a keyframe");
        Assert.True(packets.Zip(packets.Skip(1)).All(p => p.Second.Timestamp > p.First.Timestamp), "timestamps must stay strictly monotonic");
    }

    [Fact]
    public void EncoderArguments_ScalesDownCapturesAbove1080p_PreservingAspectRatio()
    {
        Assert.Equal((1920, 1080, false), FfmpegEncoder.OutputDimensions(1920, 1080));
        Assert.Equal((1920, 1080, true), FfmpegEncoder.OutputDimensions(3840, 2160));
        Assert.Equal((1920, 1080, true), FfmpegEncoder.OutputDimensions(2560, 1440));
        Assert.Equal((1728, 1080, true), FfmpegEncoder.OutputDimensions(2560, 1600));

        var args4k = FfmpegEncoder.BuildArguments("h264_nvenc", 3840, 2160, 60, 10000);
        Assert.Contains("3840x2160", args4k);
        Assert.Contains("scale=1920:1080:flags=bilinear,format=nv12", args4k);

        var args1080p = FfmpegEncoder.BuildArguments("h264_nvenc", 1920, 1080, 60, 10000);
        Assert.Contains("format=nv12", args1080p);
        Assert.DoesNotContain(args1080p, a => a.Contains("scale=", StringComparison.Ordinal));
    }

    [RequiresFfmpegFact]
    public void Encoder_DownscalesInputExceedingMaxResolution_AndFfprobeSeesScaledSize()
    {
        var packets = new List<EncodedPacket>();
        using (var encoder = new FfmpegEncoder(FfmpegLocator.FindFfmpeg()!, "libx264", maxWidth: 320, maxHeight: 180))
        {
            encoder.PacketReady += p => { lock (packets) packets.Add(p); };
            for (var i = 0; i < 15; i++) encoder.Submit(TestMedia.Frame(i, width: 640, height: 360));
        }

        Assert.Equal(15, packets.Count);
        Assert.All(packets, p => Assert.Equal((320, 180), (p.Width, p.Height)));

        var muxer = new TsMuxer();
        var path = Path.Combine(Path.GetTempPath(), $"dualdisplay-scaled-{Guid.NewGuid():N}.ts");
        try
        {
            using (var file = File.Create(path))
                foreach (var p in packets) file.Write(muxer.Mux(p));

            Assert.Equal("h264,320,180,15", TestMedia.Probe(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [RequiresFfmpegFact]
    public async Task FfmpegLocator_PicksWorkingCodecWithLowLatencyFlags()
    {
        var codec = await FfmpegLocator.PickCodecAsync(FfmpegLocator.FindFfmpeg()!);
        Assert.NotNull(codec);
        Assert.Contains(codec!, FfmpegLocator.PreferredCodecs);
    }
}
