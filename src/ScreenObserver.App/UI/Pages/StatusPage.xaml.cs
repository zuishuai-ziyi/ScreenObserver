using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using ScreenObserver.App.Hosting;
using ScreenObserver.ConfigUI;
using ScreenObserver.Core.Scheduling;

namespace ScreenObserver.App.UI.Pages;

/// <summary>状态页：当前状态 + 今日统计 + 活动日程。</summary>
public partial class StatusPage : UserControl, ISettingsPage
{
    private readonly DispatcherTimer _refresh;
    private readonly Core.Storage.DailyManifest? _manifest;
    private readonly HostContext Host;
    private DateTime _lastRecordedTick;
    private DateTime _sessionStart;
    private bool _wasRecording;

    public StatusPage(HostContext host)
    {
        Host = host;
        InitializeComponent();

        _refresh = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _refresh.Tick += (_, _) => Refresh();

        var dayDir = host.Paths.DayDir(DateOnly.FromDateTime(DateTime.Now));
        _manifest = Directory.Exists(dayDir) ? Core.Storage.DailyManifest.OpenRead(dayDir) : null;

        Host.Session.StateChanged += OnStateChanged;
    }

    public void OnFirstShown()
    {
        _refresh.Start();
        Refresh();
        BuildUpcoming();
    }

    private void OnStateChanged(Core.Recording.SessionState state)
    {
        Dispatcher.InvokeAsync(Refresh);
    }

    private void Refresh()
    {
        var state = Host.Session.State;
        var (dot, text, detail) = state switch
        {
            Core.Recording.SessionState.Recording => (BrushesHelpers.Accent, "录制中",
                "正在捕获屏幕与音频。"),
            Core.Recording.SessionState.Arming => (BrushesHelpers.Warn, "启动中",
                "正在打开捕获管线。"),
            Core.Recording.SessionState.Rotating => (BrushesHelpers.Accent, "录制中（换段）",
                "正在滚动到新的录制段。"),
            Core.Recording.SessionState.Paused => (BrushesHelpers.Warn, "已暂停",
                "用户空闲，录制暂停。"),
            Core.Recording.SessionState.Closing => (BrushesHelpers.Warn, "正在收尾",
                "正在关闭当前会话。"),
            _ => (BrushesHelpers.Secondary, "空闲", "没有活跃的录制计划。"),
        };
        StateDot.Fill = dot;
        StateText.Text = text;
        StateDetail.Text = detail;

        var now = DateTime.Now;
        if (state is Core.Recording.SessionState.Recording
            or Core.Recording.SessionState.Rotating
            or Core.Recording.SessionState.Arming)
        {
            if (!_wasRecording)
            {
                _wasRecording = true;
                _sessionStart = now;
                _lastRecordedTick = now;
            }
            _lastRecordedTick = now;
        }
        else
        {
            _wasRecording = false;
        }

        var recorded = _lastRecordedTick - _sessionStart;
        RecordTimeText.Text = recorded > TimeSpan.Zero
            ? ((int)recorded.TotalHours).ToString("00", CultureInfo.InvariantCulture) + recorded.ToString(@"\:mm\:ss", CultureInfo.InvariantCulture)
            : "00:00:00";

        // segments + disk usage from today's manifest
        try
        {
            _manifest?.Reload();
            var segments = _manifest?.Segments ?? [];
            SegmentsText.Text = segments.Count.ToString(CultureInfo.InvariantCulture);

            long bytes = 0;
            foreach (var segment in segments) bytes += segment.Bytes;
            DiskUsageText.Text = FormatBytes(bytes);

            var lastUploaded = segments.LastOrDefault(s => s.Upload == "done");
            UploadText.Text = lastUploaded is null ? "—" : lastUploaded.End;
        }
        catch
        {
            // manifest unreadable — keep last values
        }
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1L << 30 => (bytes / (double)(1L << 30)).ToString("0.0", CultureInfo.InvariantCulture) + " GB",
        >= 1L << 20 => (bytes / (double)(1L << 20)).ToString("0.0", CultureInfo.InvariantCulture) + " MB",
        >= 1L << 10 => (bytes / (double)(1L << 10)).ToString("0", CultureInfo.InvariantCulture) + " KB",
        _ => bytes + " B",
    };

    private void BuildUpcoming()
    {
        UpcomingList.Items.Clear();
        var schedule = Host.Config.Current.Schedule;
        var now = DateTime.Now;
        for (var day = 0; day < 8; day++)
        {
            var date = now.Date.AddDays(day);
            var active = ScheduleEvaluator.ActiveWindowsOn(schedule, date);
            if (active.Count == 0) continue;
            var text = date.ToString("MM-dd ddd", System.Globalization.CultureInfo.InvariantCulture) + "  " +
                       string.Join("，", active);
            UpcomingList.Items.Add(text);
        }
        if (UpcomingList.Items.Count == 0)
            UpcomingList.Items.Add("未来 8 天没有排程的录制窗口。");
    }

    private static class BrushesHelpers
    {
        public static Brush Accent { get; } = (Brush)Application.Current.FindResource("AccentBrush");
        public static Brush Warn { get; } = (Brush)Application.Current.FindResource("WarnBrush");
        public static Brush Secondary { get; } = (Brush)Application.Current.FindResource("SecondaryBrush");
    }
}
