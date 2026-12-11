namespace DualDisplay.Core.Video;

/// <summary>
/// Splits an H.264 Annex B byte stream into access units (one per frame).
/// Relies on the encoder inserting an access unit delimiter (NAL type 9) before every frame.
/// </summary>
public sealed class AnnexBSplitter
{
    private const byte NalAccessUnitDelimiter = 9;
    private const byte NalIdrSlice = 5;

    private byte[] _buffer = new byte[64 * 1024];
    private int _start;
    private int _end;

    /// <summary>Appends bytes and returns every access unit that is now complete.</summary>
    public IReadOnlyList<AccessUnit> Push(ReadOnlySpan<byte> data)
    {
        Append(data);
        var units = new List<AccessUnit>();

        while (true)
        {
            // An access unit runs from one AUD to the next.
            var first = FindAud(_start);
            if (first < 0) { DropAllButTail(); break; }
            if (first > _start) _start = first;

            var next = FindAud(_start + 4);
            if (next < 0) break;

            var length = next - _start;
            var bytes = _buffer.AsSpan(_start, length).ToArray();
            units.Add(new AccessUnit(bytes, ContainsIdr(bytes)));
            _start = next;
        }

        if (_start == _end) _start = _end = 0;
        return units;
    }

    /// <summary>Returns the last, unterminated access unit (call when the stream ends).</summary>
    public AccessUnit? Flush()
    {
        var first = FindAud(_start);
        if (first < 0)
        {
            _start = _end = 0;
            return null;
        }
        var bytes = _buffer.AsSpan(first, _end - first).ToArray();
        _start = _end = 0;
        return new AccessUnit(bytes, ContainsIdr(bytes));
    }

    private void Append(ReadOnlySpan<byte> data)
    {
        if (data.IsEmpty) return;
        var unread = _end - _start;
        if (_buffer.Length - _end < data.Length)
        {
            if (_buffer.Length - unread >= data.Length)
            {
                _buffer.AsSpan(_start, unread).CopyTo(_buffer);
                _start = 0;
                _end = unread;
            }
            else
            {
                var nextSize = Math.Max(_buffer.Length * 2, unread + data.Length);
                var grown = new byte[nextSize];
                _buffer.AsSpan(_start, unread).CopyTo(grown);
                _buffer = grown;
                _start = 0;
                _end = unread;
            }
        }
        data.CopyTo(_buffer.AsSpan(_end));
        _end += data.Length;
    }

    private void DropAllButTail()
    {
        // Keep 3 bytes in case a start code is split across reads.
        var unread = _end - _start;
        if (unread > 3) _start = _end - 3;
    }

    /// <summary>Index of the start code (00 00 01, or the 00 00 00 01 form) that begins an AUD NAL.</summary>
    private int FindAud(int from)
    {
        for (var i = from; i + 3 < _end; i++)
        {
            if (_buffer[i] != 0 || _buffer[i + 1] != 0 || _buffer[i + 2] != 1) continue;
            if ((_buffer[i + 3] & 0x1F) != NalAccessUnitDelimiter) continue;
            return i > _start && _buffer[i - 1] == 0 && i - 1 >= from ? i - 1 : i;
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
