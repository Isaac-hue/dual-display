using System.Collections.ObjectModel;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using DualDisplay.Capture;
using DualDisplay.Core.Browser;
using DualDisplay.Core.Cast;
using DualDisplay.Core.Diagnostics;
using DualDisplay.Core.Discovery;
using DualDisplay.Core.Dlna;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;
using DualDisplay.Core.Video;
using QRCoder;

namespace DualDisplay.App;

/// <summary>Something the user can mirror: a whole monitor, or a single application window.</summary>
public sealed record ShareTarget(string Label, DisplayInfo? Display, WindowTarget? Window)
{
    public bool IsWindow => Window is not null;

    public static ShareTarget ForDisplay(DisplayInfo info, int number) => new(info.Label(number), info, null);
    public static ShareTarget ForWindow(WindowTarget window) => new($"Window · {window.Title}", null, window);
}

public sealed record QualityOption(string Label, int BitrateKbps, int? MaxFrameRate = null);

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    public const int MaxScreens = 2;
    private const int BaseFrameRate = 30;
    private const int HighFrameRate = 60;

    /// <summary>
    /// 60 fps on a hardware encoder (NVIDIA NVENC, Intel Quick Sync, AMD AMF), which handle it easily and give
    /// smoother motion and video; 30 fps on Media Foundation or software (libx264) so a weaker PC isn't overloaded.
    /// A quality preset (such as Slides / 30 fps or Low bandwidth) can also cap the rate at 30 fps for extra
    /// Wi-Fi headroom and twice the Cast Streaming jitter window.
    /// </summary>
    private int HardwareFrameRate => _codec is "h264_nvenc" or "h264_qsv" or "h264_amf" ? HighFrameRate : BaseFrameRate;
    private int FrameRate => _selectedQuality.MaxFrameRate is { } cap
        ? Math.Min(HardwareFrameRate, cap)
        : HardwareFrameRate;
    private const int PreviewWidth = 640;
    private static readonly TimeSpan DiscoveryWindow = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan AutoDiscoverGap = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PreviewInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan HealthPollInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReconnectFirstDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan ReconnectIdleFirstDelay = TimeSpan.FromMilliseconds(400);
    private static readonly TimeSpan ReconnectMaxDelay = TimeSpan.FromSeconds(15);

    /// <summary>A TV must be missing from this many scans in a row before it's dropped, so one missed scan doesn't make it flicker.</summary>
    private const int MissesBeforeDrop = 4;

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _healthTimer;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly SsdpDiscovery _ssdp = new();
    private readonly MdnsDiscovery _mdns = new();
    private readonly Dictionary<IPAddress, string> _deviceNames = [];
    private readonly Dictionary<string, int> _missCounts = [];
    private readonly Dictionary<string, Receiver> _latestReceivers = [];
    private readonly Dictionary<ReceiverItem, CancellationTokenSource> _reconnects = [];
    private readonly RememberedReceivers _remembered = new();
    private readonly AppSettings _settings = new();
    private readonly CancellationTokenSource _discoveryCts = new();
    private readonly SemaphoreSlim _rebuildGate = new(1, 1);
    private Task? _discoveryLoop;
    private readonly BrowserReceiverHost _host = new();
    private readonly MirrorEngine _engine;
    private string? _ffmpeg, _codec;
    private bool _searching, _isMirroring;
    private volatile bool _shuttingDown;
    private string _notice = "", _encoderText = "Checking the video encoder…", _viewerUrl = "", _nearbyAppleDevices = "";
    private ImageSource? _qrCode;
    private WriteableBitmap? _preview;
    private DateTime _lastPreview;
    private int _previewBusy;
    private IReadOnlyList<ShareTarget> _shareTargets = [];
    private ShareTarget? _selectedTarget;
    private int _captureWidth = 1920, _captureHeight = 1080;
    private QualityOption _selectedQuality;
    private bool _audioEnabled;
    private bool _isExtend;
    private bool _lockMode;

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _healthTimer = new DispatcherTimer(HealthPollInterval, DispatcherPriority.Background, (_, _) => PollStreamHealth(), dispatcher);
        _healthTimer.Stop();

        _engine = new MirrorEngine(CreateCapture, CreateEncoder, CreateAudioCapture, CreateAudioEncoder);
        _engine.SinkFailed += (sink, ex) => Ui(() => OnSinkFailed(sink, ex));
        _engine.FrameCaptured += OnFrameCaptured;

        _host.NameResolver = address => { lock (_deviceNames) return _deviceNames.GetValueOrDefault(address); };
        _host.ViewerJoined += viewer => Ui(() => AddViewer(viewer));
        _host.ViewerLeft += viewer => Ui(() => _ = RemoveViewerAsync(viewer));

        Qualities =
        [
            new("Balanced", 10000),
            new("Best quality", 16000),
            new("Slides / 30 fps", 6000, MaxFrameRate: 30),
            new("Low bandwidth", 5000, MaxFrameRate: 30),
        ];
        _selectedQuality = Qualities.FirstOrDefault(q => string.Equals(q.Label, _settings.QualityLabel, StringComparison.OrdinalIgnoreCase))
            ?? Qualities[0];
        _audioEnabled = _settings.AudioEnabled;
        _engine.AudioEnabled = _audioEnabled;
        _lockMode = _settings.LockMode;
        if (_lockMode) DisplayAwake.KeepAwake(true);

        _shareTargets = LoadShareTargets();
        _selectedTarget = _shareTargets.FirstOrDefault();
        if (_settings.IsExtend)
        {
            _isExtend = true;
            SelectExtendedTarget();
        }

        RefreshCommand = new RelayCommand(() => RefreshAsync(), () => !_searching);
        RescanTargetsCommand = new RelayCommand(RescanShareTargets);
        CopyUrlCommand = new RelayCommand(() => { if (!string.IsNullOrEmpty(ViewerUrl)) Clipboard.SetText(ViewerUrl); });
        FreezeCommand = new RelayCommand(ToggleFreeze, () => IsMirroring);
        BlackScreenCommand = new RelayCommand(ToggleBlackScreen, () => IsMirroring);
        GoLiveCommand = new RelayCommand(GoLive, () => IsMirroring && _engine.Output != OutputMode.Live);
        StartServiceCommand = new RelayCommand(StartServiceAsync, () => CanStartService);
    }

    public ObservableCollection<ReceiverItem> Receivers { get; } = [];
    public IReadOnlyList<ShareTarget> ShareTargets => _shareTargets;
    public IReadOnlyList<QualityOption> Qualities { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand RescanTargetsCommand { get; }
    public RelayCommand CopyUrlCommand { get; }
    public RelayCommand FreezeCommand { get; }
    public RelayCommand BlackScreenCommand { get; }
    public RelayCommand GoLiveCommand { get; }
    public RelayCommand StartServiceCommand { get; }

    public bool HasReceivers => Receivers.Count > 0;

    public string EmptyText => _searching
        ? "Looking for screens on your network…"
        : "No screens found yet. Turn on a smart TV or Chromecast on this network, or open the address below in a browser on your Mac or TV.";

    public bool IsMirroring { get => _isMirroring; private set => SetField(ref _isMirroring, value); }

    public string Headline => IsMirroring ? "Mirroring your screen" : "Ready to mirror";

    public string Subhead
    {
        get
        {
            var live = Receivers.Where(r => r.IsMirroring).Select(r => r.Name).ToList();
            return live.Count == 0
                ? $"Pick up to {MaxScreens} screens on the left and click Connect. Each one shows a copy of this PC's screen."
                : $"Showing this screen on {string.Join(" and ", live)}.";
        }
    }

    public string Notice { get => _notice; private set => SetField(ref _notice, value); }
    public string EncoderText { get => _encoderText; private set => SetField(ref _encoderText, value); }
    public string ViewerUrl { get => _viewerUrl; private set => SetField(ref _viewerUrl, value); }

    /// <summary>Apple devices (Macs, Apple TVs) found nearby that can't receive a cast directly, so they use the browser link.</summary>
    public string NearbyAppleDevices { get => _nearbyAppleDevices; private set { if (SetField(ref _nearbyAppleDevices, value)) OnPropertyChanged(nameof(HasNearbyAppleDevices)); } }
    public bool HasNearbyAppleDevices => _nearbyAppleDevices.Length > 0;
    public ImageSource? QrCode { get => _qrCode; private set => SetField(ref _qrCode, value); }
    public ImageSource? Preview => _preview;

    public ShareTarget? SelectedTarget
    {
        get => _selectedTarget;
        set { if (SetField(ref _selectedTarget, value)) ApplyLiveSettingChange("source"); }
    }

    public QualityOption SelectedQuality
    {
        get => _selectedQuality;
        set
        {
            if (!SetField(ref _selectedQuality, value)) return;
            _settings.QualityLabel = value.Label;
            _settings.Save();
            UpdateEncoderText();
            ApplyLiveSettingChange("quality");
        }
    }

    /// <summary>Marks app shutdown as underway so OS-terminated encoder exits don't log spurious errors.</summary>
    public void BeginShutdown() => _shuttingDown = true;

    private void UpdateEncoderText()
    {
        if (_ffmpeg is null) return;
        EncoderText = _codec is null ? "No working H.264 encoder" : $"Encoder: {FriendlyCodec(_codec)} · {FrameRate} fps";
    }

    private const string ExtendHint = "Extend is on: the screens show a separate desktop, not a copy of this one. Drag the window you want on the TVs (for example PowerPoint's presenter view puts the slides on the TVs and keeps your notes here).";
    private const string NoExtendHint = "To extend, this PC needs a second screen. If you ticked \"Set up an Extend virtual screen\" during setup, restart the PC once and it will appear. Otherwise re-run the installer and tick that box. Meanwhile the screens show a copy of this one.";

    /// <summary>
    /// Mirror shows a copy of this PC's screen on the TVs; Extend makes the TVs a separate desktop (the virtual
    /// screen added at setup, or a real second monitor) so you can put, say, slides on the TVs and notes here.
    /// </summary>
    public bool IsExtend
    {
        get => _isExtend;
        set
        {
            if (!SetField(ref _isExtend, value)) return;
            _settings.IsExtend = value;
            _settings.Save();
            OnPropertyChanged(nameof(IsMirrorMode));
            OnModeChanged();
        }
    }

    /// <summary>The other half of the Mirror/Extend toggle, so clicking "Mirror" turns Extend off.</summary>
    public bool IsMirrorMode { get => !_isExtend; set { if (value) IsExtend = false; } }

    private void OnModeChanged()
    {
        if (IsExtend) { SelectExtendedTarget(); return; }
        if (Notice is ExtendHint or NoExtendHint) Notice = "";
        var primary = _shareTargets.FirstOrDefault(t => t.Display is { IsPrimary: true });
        if (primary is not null) SelectedTarget = primary; // back to a copy of the main screen
    }

    /// <summary>Picks the extended desktop to cast: a non-primary monitor (the setup virtual screen, or a real second one).</summary>
    private void SelectExtendedTarget()
    {
        // Re-list displays so a virtual screen added since launch (or a monitor just plugged in) is seen.
        _shareTargets = LoadShareTargets();
        var extended = _shareTargets.FirstOrDefault(t => t.Display is { IsPrimary: false });

        // If a virtual/second monitor is installed but Windows left it disconnected ("Show only on 1"),
        // ask Windows to switch to Extend topology (same as Win+P -> Extend) and re-scan.
        if (extended is null)
        {
            var result = DisplayTopology.EnableExtend();
            DiagnosticLog.Info($"Extend mode requested Windows Extend topology (SetDisplayConfig={result}).");
            if (result == 0)
            {
                _shareTargets = LoadShareTargets();
                extended = _shareTargets.FirstOrDefault(t => t.Display is { IsPrimary: false });
            }
        }

        OnPropertyChanged(nameof(ShareTargets));

        var displaySummary = string.Join(", ", _shareTargets.Where(t => t.Display is not null).Select(t => t.Label));
        if (extended is not null)
        {
            DiagnosticLog.Info($"Extend selected '{extended.Label}' (attached displays: {displaySummary}).");
            SelectedTarget = extended;
            Notice = ExtendHint;
        }
        else
        {
            DiagnosticLog.Warn($"Extend could not find a second attached display (attached displays: {displaySummary}).");
            Notice = NoExtendHint; // leave the current source alone until a second screen appears
        }
    }

    /// <summary>Whether to also send this PC's sound to the screens (Chromecast, DLNA TVs and browser viewers).</summary>
    public bool AudioEnabled
    {
        get => _audioEnabled;
        set
        {
            if (!SetField(ref _audioEnabled, value)) return;
            _settings.AudioEnabled = value;
            _settings.Save();
            ApplyAudioChange();
        }
    }

    private void ApplyAudioChange()
    {
        _engine.AudioEnabled = AudioEnabled;
        if (IsMirroring) _ = RebuildStreamsAsync(AudioEnabled ? "Turning the sound on…" : "Turning the sound off…", "Couldn't change the sound");
    }

    /// <summary>
    /// When a setting changes mid-stream (the source, the quality, or flipping Mirror/Extend, which changes the
    /// source), rebuild the streams so it takes effect without the user reconnecting. Cast and DLNA TVs are
    /// reconnected rather than restarted in place: a restart rewinds the encoder's clock to zero, and because
    /// those TVs keep playing the same stream the timestamps jump backwards and the TV re-buffers for several
    /// seconds. A fresh connection starts a clean stream from zero — the same path as choosing the mode before
    /// connecting, which already works. Browser viewers handle the in-place restart themselves, so they just ride
    /// the engine restart.
    /// </summary>
    private void ApplyLiveSettingChange(string what)
    {
        if (!IsMirroring) return;
        _ = RebuildStreamsAsync($"Applying the new {what}…", $"Couldn't apply the new {what}");
    }

    private async Task RebuildStreamsAsync(string progressNotice, string failurePrefix)
    {
        await _rebuildGate.WaitAsync().ConfigureAwait(true);
        try
        {
            if (!IsMirroring || _discoveryCts.IsCancellationRequested) return;
            Notice = progressNotice;
            try
            {
                // Disconnect each TV first so it stops pulling the old timeline.
                var tvs = Receivers.Where(r => r.IsActive && r.Viewer is null).ToList();
                foreach (var item in tvs) await DisconnectAsync(item);

                // If any browser viewers are still connected, restart the engine once in place for them;
                // otherwise disconnecting all TVs already stopped the pipeline cleanly.
                if (_engine.IsRunning) await _engine.RestartAsync(_discoveryCts.Token);

                // Reconnect each TV once on the freshly configured pipeline.
                foreach (var item in tvs) await ConnectAsync(item);

                if (Notice == progressNotice) Notice = "";
            }
            catch (Exception ex)
            {
                DiagnosticLog.Warn(failurePrefix, ex);
                Notice = $"{failurePrefix}: {ex.Message}";
            }
            OnReceiversChanged();
        }
        finally
        {
            _rebuildGate.Release();
        }
    }

    // ---- Live output controls: freeze, black/logo screen, lock mode, one-tap Start Service (Batch 1) ----

    public bool IsFrozen => _engine.Output == OutputMode.Frozen;
    public bool IsBlackScreen => _engine.Output == OutputMode.Black;

    public string OutputStatus => _engine.Output switch
    {
        OutputMode.Frozen => "Output is frozen — the TVs are holding the last frame.",
        OutputMode.Black => "Showing the black/logo screen on the TVs.",
        _ => "",
    };

    /// <summary>Keeps the screen from sleeping during a service, and reminds the user how to silence Windows pop-ups.</summary>
    public bool LockMode
    {
        get => _lockMode;
        set
        {
            if (!SetField(ref _lockMode, value)) return;
            _settings.LockMode = value;
            _settings.Save();
            ApplyLockMode();
        }
    }

    public bool CanStartService => !_searching &&
        Receivers.Any(r => r.Viewer is null && _remembered.Contains(r.Receiver.Id) && r.State == ReceiverState.Ready);

    private void ToggleFreeze()
    {
        if (_engine.Output == OutputMode.Frozen) _engine.GoLive(); else _engine.Freeze();
        OnOutputChanged();
    }

    private void ToggleBlackScreen()
    {
        if (_engine.Output == OutputMode.Black) { _engine.GoLive(); OnOutputChanged(); return; }
        ShowBlackScreen();
    }

    private void ShowBlackScreen()
    {
        // Match the live capture size so the engine accepts the static frame on whatever source is selected.
        var width = _captureWidth;
        var height = _captureHeight;
        _engine.ShowStatic(StaticFrame.Build(width, height, _settings.LogoPath), width, height);
        OnOutputChanged();
    }

    private void GoLive()
    {
        _engine.GoLive();
        OnOutputChanged();
    }

    /// <summary>Lets the user pick a logo PNG shown centred on the black screen; applied immediately if it's showing.</summary>
    public void ChooseLogo(string? path)
    {
        _settings.LogoPath = path;
        _settings.Save();
        // Rebuild the black screen live if it's already showing; otherwise confirm so it's clear the logo was set
        // and where it appears (it only shows on the black screen, not over the live picture).
        var showing = _engine.Output == OutputMode.Black;
        if (showing) ShowBlackScreen();
        Notice = string.IsNullOrWhiteSpace(path)
            ? ""
            : showing ? "Logo updated on the black screen." : "Logo set. Tap \"Black screen\" to show it on the TVs.";
    }

    private void OnOutputChanged()
    {
        OnPropertyChanged(nameof(IsFrozen));
        OnPropertyChanged(nameof(IsBlackScreen));
        OnPropertyChanged(nameof(OutputStatus));
        GoLiveCommand.RaiseCanExecuteChanged();
    }

    private void ApplyLockMode()
    {
        DisplayAwake.KeepAwake(_lockMode);
        Notice = _lockMode
            ? "Lock mode on: the screen won't sleep during the service. Windows doesn't let an app hide other apps' pop-ups, so turn on Do Not Disturb (Focus Assist) in Windows to silence notifications."
            : "";
    }

    /// <summary>One click to bring the saved church TVs live, rather than connecting each by hand.</summary>
    private async Task StartServiceAsync()
    {
        var targets = Receivers
            .Where(r => r.Viewer is null && _remembered.Contains(r.Receiver.Id) && r.State == ReceiverState.Ready)
            .ToList();
        if (targets.Count == 0)
        {
            Notice = "Your saved screens aren't on the network yet. They'll connect on their own as soon as they appear.";
            return;
        }
        foreach (var item in targets)
        {
            if (Receivers.Count(r => r.IsActive) >= MaxScreens) break;
            await ConnectAsync(item);
        }
        OnReceiversChanged();
    }

    public async Task InitializeAsync()
    {
        _host.Start();
        UpdateViewerAddress();

        var refresh = RefreshAsync(_discoveryCts.Token);
        _ffmpeg = FfmpegLocator.FindFfmpeg();
        if (_ffmpeg is null)
        {
            EncoderText = "Video encoder missing";
            Notice = "ffmpeg.exe wasn't found next to Dual Display. Reinstall the app to fix this.";
            DiagnosticLog.Error("ffmpeg.exe was not found.");
        }
        else
        {
            _codec = await FfmpegLocator.PickCodecAsync(_ffmpeg, _discoveryCts.Token);
            EncoderText = _codec is null ? "No working H.264 encoder" : $"Encoder: {FriendlyCodec(_codec)} · {FrameRate} fps";
            if (_codec is null)
            {
                Notice = "ffmpeg couldn't encode video on this PC.";
                DiagnosticLog.Error($"No working H.264 codec found via {_ffmpeg}.");
            }
            else
            {
                DiagnosticLog.Info($"Selected video encoder '{_codec}' at {FrameRate} fps using {_ffmpeg}.");
            }
        }
        await refresh;
        _discoveryLoop = Task.Run(() => DiscoverLoopAsync(_discoveryCts.Token));
    }

    private void UpdateViewerAddress()
    {
        var currentUrl = _host.ViewerUrl.ToString();
        if (string.Equals(currentUrl, _viewerUrl, StringComparison.Ordinal)) return;
        ViewerUrl = currentUrl;
        QrCode = CreateQrCode(currentUrl);
    }

    /// <summary>
    /// Keeps looking for screens the whole time the app is open, so a TV switched on after startup
    /// (as the church TVs are) shows up on its own within a few seconds, with no Refresh click.
    /// </summary>
    private async Task DiscoverLoopAsync(CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                await Task.Delay(AutoDiscoverGap, cancellationToken).ConfigureAwait(false);
                await _dispatcher.InvokeAsync(() => RefreshAsync(cancellationToken)).Task.Unwrap().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                DiagnosticLog.Warn("Background discovery scan failed", ex);
            }
        }
    }

    /// <summary>Searches for DLNA TVs and Chromecasts, and for AirPlay names used to label browser viewers.</summary>
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        if (_searching || _discoveryCts.IsCancellationRequested) return;
        UpdateViewerAddress();
        SetSearching(true);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCts.Token, cancellationToken);
        try
        {
            var dlna = _ssdp.DiscoverAsync(DiscoveryWindow, linked.Token);
            var named = _mdns.DiscoverAsync(DiscoveryWindow, linked.Token);
            await Task.WhenAll(dlna, named).ContinueWith(_ => { }, CancellationToken.None);
            if (linked.IsCancellationRequested) return;

            if (named.IsCompletedSuccessfully)
            {
                lock (_deviceNames)
                    foreach (var device in named.Result) _deviceNames[device.Address] = device.Name;

                // Macs, Apple TVs and the like advertise AirPlay but can't be sent a cast (Apple blocks it), so
                // point the user at the browser link for them instead of silently leaving them out of the list.
                var apple = named.Result
                    .Where(d => d.Protocol == ReceiverProtocol.AirPlay)
                    .Select(d => d.Name.Replace(".local.", "", StringComparison.OrdinalIgnoreCase).TrimEnd('.'))
                    .Where(name => !string.IsNullOrWhiteSpace(name))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                NearbyAppleDevices = apple.Count == 0
                    ? ""
                    : $"Found nearby: {string.Join(", ", apple)}. Apple devices can't receive a cast directly — open the address above in a browser on them to mirror there.";
            }

            var tvs = (dlna.IsCompletedSuccessfully ? dlna.Result : [])
                .Concat(named.IsCompletedSuccessfully ? named.Result.Where(d => d.Protocol == ReceiverProtocol.GoogleCast) : [])
                .ToList();
            foreach (var tv in tvs) _latestReceivers[tv.Id] = tv; // keep the freshest address for auto-reconnect
            foreach (var tv in tvs.Where(tv => Receivers.All(r => r.Receiver.Id != tv.Id)))
                Receivers.Add(new ReceiverItem(tv, null, ToggleAsync));

            // Only prune when the scan actually ran: a failed scan returns no TVs but shouldn't drop everything.
            if (dlna.IsCompletedSuccessfully || named.IsCompletedSuccessfully)
            {
                var seen = tvs.Select(tv => tv.Id).ToHashSet(StringComparer.Ordinal);
                foreach (var item in Receivers.Where(r => r.Viewer is null && !r.IsActive).ToList())
                {
                    if (seen.Contains(item.Receiver.Id)) { _missCounts.Remove(item.Receiver.Id); continue; }
                    if (_missCounts.GetValueOrDefault(item.Receiver.Id) + 1 >= MissesBeforeDrop)
                    {
                        _missCounts.Remove(item.Receiver.Id);
                        Receivers.Remove(item);
                    }
                    else
                    {
                        _missCounts[item.Receiver.Id] = _missCounts.GetValueOrDefault(item.Receiver.Id) + 1;
                    }
                }
                AutoReconnectRemembered();
            }
        }
        finally
        {
            SetSearching(false);
            OnReceiversChanged();
        }
    }

    private void SetSearching(bool value)
    {
        _searching = value;
        RefreshCommand.RaiseCanExecuteChanged();
        StartServiceCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanStartService));
        OnPropertyChanged(nameof(EmptyText));
    }

    private void AddViewer(BrowserViewer viewer)
    {
        DiagnosticLog.Info($"Browser viewer joined: {viewer.Receiver}");
        Receivers.Add(new ReceiverItem(viewer.Receiver, viewer, ToggleAsync));
        OnReceiversChanged();
    }

    private async Task RemoveViewerAsync(BrowserViewer viewer)
    {
        var item = Receivers.FirstOrDefault(r => r.Viewer == viewer);
        if (item is null) return;
        DiagnosticLog.Info($"Browser viewer left: {viewer.Receiver}");
        Receivers.Remove(item);
        if (item.Sink is { } sink) await _engine.RemoveAsync(sink);
        OnReceiversChanged();
    }

    private async Task ToggleAsync(ReceiverItem item)
    {
        Notice = "";
        if (item.IsActive)
        {
            // The user deliberately turned this screen off, so stop auto-reconnecting it.
            if (item.Viewer is null) _remembered.Forget(item.Receiver.Id);
            await DisconnectAsync(item);
        }
        else await ConnectAsync(item);
        OnReceiversChanged();
    }

    /// <summary>Reconnects remembered TVs (e.g. the church's two) on their own as they're rediscovered.</summary>
    private void AutoReconnectRemembered()
    {
        if (_ffmpeg is null || _codec is null || _discoveryCts.IsCancellationRequested) return;
        foreach (var item in Receivers.ToList())
        {
            if (Receivers.Count(r => r.IsActive) >= MaxScreens) break;
            if (item.Viewer is not null || item.State != ReceiverState.Ready) continue;
            if (_remembered.Contains(item.Receiver.Id)) _ = ConnectAsync(item);
        }
    }

    private async Task ConnectAsync(ReceiverItem item)
    {
        if (Receivers.Count(r => r.IsActive) >= MaxScreens)
        {
            Notice = $"Dual Display mirrors to {MaxScreens} screens at a time. Disconnect one first.";
            return;
        }
        if (_ffmpeg is null || _codec is null)
        {
            Notice = "The video encoder isn't working, so mirroring can't start. Reinstall Dual Display.";
            return;
        }

        item.SetConnecting();
        OnReceiversChanged();
        var receiver = _latestReceivers.GetValueOrDefault(item.Receiver.Id) ?? item.Receiver;
        var sink = BuildSink(item, receiver);
        try
        {
            await Task.Run(() => _engine.AddAsync(sink, _discoveryCts.Token), _discoveryCts.Token);
            item.Sink = sink;
            item.SetMirroring();
            DiagnosticLog.Info($"Connected to receiver: {receiver}");
            if (item.Viewer is null) _remembered.Remember(item.Receiver.Id); // Reconnect this TV automatically next time.
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn($"Failed to connect to {receiver}", ex);
            await sink.DisposeAsync();
            item.SetFailed(FriendlyError(item, ex));
        }
    }

    private IReceiverSink BuildSink(ReceiverItem item, Receiver receiver) =>
        item.Viewer is { } viewer ? new BrowserSink(viewer)
        : receiver.Protocol == ReceiverProtocol.GoogleCast ? new CastSink(receiver, AudioEnabled)
        : new DlnaSink(receiver, _http, AudioEnabled);

    /// <summary>
    /// A TV dropped off the network mid-service: keep retrying quietly (with backoff) on its latest known address
    /// so it comes back on its own when it reappears, instead of the operator having to notice and reconnect.
    /// Browser viewers aren't retried here — the viewer page reconnects itself.
    /// </summary>
    private void StartReconnect(ReceiverItem item, string reason, TimeSpan? firstDelay = null)
    {
        if (item.Viewer is not null || _reconnects.ContainsKey(item) || _discoveryCts.IsCancellationRequested) return;
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_discoveryCts.Token);
        _reconnects[item] = cts;
        item.SetReconnecting(reason);
        OnReceiversChanged();
        _ = ReconnectLoopAsync(item, firstDelay ?? ReconnectFirstDelay, cts.Token);
    }

    private async Task ReconnectLoopAsync(ReceiverItem item, TimeSpan firstDelay, CancellationToken cancellationToken)
    {
        var delay = firstDelay;
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(delay, cancellationToken).ConfigureAwait(true);
                delay = TimeSpan.FromSeconds(Math.Min(ReconnectMaxDelay.TotalSeconds, Math.Max(ReconnectFirstDelay.TotalSeconds, delay.TotalSeconds * 2)));

                if (_ffmpeg is null || _codec is null) continue;
                if (Receivers.Count(r => r.IsActive && r != item) >= MaxScreens) continue; // another screen took the slot; wait

                var receiver = _latestReceivers.GetValueOrDefault(item.Receiver.Id) ?? item.Receiver;
                var sink = BuildSink(item, receiver);
                try
                {
                    await Task.Run(() => _engine.AddAsync(sink, cancellationToken), cancellationToken);
                    item.Sink = sink;
                    item.SetMirroring();
                    DiagnosticLog.Info($"Reconnected to receiver: {receiver}");
                    OnReceiversChanged();
                    return;
                }
                catch (Exception) when (!cancellationToken.IsCancellationRequested)
                {
                    await sink.DisposeAsync(); // still down; wait and try again
                }
            }
        }
        catch (OperationCanceledException) { /* user disconnected or app closing */ }
        finally
        {
            if (_reconnects.Remove(item, out var cts)) cts.Dispose();
        }
    }

    private void CancelReconnect(ReceiverItem item)
    {
        if (!_reconnects.Remove(item, out var cts)) return;
        cts.Cancel();
        cts.Dispose();
    }

    private async Task DisconnectAsync(ReceiverItem item)
    {
        CancelReconnect(item); // a deliberate disconnect ends any auto-reconnect in progress
        if (item.Sink is { } sink)
        {
            item.Sink = null;
            await Task.Run(() => _engine.RemoveAsync(sink));
            DiagnosticLog.Info($"Disconnected receiver: {item.Receiver}");
        }
        item.SetReady();
    }

    public async Task StopAllAsync()
    {
        foreach (var item in Receivers.Where(r => r.IsActive).ToList()) await DisconnectAsync(item);
        OnReceiversChanged();
    }

    private void OnSinkFailed(IReceiverSink sink, Exception ex)
    {
        var item = Receivers.FirstOrDefault(r => r.Sink == sink);
        if (item is null) return;
        item.Sink = null;
        DiagnosticLog.Warn($"Receiver stream dropped ({item.Receiver})", ex);

        // A TV that dropped mid-stream gets retried automatically; a closed browser page stays as a failure.
        if (item.Viewer is null)
        {
            if (ex is CastIdleInterruptedException)
            {
                Notice = $"{item.Name} switched to its screensaver or home screen — reconnecting automatically. Turn off Ambient Mode / Screensaver on that TV to stop this.";
                StartReconnect(item, FriendlyError(item, ex), ReconnectIdleFirstDelay);
            }
            else
            {
                StartReconnect(item, FriendlyError(item, ex));
            }
        }
        else
        {
            item.SetFailed(FriendlyError(item, ex));
            OnReceiversChanged();
        }
    }

    private void OnReceiversChanged()
    {
        IsMirroring = Receivers.Any(r => r.IsMirroring);
        if (IsMirroring && !_healthTimer.IsEnabled) _healthTimer.Start();
        else if (!IsMirroring && _healthTimer.IsEnabled) _healthTimer.Stop();

        // When nothing is mirroring any more, drop back to live so the next session doesn't start frozen or black.
        if (!IsMirroring && _engine.Output != OutputMode.Live) { _engine.GoLive(); OnOutputChanged(); }
        OnPropertyChanged(nameof(HasReceivers));
        OnPropertyChanged(nameof(Headline));
        OnPropertyChanged(nameof(Subhead));
        OnPropertyChanged(nameof(EmptyText));
        FreezeCommand.RaiseCanExecuteChanged();
        BlackScreenCommand.RaiseCanExecuteChanged();
        GoLiveCommand.RaiseCanExecuteChanged();
        StartServiceCommand.RaiseCanExecuteChanged();
        OnPropertyChanged(nameof(CanStartService));
    }

    private void PollStreamHealth()
    {
        if (_shuttingDown) return;
        foreach (var item in Receivers)
        {
            if (!item.IsMirroring || item.Sink is not IStreamHealthSource healthSource) continue;
            var snapshot = healthSource.SampleHealth();
            item.SetHealth(snapshot.Level, snapshot.Summary);
        }
    }

    private IScreenCapture CreateCapture() =>
        SelectedTarget?.Window is { } window && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362)
            ? new WindowCapture(window.Handle, FrameRate)
            : new DesktopDuplicationCapture(SelectedTarget?.Display, FrameRate);

    private IVideoEncoder CreateEncoder()
    {
        // HLS fallback and DLNA MPEG-TS benefit from 0.5 s keyframes; native Cast Streaming and browser viewers
        // recover fine on 1.0 s keyframes while cutting keyframe UDP bursts in half.
        var needsHalfSecondKeyFrames = _engine.Sinks.Any(s => s is DlnaSink or CastSink { UsingNativeStreaming: false });
        var keyFrameIntervalSeconds = needsHalfSecondKeyFrames ? 0.5 : 1.0;

        var encoder = new FfmpegEncoder(_ffmpeg!, _codec!, FrameRate, SelectedQuality.BitrateKbps,
            keyFrameIntervalSeconds: keyFrameIntervalSeconds);
        encoder.Failed += message =>
        {
            if (_shuttingDown) return;
            DiagnosticLog.Error($"Video encoder failed ({_codec}): {message}");
            Ui(() => Notice = $"The video encoder stopped: {message}");
        };
        return encoder;
    }

    private IAudioCapture CreateAudioCapture()
    {
        var capture = new SystemAudioCapture();
        // If the PC's sound can't be captured, say so instead of silently sending a silent track.
        capture.Failed += message =>
        {
            if (_shuttingDown) return;
            DiagnosticLog.Warn($"Audio capture unavailable: {message}");
            Ui(() => Notice = $"Sound isn't being sent: {message}");
        };
        return capture;
    }

    private IAudioEncoder CreateAudioEncoder()
    {
        var encoder = new FfmpegAacEncoder(_ffmpeg!);
        encoder.Failed += message =>
        {
            if (_shuttingDown) return;
            DiagnosticLog.Error($"Audio encoder failed: {message}");
            Ui(() => Notice = $"The audio encoder stopped: {message}");
        };
        return encoder;
    }

    /// <summary>Shrinks a few frames a second into the preview, off the UI thread.</summary>
    private void OnFrameCaptured(CapturedFrame frame)
    {
        // Track the live size so the black/logo screen is built to match whatever source (screen or window) is sharing.
        if (!frame.Pixels.IsEmpty && frame.Width > 0 && frame.Height > 0)
        {
            _captureWidth = frame.Width;
            _captureHeight = frame.Height;
        }
        var now = DateTime.UtcNow;
        if (now - _lastPreview < PreviewInterval || frame.Pixels.IsEmpty || frame.Width <= 0 || frame.Height <= 0) return;
        if (Interlocked.CompareExchange(ref _previewBusy, 1, 0) != 0) return; // UI is still painting the previous preview frame
        _lastPreview = now;

        var width = Math.Min(PreviewWidth, frame.Width);
        var height = Math.Max(1, frame.Height * width / frame.Width);
        var small = new byte[width * height * 4];
        var source = frame.Pixels.Span;
        for (var y = 0; y < height; y++)
        {
            var sourceRow = y * frame.Height / height * frame.Width;
            for (var x = 0; x < width; x++)
            {
                var from = (sourceRow + x * frame.Width / width) * 4;
                source.Slice(from, 4).CopyTo(small.AsSpan((y * width + x) * 4, 4));
            }
        }

        Ui(() =>
        {
            try
            {
                if (_preview is null || _preview.PixelWidth != width || _preview.PixelHeight != height)
                {
                    _preview = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                    OnPropertyChanged(nameof(Preview));
                }
                _preview.WritePixels(new Int32Rect(0, 0, width, height), small, width * 4, 0);
            }
            finally
            {
                Interlocked.Exchange(ref _previewBusy, 0);
            }
        });
    }

    /// <summary>Everything the user can mirror right now: each monitor, then each open window.</summary>
    private static IReadOnlyList<ShareTarget> LoadShareTargets()
    {
        var targets = new List<ShareTarget>();
        try
        {
            var displays = DesktopDuplicationCapture.ListDisplays();
            for (var i = 0; i < displays.Count; i++) targets.Add(ShareTarget.ForDisplay(displays[i], i + 1));
        }
        catch (Exception ex)
        {
            DiagnosticLog.Warn("Could not enumerate displays", ex);
        }

        if (OperatingSystem.IsWindowsVersionAtLeast(10, 0, 18362) && WindowCapture.IsSupported)
        {
            try
            {
                foreach (var window in WindowCapture.ListWindows()) targets.Add(ShareTarget.ForWindow(window));
            }
            catch (Exception ex)
            {
                DiagnosticLog.Warn("Could not enumerate windows", ex);
            }
        }
        return targets;
    }

    /// <summary>
    /// Rebuilds the share list so a window opened after launch (the lyrics or slides app) can be picked,
    /// keeping the current choice selected if it's still there.
    /// </summary>
    public void RescanShareTargets()
    {
        if (IsExtend) { SelectExtendedTarget(); return; } // in Extend, re-scanning looks for the second screen

        var current = _selectedTarget;
        _shareTargets = LoadShareTargets();
        OnPropertyChanged(nameof(ShareTargets));

        var match = current?.Window is { } w
            ? _shareTargets.FirstOrDefault(t => t.Window?.Handle == w.Handle)
            : _shareTargets.FirstOrDefault(t => Equals(t.Display, current?.Display));
        SelectedTarget = match ?? _shareTargets.FirstOrDefault();
    }

    private static ImageSource CreateQrCode(string text)
    {
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
        var png = new PngByteQRCode(data).GetGraphic(8);
        var image = new BitmapImage();
        image.BeginInit();
        image.CacheOption = BitmapCacheOption.OnLoad;
        image.StreamSource = new MemoryStream(png);
        image.EndInit();
        image.Freeze();
        return image;
    }

    private static string FriendlyCodec(string codec) => codec switch
    {
        "h264_nvenc" => "NVIDIA graphics",
        "h264_qsv" => "Intel graphics",
        "h264_amf" => "AMD graphics",
        "h264_mf" => "Windows Media Foundation",
        "libx264" => "software",
        _ => codec,
    };

    private static string FriendlyError(ReceiverItem item, Exception ex) => ex switch
    {
        HttpRequestException or TaskCanceledException or TimeoutException or System.Net.Sockets.SocketException => $"The TV didn't respond: {ex.Message}",
        IOException when item.Viewer is not null => "The browser page was closed",
        System.Security.Authentication.AuthenticationException => "Couldn't open a secure connection to the Chromecast",
        _ => ex.Message,
    };

    private void Ui(Action action) => _dispatcher.BeginInvoke(action);

    public async ValueTask DisposeAsync()
    {
        _shuttingDown = true;
        _healthTimer.Stop();
        _discoveryCts.Cancel();
        foreach (var item in _reconnects.Keys.ToList()) CancelReconnect(item);
        DisplayAwake.KeepAwake(false);

        // Stop mirroring and close encoders/receivers FIRST so a running discovery scan never delays Chromecast/DLNA STOP.
        await _engine.DisposeAsync().ConfigureAwait(false);
        await _host.DisposeAsync().ConfigureAwait(false);

        if (_discoveryLoop is not null)
        {
            try { await _discoveryLoop.ConfigureAwait(false); }
            catch (OperationCanceledException) { }
        }
        _rebuildGate.Dispose();
        _discoveryCts.Dispose();
        _ssdp.Dispose();
        _http.Dispose();
    }
}
