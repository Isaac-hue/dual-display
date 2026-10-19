using System.Buffers.Binary;
using System.Text;

namespace DualDisplay.Core.Browser;

/// <summary>
/// Wraps H.264 access units in fragmented MP4, the format browsers' Media Source Extensions play.
/// One init segment describes the track; then every frame becomes its own tiny fragment (moof + mdat),
/// which keeps latency to a frame or two.
/// </summary>
public sealed class Fmp4Muxer
{
    public const int Timescale = 90_000;
    private const byte NalSps = 7, NalPps = 8, NalAud = 9;

    private uint _sequence;
    private uint _audioSequence;

    /// <summary>Builds the init segment (ftyp + moov) from a keyframe that carries SPS and PPS. Null if they're missing.</summary>
    public static byte[]? InitSegment(ReadOnlySpan<byte> keyframe, int width, int height)
    {
        byte[]? sps = null, pps = null;
        foreach (var nal in SplitNals(keyframe))
        {
            var type = nal[0] & 0x1F;
            if (type == NalSps) sps ??= nal;
            else if (type == NalPps) pps ??= nal;
        }
        if (sps is null || pps is null || sps.Length < 4) return null;

        var avcC = Box("avcC", w =>
        {
            w.U8(1); w.U8(sps[1]); w.U8(sps[2]); w.U8(sps[3]);
            w.U8(0xFF); // 4-byte NAL lengths
            w.U8(0xE1); w.U16((ushort)sps.Length); w.Bytes(sps);
            w.U8(1); w.U16((ushort)pps.Length); w.Bytes(pps);
        });
        var avc1 = Box("avc1", w =>
        {
            w.Zeros(6); w.U16(1);         // data reference index
            w.Zeros(16);
            w.U16((ushort)width); w.U16((ushort)height);
            w.U32(0x00480000); w.U32(0x00480000); // 72 dpi
            w.Zeros(4); w.U16(1);         // frame count
            w.Zeros(32);                  // compressor name
            w.U16(0x0018); w.U16(0xFFFF);
            w.Bytes(avcC);
        });

        var ftyp = Box("ftyp", w => { w.Ascii("isom"); w.U32(0x200); w.Ascii("isom"); w.Ascii("iso6"); w.Ascii("avc1"); w.Ascii("mp41"); });
        var moov = Box("moov", w =>
        {
            w.Bytes(FullBox("mvhd", 0, 0, b =>
            {
                b.Zeros(8); b.U32(1000); b.U32(0);
                b.U32(0x00010000); b.U16(0x0100); b.Zeros(10);
                b.Matrix(); b.Zeros(24); b.U32(2);
            }));
            w.Bytes(Box("trak", t =>
            {
                t.Bytes(FullBox("tkhd", 0, 3, b =>
                {
                    b.Zeros(8); b.U32(1); b.Zeros(4); b.U32(0); b.Zeros(8);
                    b.Zeros(8); // layer, alternate group, volume, reserved
                    b.Matrix(); b.U32((uint)width << 16); b.U32((uint)height << 16);
                }));
                t.Bytes(Box("mdia", m =>
                {
                    m.Bytes(FullBox("mdhd", 0, 0, b => { b.Zeros(8); b.U32(Timescale); b.U32(0); b.U16(0x55C4); b.U16(0); }));
                    m.Bytes(FullBox("hdlr", 0, 0, b => { b.U32(0); b.Ascii("vide"); b.Zeros(12); b.Ascii("VideoHandler"); b.U8(0); }));
                    m.Bytes(Box("minf", i =>
                    {
                        i.Bytes(FullBox("vmhd", 0, 1, b => b.Zeros(8)));
                        i.Bytes(Box("dinf", d => d.Bytes(FullBox("dref", 0, 0, b => { b.U32(1); b.Bytes(FullBox("url ", 0, 1, _ => { })); }))));
                        i.Bytes(Box("stbl", s =>
                        {
                            s.Bytes(FullBox("stsd", 0, 0, b => { b.U32(1); b.Bytes(avc1); }));
                            s.Bytes(FullBox("stts", 0, 0, b => b.U32(0)));
                            s.Bytes(FullBox("stsc", 0, 0, b => b.U32(0)));
                            s.Bytes(FullBox("stsz", 0, 0, b => { b.U32(0); b.U32(0); }));
                            s.Bytes(FullBox("stco", 0, 0, b => b.U32(0)));
                        }));
                    }));
                }));
            }));
            w.Bytes(Box("mvex", x => x.Bytes(FullBox("trex", 0, 0, b => { b.U32(1); b.U32(1); b.U32(0); b.U32(0); b.U32(0); }))));
        });

        return [.. ftyp, .. moov];
    }

    /// <summary>Builds one fragment holding a single frame.</summary>
    /// <param name="decodeTime">Frame time in <see cref="Timescale"/> units.</param>
    public byte[] Fragment(ReadOnlySpan<byte> accessUnit, long decodeTime, uint duration, bool isKeyFrame)
    {
        // MP4 samples use 4-byte length prefixes instead of start codes; parameter sets live in the init segment.
        var sample = new Writer();
        foreach (var nal in SplitNals(accessUnit))
        {
            var type = nal[0] & 0x1F;
            if (type is NalAud or NalSps or NalPps) continue;
            sample.U32((uint)nal.Length);
            sample.Bytes(nal);
        }
        var data = sample.ToArray();

        var sequence = ++_sequence;
        byte[] BuildMoof(int dataOffset) => Box("moof", m =>
        {
            m.Bytes(FullBox("mfhd", 0, 0, b => b.U32(sequence)));
            m.Bytes(Box("traf", t =>
            {
                t.Bytes(FullBox("tfhd", 0, 0x020000, b => b.U32(1))); // default-base-is-moof
                t.Bytes(FullBox("tfdt", 1, 0, b => b.U64((ulong)decodeTime)));
                t.Bytes(FullBox("trun", 0, 0x000701, b =>
                {
                    b.U32(1);
                    b.U32((uint)dataOffset);
                    b.U32(duration);
                    b.U32((uint)data.Length);
                    b.U32(isKeyFrame ? 0x02000000u : 0x01010000u); // sync sample / depends on others, non-sync
                }));
            }));
        });

        var moof = BuildMoof(0);
        moof = BuildMoof(moof.Length + 8); // data starts right after the mdat header
        var mdat = Box("mdat", w => w.Bytes(data));
        return [.. moof, .. mdat];
    }

    /// <summary>
    /// Builds the audio init segment (ftyp + moov) for an AAC-LC track, played in a second Media Source buffer
    /// alongside the video. The sample-rate index and channel config come straight from the stream's ADTS header.
    /// </summary>
    public static byte[] AudioInitSegment(int sampleRate, int samplingFrequencyIndex, int channelConfig)
    {
        // AudioSpecificConfig: 5 bits object type (2 = AAC-LC), 4 bits sample-rate index, 4 bits channel config, 3 bits of flags.
        const int AacLc = 2;
        var asc0 = (byte)((AacLc << 3) | ((samplingFrequencyIndex >> 1) & 0x07));
        var asc1 = (byte)(((samplingFrequencyIndex & 0x01) << 7) | ((channelConfig & 0x0F) << 3));

        var esds = FullBox("esds", 0, 0, w =>
        {
            // ES_Descriptor → DecoderConfigDescriptor → DecoderSpecificInfo (the AudioSpecificConfig) + SLConfigDescriptor.
            w.U8(0x03); w.U8(25); w.U16(0); w.U8(0);                 // ES_Descriptor: ES_ID 0, no flags
            w.U8(0x04); w.U8(17); w.U8(0x40); w.U8(0x15);            // DecoderConfig: MPEG-4 audio, audio stream
            w.U24(0); w.U32(0); w.U32(0);                            // buffer size, max/avg bitrate (unset)
            w.U8(0x05); w.U8(2); w.U8(asc0); w.U8(asc1);             // DecoderSpecificInfo: AudioSpecificConfig
            w.U8(0x06); w.U8(1); w.U8(0x02);                         // SLConfigDescriptor: predefined
        });
        var mp4a = Box("mp4a", w =>
        {
            w.Zeros(6); w.U16(1);                                    // data reference index
            w.Zeros(8);                                              // reserved
            w.U16((ushort)Math.Clamp(channelConfig, 1, 2)); w.U16(16); // channel count, sample size
            w.Zeros(4);                                              // pre_defined + reserved
            w.U32((uint)sampleRate << 16);                           // 16.16 fixed-point sample rate
            w.Bytes(esds);
        });

        var ftyp = Box("ftyp", w => { w.Ascii("isom"); w.U32(0x200); w.Ascii("isom"); w.Ascii("iso6"); w.Ascii("mp41"); });
        var moov = Box("moov", w =>
        {
            w.Bytes(FullBox("mvhd", 0, 0, b =>
            {
                b.Zeros(8); b.U32(1000); b.U32(0);
                b.U32(0x00010000); b.U16(0x0100); b.Zeros(10);
                b.Matrix(); b.Zeros(24); b.U32(2);
            }));
            w.Bytes(Box("trak", t =>
            {
                t.Bytes(FullBox("tkhd", 0, 3, b =>
                {
                    b.Zeros(8); b.U32(1); b.Zeros(4); b.U32(0); b.Zeros(8);
                    b.Zeros(4); b.U16(0); b.U16(0x0100); // layer, alternate group, volume (full), reserved
                    b.Matrix(); b.U32(0); b.U32(0);      // audio track has no width/height
                }));
                t.Bytes(Box("mdia", m =>
                {
                    m.Bytes(FullBox("mdhd", 0, 0, b => { b.Zeros(8); b.U32((uint)sampleRate); b.U32(0); b.U16(0x55C4); b.U16(0); }));
                    m.Bytes(FullBox("hdlr", 0, 0, b => { b.U32(0); b.Ascii("soun"); b.Zeros(12); b.Ascii("SoundHandler"); b.U8(0); }));
                    m.Bytes(Box("minf", i =>
                    {
                        i.Bytes(FullBox("smhd", 0, 0, b => b.Zeros(4)));
                        i.Bytes(Box("dinf", d => d.Bytes(FullBox("dref", 0, 0, b => { b.U32(1); b.Bytes(FullBox("url ", 0, 1, _ => { })); }))));
                        i.Bytes(Box("stbl", s =>
                        {
                            s.Bytes(FullBox("stsd", 0, 0, b => { b.U32(1); b.Bytes(mp4a); }));
                            s.Bytes(FullBox("stts", 0, 0, b => b.U32(0)));
                            s.Bytes(FullBox("stsc", 0, 0, b => b.U32(0)));
                            s.Bytes(FullBox("stsz", 0, 0, b => { b.U32(0); b.U32(0); }));
                            s.Bytes(FullBox("stco", 0, 0, b => b.U32(0)));
                        }));
                    }));
                }));
            }));
            w.Bytes(Box("mvex", x => x.Bytes(FullBox("trex", 0, 0, b => { b.U32(1); b.U32(1); b.U32(0); b.U32(0); b.U32(0); }))));
        });

        return [.. ftyp, .. moov];
    }

    /// <summary>Builds one audio fragment holding a single raw AAC frame (ADTS header already stripped).</summary>
    /// <param name="decodeTime">Frame time in sample-rate units.</param>
    /// <param name="duration">Frame length in sample-rate units (1024 for AAC-LC).</param>
    public byte[] AudioFragment(ReadOnlySpan<byte> rawAac, long decodeTime, uint duration)
    {
        var data = rawAac.ToArray();
        var sequence = ++_audioSequence;
        byte[] BuildMoof(int dataOffset) => Box("moof", m =>
        {
            m.Bytes(FullBox("mfhd", 0, 0, b => b.U32(sequence)));
            m.Bytes(Box("traf", t =>
            {
                t.Bytes(FullBox("tfhd", 0, 0x020000, b => b.U32(1))); // default-base-is-moof
                t.Bytes(FullBox("tfdt", 1, 0, b => b.U64((ulong)decodeTime)));
                t.Bytes(FullBox("trun", 0, 0x000701, b =>
                {
                    b.U32(1);
                    b.U32((uint)dataOffset);
                    b.U32(duration);
                    b.U32((uint)data.Length);
                    b.U32(0x02000000u); // every AAC frame is a sync sample
                }));
            }));
        });

        var moof = BuildMoof(0);
        moof = BuildMoof(moof.Length + 8);
        var mdat = Box("mdat", w => w.Bytes(data));
        return [.. moof, .. mdat];
    }

    /// <summary>Splits Annex B data into NAL units (without start codes).</summary>
    internal static List<byte[]> SplitNals(ReadOnlySpan<byte> data)
    {
        var nals = new List<byte[]>();
        var start = -1;
        var i = 0;
        while (i + 2 < data.Length)
        {
            if (data[i] == 0 && data[i + 1] == 0 && data[i + 2] == 1)
            {
                if (start >= 0) nals.Add(TrimTrailingZeros(data[start..i]));
                i += 3;
                start = i;
            }
            else
            {
                i++;
            }
        }
        if (start >= 0 && start < data.Length) nals.Add(data[start..].ToArray());
        return nals.Where(n => n.Length > 0).ToList();
    }

    private static byte[] TrimTrailingZeros(ReadOnlySpan<byte> nal)
    {
        var end = nal.Length;
        while (end > 0 && nal[end - 1] == 0) end--; // the leading zero of a 4-byte start code
        return nal[..end].ToArray();
    }

    private static byte[] Box(string type, Action<Writer> content)
    {
        var body = new Writer();
        content(body);
        var payload = body.ToArray();
        var box = new Writer();
        box.U32((uint)(8 + payload.Length));
        box.Ascii(type);
        box.Bytes(payload);
        return box.ToArray();
    }

    private static byte[] FullBox(string type, byte version, uint flags, Action<Writer> content) =>
        Box(type, w => { w.U32(((uint)version << 24) | flags); content(w); });

    private sealed class Writer
    {
        private readonly MemoryStream _stream = new();
        public void U8(byte value) => _stream.WriteByte(value);
        public void U16(ushort value) { Span<byte> b = stackalloc byte[2]; BinaryPrimitives.WriteUInt16BigEndian(b, value); _stream.Write(b); }
        public void U24(uint value) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, value); _stream.Write(b[1..]); }
        public void U32(uint value) { Span<byte> b = stackalloc byte[4]; BinaryPrimitives.WriteUInt32BigEndian(b, value); _stream.Write(b); }
        public void U64(ulong value) { Span<byte> b = stackalloc byte[8]; BinaryPrimitives.WriteUInt64BigEndian(b, value); _stream.Write(b); }
        public void Bytes(ReadOnlySpan<byte> value) => _stream.Write(value);
        public void Ascii(string value) => _stream.Write(Encoding.ASCII.GetBytes(value));
        public void Zeros(int count) => _stream.Write(new byte[count]);
        public void Matrix() { U32(0x00010000); Zeros(12); U32(0x00010000); Zeros(12); U32(0x40000000); }
        public byte[] ToArray() => _stream.ToArray();
    }
}
