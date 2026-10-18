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

    private readonly string _ffmpegPath;
    private readonly int _bitrateKbps;
    private readonly AdtsSplitter _splitter = new();
    private readonly object _startLock = new();

    private Process? _process;
    private Stream? _stdin;
    private Task? _reader;
    private int _sampleRate, _channels;
    private long _frameIndex;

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
        if (frame.Pcm.IsEmpty) return;

        EnsureStarted(frame.SampleRate, frame.Channels);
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

    internal static IReadOnlyList<string> BuildArguments(int sampleRate, int channels, int bitrateKbps) =>
    [
        "-hide_banner", "-loglevel", "error",
        "-f", "s16le", "-ar", $"{sampleRate}", "-ac", $"{channels}", "-i", "pipe:0",
        // AAC-LC, downmixed to stereo: a 5.1 default device still yields a track TVs and Chromecasts play.
        // Sample rate is left unchanged so the per-frame timestamps (derived from the input rate) stay correct.
        "-c:a", "aac", "-b:a", $"{bitrateKbps}k", "-ac", "2",
        // Flush every packet so audio doesn't lag the video while ffmpeg fills an output buffer.
        "-flush_packets", "1", "-f", "adts", "pipe:1",
    ];

    private void EnsureStarted(int sampleRate, int channels)
    {
        if (_process is not null) return;
        lock (_startLock)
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
            _stdin = process.StandardInput.BaseStream;
            _reader = Task.Run(() => ReadOutputAsync(process));
            _process = process;
        }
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
        if (process.ExitCode != 0) Failed?.Invoke(string.IsNullOrWhiteSpace(errors) ? $"ffmpeg (audio) exited with code {process.ExitCode}" : errors.Trim());
    }

    private void Emit(ReadOnlyMemory<byte> adtsFrame)
    {
        var timestamp = TimeSpan.FromSeconds((double)(_frameIndex++ * SamplesPerFrame) / _sampleRate);
        PacketReady?.Invoke(new EncodedAudio(adtsFrame, timestamp));
    }

    /// <summary>Closes ffmpeg's input and waits for it to flush the last frames.</summary>
    public void Dispose()
    {
        if (_process is null) return;
        try { _stdin?.Dispose(); } catch (IOException) { }
        if (!_process.WaitForExit(2000)) _process.Kill();
        _reader?.Wait(2000);
        _process.Dispose();
        _process = null;
    }
}

/// <summary>
/// Splits a raw ADTS AAC byte stream into individual frames, keeping any partial frame at the end of one
/// read until the rest arrives. Each ADTS frame carries its own length in its 7-byte header.
/// </summary>
internal sealed class AdtsSplitter
{
    private byte[] _pending = [];

    public IEnumerable<ReadOnlyMemory<byte>> Push(ReadOnlySpan<byte> data)
    {
        var combined = new byte[_pending.Length + data.Length];
        _pending.CopyTo(combined, 0);
        data.CopyTo(combined.AsSpan(_pending.Length));

        var frames = new List<ReadOnlyMemory<byte>>();
        var pos = 0;
        while (combined.Length - pos >= 7)
        {
            // ADTS sync word is 12 set bits: 0xFF followed by a byte whose top four bits are 1.
            if (combined[pos] != 0xFF || (combined[pos + 1] & 0xF0) != 0xF0) { pos++; continue; }

            // frame_length is 13 bits spanning the low 2 bits of byte 3, all of byte 4, and the top 3 bits of byte 5.
            var frameLength = ((combined[pos + 3] & 0x03) << 11) | (combined[pos + 4] << 3) | ((combined[pos + 5] >> 5) & 0x07);
            if (frameLength < 7) { pos++; continue; } // not a real header, keep scanning
            if (combined.Length - pos < frameLength) break; // the rest of this frame hasn't arrived yet

            frames.Add(combined.AsSpan(pos, frameLength).ToArray());
            pos += frameLength;
        }

        _pending = combined.AsSpan(pos).ToArray();
        return frames;
    }
}
