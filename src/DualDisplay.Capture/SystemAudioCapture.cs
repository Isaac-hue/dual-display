using System.Diagnostics;
using System.Runtime.Versioning;
using DualDisplay.Core.Pipeline;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace DualDisplay.Capture;

/// <summary>
/// Captures the PC's system audio (everything playing out of the default speakers) with WASAPI loopback and
/// emits it as 16-bit PCM at a steady, wall-clock pace. WASAPI delivers nothing while the PC is silent, which
/// would let audio drift behind the video; a pacing thread fills those gaps with silence so the audio timeline
/// always matches real time and stays aligned with the screen.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SystemAudioCapture : IAudioCapture
{
    private static readonly TimeSpan EmitInterval = TimeSpan.FromMilliseconds(20);

    /// <summary>Most we'll hold if the pacing thread stalls, so a backlog can't grow without bound.</summary>
    private const double MaxBufferSeconds = 1.0;

    private readonly object _lock = new();
    private readonly List<byte> _buffer = [];
    private WasapiLoopbackCapture? _capture;
    private WaveFormat? _format;
    private Thread? _pump;
    private volatile bool _running;
    private int _sampleRate = 48000;
    private int _channels = 2;

    public event Action<AudioFrame>? FrameArrived;

    public void Start()
    {
        if (_running) return;

        _capture = new WasapiLoopbackCapture();
        _format = _capture.WaveFormat;
        _sampleRate = _format.SampleRate;
        _channels = _format.Channels;
        _capture.DataAvailable += OnData;
        _capture.StartRecording();

        _running = true;
        _pump = new Thread(PumpLoop) { IsBackground = true, Name = "SystemAudioPump" };
        _pump.Start();
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0) return;
        var pcm = ConvertToPcm16(e.Buffer, e.BytesRecorded, _format!);
        if (pcm.Length == 0) return;

        lock (_lock)
        {
            _buffer.AddRange(pcm);
            var cap = (int)(_sampleRate * _channels * 2 * MaxBufferSeconds);
            if (_buffer.Count > cap) _buffer.RemoveRange(0, _buffer.Count - cap);
        }
    }

    private void PumpLoop()
    {
        var clock = Stopwatch.StartNew();
        var frameBytes = _channels * 2;
        var bytesPerSecond = (long)_sampleRate * frameBytes;
        long emitted = 0;

        while (_running)
        {
            Thread.Sleep(EmitInterval);

            // How many bytes should have been produced by now, rounded down to a whole sample frame.
            var target = (long)(clock.Elapsed.TotalSeconds * bytesPerSecond);
            target -= target % frameBytes;
            var need = (int)(target - emitted);
            if (need <= 0) continue;

            var outBuffer = new byte[need]; // anything not filled from the buffer stays zero = silence
            lock (_lock)
            {
                var take = Math.Min(need, _buffer.Count);
                if (take > 0)
                {
                    _buffer.CopyTo(0, outBuffer, 0, take);
                    _buffer.RemoveRange(0, take);
                }
            }

            FrameArrived?.Invoke(new AudioFrame(outBuffer, _sampleRate, _channels));
            emitted = target;
        }
    }

    /// <summary>Converts a WASAPI buffer (usually 32-bit float, sometimes PCM) to interleaved little-endian 16-bit PCM.</summary>
    private static byte[] ConvertToPcm16(byte[] buffer, int count, WaveFormat format)
    {
        var bits = format.BitsPerSample;
        var isFloat = format.Encoding == WaveFormatEncoding.IeeeFloat
            || (format.Encoding == WaveFormatEncoding.Extensible && bits == 32);

        if (isFloat && bits == 32)
        {
            var samples = count / 4;
            var output = new byte[samples * 2];
            for (var i = 0; i < samples; i++)
            {
                var value = (short)Math.Clamp((int)MathF.Round(BitConverter.ToSingle(buffer, i * 4) * 32767f), short.MinValue, short.MaxValue);
                output[i * 2] = (byte)value;
                output[i * 2 + 1] = (byte)(value >> 8);
            }
            return output;
        }

        if (format.Encoding == WaveFormatEncoding.Pcm && bits == 16)
            return buffer.AsSpan(0, count).ToArray();

        if (bits == 32) // 32-bit integer PCM: keep the top 16 bits
        {
            var samples = count / 4;
            var output = new byte[samples * 2];
            for (var i = 0; i < samples; i++)
            {
                var value = (short)(BitConverter.ToInt32(buffer, i * 4) >> 16);
                output[i * 2] = (byte)value;
                output[i * 2 + 1] = (byte)(value >> 8);
            }
            return output;
        }

        if (bits == 24) // 24-bit PCM: keep the top 16 bits
        {
            var samples = count / 3;
            var output = new byte[samples * 2];
            for (var i = 0; i < samples; i++)
            {
                var value = (short)(((sbyte)buffer[i * 3 + 2] << 8) | buffer[i * 3 + 1]);
                output[i * 2] = (byte)value;
                output[i * 2 + 1] = (byte)(value >> 8);
            }
            return output;
        }

        return []; // Unsupported format; no audio rather than noise.
    }

    public void Stop()
    {
        _running = false;
        _pump?.Join(1000);
        _pump = null;

        if (_capture is not null)
        {
            _capture.DataAvailable -= OnData;
            try { _capture.StopRecording(); } catch (Exception) { /* already stopping */ }
            _capture.Dispose();
            _capture = null;
        }
        lock (_lock) _buffer.Clear();
    }

    public void Dispose() => Stop();
}
