using System.Windows.Media;
using DualDisplay.Core.Browser;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;

namespace DualDisplay.App;

public enum ReceiverState { Ready, Connecting, Mirroring, Reconnecting, Failed }

/// <summary>One screen in the sidebar: a DLNA TV or Chromecast found on the network, or a browser that opened the viewer page.</summary>
public sealed class ReceiverItem : ObservableObject
{
    private static readonly Brush ReadyBrush = Freeze(Color.FromRgb(0x9A, 0xA3, 0xB2));
    private static readonly Brush BusyBrush = Freeze(Color.FromRgb(0xF5, 0x9E, 0x0B));
    private static readonly Brush LiveBrush = Freeze(Color.FromRgb(0x22, 0xC5, 0x5E));
    private static readonly Brush FailedBrush = Freeze(Color.FromRgb(0xEF, 0x44, 0x44));

    private ReceiverState _state;
    private string? _error;

    public ReceiverItem(Receiver receiver, BrowserViewer? viewer, Func<ReceiverItem, Task> toggle)
    {
        Receiver = receiver;
        Viewer = viewer;
        ToggleCommand = new RelayCommand(() => toggle(this), () => _state != ReceiverState.Connecting);
    }

    public Receiver Receiver { get; }

    /// <summary>Set for browser receivers.</summary>
    public BrowserViewer? Viewer { get; }

    /// <summary>The sink while connected.</summary>
    public IReceiverSink? Sink { get; set; }

    public RelayCommand ToggleCommand { get; }

    public string Name => Receiver.Name;

    public string Glyph => Receiver.Protocol switch
    {
        ReceiverProtocol.Browser when Receiver.Name.Contains("Mac", StringComparison.OrdinalIgnoreCase) => "", // laptop
        ReceiverProtocol.Browser when Receiver.Name.Contains("iPhone", StringComparison.Ordinal) || Receiver.Name.Contains("Android", StringComparison.Ordinal) => "", // phone
        ReceiverProtocol.Browser when Receiver.Name.Contains("iPad", StringComparison.Ordinal) => "", // tablet
        ReceiverProtocol.Browser when Receiver.Name.Contains("TV", StringComparison.Ordinal) => "", // TV
        ReceiverProtocol.Browser => "", // globe
        _ => "",
    };

    public ReceiverState State
    {
        get => _state;
        private set
        {
            if (!SetField(ref _state, value)) return;
            OnPropertyChanged(nameof(IsActive));
            OnPropertyChanged(nameof(IsMirroring));
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(StatusBrush));
            ToggleCommand.RaiseCanExecuteChanged();
        }
    }

    public bool IsActive => _state is ReceiverState.Connecting or ReceiverState.Mirroring or ReceiverState.Reconnecting;

    public bool IsMirroring => _state == ReceiverState.Mirroring;

    public string StatusText => _state switch
    {
        ReceiverState.Connecting => "Connecting…",
        ReceiverState.Mirroring => "Mirroring",
        ReceiverState.Reconnecting => _error is null ? "Reconnecting…" : $"Reconnecting… ({_error})",
        ReceiverState.Failed => _error ?? "Couldn't connect",
        _ => Receiver.Protocol switch
        {
            ReceiverProtocol.Browser => $"Ready · browser at {Receiver.Address}",
            ReceiverProtocol.GoogleCast => $"Ready · Chromecast at {Receiver.Address}",
            _ => $"Ready · TV at {Receiver.Address}",
        },
    };

    public Brush StatusBrush => _state switch
    {
        ReceiverState.Connecting => BusyBrush,
        ReceiverState.Mirroring => LiveBrush,
        ReceiverState.Reconnecting => BusyBrush,
        ReceiverState.Failed => FailedBrush,
        _ => ReadyBrush,
    };

    public void SetConnecting() => State = ReceiverState.Connecting;

    public void SetMirroring() { _error = null; State = ReceiverState.Mirroring; }

    /// <param name="detail">Optional short reason shown after "Reconnecting…", e.g. the error that triggered it.</param>
    public void SetReconnecting(string? detail = null)
    {
        _error = detail;
        State = ReceiverState.Reconnecting;
        OnPropertyChanged(nameof(StatusText));
    }

    public void SetReady() { _error = null; State = ReceiverState.Ready; }

    public void SetFailed(string message)
    {
        _error = message;
        State = ReceiverState.Failed;
        OnPropertyChanged(nameof(StatusText));
    }

    private static Brush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
