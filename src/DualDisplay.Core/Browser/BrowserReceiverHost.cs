using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;

namespace DualDisplay.Core.Browser;

/// <summary>
/// Lets any device with a modern browser act as a receiver: it serves the viewer page and accepts
/// the page's WebSocket. Each open page shows up as a <see cref="BrowserViewer"/> the user can mirror to.
/// </summary>
public sealed class BrowserReceiverHost : IAsyncDisposable
{
    public const int DefaultPort = 7210;

    private TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<BrowserViewer> _viewers = [];
    private readonly object _viewersLock = new();
    private Task? _acceptLoop;

    public BrowserReceiverHost(IPAddress? bindAddress = null, int port = DefaultPort)
    {
        _listener = new TcpListener(bindAddress ?? IPAddress.Any, port);
    }

    /// <summary>Optional lookup of a friendly device name by IP (e.g. "Ifeoluwa's Mac mini" from mDNS).</summary>
    public Func<IPAddress, string?>? NameResolver { get; set; }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public IReadOnlyList<BrowserViewer> Viewers { get { lock (_viewersLock) return [.. _viewers]; } }

    public event Action<BrowserViewer>? ViewerJoined;
    public event Action<BrowserViewer>? ViewerLeft;

    /// <summary>The address people type into the browser on the other device.</summary>
    public Uri ViewerUrl => new($"http://{LocalNetworkAddress()}:{Port}/");

    /// <summary>Starts listening on the default port, or any free port if that one is taken.</summary>
    public void Start()
    {
        try
        {
            _listener.Start();
        }
        catch (SocketException)
        {
            _listener = new TcpListener(((IPEndPoint)_listener.LocalEndpoint).Address, 0);
            _listener.Start();
        }
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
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

        var request = await HttpRequestHead.ReadAsync(stream, cancellationToken).ConfigureAwait(false);
        if (request is null) return;

        if (request.Path.StartsWith("/ws", StringComparison.Ordinal) && request.Headers.TryGetValue("Sec-WebSocket-Key", out var key))
        {
            await ServeWebSocketAsync(socket, stream, request, key, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Method == "GET" && (request.Path == "/" || request.Path.StartsWith("/?", StringComparison.Ordinal)))
        {
            await WriteResponseAsync(stream, "200 OK", "text/html; charset=utf-8", ViewerPage.Html, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteResponseAsync(stream, "404 Not Found", "text/plain", "Not found"u8.ToArray(), cancellationToken).ConfigureAwait(false);
    }

    private async Task ServeWebSocketAsync(TcpClient socket, NetworkStream stream, HttpRequestHead request, string key, CancellationToken cancellationToken)
    {
        var handshake =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {WebSocketFrames.AcceptKey(key)}\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), cancellationToken).ConfigureAwait(false);

        var remote = ((IPEndPoint)socket.Client.RemoteEndPoint!).Address.MapToIPv4();
        request.Headers.TryGetValue("User-Agent", out var userAgent);
        var viewer = new BrowserViewer(BrowserViewer.CreateReceiver(remote, Port, userAgent, NameResolver?.Invoke(remote)));

        var writer = Task.Run(() => viewer.WriteLoopAsync(stream), cancellationToken);
        lock (_viewersLock) _viewers.Add(viewer);
        ViewerJoined?.Invoke(viewer);
        try
        {
            // The page only sends pings and close; anything else is ignored.
            while (viewer.IsConnected && await WebSocketFrames.ReadAsync(stream, cancellationToken).ConfigureAwait(false) is { } frame)
            {
                if (frame.Opcode == WebSocketFrames.OpClose)
                {
                    viewer.CloseGracefully();
                    break;
                }
                if (frame.Opcode == WebSocketFrames.OpPing) viewer.Pong(frame.Payload);
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or SocketException)
        {
        }
        finally
        {
            if (!await IsCompletedWithin(writer, TimeSpan.FromSeconds(1)).ConfigureAwait(false)) viewer.Close();
            await writer.ConfigureAwait(false);
            viewer.Close();
            lock (_viewersLock) _viewers.Remove(viewer);
            ViewerLeft?.Invoke(viewer);
        }
    }

    private static async Task<bool> IsCompletedWithin(Task task, TimeSpan timeout) =>
        await Task.WhenAny(task, Task.Delay(timeout)).ConfigureAwait(false) == task;

    private static async Task WriteResponseAsync(NetworkStream stream, string status, string contentType, byte[] body, CancellationToken cancellationToken)
    {
        var head = $"HTTP/1.1 {status}\r\nContent-Type: {contentType}\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(head), cancellationToken).ConfigureAwait(false);
        await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>The PC's address on the local network: an IPv4 address on an interface that has a default gateway.</summary>
    public static IPAddress LocalNetworkAddress()
    {
        var candidates =
            from nic in NetworkInterface.GetAllNetworkInterfaces()
            where nic.OperationalStatus == OperationalStatus.Up && nic.NetworkInterfaceType != NetworkInterfaceType.Loopback
            let props = nic.GetIPProperties()
            from address in props.UnicastAddresses
            where address.Address.AddressFamily == AddressFamily.InterNetwork
            orderby props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork) descending,
                    nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 descending
            select address.Address;
        return candidates.FirstOrDefault() ?? IPAddress.Loopback;
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        foreach (var viewer in Viewers) viewer.Close();
        if (_acceptLoop is not null) await _acceptLoop.ConfigureAwait(false);
        _cts.Dispose();
    }
}

/// <summary>Request line and headers of an HTTP request.</summary>
internal sealed record HttpRequestHead(string Method, string Path, IReadOnlyDictionary<string, string> Headers)
{
    public static async Task<HttpRequestHead?> ReadAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        var buffer = new byte[8192];
        var length = 0;
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            while (length < buffer.Length)
            {
                // Read one byte at a time so nothing after the headers (e.g. a WebSocket frame) is consumed.
                var read = await stream.ReadAsync(buffer.AsMemory(length, 1), timeout.Token).ConfigureAwait(false);
                if (read == 0) return null;
                length++;
                if (length >= 4 && buffer[length - 4] == '\r' && buffer[length - 3] == '\n' && buffer[length - 2] == '\r' && buffer[length - 1] == '\n')
                    return Parse(Encoding.ASCII.GetString(buffer, 0, length));
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException) { }
        return null;
    }

    internal static HttpRequestHead? Parse(string text)
    {
        var lines = text.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        var requestLine = lines.FirstOrDefault()?.Split(' ');
        if (requestLine is not { Length: >= 2 }) return null;

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(1))
        {
            var colon = line.IndexOf(':');
            if (colon > 0) headers[line[..colon].Trim()] = line[(colon + 1)..].Trim();
        }
        return new HttpRequestHead(requestLine[0], requestLine[1], headers);
    }
}
