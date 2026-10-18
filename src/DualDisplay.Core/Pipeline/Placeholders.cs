using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Pipeline;

/// <summary>
/// Stand-in until the hardware H.264 encoder lands: emits an empty packet per frame
/// so the capture-to-sink plumbing can be exercised end to end.
/// </summary>
public sealed class PlaceholderEncoder : IVideoEncoder
{
    private volatile bool _keyFrameRequested = true;

    public IReadOnlyList<EncodedPacket> Encode(CapturedFrame frame)
    {
        var isKey = _keyFrameRequested;
        _keyFrameRequested = false;
        return [new EncodedPacket(ReadOnlyMemory<byte>.Empty, frame.Timestamp, isKey)];
    }

    public void RequestKeyFrame() => _keyFrameRequested = true;

    public void Dispose() { }
}

/// <summary>Stand-in sink that only counts packets. Replace per protocol (DlnaSink, CastSink...).</summary>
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
