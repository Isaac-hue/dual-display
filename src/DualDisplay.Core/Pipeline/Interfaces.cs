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

/// <summary>Sends the shared stream to one receiver in that receiver's protocol (DLNA, Cast, AirPlay...).</summary>
public interface IReceiverSink : IAsyncDisposable
{
    Receiver Receiver { get; }

    Task ConnectAsync(CancellationToken cancellationToken);

    ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken);
}
