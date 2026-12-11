using System.Text;

namespace DualDisplay.Core.Cast;

/// <summary>
/// One Cast V2 message: the protobuf <c>CastMessage</c> from Chromium's cast_channel.proto, with a UTF-8 JSON payload.
/// Hand-encoded because only these few string fields are ever used.
/// </summary>
internal sealed record CastMessage(string SourceId, string DestinationId, string Namespace, string Payload)
{
    // Field numbers from cast_channel.proto.
    private const int ProtocolVersionField = 1, SourceIdField = 2, DestinationIdField = 3, NamespaceField = 4, PayloadTypeField = 5, PayloadUtf8Field = 6;
    private const int Varint = 0, LengthDelimited = 2;

    public byte[] Encode()
    {
        using var output = new MemoryStream();
        WriteVarintField(output, ProtocolVersionField, 0); // CASTV2_1_0
        WriteStringField(output, SourceIdField, SourceId);
        WriteStringField(output, DestinationIdField, DestinationId);
        WriteStringField(output, NamespaceField, Namespace);
        WriteVarintField(output, PayloadTypeField, 0); // STRING
        WriteStringField(output, PayloadUtf8Field, Payload);
        return output.ToArray();
    }

    /// <summary>Decodes a message; binary payloads (only used for device auth, which we don't do) decode as empty.</summary>
    public static CastMessage Decode(ReadOnlySpan<byte> data)
    {
        string source = "", destination = "", ns = "", payload = "";
        var offset = 0;
        while (offset < data.Length)
        {
            var key = ReadVarint(data, ref offset);
            var field = (int)(key >> 3);
            switch ((int)(key & 7))
            {
                case Varint:
                    ReadVarint(data, ref offset);
                    break;
                case 1: // 64-bit fixed
                    if (data.Length - offset < 8) throw new InvalidDataException("Truncated 64-bit field in Cast message.");
                    offset += 8;
                    break;
                case LengthDelimited:
                    var rawLength = ReadVarint(data, ref offset);
                    if (rawLength > (ulong)(data.Length - offset))
                        throw new InvalidDataException("Truncated length-delimited field in Cast message.");
                    var length = (int)rawLength;
                    var value = data.Slice(offset, length);
                    offset += length;
                    var text = field is SourceIdField or DestinationIdField or NamespaceField or PayloadUtf8Field ? Encoding.UTF8.GetString(value) : "";
                    if (field == SourceIdField) source = text;
                    else if (field == DestinationIdField) destination = text;
                    else if (field == NamespaceField) ns = text;
                    else if (field == PayloadUtf8Field) payload = text;
                    break;
                case 5: // 32-bit fixed
                    if (data.Length - offset < 4) throw new InvalidDataException("Truncated 32-bit field in Cast message.");
                    offset += 4;
                    break;
                default:
                    throw new InvalidDataException($"Unexpected protobuf wire type in Cast message (field {field}).");
            }
        }
        return new CastMessage(source, destination, ns, payload);
    }

    private static void WriteVarintField(Stream output, int field, ulong value)
    {
        WriteVarint(output, (ulong)(field << 3 | Varint));
        WriteVarint(output, value);
    }

    private static void WriteStringField(Stream output, int field, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        WriteVarint(output, (ulong)(field << 3 | LengthDelimited));
        WriteVarint(output, (ulong)bytes.Length);
        output.Write(bytes);
    }

    private static void WriteVarint(Stream output, ulong value)
    {
        while (value >= 0x80)
        {
            output.WriteByte((byte)(value | 0x80));
            value >>= 7;
        }
        output.WriteByte((byte)value);
    }

    private static ulong ReadVarint(ReadOnlySpan<byte> data, ref int offset)
    {
        ulong value = 0;
        for (var shift = 0; shift < 64; shift += 7)
        {
            if (offset >= data.Length) throw new InvalidDataException("Truncated varint in Cast message.");
            var b = data[offset++];
            value |= (ulong)(b & 0x7F) << shift;
            if (b < 0x80) return value;
        }
        throw new InvalidDataException("Malformed varint in Cast message.");
    }
}
