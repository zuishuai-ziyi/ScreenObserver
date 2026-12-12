using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using ScreenObserver.App.Hosting;
using ScreenObserver.Core.Runtime;

namespace ScreenObserver.App.UI.Pages;

/// <summary>存储页：配额/水位设置 + 当前占用 + 手动清理。</summary>
public partial class StoragePage : UserControl, ISettingsPage
{
    private readonly HostContext Host;
    public StoragePage(HostContext host)
    {
        Host = host;
        InitializeComponent();
        LoadFromConfig();
        Host.Config.Subscribe(OnConfigReloaded);
    }

    private bool _loading;

    private void OnConfigReloaded(Core.Config.AppConfig config)
    {
        Dispatcher.InvokeAsync(() =>
        {
            if (_loading) return;
            _loading = true;
            LoadFromConfig();
            _loading = false;
        });
    }

    public void OnShown() => RefreshUsage();

    private void LoadFromConfig()
    {
        var disk = Host.Config.Current.Disk;
        QuotaBox.Text = (disk.QuotaBytes / (1.0 * (1L << 30))).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        MinFreeBox.Text = (disk.MinFreeBytes / (1.0 * (1L << 30))).ToString("0", System.Globalization.CultureInfo.InvariantCulture);
        MinFreePercentBox.Text = disk.MinFreePercent.ToString(System.Globalization.CultureInfo.InvariantCulture);
        RefreshUsage();
    }

    private void OnFieldChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loading) return;

        var quotaGb = ParseGb(QuotaBox.Text);
        var minFreeGb = ParseGb(MinFreeBox.Text);
        var percentOk = int.TryParse(MinFreePercentBox.Text.Trim(), out var percent) && percent is >= 0 and <= 100;

        var quotaOk = quotaGb is > 0;
        var minFreeOk = minFreeGb is >= 0;
        StorageErrorText.Text = (quotaOk, minFreeOk, percentOk) switch
        {
            (false, _, _) => "配额必须大于 0。",
            (_, false, _) => "最小剩余空间不能为负。",
            (_, _, false) => "剩余百分比应在 0–100 之间。",
            _ => "",
        };
        if (!quotaOk || !minFreeOk || !percentOk) return;

        SettingsSaver.SaveDebounced(this, Host, cfg =>
        {
            cfg.Disk.QuotaBytes = (long)(quotaGb!.Value * (1L << 30));
            cfg.Disk.MinFreeBytes = (long)(minFreeGb!.Value * (1L << 30));
            cfg.Disk.MinFreePercent = percent;
        });
    }

    private static double? ParseGb(string text) =>
        double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out var value)
            ? value
            : null;

    private void RefreshUsage()
    {
        try
        {
            var dataDir = Host.Paths.DataDir;
            long bytes = 0;
            if (Directory.Exists(dataDir))
            {
                foreach (var day in Directory.EnumerateDirectories(dataDir))
                foreach (var file in Directory.EnumerateFiles(day))
                {
                    try { bytes += new FileInfo(file).Length; }
                    catch { /* file racing finalizer */ }
                }
            }
            DataUsageText.Text = FormatBytes(bytes);

            var drive = new DriveInfo(Path.GetPathRoot(dataDir) ?? "C:\\");
            DriveFreeText.Text = drive.IsReady
                ? $"磁盘 {drive.Name} 剩余 {FormatBytes(drive.AvailableFreeSpace)} / 共 {FormatBytes(drive.TotalSize)}"
                : "磁盘信息不可用。";
        }
        catch (Exception ex)
        {
            DataUsageText.Text = "无法统计：" + ex.Message;
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0", CultureInfo.InvariantCulture) + " KB",
        _ => bytes + " B",
    };

    private async void OnClean(object sender, RoutedEventArgs e)
    {
        CleanButton.IsEnabled = false;
        CleanResultText.Text = "正在扫描…";
        try
        {
            var governor = new Core.Storage.DiskGovernor(Host.Paths);
            var removed = await Task.Run(() => governor.CleanOlderThan(DateTime.Today.AddDays(-3)));
            RefreshUsage();
            CleanResultText.Text = $"清理完成：移除 {removed.removedFiles} 个文件，释放 {FormatBytes(removed.removedBytes)}。";
        }
        catch (Exception ex)
        {
            CleanResultText.Text = "清理失败：" + ex.Message;
        }
        finally
        {
            CleanButton.IsEnabled = true;
        }
    }
}
