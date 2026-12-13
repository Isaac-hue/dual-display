using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace DualDisplay.Core.Dlna;

/// <summary>
/// Serves one live MPEG-TS stream over plain HTTP for TVs to pull. Uses a raw socket rather than HttpListener,
/// which on Windows needs admin rights (URL ACL) to listen on the LAN.
/// Each client starts at the next keyframe; a client that falls too far behind is resynced at the following one.
/// </summary>
public sealed class LiveStreamServer : IAsyncDisposable
{
    public const string StreamPath = "/stream.ts";
    public const string DlnaProfile = "DLNA.ORG_PN=MPEG_TS_HD_NA_ISO;DLNA.ORG_OP=00;DLNA.ORG_CI=0;DLNA.ORG_FLAGS=01700000000000000000000000000000";
    private const int ClientQueueChunks = 90;

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Client> _clients = [];
    private readonly object _clientsLock = new();
    private long _lastActiveTick = Environment.TickCount64;
    private long _bytesQueued;
    private Task? _acceptLoop;

    public LiveStreamServer(IPAddress bindAddress, int port = 0) => _listener = new TcpListener(bindAddress, port);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int ClientCount { get { lock (_clientsLock) return _clients.Count; } }

    internal long BytesQueued => Interlocked.Read(ref _bytesQueued);

    /// <summary>How long the server has had zero active stream clients (zero while at least one TV is connected).</summary>
    internal TimeSpan IdleDuration
    {
        get
        {
            lock (_clientsLock)
            {
                if (_clients.Count > 0) return TimeSpan.Zero;
                return TimeSpan.FromMilliseconds(Math.Max(0, Environment.TickCount64 - _lastActiveTick));
            }
        }
    }

    public void Start()
    {
        lock (_clientsLock) _lastActiveTick = Environment.TickCount64;
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>Sends a muxed chunk (one access unit) to every connected TV.</summary>
    public void Broadcast(byte[] chunk, bool isKeyFrame)
    {
        lock (_clientsLock)
        {
            if (_clients.Count > 0) _lastActiveTick = Environment.TickCount64;
            foreach (var client in _clients)
            {
                if (!client.Synced)
                {
                    if (!isKeyFrame) continue;
                    client.Synced = true;
                }
                if (client.Queue.Writer.TryWrite(chunk)) Interlocked.Add(ref _bytesQueued, chunk.Length);
                else client.Synced = false; // Behind: skip to the next keyframe.
            }
        }
    }

    private async Task AcceptLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            TcpClient socket;
            try { socket = await _listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false); }
            catch (Exception) when (cancellationToken.IsCancellationRequested) { return; }
            catch (SocketException) { continue; }

            _ = Task.Run(() => ServeAsync(socket, cancellationToken), cancellationToken);
        }
    }

    private async Task ServeAsync(TcpClient socket, CancellationToken cancellationToken)
    {
        using var _ = socket;
        socket.NoDelay = true;
        var stream = socket.GetStream();

        var request = await ReadRequestHeadAsync(stream, cancellationToken).ConfigureAwait(false);
        if (request is null) return;
        var (method, path) = request.Value;

        if (!path.StartsWith(StreamPath, StringComparison.Ordinal) || method is not ("GET" or "HEAD"))
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes("HTTP/1.1 404 Not Found\r\nContent-Length: 0\r\nConnection: close\r\n\r\n"), cancellationToken).ConfigureAwait(false);
            return;
        }

        lock (_clientsLock) _lastActiveTick = Environment.TickCount64;
        if (method == "HEAD")
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(ResponseHead), cancellationToken).ConfigureAwait(false);
            return;
        }

        // Register before sending 200 OK so a client that receives the headers can't miss the first keyframe.
        var client = new Client();
        lock (_clientsLock)
        {
            _clients.Add(client);
            _lastActiveTick = Environment.TickCount64;
        }
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        Task? disconnectWatcher = null;
        try
        {
            await stream.WriteAsync(Encoding.ASCII.GetBytes(ResponseHead), linked.Token).ConfigureAwait(false);
            disconnectWatcher = WatchForDisconnectAsync(stream, linked);
            await foreach (var chunk in client.Queue.Reader.ReadAllAsync(linked.Token).ConfigureAwait(false))
                await stream.WriteAsync(chunk, linked.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // TV disconnected or server stopping.
        }
        finally
        {
            linked.Cancel();
            lock (_clientsLock)
            {
                _clients.Remove(client);
                _lastActiveTick = Environment.TickCount64;
            }
            if (disconnectWatcher is not null) await disconnectWatcher.ConfigureAwait(false);
        }
    }

    /// <summary>Watches the inbound half of the HTTP socket for EOF so a TV closing the stream is noticed immediately.</summary>
    private static async Task WatchForDisconnectAsync(NetworkStream stream, CancellationTokenSource linked)
    {
        var buffer = new byte[16];
        try
        {
            while (await stream.ReadAsync(buffer, linked.Token).ConfigureAwait(false) > 0) { }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        try { linked.Cancel(); } catch (ObjectDisposedException) { }
    }

    internal static string ResponseHead =>
        "HTTP/1.1 200 OK\r\n" +
        "Content-Type: video/mp2t\r\n" +
        "transferMode.dlna.org: Streaming\r\n" +
        $"contentFeatures.dlna.org: {DlnaProfile}\r\n" +
        "Cache-Control: no-cache\r\n" +
        "Connection: close\r\n\r\n";

    private static async Task<(string Method, string Path)?> ReadRequestHeadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var length = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            while (length < buffer.Length)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(length), timeout.Token).ConfigureAwait(false);
                if (read == 0) return null;
                length += read;
                var text = Encoding.ASCII.GetString(buffer, 0, length);
                if (!text.Contains("\r\n\r\n", StringComparison.Ordinal)) continue;

                var requestLine = text[..text.IndexOf("\r\n", StringComparison.Ordinal)].Split(' ');
                return requestLine.Length >= 2 ? (requestLine[0], requestLine[1]) : null;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        return null;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        lock (_clientsLock) foreach (var client in _clients) client.Queue.Writer.TryComplete();
        if (_acceptLoop is not null) await _acceptLoop.ConfigureAwait(false);
        _cts.Dispose();
    }

    private sealed class Client
    {
        public Channel<byte[]> Queue { get; } = Channel.CreateBounded<byte[]>(
            new BoundedChannelOptions(ClientQueueChunks) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });

        public bool Synced { get; set; }
    }
}
