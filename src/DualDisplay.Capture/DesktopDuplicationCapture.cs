using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DualDisplay.Core.Pipeline;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;

namespace DualDisplay.Capture;

/// <summary>A monitor that can be captured: which GPU it hangs off and its position on that GPU.</summary>
public sealed record DisplayInfo(int AdapterIndex, int OutputIndex, string DeviceName, int Width, int Height, bool IsPrimary)
{
    /// <summary>"Display 1 · 2560 × 1440 (main)"</summary>
    public string Label(int number) => $"Display {number} · {Width} × {Height}{(IsPrimary ? " (main)" : "")}";
}

/// <summary>
/// Captures one monitor with DXGI Desktop Duplication and emits frames at a steady rate.
/// Desktop Duplication only reports changes, so when the screen is still the last image is repeated:
/// encoders and TVs expect a constant frame rate.
/// </summary>
[SupportedOSPlatform("windows8.0")]
public sealed class DesktopDuplicationCapture : IScreenCapture
{
    private static readonly TimeSpan RecoverRetryDelay = TimeSpan.FromMilliseconds(250);

    private readonly DisplayInfo? _display;
    private readonly TimeSpan _frameInterval;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _staging;
    private byte[] _pixelsA = [], _pixelsB = [];
    private int _activeBuffer;
    private int _width, _height;
    private bool _hasImage;
    private bool _dirty;
    private Thread? _thread;
    private volatile bool _running;

    /// <param name="display">The monitor to capture; null for the main display.</param>
    public DesktopDuplicationCapture(DisplayInfo? display = null, int frameRate = 30)
    {
        _display = display;
        _frameInterval = TimeSpan.FromSeconds(1.0 / Math.Max(1, frameRate));
    }

    public event Action<CapturedFrame>? FrameArrived;

    /// <summary>Lists every monitor on every GPU, main display first.</summary>
    public static IReadOnlyList<DisplayInfo> ListDisplays()
    {
        var displays = new List<DisplayInfo>();
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out var adapter).Success; a++)
        {
            using (adapter)
            {
                for (uint o = 0; adapter.EnumOutputs(o, out var output).Success; o++)
                {
                    using (output)
                    {
                        var desc = output.Description;
                        if (!desc.AttachedToDesktop) continue;
                        var bounds = desc.DesktopCoordinates;
                        var isPrimary = bounds.Left == 0 && bounds.Top == 0;
                        displays.Add(new DisplayInfo((int)a, (int)o, desc.DeviceName, bounds.Right - bounds.Left, bounds.Bottom - bounds.Top, isPrimary));
                    }
                }
            }
        }
        return displays.OrderByDescending(d => d.IsPrimary).ToList();
    }

    public void Start()
    {
        if (_running) return;

        var display = _display ?? ListDisplays().FirstOrDefault()
            ?? throw new InvalidOperationException("No display was found to capture.");

        using (var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>())
        {
            factory.EnumAdapters1((uint)display.AdapterIndex, out var adapter).CheckError();
            using (adapter)
            {
                // The device must live on the GPU that drives the monitor (matters on laptops with two GPUs).
                D3D11CreateDevice(adapter, DriverType.Unknown, DeviceCreationFlags.BgraSupport,
                    [FeatureLevel.Level_11_0], out _device).CheckError();
            }
        }
        _context = _device!.ImmediateContext;
        Duplicate(display);

        _running = true;
        _thread = new Thread(() => CaptureLoop(display)) { IsBackground = true, Name = "DesktopDuplication" };
        _thread.Start();
    }

    /// <summary>(Re)creates the duplication and, if the resolution changed, the CPU readback texture.</summary>
    private void Duplicate(DisplayInfo display)
    {
        _duplication?.Dispose();
        _duplication = null;

        using var dxgiDevice = _device!.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        adapter.EnumOutputs((uint)display.OutputIndex, out var output).CheckError();
        using (output)
        using (var output1 = output.QueryInterface<IDXGIOutput1>())
        {
            _duplication = output1.DuplicateOutput(_device);
        }

        var mode = _duplication.Description.ModeDescription;
        if (_staging is not null && mode.Width == _width && mode.Height == _height) return;

        _staging?.Dispose();
        _width = (int)mode.Width;
        _height = (int)mode.Height;
        _staging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = mode.Width,
            Height = mode.Height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.B8G8R8A8_UNorm,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            CPUAccessFlags = CpuAccessFlags.Read,
            BindFlags = BindFlags.None,
        });
        var byteCount = _width * _height * 4;
        _pixelsA = new byte[byteCount];
        _pixelsB = new byte[byteCount];
        _activeBuffer = 0;
        _hasImage = false;
        _dirty = false;
    }

    private void CaptureLoop(DisplayInfo display)
    {
        var clock = Stopwatch.StartNew();
        var nextTick = TimeSpan.Zero;

        while (_running)
        {
            if (_duplication is null)
            {
                // Lost access (resolution change, UAC prompt, lock screen). Keep retrying; TVs keep the last image.
                Thread.Sleep(RecoverRetryDelay);
                try { Duplicate(display); }
                catch (SharpGen.Runtime.SharpGenException) { continue; }
            }

            var wait = nextTick - clock.Elapsed;
            var result = _duplication!.AcquireNextFrame((uint)Math.Max(0, wait.TotalMilliseconds), out var info, out var resource);
            if (result.Success)
            {
                try
                {
                    // LastPresentTime == 0 means only the mouse moved; the desktop image is unchanged.
                    if (info.LastPresentTime != 0)
                    {
                        using var texture = resource.QueryInterface<ID3D11Texture2D>();
                        _context!.CopyResource(_staging!, texture);
                        _hasImage = true;
                        _dirty = true;
                    }
                }
                finally
                {
                    resource.Dispose();
                    _duplication.ReleaseFrame();
                }
            }
            else if (result != Vortice.DXGI.ResultCode.WaitTimeout)
            {
                _duplication.Dispose();
                _duplication = null;
                continue;
            }

            if (clock.Elapsed < nextTick || !_hasImage) continue;
            nextTick += _frameInterval;
            if (nextTick < clock.Elapsed) nextTick = clock.Elapsed + _frameInterval; // Fell behind; don't burst.

            if (_dirty)
            {
                _activeBuffer ^= 1;
                ReadStaging(_activeBuffer == 0 ? _pixelsA : _pixelsB);
                _dirty = false;
            }
            var pixels = _activeBuffer == 0 ? _pixelsA : _pixelsB;
            FrameArrived?.Invoke(new CapturedFrame(_width, _height, clock.Elapsed, _staging!.NativePointer, pixels));
        }
    }

    private void ReadStaging(byte[] destination)
    {
        var mapped = _context!.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var rowBytes = _width * 4;
            if (mapped.RowPitch == rowBytes)
            {
                Marshal.Copy(mapped.DataPointer, destination, 0, rowBytes * _height);
            }
            else
            {
                for (var y = 0; y < _height; y++)
                    Marshal.Copy(mapped.DataPointer + y * (nint)mapped.RowPitch, destination, y * rowBytes, rowBytes);
            }
        }
        finally
        {
            _context.Unmap(_staging!, 0);
        }
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join();
        _thread = null;
        _staging?.Dispose();
        _staging = null;
        _duplication?.Dispose();
        _duplication = null;
        _context?.Dispose();
        _context = null;
        _device?.Dispose();
        _device = null;
        _hasImage = false;
        _dirty = false;
    }

    public void Dispose() => Stop();
}
