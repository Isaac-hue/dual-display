using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DualDisplay.Core.Cast;

/// <summary>
/// Per-frame AES-128-CTR encryption/decryption for Google Cast Streaming (mirrors Chromium/OpenScreen's
/// <c>FrameCrypto</c>). Each stream negotiates a random 16-byte key and 16-byte IV mask in the Cast
/// <c>OFFER</c>; every frame derives its initial 128-bit counter block by writing the big-endian 32-bit
/// <c>frameId</c> into bytes 8..11 of a zero block and XORing all 16 bytes with the IV mask.
/// </summary>
internal sealed class CastFrameCrypto : IDisposable
{
    public const int KeySizeBytes = 16;
    private const int BlockSize = 16;
    private const int BatchBlocks = 16; // 256 bytes per ECB batch, zero heap allocations

    private readonly Aes _aes;
    private readonly byte[] _ivMask;

    public CastFrameCrypto(ReadOnlySpan<byte> aesKey, ReadOnlySpan<byte> aesIvMask)
    {
        if (aesKey.Length != KeySizeBytes)
            throw new ArgumentException($"Cast AES key must be {KeySizeBytes} bytes.", nameof(aesKey));
        if (aesIvMask.Length != KeySizeBytes)
            throw new ArgumentException($"Cast AES IV mask must be {KeySizeBytes} bytes.", nameof(aesIvMask));

        _aes = Aes.Create();
        _aes.KeySize = 128;
        _aes.Key = aesKey.ToArray();
        _ivMask = aesIvMask.ToArray();
    }

    /// <summary>Creates a fresh 16-byte cryptographically random key or IV mask.</summary>
    public static byte[] GenerateRandomBytes16() => RandomNumberGenerator.GetBytes(KeySizeBytes);

    /// <summary>Formats a 16-byte key or IV mask as 32 lowercase hex digits for Cast <c>OFFER</c> JSON.</summary>
    public static string ToLowerHex(ReadOnlySpan<byte> bytes) => Convert.ToHexString(bytes).ToLowerInvariant();

    /// <summary>
    /// Encrypts or decrypts <paramref name="input"/> for <paramref name="frameId"/> using AES-128-CTR
    /// (CTR mode is symmetric).
    /// </summary>
    public byte[] Transform(uint frameId, ReadOnlySpan<byte> input)
    {
        var output = new byte[input.Length];
        Transform(frameId, input, output);
        return output;
    }

    /// <summary>
    /// Encrypts or decrypts <paramref name="input"/> into <paramref name="output"/> for <paramref name="frameId"/>.
    /// </summary>
    public void Transform(uint frameId, ReadOnlySpan<byte> input, Span<byte> output)
    {
        if (output.Length < input.Length)
            throw new ArgumentException("Output buffer is smaller than input.", nameof(output));
        if (input.IsEmpty) return;

        // OpenScreen FrameCrypto::Crypt: 16-byte zero block, BE32(frameId) at offset 8..11, XOR with ivMask.
        Span<byte> counter = stackalloc byte[BlockSize];
        counter.Clear();
        BinaryPrimitives.WriteUInt32BigEndian(counter.Slice(8, 4), frameId);
        for (var i = 0; i < BlockSize; i++) counter[i] ^= _ivMask[i];

        Span<byte> counterBatch = stackalloc byte[BlockSize * BatchBlocks];
        Span<byte> keystreamBatch = stackalloc byte[BlockSize * BatchBlocks];

        var offset = 0;
        while (offset < input.Length)
        {
            var remaining = input.Length - offset;
            var blocksNeeded = Math.Min(BatchBlocks, (remaining + BlockSize - 1) / BlockSize);
            var batchBytes = blocksNeeded * BlockSize;

            for (var b = 0; b < blocksNeeded; b++)
            {
                counter.CopyTo(counterBatch.Slice(b * BlockSize, BlockSize));
                IncrementBigEndian128(counter);
            }

            _aes.EncryptEcb(counterBatch[..batchBytes], keystreamBatch[..batchBytes], PaddingMode.None);

            var toXor = Math.Min(remaining, batchBytes);
            for (var i = 0; i < toXor; i++)
                output[offset + i] = (byte)(input[offset + i] ^ keystreamBatch[i]);

            offset += toXor;
        }
    }

    /// <summary>Increments a 128-bit big-endian counter in place (matches OpenSSL AES_ctr128_encrypt).</summary>
    private static void IncrementBigEndian128(Span<byte> counter)
    {
        for (var i = BlockSize - 1; i >= 0; i--)
        {
            if (++counter[i] != 0) break;
        }
    }

    public void Dispose() => _aes.Dispose();
}
