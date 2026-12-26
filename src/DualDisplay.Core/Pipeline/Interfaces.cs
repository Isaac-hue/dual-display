using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Pipeline;

/// <summary>Captures the desktop. Implemented in DualDisplay.Capture (Windows only).</summary>
public interface IScreenCapture : IDisposable
{
    /// <summary>Raised on the capture thread at a steady frame rate. Frame buffers are only valid during the callback.</summary>
    event Action<CapturedFrame>? FrameArrived;

    void Start();
    void Stop();
}

/// <summary>Encodes frames once so every receiver gets the same stream.</summary>
public interface IVideoEncoder : IDisposable
{
    /// <summary>Raised for each encoded access unit. May be raised on a background thread.</summary>
    event Action<EncodedPacket>? PacketReady;

    /// <summary>Queues a frame. May block briefly if the encoder is behind.</summary>
    void Submit(CapturedFrame frame);

    /// <summary>Makes the next packet a keyframe, e.g. when a receiver joins or drops data. Encoders may treat this as a hint.</summary>
    void RequestKeyFrame();
}

/// <summary>Captures the PC's system audio (what's playing out of the speakers). Implemented in DualDisplay.Capture (Windows only).</summary>
public interface IAudioCapture : IDisposable
{
    /// <summary>Raised with a block of interleaved little-endian 16-bit PCM. May be raised on a background thread.</summary>
    event Action<AudioFrame>? FrameArrived;

    void Start();
    void Stop();
}

/// <summary>Encodes PCM audio to AAC once so every receiver gets the same track.</summary>
public interface IAudioEncoder : IDisposable
{
    /// <summary>Raised for each encoded audio frame (ADTS AAC). May be raised on a background thread.</summary>
    event Action<EncodedAudio>? PacketReady;

    /// <summary>Queues a block of PCM audio.</summary>
    void Submit(AudioFrame frame);
}

/// <summary>Sends the shared stream to one receiver in that receiver's protocol (DLNA, Cast, AirPlay...).</summary>
public interface IReceiverSink : IAsyncDisposable
{
    Receiver Receiver { get; }

    Task ConnectAsync(CancellationToken cancellationToken);

    ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken);

    /// <summary>
    /// Called when the pipeline restarts (a quality, screen or audio change) so timestamps begin again at zero.
    /// Sinks that track a stream start should reset it here; the default is to do nothing.
    /// </summary>
    void OnStreamReset() { }
}

/// <summary>
/// A receiver that can also carry an audio track alongside the video (DLNA, Cast). The engine only forwards
/// audio to sinks that implement this, and only once they have started on a video keyframe.
/// </summary>
public interface IAudioReceiverSink
{
    ValueTask SendAudioAsync(EncodedAudio audio, CancellationToken cancellationToken);
}

/// <summary>Live transport health classification for a connected receiver.</summary>
public enum StreamHealthLevel { Good, Degraded, Poor }

/// <summary>Recent window of transport health metrics reported by a streaming sink.</summary>
public readonly record struct StreamHealthSnapshot(
    StreamHealthLevel Level,
    string? Summary,
    long VideoFramesSent,
    long PacketsRetransmitted,
    long VideoFramesDroppedBackpressure,
    long InFlightFrames);

/// <summary>Optional interface implemented by sinks that can report live link/delivery health.</summary>
public interface IStreamHealthSource
{
    StreamHealthSnapshot SampleHealth();
}
