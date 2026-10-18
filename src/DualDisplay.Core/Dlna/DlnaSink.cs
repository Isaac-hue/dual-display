using System.Net;
using System.Net.Sockets;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Dlna;

/// <summary>
/// Mirrors to a DLNA smart TV: serves the stream as live MPEG-TS over HTTP and tells the TV to play that URL.
/// TVs buffer DLNA streams, so expect a few seconds of delay.
/// </summary>
public sealed class DlnaSink : IReceiverSink
{
    private readonly HttpClient _http;
    private readonly TsMuxer _muxer = new();
    private LiveStreamServer? _server;
    private AvTransportClient? _transport;

    public DlnaSink(Receiver receiver, HttpClient http)
    {
        if (receiver.Protocol != ReceiverProtocol.Dlna || receiver.DescriptionUrl is null)
            throw new ArgumentException("DlnaSink needs a DLNA receiver with a description URL.", nameof(receiver));
        Receiver = receiver;
        _http = http;
    }

    public Receiver Receiver { get; }

    /// <summary>The URL the TV was told to play.</summary>
    public Uri? StreamUrl { get; private set; }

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
        _server?.Broadcast(_muxer.Mux(packet), packet.IsKeyFrame);
        return ValueTask.CompletedTask;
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
