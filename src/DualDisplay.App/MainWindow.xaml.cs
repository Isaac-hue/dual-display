using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace DualDisplay.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        SourceInitialized += (_, _) => UseDarkTitleBar();
    }

    /// <summary>Raised when the user closes the window, so the app shuts down fully rather than lingering in the background.</summary>
    public event Action? QuitRequested;

    protected override void OnClosing(CancelEventArgs e)
    {
        // Closing the window quits Dual Display. Cancel the default close and hand off to QuitAsync, which stops
        // mirroring cleanly and then exits the process, so it never sits invisible in Task Manager.
        e.Cancel = true;
        QuitRequested?.Invoke();
        base.OnClosing(e);
    }

    public void ShowAndActivate()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>Lets the user pick a logo image to show on the black screen.</summary>
    private void ChooseLogo_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose a logo image",
            Filter = "Images|*.png;*.jpg;*.jpeg;*.bmp;*.gif|All files|*.*",
        };
        if (dialog.ShowDialog(this) == true) viewModel.ChooseLogo(dialog.FileName);
    }

    private void UseDarkTitleBar()
    {
        const int DwmwaUseImmersiveDarkMode = 20;
        var enabled = 1;
        _ = DwmSetWindowAttribute(new WindowInteropHelper(this).Handle, DwmwaUseImmersiveDarkMode, ref enabled, sizeof(int));
    }

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);
}
