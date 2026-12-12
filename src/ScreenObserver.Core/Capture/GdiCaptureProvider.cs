using System.Runtime.InteropServices;
using ScreenObserver.Core.Interop;
using ScreenObserver.Core.Logging;

namespace ScreenObserver.Core.Capture;

/// <summary>
/// GDI BitBlt fallback backend (PLN-001 §3.5.3). Universal compatibility, per-monitor,
/// moderate CPU cost, cursor composited manually.
/// </summary>
public sealed class GdiCaptureProvider : IScreenCaptureProvider
{
    public string Backend => "gdi";
    public DisplayInfo Display { get; }
    public int Fps { get; }
    public event Action<string>? BackendFailure;

    private readonly CursorCompositor _cursor = new();
    private Thread? _thread;

    public GdiCaptureProvider(DisplayInfo display, int fps)
    {
        Display = display;
        Fps = fps;
    }

    public void Start(Action<CapturedFrame> onFrame, CancellationToken ct)
    {
        if (_thread != null) throw new InvalidOperationException("already started");
        _thread = new Thread(() => Run(onFrame, ct))
        {
            Name = "so-gdi-capture",
            IsBackground = true,
        };
        _thread.Start();
    }

    private void Run(Action<CapturedFrame> onFrame, CancellationToken ct)
    {
        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero)
        {
            Fail("gdi: GetDC failed " + Marshal.GetLastWin32Error());
            return;
        }

        var memDc = NativeMethods.CreateCompatibleDC(screenDc);
        var bmi = NativeMethods.BITMAPINFO.Create(Display.Width, Display.Height, 32);
        var dib = NativeMethods.CreateDIBSection(memDc, ref bmi, 0, out var bits, IntPtr.Zero, 0);
        if (dib == IntPtr.Zero)
        {
            NativeMethods.DeleteDC(memDc);
            _ = NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
            Fail("gdi: CreateDIBSection failed " + Marshal.GetLastWin32Error());
            return;
        }
        var oldObj = NativeMethods.SelectObject(memDc, dib);

        var interval = TimeSpan.FromMilliseconds(1000.0 / Math.Max(1, Fps));
        var nextTick = DateTime.UtcNow;
        var consecutiveFailures = 0;

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var now = DateTime.UtcNow;
                if (now < nextTick)
                {
                    var sleep = nextTick - now;
                    if (sleep > TimeSpan.Zero) Thread.Sleep(sleep);
                    continue;
                }

                // catch-up guard: never let the schedule run away
                if (now - nextTick > TimeSpan.FromTicks(interval.Ticks * 3))
                {
                    nextTick = now;
                }

                var ok = NativeMethods.BitBlt(
                    memDc, 0, 0, Display.Width, Display.Height,
                    screenDc, Display.Left, Display.Top,
                    NativeMethods.SRCCOPY | NativeMethods.CAPTUREBLT);

                if (!ok)
                {
                    // CAPTUREBLT fails on some setups (locked screen / UAC) — retry without it
                    ok = NativeMethods.BitBlt(
                        memDc, 0, 0, Display.Width, Display.Height,
                        screenDc, Display.Left, Display.Top,
                        NativeMethods.SRCCOPY);
                }

                if (!ok)
                {
                    consecutiveFailures++;
                    if (consecutiveFailures >= 30)
                    {
                        Fail("gdi: BitBlt failed 30x, last error " + Marshal.GetLastWin32Error());
                        return;
                    }
                    nextTick += interval;
                    continue;
                }
                consecutiveFailures = 0;

                _cursor.CompositeNative(Display.Width, Display.Height, Display.Left, Display.Top, memDc);

                var frame = CapturedFrame.Rent(Display.Width, Display.Height, Qpc.Now());
                Marshal.Copy(bits, frame.Pixels, 0, frame.Length);
                onFrame(frame);

                nextTick += interval;
            }
        }
        catch (Exception ex)
        {
            Fail("gdi: capture loop crashed: " + ex.Message);
        }
        finally
        {
            _ = NativeMethods.SelectObject(memDc, oldObj);
            NativeMethods.DeleteObject(dib);
            NativeMethods.DeleteDC(memDc);
            _ = NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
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
