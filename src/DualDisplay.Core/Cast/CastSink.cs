using System.Net;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using DualDisplay.Core.Diagnostics;
using DualDisplay.Core.Dlna;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;
using DualDisplay.Core.Video;

namespace DualDisplay.Core.Cast;

/// <summary>
/// Mirrors to a Chromecast, Google TV, or Android TV. Prefers Google's native Cast Streaming mirroring
/// receiver (<c>0F5096E8</c>, encrypted RTP/RTCP over UDP with ~0.4 s playout delay) and automatically
/// falls back to the Default Media Receiver (<c>CC1AD845</c>) playing a live HLS stream if the device
/// declines Cast Streaming.
/// </summary>
public sealed class CastSink : IReceiverSink, IAudioReceiverSink, IStreamHealthSource
{
    /// <summary>Google's built-in Cast Streaming mirroring receiver (same receiver Chrome uses for Cast Desktop).</summary>
    internal const string CastStreamingAppId = "0F5096E8";

    /// <summary>Google's Default Media Receiver, used as an HLS fallback if Cast Streaming is declined.</summary>
    internal const string DefaultMediaReceiverAppId = "CC1AD845";

    /// <summary>Google Cast's Backdrop / Ambient Mode screensaver app ID.</summary>
    internal const string BackdropAppId = "E8C28D3C";

    /// <summary>Target receiver playout delay in milliseconds for native Cast Streaming (~0.4 s).</summary>
    internal const ushort DefaultTargetPlayoutDelayMs = 400;

    /// <summary>Segments to have ready before telling the HLS receiver to play, so it doesn't start on an empty playlist.</summary>
    internal const int SegmentsBeforeLoad = 2;

    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan DefaultStreamingHandshakeTimeout = TimeSpan.FromSeconds(10);

    private readonly CancellationTokenSource _cts = new();
    private readonly bool _includeAudio;
    private CastChannel? _channel;
    private CastStreamingTransport? _streaming;
    private HlsServer? _server;
    private string? _activeAppId, _transportId, _sessionId;
    private Task? _loadTask;
    private Exception? _failure;

    /// <param name="includeAudio">When true the stream carries the PC's system audio as well as the video.</param>
    public CastSink(Receiver receiver, bool includeAudio = false)
    {
        if (receiver.Protocol != ReceiverProtocol.GoogleCast)
            throw new ArgumentException("CastSink needs a Google Cast receiver.", nameof(receiver));
        Receiver = receiver;
        _includeAudio = includeAudio;
    }

    public Receiver Receiver { get; }

    /// <summary>True when connected via low-latency native Cast Streaming (<c>0F5096E8</c>); false when using HLS fallback.</summary>
    public bool UsingNativeStreaming => _streaming is not null;

    /// <summary>The HLS playlist URL when running in HLS fallback mode, or null when using native Cast Streaming.</summary>
    public Uri? StreamUrl { get; private set; }

    /// <summary>Address the HLS server is reachable on; null works it out from the route to the device.</summary>
    internal IPAddress? AdvertisedAddress { get; init; }

    /// <summary>When true (default), tries native Cast Streaming (<c>0F5096E8</c>) first and falls back to HLS on rejection.</summary>
    internal bool PreferNativeStreaming { get; init; } = true;

    /// <summary>Timeout for launching <c>0F5096E8</c> and receiving its <c>ANSWER</c> before falling back to HLS.</summary>
    internal TimeSpan StreamingHandshakeTimeout { get; init; } = DefaultStreamingHandshakeTimeout;

    /// <summary>Optional RTCP Sender Report interval override for tests.</summary>
    internal TimeSpan? SenderReportInterval { get; init; }

    /// <summary>Optional per-packet retransmit cooldown override for tests.</summary>
    internal TimeSpan? RetransmitCooldown { get; init; }

    /// <summary>Optional stalled-session watchdog timeout override for tests.</summary>
    internal TimeSpan? StallTimeout { get; init; }

    /// <summary>Optional initial RTCP feedback timeout override for tests.</summary>
    internal TimeSpan? InitialFeedbackTimeout { get; init; }

    /// <summary>Optional max unacknowledged frames override for tests.</summary>
    internal int? MaxUnackedFrames { get; init; }

    /// <summary>Optional UDP pacing rate override (bytes/sec) for tests.</summary>
    internal int? PacingRateBytesPerSec { get; init; }

    /// <summary>Active native Cast Streaming UDP transport (for diagnostics and tests).</summary>
    internal CastStreamingTransport? StreamingTransport => _streaming;

    public StreamHealthSnapshot SampleHealth() =>
        _streaming is { } streaming
            ? streaming.SampleHealth()
            : new StreamHealthSnapshot(StreamHealthLevel.Good, null, 0, 0, 0, 0);

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        _channel = await CastChannel.ConnectAsync(Receiver.Address.ToString(), Receiver.Port, cancellationToken).ConfigureAwait(false);
        _channel.Closed += error =>
        {
            var ex = new IOException("The Cast device ended the session.", error);
            if (Interlocked.CompareExchange(ref _failure, ex, null) is null)
            {
                var detail = error is null ? "connection closed by TV" : $"{error.GetType().Name}: {error.Message}";
                DiagnosticLog.Warn($"Cast control channel closed for {Receiver.Name} ({detail}).");
            }
        };

        if (PreferNativeStreaming && await TryConnectNativeStreamingAsync(cancellationToken).ConfigureAwait(false))
            return;

        await ConnectHlsAsync(cancellationToken).ConfigureAwait(false);
    }

    private async Task<bool> TryConnectNativeStreamingAsync(CancellationToken cancellationToken)
    {
        string? launchedSessionId = null;
        try
        {
            var launchId = _channel!.NextRequestId();
            var launchRequest = new JsonObject
            {
                ["type"] = "LAUNCH",
                ["appId"] = CastStreamingAppId,
                ["requestId"] = launchId,
                ["language"] = "en-US",
                ["supportedAppTypes"] = new JsonArray("WEB"),
            };

            var status = await _channel.RequestAsync(
                CastChannel.PlatformId,
                CastChannel.ReceiverNamespace,
                launchRequest,
                (ns, reply) => ns == CastChannel.ReceiverNamespace && IsLaunchReply(reply, launchId, CastStreamingAppId),
                StreamingHandshakeTimeout,
                cancellationToken).ConfigureAwait(false);

            if ((string?)status["type"] == "LAUNCH_ERROR")
            {
                DiagnosticLog.Warn($"Cast Streaming ({CastStreamingAppId}) launch rejected by {Receiver.Name} ({status["reason"]}); falling back to HLS.");
                return false;
            }

            var app = FindApp(status, CastStreamingAppId);
            var transportId = (string?)app?["transportId"];
            launchedSessionId = (string?)app?["sessionId"];
            if (transportId is null || launchedSessionId is null)
            {
                DiagnosticLog.Warn($"Cast Streaming ({CastStreamingAppId}) did not return a transport on {Receiver.Name}; falling back to HLS.");
                return false;
            }

            await _channel.SendAsync(
                transportId,
                CastChannel.ConnectionNamespace,
                new JsonObject { ["type"] = "CONNECT", ["origin"] = new JsonObject(), ["userAgent"] = "DualDisplay" },
                cancellationToken).ConfigureAwait(false);

            const int offerSeqNum = 1;
            var (offerMessage, videoOffer, audioOffer) = BuildStreamingOffer(offerSeqNum, _includeAudio, DefaultTargetPlayoutDelayMs);
            var answerMessage = await _channel.RequestAsync(
                transportId,
                CastChannel.WebRtcNamespace,
                offerMessage,
                (ns, reply) => ns == CastChannel.WebRtcNamespace &&
                               (string?)reply["type"] == "ANSWER" &&
                               (int?)reply["seqNum"] == offerSeqNum,
                StreamingHandshakeTimeout,
                cancellationToken).ConfigureAwait(false);

            if (!TryParseStreamingAnswer(answerMessage, videoOffer, audioOffer, out var udpPort, out var videoConfig, out var audioConfig, out var reason))
            {
                DiagnosticLog.Warn($"Cast Streaming OFFER rejected by {Receiver.Name} ({reason}); falling back to HLS.");
                await StopSessionQuietlyAsync(launchedSessionId).ConfigureAwait(false);
                return false;
            }

            _streaming = new CastStreamingTransport(
                Receiver.Address,
                udpPort,
                videoConfig,
                audioConfig,
                SenderReportInterval,
                RetransmitCooldown,
                StallTimeout,
                InitialFeedbackTimeout,
                MaxUnackedFrames ?? CastStreamingTransport.DefaultMaxUnackedFrames,
                PacingRateBytesPerSec ?? CastStreamingTransport.DefaultPacingRateBytesPerSec);
            _streaming.Stalled += ex =>
            {
                if (Interlocked.CompareExchange(ref _failure, ex, null) is null)
                    DiagnosticLog.Warn($"Cast Streaming stalled on {Receiver.Name}: {ex.Message}");
            };
            _activeAppId = CastStreamingAppId;
            _transportId = transportId;
            _sessionId = launchedSessionId;
            _channel.MessageReceived += OnMessage;

            DiagnosticLog.Info(
                $"Cast Streaming ({CastStreamingAppId}) connected to {Receiver.Name} on UDP port {udpPort} " +
                $"(audio={(audioConfig is not null ? "on" : "off")}, targetDelay={DefaultTargetPlayoutDelayMs} ms).");
            return true;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (TimeoutException ex)
        {
            DiagnosticLog.Warn($"Cast Streaming ({CastStreamingAppId}) timed out on {Receiver.Name} ({ex.Message}); falling back to HLS.");
            if (launchedSessionId is not null) await StopSessionQuietlyAsync(launchedSessionId).ConfigureAwait(false);
            return false;
        }
        catch (InvalidOperationException ex)
        {
            DiagnosticLog.Warn($"Cast Streaming ({CastStreamingAppId}) unavailable on {Receiver.Name} ({ex.Message}); falling back to HLS.");
            if (launchedSessionId is not null) await StopSessionQuietlyAsync(launchedSessionId).ConfigureAwait(false);
            return false;
        }
    }

    private async Task ConnectHlsAsync(CancellationToken cancellationToken)
    {
        _server = new HlsServer(IPAddress.Any, hasAudio: _includeAudio);
        _server.Start();
        var localAddress = AdvertisedAddress ?? DlnaSink.LocalAddressFacing(Receiver.Address);
        StreamUrl = new Uri($"http://{localAddress}:{_server.Port}{HlsServer.PlaylistPath}");

        var launchId = _channel!.NextRequestId();
        var status = await _channel.RequestAsync(CastChannel.PlatformId, CastChannel.ReceiverNamespace,
            new JsonObject { ["type"] = "LAUNCH", ["appId"] = DefaultMediaReceiverAppId, ["requestId"] = launchId },
            (ns, reply) => ns == CastChannel.ReceiverNamespace && IsLaunchReply(reply, launchId, DefaultMediaReceiverAppId),
            ReplyTimeout, cancellationToken).ConfigureAwait(false);

        if ((string?)status["type"] == "LAUNCH_ERROR")
            throw new InvalidOperationException($"The Cast device couldn't open its media player ({status["reason"]}).");
        var app = FindApp(status, DefaultMediaReceiverAppId) ?? throw new InvalidOperationException("The Cast device didn't open its media player.");
        _activeAppId = DefaultMediaReceiverAppId;
        _transportId = (string?)app["transportId"];
        _sessionId = (string?)app["sessionId"];
        _channel.MessageReceived += OnMessage;
        await _channel.SendAsync(_transportId!, CastChannel.ConnectionNamespace, new JsonObject { ["type"] = "CONNECT" }, cancellationToken).ConfigureAwait(false);

        DiagnosticLog.Info($"Cast HLS ({DefaultMediaReceiverAppId}) connected to {Receiver.Name} (playlist={StreamUrl}).");

        // Video only starts flowing once this returns, so the LOAD waits for the first segments in the background.
        _loadTask = Task.Run(() => LoadWhenReadyAsync(_cts.Token));
    }

    private async Task LoadWhenReadyAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (_server!.SegmentCount < SegmentsBeforeLoad)
                await Task.Delay(100, cancellationToken).ConfigureAwait(false);

            var requestId = _channel!.NextRequestId();
            var reply = await _channel.RequestAsync(_transportId!, CastChannel.MediaNamespace, BuildLoad(StreamUrl!, _sessionId, requestId),
                (ns, message) => ns == CastChannel.MediaNamespace && (int?)message["requestId"] == requestId,
                ReplyTimeout, cancellationToken).ConfigureAwait(false);
            var type = (string?)reply["type"];
            if (type != "MEDIA_STATUS")
                Interlocked.CompareExchange(ref _failure,
                    new InvalidOperationException($"The Cast device couldn't play the stream ({type}{(reply["reason"] is { } reason ? $": {reason}" : "")})."),
                    null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
        {
            Interlocked.CompareExchange(ref _failure, ex, null);
        }
    }

    /// <summary>Notices when someone stops casting on the TV (its remote, screensaver, or another phone taking over).</summary>
    private void OnMessage(string source, string ns, JsonObject message)
    {
        var type = (string?)message["type"];
        var closed = ns == CastChannel.ConnectionNamespace && type == "CLOSE" && source == _transportId;
        var replaced = ns == CastChannel.ReceiverNamespace && type == "RECEIVER_STATUS" &&
                       _activeAppId is not null && (string?)FindApp(message, _activeAppId)?["sessionId"] != _sessionId;
        if (!closed && !replaced) return;

        var idleTakeover = replaced && IsIdleOrScreensaver(message);
        Exception failure = idleTakeover
            ? new CastIdleInterruptedException("TV switched to its screensaver or home screen.")
            : new IOException("Casting was stopped on the TV.");

        if (Interlocked.CompareExchange(ref _failure, failure, null) is null)
        {
            if (closed)
            {
                DiagnosticLog.Warn($"Cast app transport closed on {Receiver.Name} (appId={_activeAppId}, transportId={_transportId}).");
            }
            else
            {
                DiagnosticLog.Warn(
                    $"Cast session ended/replaced on {Receiver.Name} (expected={_activeAppId}/{_sessionId}, " +
                    $"idleTakeover={idleTakeover}, activeApps={DescribeApplications(message)}).");
            }
        }
    }

    internal static bool IsIdleOrScreensaver(JsonObject status)
    {
        var apps = status["status"]?["applications"]?.AsArray().OfType<JsonObject>().ToList();
        if (apps is null || apps.Count == 0) return true;
        return apps.All(app =>
            (bool?)app["isIdleScreen"] == true ||
            string.Equals((string?)app["appId"], BackdropAppId, StringComparison.OrdinalIgnoreCase));
    }

    private static string DescribeApplications(JsonObject status)
    {
        var apps = status["status"]?["applications"]?.AsArray().OfType<JsonObject>().ToList();
        if (apps is null || apps.Count == 0) return "none (idle)";
        return string.Join(", ", apps.Select(app =>
        {
            var id = (string?)app["appId"] ?? "?";
            var name = (string?)app["displayName"];
            var text = (string?)app["statusText"];
            var isIdle = (bool?)app["isIdleScreen"] == true ? ", idleScreen" : "";
            return string.IsNullOrWhiteSpace(name)
                ? $"{id}{isIdle}"
                : string.IsNullOrWhiteSpace(text) ? $"{id} ({name}{isIdle})" : $"{id} ({name}: {text}{isIdle})";
        }));
    }

    /// <summary>
    /// Builds a Cast Streaming <c>OFFER</c> message matching Chromium/OpenScreen's mirroring offer format,
    /// including the Android TV RTP payload type compatibility hack (video PT=96, audio PT=127).
    /// </summary>
    internal static (JsonObject Message, CastStreamConfig Video, CastStreamConfig? Audio) BuildStreamingOffer(
        int seqNum, bool includeAudio, ushort targetDelayMs = DefaultTargetPlayoutDelayMs)
    {
        var supportedStreams = new JsonArray();
        var nextIndex = 0;

        CastStreamConfig? audioConfig = null;
        if (includeAudio)
        {
            var audioSsrc = (uint)RandomNumberGenerator.GetInt32(1, 500_000);
            var audioKey = CastFrameCrypto.GenerateRandomBytes16();
            var audioIvMask = CastFrameCrypto.GenerateRandomBytes16();
            audioConfig = new CastStreamConfig(
                OfferIndex: nextIndex++,
                PayloadType: CastRtpPacketizer.AudioPayloadType,
                SenderSsrc: audioSsrc,
                ReceiverSsrc: 0,
                TimeBase: FfmpegAacEncoder.OutputSampleRate,
                TargetDelayMs: targetDelayMs,
                AesKey: audioKey,
                AesIvMask: audioIvMask);

            supportedStreams.Add(new JsonObject
            {
                ["index"] = audioConfig.OfferIndex,
                ["type"] = "audio_source",
                ["codecName"] = "aac",
                ["rtpProfile"] = "cast",
                ["rtpPayloadType"] = (int)audioConfig.PayloadType,
                ["ssrc"] = audioConfig.SenderSsrc,
                ["targetDelay"] = (int)targetDelayMs,
                ["aesKey"] = CastFrameCrypto.ToLowerHex(audioKey),
                ["aesIvMask"] = CastFrameCrypto.ToLowerHex(audioIvMask),
                ["receiverRtcpEventLog"] = false,
                ["timeBase"] = $"1/{audioConfig.TimeBase}",
                ["channels"] = 2,
                ["bitRate"] = 160_000,
                ["codecParameter"] = "mp4a.40.2",
            });
        }

        var videoSsrc = (uint)RandomNumberGenerator.GetInt32(500_001, 1_000_000);
        var videoKey = CastFrameCrypto.GenerateRandomBytes16();
        var videoIvMask = CastFrameCrypto.GenerateRandomBytes16();
        var videoConfig = new CastStreamConfig(
            OfferIndex: nextIndex,
            PayloadType: CastRtpPacketizer.VideoPayloadType,
            SenderSsrc: videoSsrc,
            ReceiverSsrc: 0,
            TimeBase: 90_000,
            TargetDelayMs: targetDelayMs,
            AesKey: videoKey,
            AesIvMask: videoIvMask);

        supportedStreams.Add(new JsonObject
        {
            ["index"] = videoConfig.OfferIndex,
            ["type"] = "video_source",
            ["codecName"] = "h264",
            ["rtpProfile"] = "cast",
            ["rtpPayloadType"] = (int)videoConfig.PayloadType,
            ["ssrc"] = videoConfig.SenderSsrc,
            ["targetDelay"] = (int)targetDelayMs,
            ["aesKey"] = CastFrameCrypto.ToLowerHex(videoKey),
            ["aesIvMask"] = CastFrameCrypto.ToLowerHex(videoIvMask),
            ["receiverRtcpEventLog"] = false,
            ["timeBase"] = $"1/{videoConfig.TimeBase}",
            ["channels"] = 1,
            ["maxFrameRate"] = "60000/1000",
            ["maxBitRate"] = 16_000_000,
            ["protection"] = "",
            ["profile"] = "",
            ["level"] = "",
            ["errorRecoveryMode"] = "castv2",
            ["codecParameter"] = "",
            ["resolutions"] = new JsonArray(new JsonObject { ["width"] = 1920, ["height"] = 1080 }),
        });

        var message = new JsonObject
        {
            ["type"] = "OFFER",
            ["seqNum"] = seqNum,
            ["offer"] = new JsonObject
            {
                ["castMode"] = "mirroring",
                ["supportedStreams"] = supportedStreams,
            },
        };

        return (message, videoConfig, audioConfig);
    }

    internal static bool TryParseStreamingAnswer(
        JsonObject reply,
        CastStreamConfig offeredVideo,
        CastStreamConfig? offeredAudio,
        out int udpPort,
        out CastStreamConfig negotiatedVideo,
        out CastStreamConfig? negotiatedAudio,
        out string errorReason)
    {
        udpPort = 0;
        negotiatedVideo = offeredVideo;
        negotiatedAudio = null;
        errorReason = "";

        var result = (string?)reply["result"];
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            errorReason = (string?)reply["error"]?["description"] ?? result ?? "unknown error";
            return false;
        }

        if (reply["answer"] is not JsonObject answer)
        {
            errorReason = "missing answer object";
            return false;
        }

        var port = (int?)answer["udpPort"] ?? 0;
        if (port is <= 0 or > 65535)
        {
            errorReason = $"invalid udpPort {port}";
            return false;
        }

        if (answer["sendIndexes"] is not JsonArray sendIndexes || answer["ssrcs"] is not JsonArray ssrcs || sendIndexes.Count != ssrcs.Count)
        {
            errorReason = "invalid sendIndexes/ssrcs";
            return false;
        }

        uint? videoReceiverSsrc = null;
        uint? audioReceiverSsrc = null;
        for (var i = 0; i < sendIndexes.Count; i++)
        {
            if (!TryReadInt32(sendIndexes[i], out var index) || !TryReadUInt32(ssrcs[i], out var ssrc)) continue;

            if (index == offeredVideo.OfferIndex)
                videoReceiverSsrc = ssrc;
            else if (offeredAudio is not null && index == offeredAudio.OfferIndex)
                audioReceiverSsrc = ssrc;
        }

        if (videoReceiverSsrc is null)
        {
            errorReason = "receiver did not select the H.264 video stream";
            return false;
        }

        udpPort = port;
        negotiatedVideo = offeredVideo with { ReceiverSsrc = videoReceiverSsrc.Value };
        negotiatedAudio = offeredAudio is not null && audioReceiverSsrc is not null
            ? offeredAudio with { ReceiverSsrc = audioReceiverSsrc.Value }
            : null;
        return true;
    }

    private static bool TryReadInt32(JsonNode? node, out int value)
    {
        value = 0;
        if (node is not JsonValue jsonValue) return false;
        if (jsonValue.TryGetValue<int>(out value)) return true;
        if (jsonValue.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue) { value = (int)l; return true; }
        if (jsonValue.TryGetValue<System.Text.Json.JsonElement>(out var el) && el.TryGetInt32(out value)) return true;
        return false;
    }

    private static bool TryReadUInt32(JsonNode? node, out uint value)
    {
        value = 0;
        if (node is not JsonValue jsonValue) return false;
        if (jsonValue.TryGetValue<uint>(out value)) return true;
        if (jsonValue.TryGetValue<int>(out var i) && i >= 0) { value = (uint)i; return true; }
        if (jsonValue.TryGetValue<long>(out var l) && l is >= 0 and <= uint.MaxValue) { value = (uint)l; return true; }
        if (jsonValue.TryGetValue<System.Text.Json.JsonElement>(out var el) && el.TryGetUInt32(out value)) return true;
        return false;
    }

    internal static JsonObject BuildLoad(Uri url, string? sessionId, int requestId) => new()
    {
        ["type"] = "LOAD",
        ["requestId"] = requestId,
        ["sessionId"] = sessionId,
        ["autoplay"] = true,
        ["media"] = new JsonObject
        {
            ["contentId"] = url.ToString(),
            ["contentUrl"] = url.ToString(),
            ["contentType"] = "application/x-mpegURL",
            ["streamType"] = "LIVE",
            ["hlsSegmentFormat"] = "ts",
            ["metadata"] = new JsonObject { ["metadataType"] = 0, ["title"] = "Dual Display" },
        },
    };

    private static bool IsLaunchReply(JsonObject reply, int requestId, string appId) =>
        (string?)reply["type"] == "LAUNCH_ERROR" ||
        ((string?)reply["type"] == "RECEIVER_STATUS" && ((int?)reply["requestId"] == requestId || FindApp(reply, appId) is not null));

    private static JsonObject? FindApp(JsonObject status, string appId) =>
        status["status"]?["applications"]?.AsArray().OfType<JsonObject>()
            .FirstOrDefault(app => (string?)app["appId"] == appId && app["transportId"] is not null);

    public void OnStreamReset() => _streaming?.OnStreamReset();

    public ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken)
    {
        if (_failure is { } failure) throw failure;
        if (_streaming is not null)
            return _streaming.SendVideoAsync(packet, cancellationToken);
        _server?.Add(packet);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendAudioAsync(EncodedAudio audio, CancellationToken cancellationToken)
    {
        if (_failure is { } failure) throw failure;
        if (_streaming is not null)
            return _streaming.SendAudioAsync(audio, cancellationToken);
        _server?.AddAudio(audio);
        return ValueTask.CompletedTask;
    }

    private async Task StopSessionQuietlyAsync(string sessionId)
    {
        if (_channel is null) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            await _channel.SendAsync(CastChannel.PlatformId, CastChannel.ReceiverNamespace,
                new JsonObject { ["type"] = "STOP", ["sessionId"] = sessionId, ["requestId"] = _channel.NextRequestId() }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loadTask is not null) await _loadTask.ConfigureAwait(false);
        if (_streaming is not null)
        {
            var checkpoint = _streaming.VideoCheckpointFrameId is { } cp ? cp.ToString() : "none";
            DiagnosticLog.Info(
                $"Cast Streaming session ended for {Receiver.Name}: " +
                $"videoFrames={_streaming.VideoFramesSent}, audioFrames={_streaming.AudioFramesSent}, " +
                $"retransmits={_streaming.PacketsRetransmitted}, feedback={_streaming.FeedbackPacketsReceived}, " +
                $"checkpoint={checkpoint}, pli={_streaming.PliReceived}, " +
                $"droppedBackpressure={_streaming.VideoFramesDroppedBackpressure}, kickstarts={_streaming.KickstartsSent}.");
            await _streaming.DisposeAsync().ConfigureAwait(false);
            _streaming = null;
        }
        if (_channel is not null)
        {
            if (_sessionId is not null)
                await StopSessionQuietlyAsync(_sessionId).ConfigureAwait(false);
            await _channel.DisposeAsync().ConfigureAwait(false);
        }
        if (_server is not null) await _server.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}

/// <summary>
/// Raised when a Google Cast TV's own screensaver / Ambient Mode or home screen preempts the active Cast session,
/// signalling that the TV is still online and can be reconnected immediately.
/// </summary>
public sealed class CastIdleInterruptedException(string message) : IOException(message);
