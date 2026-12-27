using System.Collections.Concurrent;
using System.Diagnostics;
using DualDisplay.Core.Diagnostics;
using DualDisplay.Core.Pipeline;

namespace DualDisplay.Core.Video;

/// <summary>
/// Encodes BGRA frames to H.264 by piping them through ffmpeg, using the GPU encoder when one is available
/// (NVIDIA NVENC, Intel Quick Sync, AMD AMF, Media Foundation) and libx264 otherwise.
/// Output is Annex B with an access unit delimiter per frame, which <see cref="AnnexBSplitter"/> cuts into packets.
/// </summary>
public sealed class FfmpegEncoder : IVideoEncoder
{
    /// <summary>
    /// Default output resolution cap (1080p). Many Android TVs and Chromecasts cap H.264 hardware decoding at
    /// 1080p60 (Level 4.2) and show a black screen if fed a 4K60 H.264 stream (Level 5.2).
    /// </summary>
    public const int DefaultMaxWidth = 1920;
    public const int DefaultMaxHeight = 1080;

    /// <summary>Default keyframe interval in seconds (0.5 s for HLS/DLNA; native Cast/Browser can use 1.0 s).</summary>
    public const double DefaultKeyFrameIntervalSeconds = 0.5;

    private readonly string _ffmpegPath;
    private readonly string _codec;
    private readonly int _frameRate;
    private readonly int _bitrateKbps;
    private readonly int _maxWidth;
    private readonly int _maxHeight;
    private readonly double _keyFrameIntervalSeconds;
    private readonly object _lock = new();

    private Process? _process;
    private Stream? _stdin;
    private Task? _reader;
    private int _inputWidth, _inputHeight;
    private int _encodedWidth, _encodedHeight;
    private bool _disposed;

    /// <summary>
    /// The capture time of each frame handed to ffmpeg, in order, so every encoded packet can carry the wall-clock
    /// time of the frame it came from.
    /// </summary>
    private ConcurrentQueue<TimeSpan> _frameTimes = new();
    private TimeSpan _lastTimestamp;

    public FfmpegEncoder(
        string ffmpegPath,
        string codec,
        int frameRate = 30,
        int bitrateKbps = 8000,
        int maxWidth = DefaultMaxWidth,
        int maxHeight = DefaultMaxHeight,
        double keyFrameIntervalSeconds = DefaultKeyFrameIntervalSeconds)
    {
        _ffmpegPath = ffmpegPath;
        _codec = codec;
        _frameRate = Math.Max(1, frameRate);
        _bitrateKbps = bitrateKbps;
        _maxWidth = Math.Max(2, maxWidth);
        _maxHeight = Math.Max(2, maxHeight);
        _keyFrameIntervalSeconds = Math.Clamp(keyFrameIntervalSeconds, 0.25, 4.0);
    }

    public event Action<EncodedPacket>? PacketReady;

    /// <summary>Raised with ffmpeg's error output if the process exits unexpectedly.</summary>
    public event Action<string>? Failed;

    public string Codec => _codec;

    /// <summary>
    /// Exit codes Windows assigns when terminating a console child process during user logoff / OS shutdown
    /// (<c>0x40010004</c> = <c>DBG_TERMINATE_PROCESS</c>, <c>0xC000013A</c> = <c>STATUS_CONTROL_C_EXIT</c>).
    /// </summary>
    internal static bool IsHostShutdownExitCode(int exitCode) =>
        exitCode is 0x40010004 or unchecked((int)0xC000013A);

    /// <summary>Rounds odd or 1-pixel window dimensions up to the nearest even size required by 4:2:0 H.264 (NV12).</summary>
    internal static int EvenDimension(int value) => Math.Max(2, (value + 1) & ~1);

    /// <summary>
    /// Computes the even H.264 output dimensions for an input frame, preserving aspect ratio and downscaling
    /// only when the input exceeds <paramref name="maxWidth"/> × <paramref name="maxHeight"/>.
    /// </summary>
    internal static (int Width, int Height, bool Scaled) OutputDimensions(
        int width, int height, int maxWidth = DefaultMaxWidth, int maxHeight = DefaultMaxHeight)
    {
        if (width <= maxWidth && height <= maxHeight)
            return (EvenDimension(width), EvenDimension(height), false);

        var scale = Math.Min((double)maxWidth / width, (double)maxHeight / height);
        var capW = Math.Max(2, maxWidth & ~1);
        var capH = Math.Max(2, maxHeight & ~1);
        var outW = Math.Clamp(((int)Math.Round(width * scale)) & ~1, 2, capW);
        var outH = Math.Clamp(((int)Math.Round(height * scale)) & ~1, 2, capH);
        return (outW, outH, true);
    }

    public void Submit(CapturedFrame frame)
    {
        if (frame.Pixels.IsEmpty) throw new ArgumentException("FfmpegEncoder needs CPU pixels; enable readback on the capture.", nameof(frame));
        if (frame.Width <= 0 || frame.Height <= 0) return;

        lock (_lock)
        {
            if (_disposed) return;

            if (_process is not null && (frame.Width != _inputWidth || frame.Height != _inputHeight))
            {
                // Window or display changed size: flush and close the old encoder, then start a new one at the new size.
                StopProcessLocked();
            }

            EnsureStartedLocked(frame.Width, frame.Height);

            try
            {
                // Queued before the write so the reader thread always has it by the time the packet comes back.
                _frameTimes.Enqueue(frame.Timestamp);
                _stdin!.Write(frame.Pixels.Span);
            }
            catch (IOException)
            {
                // ffmpeg exited; the reader task reports why.
            }
        }
    }

    /// <summary>ffmpeg can't take keyframe requests over a pipe, so the stream uses a short keyframe interval instead.</summary>
    public void RequestKeyFrame() { }

    internal static IReadOnlyList<string> BuildArguments(
        string codec, int width, int height, int frameRate, int bitrateKbps,
        int maxWidth = DefaultMaxWidth, int maxHeight = DefaultMaxHeight,
        double keyFrameIntervalSeconds = DefaultKeyFrameIntervalSeconds)
    {
        var (outWidth, outHeight, scaled) = OutputDimensions(width, height, maxWidth, maxHeight);
        var vf = scaled
            ? $"scale={outWidth}:{outHeight}:flags=bilinear,format=nv12"
            : outWidth == width && outHeight == height
                ? "format=nv12"
                : $"pad={outWidth}:{outHeight}:0:0:black,format=nv12";
        var gopSize = Math.Max(1, (int)Math.Round(frameRate * Math.Clamp(keyFrameIntervalSeconds, 0.25, 4.0)));

        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error",
            "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{width}x{height}", "-framerate", $"{frameRate}", "-i", "pipe:0",
            "-an", "-vf", vf,
            "-c:v", codec,
            // Half-second keyframes for HLS/DLNA keep segment lag low; native Cast Streaming / browser sinks use
            // 1-second keyframes to halve keyframe UDP bursts while still recovering within a second.
            "-g", $"{gopSize}", "-bf", "0",
            // Half-second VBV buffer keeps text sharp while preventing 200+ packet (~300 KB) keyframe spikes
            // that stall Wi-Fi pacing and cause visible blinks during slide transitions.
            "-b:v", $"{bitrateKbps}k", "-maxrate", $"{bitrateKbps}k", "-bufsize", $"{Math.Max(1000, bitrateKbps / 2)}k",
        };
        args.AddRange(LowLatencyOptions(codec));
        // Flush every packet: otherwise ffmpeg buffers ~32 KB of output, which adds latency on static screens.
        args.AddRange(["-bsf:v", "h264_metadata=aud=insert", "-flush_packets", "1", "-f", "h264", "pipe:1"]);
        return args;
    }

    internal static string[] LowLatencyOptions(string codec) => codec switch
    {
        "h264_nvenc" => ["-preset", "p1", "-tune", "ull", "-zerolatency", "1"],
        "h264_qsv" => ["-preset", "veryfast", "-look_ahead", "0"],
        "h264_amf" => ["-usage", "ultralowlatency", "-quality", "speed"],
        "h264_mf" => ["-scenario", "display_remoting"],
        "libx264" => ["-preset", "veryfast", "-tune", "zerolatency", "-profile:v", "high"],
        _ => [],
    };

    private void EnsureStartedLocked(int width, int height)
    {
        if (_process is not null) return;

        _inputWidth = width;
        _inputHeight = height;
        var (outWidth, outHeight, scaled) = OutputDimensions(width, height, _maxWidth, _maxHeight);
        _encodedWidth = outWidth;
        _encodedHeight = outHeight;
        if (scaled)
            DiagnosticLog.Info($"Scaling captured video from {width}x{height} to {outWidth}x{outHeight} for TV compatibility.");
        var frameTimes = new ConcurrentQueue<TimeSpan>();
        _frameTimes = frameTimes;

        var startInfo = new ProcessStartInfo(_ffmpegPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in BuildArguments(_codec, width, height, _frameRate, _bitrateKbps, _maxWidth, _maxHeight, _keyFrameIntervalSeconds))
            startInfo.ArgumentList.Add(arg);

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start ffmpeg.");
        ChildProcessJob.Attach(process);
        _stdin = process.StandardInput.BaseStream;
        _reader = Task.Run(() => ReadOutputAsync(process, frameTimes, outWidth, outHeight));
        _process = process;
    }

    private async Task ReadOutputAsync(Process process, ConcurrentQueue<TimeSpan> frameTimes, int encodedWidth, int encodedHeight)
    {
        var splitter = new AnnexBSplitter();
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.BaseStream;
        var buffer = new byte[256 * 1024];
        int read;
        while ((read = await stdout.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            foreach (var unit in splitter.Push(buffer.AsSpan(0, read))) Emit(unit, frameTimes, encodedWidth, encodedHeight);
        }
        if (splitter.Flush() is { } last) Emit(last, frameTimes, encodedWidth, encodedHeight);

        await process.WaitForExitAsync().ConfigureAwait(false);
        var errors = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0 && !_disposed)
        {
            if (string.IsNullOrWhiteSpace(errors) && IsHostShutdownExitCode(process.ExitCode))
            {
                DiagnosticLog.Info($"Video encoder ({_codec}) terminated by OS shutdown (exit code {process.ExitCode}).");
            }
            else
            {
                Failed?.Invoke(string.IsNullOrWhiteSpace(errors) ? $"ffmpeg exited with code {process.ExitCode}" : errors.Trim());
            }
        }
    }

    private void Emit(AccessUnit unit, ConcurrentQueue<TimeSpan> frameTimes, int encodedWidth, int encodedHeight)
    {
        // No B-frames (-bf 0), so ffmpeg returns one access unit per input frame in capture order: each one takes
        // the wall-clock time of the frame that produced it. Counting frames instead (index / frame rate) would
        // make the stream run slow whenever the PC can't sustain the nominal rate, and that error accumulates
        // without limit -- the TVs fall further and further behind real time and their buffer runs dry.
        // If the queue is somehow empty, carry on from the last time so the stream never jumps backwards.
        var timestamp = frameTimes.TryDequeue(out var captured)
            ? captured
            : _lastTimestamp + TimeSpan.FromSeconds(1.0 / _frameRate);
        if (timestamp < _lastTimestamp) timestamp = _lastTimestamp + TimeSpan.FromTicks(1);
        _lastTimestamp = timestamp;
        PacketReady?.Invoke(new EncodedPacket(unit.Data, timestamp, unit.IsKeyFrame, encodedWidth, encodedHeight));
    }

    private void StopProcessLocked()
    {
        if (_process is null) return;
        var process = _process;
        var stdin = _stdin;
        var reader = _reader;
        _process = null;
        _stdin = null;
        _reader = null;

        try { stdin?.Dispose(); } catch (IOException) { }
        try
        {
            if (!process.WaitForExit(2000)) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        try { reader?.Wait(2000); } catch (AggregateException) { }
        process.Dispose();
    }

    /// <summary>Closes ffmpeg's input and waits for it to flush the last frames.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            StopProcessLocked();
        }
    }
}
