using System.Diagnostics;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Video;
using Xunit;

namespace DualDisplay.Core.Tests;

/// <summary>A test that needs ffmpeg on PATH; skipped otherwise.</summary>
public sealed class RequiresFfmpegFactAttribute : FactAttribute
{
    public RequiresFfmpegFactAttribute()
    {
        if (FfmpegLocator.FindFfmpeg() is null) Skip = "ffmpeg is not on PATH.";
    }
}

internal static class TestMedia
{
    /// <summary>A BGRA frame whose colour changes over time, so the encoder produces real P-frames.</summary>
    public static CapturedFrame Frame(int index, int width = 320, int height = 240, int frameRate = 30)
    {
        var pixels = new byte[width * height * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = (byte)(index * 8);
            pixels[i + 1] = (byte)(i / 4 % width);
            pixels[i + 2] = (byte)(i / 4 / width);
            pixels[i + 3] = 255;
        }
        return new CapturedFrame(width, height, TimeSpan.FromSeconds((double)index / frameRate), 0, pixels);
    }

    /// <summary>Encodes <paramref name="count"/> synthetic frames with libx264 and returns the packets.</summary>
    public static IReadOnlyList<EncodedPacket> EncodeFrames(int count)
    {
        var packets = new List<EncodedPacket>();
        using (var encoder = new FfmpegEncoder(FfmpegLocator.FindFfmpeg()!, "libx264"))
        {
            encoder.PacketReady += p => { lock (packets) packets.Add(p); };
            for (var i = 0; i < count; i++) encoder.Submit(Frame(i));
        }
        return packets;
    }

    /// <summary>Runs ffprobe on a file and returns "codec,width,height,frames" for the first video stream.</summary>
    /// <remarks>For MPEG-TS, ffprobe lists the stream twice (under its program and on its own), so only the first line is used.</remarks>
    public static string Probe(string path)
    {
        var ffprobe = Path.Combine(Path.GetDirectoryName(FfmpegLocator.FindFfmpeg())!, OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe");
        var info = new ProcessStartInfo(ffprobe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (var arg in new[] { "-v", "error", "-count_frames", "-select_streams", "v:0", "-show_entries", "stream=codec_name,width,height,nb_read_frames", "-of", "csv=p=0", path })
            info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEnd();
        var errors = process.StandardError.ReadToEnd();
        process.WaitForExit();
        var firstLine = output.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault() ?? "";
        return firstLine + (string.IsNullOrWhiteSpace(errors) ? "" : " ERR " + errors.Trim());
    }
}
