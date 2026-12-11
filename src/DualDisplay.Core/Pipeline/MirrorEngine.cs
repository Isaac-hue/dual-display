using System.Threading.Channels;

namespace DualDisplay.Core.Pipeline;

/// <summary>
/// Captures once, encodes once, and fans the packets out to every connected receiver.
/// Receivers can join and leave at any time: capture and encoding start with the first receiver
/// and stop after the last one leaves. Each receiver drains its own queue, so a slow one can't stall the others.
/// When <see cref="AudioEnabled"/> is set and audio factories were supplied, the PC's system audio is captured and
/// encoded alongside the video and fanned out to the receivers that can carry a soundtrack.
/// </summary>
public sealed class MirrorEngine : IAsyncDisposable
{
    private const int QueueCapacity = 30;

    private readonly Func<IScreenCapture> _captureFactory;
    private readonly Func<IVideoEncoder> _encoderFactory;
    private readonly Func<IAudioCapture>? _audioCaptureFactory;
    private readonly Func<IAudioEncoder>? _audioEncoderFactory;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly object _queuesLock = new();
    private List<SinkQueue> _queues = [];
    private IScreenCapture? _capture;
    private IVideoEncoder? _encoder;
    private IAudioCapture? _audioCapture;
    private IAudioEncoder? _audioEncoder;
    private long _framesCaptured;

    private volatile OutputMode _output = OutputMode.Live;
    private readonly object _frameLock = new();
    private CapturedFrame _lastLive;
    private byte[]? _held;            // a copy of the last live frame, held while frozen
    private int _heldWidth, _heldHeight;
    private volatile StaticImage? _static; // the black/logo image shown in Black mode
    private byte[] _silence = [];

    public MirrorEngine(Func<IScreenCapture> captureFactory, Func<IVideoEncoder> encoderFactory,
        Func<IAudioCapture>? audioCaptureFactory = null, Func<IAudioEncoder>? audioEncoderFactory = null)
    {
        _captureFactory = captureFactory;
        _encoderFactory = encoderFactory;
        _audioCaptureFactory = audioCaptureFactory;
        _audioEncoderFactory = audioEncoderFactory;
    }

    public long FramesCaptured => Interlocked.Read(ref _framesCaptured);

    public bool IsRunning => _capture is not null;

    /// <summary>
    /// Whether to also capture and send the PC's system audio. Read when the pipeline (re)starts, so change it
    /// and call <see cref="RestartAsync"/> to apply it while mirroring. Has no effect without audio factories.
    /// </summary>
    public bool AudioEnabled { get; set; }

    /// <summary>
    /// What the receivers are shown: the live screen, a frozen copy of the last frame (so the operator can work
    /// on the PC without it appearing on the TVs), or a static black/logo screen. The capture keeps running and
    /// the stream keeps flowing in every mode, so switching is instant and no receiver has to reconnect.
    /// Encoded silence replaces live sound outside <see cref="OutputMode.Live"/> so receiver audio buffers never stall.
    /// </summary>
    public OutputMode Output => _output;

    /// <summary>Shows the live screen again.</summary>
    public void GoLive() => _output = OutputMode.Live;

    /// <summary>Holds the last frame on every receiver (also used for pause). If none was seen yet, the next live frame is captured for it.</summary>
    public void Freeze()
    {
        lock (_frameLock)
        {
            if (!_lastLive.Pixels.IsEmpty) HoldFrameLocked(_lastLive);
            _output = OutputMode.Frozen;
        }
    }

    /// <summary>Shows a fixed image (a solid colour, optionally with a logo) on every receiver, sized to the capture.</summary>
    public void ShowStatic(byte[] bgra, int width, int height)
    {
        _static = new StaticImage(bgra, width, height);
        _output = OutputMode.Black;
    }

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
    /// Rebuilds capture and the encoders from the factories while receivers stay connected, so a changed
    /// screen, quality or audio setting takes effect live. Each receiver resumes at the first keyframe of the new encoder.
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
                foreach (var queue in _queues)
                {
                    queue.WaitingForKeyFrame = true;
                    queue.Sink.OnStreamReset(); // the new encoder's timestamps start at zero again
                }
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

        if (AudioEnabled && _audioCaptureFactory is not null && _audioEncoderFactory is not null)
        {
            _audioEncoder = _audioEncoderFactory();
            _audioEncoder.PacketReady += OnAudioPacket;
            _audioCapture = _audioCaptureFactory();
            _audioCapture.FrameArrived += OnAudioFrame;
            _audioCapture.Start();
        }
    }

    private void StopPipeline()
    {
        if (_audioCapture is not null)
        {
            _audioCapture.FrameArrived -= OnAudioFrame;
            _audioCapture.Dispose();
            _audioCapture = null;
        }
        if (_audioEncoder is not null)
        {
            _audioEncoder.PacketReady -= OnAudioPacket;
            _audioEncoder.Dispose();
            _audioEncoder = null;
        }
        if (_capture is not null)
        {
            _capture.FrameArrived -= OnFrame;
            _capture.Dispose();
            _capture = null;
        }
        if (_encoder is not null)
        {
            _encoder.PacketReady -= OnPacket;
            _encoder.Dispose();
            _encoder = null;
        }
        lock (_frameLock) _lastLive = default;
    }

    private void OnFrame(CapturedFrame frame)
    {
        Interlocked.Increment(ref _framesCaptured);
        var shown = EffectiveFrame(frame);
        FrameCaptured?.Invoke(shown);
        _encoder?.Submit(shown);
    }

    /// <summary>
    /// Maps the captured frame to what receivers should see for the current <see cref="Output"/> mode. The result
    /// always matches the capture's resolution (so the encoder, which is locked to it, accepts it); if a held or
    /// static image doesn't match yet, the live frame is shown until it does.
    /// </summary>
    private CapturedFrame EffectiveFrame(CapturedFrame live)
    {
        lock (_frameLock)
        {
            switch (_output)
            {
                case OutputMode.Frozen:
                    if (_held is not null && _heldWidth == live.Width && _heldHeight == live.Height)
                        return new CapturedFrame(_heldWidth, _heldHeight, live.Timestamp, 0, _held);
                    HoldFrameLocked(live); // froze before a frame was held, or resolution changed: grab this one
                    return live;
                case OutputMode.Black when _static is { } image && image.Width == live.Width && image.Height == live.Height:
                    _lastLive = live;
                    return new CapturedFrame(image.Width, image.Height, live.Timestamp, 0, image.Pixels);
                case OutputMode.Black:
                    _lastLive = live;
                    return live; // no matching static image yet (e.g. resolution changed): stay live until one is set
                default:
                    _lastLive = live;
                    return live;
            }
        }
    }

    /// <summary>Snapshots a frame once when entering <see cref="OutputMode.Frozen"/>, avoiding a full-frame copy on every live tick.</summary>
    private void HoldFrameLocked(CapturedFrame live)
    {
        if (live.Pixels.IsEmpty) return;
        if (_held is null || _held.Length != live.Pixels.Length)
        {
            _held = new byte[live.Pixels.Length];
        }
        live.Pixels.Span.CopyTo(_held);
        _heldWidth = live.Width;
        _heldHeight = live.Height;
    }

    private void OnAudioFrame(AudioFrame frame)
    {
        var encoder = _audioEncoder;
        if (encoder is null || frame.Pcm.IsEmpty) return;

        if (_output != OutputMode.Live)
        {
            // Keep feeding silent PCM while frozen or black so the audio timeline and browser MediaSource buffers
            // continue smoothly instead of stalling until GoLive.
            var silence = _silence;
            if (silence.Length < frame.Pcm.Length)
            {
                silence = new byte[frame.Pcm.Length];
                _silence = silence;
            }
            encoder.Submit(new AudioFrame(silence.AsMemory(0, frame.Pcm.Length), frame.SampleRate, frame.Channels));
            return;
        }

        encoder.Submit(frame);
    }

    private void OnPacket(EncodedPacket packet)
    {
        List<SinkQueue> queues;
        lock (_queuesLock) queues = _queues;

        var unit = new StreamUnit(packet, null);
        foreach (var queue in queues)
        {
            // A receiver that joined late or dropped data can only resume decoding at a keyframe.
            if (queue.WaitingForKeyFrame)
            {
                if (!packet.IsKeyFrame) continue;
                queue.WaitingForKeyFrame = false;
            }

            if (!queue.Channel.Writer.TryWrite(unit))
            {
                queue.MarkDropped();
                queue.WaitingForKeyFrame = true;
                _encoder?.RequestKeyFrame();
            }
        }
    }

    private void OnAudioPacket(EncodedAudio audio)
    {
        List<SinkQueue> queues;
        lock (_queuesLock) queues = _queues;

        var unit = new StreamUnit(null, audio);
        foreach (var queue in queues)
        {
            // Audio only starts once the receiver has synced on a video keyframe, and a dropped audio frame just
            // goes missing: unlike video, the next one decodes on its own, so there's no keyframe to ask for.
            if (queue.WaitingForKeyFrame) continue;
            if (!queue.Channel.Writer.TryWrite(unit)) queue.MarkDropped();
        }
    }

    private async Task PumpAsync(SinkQueue queue)
    {
        try
        {
            await foreach (var unit in queue.Channel.Reader.ReadAllAsync(queue.Cancellation).ConfigureAwait(false))
            {
                if (unit.Video is { } video)
                {
                    await queue.Sink.SendAsync(video, queue.Cancellation).ConfigureAwait(false);
                    queue.MarkSent();
                }
                else if (unit.Audio is { } audio && queue.Sink is IAudioReceiverSink audioSink)
                {
                    await audioSink.SendAudioAsync(audio, queue.Cancellation).ConfigureAwait(false);
                }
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

    /// <summary>One item in a receiver's queue: either a video packet or an audio frame.</summary>
    private readonly record struct StreamUnit(EncodedPacket? Video, EncodedAudio? Audio);

    /// <summary>A fixed BGRA image shown on the receivers in <see cref="OutputMode.Black"/>.</summary>
    private sealed record StaticImage(byte[] Pixels, int Width, int Height);

    private sealed class SinkQueue(IReceiverSink sink)
    {
        private readonly CancellationTokenSource _cts = new();
        private long _sent, _dropped;

        public IReceiverSink Sink { get; } = sink;

        public Channel<StreamUnit> Channel { get; } = System.Threading.Channels.Channel.CreateBounded<StreamUnit>(
            new BoundedChannelOptions(QueueCapacity) { SingleReader = true, SingleWriter = false, FullMode = BoundedChannelFullMode.Wait });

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

/// <summary>What the receivers are shown: the live screen, a frozen last frame, or a static black/logo image.</summary>
public enum OutputMode { Live, Frozen, Black }
