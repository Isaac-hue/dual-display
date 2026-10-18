using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Pipeline;

/// <summary>
/// Emits an empty packet per frame, so the capture-to-sink plumbing can be tested without ffmpeg.
/// </summary>
public sealed class PlaceholderEncoder : IVideoEncoder
{
    private volatile bool _keyFrameRequested = true;

    public event Action<EncodedPacket>? PacketReady;

    public void Submit(CapturedFrame frame)
    {
        var isKey = _keyFrameRequested;
        _keyFrameRequested = false;
        PacketReady?.Invoke(new EncodedPacket(ReadOnlyMemory<byte>.Empty, frame.Timestamp, isKey));
    }

    public void RequestKeyFrame() => _keyFrameRequested = true;

    public void Dispose() { }
}

/// <summary>Sink that only counts packets. Used for receivers whose protocol isn't implemented yet, and in tests.</summary>
public sealed class CountingSink(Receiver receiver) : IReceiverSink
{
    private long _packets;

    public Receiver Receiver { get; } = receiver;

    public long Packets => Interlocked.Read(ref _packets);

    public Task ConnectAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _packets);
        return ValueTask.CompletedTask;
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
