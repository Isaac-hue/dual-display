namespace DualDisplay.Core.Pipeline;

/// <summary>One captured desktop frame. <see cref="NativeTexture"/> is an ID3D11Texture2D* that stays on the GPU.</summary>
public readonly record struct CapturedFrame(int Width, int Height, TimeSpan Timestamp, nint NativeTexture);

/// <summary>One encoded H.264 access unit, shared by every receiver.</summary>
public sealed record EncodedPacket(ReadOnlyMemory<byte> Data, TimeSpan Timestamp, bool IsKeyFrame);
