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
    private Task? _acceptLoop;

    public LiveStreamServer(IPAddress bindAddress, int port = 0) => _listener = new TcpListener(bindAddress, port);

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public int ClientCount { get { lock (_clientsLock) return _clients.Count; } }

    public void Start()
    {
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>Sends a muxed chunk (one access unit) to every connected TV.</summary>
    public void Broadcast(byte[] chunk, bool isKeyFrame)
    {
        lock (_clientsLock)
        {
            foreach (var client in _clients)
            {
                if (!client.Synced)
                {
                    if (!isKeyFrame) continue;
                    client.Synced = true;
                }
                if (!client.Queue.Writer.TryWrite(chunk)) client.Synced = false; // Behind: skip to the next keyframe.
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

        await stream.WriteAsync(Encoding.ASCII.GetBytes(ResponseHead), cancellationToken).ConfigureAwait(false);
        if (method == "HEAD") return;

        var client = new Client();
        lock (_clientsLock) _clients.Add(client);
        try
        {
            await foreach (var chunk in client.Queue.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
                await stream.WriteAsync(chunk, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException)
        {
            // TV disconnected or server stopping.
        }
        finally
        {
            lock (_clientsLock) _clients.Remove(client);
        }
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
