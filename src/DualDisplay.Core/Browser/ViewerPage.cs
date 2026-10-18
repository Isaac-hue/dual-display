namespace DualDisplay.Core.Browser;

/// <summary>The viewer page served to browsers (Browser/viewer.html, embedded in the assembly).</summary>
internal static class ViewerPage
{
    private static readonly Lazy<byte[]> Content = new(() =>
    {
        using var stream = typeof(ViewerPage).Assembly.GetManifestResourceStream("DualDisplay.Core.Browser.viewer.html")
            ?? throw new InvalidOperationException("viewer.html is missing from the assembly.");
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    });

    public static byte[] Html => Content.Value;
}
