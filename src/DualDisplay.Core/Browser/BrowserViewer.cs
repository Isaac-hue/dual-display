using System.Net;
using System.Text;
using System.Threading.Channels;
using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Browser;

/// <summary>One browser that has the viewer page open and is connected over a WebSocket.</summary>
public sealed class BrowserViewer
{
    private const int QueueFrames = 60;

    private readonly Channel<byte[]> _outgoing = Channel.CreateBounded<byte[]>(
        new BoundedChannelOptions(QueueFrames) { SingleReader = true, FullMode = BoundedChannelFullMode.Wait });
    private readonly CancellationTokenSource _closed = new();

    internal BrowserViewer(Receiver receiver) => Receiver = receiver;

    public Receiver Receiver { get; }

    public bool IsConnected => !_closed.IsCancellationRequested;

    /// <summary>Queues a video frame. Returns false if the browser has fallen behind and the frame was dropped.</summary>
    internal bool TrySendBinary(ReadOnlySpan<byte> payload) =>
        _outgoing.Writer.TryWrite(WebSocketFrames.Frame(WebSocketFrames.OpBinary, payload));

    /// <summary>Queues a control message, waiting for room rather than dropping it.</summary>
    internal async ValueTask SendTextAsync(string json, CancellationToken cancellationToken)
    {
        try
        {
            await _outgoing.Writer.WriteAsync(WebSocketFrames.Frame(WebSocketFrames.OpText, Encoding.UTF8.GetBytes(json)), cancellationToken).ConfigureAwait(false);
        }
        catch (ChannelClosedException)
        {
            throw new IOException($"{Receiver.Name} closed the viewer page.");
        }
    }

    /// <summary>Answers the browser's close frame and lets queued frames drain before the socket closes.</summary>
    internal void CloseGracefully()
    {
        _outgoing.Writer.TryWrite(WebSocketFrames.Frame(WebSocketFrames.OpClose, []));
        _outgoing.Writer.TryComplete();
    }

    internal void Pong(byte[] payload) => _outgoing.Writer.TryWrite(WebSocketFrames.Frame(WebSocketFrames.OpPong, payload));

    /// <summary>Writes queued frames to the socket until the browser disconnects.</summary>
    internal async Task WriteLoopAsync(Stream stream)
    {
        try
        {
            await foreach (var frame in _outgoing.Reader.ReadAllAsync(_closed.Token).ConfigureAwait(false))
                await stream.WriteAsync(frame, _closed.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        finally
        {
            Close();
        }
    }

    internal void Close()
    {
        _outgoing.Writer.TryComplete();
        _closed.Cancel();
    }

    internal static Receiver CreateReceiver(IPAddress address, int port, string? userAgent, string? knownName)
    {
        var (device, browser) = DescribeUserAgent(userAgent ?? "");
        var name = knownName ?? (browser is null ? device : $"{device} ({browser})");
        return new Receiver($"browser:{Guid.NewGuid():N}", name, ReceiverProtocol.Browser, address, port, Model: browser);
    }

    internal static (string Device, string? Browser) DescribeUserAgent(string ua)
    {
        string device =
            ua.Contains("Tizen", StringComparison.OrdinalIgnoreCase) || ua.Contains("Web0S", StringComparison.OrdinalIgnoreCase) ||
            ua.Contains("SmartTV", StringComparison.OrdinalIgnoreCase) || ua.Contains("SMART-TV", StringComparison.OrdinalIgnoreCase) ? "Smart TV" :
            ua.Contains("iPhone", StringComparison.Ordinal) ? "iPhone" :
            ua.Contains("iPad", StringComparison.Ordinal) ? "iPad" :
            ua.Contains("Android", StringComparison.Ordinal) ? "Android device" :
            ua.Contains("Macintosh", StringComparison.Ordinal) ? "Mac" :
            ua.Contains("Windows", StringComparison.Ordinal) ? "Windows PC" :
            ua.Contains("CrOS", StringComparison.Ordinal) ? "Chromebook" :
            ua.Contains("Linux", StringComparison.Ordinal) ? "Linux PC" : "Web browser";

        string? browser =
            ua.Contains("Edg/", StringComparison.Ordinal) ? "Edge" :
            ua.Contains("Firefox/", StringComparison.Ordinal) ? "Firefox" :
            ua.Contains("Chrome/", StringComparison.Ordinal) ? "Chrome" :
            ua.Contains("Safari/", StringComparison.Ordinal) ? "Safari" : null;

        return (device, browser);
    }
}
