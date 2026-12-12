using System.Runtime.InteropServices;

namespace ScreenObserver.Core.Scheduling;

/// <summary>
/// Idle detection via GetLastInputInfo (PLN-001 §3.9 — pause recording when the user is away).
/// </summary>
public static class IdleMonitor
{
    [StructLayout(LayoutKind.Sequential)]
    private struct LASTINPUTINFO
    {
        public uint cbSize;
        public uint dwTime;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetLastInputInfo(ref LASTINPUTINFO plii);

    [DllImport("kernel32.dll")]
    private static extern uint GetTickCount();

    /// <summary>Milliseconds since the last keyboard/mouse input, as seen by this session.</summary>
    public static double GetIdleMilliseconds()
    {
        var info = new LASTINPUTINFO
        {
            cbSize = (uint)Marshal.SizeOf<LASTINPUTINFO>(),
        };
        if (!GetLastInputInfo(ref info)) return 0; // fail-open: treat as active
        var now = GetTickCount();
        var delta = now - info.dwTime; // both are 32-bit tick counts; wrap-safe via uint arithmetic
        return unchecked(delta);
    }
}
