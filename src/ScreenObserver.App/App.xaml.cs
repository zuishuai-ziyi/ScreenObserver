using System.Windows;

namespace ScreenObserver.App;

/// <summary>Hidden host application. No StartupUri: the only windows are the settings UI (hotkey+password gated) and bubbles.</summary>
public partial class App : Application
{
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        // Full startup sequence is implemented in HostBootstrapper (M2/M4).
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }
}
