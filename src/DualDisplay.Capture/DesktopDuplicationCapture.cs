using System.Diagnostics;
using System.Runtime.Versioning;
using DualDisplay.Core.Pipeline;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;

namespace DualDisplay.Capture;

/// <summary>
/// Captures one monitor with DXGI Desktop Duplication: lowest latency, frames stay on the GPU.
/// The D3D11 device is exposed so the hardware encoder can share it without copies.
/// </summary>
[SupportedOSPlatform("windows8.0")]
public sealed class DesktopDuplicationCapture : IScreenCapture
{
    private const int AcquireTimeoutMs = 100;

    private readonly int _outputIndex;
    private ID3D11Device? _device;
    private IDXGIOutputDuplication? _duplication;
    private Thread? _thread;
    private volatile bool _running;

    /// <param name="outputIndex">Monitor index on the primary GPU (0 = main display).</param>
    public DesktopDuplicationCapture(int outputIndex = 0) => _outputIndex = outputIndex;

    public event Action<CapturedFrame>? FrameArrived;

    public ID3D11Device Device => _device ?? throw new InvalidOperationException("Call Start first.");

    public void Start()
    {
        if (_running) return;

        D3D11CreateDevice(null, DriverType.Hardware, DeviceCreationFlags.BgraSupport,
            [FeatureLevel.Level_11_0], out _device).CheckError();

        using var dxgiDevice = _device!.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        adapter.EnumOutputs((uint)_outputIndex, out var output).CheckError();
        using (output)
        using (var output1 = output.QueryInterface<IDXGIOutput1>())
        {
            _duplication = output1.DuplicateOutput(_device);
        }

        _running = true;
        _thread = new Thread(CaptureLoop) { IsBackground = true, Name = "DesktopDuplication" };
        _thread.Start();
    }

    private void CaptureLoop()
    {
        var clock = Stopwatch.StartNew();
        var mode = _duplication!.Description.ModeDescription;

        while (_running)
        {
            var result = _duplication.AcquireNextFrame(AcquireTimeoutMs, out var info, out var resource);
            if (result == Vortice.DXGI.ResultCode.WaitTimeout) continue;
            if (result.Failure)
            {
                // DXGI_ERROR_ACCESS_LOST (resolution change, UAC prompt, fullscreen app): recreate the duplication.
                // TODO: re-run DuplicateOutput instead of stopping.
                _running = false;
                break;
            }

            try
            {
                // LastPresentTime == 0 means only the mouse moved; the desktop image is unchanged.
                if (info.LastPresentTime != 0)
                {
                    using var texture = resource.QueryInterface<ID3D11Texture2D>();
                    FrameArrived?.Invoke(new CapturedFrame((int)mode.Width, (int)mode.Height, clock.Elapsed, texture.NativePointer));
                }
            }
            finally
            {
                resource.Dispose();
                _duplication.ReleaseFrame();
            }
        }
    }

    public void Stop()
    {
        _running = false;
        _thread?.Join();
        _thread = null;
        _duplication?.Dispose();
        _duplication = null;
        _device?.Dispose();
        _device = null;
    }

    public void Dispose() => Stop();
}
