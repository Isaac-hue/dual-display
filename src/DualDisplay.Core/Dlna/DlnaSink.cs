using System.Net;
using System.Net.Sockets;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Dlna;

/// <summary>
/// Mirrors to a DLNA smart TV: serves the stream as live MPEG-TS over HTTP and tells the TV to play that URL.
/// TVs buffer DLNA streams, so expect a few seconds of delay.
/// </summary>
public sealed class DlnaSink : IReceiverSink, IAudioReceiverSink
{
    private readonly HttpClient _http;
    private readonly TsMuxer _muxer;
    private LiveStreamServer? _server;
    private AvTransportClient? _transport;

    /// <param name="includeAudio">When true the MPEG-TS stream carries the PC's system audio as well as the video.</param>
    public DlnaSink(Receiver receiver, HttpClient http, bool includeAudio = false)
    {
        if (receiver.Protocol != ReceiverProtocol.Dlna || receiver.DescriptionUrl is null)
            throw new ArgumentException("DlnaSink needs a DLNA receiver with a description URL.", nameof(receiver));
        Receiver = receiver;
        _http = http;
        _muxer = new TsMuxer(includeAudio);
    }

    public Receiver Receiver { get; }

    /// <summary>The URL the TV was told to play.</summary>
    public Uri? StreamUrl { get; private set; }

    /// <summary>
    /// Grace window with zero HTTP stream clients before the sink fails (long enough for Samsung/LG probe
    /// requests that reconnect a second later, short enough to trigger auto-reconnect when a TV drops off).
    /// </summary>
    internal TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(15);

    internal long BytesQueued => _server?.BytesQueued ?? 0;

    public async Task ConnectAsync(CancellationToken cancellationToken)
    {
        _transport = await AvTransportClient.CreateAsync(_http, new Uri(Receiver.DescriptionUrl!), cancellationToken).ConfigureAwait(false);

        _server = new LiveStreamServer(IPAddress.Any);
        _server.Start();

        var localAddress = LocalAddressFacing(Receiver.Address);
        StreamUrl = new Uri($"http://{localAddress}:{_server.Port}{LiveStreamServer.StreamPath}");

        await _transport.SetUriAsync(StreamUrl, "Dual Display", cancellationToken).ConfigureAwait(false);
        await _transport.PlayAsync(cancellationToken).ConfigureAwait(false);
    }

    public ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken)
    {
        EnsureClientActive();
        _server?.Broadcast(_muxer.Mux(packet), packet.IsKeyFrame);
        return ValueTask.CompletedTask;
    }

    public ValueTask SendAudioAsync(EncodedAudio audio, CancellationToken cancellationToken)
    {
        EnsureClientActive();
        // Not a keyframe: audio only reaches TVs that have already synced on a video keyframe.
        _server?.Broadcast(_muxer.MuxAudio(audio), isKeyFrame: false);
        return ValueTask.CompletedTask;
    }

    private void EnsureClientActive()
    {
        if (_server is not null && _server.IdleDuration > IdleTimeout)
            throw new IOException("The TV stopped pulling the video stream.");
    }

    /// <summary>The PC's IP address on the network that reaches the TV (no packets are sent).</summary>
    internal static IPAddress LocalAddressFacing(IPAddress remote)
    {
        using var probe = new Socket(remote.AddressFamily, SocketType.Dgram, ProtocolType.Udp);
        probe.Connect(remote, 9);
        return ((IPEndPoint)probe.LocalEndPoint!).Address;
    }

    public async ValueTask DisposeAsync()
    {
        if (_transport is not null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            try { await _transport.StopAsync(timeout.Token).ConfigureAwait(false); }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException) { }
        }
        if (_server is not null) await _server.DisposeAsync().ConfigureAwait(false);
    }
}
