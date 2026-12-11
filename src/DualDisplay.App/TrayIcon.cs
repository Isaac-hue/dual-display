using System.Diagnostics;
using System.IO;
using DualDisplay.Core.Diagnostics;
using Forms = System.Windows.Forms;

namespace DualDisplay.App;

/// <summary>The notification-area icon providing quick actions to bring Dual Display forward, open diagnostic logs, stop mirroring, or quit.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;

    public TrayIcon(Action open, Action stopMirroring, Action quit)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Dual Display", null, (_, _) => open());
        menu.Items.Add("Stop mirroring", null, (_, _) => stopMirroring());
        menu.Items.Add("Open logs", null, (_, _) => OpenLogsFolder());
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Quit", null, (_, _) => quit());

        _icon = new Forms.NotifyIcon
        {
            Icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!),
            Text = "Dual Display",
            ContextMenuStrip = menu,
            Visible = true,
        };
        _icon.DoubleClick += (_, _) => open();
    }

    private static void OpenLogsFolder()
    {
        try
        {
            Directory.CreateDirectory(DiagnosticLog.LogDirectory);
            Process.Start(new ProcessStartInfo(DiagnosticLog.LogDirectory) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("Could not open logs folder", ex);
        }
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
