namespace ScreenObserver.Core.Capture;

/// <summary>One display monitor the recorder can target (PLN-001 §3.2). Left/Top = virtual-screen origin in physical pixels.</summary>
public sealed record DisplayInfo(
    string Key,
    string FriendlyName,
    int Width,
    int Height,
    int Left,
    int Top,
    bool IsPrimary,
    nint MonitorHandle)
{
    public override string ToString() => $"{Key} {Width}x{Height}{(IsPrimary ? " (primary)" : "")}";
}

/// <summary>
/// Enumerates display monitors. Key = "\\DISPLAY1" style GDI device name (stable across
/// sessions); "primary" is a pseudo-key accepted by the scheduler config.
/// </summary>
public static class MonitorEnumeration
{
    /// <summary>All currently connected monitors. Empty when enumeration fails (no monitors is not a state Windows produces).</summary>
    public static IReadOnlyList<DisplayInfo> GetDisplays()
    {
        var list = new List<DisplayInfo>();
        Interop.NativeMethods.EnumDisplayMonitors(
            IntPtr.Zero,
            IntPtr.Zero,
            (nint hMonitor, nint hdcMonitor, ref Interop.NativeMethods.RECT rect, nint lParam) =>
            {
                if (TryBuildDisplayInfo(hMonitor, out var info)) list.Add(info);
                return true;
            },
            IntPtr.Zero);

        return list;
    }

    private static bool TryBuildDisplayInfo(nint hMonitor, out DisplayInfo info)
    {
        var mi = new Interop.NativeMethods.MONITORINFOEX();
        mi.cbSize = System.Runtime.InteropServices.Marshal.SizeOf<Interop.NativeMethods.MONITORINFOEX>();
        if (!Interop.NativeMethods.GetMonitorInfo(hMonitor, ref mi))
        {
            info = null!;
            return false;
        }

        var width = mi.rcMonitor.Right - mi.rcMonitor.Left;
        var height = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
        var isPrimary = (mi.dwFlags & Interop.NativeMethods.MONITORINFOF_PRIMARY) != 0;
        var friendly = TryGetFriendlyName(mi.szDevice) ?? mi.szDevice;

        info = new DisplayInfo(mi.szDevice, friendly, width, height,
            mi.rcMonitor.Left, mi.rcMonitor.Top, isPrimary, hMonitor);
        return true;
    }

    private static string? TryGetFriendlyName(string deviceName)
    {
        // deviceName like "\\.\DISPLAY1" -> query EnumDisplayDevices(iDevNum)
        if (!TryParseDisplayIndex(deviceName, out var index)) return null;
        var dd = new Interop.NativeMethods.DISPLAY_DEVICE();
        dd.cb = System.Runtime.InteropServices.Marshal.SizeOf<Interop.NativeMethods.DISPLAY_DEVICE>();
        for (uint i = 0; i < 16; i++)
        {
            if (!Interop.NativeMethods.EnumDisplayDevices(null, i, ref dd, 0)) break;
            if (string.Equals(dd.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
            {
                return string.IsNullOrWhiteSpace(dd.DeviceString) ? null : dd.DeviceString;
            }
        }
        _ = index;
        return null;
    }

    private static bool TryParseDisplayIndex(string deviceName, out int index)
    {
        // "\\.\DISPLAY3" -> 3
        index = 0;
        var prefix = "\\\\.\\DISPLAY";
        if (deviceName.Length <= prefix.Length ||
            !deviceName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }
        return int.TryParse(deviceName.AsSpan(prefix.Length), out index);
    }

    /// <summary>
    /// Resolve monitor selection ("\\DISPLAY1", friendly name, "primary") to concrete displays.
    /// Unknown names are skipped; empty selection yields the primary monitor. Never throws.
    /// </summary>
    public static IReadOnlyList<DisplayInfo> Resolve(IReadOnlyList<string> selection, IReadOnlyList<DisplayInfo> displays)
    {
        if (selection.Count == 0)
        {
            var primary = Find(displays, d => d.IsPrimary) ?? Find(displays, _ => true);
            return primary != null ? [primary] : [];
        }

        var resolved = new List<DisplayInfo>();
        foreach (var key in selection)
        {
            var match = Find(displays, d => string.Equals(d.Key, key, StringComparison.OrdinalIgnoreCase)) ??
                Find(displays, d => string.Equals(d.FriendlyName, key, StringComparison.OrdinalIgnoreCase));

            if (match == null && string.Equals(key, "primary", StringComparison.OrdinalIgnoreCase))
            {
                match = Find(displays, d => d.IsPrimary);
            }

            if (match != null && Find(resolved, r => r.Key == match.Key) == null)
            {
                resolved.Add(match);
            }
        }
        return resolved;
    }

    private static DisplayInfo? Find(IReadOnlyList<DisplayInfo> list, Func<DisplayInfo, bool> predicate)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (predicate(list[i])) return list[i];
        }
        return null;
    }
}
