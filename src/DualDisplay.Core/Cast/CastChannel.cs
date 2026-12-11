using System.Buffers.Binary;
using System.Net.Security;
using System.Net.Sockets;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace DualDisplay.Core.Cast;

/// <summary>
/// A Cast V2 control connection: TLS to port 8009, length-prefixed protobuf messages carrying JSON.
/// Answers the receiver's heartbeat pings, enforces heartbeat liveness, and lets callers wait for a reply by <c>requestId</c>.
/// </summary>
internal sealed class CastChannel : IAsyncDisposable
{
    public const string ConnectionNamespace = "urn:x-cast:com.google.cast.tp.connection";
    public const string HeartbeatNamespace = "urn:x-cast:com.google.cast.tp.heartbeat";
    public const string ReceiverNamespace = "urn:x-cast:com.google.cast.receiver";
    public const string MediaNamespace = "urn:x-cast:com.google.cast.media";
    public const string WebRtcNamespace = "urn:x-cast:com.google.cast.webrtc";
    public const string SenderId = "sender-0";
    public const string PlatformId = "receiver-0";

    private const int MaxMessageBytes = 64 * 1024;
    private static readonly TimeSpan DefaultPingInterval = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultHeartbeatTimeout = TimeSpan.FromSeconds(15);

    private readonly TcpClient _socket;
    private readonly SslStream _tls;
    private readonly TimeSpan _pingInterval;
    private readonly TimeSpan _heartbeatTimeout;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly CancellationTokenSource _cts = new();
    private readonly object _waitersLock = new();
    private readonly List<PendingRequest> _waiters = [];
    private bool _closed;
    private long _lastReceivedTick;
    private int _closedNotified;
    private Task? _readLoop, _pingLoop;
    private int _nextRequestId;

    private CastChannel(TcpClient socket, SslStream tls, TimeSpan pingInterval, TimeSpan heartbeatTimeout)
    {
        _socket = socket;
        _tls = tls;
        _pingInterval = pingInterval;
        _heartbeatTimeout = heartbeatTimeout;
        _lastReceivedTick = Environment.TickCount64;
    }

    /// <summary>Raised when the receiver closes the connection or stops answering.</summary>
    public event Action<Exception?>? Closed;

    /// <summary>Raised for every message other than heartbeats, with its sender and namespace.</summary>
    public event Action<string, string, JsonObject>? MessageReceived;

    public static Task<CastChannel> ConnectAsync(string host, int port, CancellationToken cancellationToken) =>
        ConnectAsync(host, port, DefaultPingInterval, DefaultHeartbeatTimeout, cancellationToken);

    internal static async Task<CastChannel> ConnectAsync(
        string host, int port, TimeSpan pingInterval, TimeSpan heartbeatTimeout, CancellationToken cancellationToken)
    {
        var socket = new TcpClient { NoDelay = true };
        try
        {
            await socket.ConnectAsync(host, port, cancellationToken).ConfigureAwait(false);
            // Cast devices use self-signed certificates; the protocol's own device authentication is optional for senders.
            var tls = new SslStream(socket.GetStream(), leaveInnerStreamOpen: false, (_, _, _, _) => true);
            await tls.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = host }, cancellationToken).ConfigureAwait(false);
            var channel = new CastChannel(socket, tls, pingInterval, heartbeatTimeout);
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
        var waiter = new PendingRequest(isReply);
        lock (_waitersLock)
        {
            if (_closed) throw new IOException("The Cast device closed the connection.");
            _waiters.Add(waiter);
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(timeout);
        try
        {
            await SendAsync(destination, ns, message, deadline.Token).ConfigureAwait(false);
            return await waiter.Completion.Task.WaitAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"The Cast device didn't answer {message["type"]}.");
        }
        finally
        {
            lock (_waitersLock) _waiters.Remove(waiter);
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

                Interlocked.Exchange(ref _lastReceivedTick, Environment.TickCount64);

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
                DispatchToWaiters(message.Namespace, json);
            }
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
        catch (Exception ex) when (ex is IOException or SocketException or InvalidDataException or JsonException or ObjectDisposedException)
        {
            error = ex;
        }

        FailWaitersAndNotify(error);
    }

    private void DispatchToWaiters(string ns, JsonObject json)
    {
        List<PendingRequest>? matched = null;
        lock (_waitersLock)
        {
            for (var i = _waiters.Count - 1; i >= 0; i--)
            {
                var waiter = _waiters[i];
                if (!waiter.Match(ns, json)) continue;
                matched ??= [];
                matched.Add(waiter);
                _waiters.RemoveAt(i);
            }
        }
        if (matched is null) return;
        foreach (var waiter in matched) waiter.Completion.TrySetResult(json);
    }

    private void FailWaitersAndNotify(Exception? error)
    {
        List<PendingRequest> remaining;
        lock (_waitersLock)
        {
            _closed = true;
            remaining = [.. _waiters];
            _waiters.Clear();
        }
        var closedError = error ?? new IOException("The Cast device closed the connection.");
        foreach (var waiter in remaining) waiter.Completion.TrySetException(closedError);

        if (!_cts.IsCancellationRequested && Interlocked.Exchange(ref _closedNotified, 1) == 0)
            Closed?.Invoke(error);
    }

    private async Task PingLoopAsync()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                await Task.Delay(_pingInterval, _cts.Token).ConfigureAwait(false);
                var elapsedMs = Environment.TickCount64 - Interlocked.Read(ref _lastReceivedTick);
                if (elapsedMs > _heartbeatTimeout.TotalMilliseconds)
                {
                    var timeout = new TimeoutException("The Cast device stopped answering heartbeats.");
                    FailWaitersAndNotify(timeout);
                    try { _socket.Close(); } catch (Exception) { }
                    return;
                }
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

    private sealed class PendingRequest(Func<string, JsonObject, bool> match)
    {
        public Func<string, JsonObject, bool> Match { get; } = match;
        public TaskCompletionSource<JsonObject> Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }
}
