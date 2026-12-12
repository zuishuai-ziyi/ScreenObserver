using ScreenObserver.Core.Config;
using ScreenObserver.Core.Runtime;
using ScreenObserver.Core.Storage;
using ScreenObserver.Core.Upload;
using Xunit;

namespace Core.Tests;

public class QueueDbTests : IDisposable
{
    private readonly string _dbPath;

    public QueueDbTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "so-queue-" + Guid.NewGuid().ToString("N") + ".db");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { File.Delete(_dbPath); } catch { /* best effort */ }
    }

    [Fact]
    public void Enqueue_Dequeues_MarksDone()
    {
        using var db = new QueueDb(_dbPath);
        var task = db.Enqueue("20261212/seg1.mp4", @"C:\data\20261212\seg1.mp4", 1024, "abc");

        Assert.NotNull(task);
        Assert.Equal(UploadState.Pending, task!.State);
        Assert.Equal(0, task.Attempts);

        var batch = db.DequeueNext(10, 0);
        Assert.Single(batch);
        Assert.Equal(task.Id, batch[0].Id);

        db.MarkUploading(task.Id);
        Assert.Equal(1, db.CountByState(UploadState.Uploading));

        db.MarkDone(task.Id);
        Assert.Equal(1, db.CountByState(UploadState.Done));
        Assert.Equal(0, db.CountByState(UploadState.Pending));
        Assert.Empty(db.DequeueNext(10, 0));
    }

    [Fact]
    public void Enqueue_DedupsByRelativePath()
    {
        using var db = new QueueDb(_dbPath);
        var first = db.Enqueue("20261212/seg1.mp4", @"C:\a.mp4", 1024, null);
        var second = db.Enqueue("20261212/seg1.mp4", @"C:\a-again.mp4", 2048, null);
        Assert.NotNull(first);
        Assert.Null(second);
    }

    [Fact]
    public void FailedTasks_RetryWithAttemptLimit()
    {
        using var db = new QueueDb(_dbPath);
        var t1 = db.Enqueue("d/a.mp4", @"C:\a.mp4", 1, null)!;
        db.Enqueue("d/b.mp4", @"C:\b.mp4", 1, null);

        // Fail one task twice (two attempts burned).
        db.MarkFailed(t1.Id, "boom", maxAttempts: 2);
        db.MarkFailed(t1.Id, "boom again", 2);

        // With maxAttempts=2, the failed task (attempts=2) is exhausted...
        var exhausted = db.DequeueNext(10, 2);
        Assert.DoesNotContain(exhausted, t => t.Id == t1.Id);

        // ...but with unlimited (0) it is retried.
        var unlimited = db.DequeueNext(10, 0);
        Assert.Contains(unlimited, t => t.Id == t1.Id);

        // RetryAllFailed flips everything back to pending.
        var reset = db.RetryAllFailed();
        Assert.Equal(1, reset);
        Assert.Equal(2, db.CountByState(UploadState.Pending)); // t1 reset + task b still pending
    }

    [Fact]
    public void FlushPending_KeepsDone()
    {
        using var db = new QueueDb(_dbPath);
        var keep = db.Enqueue("d/done.mp4", @"C:\done.mp4", 1, null)!;
        db.MarkDone(keep.Id);
        db.Enqueue("d/pending.mp4", @"C:\pending.mp4", 1, null);
        db.Enqueue("d/failed.mp4", @"C:\failed.mp4", 1, null);

        var removed = db.FlushPending();
        Assert.Equal(2, removed);
        Assert.Equal(1, db.CountByState(UploadState.Done));
        Assert.Equal(0, db.CountByState(UploadState.Pending));
    }

    [Fact]
    public void ListPending_IncludesUploading()
    {
        using var db = new QueueDb(_dbPath);
        var a = db.Enqueue("d/a.mp4", @"C:\a.mp4", 1, null)!;
        db.Enqueue("d/b.mp4", @"C:\b.mp4", 1, null);
        db.MarkUploading(a.Id);
        Assert.Equal(2, db.ListPending(10).Count);
    }
}

public class DailyManifestTests : IDisposable
{
    private readonly string _dir;

    public DailyManifestTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), "so-manifest-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_dir);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private static SegmentEntry MakeSegment(string file, string upload = "pending") => new(
        File: file,
        Start: "2026-12-12T09:00:00",
        End: "2026-12-12T09:10:00",
        DurationSec: 600,
        Monitors: [new MonitorSummary("\\\\.\\DISPLAY1", 1920, 1080)],
        Audio: new AudioDetail(System: true, Mic: false, DroppedMs: 0),
        Fps: 10,
        Encoder: "h264_nvenc",
        Bytes: 12345,
        Sha256: "deadbeef",
        Protected: false,
        Thumb: null,
        Upload: upload);

    [Fact]
    public void CreateWrite_Read_RoundTrip()
    {
        var manifest = DailyManifest.CreateForDay(_dir, "device-1", "2026-12-12", "+08:00");
        manifest.AddSession(new SessionEntry(
            Start: "2026-12-12T09:00:00",
            End: "2026-12-12T12:00:00",
            Source: "schedule",
            Audio: new AudioSummary(System: true, Mic: true),
            EndedBy: "windowEnd"));
        var added = manifest.AddSegment(MakeSegment("090000_0001_DISPLAY1.mp4", "done"));

        Assert.NotNull(added);

        var read = DailyManifest.OpenRead(_dir);
        Assert.NotNull(read);
        Assert.Equal("device-1", read!.DeviceId);
        Assert.Equal("2026-12-12", read.Date);
        Assert.Single(read.Sessions);
        Assert.Single(read.Segments);
        Assert.Equal("done", read.Segments[0].Upload);
    }

    [Fact]
    public void UpdateSegmentUpload_Persists()
    {
        var manifest = DailyManifest.CreateForDay(_dir, "device-1", "2026-12-12", "+08:00");
        manifest.AddSegment(MakeSegment("seg.mp4", "pending"));

        manifest.UpdateSegmentUpload("seg.mp4", "done");

        var read = DailyManifest.OpenRead(_dir);
        Assert.Equal("done", read!.Segments[0].Upload);
    }

    [Fact]
    public void RemoveSegment_RemovesAndPersists()
    {
        var manifest = DailyManifest.CreateForDay(_dir, "device-1", "2026-12-12", "+08:00");
        manifest.AddSegment(MakeSegment("a.mp4"));
        manifest.AddSegment(MakeSegment("b.mp4"));

        Assert.True(manifest.RemoveSegment(manifest.Segments[0]));

        var read = DailyManifest.OpenRead(_dir);
        Assert.Single(read!.Segments);
        Assert.Equal("b.mp4", read.Segments[0].File);
    }

    [Fact]
    public void OpenRead_MissingDirectory_ReturnsNull()
    {
        Assert.Null(DailyManifest.OpenRead(Path.Combine(_dir, "no-such-day")));
    }

    [Fact]
    public void OpenRead_MissingManifestFile_ReturnsNull()
    {
        Directory.CreateDirectory(Path.Combine(_dir, "empty"));
        Assert.Null(DailyManifest.OpenRead(Path.Combine(_dir, "empty")));
    }
}

public class DiskGovernorTests : IDisposable
{
    private readonly string _root;

    public DiskGovernorTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "so-disk-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    private void WriteJunkDay(string day, int bytes)
    {
        // AppPaths.ForRoot(root) puts day directories under root\data.
        var dir = Path.Combine(_root, "data", day);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "x.bin"), new string('x', bytes));
    }

    [Fact]
    public void CheckWatermark_QuotaEnforced()
    {
        // The test root sits on the real system drive; free space is whatever it is,
        // but quota can be made tiny so the quota path is deterministic.
        WriteJunkDay("20261201", 2000);
        var governor = new DiskGovernor(AppPathsForTests(_root));

        var status = governor.CheckWatermark(new DiskConfig { QuotaBytes = 1000, MinFreeBytes = 0, MinFreePercent = 0 });
        Assert.True(status.OverQuota);
        Assert.True(status.ShouldPauseRecording);
        Assert.True(status.TotalDataBytes >= 2000);
    }

    [Fact]
    public void CheckWatermark_FreeSpaceLow_WhenDiskFull()
    {
        WriteJunkDay("20261201", 100);
        var governor = new DiskGovernor(AppPathsForTests(_root));

        // Demand 1PB free — no drive satisfies that.
        var status = governor.CheckWatermark(new DiskConfig { QuotaBytes = long.MaxValue, MinFreeBytes = 1L << 50, MinFreePercent = 0 });
        Assert.True(status.FreeSpaceLow);
        Assert.True(status.ShouldPauseRecording);
    }

    [Fact]
    public void CleanOlderThan_RemovesDayDirectories()
    {
        WriteJunkDay("20261201", 100);
        WriteJunkDay("20261202", 100);
        WriteJunkDay("20261210", 100);
        var governor = new DiskGovernor(AppPathsForTests(_root));

        var (files, bytes) = governor.CleanOlderThan(new DateTime(2026, 12, 5));

        Assert.Equal(2, files);
        Assert.False(Directory.Exists(Path.Combine(_root, "data", "20261201")));
        Assert.False(Directory.Exists(Path.Combine(_root, "data", "20261202")));
        Assert.True(Directory.Exists(Path.Combine(_root, "data", "20261210")));
    }

    [Fact]
    public void EnforceQuota_DeletesOldestDoneSegments()
    {
        // Two days; oldest day has a done segment; newest has pending.
        var oldDir = Path.Combine(_root, "data", "20261201");
        var newDir = Path.Combine(_root, "data", "20261202");
        foreach (var (dir, upload) in new[] { (oldDir, "done"), (newDir, "pending") })
        {
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, "seg.mp4"), new string('x', 1000));
            var manifest = DailyManifest.CreateForDay(dir, "dev", dir.Substring(dir.Length - 8), "+08:00");
            manifest.AddSegment(new SegmentEntry(
                File: "seg.mp4", Start: "2026-12-01T09:00:00", End: "2026-12-01T09:10:00",
                DurationSec: 600, Monitors: [new MonitorSummary("\\\\.\\DISPLAY1", 100, 100)],
                Audio: new AudioDetail(true, false, 0), Fps: 10, Encoder: "libopenh264",
                Bytes: 1000, Sha256: "x", Protected: false, Thumb: null, Upload: upload));
        }

        var governor = new DiskGovernor(AppPathsForTests(_root));
        var removed = governor.EnforceQuota(new DiskConfig { QuotaBytes = 100, MinFreeBytes = 0, MinFreePercent = 0 });

        Assert.True(removed);
        Assert.False(File.Exists(Path.Combine(oldDir, "seg.mp4"))); // done + oldest deleted
        Assert.True(File.Exists(Path.Combine(newDir, "seg.mp4"))); // pending kept
    }

    private static AppPaths AppPathsForTests(string root) => AppPaths.ForRoot(root);
}
