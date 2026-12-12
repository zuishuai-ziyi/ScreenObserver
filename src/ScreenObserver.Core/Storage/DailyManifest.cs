using System.Text.Json;
using System.Text.Json.Serialization;

namespace ScreenObserver.Core.Storage;

/// <summary>One recording session (contiguous recording interval) in the daily manifest (§4.4).</summary>
public sealed record SessionEntry(
    string Start,
    string End,
    string Source,           // schedule | manual
    AudioSummary Audio,
    string EndedBy);          // windowEnd | manualStop | shutdown | degraded | configChange

public sealed record AudioSummary(bool System, bool Mic);

public sealed record MonitorSummary(string Key, int W, int H);

public sealed record AudioDetail(bool System, bool Mic, long DroppedMs);

public sealed record SegmentEntry(
    string File,
    string Start,
    string End,
    double DurationSec,
    IReadOnlyList<MonitorSummary> Monitors,
    AudioDetail Audio,
    int Fps,
    string Encoder,
    long Bytes,
    string Sha256,
    bool Protected,
    string? Thumb,
    string Upload);           // pending | done | skipped | failed

/// <summary>
/// Daily manifest.json (§4.4): read-modify-write with atomic replace. Written by the recorder,
/// read by the uploader and external tooling.
/// </summary>
public sealed class DailyManifest
{
    public const string FileName = "manifest.json";

    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _manifestPath;
    private readonly object _lock = new();

    public int Version { get; private set; } = 1;
    public string DeviceId { get; private set; } = "";
    public string Date { get; private set; } = "";
    public string Tz { get; private set; } = "";

    public IReadOnlyList<SessionEntry> Sessions => _sessions;
    public IReadOnlyList<SegmentEntry> Segments => _segments;

    /// <summary>Remove a segment row (disk governor prune) and persist.</summary>
    public bool RemoveSegment(SegmentEntry entry)
    {
        lock (_lock)
        {
            var removed = _segments.Remove(entry);
            if (removed) Write();
            return removed;
        }
    }

    private List<SessionEntry> _sessions = [];
    private List<SegmentEntry> _segments = [];

    public string Directory => System.IO.Path.GetDirectoryName(_manifestPath)!;

    public DailyManifest(string dayDirectory)
    {
        _manifestPath = System.IO.Path.Combine(dayDirectory, FileName);
        Reload();
    }

    /// <summary>Read-only accessor: null when the day has no manifest yet.</summary>
    public static DailyManifest? OpenRead(string dayDirectory)
    {
        if (!File.Exists(System.IO.Path.Combine(dayDirectory, FileName))) return null;
        var manifest = new DailyManifest(dayDirectory);
        return string.IsNullOrEmpty(manifest.DeviceId) ? null : manifest;
    }

    public bool Reload()
    {
        lock (_lock)
        {
            if (!File.Exists(_manifestPath))
            {
                _sessions = [];
                _segments = [];
                return true;
            }
            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(_manifestPath));
                var root = doc.RootElement;
                Version = root.TryGetProperty("version", out var v) ? v.GetInt32() : 1;
                DeviceId = root.TryGetProperty("deviceId", out var d) ? d.GetString() ?? "" : "";
                Date = root.TryGetProperty("date", out var dt) ? dt.GetString() ?? "" : "";
                Tz = root.TryGetProperty("tz", out var tz) ? tz.GetString() ?? "" : "";
                _sessions = root.TryGetProperty("sessions", out var s)
                    ? s.Deserialize<List<SessionEntry>>(JsonOpts) ?? []
                    : [];
                _segments = root.TryGetProperty("segments", out var sg)
                    ? sg.Deserialize<List<SegmentEntry>>(JsonOpts) ?? []
                    : [];
                return true;
            }
            catch
            {
                // corrupt manifest — start over rather than block recording
                _sessions = [];
                _segments = [];
                return false;
            }
        }
    }

    /// <summary>Append a session row and persist atomically.</summary>
    public void AddSession(SessionEntry entry)
    {
        lock (_lock)
        {
            _sessions.Add(entry);
            Write();
        }
    }

    /// <summary>Append a segment row and persist atomically. Returns the written entry.</summary>
    public SegmentEntry AddSegment(SegmentEntry entry)
    {
        lock (_lock)
        {
            _segments.Add(entry);
            Write();
            return entry;
        }
    }

    public void UpdateSegmentUpload(string file, string uploadState)
    {
        lock (_lock)
        {
            var idx = _segments.FindIndex(s => s.File == file);
            if (idx < 0) return;
            _segments[idx] = _segments[idx] with { Upload = uploadState };
            Write();
        }
    }

    internal void Write()
    {
        DirectoryCreate();
        var payload = new
        {
            version = Version,
            deviceId = DeviceId,
            date = Date,
            tz = Tz,
            sessions = _sessions,
            segments = _segments,
        };
        var json = JsonSerializer.Serialize(payload, JsonOpts);
        var temp = _manifestPath + ".tmp";
        File.WriteAllText(temp, json);
        if (File.Exists(_manifestPath))
        {
            File.Replace(temp, _manifestPath, null);
        }
        else
        {
            File.Move(temp, _manifestPath);
        }
    }

    private void DirectoryCreate()
    {
        var dir = System.IO.Path.GetDirectoryName(_manifestPath);
        if (!string.IsNullOrEmpty(dir)) System.IO.Directory.CreateDirectory(dir);
    }

    /// <summary>Header fields for a fresh day manifest.</summary>
    public static DailyManifest CreateForDay(string dayDirectory, string deviceId, string date, string tz)
    {
        var m = new DailyManifest(dayDirectory)
        {
            DeviceId = deviceId,
            Date = date,
            Tz = tz,
        };
        m.Write();
        return m;
    }
}
