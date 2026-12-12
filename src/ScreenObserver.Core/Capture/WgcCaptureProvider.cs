using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using ScreenObserver.Core.Interop;
using ScreenObserver.Core.Logging;
using Vortice.Direct3D11;

namespace ScreenObserver.Core.Capture;

/// <summary>
/// Windows Graphics Capture backend (PLN-001 §3.5.1, primary on Win10 1903+/Win11).
/// Free-threaded frame pool polled by the capture thread; ContentSize changes rebuild the
/// session; cursor capture disabled and composited manually for cross-backend consistency.
/// </summary>
public sealed class WgcCaptureProvider : IScreenCaptureProvider
{
    public string Backend => "wgc";
    public DisplayInfo Display { get; }
    public int Fps { get; }
    public event Action<string>? BackendFailure;

    private readonly CursorCompositor _cursor = new();
    private Thread? _thread;

    public WgcCaptureProvider(DisplayInfo display, int fps)
    {
        Display = display;
        Fps = fps;
    }

    public void Start(Action<CapturedFrame> onFrame, CancellationToken ct)
    {
        if (_thread != null) throw new InvalidOperationException("already started");
        _thread = new Thread(() => Run(onFrame, ct))
        {
            Name = "so-wgc-capture",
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
            Fail("wgc: device creation failed: " + ex.Message);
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
            Fail("wgc: capture loop crashed: " + ex.Message);
        }
    }

    private void RunLoop(ID3D11Device device, Action<CapturedFrame> onFrame, CancellationToken ct)
    {
        GraphicsCaptureItem item;
        try
        {
            item = WgcInterop.CreateItemForMonitor(Display.MonitorHandle);
        }
        catch (Exception ex)
        {
            Fail("wgc: CreateForMonitor failed: " + ex.Message);
            return;
        }

        var winrtDevice = WgcInterop.CreateDirect3DDeviceFromD3d11(device.NativePointer);
        var size = item.Size;
        Direct3D11CaptureFramePool? framePool = null;
        GraphicsCaptureSession? session = null;
        byte[]? cached = null;
        var captureWidth = size.Width;
        var captureHeight = size.Height;

        try
        {
            (framePool, session) = CreateSession(winrtDevice, item, size);
            cached = new byte[captureWidth * captureHeight * 4];
        }
        catch (Exception ex)
        {
            Fail("wgc: session creation failed: " + ex.Message);
            return;
        }

        try
        {
            var intervalMs = Math.Max(4, (int)(1000.0 / Math.Max(1, Fps)));
            while (!ct.IsCancellationRequested)
            {
                var changed = false;
                Direct3D11CaptureFrame? frame;
                while ((frame = framePool.TryGetNextFrame()) != null)
                {
                    using (frame)
                    {
                        var contentSize = frame.ContentSize;
                        if (contentSize.Width != captureWidth || contentSize.Height != captureHeight)
                        {
                            // resolution change: rebuild pool + session
                            Log.Info($"wgc: content size changed {captureWidth}x{captureHeight} -> {contentSize.Width}x{contentSize.Height}");
                            captureWidth = contentSize.Width;
                            captureHeight = contentSize.Height;
                            cached = new byte[captureWidth * captureHeight * 4];
                            session?.Dispose();
                            framePool.Dispose();
                            (framePool, session) = CreateSession(winrtDevice, item, contentSize);
                            break;
                        }

                        var texPtr = WgcInterop.TextureFromSurface(frame.Surface);
                        using var texture = new ID3D11Texture2D(texPtr);
                        var desc = texture.Description;
                        if (desc.Format != Vortice.DXGI.Format.B8G8R8A8_UNorm)
                        {
                            Fail("wgc: unexpected surface format " + desc.Format);
                            return;
                        }
                        // texture may be pool-sized (>= content size); copy the content sub-rect
                        var copyW = (int)Math.Min(desc.Width, (uint)captureWidth);
                        var copyH = (int)Math.Min(desc.Height, (uint)captureHeight);
                        D3D11Helper.ReadTextureSubRect(device, texture, cached!, copyW, copyH, captureWidth);
                        changed = true;
                    }
                }

                _ = changed; // cached frame is delivered every tick regardless (CFR)

                var outFrame = CapturedFrame.Rent(captureWidth, captureHeight, Qpc.Now());
                Buffer.BlockCopy(cached!, 0, outFrame.Pixels, 0, outFrame.Length);
                _cursor.Composite(outFrame.Pixels, captureWidth, captureHeight, Display.Left, Display.Top);
                onFrame(outFrame);

                if (ct.WaitHandle.WaitOne(Math.Max(1, intervalMs - 2))) break;
            }
        }
        catch (Exception ex)
        {
            Fail("wgc: capture loop crashed: " + ex.Message);
        }
        finally
        {
            session?.Dispose();
            framePool?.Dispose();
        }
    }

    private static (Direct3D11CaptureFramePool pool, GraphicsCaptureSession session) CreateSession(
        IDirect3DDevice winrtDevice,
        GraphicsCaptureItem item,
        SizeInt32 size)
    {
        var pool = Direct3D11CaptureFramePool.CreateFreeThreaded(
            winrtDevice,
            DirectXPixelFormat.B8G8R8A8UIntNormalized,
            2,
            size);
        var session = pool.CreateCaptureSession(item);
        try
        {
            session.IsCursorCaptureEnabled = false;
        }
        catch
        {
            // 1809 lacks the property; cursor handled by compositor anyway
        }
        try
        {
            if (Windows.Foundation.Metadata.ApiInformation.IsPropertyPresent(
                    "Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired"))
            {
                RequestBorderAccess();
                session.IsBorderRequired = false;
            }
        }
        catch
        {
            // border stays on — cosmetic only
        }
        session.StartCapture();
        return (pool, session);
    }

    private static void RequestBorderAccess()
    {
        try
        {
            if (Windows.Foundation.Metadata.ApiInformation.IsMethodPresent(
                    "Windows.Graphics.Capture.GraphicsCaptureAccess", "RequestAccessAsync"))
            {
                GraphicsCaptureAccess.RequestAccessAsync(GraphicsCaptureAccessKind.Borderless)
                    .AsTask()
                    .GetAwaiter()
                    .GetResult();
            }
        }
        catch
        {
            // access denied — border stays visible, non-fatal
        }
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
