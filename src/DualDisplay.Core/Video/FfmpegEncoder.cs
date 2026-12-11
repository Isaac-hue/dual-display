using System.Collections.Concurrent;
using System.Diagnostics;
using DualDisplay.Core.Pipeline;

namespace DualDisplay.Core.Video;

/// <summary>
/// Encodes BGRA frames to H.264 by piping them through ffmpeg, using the GPU encoder when one is available
/// (NVIDIA NVENC, Intel Quick Sync, AMD AMF, Media Foundation) and libx264 otherwise.
/// Output is Annex B with an access unit delimiter per frame, which <see cref="AnnexBSplitter"/> cuts into packets.
/// </summary>
public sealed class FfmpegEncoder : IVideoEncoder
{
    private readonly string _ffmpegPath;
    private readonly string _codec;
    private readonly int _frameRate;
    private readonly int _bitrateKbps;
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

    public FfmpegEncoder(string ffmpegPath, string codec, int frameRate = 30, int bitrateKbps = 8000)
    {
        _ffmpegPath = ffmpegPath;
        _codec = codec;
        _frameRate = Math.Max(1, frameRate);
        _bitrateKbps = bitrateKbps;
    }

    public event Action<EncodedPacket>? PacketReady;

    /// <summary>Raised with ffmpeg's error output if the process exits unexpectedly.</summary>
    public event Action<string>? Failed;

    public string Codec => _codec;

    /// <summary>Rounds odd or 1-pixel window dimensions up to the nearest even size required by 4:2:0 H.264 (NV12).</summary>
    internal static int EvenDimension(int value) => Math.Max(2, (value + 1) & ~1);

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

    /// <summary>ffmpeg can't take keyframe requests over a pipe, so the stream uses a half-second keyframe interval instead.</summary>
    public void RequestKeyFrame() { }

    internal static IReadOnlyList<string> BuildArguments(string codec, int width, int height, int frameRate, int bitrateKbps)
    {
        var evenWidth = EvenDimension(width);
        var evenHeight = EvenDimension(height);
        var vf = evenWidth == width && evenHeight == height
            ? "format=nv12"
            : $"pad={evenWidth}:{evenHeight}:0:0:black,format=nv12";

        var args = new List<string>
        {
            "-hide_banner", "-loglevel", "error",
            "-f", "rawvideo", "-pix_fmt", "bgra", "-s", $"{width}x{height}", "-framerate", $"{frameRate}", "-i", "pipe:0",
            "-an", "-vf", vf,
            "-c:v", codec,
            // A keyframe twice a second (not once) halves how far behind the live edge the TVs sit, so switching
            // slides/scriptures and starting a stream show up about twice as fast. HLS segments split on keyframes.
            "-g", $"{Math.Max(1, frameRate / 2)}", "-bf", "0",
            // A full-second rate-control buffer (rather than half) lets detailed/complex frames spend more bits,
            // which keeps text and fine screen detail sharp instead of smearing under the bitrate cap.
            "-b:v", $"{bitrateKbps}k", "-maxrate", $"{bitrateKbps}k", "-bufsize", $"{bitrateKbps}k",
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
        "h264_mf" => ["-scenario", "display_remoting", "-hw_encoding", "1"],
        "libx264" => ["-preset", "veryfast", "-tune", "zerolatency", "-profile:v", "high"],
        _ => [],
    };

    private void EnsureStartedLocked(int width, int height)
    {
        if (_process is not null) return;

        _inputWidth = width;
        _inputHeight = height;
        _encodedWidth = EvenDimension(width);
        _encodedHeight = EvenDimension(height);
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
        foreach (var arg in BuildArguments(_codec, width, height, _frameRate, _bitrateKbps)) startInfo.ArgumentList.Add(arg);

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start ffmpeg.");
        ChildProcessJob.Attach(process);
        _stdin = process.StandardInput.BaseStream;
        var outWidth = _encodedWidth;
        var outHeight = _encodedHeight;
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
            Failed?.Invoke(string.IsNullOrWhiteSpace(errors) ? $"ffmpeg exited with code {process.ExitCode}" : errors.Trim());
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
