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
/// always matches real time and stays aligned with the screen. Whatever sample format the device uses
/// (32-bit float is typical, but PCM 16/24/32 happen too) is converted to 16-bit PCM for the encoder.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class SystemAudioCapture : IAudioCapture
{
    private static readonly TimeSpan EmitInterval = TimeSpan.FromMilliseconds(20);

    /// <summary>KSDATAFORMAT_SUBTYPE_IEEE_FLOAT — identifies a float mix format inside a WAVE_FORMAT_EXTENSIBLE.</summary>
    private static readonly Guid SubtypeIeeeFloat = new("00000003-0000-0010-8000-00aa00389b71");

    /// <summary>Most we'll hold if the pacing thread stalls, so a backlog can't grow without bound.</summary>
    private const double MaxBufferSeconds = 1.0;

    private readonly object _lock = new();
    private readonly List<byte> _buffer = [];
    private WasapiLoopbackCapture? _capture;
    private WaveFormat? _format;
    private bool _sourceIsFloat;
    private Thread? _pump;
    private volatile bool _running;
    private int _sampleRate = 48000;
    private int _channels = 2;

    public event Action<AudioFrame>? FrameArrived;

    /// <summary>Raised when the PC's sound can't be captured, so the app can tell the user instead of sending silence.</summary>
    public event Action<string>? Failed;

    /// <summary>A short description of what's being captured, e.g. "48 kHz stereo", once started.</summary>
    public string? FormatDescription { get; private set; }

    public void Start()
    {
        if (_running) return;

        try
        {
            _capture = new WasapiLoopbackCapture();
        }
        catch (Exception ex)
        {
            Failed?.Invoke($"No audio playback device was available ({ex.Message}).");
            return;
        }

        _format = _capture.WaveFormat;
        _sampleRate = _format.SampleRate;
        _channels = _format.Channels;
        _sourceIsFloat = IsFloat(_format);

        if (!CanConvert(_format))
        {
            Failed?.Invoke($"This PC's audio is in a format Dual Display can't read yet ({_format.Encoding}, {_format.BitsPerSample}-bit).");
            _capture.Dispose();
            _capture = null;
            return;
        }

        FormatDescription = $"{_sampleRate / 1000.0:0.#} kHz {(_channels == 1 ? "mono" : _channels == 2 ? "stereo" : $"{_channels}ch")}";

        _capture.DataAvailable += OnData;
        _capture.RecordingStopped += OnRecordingStopped;
        try
        {
            _capture.StartRecording();
        }
        catch (Exception ex)
        {
            Failed?.Invoke($"Couldn't start capturing this PC's sound ({ex.Message}).");
            _capture.Dispose();
            _capture = null;
            return;
        }

        _running = true;
        _pump = new Thread(PumpLoop) { IsBackground = true, Name = "SystemAudioPump" };
        _pump.Start();
    }

    private void OnRecordingStopped(object? sender, StoppedEventArgs e)
    {
        if (e.Exception is { } ex && _running) Failed?.Invoke($"Audio capture stopped: {ex.Message}");
    }

    private void OnData(object? sender, WaveInEventArgs e)
    {
        if (e.BytesRecorded == 0) return;
        var pcm = ConvertToPcm16(e.Buffer, e.BytesRecorded, _format!, _sourceIsFloat);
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

    private static bool IsFloat(WaveFormat format) =>
        format.Encoding == WaveFormatEncoding.IeeeFloat
        || (format is WaveFormatExtensible ext && ext.SubFormat == SubtypeIeeeFloat);

    private static bool CanConvert(WaveFormat format)
    {
        var bits = format.BitsPerSample;
        return IsFloat(format) ? bits is 32 or 64 : bits is 16 or 24 or 32;
    }

    /// <summary>Converts a WASAPI buffer (float or PCM, whatever the device uses) to interleaved little-endian 16-bit PCM.</summary>
    private static byte[] ConvertToPcm16(byte[] buffer, int count, WaveFormat format, bool isFloat)
    {
        var bits = format.BitsPerSample;
        var bytesPerSample = bits / 8;
        if (bytesPerSample == 0) return [];
        var samples = count / bytesPerSample;
        var output = new byte[samples * 2];

        for (var i = 0; i < samples; i++)
        {
            var offset = i * bytesPerSample;
            short value;
            if (isFloat)
            {
                var f = bits == 64 ? (float)BitConverter.ToDouble(buffer, offset) : BitConverter.ToSingle(buffer, offset);
                value = (short)Math.Clamp((int)MathF.Round(f * 32767f), short.MinValue, short.MaxValue);
            }
            else
            {
                value = bits switch
                {
                    16 => BitConverter.ToInt16(buffer, offset),
                    24 => (short)(((sbyte)buffer[offset + 2] << 8) | buffer[offset + 1]), // top 16 bits
                    32 => (short)(BitConverter.ToInt32(buffer, offset) >> 16),            // top 16 bits
                    _ => 0,
                };
            }
            output[i * 2] = (byte)value;
            output[i * 2 + 1] = (byte)(value >> 8);
        }
        return output;
    }

    public void Stop()
    {
        _running = false;
        _pump?.Join(1000);
        _pump = null;

        if (_capture is not null)
        {
            _capture.DataAvailable -= OnData;
            _capture.RecordingStopped -= OnRecordingStopped;
            try { _capture.StopRecording(); } catch (Exception) { /* already stopping */ }
            _capture.Dispose();
            _capture = null;
        }
        lock (_lock) _buffer.Clear();
    }

    public void Dispose() => Stop();
}
