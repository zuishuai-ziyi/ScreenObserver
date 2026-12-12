using System.Windows;
using System.Windows.Controls;
using ScreenObserver.App.Hosting;

namespace ScreenObserver.App.UI;

/// <summary>
/// Settings shell (PLN-001 3.11): left nav + one page at a time.
/// Closing hides the window; real exit happens via the explicit button + confirm.
/// Single instance is owned by HostBootstrapper.
/// </summary>
public partial class SettingsWindow : Window
{
    private readonly HostContext _host;
    private readonly ISettingsPage[] _pages;

    public SettingsWindow(HostContext host)
    {
        _host = host;
        InitializeComponent();
        Title = RuntimeIdentityTitle();

        _pages =
        [
            new Pages.StatusPage(host),
            new Pages.SchedulePage(host),
            new Pages.MonitorsPage(host),
            new Pages.WebDavPage(host),
            new Pages.StoragePage(host),
            new Pages.CapturePage(host),
            new Pages.SecurityPage(host),
            new Pages.AboutPage(host),
        ];

        NavList.SelectedIndex = 0;
        Closing += (_, e) =>
        {
            if (ShouldHide)
            {
                e.Cancel = true;
                Hide();
            }
        };
        Loaded += OnFirstLoad;
    }

    private bool ShouldHide { get; set; } = true;
    private bool _loadedOnce;

    private void OnFirstLoad(object sender, RoutedEventArgs e)
    {
        if (_loadedOnce) return;
        _loadedOnce = true;
        foreach (var page in _pages)
            page.OnFirstShown();
    }

    private static string RuntimeIdentityTitle()
    {
        try
        {
            return Core.Runtime.RuntimeIdentity.Current + " 设置";
        }
        catch
        {
            return "ScreenObserver 设置";
        }
    }

    private void OnNavSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NavList.SelectedIndex < 0) return;
        if (NavList.SelectedIndex >= _pages.Length)
        {
            NavList.SelectedIndex = 0;
            return;
        }
        var page = _pages[NavList.SelectedIndex];
        PageHost.Content = page;
        page.OnShown();
    }

    private void OnClosing(object sender, System.ComponentModel.CancelEventArgs e)
    {
        // handled by lambda in ctor; kept for XAML reference
    }

    private void OnExitRequested(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(this,
            "退出将结束当前录制会话（如正在录制）并停止后台服务。\n确认退出？",
            "退出程序",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (result != MessageBoxResult.OK) return;

        ShouldHide = false;
        Application.Current.Shutdown(0);
    }
}

/// <summary>Lifecycle surface implemented by all settings pages.</summary>
internal interface ISettingsPage
{
    /// <summary>Runs once after the window has loaded all pages.</summary>
    void OnFirstShown() { }

    /// <summary>Runs every time this page becomes selected.</summary>
    void OnShown() { }
}

/// <summary>Shared debounced config save helper for settings pages.</summary>
internal static class SettingsSaver
{
    private static readonly Dictionary<ISettingsPage, System.Timers.Timer> Timers = [];
    private static readonly object Gate = new();

    /// <summary>Save 500ms after the last edit from this page.</summary>
    public static void SaveDebounced(ISettingsPage owner, HostContext host,
        Action<Core.Config.AppConfig> mutate)
    {
        lock (Gate)
        {
            if (Timers.Remove(owner, out var timer))
            {
                timer.Stop();
                timer.Dispose();
            }
            timer = new System.Timers.Timer(500) { AutoReset = false };
            timer.Elapsed += (_, _) =>
            {
                try
                {
                    host.Config.Mutate(mutate);
                }
                catch (Exception ex)
                {
                    Core.Logging.Log.Warn("settings: save failed: " + ex.Message, ex);
                }
            };
            Timers[owner] = timer;
            timer.Start();
        }
    }
}
