using System.Diagnostics;
using DualDisplay.Core.Pipeline;

namespace DualDisplay.Core.Video;

/// <summary>
/// Encodes little-endian 16-bit PCM to AAC by piping it through ffmpeg, producing ADTS frames that drop
/// straight into an MPEG-TS stream next to the H.264 video. Each ADTS frame is one access unit (1024 samples),
/// so timestamps can be derived from the running sample count.
/// </summary>
public sealed class FfmpegAacEncoder : IAudioEncoder
{
    /// <summary>AAC-LC always codes 1024 samples per frame, which fixes each frame's duration.</summary>
    private const int SamplesPerFrame = 1024;

    /// <summary>
    /// Output sample rate in Hz. Resampling to 48 kHz stereo guarantees compatibility with Cast Streaming
    /// (<c>timeBase: "1/48000"</c>), DLNA TVs, and browsers regardless of the PC's WASAPI mixer rate (44.1 / 48 / 96 kHz).
    /// </summary>
    public const int OutputSampleRate = 48000;

    private readonly string _ffmpegPath;
    private readonly int _bitrateKbps;
    private readonly AdtsSplitter _splitter = new();
    private readonly object _lock = new();

    private Process? _process;
    private Stream? _stdin;
    private Task? _reader;
    private int _sampleRate, _channels;
    private long _frameIndex;
    private bool _disposed;

    public FfmpegAacEncoder(string ffmpegPath, int bitrateKbps = 160)
    {
        _ffmpegPath = ffmpegPath;
        _bitrateKbps = bitrateKbps;
    }

    public event Action<EncodedAudio>? PacketReady;

    /// <summary>Raised with ffmpeg's error output if the process exits unexpectedly.</summary>
    public event Action<string>? Failed;

    public void Submit(AudioFrame frame)
    {
        if (frame.Pcm.IsEmpty || frame.SampleRate <= 0 || frame.Channels <= 0) return;

        lock (_lock)
        {
            if (_disposed) return;
            EnsureStartedLocked(frame.SampleRate, frame.Channels);
            if (frame.SampleRate != _sampleRate || frame.Channels != _channels) return; // format settled on the first block

            try
            {
                _stdin!.Write(frame.Pcm.Span);
            }
            catch (IOException)
            {
                // ffmpeg exited; the reader task reports why.
            }
        }
    }

    internal static IReadOnlyList<string> BuildArguments(int sampleRate, int channels, int bitrateKbps) =>
    [
        "-hide_banner", "-loglevel", "error",
        "-f", "s16le", "-ar", $"{sampleRate}", "-ac", $"{channels}", "-i", "pipe:0",
        // AAC-LC, resampled to 48 kHz stereo: a 5.1 or 44.1 kHz default device still yields a uniform track
        // that Cast Streaming (1/48000), DLNA TVs, and browsers play without rate mismatches.
        "-c:a", "aac", "-b:a", $"{bitrateKbps}k", "-ar", $"{OutputSampleRate}", "-ac", "2",
        // Flush every packet so audio doesn't lag the video while ffmpeg fills an output buffer.
        "-flush_packets", "1", "-f", "adts", "pipe:1",
    ];

    private void EnsureStartedLocked(int sampleRate, int channels)
    {
        if (_process is not null) return;

        _sampleRate = sampleRate;
        _channels = channels;

        var startInfo = new ProcessStartInfo(_ffmpegPath)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var arg in BuildArguments(sampleRate, channels, _bitrateKbps)) startInfo.ArgumentList.Add(arg);

        var process = Process.Start(startInfo) ?? throw new InvalidOperationException("Could not start ffmpeg for audio.");
        ChildProcessJob.Attach(process);
        _stdin = process.StandardInput.BaseStream;
        _reader = Task.Run(() => ReadOutputAsync(process));
        _process = process;
    }

    private async Task ReadOutputAsync(Process process)
    {
        var stderr = process.StandardError.ReadToEndAsync();
        var stdout = process.StandardOutput.BaseStream;
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await stdout.ReadAsync(buffer).ConfigureAwait(false)) > 0)
        {
            foreach (var frame in _splitter.Push(buffer.AsSpan(0, read))) Emit(frame);
        }

        await process.WaitForExitAsync().ConfigureAwait(false);
        var errors = await stderr.ConfigureAwait(false);
        if (process.ExitCode != 0 && !_disposed)
        {
            if (string.IsNullOrWhiteSpace(errors) && FfmpegEncoder.IsHostShutdownExitCode(process.ExitCode))
                DualDisplay.Core.Diagnostics.DiagnosticLog.Info($"Audio encoder terminated by OS shutdown (exit code {process.ExitCode}).");
            else
                Failed?.Invoke(string.IsNullOrWhiteSpace(errors) ? $"ffmpeg (audio) exited with code {process.ExitCode}" : errors.Trim());
        }
    }

    private void Emit(ReadOnlyMemory<byte> adtsFrame)
    {
        var timestamp = TimeSpan.FromSeconds((double)(_frameIndex++ * SamplesPerFrame) / OutputSampleRate);
        PacketReady?.Invoke(new EncodedAudio(adtsFrame, timestamp));
    }

    /// <summary>Closes ffmpeg's input and waits for it to flush the last frames.</summary>
    public void Dispose()
    {
        Process? process;
        Stream? stdin;
        Task? reader;
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
            process = _process;
            stdin = _stdin;
            reader = _reader;
            _process = null;
            _stdin = null;
            _reader = null;
        }
        if (process is null) return;
        try { stdin?.Dispose(); } catch (IOException) { }
        try
        {
            if (!process.WaitForExit(2000)) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        try { reader?.Wait(2000); } catch (AggregateException) { }
        process.Dispose();
    }
}

/// <summary>
/// Splits a raw ADTS AAC byte stream into individual frames, keeping any partial frame at the end of one
/// read until the rest arrives. Each ADTS frame carries its own length in its 7-byte header.
/// </summary>
internal sealed class AdtsSplitter
{
    private byte[] _buffer = new byte[8 * 1024];
    private int _start;
    private int _end;

    public IEnumerable<ReadOnlyMemory<byte>> Push(ReadOnlySpan<byte> data)
    {
        Append(data);

        var frames = new List<ReadOnlyMemory<byte>>();
        var pos = _start;
        while (_end - pos >= 7)
        {
            // ADTS sync word is 12 set bits: 0xFF followed by a byte whose top four bits are 1.
            if (_buffer[pos] != 0xFF || (_buffer[pos + 1] & 0xF0) != 0xF0) { pos++; continue; }

            // frame_length is 13 bits spanning the low 2 bits of byte 3, all of byte 4, and the top 3 bits of byte 5.
            var frameLength = ((_buffer[pos + 3] & 0x03) << 11) | (_buffer[pos + 4] << 3) | ((_buffer[pos + 5] >> 5) & 0x07);
            if (frameLength < 7) { pos++; continue; } // not a real header, keep scanning
            if (_end - pos < frameLength) break; // the rest of this frame hasn't arrived yet

            frames.Add(_buffer.AsSpan(pos, frameLength).ToArray());
            pos += frameLength;
        }

        _start = pos;
        if (_start == _end) _start = _end = 0;
        return frames;
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        var unread = _end - _start;
        if (_buffer.Length - _end < data.Length)
        {
            if (_buffer.Length - unread >= data.Length)
            {
                _buffer.AsSpan(_start, unread).CopyTo(_buffer);
                _start = 0;
                _end = unread;
            }
            else
            {
                var nextSize = Math.Max(_buffer.Length * 2, unread + data.Length);
                var grown = new byte[nextSize];
                _buffer.AsSpan(_start, unread).CopyTo(grown);
                _buffer = grown;
                _start = 0;
                _end = unread;
            }
        }
        data.CopyTo(_buffer.AsSpan(_end));
        _end += data.Length;
    }
}
