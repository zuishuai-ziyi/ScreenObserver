using System.IO;
using ScreenObserver.Core.Storage;
namespace Reviewer;

/// <summary>One reviewable segment: manifest entry + resolved paths (read-only, PLN-001 §3.14).</summary>
public sealed record DaySegment(
    SegmentEntry Entry,
    string FilePath,
    string? ThumbPath,
    bool FileExists,
    DateTime Start,
    DateTime End,
    double DurationSec,
    string MonitorsText,
    string AudioText)
{
    public string TimeRange => Start.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture) + " – " + End.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
}

/// <summary>A day with recorded data.</summary>
public sealed record DayData(DateOnly Day, IReadOnlyList<DaySegment> Segments, string Directory, double TotalHours)
{
    public static readonly DayData Empty = new(DateOnly.MinValue, [], "", 0);
    public bool IsEmpty => Segments.Count == 0;
}

/// <summary>Reads day manifests under a data root. Never writes (PLN-001 §3.14: 数据只读).</summary>
public static class DayDataLoader
{
    /// <summary>Days that have a manifest with at least one segment.</summary>
    public static List<DateOnly> DaysWithData(string dataRoot)
    {
        var days = new List<DateOnly>();
        try
        {
            if (!Directory.Exists(dataRoot)) return days;
            foreach (var dir in Directory.EnumerateDirectories(dataRoot))
            {
                var name = Path.GetFileName(dir);
                if (name.Length != 8) continue;
                if (!DateOnly.TryParseExact(name, "yyyyMMdd",
                        System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.None, out var day)) continue;
                var manifest = Path.Combine(dir, "manifest.json");
                if (!File.Exists(manifest)) continue;
                days.Add(day);
            }
            days.Sort();
        }
        catch { /* best effort */ }
        return days;
    }

    /// <summary>Load one day's segments from its manifest.</summary>
    public static DayData Load(string dataRoot, DateOnly day)
    {
        try
        {
            var dir = Path.Combine(dataRoot, day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));
            if (!Directory.Exists(dir)) return DayData.Empty;
            var manifest = DailyManifest.OpenRead(dir);
            if (manifest is null || manifest.Segments.Count == 0) return new DayData(day, [], dir, 0);
            var segments = new List<DaySegment>();
            foreach (var entry in manifest.Segments)
            {
                var file = Path.Combine(dir, entry.File);
                var exists = entry.DurationSec > 0 && File.Exists(file);
                var thumb = entry.Thumb is null ? null : Path.Combine(dir, entry.Thumb);
                if (thumb is not null && !File.Exists(thumb)) thumb = null;
                var start = ParseIso(entry.Start) ?? day.ToDateTime(TimeOnly.MinValue);
                var end = ParseIso(entry.End) ?? start.AddSeconds(entry.DurationSec);
                var dur = entry.DurationSec > 0 ? entry.DurationSec : Math.Max(0, (end - start).TotalSeconds);
                var monitors = string.Join(" + ", entry.Monitors.Select(m => $"{m.W}x{m.H}"));
                if (entry.Monitors.Count > 1) monitors = entry.Monitors.Count + " 屏 " + monitors;
                var audio = new List<string>();
                if (entry.Audio.System) audio.Add("系统");
                if (entry.Audio.Mic) audio.Add("麦克风");
                if (entry.Audio.DroppedMs > 0) audio.Add($"丢 {entry.Audio.DroppedMs / 1000.0:F1}s");
                var audioText = audio.Count == 0 ? "无" : string.Join(" / ", audio);
                segments.Add(new DaySegment(entry, file, thumb, exists, start, end, dur, monitors, audioText));
            }
            var totalHours = segments.Sum(s => s.DurationSec) / 3600.0;
            return new DayData(day, segments, dir, totalHours);
        }
        catch
        {
            return DayData.Empty;
        }
    }

    private static DateTime? ParseIso(string? iso)
    {
        if (string.IsNullOrWhiteSpace(iso)) return null;
        return DateTime.TryParse(iso, System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeLocal, out var dt) ? dt : null;
    }
}
