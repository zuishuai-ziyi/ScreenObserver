using ScreenObserver.ConfigUI;
using ScreenObserver.Core.Config;
using ScreenObserver.Core.Runtime;

namespace Reviewer;

/// <summary>
/// The config editor's <see cref="IEditorHost"/> implementation: file paths +
/// config access, plus host-liveness probing used by the overview page.
/// </summary>
public sealed class ReviewerHost : IEditorHost
{
    public AppPaths Paths { get; }
    public ConfigService Config { get; }

    public ReviewerHost(AppPaths paths, ConfigService config)
    {
        Paths = paths;
        Config = config;
    }

    /// <summary>True when the resident host process for this identity is running
    /// (it holds the Global\{identity}Agent mutex for its whole lifetime).</summary>
    public static bool IsHostRunning()
    {
        try { return Mutex.TryOpenExisting(RuntimeIdentity.MutexName, out _); }
        catch { return false; }
    }
}
