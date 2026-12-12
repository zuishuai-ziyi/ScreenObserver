using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using ScreenObserver.App.Hosting;
using ScreenObserver.ConfigUI;

namespace ScreenObserver.App.UI.Pages;

/// <summary>关于页：设备/版本/目录 + 打开目录 + 上传队列视图。</summary>
public partial class AboutPage : UserControl, ISettingsPage
{
    private readonly HostContext Host;
    public AboutPage(HostContext host)
    {
        Host = host;
        InitializeComponent();
        DeviceIdText.Text = Host.Device.DeviceId;
        VersionText.Text = typeof(AboutPage).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        DataDirText.Text = Host.Paths.DataDir;
        LogsDirText.Text = Host.Paths.LogsDir;
    }

    public void OnShown() => RefreshQueue();

    private void RefreshQueue()
    {
        try
        {
            var items = new List<string>();
            if (File.Exists(Host.Paths.QueueDb))
                items.Add("queue.db 存在（详细状态由上传队列模块展示）");
            else
                items.Add("上传队列为空。");
            var dayDir = Host.Paths.DayDir(DateOnly.FromDateTime(DateTime.Now));
            if (Directory.Exists(dayDir))
            {
                var manifest = Core.Storage.DailyManifest.OpenRead(dayDir);
                if (manifest is not null)
                {
                    foreach (var segment in manifest.Segments.Take(20))
                        items.Add($"{segment.File}  {segment.Upload}  {segment.Bytes / (1.0 * (1L << 20)):0.0} MB");
                }
            }
            QueueList.ItemsSource = items;
        }
        catch (Exception ex)
        {
            QueueList.ItemsSource = new[] { "无法读取队列：" + ex.Message };
        }
    }

    private void OnOpenDataDir(object sender, RoutedEventArgs e) =>
        OpenDirectory(Host.Paths.DataDir);

    private void OnOpenLogsDir(object sender, RoutedEventArgs e) =>
        OpenDirectory(Host.Paths.LogsDir);

    private static void OpenDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            MessageBox.Show("无法打开目录：" + ex.Message, "ScreenObserver",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnRetryUpload(object sender, RoutedEventArgs e)
    {
        // v1：上传队列模块（M3）接入后提供实际重试入口
        RetryResultText.Text = "上传队列重试将在后台自动进行（每段退避重试）。";
    }
}
