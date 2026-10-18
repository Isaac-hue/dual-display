namespace DualDisplay.Core.Video;

/// <summary>
/// Splits an H.264 Annex B byte stream into access units (one per frame).
/// Relies on the encoder inserting an access unit delimiter (NAL type 9) before every frame.
/// </summary>
public sealed class AnnexBSplitter
{
    private const byte NalAccessUnitDelimiter = 9;
    private const byte NalIdrSlice = 5;

    private readonly List<byte> _buffer = [];

    /// <summary>Appends bytes and returns every access unit that is now complete.</summary>
    public IReadOnlyList<AccessUnit> Push(ReadOnlySpan<byte> data)
    {
        _buffer.AddRange(data);
        var units = new List<AccessUnit>();

        while (true)
        {
            // An access unit runs from one AUD to the next.
            var first = FindAud(0);
            if (first < 0) { DropAllButTail(); break; }
            if (first > 0) _buffer.RemoveRange(0, first);

            var next = FindAud(4);
            if (next < 0) break;

            var bytes = _buffer.GetRange(0, next).ToArray();
            units.Add(new AccessUnit(bytes, ContainsIdr(bytes)));
            _buffer.RemoveRange(0, next);
        }

        return units;
    }

    /// <summary>Returns the last, unterminated access unit (call when the stream ends).</summary>
    public AccessUnit? Flush()
    {
        var first = FindAud(0);
        if (first < 0) return null;
        var bytes = _buffer.Skip(first).ToArray();
        _buffer.Clear();
        return new AccessUnit(bytes, ContainsIdr(bytes));
    }

    private void DropAllButTail()
    {
        // Keep 3 bytes in case a start code is split across reads.
        if (_buffer.Count > 3) _buffer.RemoveRange(0, _buffer.Count - 3);
    }

    /// <summary>Index of the start code (00 00 01, or the 00 00 00 01 form) that begins an AUD NAL.</summary>
    private int FindAud(int from)
    {
        for (var i = from; i + 3 < _buffer.Count; i++)
        {
            if (_buffer[i] != 0 || _buffer[i + 1] != 0 || _buffer[i + 2] != 1) continue;
            if ((_buffer[i + 3] & 0x1F) != NalAccessUnitDelimiter) continue;
            return i > 0 && _buffer[i - 1] == 0 && i - 1 >= from ? i - 1 : i;
        }
        return -1;
    }

    internal static bool ContainsIdr(ReadOnlySpan<byte> unit)
    {
        for (var i = 0; i + 3 < unit.Length; i++)
        {
            if (unit[i] == 0 && unit[i + 1] == 0 && unit[i + 2] == 1 && (unit[i + 3] & 0x1F) == NalIdrSlice)
                return true;
        }
        return false;
    }
}

public sealed record AccessUnit(byte[] Data, bool IsKeyFrame);
