using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Channels;

namespace DualDisplay.Core.Cast;

/// <summary>
/// A Cast V2 control connection: TLS to port 8009, length-prefixed protobuf messages carrying JSON.
/// Answers the receiver's heartbeat pings and lets callers wait for a reply by <c>requestId</c>.
/// </summary>
internal sealed class CastChannel : IAsyncDisposable
{
    public const string ConnectionNamespace = "urn:x-cast:com.google.cast.tp.connection";
    public const string HeartbeatNamespace = "urn:x-cast:com.google.cast.tp.heartbeat";
    public const string ReceiverNamespace = "urn:x-cast:com.google.cast.receiver";
    public const string MediaNamespace = "urn:x-cast:com.google.cast.media";
    public const string SenderId = "sender-0";
    public const string PlatformId = "receiver-0";

    private const int MaxMessageBytes = 64 * 1024;
    private static readonly TimeSpan PingInterval = TimeSpan.FromSeconds(5);

    private readonly TcpClient _socket;
    private readonly SslStream _tls;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<(string Namespace, JsonObject Message)> _inbox = Channel.CreateUnbounded<(string, JsonObject)>();
    private Task? _readLoop, _pingLoop;
    private int _nextRequestId;

    private CastChannel(TcpClient socket, SslStream tls)
    {
        _socket = socket;
        _tls = tls;
    }

    /// <summary>Raised when the receiver closes the connection or stops answering.</summary>
    public event Action<Exception?>? Closed;

    /// <summary>Raised for every message other than heartbeats, with its sender and namespace.</summary>
    public event Action<string, string, JsonObject>? MessageReceived;

    public static async Task<CastChannel> ConnectAsync(string host, int port, CancellationToken cancellationToken)
    {
        var socket = new TcpClient { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            // Cast devices use self-signed certificates; the protocol's own device authentication is optional for senders.
            var tls = new SslStream(socket.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, cancellationToken).ConfigureAwait(false);
            var channel = new CastChannel(socket, tls);
            channel._readLoop = Task.Run(channel.ReadLoopAsync);
            await channel.SendAsync(PlatformId, ConnectionNamespace, new JsonObject { ["type"] = "CONNECT" }, cancellationToken).ConfigureAwait(false);
            channel._pingLoop = Task.Run(channel.PingLoopAsync);
            return channel;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public int NextRequestId() => Interlocked.Increment(ref _nextRequestId);

    public async Task SendAsync(string destination, string ns, JsonObject message, CancellationToken cancellationToken)
    {
        var body = new CastMessage(SenderId, destination, ns, message.ToJsonString()).Encode();
        var frame = new byte[4 + body.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, body.Length);
        body.CopyTo(frame, 4);

        await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await _tls.WriteAsync(frame, cancellationToken).ConfigureAwait(false);
            await _tls.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    /// <summary>Sends a request and waits for the first message that matches <paramref name="isReply"/>.</summary>
    public async Task<JsonObject> RequestAsync(string destination, string ns, JsonObject message, Func<string, JsonObject, bool> isReply, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        await SendAsync(destination, ns, message, deadline.Token).ConfigureAwait(false);
        try
        {
            while (true)
            {
                var (replyNamespace, reply) = await _inbox.Reader.ReadAsync(deadline.Token).ConfigureAwait(false);
                if (isReply(replyNamespace, reply)) return reply;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The Cast device didn't answer {message["type"]}.");
        }
        catch (ChannelClosedException)
        {
            throw new IOException("The Cast device closed the connection.");
        }
    }

    private async Task ReadLoopAsync()
    {
        Exception? error = null;
        var header = new byte[4];
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await _tls.ReadExactlyAsync(header, _cts.Token).ConfigureAwait(false);
                var length = BinaryPrimitives.ReadInt32BigEndian(header);
                if (length is < 0 or > MaxMessageBytes) throw new InvalidDataException($"Cast message of {length} bytes.");
                var body = new byte[length];
                await _tls.ReadExactlyAsync(body, _cts.Token).ConfigureAwait(false);

                var message = CastMessage.Decode(body);
                if (JsonNode.Parse(message.Payload) is not JsonObject json) continue;
                var type = (string?)json["type"];

                if (message.Namespace == HeartbeatNamespace)
                {
                    if (type == "PING") await SendAsync(message.SourceId, HeartbeatNamespace, new JsonObject { ["type"] = "PONG" }, _cts.Token).ConfigureAwait(false);
                    continue;
                }
                if (message.Namespace == ConnectionNamespace && type == "CLOSE" && message.SourceId == PlatformId)
                    break;
                MessageReceived?.Invoke(message.SourceId, message.Namespace, json);
                _inbox.Writer.TryWrite((message.Namespace, json));
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or JsonException or ObjectDisposedException)
        {
            error = ex;
        }
        _inbox.Writer.TryComplete();
        if (!_cts.IsCancellationRequested) Closed?.Invoke(error);
    }

    private async Task PingLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(PingInterval, _cts.Token).ConfigureAwait(false);
                await SendAsync(PlatformId, HeartbeatNamespace, new JsonObject { ["type"] = "PING" }, _cts.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) when (ex is IOException or SocketException or ObjectDisposedException) { }
    }

    public async ValueTask DisposeAsync()
    {
        if (_cts.IsCancellationRequested) return;
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await SendAsync(PlatformId, ConnectionNamespace, new JsonObject { ["type"] = "CLOSE" }, timeout.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException) { }

        _cts.Cancel();
        _tls.Dispose();
        _socket.Dispose();
        foreach (var loop in new[] { _readLoop, _pingLoop })
            if (loop is not null) await loop.ConfigureAwait(false);
        _cts.Dispose();
    }
}
