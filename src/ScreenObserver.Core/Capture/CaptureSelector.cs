using ScreenObserver.Core.Logging;

namespace ScreenObserver.Core.Capture;

/// <summary>
/// Picks and creates capture backends with automatic fallback (PLN-001 §3.5):
/// preferred → down the list → gdi as the universal last resort.
/// </summary>
public static class CaptureSelector
{
    public static readonly IReadOnlyList<string> AutoOrder = ["wgc", "dda", "gdi"];

    /// <summary>Backend order for a configured preference ("auto"/"wgc"/"dda"/"gdi").</summary>
    public static IReadOnlyList<string> BackendOrder(string preference)
    {
        return preference.ToLowerInvariant() switch
        {
            "wgc" => ["wgc", "dda", "gdi"],
            "dda" => ["dda", "gdi"],
            "gdi" => ["gdi"],
            _ => AutoOrder,
        };
    }

    public static bool IsBackendAvailable(string backend)
    {
        return backend switch
        {
            "wgc" => Interop.WgcInterop.IsWgcSupported(),
            "dda" => true,
            "gdi" => true,
            _ => false,
        };
    }

    public static IScreenCaptureProvider Create(string backend, DisplayInfo display, int fps)
    {
        return backend switch
        {
            "wgc" => new WgcCaptureProvider(display, fps),
            "dda" => new DdaCaptureProvider(display, fps),
            "gdi" => new GdiCaptureProvider(display, fps),
            _ => throw new ArgumentException("unknown backend " + backend),
        };
    }
}
