using System.Windows;
using System.Windows.Controls;
using ScreenObserver.App.Hosting;
using ScreenObserver.ConfigUI;
using ConfigPages = ScreenObserver.ConfigUI.Pages;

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
            new ConfigPages.SchedulePage(host),
            new ConfigPages.MonitorsPage(host),
            new ConfigPages.WebDavPage(host),
            new ConfigPages.StoragePage(host),
            new ConfigPages.CapturePage(host),
            new ConfigPages.SecurityPage(host),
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
            "退出后将结束当前录制会话并停止后台录制，直到重新启动。\n确认退出程序？",
            "退出程序",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning,
            MessageBoxResult.Cancel);
        if (result != MessageBoxResult.OK) return;
        ShouldHide = false;
        Application.Current.Shutdown(0);
    }
}
