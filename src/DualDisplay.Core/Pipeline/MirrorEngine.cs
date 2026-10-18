using System.Threading.Channels;

namespace DualDisplay.Core.Pipeline;

/// <summary>
/// Captures once, encodes once, and fans the packets out to every connected receiver.
/// Receivers can join and leave at any time: capture and encoding start with the first receiver
/// and stop after the last one leaves. Each receiver drains its own queue, so a slow one can't stall the others.
/// </summary>
public sealed class MirrorEngine : IAsyncDisposable
{
    private const int QueueCapacity = 30;

    private readonly Func<IScreenCapture> _captureFactory;
    private readonly Func<IVideoEncoder> _encoderFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _queuesLock = new();
    private List<SinkQueue> _queues = [];
    private IScreenCapture? _capture;
    private IVideoEncoder? _encoder;
    private long _framesCaptured;

    public MirrorEngine(Func<IScreenCapture> captureFactory, Func<IVideoEncoder> encoderFactory)
    {
        _captureFactory = captureFactory;
        _encoderFactory = encoderFactory;
    }

    public long FramesCaptured => Interlocked.Read(ref _framesCaptured);

    public bool IsRunning => _capture is not null;

    public IReadOnlyList<IReceiverSink> Sinks { get { lock (_queuesLock) return _queues.Select(q => q.Sink).ToList(); } }

    public IReadOnlyList<SinkStats> Stats { get { lock (_queuesLock) return _queues.Select(q => new SinkStats(q.Sink.Receiver.Name, q.Sent, q.Dropped)).ToList(); } }

    /// <summary>Raised for every captured frame, on the capture thread. Used for the preview.</summary>
    public event Action<CapturedFrame>? FrameCaptured;

    /// <summary>Raised when a receiver fails; it is removed and the others keep going.</summary>
    public event Action<IReceiverSink, Exception>? SinkFailed;

    /// <summary>Connects the receiver and starts streaming to it, starting capture if it is the first one.</summary>
    public async Task AddAsync(IReceiverSink sink, CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await sink.ConnectAsync(cancellationToken).ConfigureAwait(false);

            var queue = new SinkQueue(sink);
            queue.Pump = Task.Run(() => PumpAsync(queue));
            lock (_queuesLock) _queues = [.. _queues, queue];

            if (_capture is null) StartPipeline();
            else _encoder!.RequestKeyFrame();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Rebuilds capture and the encoder from the factories while receivers stay connected, so a changed
    /// screen or quality takes effect live. Each receiver resumes at the first keyframe of the new encoder.
    /// Does nothing when not running.
    /// </summary>
    public async Task RestartAsync(CancellationToken cancellationToken = default)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_capture is null) return;
            StopPipeline();
            lock (_queuesLock)
                foreach (var queue in _queues) queue.WaitingForKeyFrame = true;
            StartPipeline();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Stops streaming to the receiver, and stops capture if no receivers remain.</summary>
    public async Task RemoveAsync(IReceiverSink sink)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await RemoveCoreAsync(sink).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    private async Task RemoveCoreAsync(IReceiverSink sink)
    {
        SinkQueue? queue;
        lock (_queuesLock)
        {
            queue = _queues.FirstOrDefault(q => q.Sink == sink);
            if (queue is null) return;
            _queues = _queues.Where(q => q != queue).ToList();
        }

        queue.Stop();
        await queue.Pump!.ConfigureAwait(false);
        await sink.DisposeAsync().ConfigureAwait(false);

        bool empty;
        lock (_queuesLock) empty = _queues.Count == 0;
        if (empty) StopPipeline();
    }

    private void StartPipeline()
    {
        _encoder = _encoderFactory();
        _encoder.PacketReady += OnPacket;
        _encoder.RequestKeyFrame();
        _capture = _captureFactory();
        _capture.FrameArrived += OnFrame;
        _capture.Start();
    }

    private void StopPipeline()
    {
        if (_capture is not null)
        {
            _capture.FrameArrived -= OnFrame;
            _capture.Dispose();
            _capture = null;
        }
        if (_encoder is not null)
        {
            _encoder.Dispose();
            _encoder.PacketReady -= OnPacket;
            _encoder = null;
        }
    }

    private void OnFrame(CapturedFrame frame)
    {
        Interlocked.Increment(ref _framesCaptured);
        FrameCaptured?.Invoke(frame);
        _encoder?.Submit(frame);
    }

    private void OnPacket(EncodedPacket packet)
    {
        List<SinkQueue> queues;
        lock (_queuesLock) queues = _queues;

        foreach (var queue in queues)
        {
            // A receiver that joined late or dropped data can only resume decoding at a keyframe.
            if (queue.WaitingForKeyFrame)
            {
                if (!packet.IsKeyFrame) continue;
                queue.WaitingForKeyFrame = false;
            }

            if (!queue.Channel.Writer.TryWrite(packet))
            {
                queue.MarkDropped();
                queue.WaitingForKeyFrame = true;
                _encoder?.RequestKeyFrame();
            }
        }
    }

    private async Task PumpAsync(SinkQueue queue)
    {
        try
        {
            await foreach (var packet in queue.Channel.Reader.ReadAllAsync(queue.Cancellation).ConfigureAwait(false))
            {
                await queue.Sink.SendAsync(packet, queue.Cancellation).ConfigureAwait(false);
                queue.MarkSent();
            }
        }
        catch (OperationCanceledException) when (queue.Cancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            SinkFailed?.Invoke(queue.Sink, ex);
            _ = Task.Run(() => RemoveAsync(queue.Sink));
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            foreach (var sink in Sinks) await RemoveCoreAsync(sink).ConfigureAwait(false);
            StopPipeline();
        }
        finally
        {
            _gate.Release();
        }
    }

    private sealed class SinkQueue(IReceiverSink sink)
    {
        private readonly CancellationTokenSource _cts = new();
        private long _sent, _dropped;

        public IReceiverSink Sink { get; } = sink;

        public Channel<EncodedPacket> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<EncodedPacket>(
            new BoundedChannelOptions(QueueCapacity) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });

        public Task? Pump { get; set; }
        public volatile bool WaitingForKeyFrame = true;
        public CancellationToken Cancellation => _cts.Token;
        public long Sent => Interlocked.Read(ref _sent);
        public long Dropped => Interlocked.Read(ref _dropped);
        public void MarkSent() => Interlocked.Increment(ref _sent);
        public void MarkDropped() => Interlocked.Increment(ref _dropped);

        public void Stop()
        {
            Channel.Writer.TryComplete();
            _cts.Cancel();
        }
    }
}

public readonly record struct SinkStats(string ReceiverName, long PacketsSent, long PacketsDropped);
