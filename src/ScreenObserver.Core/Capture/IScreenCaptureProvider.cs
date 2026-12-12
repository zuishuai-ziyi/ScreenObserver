namespace ScreenObserver.Core.Capture;

/// <summary>
/// A per-monitor screen capture backend. Start() spawns a dedicated capture thread that
/// calls onFrame at the configured frame rate (constant frame rate; repeats the last frame
/// when nothing changed). Failures are reported via BackendFailure — the selector restarts
/// or downgrades; frames stop silently after dispose.
/// </summary>
public interface IScreenCaptureProvider : IDisposable
{
    /// <summary>"gdi" | "dda" | "wgc"</summary>
    string Backend { get; }

    DisplayInfo Display { get; }

    int Fps { get; }

    /// <summary>Fatal backend failure (reason). No more frames will be produced after this.</summary>
    event Action<string>? BackendFailure;

    /// <summary>Start capturing. Returns immediately; frames arrive on the capture thread.</summary>
    void Start(Action<CapturedFrame> onFrame, CancellationToken ct);
}
