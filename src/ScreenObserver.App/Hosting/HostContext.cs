using ScreenObserver.Core.Config;
using ScreenObserver.Core.Recording;
using ScreenObserver.Core.Runtime;

using ScreenObserver.ConfigUI;
namespace ScreenObserver.App.Hosting;

/// <summary>
/// Runtime holder set by HostBootstrapper, consumed by the settings UI.
/// Keeps the UI decoupled from the bootstrapper lifecycle.
/// </summary>
public sealed class HostContext : IEditorHost
{
    public static HostContext? Current { get; private set; }

    public required AppPaths Paths { get; init; }
    public required ConfigService Config { get; init; }
    public required DeviceIdentity Device { get; init; }
    public required SessionManager Session { get; init; }

    public static void Bind(HostContext context) => Current = context;
    public static void Unbind(HostContext context)
    {
        if (ReferenceEquals(Current, context)) Current = null;
    }
}
