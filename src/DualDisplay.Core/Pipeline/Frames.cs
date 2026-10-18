namespace DualDisplay.Core.Pipeline;

/// <summary>One captured desktop frame.</summary>
/// <param name="NativeTexture">ID3D11Texture2D* on the GPU, or 0 when not available. Only valid during the callback.</param>
/// <param name="Pixels">Tightly packed BGRA copy of the frame (stride = Width * 4), for CPU-side encoders.</param>
public readonly record struct CapturedFrame(int Width, int Height, TimeSpan Timestamp, nint NativeTexture, ReadOnlyMemory<byte> Pixels);

/// <summary>One encoded H.264 access unit in Annex B format, shared by every receiver.</summary>
/// <param name="Width">Picture width, or 0 if the encoder doesn't report it.</param>
public sealed record EncodedPacket(ReadOnlyMemory<byte> Data, TimeSpan Timestamp, bool IsKeyFrame, int Width = 0, int Height = 0);
