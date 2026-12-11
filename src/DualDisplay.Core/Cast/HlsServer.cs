using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using DualDisplay.Core.Browser;
using DualDisplay.Core.Dlna;
using DualDisplay.Core.Pipeline;

namespace DualDisplay.Core.Cast;

/// <summary>
/// Serves the stream as live HLS (MPEG-TS segments, one per keyframe interval) for receivers that only play
/// URLs, like the Cast Default Media Receiver. Segments live in memory and only the last few are kept.
/// </summary>
public sealed class HlsServer : IAsyncDisposable
{
    public const string PlaylistPath = "/live.m3u8";

    /// <summary>Segments listed in the playlist. Players start about three from the end.</summary>
    private const int PlaylistSegments = 5;

    /// <summary>Segments kept in memory: a few more than listed, for players still fetching older ones.</summary>
    private const int KeptSegments = 10;

    /// <summary>
    /// Encoders add keyframes on scene cuts as well as twice a second; a segment only ends at a keyframe
    /// at least this long after it started, so the playlist doesn't fill up with tiny segments. Kept to about
    /// half a second (matching the keyframe interval) so the TVs sit close to the live edge for near-live switching.
    /// </summary>
    private static readonly TimeSpan MinSegmentDuration = TimeSpan.FromSeconds(0.45);

    /// <summary>
    /// Tells the player to start, and hold, this far back from the live edge instead of HLS's default of three
    /// target-durations. With sub-second segments the target-duration rounds up to one second, so that default
    /// parks the TV about three seconds behind live — the bulk of the switch lag. About a second keeps the TVs
    /// close to live for near-immediate scripture and picture changes while leaving a little slack for Wi-Fi jitter.
    /// </summary>
    private static readonly TimeSpan LiveEdgeOffset = TimeSpan.FromSeconds(1.0);

    private readonly TcpListener _listener;
    private readonly CancellationTokenSource _cts = new();
    private readonly TsMuxer _muxer;
    private readonly LinkedList<Segment> _segments = new();
    private readonly object _lock = new();
    private MemoryStream? _current;
    private TimeSpan _currentStart;
    private int _currentWidth, _currentHeight;
    private long _nextSequence;
    private Task? _acceptLoop;

    public HlsServer(IPAddress bindAddress, int port = 0, bool hasAudio = false)
    {
        _listener = new TcpListener(bindAddress, port);
        _muxer = new TsMuxer(hasAudio);
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    /// <summary>Completed segments currently available.</summary>
    public int SegmentCount { get { lock (_lock) return _segments.Count; } }

    /// <summary>The bytes of the oldest completed segment, for tests.</summary>
    internal byte[] DebugFirstSegment() { lock (_lock) return _segments.First().Data; }

    public void Start()
    {
        _listener.Start();
        _acceptLoop = Task.Run(() => AcceptLoopAsync(_cts.Token));
    }

    /// <summary>Adds one access unit. A keyframe half a second into the current segment (or after a resolution change) starts the next one.</summary>
    public void Add(EncodedPacket packet)
    {
        lock (_lock)
        {
            var resolutionChanged = _current is not null && packet.Width > 0 && packet.Height > 0 &&
                                    (packet.Width != _currentWidth || packet.Height != _currentHeight);
            if (packet.IsKeyFrame && (_current is null || resolutionChanged || packet.Timestamp - _currentStart >= MinSegmentDuration))
            {
                if (_current is not null) CloseSegment(packet.Timestamp);
                _current = new MemoryStream();
                _currentStart = packet.Timestamp;
                _currentWidth = packet.Width;
                _currentHeight = packet.Height;
            }
            if (_current is null) return; // Wait for the first keyframe.
            _current.Write(_muxer.Mux(packet));
        }
    }

    /// <summary>Adds one audio frame to the current segment. Ignored until the first video keyframe opens a segment.</summary>
    public void AddAudio(EncodedAudio audio)
    {
        lock (_lock)
        {
            if (_current is null) return; // No segment open yet; audio before the first keyframe has nowhere to go.
            _current.Write(_muxer.MuxAudio(audio));
        }
    }

    private void CloseSegment(TimeSpan end)
    {
        var duration = end - _currentStart;
        if (duration <= TimeSpan.Zero) duration = TimeSpan.FromSeconds(1);
        _segments.AddLast(new Segment(_nextSequence++, _current!.ToArray(), duration));
        while (_segments.Count > KeptSegments) _segments.RemoveFirst();
    }

    internal string BuildPlaylist()
    {
        lock (_lock)
        {
            var listed = _segments.Skip(Math.Max(0, _segments.Count - PlaylistSegments)).ToList();
            var target = listed.Count == 0 ? 2 : (int)Math.Ceiling(listed.Max(s => s.Duration.TotalSeconds));
            var text = new StringBuilder()
                .Append("#EXTM3U\n#EXT-X-VERSION:3\n")
                .Append(CultureInfo.InvariantCulture, $"#EXT-X-TARGETDURATION:{Math.Max(1, target)}\n")
                .Append(CultureInfo.InvariantCulture, $"#EXT-X-MEDIA-SEQUENCE:{(listed.Count == 0 ? _nextSequence : listed[0].Sequence)}\n");
            if (listed.Count > 0)
                text.Append(CultureInfo.InvariantCulture, $"#EXT-X-START:TIME-OFFSET=-{LiveEdgeOffset.TotalSeconds:0.000}\n");
            foreach (var segment in listed)
                text.Append(CultureInfo.InvariantCulture, $"#EXTINF:{segment.Duration.TotalSeconds:0.000},\nseg{segment.Sequence}.ts\n");
            return text.ToString();
        }
    }

    private byte[]? FindSegment(string path)
    {
        if (!path.StartsWith("/seg", StringComparison.Ordinal) || !path.EndsWith(".ts", StringComparison.Ordinal)) return null;
        if (!long.TryParse(path.AsSpan(4, path.Length - 7), NumberStyles.None, CultureInfo.InvariantCulture, out var sequence)) return null;
        lock (_lock) return _segments.FirstOrDefault(s => s.Sequence == sequence)?.Data;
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
        var reader = new HttpHeaderReader(stream);
        try
        {
            // Players reuse connections, so keep answering requests until the client hangs up.
            while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false) is { } request)
            {
                var path = request.Path.Split('?')[0];
                byte[]? body = null;
                string? contentType = null;
                if (request.Method == "OPTIONS")
                {
                    body = [];
                }
                else if (path == PlaylistPath)
                {
                    body = Encoding.UTF8.GetBytes(BuildPlaylist());
                    contentType = "application/vnd.apple.mpegurl";
                }
                else if (FindSegment(path) is { } segment)
                {
                    body = segment;
                    contentType = "video/mp2t";
                }

                var head = new StringBuilder()
                    .Append(body is null ? "HTTP/1.1 404 Not Found\r\n" : request.Method == "OPTIONS" ? "HTTP/1.1 204 No Content\r\n" : "HTTP/1.1 200 OK\r\n")
                    // The Cast receiver page fetches the playlist and segments with XHR from another origin.
                    .Append("Access-Control-Allow-Origin: *\r\nAccess-Control-Allow-Headers: *\r\nAccess-Control-Allow-Methods: GET, HEAD, OPTIONS\r\n")
                    .Append("Cache-Control: no-cache\r\n")
                    .Append(CultureInfo.InvariantCulture, $"Content-Length: {body?.Length ?? 0}\r\n");
                if (contentType is not null) head.Append(CultureInfo.InvariantCulture, $"Content-Type: {contentType}\r\n");
                head.Append("\r\n");

                await stream.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), cancellationToken).ConfigureAwait(false);
                if (body is { Length: > 0 } && request.Method == "GET") await stream.WriteAsync(body, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException) { }
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        _listener.Stop();
        if (_acceptLoop is not null) await _acceptLoop.ConfigureAwait(false);
        _cts.Dispose();
    }

    private sealed record Segment(long Sequence, byte[] Data, TimeSpan Duration);
}
