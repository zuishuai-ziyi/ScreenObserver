using System.Windows;
using ScreenObserver.App.Hosting;

namespace ScreenObserver.App;

/// <summary>Hidden host application. No StartupUri: the only windows are the settings UI (hotkey+password gated) and bubbles.</summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage(
    "Reliability",
    "CA1001:Types that own disposable fields should be disposable",
    Justification = "_host is disposed in OnExit, which always runs before process exit")]
public partial class App : Application
{
    private HostBootstrapper? _host;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        ShutdownMode = ShutdownMode.OnExplicitShutdown;
        // non-UI-thread crashes are otherwise silent (WER only); keep a paper trail
        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "screenobserver-crash.log"),
                    $"{DateTimeOffset.Now:O} unhandled: {e.ExceptionObject}\n");
            }
            catch { /* best-effort */ }
        };

        _host = new HostBootstrapper(this);
        try
        {
            _host.Start();
        }
        catch (Exception ex)
        {
            System.IO.File.AppendAllText(
                System.IO.Path.Combine(System.IO.Path.GetTempPath(), "screenobserver-crash.log"),
                $"{DateTimeOffset.Now:O} fatal startup: {ex}\n");
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _host?.Dispose();
        base.OnExit(e);
    }
}
