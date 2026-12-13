using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DualDisplay.Capture;

/// <summary>
/// Switches Windows' display topology to Extend (equivalent to Win+P → Extend) when a second physical or
/// virtual display is installed but currently disconnected from the desktop.
/// </summary>
[SupportedOSPlatform("windows8.0")]
public static class DisplayTopology
{
    private const uint SdcTopologyExtend = 0x00000004;
    private const uint SdcApply = 0x00000080;

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(
        uint numPathArrayElements,
        IntPtr pathArray,
        uint numModeInfoArrayElements,
        IntPtr modeInfoArray,
        uint flags);

    /// <summary>
    /// Asks Windows to switch to Extend mode. Returns 0 (<c>ERROR_SUCCESS</c>) on success or a Win32 error code.
    /// </summary>
    public static int EnableExtend() =>
        SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, SdcTopologyExtend | SdcApply);
}
