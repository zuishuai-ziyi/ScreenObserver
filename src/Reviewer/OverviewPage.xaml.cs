using System.Windows.Controls;
using ScreenObserver.ConfigUI;
using ScreenObserver.Core.Runtime;

namespace Reviewer;

public partial class OverviewPage : UserControl, ISettingsPage
{
    private readonly ReviewerHost _host;

    public OverviewPage(ReviewerHost host)
    {
        _host = host;
        InitializeComponent();
        IdentityText.Text = RuntimeIdentity.Current;
        ConfigText.Text = _host.Paths.ConfigFile;
        DataText.Text = _host.Paths.DataDir;
        LogsText.Text = _host.Paths.LogsDir;
    }

    public void OnShown()
    {
        HostText.Text = ReviewerHost.IsHostRunning() ? "在线（后台录制中）" : "未运行";
    }
}
