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
        var netStream = socket.GetStream();
        var reader = new HttpHeaderReader(netStream);

        var request = await reader.ReadAsync(cancellationToken).ConfigureAwait(false);
        if (request is null) return;

        if (request.Path.StartsWith("/ws", StringComparison.Ordinal) && request.Headers.TryGetValue("Sec-WebSocket-Key", out var key))
        {
            await ServeWebSocketAsync(socket, reader.AsStream(), netStream, request, key, cancellationToken).ConfigureAwait(false);
            return;
        }

        if (request.Method == "GET" && (request.Path == "/" || request.Path.StartsWith("/?", StringComparison.Ordinal)))
        {
            await WriteResponseAsync(netStream, "200 OK", "text/html; charset=utf-8", ViewerPage.Html, cancellationToken).ConfigureAwait(false);
            return;
        }

        await WriteResponseAsync(netStream, "404 Not Found", "text/plain", "Not found"u8.ToArray(), cancellationToken).ConfigureAwait(false);
    }

    private async Task ServeWebSocketAsync(TcpClient socket, Stream readStream, NetworkStream writeStream, HttpRequestHead request, string key, CancellationToken cancellationToken)
    {
        var handshake =
            "HTTP/1.1 101 Switching Protocols\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            $"Sec-WebSocket-Accept: {WebSocketFrames.AcceptKey(key)}\r\n\r\n";
        await writeStream.WriteAsync(Encoding.ASCII.GetBytes(handshake), cancellationToken).ConfigureAwait(false);

        var remote = ((IPEndPoint)socket.Client.RemoteEndPoint!).Address.MapToIPv4();
        request.Headers.TryGetValue("User-Agent", out var userAgent);
        var viewer = new BrowserViewer(BrowserViewer.CreateReceiver(remote, Port, userAgent, NameResolver?.Invoke(remote)));

        var writer = Task.Run(() => viewer.WriteLoopAsync(writeStream), cancellationToken);
        lock (_viewersLock) _viewers.Add(viewer);
        ViewerJoined?.Invoke(viewer);
        try
        {
            // The page only sends pings and close; anything else is ignored.
            while (viewer.IsConnected && await WebSocketFrames.ReadAsync(readStream, cancellationToken).ConfigureAwait(false) is { } frame)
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

    /// <summary>The PC's best address on the local network: a physical IPv4 interface with a default gateway, skipping virtual/tunnel adapters.</summary>
    public static IPAddress LocalNetworkAddress() => LocalNetworkAddresses().FirstOrDefault() ?? IPAddress.Loopback;

    /// <summary>Active non-loopback IPv4 LAN addresses, physical gateway interfaces first (used for SSDP multicast and viewer URLs).</summary>
    internal static IReadOnlyList<IPAddress> LocalNetworkAddresses()
    {
        try
        {
            return (
                from nic in NetworkInterface.GetAllNetworkInterfaces()
                where nic.OperationalStatus == OperationalStatus.Up
                      && nic.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel or NetworkInterfaceType.Ppp)
                let isVirtual = IsLikelyVirtualAdapter(nic)
                let props = nic.GetIPProperties()
                from address in props.UnicastAddresses
                where address.Address.AddressFamily == AddressFamily.InterNetwork && !IsApipa(address.Address)
                orderby !isVirtual descending,
                        props.GatewayAddresses.Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any)) descending,
                        nic.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211 descending
                select address.Address
            ).Distinct().ToList();
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    private static bool IsLikelyVirtualAdapter(NetworkInterface nic)
    {
        var label = $"{nic.Name} {nic.Description}";
        return label.Contains("Hyper-V", StringComparison.OrdinalIgnoreCase)
            || label.Contains("vEthernet", StringComparison.OrdinalIgnoreCase)
            || label.Contains("WSL", StringComparison.OrdinalIgnoreCase)
            || label.Contains("VirtualBox", StringComparison.OrdinalIgnoreCase)
            || label.Contains("VMware", StringComparison.OrdinalIgnoreCase)
            || label.Contains("Tailscale", StringComparison.OrdinalIgnoreCase)
            || label.Contains("ZeroTier", StringComparison.OrdinalIgnoreCase)
            || label.Contains("WireGuard", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsApipa(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4 && bytes[0] == 169 && bytes[1] == 254;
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
    public static Task<HttpRequestHead?> ReadAsync(Stream stream, CancellationToken cancellationToken) =>
        new HttpHeaderReader(stream).ReadAsync(cancellationToken);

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

/// <summary>
/// Reads HTTP request headers in buffered chunks (avoiding one-byte-per-syscall reads) while preserving any
/// trailing bytes on the connection for HTTP keep-alive or upgraded WebSocket frames.
/// </summary>
internal sealed class HttpHeaderReader(Stream inner)
{
    private readonly byte[] _buffer = new byte[8192];
    private int _start;
    private int _end;

    public async Task<HttpRequestHead?> ReadAsync(CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            while (true)
            {
                var endOfHeaders = FindHeaderTerminator();
                if (endOfHeaders >= 0)
                {
                    var headerLength = endOfHeaders - _start;
                    var text = Encoding.ASCII.GetString(_buffer, _start, headerLength);
                    _start = endOfHeaders;
                    if (_start == _end) _start = _end = 0;
                    return HttpRequestHead.Parse(text);
                }

                var unread = _end - _start;
                if (unread >= _buffer.Length) return null; // Headers exceed 8 KiB limit.
                if (_start > 0 && _end == _buffer.Length)
                {
                    _buffer.AsSpan(_start, unread).CopyTo(_buffer);
                    _start = 0;
                    _end = unread;
                }

                var read = await inner.ReadAsync(_buffer.AsMemory(_end, _buffer.Length - _end), timeout.Token).ConfigureAwait(false);
                if (read == 0) return null;
                _end += read;
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException)
        {
            return null;
        }
    }

    public Stream AsStream() => _start < _end
        ? new PrefixedStream(_buffer.AsMemory(_start, _end - _start), inner)
        : inner;

    private int FindHeaderTerminator()
    {
        for (var i = _start; i + 3 < _end; i++)
        {
            if (_buffer[i] == '\r' && _buffer[i + 1] == '\n' && _buffer[i + 2] == '\r' && _buffer[i + 3] == '\n')
                return i + 4;
        }
        return -1;
    }

    private sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream inner) : Stream
    {
        private ReadOnlyMemory<byte> _prefix = prefix;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() => inner.Flush();
        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_prefix.IsEmpty)
            {
                var n = Math.Min(buffer.Length, _prefix.Length);
                _prefix[..n].CopyTo(buffer);
                _prefix = _prefix[n..];
                return ValueTask.FromResult(n);
            }
            return inner.ReadAsync(buffer, cancellationToken);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
