using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using DualDisplay.Core.Diagnostics;
using DualDisplay.Core.Pipeline;

namespace DualDisplay.Core.Cast;

/// <summary>Negotiated parameters for one Cast Streaming RTP stream (video or audio).</summary>
internal sealed record CastStreamConfig(
    int OfferIndex,
    byte PayloadType,
    uint SenderSsrc,
    uint ReceiverSsrc,
    int TimeBase,
    ushort TargetDelayMs,
    byte[] AesKey,
    byte[] AesIvMask);

/// <summary>
/// UDP media transport for Google Cast Streaming (<c>0F5096E8</c>): encrypts H.264 video and optional AAC
/// audio frames with AES-128-CTR, splits them into Cast RTP datagrams, sends periodic RTCP Sender Reports
/// anchored to a shared wall-clock timeline for A/V lip-sync, and answers receiver NACKs from a bounded
/// retransmission buffer.
/// </summary>
internal sealed class CastStreamingTransport : IAsyncDisposable
{
    private const int RetransmitRingSize = 128; // power of two; >4 s at 30 fps, ~2.7 s of 48 kHz AAC
    private const int MaxRetransmitsPerFeedback = 64;
    private const int UdpSendBufferBytes = 1024 * 1024;
    private static readonly TimeSpan DefaultSenderReportInterval = TimeSpan.FromMilliseconds(500);

    private readonly UdpClient _udp;
    private readonly StreamState _video;
    private readonly StreamState? _audio;
    private readonly TimeSpan _senderReportInterval;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _timelineLock = new();
    private readonly Task _rtcpReceiveLoop;
    private readonly Task _senderReportLoop;

    private DateTimeOffset? _anchorUtc;
    private TimeSpan? _epochOrigin;
    private TimeSpan _continuousBase;
    private TimeSpan _lastVideoMediaPos;
    private TimeSpan _lastAudioMediaPos;
    private bool _waitingForKeyFrame = true;
    private volatile bool _disposed;

    private long _videoFramesSent;
    private long _audioFramesSent;
    private long _packetsRetransmitted;
    private long _feedbackPacketsReceived;
    private long _senderReportsSent;

    public CastStreamingTransport(
        IPAddress remoteAddress,
        int remotePort,
        CastStreamConfig videoConfig,
        CastStreamConfig? audioConfig = null,
        TimeSpan? senderReportInterval = null)
    {
        _senderReportInterval = senderReportInterval ?? DefaultSenderReportInterval;
        _video = new StreamState(videoConfig);
        _audio = audioConfig is not null ? new StreamState(audioConfig) : null;

        _udp = new UdpClient(remoteAddress.AddressFamily);
        try
        {
            _udp.Client.SendBufferSize = UdpSendBufferBytes;
            _udp.Connect(remoteAddress, remotePort);
        }
        catch
        {
            _udp.Dispose();
            _video.Dispose();
            _audio?.Dispose();
            throw;
        }

        _rtcpReceiveLoop = Task.Run(ReceiveFeedbackLoopAsync);
        _senderReportLoop = Task.Run(SenderReportLoopAsync);
    }

    public int LocalPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
    public long VideoFramesSent => Interlocked.Read(ref _videoFramesSent);
    public long AudioFramesSent => Interlocked.Read(ref _audioFramesSent);
    public long PacketsRetransmitted => Interlocked.Read(ref _packetsRetransmitted);
    public long FeedbackPacketsReceived => Interlocked.Read(ref _feedbackPacketsReceived);
    public long SenderReportsSent => Interlocked.Read(ref _senderReportsSent);

    /// <summary>
    /// Called when the encoder restarts (quality, display, or audio change) so incoming timestamps reset to zero.
    /// Keeps Cast RTP timestamps advancing monotonically on the TV and waits for the next keyframe.
    /// </summary>
    public void OnStreamReset()
    {
        lock (_timelineLock)
        {
            var latest = _lastVideoMediaPos > _lastAudioMediaPos ? _lastVideoMediaPos : _lastAudioMediaPos;
            _continuousBase = latest + TimeSpan.FromMilliseconds(33);
            _epochOrigin = null;
            _waitingForKeyFrame = true;
        }
    }

    public async ValueTask SendVideoAsync(EncodedPacket packet, CancellationToken cancellationToken)
    {
        if (_disposed || packet.Data.IsEmpty) return;

        TimeSpan mediaPos;
        DateTimeOffset anchorUtc;
        lock (_timelineLock)
        {
            if (_waitingForKeyFrame)
            {
                if (!packet.IsKeyFrame) return;
                _waitingForKeyFrame = false;
                _anchorUtc ??= DateTimeOffset.UtcNow;
                _epochOrigin = packet.Timestamp;
            }

            anchorUtc = _anchorUtc!.Value;
            var delta = packet.Timestamp - _epochOrigin!.Value;
            if (delta < TimeSpan.Zero) delta = TimeSpan.Zero;
            mediaPos = _continuousBase + delta;
            if (mediaPos < _lastVideoMediaPos) mediaPos = _lastVideoMediaPos;
            _lastVideoMediaPos = mediaPos;
        }

        await SendFrameAsync(_video, packet.Data, mediaPos, anchorUtc, packet.IsKeyFrame, isVideo: true, cancellationToken)
            .ConfigureAwait(false);
        Interlocked.Increment(ref _videoFramesSent);
    }

    public async ValueTask SendAudioAsync(EncodedAudio audio, CancellationToken cancellationToken)
    {
        if (_disposed || _audio is null || audio.Data.IsEmpty) return;

        TimeSpan mediaPos;
        DateTimeOffset anchorUtc;
        lock (_timelineLock)
        {
            if (_waitingForKeyFrame || _epochOrigin is null || _anchorUtc is null) return;
            if (audio.Timestamp < _epochOrigin.Value) return;

            anchorUtc = _anchorUtc.Value;
            mediaPos = _continuousBase + (audio.Timestamp - _epochOrigin.Value);
            if (mediaPos < _lastAudioMediaPos) mediaPos = _lastAudioMediaPos;
            _lastAudioMediaPos = mediaPos;
        }

        await SendFrameAsync(_audio, audio.Data, mediaPos, anchorUtc, isKeyFrame: true, isVideo: false, cancellationToken)
            .ConfigureAwait(false);
        Interlocked.Increment(ref _audioFramesSent);
    }

    private async ValueTask SendFrameAsync(
        StreamState stream,
        ReadOnlyMemory<byte> payload,
        TimeSpan mediaPos,
        DateTimeOffset anchorUtc,
        bool isKeyFrame,
        bool isVideo,
        CancellationToken cancellationToken)
    {
        uint frameId;
        byte[][] packets;
        bool sendImmediateSr;

        lock (stream.Lock)
        {
            frameId = stream.NextFrameId++;
            var referencedFrameId = isKeyFrame || frameId == 0 ? frameId : frameId - 1;
            var rtpTimestamp = stream.BaseRtpTimestamp + (uint)Math.Round(mediaPos.TotalSeconds * stream.Config.TimeBase);
            var encrypted = stream.Crypto.Transform(frameId, payload.Span);
            var playoutDelayExt = isKeyFrame ? stream.Config.TargetDelayMs : (ushort)0;

            packets = stream.Packetizer.Packetize(frameId, referencedFrameId, rtpTimestamp, isKeyFrame, encrypted, playoutDelayExt);
            if (packets.Length == 0) return;

            stream.Ring[frameId & (RetransmitRingSize - 1)] = new BufferedFrame(frameId, packets);
            stream.LastFrameId = frameId;
            stream.HasSentFrame = true;
            stream.LastFrameNtpUtc = anchorUtc + mediaPos;
            stream.LastFrameRtpTimestamp = rtpTimestamp;
            stream.LastFrameSentTick = Stopwatch.GetTimestamp();
            stream.PacketsSent += (uint)packets.Length;
            stream.OctetsSent += (uint)encrypted.Length;
            sendImmediateSr = frameId == 0;
        }

        // Send an RTCP Sender Report alongside the very first frame so the TV gets wall-clock alignment immediately.
        if (sendImmediateSr)
            await SendSenderReportAsync(stream, cancellationToken).ConfigureAwait(false);

        foreach (var datagram in packets)
        {
            await SendUdpAsync(datagram, cancellationToken).ConfigureAwait(false);
        }

        if (sendImmediateSr)
        {
            DiagnosticLog.Info($"Cast Streaming {(isVideo ? "video" : "audio")} first frame sent (ssrc={stream.Config.SenderSsrc}, packets={packets.Length}).");
        }
    }

    private async Task SenderReportLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(_senderReportInterval, _cts.Token).ConfigureAwait(false);
                await SendSenderReportAsync(_video, _cts.Token).ConfigureAwait(false);
                if (_audio is not null)
                    await SendSenderReportAsync(_audio, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    private async ValueTask SendSenderReportAsync(StreamState stream, CancellationToken cancellationToken)
    {
        byte[]? report = null;
        lock (stream.Lock)
        {
            if (!stream.HasSentFrame) return;
            var sinceLastFrame = Stopwatch.GetElapsedTime(stream.LastFrameSentTick);
            var ntpUtc = stream.LastFrameNtpUtc + sinceLastFrame;
            var rtpTimestamp = stream.LastFrameRtpTimestamp + (uint)Math.Round(sinceLastFrame.TotalSeconds * stream.Config.TimeBase);
            report = CastRtcp.BuildSenderReport(stream.Config.SenderSsrc, ntpUtc, rtpTimestamp, stream.PacketsSent, stream.OctetsSent);
        }

        if (report is not null)
        {
            await SendUdpAsync(report, cancellationToken).ConfigureAwait(false);
            Interlocked.Increment(ref _senderReportsSent);
        }
    }

    private async Task ReceiveFeedbackLoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            UdpReceiveResult result;
            try
            {
                result = await _udp.ReceiveAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset)
            {
                // On Windows, a transient ICMP Port Unreachable raises WSAECONNRESET on a connected UDP socket.
                continue;
            }
            catch (SocketException)
            {
                if (_cts.IsCancellationRequested) break;
                continue;
            }

            var feedbacks = CastRtcp.ParseCompound(result.Buffer);
            if (feedbacks.Count == 0) continue;

            Interlocked.Increment(ref _feedbackPacketsReceived);
            foreach (var feedback in feedbacks)
            {
                var stream = MatchStream(feedback.ReceiverSsrc, feedback.SenderSsrc);
                if (stream is null || feedback.Nacks.Count == 0) continue;

                var toResend = CollectRetransmits(stream, feedback.Nacks);
                foreach (var datagram in toResend)
                {
                    await SendUdpAsync(datagram, _cts.Token).ConfigureAwait(false);
                    Interlocked.Increment(ref _packetsRetransmitted);
                }
            }
        }
    }

    private StreamState? MatchStream(uint receiverSsrc, uint senderSsrc)
    {
        if (senderSsrc == _video.Config.SenderSsrc && (receiverSsrc == _video.Config.ReceiverSsrc || _video.Config.ReceiverSsrc == 0))
            return _video;
        if (_audio is not null && senderSsrc == _audio.Config.SenderSsrc && (receiverSsrc == _audio.Config.ReceiverSsrc || _audio.Config.ReceiverSsrc == 0))
            return _audio;
        return null;
    }

    private static List<byte[]> CollectRetransmits(StreamState stream, IReadOnlyList<CastPacketNack> nacks)
    {
        var result = new List<byte[]>();
        lock (stream.Lock)
        {
            if (!stream.HasSentFrame) return result;
            var latest = stream.LastFrameId;

            foreach (var nack in nacks)
            {
                if (result.Count >= MaxRetransmitsPerFeedback) break;

                // Expand 8-bit wire frame ID to the closest frame ID <= latest.
                var candidate = (latest & ~0xFFu) | nack.FrameIdLow8;
                if (candidate > latest)
                {
                    if (candidate < 256) continue;
                    candidate -= 256;
                }

                var buffered = stream.Ring[candidate & (RetransmitRingSize - 1)];
                if (buffered.Packets is null || buffered.FrameId != candidate) continue;

                if (nack.PacketId == CastRtcp.AllPacketsLost)
                {
                    foreach (var packet in buffered.Packets)
                    {
                        if (result.Count >= MaxRetransmitsPerFeedback) break;
                        result.Add(packet);
                    }
                }
                else if (nack.PacketId < buffered.Packets.Length)
                {
                    result.Add(buffered.Packets[nack.PacketId]);
                }
            }
        }
        return result;
    }

    private async ValueTask SendUdpAsync(byte[] datagram, CancellationToken cancellationToken)
    {
        if (_disposed) return;
        try
        {
            await _udp.SendAsync(datagram, cancellationToken).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
        catch (SocketException) { }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        _cts.Cancel();
        _udp.Dispose();
        try { await _rtcpReceiveLoop.ConfigureAwait(false); } catch (Exception) { }
        try { await _senderReportLoop.ConfigureAwait(false); } catch (Exception) { }
        _video.Dispose();
        _audio?.Dispose();
        _cts.Dispose();
    }

    private readonly record struct BufferedFrame(uint FrameId, byte[][]? Packets);

    private sealed class StreamState : IDisposable
    {
        public StreamState(CastStreamConfig config)
        {
            Config = config;
            Crypto = new CastFrameCrypto(config.AesKey, config.AesIvMask);
            Packetizer = new CastRtpPacketizer(config.PayloadType, config.SenderSsrc);
            BaseRtpTimestamp = (uint)RandomNumberGenerator.GetInt32(0, int.MaxValue);
        }

        public CastStreamConfig Config { get; }
        public CastFrameCrypto Crypto { get; }
        public CastRtpPacketizer Packetizer { get; }
        public uint BaseRtpTimestamp { get; }
        public object Lock { get; } = new();
        public BufferedFrame[] Ring { get; } = new BufferedFrame[RetransmitRingSize];

        public uint NextFrameId;
        public uint LastFrameId;
        public bool HasSentFrame;
        public DateTimeOffset LastFrameNtpUtc;
        public uint LastFrameRtpTimestamp;
        public long LastFrameSentTick;
        public uint PacketsSent;
        public uint OctetsSent;

        public void Dispose() => Crypto.Dispose();
    }
}
