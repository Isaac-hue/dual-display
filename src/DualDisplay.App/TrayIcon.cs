using Forms = System.Windows.Forms;

namespace DualDisplay.App;

/// <summary>The notification-area icon: Dual Display keeps running there when its window is closed.</summary>
public sealed class TrayIcon : IDisposable
{
    private readonly Forms.NotifyIcon _icon;
    private bool _hintShown;

    public TrayIcon(Action open, Action stopMirroring, Action quit)
    {
        var menu = new Forms.ContextMenuStrip();
        menu.Items.Add("Open Dual Display", null, (_, _) => open());
        menu.Items.Add("Stop mirroring", null, (_, _) => stopMirroring());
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

    /// <summary>Tells the user once where the app went after they close the window.</summary>
    public void ShowStillRunningHint()
    {
        if (_hintShown) return;
        _hintShown = true;
        _icon.ShowBalloonTip(4000, "Dual Display is still running",
            "Mirroring continues in the background. Open or quit it from this icon.", Forms.ToolTipIcon.None);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }
}
