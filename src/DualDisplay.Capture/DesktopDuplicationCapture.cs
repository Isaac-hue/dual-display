using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using DualDisplay.Core.Pipeline;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;

namespace DualDisplay.Capture;

/// <summary>
/// Captures one monitor with DXGI Desktop Duplication and emits frames at a steady rate.
/// Desktop Duplication only reports changes, so when the screen is still the last image is repeated:
/// encoders and TVs expect a constant frame rate.
/// </summary>
[SupportedOSPlatform("windows8.0")]
public sealed class DesktopDuplicationCapture : IScreenCapture
{
    private readonly int _outputIndex;
    private readonly TimeSpan _frameInterval;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ID3D11Texture2D? _staging;
    private byte[] _pixels = [];
    private bool _hasImage;
    private Thread? _thread;
    private volatile bool _running;

    /// <param name="outputIndex">Monitor index on the primary GPU (0 = main display).</param>
    public DesktopDuplicationCapture(int outputIndex = 0, int frameRate = 30)
    {
        _outputIndex = outputIndex;
        _frameInterval = TimeSpan.FromSeconds(1.0 / frameRate);
    }

    public event Action<CapturedFrame>? FrameArrived;

    /// <summary>Raised if capture stops on its own, e.g. the desktop switched to a secure screen.</summary>
    public event Action<string>? Failed;

    public void Start()
    {
        if (_running) return;

        D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0], out _device).CheckError();
        _context = _device!.ImmediateContext;

        using var dxgiDevice = _device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        adapter.EnumOutputs((uint)_outputIndex, out var output).CheckError();
        using (output)
        using (var output1 = output.QueryInterface<IDXGIOutput1>())
        {
            _duplication = output1.DuplicateOutput(_device);
        }

        var mode = _duplication.Description.ModeDescription;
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
        _pixels = new byte[mode.Width * mode.Height * 4];

        _running = true;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "DesktopDuplication" };
        _thread.Start();
    }

    private void CaptureLoop()
    {
        var clock = Stopwatch.StartNew();
        var mode = _duplication!.Description.ModeDescription;
        var width = (int)mode.Width;
        var height = (int)mode.Height;
        var nextTick = TimeSpan.Zero;

        while (_running)
        {
            var wait = nextTick - clock.Elapsed;
            var result = _duplication.AcquireNextFrame((uint)Math.Max(0, wait.TotalMilliseconds), out var info, out var resource);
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
                // DXGI_ERROR_ACCESS_LOST: resolution change, UAC prompt or a fullscreen game took over.
                // TODO: recreate the duplication instead of stopping.
                _running = false;
                Failed?.Invoke($"Screen capture stopped (0x{result.Code:X8}).");
                break;
            }

            if (clock.Elapsed < nextTick || !_hasImage) continue;
            nextTick += _frameInterval;
            if (nextTick < clock.Elapsed) nextTick = clock.Elapsed + _frameInterval; // Fell behind; don't burst.

            ReadStaging(width, height);
            FrameArrived?.Invoke(new CapturedFrame(width, height, clock.Elapsed, _staging!.NativePointer, _pixels));
        }
    }

    private void ReadStaging(int width, int height)
    {
        var mapped = _context!.Map(_staging!, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            var rowBytes = width * 4;
            for (var y = 0; y < height; y++)
                Marshal.Copy(mapped.DataPointer + y * (nint)mapped.RowPitch, _pixels, y * rowBytes, rowBytes);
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
    }

    public void Dispose() => Stop();
}
