using System.Windows;
using System.Windows.Controls;
using ScreenObserver.ConfigUI;
using ScreenObserver.Core.Runtime;
using ConfigPages = ScreenObserver.ConfigUI.Pages;

namespace Reviewer;

/// <summary>
/// Config-editor shell: left nav + one page at a time. Pure configuration —
/// no playback, no data browsing.
/// </summary>
public partial class MainWindow : Window
{
    private readonly ReviewerHost _host;
    private readonly ISettingsPage[] _pages;

    public MainWindow(ReviewerHost host)
    {
        _host = host;
        InitializeComponent();
        Title = RuntimeIdentity.Current + " 配置";
        IdentityChip.Text = RuntimeIdentity.Current;
        _pages =
        [
            new OverviewPage(_host),
            new ConfigPages.SchedulePage(_host),
            new ConfigPages.MonitorsPage(_host),
            new ConfigPages.WebDavPage(_host),
            new ConfigPages.StoragePage(_host),
            new ConfigPages.CapturePage(_host),
            new ConfigPages.SecurityPage(_host),
        ];
        NavList.SelectedIndex = 0;
        Activated += (_, _) => RefreshHostState();
        // OnExplicitShutdown app: closing the config window exits the process
        // (the password gate is the first Window created, so it would otherwise
        // become Application.MainWindow — never rely on OnMainWindowClose here).
        Closed += (_, _) => Application.Current?.Shutdown();
    }

    private void RefreshHostState()
    {
        var running = ReviewerHost.IsHostRunning();
        HostDot.Fill = running
            ? System.Windows.Media.Brushes.MediumSeaGreen
            : new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(0x9A, 0xB0, 0xC1));
        HostState.Text = running ? "主机在线" : "主机未运行";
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
}
