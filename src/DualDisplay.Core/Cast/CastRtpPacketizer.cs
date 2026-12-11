using System.Buffers.Binary;
using System.Security.Cryptography;

namespace DualDisplay.Core.Cast;

/// <summary>
/// Splits an encrypted Cast Streaming media frame into UDP-sized Cast RTP packets (12-byte RTP header +
/// 7-byte Cast header + optional adaptive playout-delay extension on packet 0 + payload slice), matching
/// Chromium/OpenScreen's <c>RtpPacketizer</c>.
/// </summary>
internal sealed class CastRtpPacketizer
{
    /// <summary>12-byte RTP header + 7-byte Cast header (with referenced frame ID).</summary>
    public const int BaseHeaderSize = 19;

    /// <summary>Optional 4-byte adaptive playout delay extension on packet 0.</summary>
    public const int AdaptiveLatencyExtensionSize = 4;

    /// <summary>Conservative UDP payload limit below Ethernet IPv4 MTU (1500 - 20 - 8 = 1472) to avoid fragmentation.</summary>
    public const int DefaultMaxPacketSize = 1440;

    /// <summary>Android TV compatibility RTP payload types (OpenScreen's <c>use_android_rtp_hack</c>).</summary>
    public const byte VideoPayloadType = 96;
    public const byte AudioPayloadType = 127;

    private const byte RtpVersion2 = 0x80;
    private const byte RtpMarkerBit = 0x80;
    private const byte CastKeyFrameBit = 0x80;
    private const byte CastHasReferenceFrameIdBit = 0x40;
    private const ushort AdaptiveLatencyExtensionType = 1;

    private readonly byte _payloadType;
    private readonly uint _senderSsrc;
    private readonly int _maxPacketSize;
    private readonly int _maxPayloadSize;
    private ushort _sequenceNumber;

    public CastRtpPacketizer(byte payloadType, uint senderSsrc, int maxPacketSize = DefaultMaxPacketSize, ushort? initialSequenceNumber = null)
    {
        if (payloadType > 127) throw new ArgumentOutOfRangeException(nameof(payloadType));
        if (maxPacketSize <= BaseHeaderSize + AdaptiveLatencyExtensionSize)
            throw new ArgumentOutOfRangeException(nameof(maxPacketSize));

        _payloadType = payloadType;
        _senderSsrc = senderSsrc;
        _maxPacketSize = maxPacketSize;
        // Reserve room for the optional 4-byte adaptive latency header on every packet, matching OpenScreen's max_payload_size().
        _maxPayloadSize = maxPacketSize - (BaseHeaderSize + AdaptiveLatencyExtensionSize);
        _sequenceNumber = initialSequenceNumber ?? (ushort)RandomNumberGenerator.GetInt32(0, 65536);
    }

    public int MaxPacketSize => _maxPacketSize;
    public int MaxPayloadSize => _maxPayloadSize;

    /// <summary>Packetizes an already-encrypted frame into one or more Cast RTP UDP datagrams.</summary>
    public byte[][] Packetize(
        uint frameId,
        uint referencedFrameId,
        uint rtpTimestamp,
        bool isKeyFrame,
        ReadOnlySpan<byte> encryptedPayload,
        ushort newPlayoutDelayMs = 0)
    {
        if (encryptedPayload.IsEmpty) return [];

        var packetCount = (encryptedPayload.Length + _maxPayloadSize - 1) / _maxPayloadSize;
        if (packetCount > ushort.MaxValue)
            throw new InvalidOperationException($"Frame {frameId} ({encryptedPayload.Length} bytes) exceeds Cast RTP packet limit.");

        var maxPacketId = (ushort)(packetCount - 1);
        var packets = new byte[packetCount][];

        for (var packetId = 0; packetId < packetCount; packetId++)
        {
            var isLast = packetId == maxPacketId;
            var includeLatencyExt = packetId == 0 && newPlayoutDelayMs > 0;
            var chunkStart = packetId * _maxPayloadSize;
            var chunkLength = isLast ? encryptedPayload.Length - chunkStart : _maxPayloadSize;
            var headerSize = BaseHeaderSize + (includeLatencyExt ? AdaptiveLatencyExtensionSize : 0);

            var packet = new byte[headerSize + chunkLength];
            var span = packet.AsSpan();

            // Standard 12-byte RTP header.
            span[0] = RtpVersion2;
            span[1] = (byte)((isLast ? RtpMarkerBit : 0) | _payloadType);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(2, 2), _sequenceNumber++);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(4, 4), rtpTimestamp);
            BinaryPrimitives.WriteUInt32BigEndian(span.Slice(8, 4), _senderSsrc);

            // 7-byte Cast header (with referenced frame ID).
            byte castFlags = CastHasReferenceFrameIdBit;
            if (isKeyFrame) castFlags |= CastKeyFrameBit;
            if (includeLatencyExt) castFlags |= 0x01; // 1 extension block follows
            span[12] = castFlags;
            span[13] = (byte)(frameId & 0xFF);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(14, 2), (ushort)packetId);
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(16, 2), maxPacketId);
            span[18] = (byte)(referencedFrameId & 0xFF);

            if (includeLatencyExt)
            {
                // Top 6 bits = extension type (1 = adaptive playout delay), low 10 bits = payload length (2 bytes).
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(19, 2), (ushort)((AdaptiveLatencyExtensionType << 10) | 2));
                BinaryPrimitives.WriteUInt16BigEndian(span.Slice(21, 2), newPlayoutDelayMs);
            }

            encryptedPayload.Slice(chunkStart, chunkLength).CopyTo(span[headerSize..]);
            packets[packetId] = packet;
        }

        return packets;
    }

    /// <summary>Parses a Cast RTP packet header and payload slice (used by tests and diagnostics).</summary>
    public static bool TryParse(ReadOnlySpan<byte> datagram, out CastRtpPacket packet)
    {
        packet = default;
        if (datagram.Length < BaseHeaderSize) return false;
        if ((datagram[0] & 0xC0) != RtpVersion2) return false;

        var isLast = (datagram[1] & RtpMarkerBit) != 0;
        var payloadType = (byte)(datagram[1] & 0x7F);
        var sequenceNumber = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(2, 2));
        var rtpTimestamp = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(4, 4));
        var senderSsrc = BinaryPrimitives.ReadUInt32BigEndian(datagram.Slice(8, 4));

        var castFlags = datagram[12];
        var isKeyFrame = (castFlags & CastKeyFrameBit) != 0;
        var hasRefFrameId = (castFlags & CastHasReferenceFrameIdBit) != 0;
        var extensionCount = castFlags & 0x3F;
        var frameIdLow8 = datagram[13];
        var packetId = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(14, 2));
        var maxPacketId = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(16, 2));

        var offset = 18;
        byte referencedFrameIdLow8 = frameIdLow8;
        if (hasRefFrameId)
        {
            if (datagram.Length < 19) return false;
            referencedFrameIdLow8 = datagram[18];
            offset = 19;
        }

        ushort playoutDelayMs = 0;
        for (var i = 0; i < extensionCount; i++)
        {
            if (offset + 2 > datagram.Length) return false;
            var extHeader = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(offset, 2));
            offset += 2;
            var extType = extHeader >> 10;
            var extLen = extHeader & 0x3FF;
            if (offset + extLen > datagram.Length) return false;
            if (extType == AdaptiveLatencyExtensionType && extLen == 2)
                playoutDelayMs = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(offset, 2));
            offset += extLen;
        }

        packet = new CastRtpPacket(
            payloadType, isLast, sequenceNumber, rtpTimestamp, senderSsrc,
            isKeyFrame, frameIdLow8, referencedFrameIdLow8, packetId, maxPacketId,
            playoutDelayMs, datagram[offset..].ToArray());
        return true;
    }
}

internal readonly record struct CastRtpPacket(
    byte PayloadType,
    bool IsLastPacket,
    ushort SequenceNumber,
    uint RtpTimestamp,
    uint SenderSsrc,
    bool IsKeyFrame,
    byte FrameIdLow8,
    byte ReferencedFrameIdLow8,
    ushort PacketId,
    ushort MaxPacketId,
    ushort PlayoutDelayMs,
    byte[] EncryptedPayload);
