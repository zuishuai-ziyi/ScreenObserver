using System.Windows;
using System.Windows.Controls;
using ScreenObserver.App.Hosting;
using ScreenObserver.Core.Runtime;

namespace ScreenObserver.App.UI.Pages;

/// <summary>捕获页：帧率/段长/画质/后端/空闲暂停 + 编码器探测信息。</summary>
public partial class CapturePage : UserControl, ISettingsPage
{
    private readonly HostContext Host;
    public CapturePage(HostContext host)
    {
        Host = host;
        InitializeComponent();
        LoadFromConfig();
        Host.Config.Subscribe(OnConfigReloaded);
        _ = RefreshEncoderInfoAsync();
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

    private void LoadFromConfig()
    {
        var cfg = Host.Config.Current;
        FpsBox.Text = cfg.Capture.Fps.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SegmentBox.Text = cfg.Capture.SegmentMinutes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SelectByTag(QualityCombo, cfg.Capture.Quality);
        MaxWidthBox.Text = cfg.Capture.MaxWidth.ToString(System.Globalization.CultureInfo.InvariantCulture);
        SelectByTag(BackendCombo, cfg.Capture.Backend);
        IdleBox.Text = cfg.Schedule.Idle.PauseAfterMin.ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private static void SelectByTag(ComboBox combo, string? tag)
    {
        for (var i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item && (item.Tag as string) == tag)
            {
                combo.SelectedIndex = i;
                return;
            }
        }
        combo.SelectedIndex = 0;
    }

    private static string? SelectedTag(ComboBox combo) =>
        combo.SelectedItem is ComboBoxItem item ? item.Tag as string : null;

    private void OnFieldChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_loading) return;
        SaveIfValid();
    }

    private void OnQualityChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        SaveIfValid();
    }

    private void OnBackendChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading) return;
        SaveIfValid();
    }

    private void SaveIfValid()
    {
        var fpsOk = int.TryParse(FpsBox.Text.Trim(), out var fps) && fps is >= 1 and <= 30;
        var segmentOk = int.TryParse(SegmentBox.Text.Trim(), out var segmentMinutes) && segmentMinutes is >= 1 and <= 60;
        var widthOk = int.TryParse(MaxWidthBox.Text.Trim(), out var maxWidth) && maxWidth >= 0;
        var idleOk = int.TryParse(IdleBox.Text.Trim(), out var idleMinutes) && idleMinutes >= 0;

        CaptureErrorText.Text = (fpsOk, segmentOk, widthOk, idleOk) switch
        {
            (false, _, _, _) => "帧率应在 1–30 之间。",
            (_, false, _, _) => "段长应在 1–60 分钟之间。",
            (_, _, false, _) => "最大宽度不能为负。",
            (_, _, _, false) => "空闲暂停分钟数不能为负。",
            _ => "",
        };
        if (!fpsOk || !segmentOk || !widthOk || !idleOk) return;

        var quality = SelectedTag(QualityCombo) ?? "balanced";
        var backend = SelectedTag(BackendCombo) ?? "auto";
        SettingsSaver.SaveDebounced(this, Host, cfg =>
        {
            cfg.Capture.Fps = fps;
            cfg.Capture.SegmentMinutes = segmentMinutes;
            cfg.Capture.Quality = quality;
            cfg.Capture.MaxWidth = maxWidth;
            cfg.Capture.Backend = backend;
            cfg.Schedule.Idle.PauseAfterMin = idleMinutes;
        });
    }

    private async Task RefreshEncoderInfoAsync()
    {
        EncoderText.Text = "检测中…";
        try
        {
            var info = await Task.Run(() => Core.Encoding.EncoderProbe.Get(Host.Paths.EncoderPath));
            EncoderText.Text = info.Available
                ? $"版本：{info.VersionLine}" + Environment.NewLine +
                  $"视频编码器：{info.VideoEncoder}" + Environment.NewLine +
                  $"openh264：{(info.HasOpenH264 ? "可用" : "不可用（回退 mpeg4）")}"
                : "编码器不可用：" + info.VersionLine;
        }
        catch (Exception ex)
        {
            EncoderText.Text = "检测失败：" + ex.Message;
        }
    }

    private void OnRefreshEncoder(object sender, RoutedEventArgs e) => _ = RefreshEncoderInfoAsync();
}
