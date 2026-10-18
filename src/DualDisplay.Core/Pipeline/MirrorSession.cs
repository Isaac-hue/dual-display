using System.Threading.Channels;

namespace DualDisplay.Core.Pipeline;

/// <summary>
/// Captures once, encodes once, and fans the packets out to every sink.
/// Each sink drains its own queue, so a slow TV cannot stall the other one.
/// </summary>
public sealed class MirrorSession : IAsyncDisposable
{
    private const int QueueCapacity = 30;

    private readonly IScreenCapture _capture;
    private readonly IVideoEncoder _encoder;
    private readonly IReadOnlyList<SinkQueue> _queues;
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _pumps = [];
    private long _framesCaptured;

    public MirrorSession(IScreenCapture capture, IVideoEncoder encoder, IEnumerable<IReceiverSink> sinks)
    {
        _capture = capture;
        _encoder = encoder;
        _queues = sinks.Select(s => new SinkQueue(s)).ToList();
        if (_queues.Count == 0) throw new ArgumentException("At least one receiver is required.", nameof(sinks));
    }

    public long FramesCaptured => Interlocked.Read(ref _framesCaptured);

    public IReadOnlyList<SinkStats> Stats => _queues.Select(q => new SinkStats(q.Sink.Receiver.Name, q.Sent, q.Dropped)).ToList();

    /// <summary>Raised when a sink fails; the session keeps serving the others.</summary>
    public event Action<IReceiverSink, Exception>? SinkFailed;

    public async Task StartAsync(CancellationToken cancellationToken = default)
    {
        await Task.WhenAll(_queues.Select(q => q.Sink.ConnectAsync(cancellationToken))).ConfigureAwait(false);

        foreach (var queue in _queues)
            _pumps.Add(Task.Run(() => PumpAsync(queue, _cts.Token)));

        _encoder.PacketReady += OnPacket;
        _encoder.RequestKeyFrame();
        _capture.FrameArrived += OnFrame;
        _capture.Start();
    }

    private void OnFrame(CapturedFrame frame)
    {
        Interlocked.Increment(ref _framesCaptured);
        _encoder.Submit(frame);
    }

    private void OnPacket(EncodedPacket packet)
    {
        foreach (var queue in _queues)
        {
            if (!queue.Channel.Writer.TryWrite(packet))
            {
                // That TV fell behind. Dropping breaks its decoder until the next keyframe, so ask for one.
                queue.MarkDropped();
                _encoder.RequestKeyFrame();
            }
        }
    }

    private async Task PumpAsync(SinkQueue queue, CancellationToken cancellationToken)
    {
        try
        {
            await foreach (var packet in queue.Channel.Reader.ReadAllAsync(cancellationToken).ConfigureAwait(false))
            {
                await queue.Sink.SendAsync(packet, cancellationToken).ConfigureAwait(false);
                queue.MarkSent();
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            queue.Channel.Writer.TryComplete(ex);
            SinkFailed?.Invoke(queue.Sink, ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _capture.FrameArrived -= OnFrame;
        _capture.Stop();
        _encoder.PacketReady -= OnPacket;
        _encoder.Dispose();
        foreach (var queue in _queues) queue.Channel.Writer.TryComplete();
        _cts.Cancel();
        await Task.WhenAll(_pumps).ConfigureAwait(false);
        foreach (var queue in _queues) await queue.Sink.DisposeAsync().ConfigureAwait(false);
        _cts.Dispose();
    }

    private sealed class SinkQueue(IReceiverSink sink)
    {
        private long _sent, _dropped;

        public IReceiverSink Sink { get; } = sink;

        public Channel<EncodedPacket> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<EncodedPacket>(
            new BoundedChannelOptions(QueueCapacity) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });

        public long Sent => Interlocked.Read(ref _sent);
        public long Dropped => Interlocked.Read(ref _dropped);
        public void MarkSent() => Interlocked.Increment(ref _sent);
        public void MarkDropped() => Interlocked.Increment(ref _dropped);
    }
}

public readonly record struct SinkStats(string ReceiverName, long PacketsSent, long PacketsDropped);
