using ScreenObserver.Core.Logging;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace ScreenObserver.Core.Capture;

/// <summary>
/// Desktop Duplication API backend (PLN-001 §3.5.2). One DDA output per monitor; frame cache
/// delivers constant frame rate; AccessLost triggers duplication rebuild; unsupported pixel
/// format or device loss escalates to the selector.
/// </summary>
public sealed class DdaCaptureProvider : IScreenCaptureProvider
{
    private const int MaxRebuildAttempts = 5;

    public string Backend => "dda";
    public DisplayInfo Display { get; }
    public int Fps { get; }
    public event Action<string>? BackendFailure;

    private readonly CursorCompositor _cursor = new();
    private Thread? _thread;

    public DdaCaptureProvider(DisplayInfo display, int fps)
    {
        Display = display;
        Fps = fps;
    }

    public void Start(Action<CapturedFrame> onFrame, CancellationToken ct)
    {
        if (_thread != null) throw new InvalidOperationException("already started");
        _thread = new Thread(() => Run(onFrame, ct))
        {
            Name = "so-dda-capture",
            IsBackground = true,
        };
        _thread.Start();
    }

    private void Run(Action<CapturedFrame> onFrame, CancellationToken ct)
    {
        ID3D11Device? device = null;
        try
        {
            device = D3D11Helper.CreateDevice();
        }
        catch (Exception ex)
        {
            Fail("dda: device creation failed: " + ex.Message);
            return;
        }

        try
        {
            using (device)
            {
                RunLoop(device, onFrame, ct);
            }
        }
        catch (Exception ex)
        {
            Fail("dda: capture loop crashed: " + ex.Message);
        }
    }

    private void RunLoop(ID3D11Device device, Action<CapturedFrame> onFrame, CancellationToken ct)
    {
        var rotation = ModeRotation.Identity;
        IDXGIOutputDuplication? duplication = null;
        byte[]? cached = null;
        var captureWidth = 0;
        var captureHeight = 0;
        var rebuilds = 0;

        while (!ct.IsCancellationRequested)
        {
            if (duplication == null)
            {
                if (!TryCreateDuplication(device, out duplication, out rotation, out captureWidth, out captureHeight))
                {
                    rebuilds++;
                    if (rebuilds >= MaxRebuildAttempts)
                    {
                        Fail("dda: duplication rebuild failed " + rebuilds + "x");
                        return;
                    }
                    if (ct.WaitHandle.WaitOne(500)) break;
                    continue;
                }
                cached = new byte[captureWidth * captureHeight * 4];
            }

            var timeoutMs = (int)Math.Clamp(1000.0 / Math.Max(1, Fps), 4, 1000);
            var result = duplication.AcquireNextFrame((uint)timeoutMs, out var frameInfo, out var resource);

            var gotNew = false;
            if (result.Success && resource != null)
            {
                using (resource)
                {
                    using var texture = resource.QueryInterface<ID3D11Texture2D>();
                    var desc = texture.Description;
                    if (desc.Format != Vortice.DXGI.Format.B8G8R8A8_UNorm)
                    {
                        duplication.ReleaseFrame();
                        Fail("dda: unsupported display format " + desc.Format);
                        return;
                    }
                    if (frameInfo.LastPresentTime != 0)
                    {
                        D3D11Helper.ReadTextureRotated(
                            device, texture, rotation, (int)desc.Width, (int)desc.Height,
                            cached!, (int)desc.Width, (int)desc.Height);
                        gotNew = true;
                    }
                }
                duplication.ReleaseFrame();
            }
            else if (result == Vortice.DXGI.ResultCode.AccessLost)
            {
                Log.Info("dda: access lost, rebuilding duplication");
                duplication.Dispose();
                duplication = null;
                continue;
            }
            else if (result.Failure && result != Vortice.DXGI.ResultCode.WaitTimeout)
            {
                resource?.Dispose();
                duplication.Dispose();
                duplication = null;
                rebuilds++;
                if (rebuilds >= MaxRebuildAttempts)
                {
                    Fail("dda: AcquireNextFrame kept failing: " + result);
                    return;
                }
                continue;
            }

            if (gotNew) rebuilds = 0;

            // deliver constant frame rate from the cache
            var frame = CapturedFrame.Rent(captureWidth, captureHeight, Qpc.Now());
            Buffer.BlockCopy(cached!, 0, frame.Pixels, 0, frame.Length);
            _cursor.Composite(frame.Pixels, captureWidth, captureHeight, Display.Left, Display.Top);
            onFrame(frame);

            // pacing: sleep one frame interval
            if (ct.WaitHandle.WaitOne(Math.Max(1, timeoutMs - 2))) break;
        }

        duplication?.Dispose();
    }

    private bool TryCreateDuplication(
        ID3D11Device device,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IDXGIOutputDuplication? duplication,
        out ModeRotation rotation,
        out int width,
        out int height)
    {
        duplication = null;
        rotation = ModeRotation.Identity;
        width = 0;
        height = 0;

        using var dxgiDevice = device.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        for (uint i = 0; ; i++)
        {
            var enumResult = adapter.EnumOutputs(i, out var output);
            if (enumResult.Failure) break; // DXGI_ERROR_NOT_FOUND = end of outputs

            using (output)
            {
                var desc = output.Description;
                if (desc.Monitor != Display.MonitorHandle) continue;

                rotation = desc.Rotation;
                var rect = desc.DesktopCoordinates;
                width = rect.Right - rect.Left;
                height = rect.Bottom - rect.Top;
                // rotated outputs: the duplicated texture is in the unrotated (landscape) orientation
                if (rotation == ModeRotation.Rotate90 || rotation == ModeRotation.Rotate270)
                {
                    (width, height) = (height, width);
                }

                using var output1 = output.QueryInterface<IDXGIOutput1>();
                try
                {
                    duplication = output1.DuplicateOutput(device);
                    if (duplication != null)
                    {
                        return true;
                    }
                    Log.Warn("dda: DuplicateOutput returned null");
                    return false;
                }
                catch (Exception ex)
                {
                    Log.Warn("dda: DuplicateOutput failed: " + ex.Message);
                    return false;
                }
            }
        }

        Log.Warn("dda: monitor " + Display.Key + " not found on the device adapter");
        return false;
    }

    private void Fail(string reason)
    {
        Log.Warn(reason);
        BackendFailure?.Invoke(reason);
    }

    public void Dispose()
    {
        _cursor.Dispose();
    }
}
