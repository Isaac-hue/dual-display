using DualDisplay.Core.Dlna;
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
}
