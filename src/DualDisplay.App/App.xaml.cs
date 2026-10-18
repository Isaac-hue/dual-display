using System.Windows;

namespace DualDisplay.App;

public partial class App : Application
{
    private Mutex? _singleInstance;
    private MainViewModel? _viewModel;
    private TrayIcon? _tray;
    private MainWindow? _window;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstance = new Mutex(initiallyOwned: true, @"Local\DualDisplay.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show("Dual Display is already running. Look for its icon in the notification area next to the clock.",
                "Dual Display", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        _viewModel = new MainViewModel(Dispatcher);
        _window = new MainWindow(_viewModel);
        _tray = new TrayIcon(
            open: () => _window.ShowAndActivate(),
            stopMirroring: () => _ = _viewModel.StopAllAsync(),
            quit: () => _ = QuitAsync());
        _window.HiddenToTray += () => _tray.ShowStillRunningHint();
        _window.Show();

        try
        {
            await _viewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            MessageBox.Show(_window, $"Dual Display couldn't start: {ex.Message}", "Dual Display", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task QuitAsync()
    {
        if (_viewModel is not null) await _viewModel.DisposeAsync();
        _tray?.Dispose();
        if (_window is not null)
        {
            _window.AllowClose = true;
            _window.Close();
        }
        _singleInstance?.ReleaseMutex();
        Shutdown();
    }
}
