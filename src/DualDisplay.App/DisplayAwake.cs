using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DualDisplay.App;

/// <summary>
/// Keeps the screen and PC awake while a service is running, so the display never sleeps mid-stream.
///
/// This is the reliable half of "lock mode". Windows deliberately does NOT let an app hide other apps'
/// notifications or force Focus Assist on/off from code (SHQueryUserNotificationState only reports the state;
/// there is no public API to set it). So the app keeps the display awake here and tells the user to turn on
/// Do Not Disturb (Focus Assist) themselves to silence pop-ups.
/// </summary>
public static class DisplayAwake
{
    [Flags]
    private enum ExecutionState : uint
    {
        Continuous = 0x80000000,
        SystemRequired = 0x00000001,
        DisplayRequired = 0x00000002,
    }

    [SupportedOSPlatform("windows")]
    [DllImport("kernel32.dll")]
    private static extern ExecutionState SetThreadExecutionState(ExecutionState flags);

    public static void KeepAwake(bool on)
    {
        if (!OperatingSystem.IsWindows()) return;
        SetThreadExecutionState(on
            ? ExecutionState.Continuous | ExecutionState.SystemRequired | ExecutionState.DisplayRequired
            : ExecutionState.Continuous);
    }
}
