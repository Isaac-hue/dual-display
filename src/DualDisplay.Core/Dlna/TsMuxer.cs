using DualDisplay.Core.Pipeline;

namespace DualDisplay.Core.Dlna;

/// <summary>
/// Minimal MPEG-TS muxer for one H.264 video stream: just enough for smart TVs to play a live stream.
/// PAT and PMT are repeated before every keyframe so a TV can join at any keyframe.
/// </summary>
public sealed class TsMuxer
{
    public const int PacketSize = 188;
    private const int PayloadSize = PacketSize - 4;
    private const ushort PmtPid = 0x1000;
    private const ushort VideoPid = 0x0100;
    private const byte StreamTypeH264 = 0x1B;

    /// <summary>PTS runs ahead of PCR by this much (90 kHz units) to give the TV's decoder buffer room.</summary>
    private const long PtsDelay = 90_000 * 4 / 10;

    private readonly Dictionary<ushort, byte> _continuity = [];

    /// <summary>Returns the TS packets for one access unit (length is a multiple of 188).</summary>
    public byte[] Mux(EncodedPacket packet)
    {
        using var output = new MemoryStream();
        if (packet.IsKeyFrame)
        {
            WriteSection(output, 0x0000, BuildPat());
            WriteSection(output, PmtPid, BuildPmt());
        }

        var clock = (long)(packet.Timestamp.TotalSeconds * 90_000);
        WritePes(output, packet.Data.Span, pts: clock + PtsDelay, pcr: clock, packet.IsKeyFrame);
        return output.ToArray();
    }

    private void WritePes(Stream output, ReadOnlySpan<byte> data, long pts, long pcr, bool isKeyFrame)
    {
        // PES header: video stream 0xE0, unbounded length (allowed for video), PTS only (no B-frames, so DTS == PTS).
        var header = new byte[14];
        header[2] = 0x01;
        header[3] = 0xE0;
        header[6] = 0x80;
        header[7] = 0x80;
        header[8] = 5;
        WriteTimestamp(header.AsSpan(9), 0x2, pts);

        var pes = new byte[header.Length + data.Length];
        header.CopyTo(pes, 0);
        data.CopyTo(pes.AsSpan(header.Length));

        var offset = 0;
        var first = true;
        while (offset < pes.Length)
        {
            List<byte>? adaptation = null;
            if (first)
            {
                adaptation = [(byte)(0x10 | (isKeyFrame ? 0x40 : 0x00))]; // PCR flag, random access indicator
                adaptation.AddRange(EncodePcr(pcr));
            }

            var space = PayloadSize - (adaptation is null ? 0 : 1 + adaptation.Count);
            var count = Math.Min(space, pes.Length - offset);
            var stuffing = space - count;
            if (stuffing > 0)
            {
                if (adaptation is null)
                {
                    adaptation = [];
                    if (stuffing > 1) adaptation.Add(0x00); // flags byte, then 0xFF padding
                    stuffing -= 1 + adaptation.Count;
                }
                adaptation.AddRange(Enumerable.Repeat((byte)0xFF, stuffing));
            }

            var packet = new byte[PacketSize];
            WriteHeader(packet, VideoPid, payloadStart: first, hasAdaptation: adaptation is not null);
            var position = 4;
            if (adaptation is not null)
            {
                packet[position++] = (byte)adaptation.Count;
                adaptation.CopyTo(packet, position);
                position += adaptation.Count;
            }
            pes.AsSpan(offset, count).CopyTo(packet.AsSpan(position));
            output.Write(packet);

            offset += count;
            first = false;
        }
    }

    private void WriteSection(Stream output, ushort pid, byte[] section)
    {
        var packet = new byte[PacketSize];
        Array.Fill(packet, (byte)0xFF);
        WriteHeader(packet, pid, payloadStart: true, hasAdaptation: false);
        packet[4] = 0; // pointer field
        section.CopyTo(packet, 5);
        output.Write(packet);
    }

    private void WriteHeader(byte[] packet, ushort pid, bool payloadStart, bool hasAdaptation)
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

    private static byte[] BuildPmt() => WithCrc(
    [
        0x02,             // table_id: PMT
        0xB0, 0x12,       // section_length = 18
        0x00, 0x01,       // program_number 1
        0xC1, 0x00, 0x00,
        (byte)(0xE0 | (VideoPid >> 8)), (byte)(VideoPid & 0xFF), // PCR PID
        0xF0, 0x00,       // program_info_length 0
        StreamTypeH264, (byte)(0xE0 | (VideoPid >> 8)), (byte)(VideoPid & 0xFF), 0xF0, 0x00,
    ]);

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

    private static byte[] EncodePcr(long pcr)
    {
        pcr &= 0x1FFFFFFFF; // 33-bit base, extension 0
        return
        [
            (byte)(pcr >> 25), (byte)(pcr >> 17), (byte)(pcr >> 9), (byte)(pcr >> 1),
            (byte)(((pcr & 1) << 7) | 0x7E), 0x00,
        ];
    }
}
