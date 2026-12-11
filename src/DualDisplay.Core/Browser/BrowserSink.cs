using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Browser;

/// <summary>
/// Streams to a browser viewer as fragmented MP4 over the WebSocket; the page plays it with Media Source
/// Extensions, which Safari, Chrome, Edge and most smart-TV browsers support without HTTPS. Video goes in one
/// Media Source buffer and, when the PC's sound is being sent, AAC audio goes in a second buffer alongside it.
/// </summary>
public sealed class BrowserSink(BrowserViewer viewer) : IReceiverSink, IAudioReceiverSink
{
    private const byte MessageInit = 0, MessageFragment = 1, MessageAudioInit = 2, MessageAudioFragment = 3;
    private const int FallbackWidth = 1920, FallbackHeight = 1080;
    private const uint AacSamplesPerFrame = 1024;

    // AAC sample-rate index → Hz (ISO/IEC 14496-3). Only the entries real devices produce are filled.
    private static readonly int[] SampleRates = [96000, 88200, 64000, 48000, 44100, 32000, 24000, 22050, 16000, 12000, 11025, 8000, 7350];

    private readonly Fmp4Muxer _muxer = new();
    private string? _codec;
    private int _width, _height;
    private bool _waitingForKeyFrame = true;
    private TimeSpan? _start;
    private TimeSpan _last;
    private uint _duration = Fmp4Muxer.Timescale / 30;

    private bool _audioReady;
    private int _audioSampleRate;

    public Receiver Receiver => viewer.Receiver;

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        await viewer.SendTextAsync("""{"type":"start"}""", cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken)
    {
        EnsureConnected();

        // If a captured window or display changed resolution mid-stream, re-initialize the player with new SPS/PPS.
        if (!_waitingForKeyFrame && _codec is not null &&
            packet.Width > 0 && packet.Height > 0 && (packet.Width != _width || packet.Height != _height))
        {
            OnStreamReset();
        }

        if (_waitingForKeyFrame)
        {
            if (!packet.IsKeyFrame) return;
            if (!await SendInitIfNeededAsync(packet, cancellationToken).ConfigureAwait(false)) return;
            _waitingForKeyFrame = false;
        }

        // Media time starts at zero for each viewer; each frame lasts as long as the gap before it.
        _start ??= packet.Timestamp;
        if (packet.Timestamp > _last && _last != default)
            _duration = (uint)Math.Max(1, (packet.Timestamp - _last).TotalSeconds * Fmp4Muxer.Timescale);
        _last = packet.Timestamp;

        var decodeTime = (long)Math.Max(0, (packet.Timestamp - _start.Value).TotalSeconds * Fmp4Muxer.Timescale);
        var fragment = _muxer.Fragment(packet.Data.Span, decodeTime, _duration, packet.IsKeyFrame);
        if (!viewer.TrySendBinary([MessageFragment, .. fragment])) _waitingForKeyFrame = true;
    }

    /// <summary>Sends the AAC soundtrack as a second Media Source buffer, once the video track is playing.</summary>
    public async ValueTask SendAudioAsync(EncodedAudio audio, CancellationToken cancellationToken)
    {
        EnsureConnected();
        // Hold audio until the video track has sent its init segment and anchored the shared _start timestamp.
        if (_waitingForKeyFrame || _codec is null || _start is null) return;
        // Skip any audio frame captured before the first forwarded video keyframe rather than stacking it at zero.
        if (audio.Timestamp < _start.Value) return;
        if (AdtsFrame.TryParse(audio.Data.Span, out var header) is false) return;

        if (!_audioReady)
        {
            _audioSampleRate = SampleRates.ElementAtOrDefault(header.SampleRateIndex);
            if (_audioSampleRate == 0) return;
            await viewer.SendTextAsync("""{"type":"audioConfig","mime":"audio/mp4; codecs=\"mp4a.40.2\""}""", cancellationToken).ConfigureAwait(false);
            if (!SendAudioInit(header)) return;
            _audioReady = true;
        }

        SendAudioFragment(audio, header);
    }

    private bool SendAudioInit(AdtsFrame header)
    {
        var init = Fmp4Muxer.AudioInitSegment(_audioSampleRate, header.SampleRateIndex, header.ChannelConfig);
        return viewer.TrySendBinary([MessageAudioInit, .. init]);
    }

    private void SendAudioFragment(EncodedAudio audio, AdtsFrame header)
    {
        // Place audio on the SAME media timeline as the video (shared _start), not a separate audio zero.
        // The audio and video encoders both start at pipeline start, but the sink drops audio until the first
        // video keyframe, so the first audio frame it forwards is already some way into the stream. Zeroing
        // audio to that first forwarded frame shifted the whole soundtrack out of sync with the picture (the
        // lag heard on the iPad). Measuring both tracks from _start keeps sound and picture aligned.
        var decodeTime = (long)((audio.Timestamp - _start!.Value).TotalSeconds * _audioSampleRate);
        var fragment = _muxer.AudioFragment(audio.Data.Span[header.HeaderLength..], decodeTime, AacSamplesPerFrame);
        viewer.TrySendBinary([MessageAudioFragment, .. fragment]);
    }

    /// <summary>
    /// A quality or screen change restarts the encoders, so their timestamps begin again at zero. Reset the
    /// per-stream state and force a fresh init segment, which makes the page tear down and rebuild its player
    /// cleanly instead of trying to splice a brand-new timeline onto the old one.
    /// </summary>
    public void OnStreamReset()
    {
        _waitingForKeyFrame = true;
        _codec = null;
        _width = 0;
        _height = 0;
        _start = null;
        _last = default;
        _audioReady = false;
    }

    /// <summary>Sends the codec and init segment the first time, and again if the encoder restarts with new settings.</summary>
    private async Task<bool> SendInitIfNeededAsync(EncodedPacket keyframe, CancellationToken cancellationToken)
    {
        var codec = H264Info.CodecString(keyframe.Data.Span);
        if (codec is null) return false;
        var width = keyframe.Width > 0 ? keyframe.Width : FallbackWidth;
        var height = keyframe.Height > 0 ? keyframe.Height : FallbackHeight;
        if (codec == _codec && width == _width && height == _height) return true;

        var init = Fmp4Muxer.InitSegment(keyframe.Data.Span, width, height);
        if (init is null) return false;

        await viewer.SendTextAsync($$"""{"type":"config","mime":"video/mp4; codecs=\"{{codec}}\""}""", cancellationToken).ConfigureAwait(false);
        if (!viewer.TrySendBinary([MessageInit, .. init])) return false;
        _codec = codec;
        _width = width;
        _height = height;
        return true;
    }

    private void EnsureConnected()
    {
        if (!viewer.IsConnected) throw new IOException($"{Receiver.Name} closed the viewer page.");
    }

    public async ValueTask DisposeAsync()
    {
        if (!viewer.IsConnected) return;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try { await viewer.SendTextAsync("""{"type":"stop"}""", timeout.Token).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
    }
}

/// <summary>The handful of ADTS header fields the fMP4 audio track needs: where the payload starts and how to describe it.</summary>
internal readonly record struct AdtsFrame(int HeaderLength, int SampleRateIndex, int ChannelConfig)
{
    public static bool TryParse(ReadOnlySpan<byte> frame, out AdtsFrame header)
    {
        header = default;
        if (frame.Length < 7 || frame[0] != 0xFF || (frame[1] & 0xF0) != 0xF0) return false;

        var protectionAbsent = frame[1] & 0x01;
        var sampleRateIndex = (frame[2] >> 2) & 0x0F;
        var channelConfig = ((frame[2] & 0x01) << 2) | ((frame[3] >> 6) & 0x03);
        header = new AdtsFrame(protectionAbsent == 1 ? 7 : 9, sampleRateIndex, channelConfig);
        return frame.Length > header.HeaderLength;
    }
}
