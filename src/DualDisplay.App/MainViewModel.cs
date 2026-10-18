using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Net.Http;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Threading;
using DualDisplay.Capture;
using DualDisplay.Core.Discovery;
using DualDisplay.Core.Dlna;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;
using DualDisplay.Core.Video;

namespace DualDisplay.App;

public sealed class MainViewModel : ObservableObject
{
    private static readonly TimeSpan DiscoveryWindow = TimeSpan.FromSeconds(4);

    private const int FrameRate = 30;

    private readonly IReceiverDiscovery _discovery = CompositeDiscovery.CreateDefault();
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly ReceiverSelection _selection = new();
    private readonly DispatcherTimer _statsTimer = new() { Interval = TimeSpan.FromSeconds(1) };
    private MirrorSession? _session;
    private string _status = "Searching for TVs...";

    public MainViewModel()
    {
        RefreshCommand = new RelayCommand(async () => await RefreshAsync(), () => _session is null);
        StartStopCommand = new RelayCommand(async () => await ToggleAsync(), () => _session is not null || _selection.Selected.Count > 0);
        _statsTimer.Tick += (_, _) => UpdateStats();
    }

    public ObservableCollection<ReceiverItem> Receivers { get; } = [];

    public RelayCommand RefreshCommand { get; }
    public RelayCommand StartStopCommand { get; }

    public string StartStopLabel => _session is null ? "Start" : "Stop";

    public string Status
    {
        get => _status;
        private set => SetField(ref _status, value);
    }

    public async Task RefreshAsync()
    {
        Status = "Searching for TVs...";
        _selection.Clear();
        Receivers.Clear();

        var found = await _discovery.DiscoverAsync(DiscoveryWindow);
        foreach (var receiver in found)
            Receivers.Add(new ReceiverItem(receiver, this));

        Status = found.Count == 0
            ? "No TVs found. Check that the TVs are on and on the same network as this PC."
            : $"Found {found.Count} receiver(s). Pick up to {ReceiverSelection.MaxReceivers}.";
        OnSelectionChanged();
    }

    internal bool TrySelect(Receiver receiver, bool selected)
    {
        if (!selected) _selection.Deselect(receiver);
        else if (!_selection.TrySelect(receiver)) return false;
        OnSelectionChanged();
        return true;
    }

    private void OnSelectionChanged()
    {
        foreach (var item in Receivers) item.RefreshSelectable(_selection.IsFull);
        StartStopCommand.RaiseCanExecuteChanged();
    }

    private async Task ToggleAsync()
    {
        if (_session is null) await StartAsync();
        else await StopAsync();
    }

    private async Task StartAsync()
    {
        var ffmpeg = FfmpegLocator.FindFfmpeg();
        if (ffmpeg is null)
        {
            Status = "ffmpeg wasn't found. Install it (winget install Gyan.FFmpeg) or put ffmpeg.exe next to this app.";
            return;
        }

        Status = "Choosing a video encoder...";
        var codec = await FfmpegLocator.PickCodecAsync(ffmpeg);
        if (codec is null)
        {
            Status = "ffmpeg couldn't encode H.264 on this PC.";
            return;
        }

        var encoder = new FfmpegEncoder(ffmpeg, codec, FrameRate);
        encoder.Failed += message => Dispatch(() => Status = $"Video encoder stopped: {message}");
        var capture = new DesktopDuplicationCapture(frameRate: FrameRate);
        capture.Failed += message => Dispatch(() => Status = message);

        var sinks = _selection.Selected.Select(CreateSink).ToList();
        var session = new MirrorSession(capture, encoder, sinks);
        session.SinkFailed += (sink, ex) => Dispatch(() => Status = $"{sink.Receiver.Name} stopped: {ex.Message}");

        Status = "Connecting to the TVs...";
        try
        {
            await session.StartAsync();
        }
        catch (Exception ex)
        {
            await session.DisposeAsync();
            Status = $"Could not start: {ex.Message}";
            return;
        }

        _session = session;
        _statsTimer.Start();
        Status = $"Mirroring to {string.Join(" and ", _selection.Selected.Select(r => r.Name))} using {codec}.";
        OnSessionChanged();
    }

    /// <summary>DLNA is implemented; other protocols still use a sink that only counts packets.</summary>
    private IReceiverSink CreateSink(Receiver receiver) => receiver.Protocol switch
    {
        ReceiverProtocol.Dlna => new DlnaSink(receiver, _http),
        _ => new CountingSink(receiver),
    };

    public async Task StopAsync()
    {
        if (_session is null) return;
        _statsTimer.Stop();
        await _session.DisposeAsync();
        _session = null;
        Status = "Stopped.";
        OnSessionChanged();
    }

    private void OnSessionChanged()
    {
        OnPropertyChanged(nameof(StartStopLabel));
        RefreshCommand.RaiseCanExecuteChanged();
        StartStopCommand.RaiseCanExecuteChanged();
    }

    private void UpdateStats()
    {
        if (_session is null) return;
        var sinks = string.Join(", ", _session.Stats.Select(s => $"{s.ReceiverName}: {s.PacketsSent} sent, {s.PacketsDropped} dropped"));
        Status = $"Captured {_session.FramesCaptured} frames. {sinks}";
    }

    private static void Dispatch(Action action) => System.Windows.Application.Current.Dispatcher.BeginInvoke(action);
}

public sealed class ReceiverItem(Receiver receiver, MainViewModel owner) : ObservableObject
{
    private bool _isSelected;
    private bool _isSelectable = true;

    public Receiver Receiver { get; } = receiver;
    public string Name => Receiver.Name;
    public string Detail => $"{Receiver.Protocol}{(Receiver.Protocol == ReceiverProtocol.Dlna ? "" : " (coming soon)")} · {Receiver.Address}{(Receiver.Model is null ? "" : " · " + Receiver.Model)}";

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (value == _isSelected || !owner.TrySelect(Receiver, value)) return;
            SetField(ref _isSelected, value);
        }
    }

    public bool IsSelectable
    {
        get => _isSelectable;
        private set => SetField(ref _isSelectable, value);
    }

    internal void RefreshSelectable(bool selectionFull) => IsSelectable = _isSelected || !selectionFull;
}

public abstract class ObservableObject : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    protected void SetField<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return;
        field = value;
        OnPropertyChanged(name);
    }
}

public sealed class RelayCommand(Func<Task> execute, Func<bool> canExecute) : ICommand
{
    public event EventHandler? CanExecuteChanged;

    public bool CanExecute(object? parameter) => canExecute();

    public async void Execute(object? parameter) => await execute();

    public void RaiseCanExecuteChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}
