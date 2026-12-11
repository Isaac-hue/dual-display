using System.Buffers.Binary;

namespace DualDisplay.Core.Cast;

/// <summary>
/// Builds RTCP Sender Reports (PT=200) and parses receiver Compound RTCP feedback packets (PT=206, FMT=15
/// <c>'CAST'</c> NACKs and FMT=1 PLIs) for Google Cast Streaming, matching Chromium/OpenScreen's
/// <c>SenderReportBuilder</c> and <c>CompoundRtcpParser</c>.
/// </summary>
internal static class CastRtcp
{
    public const byte PacketTypeSenderReport = 200;
    public const byte PacketTypeReceiverReport = 201;
    public const byte PacketTypePayloadSpecificFeedback = 206;

    public const byte SubtypePictureLossIndicator = 1;
    public const byte SubtypeCastFeedback = 15;

    /// <summary>Special packet ID in a Cast NACK entry indicating every packet of that frame was lost.</summary>
    public const ushort AllPacketsLost = 0xFFFF;

    /// <summary>Size of an RTCP Sender Report with zero report blocks (4-byte common header + 24-byte body).</summary>
    public const int SenderReportSize = 28;

    /// <summary>Seconds between NTP epoch (1900-01-01) and Unix epoch (1970-01-01).</summary>
    private const ulong NtpEpochOffsetSeconds = 2_208_988_800UL;

    /// <summary>ASCII <c>"CAST"</c> identifier word in big-endian.</summary>
    private const uint CastIdentifierWord = 0x43415354;

    /// <summary>Converts a UTC timestamp to a 64-bit NTP timestamp (upper 32s integer seconds, lower 32s fraction).</summary>
    public static ulong ToNtpTimestamp(DateTimeOffset utcTime)
    {
        var unixSeconds = (ulong)Math.Max(0L, utcTime.ToUnixTimeSeconds());
        var ntpSeconds = (uint)(unixSeconds + NtpEpochOffsetSeconds);
        var subsecondTicks = (ulong)(utcTime.UtcTicks % TimeSpan.TicksPerSecond);
        var ntpFraction = (uint)((subsecondTicks << 32) / TimeSpan.TicksPerSecond);
        return ((ulong)ntpSeconds << 32) | ntpFraction;
    }

    /// <summary>Builds a 28-byte RTCP Sender Report mapping <paramref name="ntpUtc"/> to <paramref name="rtpTimestamp"/>.</summary>
    public static byte[] BuildSenderReport(
        uint senderSsrc,
        DateTimeOffset ntpUtc,
        uint rtpTimestamp,
        uint sendPacketCount,
        uint sendOctetCount)
    {
        var packet = new byte[SenderReportSize];
        var span = packet.AsSpan();

        // Common RTCP header: V=2, P=0, RC=0, PT=200, length=(28/4)-1 = 6.
        span[0] = 0x80;
        span[1] = PacketTypeSenderReport;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(2, 2), (SenderReportSize / 4) - 1);

        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(4, 4), senderSsrc);
        BinaryPrimitives.WriteUInt64BigEndian(span.Slice(8, 8), ToNtpTimestamp(ntpUtc));
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(16, 4), rtpTimestamp);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(20, 4), sendPacketCount);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(24, 4), sendOctetCount);
        return packet;
    }

    /// <summary>
    /// Walks a compound RTCP UDP datagram from a Cast receiver and extracts any Cast feedback blocks
    /// (checkpoint frame ID, playout delay, packet NACKs) and Picture Loss Indicators.
    /// </summary>
    public static IReadOnlyList<CastRtcpFeedback> ParseCompound(ReadOnlySpan<byte> datagram)
    {
        var results = new List<CastRtcpFeedback>();
        var offset = 0;

        while (offset + 4 <= datagram.Length)
        {
            var first = datagram[offset];
            if ((first >> 6) != 2) break; // must be RTCP version 2

            var hasPadding = (first & 0x20) != 0;
            var subtype = (byte)(first & 0x1F);
            var packetType = datagram[offset + 1];
            var wordCount = BinaryPrimitives.ReadUInt16BigEndian(datagram.Slice(offset + 2, 2));
            var payloadLength = wordCount * 4;
            offset += 4;

            if (offset + payloadLength > datagram.Length) break;
            var payload = datagram.Slice(offset, payloadLength);
            offset += payloadLength;

            if (hasPadding && payload.Length > 0)
            {
                var padLength = payload[^1];
                if (padLength == 0 || padLength > payload.Length) break;
                payload = payload[..^padLength];
            }

            if (packetType != PacketTypePayloadSpecificFeedback) continue;

            if (subtype == SubtypePictureLossIndicator && payload.Length >= 8)
            {
                var receiverSsrc = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(0, 4));
                var senderSsrc = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
                results.Add(new CastRtcpFeedback(receiverSsrc, senderSsrc, null, 0, [], PictureLossIndicator: true));
            }
            else if (subtype == SubtypeCastFeedback && TryParseCastFeedback(payload, out var feedback))
            {
                results.Add(feedback);
            }
        }

        return results;
    }

    private static bool TryParseCastFeedback(ReadOnlySpan<byte> payload, out CastRtcpFeedback feedback)
    {
        feedback = default;
        if (payload.Length < 16) return false;

        var receiverSsrc = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(0, 4));
        var senderSsrc = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(4, 4));
        var identifier = BinaryPrimitives.ReadUInt32BigEndian(payload.Slice(8, 4));
        if (identifier != CastIdentifierWord) return false;

        var checkpointLow8 = payload[12];
        var lossFieldCount = payload[13];
        var playoutDelayMs = BinaryPrimitives.ReadUInt16BigEndian(payload.Slice(14, 2));

        var remaining = payload[16..];
        if (remaining.Length < lossFieldCount * 4) return false;

        var nacks = lossFieldCount > 0 ? new List<CastPacketNack>(lossFieldCount) : [];
        for (var i = 0; i < lossFieldCount; i++)
        {
            var entry = remaining.Slice(i * 4, 4);
            var frameIdLow8 = entry[0];
            var packetId = BinaryPrimitives.ReadUInt16BigEndian(entry.Slice(1, 2));
            var bits = entry[3];

            nacks.Add(new CastPacketNack(frameIdLow8, packetId));
            if (packetId != AllPacketsLost)
            {
                // Each set bit k (LSB = bit 0) indicates packetId + 1 + k is also missing.
                var nextPacketId = packetId;
                while (bits != 0)
                {
                    nextPacketId++;
                    if ((bits & 1) != 0) nacks.Add(new CastPacketNack(frameIdLow8, nextPacketId));
                    bits >>= 1;
                }
            }
        }

        feedback = new CastRtcpFeedback(receiverSsrc, senderSsrc, checkpointLow8, playoutDelayMs, nacks, PictureLossIndicator: false);
        return true;
    }

    /// <summary>
    /// Builds a Cast RTCP feedback packet (PT=206, FMT=15, <c>'CAST'</c>) for use in integration tests.
    /// </summary>
    internal static byte[] BuildCastFeedback(
        uint receiverSsrc,
        uint senderSsrc,
        byte checkpointFrameIdLow8,
        ushort playoutDelayMs,
        IReadOnlyList<(byte FrameIdLow8, ushort PacketId, byte BitMask)> lossFields)
    {
        var payloadBytes = 16 + lossFields.Count * 4;
        var packet = new byte[4 + payloadBytes];
        var span = packet.AsSpan();

        span[0] = (byte)(0x80 | SubtypeCastFeedback);
        span[1] = PacketTypePayloadSpecificFeedback;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(2, 2), (ushort)(payloadBytes / 4));

        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(4, 4), receiverSsrc);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(8, 4), senderSsrc);
        BinaryPrimitives.WriteUInt32BigEndian(span.Slice(12, 4), CastIdentifierWord);
        span[16] = checkpointFrameIdLow8;
        span[17] = (byte)lossFields.Count;
        BinaryPrimitives.WriteUInt16BigEndian(span.Slice(18, 2), playoutDelayMs);

        var offset = 20;
        foreach (var (frameIdLow8, packetId, bitMask) in lossFields)
        {
            span[offset] = frameIdLow8;
            BinaryPrimitives.WriteUInt16BigEndian(span.Slice(offset + 1, 2), packetId);
            span[offset + 3] = bitMask;
            offset += 4;
        }

        return packet;
    }
}

internal readonly record struct CastPacketNack(byte FrameIdLow8, ushort PacketId);

internal readonly record struct CastRtcpFeedback(
    uint ReceiverSsrc,
    uint SenderSsrc,
    byte? CheckpointFrameIdLow8,
    ushort PlayoutDelayMs,
    IReadOnlyList<CastPacketNack> Nacks,
    bool PictureLossIndicator);
