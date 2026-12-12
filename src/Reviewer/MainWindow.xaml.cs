using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using ScreenObserver.Core.Storage;
using LibVLCSharp;
using LibVLCSharp.Shared;
using LibVLCSharp.WPF;
using MediaPlayer = LibVLCSharp.Shared.MediaPlayer;

namespace Reviewer;

/// <summary>
/// Review window: calendar + 24h timeline + segment list + embedded LibVLC playback.
/// Strictly read-only over the recorded data (PLN-001 §3.14).
/// </summary>
[System.Diagnostics.CodeAnalysis.SuppressMessage("Microsoft.Design", "CA1001:TypesThatOwnDisposableFieldsShouldBeDisposable",
    Justification = "LibVLC natives are disposed in the Closing handler (DisposePlayer).")]
public partial class MainWindow : Window
{
    private readonly string _dataRoot;
    private readonly HashSet<DateOnly> _daysWithData = new();
    private DateTime _calendarMonth = new(DateTime.Today.Year, DateTime.Today.Month, 1);
    private DateOnly _selectedDay = DateOnly.FromDateTime(DateTime.Today);
    private DayData _day = DayData.Empty;

    // player state
    private LibVLC? _libvlc;
    private MediaPlayer? _player;
    private Media? _media;
    private DaySegment? _current;
    private bool _seeking;

    private sealed class SegmentRow
    {
        public required DaySegment Segment { get; init; }
        public string TimeRange => Segment.TimeRange;
        public SegmentEntry Entry => Segment.Entry;
        public ImageSource? Thumb { get; init; }
        public string DurationText => FormatDuration(Segment.DurationSec);
        public required string MonitorsText { get; init; }
        public required string AudioText { get; init; }
        public string SizeText => FormatBytes(Segment.Entry.Bytes);
        public string StateText => Segment.FileExists
            ? (Segment.Entry.Protected ? "🔒 受保护" : "")
            : "缺文件";
    }

    public MainWindow()
    {
        InitializeComponent();
        (_dataRoot, var identity) = ReviewerOptions.Parse(Environment.GetCommandLineArgs().Skip(1).ToArray());
        Title = "Reviewer — " + identity + " 审查器";
        foreach (var day in DayDataLoader.DaysWithData(_dataRoot)) _daysWithData.Add(day);
        if (_daysWithData.Count > 0) _selectedDay = _daysWithData.Max();
        _calendarMonth = new DateTime(_selectedDay.Year, _selectedDay.Month, 1);

        Loaded += (_, _) => InitPlayer();
        Closing += (_, _) => DisposePlayer();
        CompositionTarget.Rendering += OnCompositionRendering;

        RebuildCalendar();
        LoadDay(_selectedDay);
    }

    // ------------------------------------------------------------------ player

    private void InitPlayer()
    {
        try
        {
            _libvlc = new LibVLC("--quiet", "--no-osd");
            _player = new MediaPlayer(_libvlc)
            {
                EnableHardwareDecoding = true,
                Volume = 70,
            };
            _player.TimeChanged += (_, _) => { };
            _player.EndReached += (_, _) => Dispatcher.BeginInvoke(OnPlaybackEnded);
            _player.Playing += (_, _) => Dispatcher.BeginInvoke(() => PlayPauseButton.Content = "⏸ 暂停");
            _player.Paused += (_, _) => Dispatcher.BeginInvoke(() => PlayPauseButton.Content = "⏯ 播放");
            _player.ESAdded += OnEsAdded;
            VideoView.MediaPlayer = _player;
        }
        catch (Exception ex)
        {
            _libvlc = null;
            _player = null;
            PlayerHint.Text = "LibVLC 初始化失败：" + ex.Message;
        }
    }

    private void OnEsAdded(object? sender, MediaPlayerESAddedEventArgs e)
    {
        if (e.Type != TrackType.Audio) return;
        Dispatcher.BeginInvoke(RefreshAudioTracks);
    }

    private void RefreshAudioTracks()
    {
        if (_player is null) return;
        AudioTrackBox.Items.Clear();
        try
        {
            var descriptions = _player.AudioTrackDescription;
            if (descriptions is { Length: > 0 })
            {
                foreach (var d in descriptions)
                {
                    var raw = d.Name;
                    if (string.IsNullOrEmpty(raw)) raw = "音轨 " + d.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    var label = raw.Contains("System", StringComparison.OrdinalIgnoreCase) ? "系统声音"
                        : raw.Contains("Microphone", StringComparison.OrdinalIgnoreCase) ? "麦克风"
                        : raw;
                    AudioTrackBox.Items.Add(new AudioTrackItem(d.Id, label));
                }
                AudioTrackBox.SelectedIndex = 0;
                AudioTrackBox.IsEnabled = AudioTrackBox.Items.Count > 1;
            }
        }
        catch
        {
            AudioTrackBox.IsEnabled = false;
        }
    }

    private sealed record AudioTrackItem(int Id, string Label)
    {
        public override string ToString() => Label;
    }

    private void OnAudioTrackChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_player is null || AudioTrackBox.SelectedItem is not AudioTrackItem item) return;
        try { _ = _player.SetAudioTrack(item.Id); }
        catch { /* best effort */ }
    }

    private void PlaySegment(DaySegment segment, double startSeconds = 0)
    {
        if (!segment.FileExists)
        {
            PlayerHint.Text = "段文件缺失，无法回放";
            PlayerHint.Visibility = Visibility.Visible;
            return;
        }
        _current = segment;
        PlayerHint.Visibility = Visibility.Collapsed;
        if (_libvlc is null || _player is null)
        {
            PlayerHint.Text = "LibVLC 不可用";
            PlayerHint.Visibility = Visibility.Visible;
            return;
        }
        _media?.Dispose();
        _media = new Media(_libvlc, segment.FilePath, FromType.FromPath);
        if (startSeconds > 0)
            _media.AddOption(":start-time=" + startSeconds.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture));
        // default volume leveling; segments are 2-track AAC
        _player.Play(_media);
        PlayPauseButton.IsEnabled = true;
        SeekSlider.IsEnabled = true;
        OpenFileButton.IsEnabled = true;
    }

    private void OnPlaybackEnded()
    {
        PlayPauseButton.Content = "⏯ 播放";
        SeekSlider.Value = 0;
        TimeLabel.Text = "";
        // auto-advance to the next segment of the day
        if (_current is null || _day.IsEmpty) return;
        var idx = _day.Segments.IndexOf(s => ReferenceEquals(s, _current));
        if (idx >= 0 && idx + 1 < _day.Segments.Count)
        {
            var next = _day.Segments[idx + 1];
            SegmentList.SelectedIndex = idx + 1;
            PlaySegment(next);
        }
    }

    private void OnPlayPause(object? sender, RoutedEventArgs e)
    {
        if (_player is null) return;
        if (_player.IsPlaying) _player.Pause();
        else if (_current is not null) _player.Play();
    }

    private void OnSeekDragStarted(object? sender, DragStartedEventArgs e)
    {
        _seeking = true;
    }

    private void OnSeekDragCompleted(object? sender, DragCompletedEventArgs e)
    {
        _seeking = false;
        SeekToSlider();
    }

    private void SeekToSlider()
    {
        if (_player is null || _current is null) return;
        var total = _current.DurationSec > 0 ? _current.DurationSec : _player.Media?.Duration / 1000.0 ?? 0;
        if (total <= 0) return;
        var target = SeekSlider.Value / 1000.0 * total;
        _player.SeekTo(TimeSpan.FromSeconds(target));
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (_player is null || _current is null || _seeking) return;
        if (!_player.IsPlaying) return;
        var total = _current.DurationSec > 0 ? _current.DurationSec : _player.Media?.Duration / 1000.0 ?? 0;
        if (total > 0)
        {
            var fraction = Math.Clamp(_player.Time / 1000.0 / total, 0, 1);
            SeekSlider.Value = fraction * 1000;
        }
        TimeLabel.Text = $"{TimeSpan.FromMilliseconds(_player.Time):hh\\:mm\\:ss} / {TimeSpan.FromSeconds(total):hh\\:mm\\:ss}";
    }

    private void OnOpenFile(object? sender, RoutedEventArgs e)
    {
        if (_current is null) return;
        Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + _current.FilePath + "\"") { UseShellExecute = true });
    }

    private void DisposePlayer()
    {
        CompositionTarget.Rendering -= OnCompositionRendering;
        try
        {
            _player?.Stop();
            _player?.Dispose();
            _media?.Dispose();
            _libvlc?.Dispose();
        }
        catch { /* best effort */ }
    }

    // ------------------------------------------------------------------ day selection

    private void RebuildCalendar()
    {
        CalendarGrid.Children.Clear();
        MonthLabel.Text = _calendarMonth.ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        // Monday-first grid; day 1 offset
        var first = new DateTime(_calendarMonth.Year, _calendarMonth.Month, 1);
        var mondayIndex = ((int)first.DayOfWeek + 6) % 7; // Mon=0 … Sun=6
        var daysInMonth = DateTime.DaysInMonth(first.Year, first.Month);
        var today = DateOnly.FromDateTime(DateTime.Today);
        for (var i = 0; i < mondayIndex; i++) CalendarGrid.Children.Add(new Border());
        for (var day = 1; day <= daysInMonth; day++)
        {
            var date = new DateOnly(first.Year, first.Month, day);
            var hasData = _daysWithData.Contains(date);
            var button = new Button
            {
                Content = day.ToString(System.Globalization.CultureInfo.InvariantCulture),
                Padding = new Thickness(2, 5, 2, 5),
                Margin = new Thickness(1),
                FontSize = 13,
                BorderThickness = new Thickness(0),
                Background = Brushes.Transparent,
                Foreground = date == _selectedDay ? FindResource("AccentBrush") as Brush
                    : hasData ? FindResource("TextBrush") as Brush
                    : FindResource("SecondaryBrush") as Brush,
                FontWeight = hasData || date == _selectedDay ? FontWeights.SemiBold : FontWeights.Normal,
                Tag = date,
                Cursor = Cursors.Hand,
            };
            if (hasData)
            {
                // small accent dot under the day number
                var grid = new Grid();
                grid.RowDefinitions.Add(new RowDefinition());
                grid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(3) });
                var number = new TextBlock
                {
                    Text = day.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    HorizontalAlignment = HorizontalAlignment.Center,
                };
                var dot = new Ellipse
                {
                    Width = 3, Height = 3,
                    Fill = FindResource("AccentBrush") as Brush,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    Visibility = date == _selectedDay ? Visibility.Collapsed : Visibility.Visible,
                };
                Grid.SetRow(number, 0);
                Grid.SetRow(dot, 1);
                grid.Children.Add(number);
                grid.Children.Add(dot);
                button.Content = grid;
            }
            button.Click += OnDayButton;
            if (date == today) button.BorderThickness = new Thickness(0, 0, 0, 1);
            CalendarGrid.Children.Add(button);
        }
    }

    private void OnDayButton(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: DateOnly date })
        {
            LoadDay(date);
        }
    }

    private void OnPrevMonth(object? sender, RoutedEventArgs e)
    {
        _calendarMonth = _calendarMonth.AddMonths(-1);
        RebuildCalendar();
    }

    private void OnNextMonth(object? sender, RoutedEventArgs e)
    {
        _calendarMonth = _calendarMonth.AddMonths(1);
        RebuildCalendar();
    }

    private void LoadDay(DateOnly day)
    {
        _selectedDay = day;
        _day = DayDataLoader.Load(_dataRoot, day);
        // stop current playback before switching days
        try { _player?.Stop(); } catch { }
        _current = null;
        PlayPauseButton.IsEnabled = false;
        SeekSlider.IsEnabled = false;
        OpenFileButton.IsEnabled = false;
        SeekSlider.Value = 0;
        TimeLabel.Text = "";
        AudioTrackBox.Items.Clear();
        PlayerHint.Text = _day.IsEmpty ? "该日无录制数据" : "选择一个时间段开始回放";
        PlayerHint.Visibility = Visibility.Visible;

        DayTitle.Text = day.ToString("yyyy-MM-dd ddd", System.Globalization.CultureInfo.InvariantCulture);
        DaySummary.Text = _day.IsEmpty ? ""
            : $"{_day.Segments.Count} 段 · 合计 {_day.TotalHours:F1} 小时 · " +
              FormatBytes(_day.Segments.Sum(s => s.Entry.Bytes));

        var rows = _day.Segments.Select(s => new SegmentRow
        {
            Segment = s,
            Thumb = LoadThumb(s.ThumbPath),
            MonitorsText = s.MonitorsText,
            AudioText = s.AudioText,
        }).ToList();
        SegmentList.ItemsSource = rows;
        SegmentList.SelectedIndex = -1;
        DrawTimeline();
        RebuildCalendar();
    }

    private static BitmapImage? LoadThumb(string? path)
    {
        if (path is null) return null;
        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(path);
            bmp.DecodePixelWidth = 192;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ timeline

    private void DrawTimeline()
    {
        Timeline.Children.Clear();
        var width = Timeline.ActualWidth > 0 ? Timeline.ActualWidth : 800;
        // hour gridlines
        for (var hour = 0; hour <= 24; hour += 3)
        {
            var x = hour / 24.0 * width;
            var line = new Rectangle
            {
                Width = 1, Height = 6,
                Fill = FindResource("BorderBrush") as Brush,
                VerticalAlignment = VerticalAlignment.Bottom,
            };
            Canvas.SetLeft(line, x);
            Canvas.SetTop(line, 20);
            Timeline.Children.Add(line);
        }
        foreach (var segment in _day.Segments)
        {
            var startFrac = TimeOfDayFraction(segment.Start);
            var endFrac = TimeOfDayFraction(segment.End);
            if (endFrac <= startFrac) endFrac = Math.Min(1, startFrac + 0.004); // min visible width
            var x = startFrac * width;
            var w = Math.Max(3, (endFrac - startFrac) * width);
            var block = new Rectangle
            {
                Width = w,
                Height = 14,
                RadiusX = 2, RadiusY = 2,
                Fill = segment.FileExists
                    ? FindResource("AccentDimBrush") as Brush
                    : FindResource("ErrorBrush") as Brush,
                Opacity = 0.9,
                Tag = segment,
                ToolTip = segment.TimeRange + " · " + FormatDuration(segment.DurationSec),
                Cursor = Cursors.Hand,
            };
            Canvas.SetLeft(block, x);
            Canvas.SetTop(block, 6);
            Timeline.Children.Add(block);
        }
    }

    private static double TimeOfDayFraction(DateTime time)
    {
        return Math.Clamp(time.TimeOfDay.TotalSeconds / 86400.0, 0, 1);
    }

    private void OnTimelineSizeChanged(object sender, SizeChangedEventArgs e) => DrawTimeline();

    private void OnTimelineClick(object sender, MouseButtonEventArgs e)
    {
        var pos = e.GetPosition(Timeline);
        var frac = pos.X / Math.Max(1, Timeline.ActualWidth);
        var target = frac * 86400.0; // seconds of day
        // pick the segment containing the click, else nearest
        DaySegment? best = null;
        var bestDist = double.MaxValue;
        foreach (var s in _day.Segments)
        {
            var start = s.Start.TimeOfDay.TotalSeconds;
            var end = s.End.TimeOfDay.TotalSeconds;
            if (target >= start && target <= end)
            {
                best = s;
                bestDist = 0;
                break;
            }
            var dist = target < start ? start - target : target - end;
            if (dist < bestDist) { bestDist = dist; best = s; }
        }
        if (best is null) return;
        var startSec = best.Start.TimeOfDay.TotalSeconds;
        var offset = Math.Max(0, target - startSec);
        var idx = _day.Segments.IndexOf(s => ReferenceEquals(s, best));
        SegmentList.SelectedIndex = idx;
        PlaySegment(best, offset);
    }

    // ------------------------------------------------------------------ helpers

    private void OnSegmentSelected(object? sender, SelectionChangedEventArgs e)
    {
        if (SegmentList.SelectedItem is not SegmentRow row) return;
        PlaySegment(row.Segment);
    }

    private static string FormatDuration(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? $"{(int)t.TotalHours}h{t.Minutes:00}m{t.Seconds:00}s"
            : $"{t.Minutes:00}m{t.Seconds:00}s";
    }

    private static string FormatBytes(long bytes) => bytes switch
    {
        >= 1024 * 1024 * 1024 => (bytes / (1024.0 * 1024 * 1024)).ToString("0.#", System.Globalization.CultureInfo.InvariantCulture) + " GB",
        >= 1024 * 1024 => (bytes / (1024.0 * 1024)).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " MB",
        _ => (bytes / 1024.0).ToString("0", System.Globalization.CultureInfo.InvariantCulture) + " KB",
    };
}

file static class ListExtensions
{
    public static int IndexOf<T>(this IReadOnlyList<T> list, Func<T, bool> predicate)
    {
        for (var i = 0; i < list.Count; i++)
        {
            if (predicate(list[i])) return i;
        }
        return -1;
    }
}
