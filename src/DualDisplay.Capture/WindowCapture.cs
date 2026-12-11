using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using DualDisplay.Core.Pipeline;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Windows.Foundation;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using WinRT;
using static Vortice.Direct3D11.D3D11;

namespace DualDisplay.Capture;

/// <summary>A top-level window that can be captured with Windows.Graphics.Capture.</summary>
public sealed record WindowTarget(nint Handle, string Title);

/// <summary>
/// Captures a single window with the Windows.Graphics.Capture (WGC) WinRT API and emits BGRA frames
/// at a steady rate. WGC only delivers a surface when the window redraws, so (like the desktop
/// duplication path) a background thread repeats the last captured image at a constant frame rate:
/// encoders and TVs expect a steady cadence.
/// </summary>
[SupportedOSPlatform("windows10.0.18362.0")]
public sealed class WindowCapture : IScreenCapture
{
    // WinRT / DXGI interop IIDs.
    private static readonly Guid IGraphicsCaptureItemIid = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid ID3D11Texture2DIid = new("6F15AAF2-D208-4E89-9AB4-489535D34F9C");

    private const string GraphicsCaptureItemClassName = "Windows.Graphics.Capture.GraphicsCaptureItem";
    private const int BufferCount = 2;
    private const DirectXPixelFormat PixelFormat = DirectXPixelFormat.B8G8R8A8UIntNormalized;

    private readonly nint _windowHandle;
    private readonly TimeSpan _frameInterval;

    private readonly object _sync = new();
    private byte[] _latest = [];   // Most recent captured image (written by the pool thread).
    private byte[] _emitA = [], _emitB = []; // Double-buffered stable snapshots handed to subscribers.
    private int _activeEmit;
    private int _latestWidth, _latestHeight;
    private int _emitWidth, _emitHeight;
    private bool _hasImage;
    private bool _dirty;

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private ID3D11Texture2D? _staging;
    private int _texWidth, _texHeight;

    private IDirect3DDevice? _rtDevice;
    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;

    private Thread? _thread;
    private volatile bool _running;

    public WindowCapture(nint windowHandle, int frameRate = 30)
    {
        _windowHandle = windowHandle;
        if (frameRate <= 0) frameRate = 30;
        _frameInterval = TimeSpan.FromSeconds(1.0 / frameRate);
    }

    public event Action<CapturedFrame>? FrameArrived;

    /// <summary>Whether this machine supports Windows.Graphics.Capture at all.</summary>
    public static bool IsSupported
    {
        get
        {
            try { return GraphicsCaptureSession.IsSupported(); }
            catch { return false; }
        }
    }

    public void Start()
    {
        if (_running) return;

        if (_windowHandle == 0)
            throw new InvalidOperationException("No window handle was given to capture.");
        if (!IsSupported)
            throw new InvalidOperationException("Windows.Graphics.Capture is not supported on this system.");

        try
        {
            // A BGRA-capable D3D11 device; fall back to the software (WARP) renderer if the GPU path fails.
            var result = D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
                [FeatureLevel.Level_11_0], out _device);
            if (result.Failure || _device is null)
                D3D11CreateDevice(null, DriverType.Warp, DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_0], out _device).CheckError();
            _context = _device!.ImmediateContext;

            // Wrap the Vortice ID3D11Device as a WinRT IDirect3DDevice via the DXGI device.
            using (var dxgiDevice = _device.QueryInterface<IDXGIDevice>())
            {
                CreateDirect3D11DeviceFromDXGIDevice(dxgiDevice.NativePointer, out var devicePtr);
                try { _rtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(devicePtr); }
                finally { if (devicePtr != 0) Marshal.Release(devicePtr); }
            }

            _item = CreateItemForWindow(_windowHandle);
            var size = _item.Size;
            _texWidth = size.Width;
            _texHeight = size.Height;
            if (_texWidth <= 0) _texWidth = 1;
            if (_texHeight <= 0) _texHeight = 1;
            CreateStaging(_texWidth, _texHeight);

            _framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(_rtDevice!, PixelFormat, BufferCount,
                new SizeInt32 { Width = _texWidth, Height = _texHeight });
            _framePool.FrameArrived += OnPoolFrameArrived;

            _session = _framePool.CreateCaptureSession(_item);
            _session.StartCapture();
        }
        catch (Exception ex)
        {
            CleanUp();
            throw new InvalidOperationException(
                $"Could not start capturing window 0x{_windowHandle:X}. The window may have closed or be uncapturable.", ex);
        }

        _running = true;
        _thread = new Thread(EmitLoop) { IsBackground = true, Name = "WindowCapture" };
        _thread.Start();
    }

    /// <summary>Builds the GraphicsCaptureItem for an HWND through the WGC interop activation factory.</summary>
    private static GraphicsCaptureItem CreateItemForWindow(nint hwnd)
    {
        var hstring = nint.Zero;
        try
        {
            Marshal.ThrowExceptionForHR(
                WindowsCreateString(GraphicsCaptureItemClassName, GraphicsCaptureItemClassName.Length, out hstring));

            var interopIid = typeof(IGraphicsCaptureItemInterop).GUID;
            Marshal.ThrowExceptionForHR(RoGetActivationFactory(hstring, ref interopIid, out var factoryPtr));
            try
            {
                var interop = (IGraphicsCaptureItemInterop)Marshal.GetObjectForIUnknown(factoryPtr);
                var itemIid = IGraphicsCaptureItemIid;
                var itemPtr = interop.CreateForWindow(hwnd, ref itemIid);
                try { return MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemPtr); }
                finally { if (itemPtr != 0) Marshal.Release(itemPtr); }
            }
            finally { if (factoryPtr != 0) Marshal.Release(factoryPtr); }
        }
        finally { if (hstring != 0) WindowsDeleteString(hstring); }
    }

    private void CreateStaging(int width, int height)
    {
        _staging?.Dispose();
        _staging = _device!.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            BindFlags = BindFlags.None,
        });
    }

    /// <summary>Runs on a frame-pool thread each time the window produces a new surface.</summary>
    private void OnPoolFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        try
        {
            using var frame = sender.TryGetNextFrame();
            if (frame is null) return;

            var size = frame.ContentSize;
            int w = size.Width, h = size.Height;
            if (w <= 0 || h <= 0) return;

            // The window was resized: resize the staging texture and the pool buffers, then wait for the next frame.
            if (w != _texWidth || h != _texHeight)
            {
                _texWidth = w;
                _texHeight = h;
                CreateStaging(w, h);
                sender.Recreate(_rtDevice!, PixelFormat, BufferCount, new SizeInt32 { Width = w, Height = h });
                return;
            }

            // Pull the ID3D11Texture2D out of the WinRT surface via the DXGI interop interface.
            var access = frame.Surface.As<IDirect3DDxgiInterfaceAccess>();
            var texIid = ID3D11Texture2DIid;
            var texPtr = access.GetInterface(ref texIid);
            using var texture = new ID3D11Texture2D(texPtr);

            _context!.CopyResource(_staging!, texture);

            var mapped = _context.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                lock (_sync)
                {
                    var rowBytes = w * 4;
                    var total = rowBytes * h;
                    if (_latest.Length != total) _latest = new byte[total];
                    if (mapped.RowPitch == rowBytes)
                    {
                        Marshal.Copy(mapped.DataPointer, _latest, 0, total);
                    }
                    else
                    {
                        for (var y = 0; y < h; y++)
                            Marshal.Copy(mapped.DataPointer + y * (nint)mapped.RowPitch, _latest, y * rowBytes, rowBytes);
                    }
                    _latestWidth = w;
                    _latestHeight = h;
                    _hasImage = true;
                    _dirty = true;
                }
            }
            finally
            {
                _context.Unmap(_staging!, 0);
            }
        }
        catch
        {
            // Transient failures (device lost, surface gone during a resize) are ignored;
            // the emit thread keeps repeating the last good frame.
        }
    }

    /// <summary>Raises FrameArrived at a steady rate, repeating the last captured image when the window is still.</summary>
    private void EmitLoop()
    {
        var clock = Stopwatch.StartNew();
        var nextTick = TimeSpan.Zero;

        while (_running)
        {
            var wait = nextTick - clock.Elapsed;
            if (wait > TimeSpan.Zero)
                Thread.Sleep(wait);
            else if (!_hasImage)
                Thread.Sleep(5); // Nothing captured yet; don't busy-wait.

            if (!_running) break;
            if (clock.Elapsed < nextTick) continue;

            byte[]? snapshot = null;
            int w = 0, h = 0;
            lock (_sync)
            {
                if (_hasImage)
                {
                    if (_dirty)
                    {
                        _activeEmit ^= 1;
                        _emitWidth = _latestWidth;
                        _emitHeight = _latestHeight;
                        var total = _emitWidth * _emitHeight * 4;
                        ref var target = ref (_activeEmit == 0 ? ref _emitA : ref _emitB);
                        if (target.Length != total) target = new byte[total];
                        Array.Copy(_latest, target, total);
                        _dirty = false;
                    }
                    w = _emitWidth;
                    h = _emitHeight;
                    snapshot = _activeEmit == 0 ? _emitA : _emitB;
                }
            }

            if (snapshot is null) continue; // Don't raise until at least one real frame has been captured.

            nextTick += _frameInterval;
            if (nextTick < clock.Elapsed) nextTick = clock.Elapsed + _frameInterval; // Fell behind; don't burst.

            FrameArrived?.Invoke(new CapturedFrame(w, h, clock.Elapsed, nint.Zero, snapshot));
        }
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join();
        _thread = null;
        CleanUp();
    }

    private void CleanUp()
    {
        if (_framePool is not null) _framePool.FrameArrived -= OnPoolFrameArrived;
        (_session as IDisposable)?.Dispose();
        _session = null;
        (_framePool as IDisposable)?.Dispose();
        _framePool = null;
        _item = null;
        _staging?.Dispose();
        _staging = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        (_rtDevice as IDisposable)?.Dispose();
        _rtDevice = null;

        lock (_sync)
        {
            _hasImage = false;
            _latestWidth = _latestHeight = 0;
            _texWidth = _texHeight = 0;
        }
    }

    public void Dispose() => Stop();

    /// <summary>Lists visible, titled, non-cloaked top-level windows, ordered by title.</summary>
    public static IReadOnlyList<WindowTarget> ListWindows()
    {
        var windows = new List<WindowTarget>();

        // Keep the delegate rooted for the (synchronous) duration of EnumWindows.
        EnumWindowsProc callback = (hwnd, _) =>
        {
            if (!IsWindowVisible(hwnd)) return true;

            var length = GetWindowTextLengthW(hwnd);
            if (length <= 0) return true;

            var buffer = new StringBuilder(length + 1);
            if (GetWindowTextW(hwnd, buffer, buffer.Capacity) == 0) return true;
            var title = buffer.ToString();
            if (string.IsNullOrWhiteSpace(title)) return true;

            // Skip tool windows (floating palettes, tooltips, etc.).
            var exStyle = (long)GetWindowLongPtrW(hwnd, GWL_EXSTYLE);
            if ((exStyle & WS_EX_TOOLWINDOW) != 0) return true;

            // Skip zero-size windows.
            if (!GetWindowRect(hwnd, out var rect)) return true;
            if (rect.Right - rect.Left <= 0 || rect.Bottom - rect.Top <= 0) return true;

            // Skip cloaked windows (e.g. background UWP apps on other virtual desktops).
            if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out var cloaked, sizeof(int)) == 0 && cloaked != 0)
                return true;

            windows.Add(new WindowTarget(hwnd, title));
            return true;
        };

        EnumWindows(callback, nint.Zero);
        GC.KeepAlive(callback);

        return windows.OrderBy(w => w.Title, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    // ---- WinRT / DXGI interop ---------------------------------------------------------------

    [ComImport]
    [Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IGraphicsCaptureItemInterop
    {
        nint CreateForWindow([In] nint window, [In] ref Guid iid);
        nint CreateForMonitor([In] nint monitor, [In] ref Guid iid);
    }

    [ComImport]
    [Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IDirect3DDxgiInterfaceAccess
    {
        nint GetInterface([In] ref Guid iid);
    }

    [DllImport("d3d11.dll", EntryPoint = "CreateDirect3D11DeviceFromDXGIDevice", PreserveSig = false)]
    private static extern void CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int RoGetActivationFactory(nint activatableClassId, [In] ref Guid iid, out nint factory);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsCreateString(
        [MarshalAs(UnmanagedType.LPWStr)] string sourceString, int length, out nint hstring);

    [DllImport("combase.dll", PreserveSig = true)]
    private static extern int WindowsDeleteString(nint hstring);

    // ---- user32 / dwmapi window enumeration -------------------------------------------------

    private const int GWL_EXSTYLE = -20;
    private const long WS_EX_TOOLWINDOW = 0x00000080;
    private const int DWMWA_CLOAKED = 14;

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextW(nint hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int GetWindowTextLengthW(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("dwmapi.dll", PreserveSig = true)]
    private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
}
