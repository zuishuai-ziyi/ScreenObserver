using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using ScreenObserver.App.Hosting;
using ScreenObserver.Core.Capture;

namespace ScreenObserver.App.UI.Pages;

/// <summary>监听页：显示器复选 + 音频选择 + 手动模式默认。</summary>
public partial class MonitorsPage : UserControl, ISettingsPage
{
    private readonly HostContext Host;
    private sealed class MonitorRow
    {
        public required string Key { get; init; }
        public string Label => (IsPrimary ? "主显示器" : "显示器") + " " + Key;
        public string Detail { get; init; } = "";
        public bool IsPrimary { get; init; }
        public bool Selected { get; set; }
    }

    private readonly ObservableCollection<MonitorRow> _rows = [];

    public MonitorsPage(HostContext host)
    {
        Host = host;
        InitializeComponent();
        RebuildRows();
        Host.Config.Subscribe(OnConfigReloaded);
    }

    public void OnShown() => RebuildRows();

    private void OnConfigReloaded(Core.Config.AppConfig config)
    {
        Dispatcher.InvokeAsync(LoadFromConfig);
    }

    private void RebuildRows()
    {
        _rows.Clear();
        try
        {
            var displays = MonitorEnumeration.GetDisplays();
            if (displays.Count == 0)
            {
                MonitorsNote.Text = "未检测到显示器。";
                MonitorsList.ItemsSource = null;
                return;
            }

            var manual = Host.Config.Current.Schedule.Manual;
            foreach (var display in displays)
            {
                var selected = manual.DefaultMonitors.Contains(display.Key, StringComparer.OrdinalIgnoreCase)
                               || (display.IsPrimary && manual.DefaultMonitors.Count == 0);
                _rows.Add(new MonitorRow
                {
                    Key = display.Key,
                    Detail = $"{display.FriendlyName}  {display.Width}×{display.Height}" + (display.IsPrimary ? "  (primary)" : ""),
                    IsPrimary = display.IsPrimary,
                    Selected = selected,
                });
            }
            MonitorsList.ItemsSource = _rows;
        }
        catch (Exception ex)
        {
            MonitorsNote.Text = "枚举显示器失败：" + ex.Message;
        }
        LoadFromConfig();
    }

    private void LoadFromConfig()
    {
        var cfg = Host.Config.Current;
        AudioSystemBox.IsChecked = cfg.Schedule.Manual.DefaultAudio.System;
        AudioMicBox.IsChecked = cfg.Schedule.Manual.DefaultAudio.Mic;
        if (!_manualMonitorsTouched)
            ManualMonitorsBox.Text = string.Join(", ", cfg.Schedule.Manual.DefaultMonitors);
    }

    private bool _manualMonitorsTouched;

    private void OnMonitorToggled(object sender, RoutedEventArgs e)
    {
        var keys = _rows.Where(r => r.Selected).Select(r => r.Key).ToList();
        if (keys.Count == 0) return; // 至少保留一个监视器
        _manualMonitorsTouched = true;
        ManualMonitorsBox.Text = string.Join(", ", keys);
        SettingsSaver.SaveDebounced(this, Host, cfg => cfg.Schedule.Manual.DefaultMonitors = keys.ToList());
    }

    private void OnAudioToggled(object sender, RoutedEventArgs e)
    {
        var system = AudioSystemBox.IsChecked == true;
        var mic = AudioMicBox.IsChecked == true;
        if (!system && !mic)
        {
            // 不允许同时取消两路 — 回退当前选择
            if (ReferenceEquals(sender, AudioSystemBox)) AudioSystemBox.IsChecked = true;
            else AudioMicBox.IsChecked = true;
            return;
        }
        SettingsSaver.SaveDebounced(this, Host, cfg =>
        {
            cfg.Schedule.Manual.DefaultAudio.System = system;
            cfg.Schedule.Manual.DefaultAudio.Mic = mic;
        });
    }

    private void OnManualMonitorsChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        _manualMonitorsTouched = true;
        var keys = ManualMonitorsBox.Text.Split(',', StringSplitOptions.RemoveEmptyEntries)
            .Select(m => m.Trim()).Where(m => m.Length > 0).ToList();
        if (keys.Count == 0) return;
        SettingsSaver.SaveDebounced(this, Host, cfg => cfg.Schedule.Manual.DefaultMonitors = keys.ToList());
    }
}
