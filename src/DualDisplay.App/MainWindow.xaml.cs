using System.Windows;

namespace DualDisplay.App;

public partial class MainWindow : Window
{
    private readonly MainViewModel _viewModel = new();

    public MainWindow()
    {
        InitializeComponent();
        DataContext = _viewModel;
        Loaded += async (_, _) => await _viewModel.RefreshAsync();
        Closing += async (_, _) => await _viewModel.StopAsync();
    }
}
