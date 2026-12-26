using System.Windows;
using DualDisplay.Core.Diagnostics;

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

        DispatcherUnhandledException += (_, args) =>
        {
            DiagnosticLog.Error("Dispatcher unhandled exception", args.Exception);
        };
        AppDomain.CurrentDomain.UnhandledException += (_, args) =>
        {
            DiagnosticLog.Error("AppDomain unhandled exception", args.ExceptionObject as Exception);
        };
        TaskScheduler.UnobservedTaskException += (_, args) =>
        {
            DiagnosticLog.Warn("Unobserved background task exception", args.Exception);
            args.SetObserved();
        };

        _singleInstance = new Mutex(initiallyOwned: true, @"Local\DualDisplay.SingleInstance", out var isFirst);
        if (!isFirst)
        {
            MessageBox.Show("Dual Display is already running. Look for its icon in the notification area next to the clock.",
                "Dual Display", MessageBoxButton.OK, MessageBoxImage.Information);
            Shutdown();
            return;
        }

        DiagnosticLog.Info("Dual Display starting up.");
        _viewModel = new MainViewModel(Dispatcher);
        _window = new MainWindow(_viewModel);
        _tray = new TrayIcon(
            open: () => _window.ShowAndActivate(),
            stopMirroring: () => _ = _viewModel.StopAllAsync(),
            quit: () => _ = QuitAsync());
        _window.QuitRequested += () => _ = QuitAsync();
        SessionEnding += (_, _) =>
        {
            _viewModel?.BeginShutdown();
            _ = QuitAsync();
        };
        _window.Show();

        try
        {
            await _viewModel.InitializeAsync();
        }
        catch (Exception ex)
        {
            DiagnosticLog.Error("Startup initialization failed", ex);
            MessageBox.Show(_window, $"Dual Display couldn't start: {ex.Message}", "Dual Display", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private bool _quitting;

    private async Task QuitAsync()
    {
        if (_quitting) return; // closing the window and the tray "Quit" both land here
        _quitting = true;

        _viewModel?.BeginShutdown();
        DiagnosticLog.Info("Dual Display shutting down.");
        _window?.Hide(); // disappear immediately, then clean up in the background

        try
        {
            // Stop mirroring cleanly (STOP the Chromecast, stop DLNA playback, close servers), but never let a
            // sink that won't close keep the app alive: give shutdown a few seconds, then exit regardless.
            if (_viewModel is not null)
                await Task.WhenAny(_viewModel.DisposeAsync().AsTask(), Task.Delay(TimeSpan.FromSeconds(4)));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("Error during shutdown cleanup", ex);
        }

        _tray?.Dispose();
        try { _singleInstance?.ReleaseMutex(); } catch (Exception) { }

        // Guarantee the process ends, even if a capture thread or network listener is still winding down.
        Environment.Exit(0);
    }
}
