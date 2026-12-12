using System.IO;
using System.Windows;
using ScreenObserver.ConfigUI;
using ScreenObserver.Core.Config;
using ScreenObserver.Core.Runtime;

namespace Reviewer;

// CA1001: app-lifetime ownership; both fields are released in OnExit.
#pragma warning disable CA1001
public partial class App : Application
{
    private Mutex? _instanceMutex;
    private ConfigService? _config;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        try
        {
            var (root, identity) = ReviewerOptions.Parse(e.Args);
            RuntimeIdentity.Override(identity);
            var paths = root is null ? AppPaths.ForIdentity(identity) : AppPaths.ForRoot(root);
            paths.EnsureDirectories();

            // one config editor per identity
            _instanceMutex = new Mutex(initiallyOwned: true, $@"Global\{identity}Config", out var createdNew);
            if (!createdNew)
            {
                MessageBox.Show("该身份的配置工具已在运行。", "Reviewer",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                Shutdown(0);
                return;
            }

            _config = new ConfigService(paths);

            // same gate as the host's settings window: first run sets a password,
            // afterwards the password protects this config editor too.
            if (!PasswordGateWindow.RequestAccess(null, _config))
            {
                Shutdown(0);
                return;
            }

            var host = new ReviewerHost(paths, _config);
            var win = new MainWindow(host);
            MainWindow = win;
            win.Show();
        }
        catch (Exception ex)
        {
            try
            {
                File.AppendAllText(
                    Path.Combine(Path.GetTempPath(), "reviewer-crash.log"),
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] startup: {ex}\n");
            }
            catch { }
            MessageBox.Show("启动失败：" + ex.Message, "Reviewer",
                MessageBoxButton.OK, MessageBoxImage.Error);
            Shutdown(1);
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        try { _config?.Dispose(); } catch { }
        try { _instanceMutex?.Dispose(); } catch { }
        base.OnExit(e);
    }
}
#pragma warning restore CA1001
