using DualDisplay.Core.Pipeline;

namespace DualDisplay.Core.Dlna;

/// <summary>
/// Minimal MPEG-TS muxer for one H.264 video stream and, optionally, one ADTS AAC audio stream: just enough
/// for smart TVs to play a live stream. PAT and PMT are repeated before every keyframe so a TV can join at any
/// keyframe. The video stream carries the PCR; audio shares the same 90 kHz clock.
/// </summary>
public sealed class TsMuxer
{
    public const int PacketSize = 188;
    private const int PayloadSize = PacketSize - 4;
    private const ushort PmtPid = 0x1000;
    private const ushort VideoPid = 0x0100;
    private const ushort AudioPid = 0x0101;
    private const byte StreamTypeH264 = 0x1B;
    private const byte StreamTypeAac = 0x0F; // ISO/IEC 13818-7 AAC in ADTS
    private const byte VideoStreamId = 0xE0;
    private const byte AudioStreamId = 0xC0;

    /// <summary>PTS runs ahead of PCR by this much (90 kHz units) to give the TV's decoder buffer room.</summary>
    private const long PtsDelay = 90_000 * 4 / 10;

    private readonly bool _hasAudio;
    private readonly Dictionary<ushort, byte> _continuity = [];

    /// <param name="hasAudio">When true the program map advertises an AAC audio stream, so <see cref="MuxAudio"/> output plays.</param>
    public TsMuxer(bool hasAudio = false) => _hasAudio = hasAudio;

    /// <summary>Returns the TS packets for one video access unit (length is a multiple of 188).</summary>
    public byte[] Mux(EncodedPacket packet)
    {
        var estimatedPackets = (14 + packet.Data.Length) / 180 + (packet.IsKeyFrame ? 4 : 2);
        using var output = new MemoryStream(estimatedPackets * PacketSize);
        if (packet.IsKeyFrame)
        {
            WriteSection(output, 0x0000, BuildPat());
            WriteSection(output, PmtPid, BuildPmt());
        }

        var clock = (long)(packet.Timestamp.TotalSeconds * 90_000);
        WritePes(output, VideoPid, VideoStreamId, packet.Data.Span, pts: clock + PtsDelay, pcr: clock, randomAccess: packet.IsKeyFrame, setLength: false);
        return output.ToArray();
    }

    /// <summary>Returns the TS packets for one ADTS AAC audio frame (length is a multiple of 188).</summary>
    public byte[] MuxAudio(EncodedAudio audio)
    {
        var estimatedPackets = (14 + audio.Data.Length) / 180 + 2;
        using var output = new MemoryStream(estimatedPackets * PacketSize);
        var pts = (long)(audio.Timestamp.TotalSeconds * 90_000) + PtsDelay;
        WritePes(output, AudioPid, AudioStreamId, audio.Data.Span, pts, pcr: null, randomAccess: false, setLength: true);
        return output.ToArray();
    }

    private void WritePes(Stream output, ushort pid, byte streamId, ReadOnlySpan<byte> data, long pts, long? pcr, bool randomAccess, bool setLength)
    {
        // PES header: stream id, PTS only (no B-frames, so DTS == PTS). Video uses an unbounded length (allowed),
        // audio sets the real length as some decoders expect it.
        Span<byte> header = stackalloc byte[14];
        header.Clear();
        header[2] = 0x01;
        header[3] = streamId;
        if (setLength)
        {
            var pesLength = 8 + data.Length; // flags(2) + header-length(1) + PTS(5) + payload
            header[4] = (byte)(pesLength >> 8);
            header[5] = (byte)pesLength;
        }
        header[6] = 0x80;
        header[7] = 0x80;
        header[8] = 5;
        WriteTimestamp(header[9..], 0x2, pts);

        var totalPesLength = header.Length + data.Length;
        Span<byte> packet = stackalloc byte[PacketSize];
        Span<byte> adaptation = stackalloc byte[PayloadSize];

        var offset = 0;
        var first = true;
        while (offset < totalPesLength)
        {
            var adaptationLen = -1; // -1 = no adaptation field; >= 0 = adaptation_field_length
            if (first && pcr is { } pcrValue)
            {
                adaptation[0] = (byte)(0x10 | (randomAccess ? 0x40 : 0x00)); // PCR flag, random access indicator
                WritePcr(adaptation.Slice(1, 6), pcrValue);
                adaptationLen = 7;
            }
            else if (first && randomAccess)
            {
                adaptation[0] = 0x40; // random access indicator, no PCR
                adaptationLen = 1;
            }

            var space = PayloadSize - (adaptationLen < 0 ? 0 : 1 + adaptationLen);
            var count = Math.Min(space, totalPesLength - offset);
            var stuffing = space - count;
            if (stuffing > 0)
            {
                if (adaptationLen < 0)
                {
                    if (stuffing == 1)
                    {
                        adaptationLen = 0; // 1-byte adaptation stuffing (adaptation_field_length = 0)
                    }
                    else
                    {
                        adaptation[0] = 0x00; // flags byte, then 0xFF padding
                        adaptation.Slice(1, stuffing - 2).Fill(0xFF);
                        adaptationLen = stuffing - 1;
                    }
                }
                else
                {
                    adaptation.Slice(adaptationLen, stuffing).Fill(0xFF);
                    adaptationLen += stuffing;
                }
            }

            WriteHeader(packet, pid, payloadStart: first, hasAdaptation: adaptationLen >= 0);
            var position = 4;
            if (adaptationLen >= 0)
            {
                packet[position++] = (byte)adaptationLen;
                if (adaptationLen > 0)
                {
                    adaptation[..adaptationLen].CopyTo(packet[position..]);
                    position += adaptationLen;
                }
            }

            var payloadTarget = packet.Slice(position, count);
            var copied = 0;
            if (offset < header.Length)
            {
                copied = Math.Min(header.Length - offset, count);
                header.Slice(offset, copied).CopyTo(payloadTarget);
            }
            if (copied < count)
            {
                var dataOffset = Math.Max(0, offset - header.Length);
                data.Slice(dataOffset, count - copied).CopyTo(payloadTarget[copied..]);
            }

            output.Write(packet);
            offset += count;
            first = false;
        }
    }

    private void WriteSection(Stream output, ushort pid, ReadOnlySpan<byte> section)
    {
        Span<byte> packet = stackalloc byte[PacketSize];
        packet.Fill(0xFF);
        WriteHeader(packet, pid, payloadStart: true, hasAdaptation: false);
        packet[4] = 0; // pointer field
        section.CopyTo(packet[5..]);
        output.Write(packet);
    }

    private void WriteHeader(Span<byte> packet, ushort pid, bool payloadStart, bool hasAdaptation)
    {
        _continuity.TryGetValue(pid, out var cc);
        _continuity[pid] = (byte)((cc + 1) & 0x0F);

        packet[0] = 0x47;
        packet[1] = (byte)((payloadStart ? 0x40 : 0x00) | (pid >> 8));
        packet[2] = (byte)pid;
        packet[3] = (byte)((hasAdaptation ? 0x30 : 0x10) | cc);
    }

    private static byte[] BuildPat() => WithCrc(
    [
        0x00,             // table_id: PAT
        0xB0, 0x0D,       // section_syntax_indicator, section_length = 13
        0x00, 0x01,       // transport_stream_id
        0xC1, 0x00, 0x00, // version 0, current, section 0 of 0
        0x00, 0x01,       // program_number 1
        (byte)(0xE0 | (PmtPid >> 8)), (byte)(PmtPid & 0xFF),
    ]);

    private byte[] BuildPmt()
    {
        // Elementary stream loop: video always, audio when this muxer carries it.
        var elementary = new List<byte>
        {
            StreamTypeH264, (byte)(0xE0 | (VideoPid >> 8)), (byte)(VideoPid & 0xFF), 0xF0, 0x00,
        };
        if (_hasAudio)
            elementary.AddRange([StreamTypeAac, (byte)(0xE0 | (AudioPid >> 8)), (byte)(AudioPid & 0xFF), 0xF0, 0x00]);

        // section_length counts program_number..CRC: 9 fixed bytes + the ES loop + 4 CRC bytes.
        var sectionLength = 9 + elementary.Count + 4;
        var section = new List<byte>
        {
            0x02,                               // table_id: PMT
            0xB0, (byte)sectionLength,          // section_syntax_indicator, section_length
            0x00, 0x01,                         // program_number 1
            0xC1, 0x00, 0x00,                   // version 0, current, section 0 of 0
            (byte)(0xE0 | (VideoPid >> 8)), (byte)(VideoPid & 0xFF), // PCR carried on the video PID
            0xF0, 0x00,                         // program_info_length 0
        };
        section.AddRange(elementary);
        return WithCrc(section.ToArray());
    }

    private static byte[] WithCrc(byte[] section)
    {
        var crc = Crc32Mpeg(section);
        return [.. section, (byte)(crc >> 24), (byte)(crc >> 16), (byte)(crc >> 8), (byte)crc];
    }

    internal static uint Crc32Mpeg(ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in data)
        {
            crc ^= (uint)b << 24;
            for (var i = 0; i < 8; i++) crc = (crc & 0x80000000) != 0 ? (crc << 1) ^ 0x04C11DB7 : crc << 1;
        }
        return crc;
    }

    private static void WriteTimestamp(Span<byte> target, int prefix, long ts)
    {
        ts &= 0x1FFFFFFFF;
        target[0] = (byte)((prefix << 4) | (int)((ts >> 29) & 0x0E) | 1);
        target[1] = (byte)(ts >> 22);
        target[2] = (byte)(((ts >> 14) & 0xFE) | 1);
        target[3] = (byte)(ts >> 7);
        target[4] = (byte)(((ts << 1) & 0xFE) | 1);
    }

    private static void WritePcr(Span<byte> target, long pcr)
    {
        pcr &= 0x1FFFFFFFF; // 33-bit base, extension 0
        target[0] = (byte)(pcr >> 25);
        target[1] = (byte)(pcr >> 17);
        target[2] = (byte)(pcr >> 9);
        target[3] = (byte)(pcr >> 1);
        target[4] = (byte)(((pcr & 1) << 7) | 0x7E);
        target[5] = 0x00;
    }
}
