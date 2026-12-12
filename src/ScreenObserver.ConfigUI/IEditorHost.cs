using ScreenObserver.Core.Config;
using ScreenObserver.Core.Runtime;

namespace ScreenObserver.ConfigUI;

/// <summary>
/// The minimal surface the config pages need from their host.
/// Implemented by the tray app's HostContext (live host) and by the
/// standalone config editor (Reviewer.exe).
/// </summary>
public interface IEditorHost
{
    AppPaths Paths { get; }
    ConfigService Config { get; }
}
