using DualDisplay.Core.Receivers;

namespace DualDisplay.Core.Pipeline;

/// <summary>Captures the desktop. Implemented in DualDisplay.Capture (Windows only).</summary>
public interface IScreenCapture : IDisposable
{
    /// <summary>Raised on the capture thread. The frame's texture is only valid during the callback.</summary>
    event Action<CapturedFrame>? FrameArrived;

    void Start();
    void Stop();
}

/// <summary>Encodes frames once so every receiver gets the same stream.</summary>
public interface IVideoEncoder : IDisposable
{
    /// <summary>Returns zero or more packets for the frame (hardware encoders may lag a frame or two).</summary>
    IReadOnlyList<EncodedPacket> Encode(CapturedFrame frame);

    /// <summary>Makes the next packet a keyframe, e.g. when a receiver joins or drops data.</summary>
    void RequestKeyFrame();
}

/// <summary>Sends the shared stream to one receiver in that receiver's protocol (DLNA, Cast, AirPlay...).</summary>
public interface IReceiverSink : IAsyncDisposable
{
    Receiver Receiver { get; }

    Task ConnectAsync(CancellationToken cancellationToken);

    ValueTask SendAsync(EncodedPacket packet, CancellationToken cancellationToken);
}
