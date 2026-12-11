using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace DualDisplay.Core.Browser;

/// <summary>The small part of RFC 6455 a streaming server needs: the handshake and unfragmented frames.</summary>
internal static class WebSocketFrames
{
    public const byte OpText = 0x1;
    public const byte OpBinary = 0x2;
    public const byte OpClose = 0x8;
    public const byte OpPing = 0x9;
    public const byte OpPong = 0xA;

    public static string AcceptKey(string clientKey) =>
        Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(clientKey.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

    /// <summary>Builds an unmasked server-to-client frame.</summary>
    public static byte[] Frame(byte opcode, ReadOnlySpan<byte> payload)
    {
        var headerLength = payload.Length < 126 ? 2 : payload.Length <= ushort.MaxValue ? 4 : 10;
        var frame = new byte[headerLength + payload.Length];
        frame[0] = (byte)(0x80 | opcode);
        if (payload.Length < 126)
        {
            frame[1] = (byte)payload.Length;
        }
        else if (payload.Length <= ushort.MaxValue)
        {
            frame[1] = 126;
            BinaryPrimitives.WriteUInt16BigEndian(frame.AsSpan(2), (ushort)payload.Length);
        }
        else
        {
            frame[1] = 127;
            BinaryPrimitives.WriteUInt64BigEndian(frame.AsSpan(2), (ulong)payload.Length);
        }
        payload.CopyTo(frame.AsSpan(headerLength));
        return frame;
    }

    /// <summary>Reads one client frame (clients always mask). Returns null when the connection closes.</summary>
    public static async Task<(byte Opcode, byte[] Payload)?> ReadAsync(Stream stream, CancellationToken cancellationToken)
    {
        var header = new byte[2];
        if (!await ReadExactlyAsync(stream, header, cancellationToken).ConfigureAwait(false)) return null;

        var opcode = (byte)(header[0] & 0x0F);
        var masked = (header[1] & 0x80) != 0;
        long length = header[1] & 0x7F;
        if (length == 126)
        {
            var ext = new byte[2];
            if (!await ReadExactlyAsync(stream, ext, cancellationToken).ConfigureAwait(false)) return null;
            length = BinaryPrimitives.ReadUInt16BigEndian(ext);
        }
        else if (length == 127)
        {
            var ext = new byte[8];
            if (!await ReadExactlyAsync(stream, ext, cancellationToken).ConfigureAwait(false)) return null;
            var rawLength = BinaryPrimitives.ReadUInt64BigEndian(ext);
            if (rawLength > (1 << 20)) return null;
            length = (long)rawLength;
        }
        if (length is < 0 or > (1 << 20)) return null; // Viewers only send small control messages.

        var mask = new byte[4];
        if (masked && !await ReadExactlyAsync(stream, mask, cancellationToken).ConfigureAwait(false)) return null;

        var payload = new byte[length];
        if (!await ReadExactlyAsync(stream, payload, cancellationToken).ConfigureAwait(false)) return null;
        if (masked)
            for (var i = 0; i < payload.Length; i++) payload[i] ^= mask[i % 4];

        return (opcode, payload);
    }

    private static async Task<bool> ReadExactlyAsync(Stream stream, byte[] buffer, CancellationToken cancellationToken)
    {
        try
        {
            await stream.ReadExactlyAsync(buffer, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (EndOfStreamException)
        {
            return false;
        }
    }
}
