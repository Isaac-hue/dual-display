using System.Diagnostics;

namespace DualDisplay.Core.Video;

/// <summary>Finds ffmpeg and picks the fastest H.264 encoder that actually works on this machine.</summary>
public static class FfmpegLocator
{
    /// <summary>Hardware encoders first; libx264 is the software fallback.</summary>
    public static readonly string[] PreferredCodecs = ["h264_nvenc", "h264_qsv", "h264_amf", "h264_mf", "libx264"];

    public static string? FindFfmpeg()
    {
        var exe = OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg";
        var candidates = new List<string> { Path.Combine(AppContext.BaseDirectory, exe) };
        var path = Environment.GetEnvironmentVariable("PATH") ?? "";
        candidates.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).Select(dir => Path.Combine(dir, exe)));
        return candidates.FirstOrDefault(File.Exists);
    }

    /// <summary>
    /// Returns the first codec that can encode a test frame. Listing encoders isn't enough:
    /// ffmpeg builds include NVENC/QSV/AMF even on machines without that GPU.
    /// </summary>
    public static async Task<string?> PickCodecAsync(string ffmpegPath, CancellationToken cancellationToken = default)
    {
        foreach (var codec in PreferredCodecs)
        {
            if (await CanEncodeAsync(ffmpegPath, codec, cancellationToken).ConfigureAwait(false)) return codec;
        }
        return null;
    }

    private static async Task<bool> CanEncodeAsync(string ffmpegPath, string codec, CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in new[] { "-hide_banner", "-loglevel", "error", "-f", "lavfi", "-i", "color=black:s=320x240:r=30", "-frames:v", "3", "-vf", "format=nv12", "-c:v", codec, "-g", "15", "-bf", "0" })
            startInfo.ArgumentList.Add(arg);
        foreach (var opt in FfmpegEncoder.LowLatencyOptions(codec))
            startInfo.ArgumentList.Add(opt);
        foreach (var arg in new[] { "-f", "null", "-" })
            startInfo.ArgumentList.Add(arg);

        using var process = Process.Start(startInfo);
        if (process is null) return false;
        ChildProcessJob.Attach(process);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            await Task.WhenAll(process.StandardOutput.ReadToEndAsync(timeout.Token), process.StandardError.ReadToEndAsync(timeout.Token)).ConfigureAwait(false);
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            return process.ExitCode == 0;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            return false;
        }
    }
}
