using System.Runtime.InteropServices;
using ScreenObserver.Core.Interop;

namespace ScreenObserver.Core.Capture;

/// <summary>
/// Draws the mouse cursor onto captured BGRA frames using GDI (PLN-001 §3.3).
/// All backends disable cursor capture and composite manually so cursors are always burned in.
/// </summary>
public sealed class CursorCompositor : IDisposable
{
    private readonly object _lock = new();
    private IntPtr _memDc;
    private IntPtr _dib;
    private IntPtr _dibBits;
    private IntPtr _oldObject;
    private int _dibWidth;
    private int _dibHeight;

    /// <summary>Composite the current cursor onto a managed BGRA buffer (two internal copies).</summary>
    public void Composite(byte[] pixels, int width, int height, int originX, int originY)
    {
        lock (_lock)
        {
            EnsureDib(width, height);
            Marshal.Copy(pixels, 0, _dibBits, width * height * 4);
            DrawCursor(width, height, originX, originY, _memDc);
            Marshal.Copy(_dibBits, pixels, 0, width * height * 4);
        }
    }

    /// <summary>Composite the current cursor onto a DIB already selected into a GDI DC (zero extra copies, GDI backend).</summary>
    public void CompositeNative(int width, int height, int originX, int originY, IntPtr memDc)
    {
        lock (_lock)
        {
            DrawCursor(width, height, originX, originY, memDc);
        }
    }

    private static void DrawCursor(int width, int height, int originX, int originY, IntPtr memDc)
    {
        var ci = new NativeMethods.CURSORINFO();
        ci.cbSize = Marshal.SizeOf<NativeMethods.CURSORINFO>();
        if (!NativeMethods.GetCursorInfo(ref ci)) return;
        if ((ci.flags & NativeMethods.CURSOR_SHOWING) == 0 || ci.hCursor == IntPtr.Zero) return;

        var x = ci.ptScreenPos.X - originX;
        var y = ci.ptScreenPos.Y - originY;

        // cursor is on another monitor (or just off-frame) — skip
        if (x < -64 || y < -64 || x > width + 64 || y > height + 64) return;

        var iconInfo = new NativeMethods.ICONINFO();
        if (!NativeMethods.GetIconInfo(ci.hCursor, ref iconInfo))
        {
            DrawAt(x, y, ci.hCursor, memDc);
            return;
        }

        try
        {
            DrawAt(x - iconInfo.xHotspot, y - iconInfo.yHotspot, ci.hCursor, memDc);
        }
        finally
        {
            if (iconInfo.hbmMask != IntPtr.Zero) NativeMethods.DeleteObject(iconInfo.hbmMask);
            if (iconInfo.hbmColor != IntPtr.Zero) NativeMethods.DeleteObject(iconInfo.hbmColor);
        }
    }

    private static void DrawAt(int x, int y, IntPtr hCursor, IntPtr memDc)
    {
        if (memDc == IntPtr.Zero) return;
        _ = NativeMethods.DrawIconEx(
            memDc, x, y, hCursor, 0, 0, 0, IntPtr.Zero, NativeMethods.DI_NORMAL);
        NativeMethods.GdiFlush();
    }

    private void EnsureDib(int width, int height)
    {
        if (_dib != IntPtr.Zero && _dibWidth == width && _dibHeight == height) return;

        TearDownDib();

        var screenDc = NativeMethods.GetDC(IntPtr.Zero);
        _memDc = NativeMethods.CreateCompatibleDC(screenDc);
        var bmi = NativeMethods.BITMAPINFO.Create(width, height, 32);
        _dib = NativeMethods.CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, IntPtr.Zero, 0);
        if (_dib != IntPtr.Zero)
        {
            _oldObject = NativeMethods.SelectObject(_memDc, _dib);
            _dibWidth = width;
            _dibHeight = height;
        }
        _ = NativeMethods.ReleaseDC(IntPtr.Zero, screenDc);
    }

    private void TearDownDib()
    {
        if (_memDc != IntPtr.Zero)
        {
            if (_oldObject != IntPtr.Zero)
            {
                NativeMethods.SelectObject(_memDc, _oldObject);
                _oldObject = IntPtr.Zero;
            }
            if (_dib != IntPtr.Zero)
            {
                NativeMethods.DeleteObject(_dib);
                _dib = IntPtr.Zero;
                _dibBits = IntPtr.Zero;
            }
            NativeMethods.DeleteDC(_memDc);
            _memDc = IntPtr.Zero;
        }
        _dibWidth = 0;
        _dibHeight = 0;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            TearDownDib();
        }
    }
}
