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
using DualDisplay.Core.Discovery;
using DualDisplay.Core.Dlna;
using DualDisplay.Core.Pipeline;
using DualDisplay.Core.Receivers;
using DualDisplay.Core.Video;
using QRCoder;

namespace DualDisplay.App;

public sealed record DisplayOption(string Label, DisplayInfo Info);

public sealed record QualityOption(string Label, int BitrateKbps);

public sealed class MainViewModel : ObservableObject, IAsyncDisposable
{
    public const int MaxScreens = 2;
    private const int FrameRate = 30;
    private const int PreviewWidth = 640;
    private static readonly TimeSpan DiscoveryWindow = TimeSpan.FromSeconds(4);
    private static readonly TimeSpan AutoDiscoverGap = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PreviewInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>A TV must be missing from this many scans in a row before it's dropped, so one missed scan doesn't make it flicker.</summary>
    private const int MissesBeforeDrop = 4;

    private readonly Dispatcher _dispatcher;
    private readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(5) };
    private readonly SsdpDiscovery _ssdp = new();
    private readonly MdnsDiscovery _mdns = new();
    private readonly Dictionary<IPAddress, string> _deviceNames = [];
    private readonly Dictionary<string, int> _missCounts = [];
    private readonly RememberedReceivers _remembered = new();
    private readonly CancellationTokenSource _discoveryCts = new();
    private Task? _discoveryLoop;
    private readonly BrowserReceiverHost _host = new();
    private readonly MirrorEngine _engine;
    private string? _ffmpeg, _codec;
    private bool _searching, _isMirroring;
    private string _notice = "", _encoderText = "Checking the video encoder…", _viewerUrl = "", _nearbyAppleDevices = "";
    private ImageSource? _qrCode;
    private WriteableBitmap? _preview;
    private DateTime _lastPreview;
    private DisplayOption? _selectedDisplay;
    private QualityOption _selectedQuality;
    private bool _audioEnabled;

    public MainViewModel(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _engine = new MirrorEngine(CreateCapture, CreateEncoder, CreateAudioCapture, CreateAudioEncoder);
        _engine.SinkFailed += (sink, ex) => Ui(() => OnSinkFailed(sink, ex));
        _engine.FrameCaptured += OnFrameCaptured;

        _host.NameResolver = address => { lock (_deviceNames) return _deviceNames.GetValueOrDefault(address); };
        _host.ViewerJoined += viewer => Ui(() => AddViewer(viewer));
        _host.ViewerLeft += viewer => Ui(() => _ = RemoveViewerAsync(viewer));

        Qualities = [new("Balanced", 10000), new("Best quality", 16000), new("Low bandwidth", 5000)];
        _selectedQuality = Qualities[0];
        Displays = LoadDisplays();
        _selectedDisplay = Displays.FirstOrDefault();

        RefreshCommand = new RelayCommand(RefreshAsync, () => !_searching);
        CopyUrlCommand = new RelayCommand(() => Clipboard.SetText(ViewerUrl));
    }

    public ObservableCollection<ReceiverItem> Receivers { get; } = [];
    public IReadOnlyList<DisplayOption> Displays { get; }
    public IReadOnlyList<QualityOption> Qualities { get; }
    public RelayCommand RefreshCommand { get; }
    public RelayCommand CopyUrlCommand { get; }

    public bool HasReceivers => Receivers.Count > 0;

    public string EmptyText => _searching
        ? "Looking for screens on your network…"
        : "No screens found yet. Turn on a smart TV or Chromecast on this network, or open the address below in a browser on your Mac or TV.";

    public bool IsMirroring { get => _isMirroring; private set { if (SetField(ref _isMirroring, value)) OnPropertyChanged(nameof(CanChangeSettings)); } }

    public bool CanChangeSettings => !Receivers.Any(r => r.IsActive);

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

    public DisplayOption? SelectedDisplay { get => _selectedDisplay; set { if (SetField(ref _selectedDisplay, value)) ApplyLiveSettingChange("screen"); } }
    public QualityOption SelectedQuality { get => _selectedQuality; set { if (SetField(ref _selectedQuality, value)) ApplyLiveSettingChange("quality"); } }

    /// <summary>Whether to also send this PC's sound to the screens (Chromecast, DLNA TVs and browser viewers).</summary>
    public bool AudioEnabled { get => _audioEnabled; set { if (SetField(ref _audioEnabled, value)) ApplyAudioChange(); } }

    private void ApplyAudioChange()
    {
        _engine.AudioEnabled = AudioEnabled;
        if (IsMirroring) _ = ReapplyAudioAsync();
    }

    /// <summary>Rebuilds the TV streams with or without the soundtrack when audio is toggled mid-mirror.</summary>
    private async Task ReapplyAudioAsync()
    {
        Notice = AudioEnabled ? "Turning the sound on…" : "Turning the sound off…";
        try
        {
            // The soundtrack is muxed into each TV's own stream, so reconnect the TVs to rebuild it.
            foreach (var item in Receivers.Where(r => r.IsActive && r.Viewer is null).ToList())
            {
                await DisconnectAsync(item);
                await ConnectAsync(item);
            }
            await _engine.RestartAsync(); // make sure the engine's audio capture matches, even if only a browser viewer is left.
            if (Notice.StartsWith("Turning the sound", StringComparison.Ordinal)) Notice = "";
        }
        catch (Exception ex)
        {
            Notice = $"Couldn't change the sound: {ex.Message}";
        }
        OnReceiversChanged();
    }

    /// <summary>When a setting changes mid-stream, rebuild the pipeline so it takes effect without the user reconnecting.</summary>
    private void ApplyLiveSettingChange(string what)
    {
        if (!IsMirroring) return;
        Notice = $"Applying the new {what}…";
        _ = Task.Run(async () =>
        {
            try
            {
                await _engine.RestartAsync();
                Ui(() => { if (Notice == $"Applying the new {what}…") Notice = ""; });
            }
            catch (Exception ex)
            {
                Ui(() => Notice = $"Couldn't apply the new {what}: {ex.Message}");
            }
        });
    }

    public async Task InitializeAsync()
    {
        _host.Start();
        ViewerUrl = _host.ViewerUrl.ToString();
        QrCode = CreateQrCode(ViewerUrl);

        var refresh = RefreshAsync();
        _ffmpeg = FfmpegLocator.FindFfmpeg();
        if (_ffmpeg is null)
        {
            EncoderText = "Video encoder missing";
            Notice = "ffmpeg.exe wasn't found next to Dual Display. Reinstall the app to fix this.";
        }
        else
        {
            _codec = await FfmpegLocator.PickCodecAsync(_ffmpeg);
            EncoderText = _codec is null ? "No working H.264 encoder" : $"Encoder: {FriendlyCodec(_codec)} · {FrameRate} fps";
            if (_codec is null) Notice = "ffmpeg couldn't encode video on this PC.";
        }
        await refresh;
        _discoveryLoop = Task.Run(() => DiscoverLoopAsync(_discoveryCts.Token));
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
                await _dispatcher.InvokeAsync(RefreshAsync).Task.Unwrap().ConfigureAwait(false);
            }
            catch (OperationCanceledException) { return; }
            catch (Exception) { /* a single failed scan is not worth stopping discovery over */ }
        }
    }

    /// <summary>Searches for DLNA TVs and Chromecasts, and for AirPlay names used to label browser viewers.</summary>
    public async Task RefreshAsync()
    {
        if (_searching) return;
        SetSearching(true);
        try
        {
            var dlna = _ssdp.DiscoverAsync(DiscoveryWindow);
            var named = _mdns.DiscoverAsync(DiscoveryWindow);
            await Task.WhenAll(dlna, named).ContinueWith(_ => { });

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
        OnPropertyChanged(nameof(EmptyText));
    }

    private void AddViewer(BrowserViewer viewer)
    {
        Receivers.Add(new ReceiverItem(viewer.Receiver, viewer, ToggleAsync));
        OnReceiversChanged();
    }

    private async Task RemoveViewerAsync(BrowserViewer viewer)
    {
        var item = Receivers.FirstOrDefault(r => r.Viewer == viewer);
        if (item is null) return;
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
        if (_ffmpeg is null || _codec is null) return;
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
        IReceiverSink sink = item.Viewer is { } viewer ? new BrowserSink(viewer)
            : item.Receiver.Protocol == ReceiverProtocol.GoogleCast ? new CastSink(item.Receiver, AudioEnabled)
            : new DlnaSink(item.Receiver, _http, AudioEnabled);
        try
        {
            await Task.Run(() => _engine.AddAsync(sink));
            item.Sink = sink;
            item.SetMirroring();
            if (item.Viewer is null) _remembered.Remember(item.Receiver.Id); // Reconnect this TV automatically next time.
        }
        catch (Exception ex)
        {
            await sink.DisposeAsync();
            item.SetFailed(FriendlyError(item, ex));
        }
    }

    private async Task DisconnectAsync(ReceiverItem item)
    {
        if (item.Sink is { } sink)
        {
            item.Sink = null;
            await Task.Run(() => _engine.RemoveAsync(sink));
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
        item.SetFailed(FriendlyError(item, ex));
        OnReceiversChanged();
    }

    private void OnReceiversChanged()
    {
        IsMirroring = Receivers.Any(r => r.IsMirroring);
        OnPropertyChanged(nameof(HasReceivers));
        OnPropertyChanged(nameof(CanChangeSettings));
        OnPropertyChanged(nameof(Headline));
        OnPropertyChanged(nameof(Subhead));
        OnPropertyChanged(nameof(EmptyText));
    }

    private IScreenCapture CreateCapture() => new DesktopDuplicationCapture(SelectedDisplay?.Info, FrameRate);

    private IVideoEncoder CreateEncoder()
    {
        var encoder = new FfmpegEncoder(_ffmpeg!, _codec!, FrameRate, SelectedQuality.BitrateKbps);
        encoder.Failed += message => Ui(() => Notice = $"The video encoder stopped: {message}");
        return encoder;
    }

    private IAudioCapture CreateAudioCapture()
    {
        var capture = new SystemAudioCapture();
        // If the PC's sound can't be captured, say so instead of silently sending a silent track.
        capture.Failed += message => Ui(() => Notice = $"Sound isn't being sent: {message}");
        return capture;
    }

    private IAudioEncoder CreateAudioEncoder()
    {
        var encoder = new FfmpegAacEncoder(_ffmpeg!);
        encoder.Failed += message => Ui(() => Notice = $"The audio encoder stopped: {message}");
        return encoder;
    }

    /// <summary>Shrinks a few frames a second into the preview, off the UI thread.</summary>
    private void OnFrameCaptured(CapturedFrame frame)
    {
        var now = DateTime.UtcNow;
        if (now - _lastPreview < PreviewInterval || frame.Pixels.IsEmpty) return;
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
            if (_preview is null || _preview.PixelWidth != width || _preview.PixelHeight != height)
            {
                _preview = new WriteableBitmap(width, height, 96, 96, PixelFormats.Bgr32, null);
                OnPropertyChanged(nameof(Preview));
            }
            _preview.WritePixels(new Int32Rect(0, 0, width, height), small, width * 4, 0);
        });
    }

    private static IReadOnlyList<DisplayOption> LoadDisplays()
    {
        try
        {
            return DesktopDuplicationCapture.ListDisplays().Select((d, i) => new DisplayOption(d.Label(i + 1), d)).ToList();
        }
        catch (Exception)
        {
            return [];
        }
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
        _discoveryCts.Cancel();
        if (_discoveryLoop is not null) await _discoveryLoop.ConfigureAwait(false);
        await _engine.DisposeAsync();
        await _host.DisposeAsync();
        _discoveryCts.Dispose();
        _ssdp.Dispose();
        _http.Dispose();
    }
}
