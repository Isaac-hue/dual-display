using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Browser;

/// <summary>
/// Streams to a browser viewer as fragmented MP4 over the WebSocket; the page plays it with Media Source
/// Extensions, which Safari, Chrome, Edge and most smart-TV browsers support without HTTPS.
/// </summary>
public sealed class BrowserSink(BrowserViewer viewer) : IReceiverSink
{
    private const byte MessageInit = 0, MessageFragment = 1;
    private const int FallbackWidth = 1920, FallbackHeight = 1080;

    private readonly Fmp4Muxer _muxer = new();
    private string? _codec;
    private bool _waitingForKeyFrame = true;
    private TimeSpan? _start;
    private TimeSpan _last;
    private uint _duration = Fmp4Muxer.Timescale / 30;

    public Receiver Receiver => viewer.Receiver;

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        EnsureConnected();
        await viewer.SendTextAsync("""{"type":"start"}""", cancellationToken).ConfigureAwait(false);
    }

    public async ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken)
    {
        EnsureConnected();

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

        var decodeTime = (long)((packet.Timestamp - _start.Value).TotalSeconds * Fmp4Muxer.Timescale);
        var fragment = _muxer.Fragment(packet.Data.Span, decodeTime, _duration, packet.IsKeyFrame);
        if (!viewer.TrySendBinary([MessageFragment, .. fragment])) _waitingForKeyFrame = true;
    }

    /// <summary>Sends the codec and init segment the first time, and again if the encoder restarts with new settings.</summary>
    private async Task<bool> SendInitIfNeededAsync(EncodedPacket keyframe, CancellationToken cancellationToken)
    {
        var codec = H264Info.CodecString(keyframe.Data.Span);
        if (codec is null) return false;
        if (codec == _codec) return true;

        var init = Fmp4Muxer.InitSegment(keyframe.Data.Span,
            keyframe.Width > 0 ? keyframe.Width : FallbackWidth,
            keyframe.Height > 0 ? keyframe.Height : FallbackHeight);
        if (init is null) return false;

        await viewer.SendTextAsync($$"""{"type":"config","mime":"video/mp4; codecs=\"{{codec}}\""}""", cancellationToken).ConfigureAwait(false);
        if (!viewer.TrySendBinary([MessageInit, .. init])) return false;
        _codec = codec;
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
