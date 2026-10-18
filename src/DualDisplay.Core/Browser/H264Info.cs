namespace DualDisplay.Core.Browser;

internal static class H264Info
{
    /// <summary>
    /// Builds the codec string browsers need (e.g. "avc1.640028") from the SPS in a keyframe:
    /// profile, constraint flags and level are the three bytes after the SPS NAL header.
    /// </summary>
    public static string? CodecString(ReadOnlySpan<byte> accessUnit)
    {
        for (var i = 0; i + 6 < accessUnit.Length; i++)
        {
            if (accessUnit[i] == 0 && accessUnit[i + 1] == 0 && accessUnit[i + 2] == 1 && (accessUnit[i + 3] & 0x1F) == 7)
                return $"avc1.{accessUnit[i + 4]:x2}{accessUnit[i + 5]:x2}{accessUnit[i + 6]:x2}";
        }
        return null;
    }
}
