using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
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
/// audio frames with AES-128-CTR, splits them into Cast RTP datagrams, paces outbound UDP bursts so large
/// keyframes don't overflow Wi-Fi / TV receive buffers, sends periodic RTCP Sender Reports anchored to a
/// shared wall-clock timeline for A/V lip-sync, tracks receiver checkpoints to stay within Cast's 8-bit
/// frame-ID window, answers receiver NACKs with per-packet cooldown, and detects stalled sessions.
/// </summary>
internal sealed class CastStreamingTransport : IAsyncDisposable
{
    /// <summary>Full 8-bit Cast wire frame-ID space (256 frames: >4.2 s at 60 fps, >8.5 s at 30 fps).</summary>
    internal const int RetransmitRingSize = 256;

    /// <summary>
    /// Maximum unacknowledged frames allowed in flight, safely below OpenScreen's 120-frame receiver window
    /// so 8-bit wire frame IDs never wrap past the receiver's checkpoint and deadlock playback.
    /// </summary>
    internal const int DefaultMaxUnackedFrames = 100;

    /// <summary>Default UDP pacing ceiling (96 Mbps = 12 MB/s): spreads large keyframes within one 60 fps frame without adding transition lag.</summary>
    internal const int DefaultPacingRateBytesPerSec = 12_000_000;

    /// <summary>Maximum immediate burst before pacing engages (~25 full-size packets so normal P-frames and transitions send with 0 ms pacing delay).</summary>
    internal const int DefaultMaxBurstBytes = 36_000;

    private const int MaxOversleepBurstBytes = 64_000;
    private const int MaxRetransmitsPerFeedback = 64;
    private const int MaxPriorityQueuePackets = 1024;
    private const int MaxMediaQueuePackets = 4096;
    private const int UdpSendBufferBytes = 1024 * 1024;
    private static readonly TimeSpan DefaultSenderReportInterval = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DefaultRetransmitCooldown = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan DefaultKickstartInterval = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan DefaultStallTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DefaultInitialFeedbackTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan ActiveEncoderWindow = TimeSpan.FromSeconds(2);

    private readonly UdpClient _udp;
    private readonly StreamState _video;
    private readonly StreamState? _audio;
    private readonly TimeSpan _senderReportInterval;
    private readonly TimeSpan _retransmitCooldown;
    private readonly TimeSpan _stallTimeout;
    private readonly TimeSpan _initialFeedbackTimeout;
    private readonly int _maxUnackedFrames;
    private readonly int _pacingRateBytesPerSec;
    private readonly int _maxBurstBytes;
    private readonly bool _highResTimerEnabled;
    private readonly CancellationTokenSource _cts = new();
    private readonly object _timelineLock = new();
    private readonly object _pacerLock = new();
    private readonly Queue<OutboundDatagram> _priorityQueue = new();
    private readonly Queue<OutboundDatagram> _mediaQueue = new();
    private readonly SemaphoreSlim _pacerSignal = new(0, 1);
    private readonly Task _pacerLoop;
    private readonly Task _rtcpReceiveLoop;
    private readonly Task _senderReportLoop;

    private bool _pacerSignaled;
    private DateTimeOffset? _anchorUtc;
    private TimeSpan? _epochOrigin;
    private TimeSpan _continuousBase;
    private TimeSpan _lastVideoMediaPos;
    private TimeSpan _lastAudioMediaPos;
    private bool _waitingForKeyFrame = true;
    private int _stallNotified;
    private volatile bool _disposed;

    private long _videoFramesSent;
    private long _audioFramesSent;
    private long _packetsRetransmitted;
    private long _feedbackPacketsReceived;
    private long _senderReportsSent;
    private long _pliReceived;
    private long _videoFramesDroppedBackpressure;
    private long _kickstartsSent;
    private long _lastHealthFrames;
    private long _lastHealthRetransmits;
    private long _lastHealthBackpressureDrops;

    public CastStreamingTransport(
        IPAddress remoteAddress,
        int remotePort,
        CastStreamConfig videoConfig,
        CastStreamConfig? audioConfig = null,
        TimeSpan? senderReportInterval = null,
        TimeSpan? retransmitCooldown = null,
        TimeSpan? stallTimeout = null,
        TimeSpan? initialFeedbackTimeout = null,
        int maxUnackedFrames = DefaultMaxUnackedFrames,
        int pacingRateBytesPerSec = DefaultPacingRateBytesPerSec,
        int maxBurstBytes = DefaultMaxBurstBytes)
    {
        _senderReportInterval = senderReportInterval ?? DefaultSenderReportInterval;
        _retransmitCooldown = retransmitCooldown ?? DefaultRetransmitCooldown;
        _stallTimeout = stallTimeout ?? DefaultStallTimeout;
        _initialFeedbackTimeout = initialFeedbackTimeout ?? DefaultInitialFeedbackTimeout;
        _maxUnackedFrames = Math.Clamp(maxUnackedFrames, 1, RetransmitRingSize - 1);
        _pacingRateBytesPerSec = Math.Max(0, pacingRateBytesPerSec);
        _maxBurstBytes = Math.Max(CastRtpPacketizer.DefaultMaxPacketSize, maxBurstBytes);
        _video = new StreamState(videoConfig);
        _audio = audioConfig is not null ? new StreamState(audioConfig) : null;

        _udp = new UdpClient(remoteAddress.AddressFamily);
        try
        {
            _udp.Client.SendBufferSize = UdpSendBufferBytes;
            _udp.Connect(remoteAddress, remotePort);
            _highResTimerEnabled = TryEnableWindowsHighResTimer();
        }
        catch
        {
            _udp.Dispose();
            _video.Dispose();
            _audio?.Dispose();
            _pacerSignal.Dispose();
            throw;
        }

        _pacerLoop = Task.Run(PacerLoopAsync);
        _rtcpReceiveLoop = Task.Run(ReceiveFeedbackLoopAsync);
        _senderReportLoop = Task.Run(SenderReportLoopAsync);
    }

    /// <summary>Raised once if the receiver stops advancing its checkpoint or stops sending RTCP feedback.</summary>
    public event Action<Exception>? Stalled;

    public int LocalPort => ((IPEndPoint)_udp.Client.LocalEndPoint!).Port;
    public long VideoFramesSent => Interlocked.Read(ref _videoFramesSent);
    public long AudioFramesSent => Interlocked.Read(ref _audioFramesSent);
    public long PacketsRetransmitted => Interlocked.Read(ref _packetsRetransmitted);
    public long FeedbackPacketsReceived => Interlocked.Read(ref _feedbackPacketsReceived);
    public long SenderReportsSent => Interlocked.Read(ref _senderReportsSent);
    public long PliReceived => Interlocked.Read(ref _pliReceived);
    public long VideoFramesDroppedBackpressure => Interlocked.Read(ref _videoFramesDroppedBackpressure);
    public long KickstartsSent => Interlocked.Read(ref _kickstartsSent);

    public uint? VideoCheckpointFrameId
    {
        get
        {
            lock (_video.Lock) return _video.HasCheckpoint ? _video.CheckpointFrameId : null;
        }
    }

    /// <summary>
    /// Samples link health over the window since the previous call so the UI can flag weak Wi-Fi before a TV stalls.
    /// </summary>
    public StreamHealthSnapshot SampleHealth()
    {
        var frames = VideoFramesSent;
        var retransmits = PacketsRetransmitted;
        var drops = VideoFramesDroppedBackpressure;
        var hasFeedback = FeedbackPacketsReceived > 0;

        long inFlight;
        long deltaFrames, deltaRetransmits, deltaDrops;
        lock (_video.Lock)
        {
            inFlight = InFlightFramesLocked(_video);
            deltaFrames = Math.Max(0, frames - _lastHealthFrames);
            deltaRetransmits = Math.Max(0, retransmits - _lastHealthRetransmits);
            deltaDrops = Math.Max(0, drops - _lastHealthBackpressureDrops);
            _lastHealthFrames = frames;
            _lastHealthRetransmits = retransmits;
            _lastHealthBackpressureDrops = drops;
        }

        var level = StreamHealthLevel.Good;
        string? summary = null;

        if (deltaDrops > 0 ||
            (hasFeedback && inFlight >= _maxUnackedFrames / 2) ||
            (deltaFrames >= 10 && deltaRetransmits >= deltaFrames * 2))
        {
            level = StreamHealthLevel.Poor;
            summary = "Weak Wi-Fi";
        }
        else if (deltaFrames >= 10 && deltaRetransmits * 2 >= deltaFrames)
        {
            level = StreamHealthLevel.Degraded;
            summary = "Fair Wi-Fi";
        }

        return new StreamHealthSnapshot(level, summary, frames, retransmits, drops, inFlight);
    }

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
        lock (_video.Lock)
        {
            _video.WaitingForRecoveryKeyFrame = false;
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

        if (await SendFrameAsync(_video, packet.Data, mediaPos, anchorUtc, packet.IsKeyFrame, isVideo: true, cancellationToken)
                .ConfigureAwait(false))
        {
            Interlocked.Increment(ref _videoFramesSent);
        }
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

        if (await SendFrameAsync(_audio, audio.Data, mediaPos, anchorUtc, isKeyFrame: true, isVideo: false, cancellationToken)
                .ConfigureAwait(false))
        {
            Interlocked.Increment(ref _audioFramesSent);
        }
    }

    private ValueTask<bool> SendFrameAsync(
        StreamState stream,
        ReadOnlyMemory<byte> payload,
        TimeSpan mediaPos,
        DateTimeOffset anchorUtc,
        bool isKeyFrame,
        bool isVideo,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        uint frameId;
        byte[][] packets;
        long[] firstWireSentTicks;
        bool sendImmediateSr;
        var nowTick = Stopwatch.GetTimestamp();

        lock (stream.Lock)
        {
            stream.LastFrameAttemptTick = nowTick;

            // Keep unacknowledged frames below Cast's 120-frame receiver window so 8-bit frame IDs never wrap
            // past the receiver's checkpoint. When the window frees up, resume cleanly at the next keyframe.
            if (InFlightFramesLocked(stream) >= _maxUnackedFrames)
            {
                if (isVideo)
                {
                    stream.WaitingForRecoveryKeyFrame = true;
                    Interlocked.Increment(ref _videoFramesDroppedBackpressure);
                }
                return ValueTask.FromResult(false);
            }

            if (isVideo && stream.WaitingForRecoveryKeyFrame)
            {
                if (!isKeyFrame)
                {
                    Interlocked.Increment(ref _videoFramesDroppedBackpressure);
                    return ValueTask.FromResult(false);
                }
                stream.WaitingForRecoveryKeyFrame = false;
            }

            frameId = stream.NextFrameId++;
            var referencedFrameId = isKeyFrame || frameId == 0 ? frameId : frameId - 1;
            var rtpTimestamp = stream.BaseRtpTimestamp + (uint)Math.Round(mediaPos.TotalSeconds * stream.Config.TimeBase);
            if (stream.HasSentFrame && (int)(rtpTimestamp - stream.LastFrameRtpTimestamp) <= 0)
                rtpTimestamp = stream.LastFrameRtpTimestamp + 1;
            var encrypted = stream.Crypto.Transform(frameId, payload.Span);
            var playoutDelayExt = frameId == 0 ? stream.Config.TargetDelayMs : (ushort)0;

            packets = stream.Packetizer.Packetize(frameId, referencedFrameId, rtpTimestamp, isKeyFrame, encrypted, playoutDelayExt);
            if (packets.Length == 0) return ValueTask.FromResult(false);

            firstWireSentTicks = new long[packets.Length];
            stream.Ring[frameId & (RetransmitRingSize - 1)] = new BufferedFrame(frameId, packets, firstWireSentTicks, new long[packets.Length]);
            stream.LastFrameId = frameId;
            if (!stream.HasSentFrame)
            {
                stream.FirstFrameSentTick = nowTick;
                stream.LastCheckpointAdvanceTick = nowTick;
            }
            stream.HasSentFrame = true;
            stream.LastFrameNtpUtc = anchorUtc + mediaPos;
            stream.LastFrameRtpTimestamp = rtpTimestamp;
            stream.LastFrameSentTick = nowTick;
            stream.PacketsSent += (uint)packets.Length;
            stream.OctetsSent += (uint)encrypted.Length;
            sendImmediateSr = frameId == 0;
        }

        // Send an RTCP Sender Report alongside the very first frame so the TV gets wall-clock alignment immediately.
        if (sendImmediateSr)
            EnqueueSenderReport(stream);

        for (var i = 0; i < packets.Length; i++)
        {
            EnqueueDatagram(new OutboundDatagram(packets[i], firstWireSentTicks, i, BypassPacing: false), priority: false);
        }

        if (sendImmediateSr)
        {
            DiagnosticLog.Info($"Cast Streaming {(isVideo ? "video" : "audio")} first frame sent (ssrc={stream.Config.SenderSsrc}, packets={packets.Length}).");
        }

        return ValueTask.FromResult(true);
    }

    private async Task SenderReportLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(_senderReportInterval, _cts.Token).ConfigureAwait(false);
                EnqueueSenderReport(_video);
                if (_audio is not null)
                    EnqueueSenderReport(_audio);
                CheckKickstartAndStall(_video, Stopwatch.GetTimestamp());
            }
        }
        catch (OperationCanceledException) { }
    }

    private void EnqueueSenderReport(StreamState stream)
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
            EnqueueDatagram(new OutboundDatagram(report, null, 0, BypassPacing: true), priority: true);
            Interlocked.Increment(ref _senderReportsSent);
        }
    }

    private void CheckKickstartAndStall(StreamState stream, long nowTick)
    {
        byte[]? kickstartPacket = null;
        IOException? stallException = null;

        lock (stream.Lock)
        {
            if (!stream.HasSentFrame) return;

            var encoderActive = stream.LastFrameAttemptTick != 0 &&
                                Stopwatch.GetElapsedTime(stream.LastFrameAttemptTick, nowTick) <= ActiveEncoderWindow;
            var inFlight = InFlightFramesLocked(stream);

            var feedbackAge = stream.LastFeedbackTick != 0
                ? Stopwatch.GetElapsedTime(stream.LastFeedbackTick, nowTick)
                : Stopwatch.GetElapsedTime(stream.FirstFrameSentTick, nowTick);
            var checkpointAge = stream.LastCheckpointAdvanceTick != 0
                ? Stopwatch.GetElapsedTime(stream.LastCheckpointAdvanceTick, nowTick)
                : Stopwatch.GetElapsedTime(stream.FirstFrameSentTick, nowTick);

            // If frames are in flight and RTCP feedback has gone quiet, resend the last packet of the latest
            // frame (OpenScreen's kickstart) to prompt an immediate CAST feedback report from the TV.
            // Track kickstart throttling independently so a kickstart probe never suppresses a real receiver NACK.
            if (inFlight > 0 && feedbackAge >= DefaultKickstartInterval &&
                (stream.LastKickstartTick == 0 || Stopwatch.GetElapsedTime(stream.LastKickstartTick, nowTick) >= DefaultKickstartInterval))
            {
                var latestBuffered = stream.Ring[stream.LastFrameId & (RetransmitRingSize - 1)];
                if (latestBuffered.Packets is { Length: > 0 } latestPackets &&
                    latestBuffered.FirstWireSentTicks is { Length: > 0 } latestWireTicks &&
                    latestBuffered.FrameId == stream.LastFrameId &&
                    Volatile.Read(ref latestWireTicks[^1]) != 0)
                {
                    stream.LastKickstartTick = nowTick;
                    kickstartPacket = latestPackets[^1];
                }
            }

            if (encoderActive && _stallTimeout > TimeSpan.Zero && _stallTimeout != Timeout.InfiniteTimeSpan)
            {
                var postFeedbackStall = stream.LastFeedbackTick != 0 &&
                                        inFlight > 0 &&
                                        (feedbackAge >= _stallTimeout || checkpointAge >= _stallTimeout);
                var initialFeedbackStall = stream.LastFeedbackTick == 0 &&
                                           _initialFeedbackTimeout > TimeSpan.Zero &&
                                           _initialFeedbackTimeout != Timeout.InfiniteTimeSpan &&
                                           stream.NextFrameId >= 10 &&
                                           Stopwatch.GetElapsedTime(stream.FirstFrameSentTick, nowTick) >= _initialFeedbackTimeout;

                if (postFeedbackStall || initialFeedbackStall)
                {
                    var checkpointText = stream.HasCheckpoint ? stream.CheckpointFrameId.ToString() : "none";
                    stallException = new IOException(
                        $"Cast Streaming stalled (sent={stream.NextFrameId}, checkpoint={checkpointText}, " +
                        $"inFlight={inFlight}, feedback={FeedbackPacketsReceived}, " +
                        $"feedbackAge={(int)feedbackAge.TotalMilliseconds}ms, checkpointAge={(int)checkpointAge.TotalMilliseconds}ms).");
                }
            }
        }

        if (kickstartPacket is not null)
        {
            EnqueueDatagram(new OutboundDatagram(kickstartPacket, null, 0, BypassPacing: false), priority: true);
            Interlocked.Increment(ref _kickstartsSent);
        }

        if (stallException is not null && Interlocked.Exchange(ref _stallNotified, 1) == 0)
        {
            Stalled?.Invoke(stallException);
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
            var nowTick = Stopwatch.GetTimestamp();

            foreach (var feedback in feedbacks)
            {
                var stream = MatchStream(feedback.ReceiverSsrc, feedback.SenderSsrc);
                if (stream is null) continue;

                if (feedback.PictureLossIndicator)
                {
                    Interlocked.Increment(ref _pliReceived);
                    lock (stream.Lock) stream.LastFeedbackTick = nowTick;
                    continue;
                }

                List<byte[]>? toResend = null;
                lock (stream.Lock)
                {
                    stream.LastFeedbackTick = nowTick;
                    if (feedback.CheckpointFrameIdLow8 is { } checkpointLow8)
                        TryUpdateCheckpointLocked(stream, checkpointLow8, nowTick);

                    if (feedback.Nacks.Count > 0)
                        toResend = CollectRetransmitsLocked(stream, feedback.Nacks, nowTick);
                }

                if (toResend is null) continue;
                foreach (var datagram in toResend)
                {
                    EnqueueDatagram(new OutboundDatagram(datagram, null, 0, BypassPacing: false), priority: true);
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

    private static void TryUpdateCheckpointLocked(StreamState stream, byte checkpointLow8, long nowTick)
    {
        if (!stream.HasSentFrame) return;

        // Modular distance from receiver checkpoint to our latest sent frame.
        // Values 0..127 mean checkpoint <= latest; 128..255 mean out-of-window / invalid.
        var behind = (byte)(stream.LastFrameId - checkpointLow8);
        if (behind >= 128) return;

        // Before receiving frame 0, OpenScreen sends checkpoint = 0xFF (-1 mod 256), giving behind = LastFrameId + 1.
        if (behind > stream.LastFrameId) return;

        var expanded = stream.LastFrameId - behind;
        if (!stream.HasCheckpoint || expanded > stream.CheckpointFrameId)
        {
            stream.HasCheckpoint = true;
            stream.CheckpointFrameId = expanded;
            stream.LastCheckpointAdvanceTick = nowTick;
        }
    }

    private static long InFlightFramesLocked(StreamState stream)
    {
        if (!stream.HasSentFrame) return 0;
        if (!stream.HasCheckpoint) return (long)stream.LastFrameId + 1;
        return (long)stream.LastFrameId - stream.CheckpointFrameId;
    }

    private List<byte[]> CollectRetransmitsLocked(StreamState stream, IReadOnlyList<CastPacketNack> nacks, long nowTick)
    {
        var result = new List<byte[]>();
        if (!stream.HasSentFrame) return result;

        var latest = stream.LastFrameId;
        HashSet<(uint FrameId, ushort PacketId)>? seen = null;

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
            if (buffered.Packets is null || buffered.FirstWireSentTicks is null || buffered.LastRetransmitTicks is null || buffered.FrameId != candidate)
                continue;

            if (nack.PacketId == CastRtcp.AllPacketsLost)
            {
                for (ushort pid = 0; pid < buffered.Packets.Length; pid++)
                {
                    if (result.Count >= MaxRetransmitsPerFeedback) break;
                    TryAddRetransmit(buffered, candidate, pid, nowTick, ref seen, result);
                }
            }
            else if (nack.PacketId < buffered.Packets.Length)
            {
                TryAddRetransmit(buffered, candidate, nack.PacketId, nowTick, ref seen, result);
            }
        }

        return result;
    }

    private void TryAddRetransmit(
        BufferedFrame buffered,
        uint frameId,
        ushort packetId,
        long nowTick,
        ref HashSet<(uint FrameId, ushort PacketId)>? seen,
        List<byte[]> result)
    {
        seen ??= new HashSet<(uint, ushort)>();
        if (!seen.Add((frameId, packetId))) return;

        // Never duplicate a packet that hasn't even left the outbound pacer queue yet; otherwise a
        // receiver NACK during a paced keyframe floods the priority queue with unsent packets.
        if (Volatile.Read(ref buffered.FirstWireSentTicks![packetId]) == 0)
            return;

        var lastRetransmitTick = buffered.LastRetransmitTicks![packetId];
        if (lastRetransmitTick != 0 &&
            _retransmitCooldown > TimeSpan.Zero &&
            Stopwatch.GetElapsedTime(lastRetransmitTick, nowTick) < _retransmitCooldown)
        {
            return;
        }

        buffered.LastRetransmitTicks[packetId] = nowTick;
        result.Add(buffered.Packets![packetId]);
    }

    private void EnqueueDatagram(OutboundDatagram datagram, bool priority)
    {
        if (_disposed) return;

        var shouldRelease = false;
        lock (_pacerLock)
        {
            if (_disposed) return;

            if (priority)
            {
                if (_priorityQueue.Count < MaxPriorityQueuePackets)
                    _priorityQueue.Enqueue(datagram);
            }
            else
            {
                if (_mediaQueue.Count < MaxMediaQueuePackets)
                    _mediaQueue.Enqueue(datagram);
            }

            if (!_pacerSignaled)
            {
                _pacerSignaled = true;
                shouldRelease = true;
            }
        }

        if (shouldRelease)
        {
            try { _pacerSignal.Release(); }
            catch (ObjectDisposedException) { }
        }
    }

    private async Task PacerLoopAsync()
    {
        double tokens = _maxBurstBytes;
        var lastTick = Stopwatch.GetTimestamp();
        var waitedForTokens = false;

        try
        {
            while (!_cts.IsCancellationRequested)
            {
                OutboundDatagram next = default;
                var hasNext = false;
                lock (_pacerLock)
                {
                    if (_priorityQueue.Count > 0)
                    {
                        next = _priorityQueue.Dequeue();
                        hasNext = true;
                    }
                    else if (_mediaQueue.Count > 0)
                    {
                        next = _mediaQueue.Dequeue();
                        hasNext = true;
                    }
                    else
                    {
                        _pacerSignaled = false;
                    }
                }

                if (!hasNext)
                {
                    await _pacerSignal.WaitAsync(_cts.Token).ConfigureAwait(false);
                    var nowIdle = Stopwatch.GetTimestamp();
                    var idleElapsed = Stopwatch.GetElapsedTime(lastTick, nowIdle).TotalSeconds;
                    lastTick = nowIdle;
                    tokens = Math.Min(_maxBurstBytes, tokens + idleElapsed * _pacingRateBytesPerSec);
                    waitedForTokens = false;
                    continue;
                }

                if (!next.BypassPacing && _pacingRateBytesPerSec > 0)
                {
                    var now = Stopwatch.GetTimestamp();
                    var elapsed = Stopwatch.GetElapsedTime(lastTick, now).TotalSeconds;
                    lastTick = now;
                    var refillCap = waitedForTokens ? MaxOversleepBurstBytes : _maxBurstBytes;
                    tokens = Math.Min(refillCap, tokens + elapsed * _pacingRateBytesPerSec);
                    waitedForTokens = false;

                    while (tokens < next.Data.Length && !_cts.IsCancellationRequested)
                    {
                        var deficitBytes = next.Data.Length - tokens;
                        var waitMs = Math.Clamp((int)Math.Ceiling(deficitBytes * 1000.0 / _pacingRateBytesPerSec), 1, 20);
                        await Task.Delay(waitMs, _cts.Token).ConfigureAwait(false);
                        var afterWait = Stopwatch.GetTimestamp();
                        var waitElapsed = Stopwatch.GetElapsedTime(lastTick, afterWait).TotalSeconds;
                        lastTick = afterWait;
                        tokens = Math.Min(MaxOversleepBurstBytes, tokens + waitElapsed * _pacingRateBytesPerSec);
                        waitedForTokens = true;
                    }

                    tokens -= next.Data.Length;
                }

                await SendUdpAsync(next.Data, _cts.Token).ConfigureAwait(false);
                if (next.FirstWireSentTicks is { } wireTicks)
                    Volatile.Write(ref wireTicks[next.PacketIndex], Stopwatch.GetTimestamp());
            }
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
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
        try { await _pacerLoop.ConfigureAwait(false); } catch (Exception) { }
        try { await _rtcpReceiveLoop.ConfigureAwait(false); } catch (Exception) { }
        try { await _senderReportLoop.ConfigureAwait(false); } catch (Exception) { }
        if (_highResTimerEnabled) TryDisableWindowsHighResTimer();
        _pacerSignal.Dispose();
        _video.Dispose();
        _audio?.Dispose();
        _cts.Dispose();
    }

    private static bool TryEnableWindowsHighResTimer()
    {
        if (!OperatingSystem.IsWindows()) return false;
        try { return timeBeginPeriod(1) == 0; }
        catch (Exception) { return false; }
    }

    private static void TryDisableWindowsHighResTimer()
    {
        if (!OperatingSystem.IsWindows()) return;
        try { _ = timeEndPeriod(1); }
        catch (Exception) { }
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint uPeriod);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint uPeriod);

    private readonly record struct OutboundDatagram(byte[] Data, long[]? FirstWireSentTicks, int PacketIndex, bool BypassPacing);

    private readonly record struct BufferedFrame(uint FrameId, byte[][]? Packets, long[]? FirstWireSentTicks, long[]? LastRetransmitTicks);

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
        public bool HasCheckpoint;
        public uint CheckpointFrameId;
        public bool WaitingForRecoveryKeyFrame;
        public DateTimeOffset LastFrameNtpUtc;
        public uint LastFrameRtpTimestamp;
        public long FirstFrameSentTick;
        public long LastFrameSentTick;
        public long LastFrameAttemptTick;
        public long LastFeedbackTick;
        public long LastCheckpointAdvanceTick;
        public long LastKickstartTick;
        public uint PacketsSent;
        public uint OctetsSent;

        public void Dispose() => Crypto.Dispose();
    }
}
