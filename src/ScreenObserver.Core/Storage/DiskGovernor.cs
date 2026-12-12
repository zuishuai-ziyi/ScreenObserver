using System.IO;
using ScreenObserver.Core.Config;
using ScreenObserver.Core.Runtime;

namespace ScreenObserver.Core.Storage;

/// <summary>
/// 磁盘治理（PLN-001 3.5）：双层水位（当日数据配额 + 系统盘剩余空间）。
/// 手动清理入口 CleanOlderThan；水位强制 EnforceQuota 由上传/会话层周期调用。
/// 删除策略：优先删除最旧日期目录中已完成上传（done/skipped）的段；
/// 单纯 pending/failed 的段仅在空间临界时才整目录回收。
/// </summary>
public sealed class DiskGovernor
{
    private readonly AppPaths _paths;

    public DiskGovernor(AppPaths paths)
    {
        _paths = paths;
    }

    /// <summary>当前数据目录总字节数（按天目录汇总）。</summary>
    public long TotalDataBytes()
    {
        long total = 0;
        if (!Directory.Exists(_paths.DataDir)) return 0;
        foreach (var day in Directory.EnumerateDirectories(_paths.DataDir))
        {
            foreach (var file in Directory.EnumerateFiles(day))
            {
                try { total += new FileInfo(file).Length; }
                catch { /* racing writes */ }
            }
        }
        return total;
    }

    /// <summary>双层水位：quota = 数据目录总量；minFree = 系统盘剩余（绝对值与百分比取大）。</summary>
    public DiskWatermarkStatus CheckWatermark(DiskConfig config)
    {
        var total = TotalDataBytes();
        var overQuota = config.QuotaBytes > 0 && total >= config.QuotaBytes;

        var dataRoot = Path.GetPathRoot(_paths.DataDir) ?? "C:\\";
        var freeLow = false;
        long freeBytes = -1;
        try
        {
            var drive = new DriveInfo(dataRoot);
            if (drive.IsReady)
            {
                freeBytes = drive.AvailableFreeSpace;
                var thresholdBytes = (long)(drive.TotalSize * config.MinFreePercent / 100.0);
                var absolute = Math.Max(thresholdBytes, config.MinFreeBytes);
                freeLow = drive.AvailableFreeSpace <= absolute;
            }
        }
        catch
        {
            // drive info unavailable — only quota applies
        }

        return new DiskWatermarkStatus(total, freeBytes, overQuota, freeLow);
    }

    /// <summary>
    /// 手动清理：删除 keepFromDate 之前的整天目录。
    /// </summary>
    public (int removedFiles, long removedBytes) CleanOlderThan(DateTime keepFrom)
    {
        var removedFiles = 0;
        var removedBytes = 0L;
        if (!Directory.Exists(_paths.DataDir)) return (0, 0);

        foreach (var day in Directory.EnumerateDirectories(_paths.DataDir))
        {
            var name = Path.GetFileName(day);
            if (!DateOnly.TryParseExact(name, "yyyyMMdd",
                    System.Globalization.CultureInfo.InvariantCulture,
                    System.Globalization.DateTimeStyles.None, out var date)) continue;
            if (date >= DateOnly.FromDateTime(keepFrom)) continue;

            foreach (var file in Directory.EnumerateFiles(day))
            {
                try
                {
                    var info = new FileInfo(file);
                    removedBytes += info.Length;
                    info.Delete();
                    removedFiles++;
                }
                catch { /* best effort */ }
            }
            try { Directory.Delete(day, recursive: true); }
            catch { /* logs etc. still inside — fine */ }
        }
        return (removedFiles, removedBytes);
    }

    /// <summary>
    /// 水位强制（配额超限）：自最旧日期起删除已完成上传（done/skipped）的段 + 缩略图 + 清单行，
    /// 直到低于 quota×0.9。返回是否执行过删除。
    /// </summary>
    public bool EnforceQuota(DiskConfig config)
    {
        if (config.QuotaBytes <= 0) return false;
        var changed = false;
        var target = (long)(config.QuotaBytes * 0.9);
        var days = EnumerateDayDirectoriesOldestFirst().ToList();

        foreach (var day in days)
        {
            if (TotalDataBytes() <= target) break;
            var manifest = DailyManifest.OpenRead(day);
            if (manifest is null)
            {
                // 无法读取清单的旧目录：整体按最旧处理
                RemoveDayFiles(day);
                changed = true;
                continue;
            }

            var deletable = manifest.Segments
                .Where(s => s.Upload is "done" or "skipped")
                .OrderBy(s => s.Start)
                .ToList();
            foreach (var segment in deletable)
            {
                if (TotalDataBytes() <= target) break;
                if (DeleteSegmentFiles(day, manifest, segment)) changed = true;
            }
            // 目录空且无会话记录 → 删除整个日期目录
            if (manifest.Segments.Count == 0 && manifest.Sessions.Count == 0)
            {
                try { Directory.Delete(day, recursive: true); } catch { }
            }
        }
        return changed;
    }

    private IEnumerable<string> EnumerateDayDirectoriesOldestFirst()
    {
        if (!Directory.Exists(_paths.DataDir)) yield break;
        foreach (var day in Directory.EnumerateDirectories(_paths.DataDir)
                     .OrderBy(d => Path.GetFileName(d), StringComparer.Ordinal))
            yield return day;
    }

    private static void RemoveDayFiles(string day)
    {
        foreach (var file in Directory.EnumerateFiles(day))
        {
            try { File.Delete(file); }
            catch { }
        }
        try { Directory.Delete(day, recursive: true); } catch { }
    }

    private static bool DeleteSegmentFiles(string day, DailyManifest manifest, Storage.SegmentEntry segment)
    {
        var removed = false;
        var mediaPath = Path.Combine(day, segment.File);
        if (File.Exists(mediaPath))
        {
            try { File.Delete(mediaPath); removed = true; }
            catch { return false; }
        }
        if (!string.IsNullOrEmpty(segment.Thumb))
        {
            var thumbPath = Path.Combine(day, segment.Thumb);
            if (File.Exists(thumbPath))
            {
                try { File.Delete(thumbPath); } catch { }
            }
        }
        if (removed)
        {
            manifest.RemoveSegment(segment);
        }
        return removed;
    }
}

/// <summary>磁盘水位快照。</summary>
/// <param name="TotalDataBytes">数据目录总字节数。</param>
/// <param name="DriveFreeBytes">数据盘剩余字节数；-1 = 不可用。</param>
/// <param name="OverQuota">是否超过数据配额。</param>
/// <param name="FreeSpaceLow">系统盘剩余是否低于最小值。</param>
public sealed record DiskWatermarkStatus(long TotalDataBytes, long DriveFreeBytes, bool OverQuota, bool FreeSpaceLow)
{
    public bool ShouldPauseRecording => OverQuota || FreeSpaceLow;
}
