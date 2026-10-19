using System.Net;
using System.Text.Json.Nodes;
using DualDisplay.Core.Dlna;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Cast;

/// <summary>
/// Mirrors to a Chromecast or Google TV: opens Google's Default Media Receiver on the device and has it play
/// a live HLS stream served from this PC. Like DLNA, the device buffers a few seconds.
/// </summary>
public sealed class CastSink : IReceiverSink, IAudioReceiverSink
{
    /// <summary>Google's Default Media Receiver, which every Cast device has.</summary>
    internal const string DefaultMediaReceiverAppId = "CC1AD845";

    /// <summary>Segments to have ready before telling the device to play, so it doesn't start on an empty playlist.
    /// Two half-second segments is enough to start cleanly while keeping the initial delay short.</summary>
    internal const int SegmentsBeforeLoad = 2;

    private static readonly TimeSpan ReplyTimeout = TimeSpan.FromSeconds(15);

    private readonly CancellationTokenSource _cts = new();
    private readonly bool _includeAudio;
    private CastChannel? _channel;
    private HlsServer? _server;
    private string? _transportId, _sessionId;
    private Task? _loadTask;
    private Exception? _failure;

    /// <param name="includeAudio">When true the HLS stream carries the PC's system audio as well as the video.</param>
    public CastSink(Receiver receiver, bool includeAudio = false)
    {
        if (receiver.Protocol != ReceiverProtocol.GoogleCast)
            throw new ArgumentException("CastSink needs a Google Cast receiver.", nameof(receiver));
        Receiver = receiver;
        _includeAudio = includeAudio;
    }

    public Receiver Receiver { get; }

    /// <summary>The playlist URL the device was (or will be) told to play.</summary>
    public Uri? StreamUrl { get; private set; }

    /// <summary>Address the HLS server is reachable on; null works it out from the route to the device.</summary>
    internal IPAddress? AdvertisedAddress { get; init; }

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        _server = new HlsServer(IPAddress.Any, hasAudio: _includeAudio);
        _server.Start();
        var localAddress = AdvertisedAddress ?? DlnaSink.LocalAddressFacing(Receiver.Address);
        StreamUrl = new Uri($"http://{localAddress}:{_server.Port}{HlsServer.PlaylistPath}");

        _channel = await CastChannel.ConnectAsync(Receiver.Address.ToString(), Receiver.Port, cancellationToken).ConfigureAwait(false);
        _channel.Closed += error => _failure ??= new IOException("The Cast device ended the session.", error);

        var launchId = _channel.NextRequestId();
        var status = await _channel.RequestAsync(CastChannel.PlatformId, CastChannel.ReceiverNamespace,
            new JsonObject { ["type"] = "LAUNCH", ["appId"] = DefaultMediaReceiverAppId, ["requestId"] = launchId },
            (ns, reply) => ns == CastChannel.ReceiverNamespace && IsLaunchReply(reply, launchId),
            ReplyTimeout, cancellationToken).ConfigureAwait(false);

        if ((string?)status["type"] == "LAUNCH_ERROR")
            throw new InvalidOperationException($"The Cast device couldn't open its media player ({status["reason"]}).");
        var app = FindApp(status) ?? throw new InvalidOperationException("The Cast device didn't open its media player.");
        _transportId = (string?)app["transportId"];
        _sessionId = (string?)app["sessionId"];
        _channel.MessageReceived += OnMessage;
        await _channel.SendAsync(_transportId!, CastChannel.ConnectionNamespace, new JsonObject { ["type"] = "CONNECT" }, cancellationToken).ConfigureAwait(false);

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
                _failure ??= new InvalidOperationException($"The Cast device couldn't play the stream ({type}{(reply["reason"] is { } reason ? $": {reason}" : "")}).");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex) when (ex is IOException or TimeoutException or ObjectDisposedException)
        {
            _failure ??= ex;
        }
    }

    /// <summary>Notices when someone stops casting on the TV (its remote, or another phone taking over).</summary>
    private void OnMessage(string source, string ns, JsonObject message)
    {
        var type = (string?)message["type"];
        var closed = ns == CastChannel.ConnectionNamespace && type == "CLOSE" && source == _transportId;
        var replaced = ns == CastChannel.ReceiverNamespace && type == "RECEIVER_STATUS" && (string?)FindApp(message)?["sessionId"] != _sessionId;
        if (closed || replaced) _failure ??= new IOException("Casting was stopped on the TV.");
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

    private static bool IsLaunchReply(JsonObject reply, int requestId) =>
        (string?)reply["type"] == "LAUNCH_ERROR" ||
        ((string?)reply["type"] == "RECEIVER_STATUS" && ((int?)reply["requestId"] == requestId || FindApp(reply) is not null));

    private static JsonObject? FindApp(JsonObject status) =>
        status["status"]?["applications"]?.AsArray().OfType<JsonObject>()
            .FirstOrDefault(app => (string?)app["appId"] == DefaultMediaReceiverAppId && app["transportId"] is not null);

    public ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken)
    {
        if (_failure is { } failure) throw failure;
        _server?.Add(packet);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendAudioAsync(EncodedAudio audio, CancellationToken cancellationToken)
    {
        if (_failure is { } failure) throw failure;
        _server?.AddAudio(audio);
        return ValueTask.CompletedTask;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        if (_loadTask is not null) await _loadTask.ConfigureAwait(false);
        if (_channel is not null)
        {
            if (_sessionId is not null)
            {
                try
                {
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    await _channel.SendAsync(CastChannel.PlatformId, CastChannel.ReceiverNamespace,
                        new JsonObject { ["type"] = "STOP", ["sessionId"] = _sessionId, ["requestId"] = _channel.NextRequestId() }, timeout.Token).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException) { }
            }
            await _channel.DisposeAsync().ConfigureAwait(false);
        }
        if (_server is not null) await _server.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }
}
