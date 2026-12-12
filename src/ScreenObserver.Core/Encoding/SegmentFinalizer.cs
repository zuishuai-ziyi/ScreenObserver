using System.Diagnostics;
using System.Security.Cryptography;
using ScreenObserver.Core.Encoding;
using ScreenObserver.Core.Logging;
using ScreenObserver.Core.Runtime;
using ScreenObserver.Core.Storage;

namespace ScreenObserver.Core.Encoding;

/// <summary>Receives finalized segments (upload queue hook, M3).</summary>
public interface ISegmentSink
{
    void Enqueue(string dayDirectory, SegmentEntry entry);
}

/// <summary>
/// Post-close segment pipeline (PLN-001 §3.7): rename .part → final, ffprobe validation,
/// SHA-256, mid-frame thumbnail, manifest append, upload enqueue.
/// </summary>
public sealed class SegmentFinalizer
{
    private readonly AppPaths _paths;
    private readonly ISegmentSink? _sink;

    public SegmentFinalizer(AppPaths paths, ISegmentSink? sink)
    {
        _paths = paths;
        _sink = sink;
    }
    /// <summary>Resolve the tool executable: configured path first, then beside the segment's own encoder binary.</summary>
    private static string ResolveTool(string configuredPath, string encoderPath, string toolFileName)
    {
        if (File.Exists(configuredPath)) return configuredPath;
        var beside = Path.Combine(Path.GetDirectoryName(encoderPath) ?? ".", toolFileName);
        return File.Exists(beside) ? beside : configuredPath;
    }

    /// <summary>Finish a closed segment. Never throws — failures downgrade the manifest entry.</summary>
    public async Task<SegmentEntry?> FinalizeAsync(
        SegmentEncoder encoder,
        IReadOnlyList<MonitorSummary> monitors,
        AudioDetail audio,
        int fps,
        string startIso,
        string endIso,
        string deviceId,
        string tz)
    {
        var partPath = encoder.OutputPath;
        // Segment with zero delivered video frames has nothing to review (instant idle-pause,
        // capture that never started, encoder that died before the first frame). Discard instead
        // of finalizing a audio-only stub and queueing it for upload.
        if (encoder.WrittenVideoFrames == 0)
        {
            try { if (File.Exists(partPath)) File.Delete(partPath); } catch { }
            Log.Info("empty segment discarded: " + Path.GetFileName(partPath));
            return null;
        }
        var finalPath = string.Concat(partPath.AsSpan(0, partPath.Length - ".part.mp4".Length), ".mp4");
        var dayDir = Path.GetDirectoryName(finalPath)!;
        var fileName = Path.GetFileName(finalPath);

        var probePath = ResolveTool(_paths.ProbePath, encoder.EncoderPath, "nxprobe.exe");
        var toolEncoderPath = ResolveTool(_paths.EncoderPath, encoder.EncoderPath, "nxenc.exe");
        var duration = await ValidateDurationAsync(partPath, probePath);

        long bytes = 0;
        string sha = "";
        string? thumb = null;
        try
        {
            if (File.Exists(partPath))
            {
                if (duration > 0)
                {
                    File.Move(partPath, finalPath);
                }
                else
                {
                    // invalid segment — keep the .part name so the reviewer skips it
                    Log.Warn("segment failed validation, keeping .part: " + fileName);
                    finalPath = partPath;
                }
                bytes = new FileInfo(finalPath).Length;
                sha = await ComputeShaAsync(finalPath);
                thumb = ExtractThumbnail(finalPath, duration, toolEncoderPath);
            }
        }
        catch (Exception ex)
        {
            Log.Warn("finalize failed for " + fileName + ": " + ex.Message);
        }

        var entry = new SegmentEntry(
            File: Path.GetFileName(finalPath),
            Start: startIso,
            End: endIso,
            DurationSec: Math.Round(duration, 1),
            Monitors: monitors,
            Audio: audio,
            Fps: fps,
            Encoder: encoder.VideoEncoder,
            Bytes: bytes,
            Sha256: sha,
            Protected: false,
            Thumb: thumb,
            Upload: "pending");

        try
        {
            var manifest = OpenManifest(dayDir, deviceId, tz);
            manifest.AddSegment(entry);
            _sink?.Enqueue(dayDir, entry);
        }
        catch (Exception ex)
        {
            Log.Error("manifest update failed for " + fileName + ": " + ex.Message);
        }

        return entry;
    }

    private static DailyManifest OpenManifest(string dayDir, string deviceId, string tz)
    {
        var date = DateOnly.TryParseExact(
            Path.GetFileName(dayDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
            "yyyyMMdd",
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.None,
            out var parsed)
            ? parsed.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture)
            : "";
        var manifest = new DailyManifest(dayDir);
        if (!File.Exists(Path.Combine(dayDir, DailyManifest.FileName)))
        {
            manifest = DailyManifest.CreateForDay(dayDir, deviceId, date, tz);
        }
        else if (string.IsNullOrEmpty(manifest.DeviceId))
        {
            manifest = DailyManifest.CreateForDay(dayDir, deviceId, date, tz);
        }
        return manifest;
    }

    /// <summary>Validate via nxprobe (renamed ffprobe): duration > 0.0.</summary>
    public async Task<double> ValidateDurationAsync(string mediaPath, string? probePath = null)
    {
        return await ValidateDurationWithAsync(mediaPath, probePath ?? _paths.ProbePath);
    }
    private static async Task<double> ValidateDurationWithAsync(string mediaPath, string probePath)
    {
        try
        {
            if (!File.Exists(mediaPath)) return 0;
            if (!File.Exists(probePath)) return -1; // unknown, allow
            var psi = new ProcessStartInfo
            {
                FileName = probePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-v");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-show_entries");
            psi.ArgumentList.Add("format=duration");
            psi.ArgumentList.Add("-of");
            psi.ArgumentList.Add("csv=p=0");
            psi.ArgumentList.Add(mediaPath);

            using var process = Process.Start(psi);
            if (process == null) return -1;
            var stdoutTask = process.StandardOutput.ReadToEndAsync();
            try
            {
                await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                try { process.Kill(true); } catch { }
                return 0;
            }
            var text = (await stdoutTask).Trim();
            if (process.ExitCode == 0 &&
                double.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, out var duration))
            {
                return duration;
            }
            return 0;
        }
        catch (Exception ex)
        {
            Log.Warn("probe failed for " + Path.GetFileName(mediaPath) + ": " + ex.Message);
            return -1;
        }
    }

    private static async Task<string> ComputeShaAsync(string filePath)
    {
        try
        {
            await using var stream = File.OpenRead(filePath);
            var hash = await SHA256.HashDataAsync(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch
        {
            return "";
        }
    }

    private static string? ExtractThumbnail(string mediaPath, double durationSeconds, string encoderToolPath)
    {
        try
        {
            if (durationSeconds <= 0 || !File.Exists(encoderToolPath)) return null;
            var thumbPath = Path.ChangeExtension(mediaPath, ".jpg");
            var mid = Math.Max(0, durationSeconds / 2).ToString("0.###", System.Globalization.CultureInfo.InvariantCulture);

            var psi = new ProcessStartInfo
            {
                FileName = encoderToolPath,
                UseShellExecute = false,
                RedirectStandardError = true,
                RedirectStandardOutput = true,
                CreateNoWindow = true,
            };
            psi.ArgumentList.Add("-hide_banner");
            psi.ArgumentList.Add("-loglevel");
            psi.ArgumentList.Add("error");
            psi.ArgumentList.Add("-ss");
            psi.ArgumentList.Add(mid);
            psi.ArgumentList.Add("-i");
            psi.ArgumentList.Add(mediaPath);
            psi.ArgumentList.Add("-frames:v");
            psi.ArgumentList.Add("1");
            psi.ArgumentList.Add("-vf");
            psi.ArgumentList.Add("scale=320:-2");
            psi.ArgumentList.Add("-q:v");
            psi.ArgumentList.Add("4");
            psi.ArgumentList.Add("-y");
            psi.ArgumentList.Add(thumbPath);

            using var process = Process.Start(psi);
            if (process == null) return null;
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(true); } catch { }
                return null;
            }
            return File.Exists(thumbPath) ? Path.GetFileName(thumbPath) : null;
        }
        catch (Exception ex)
        {
            Log.Warn("thumbnail failed for " + Path.GetFileName(mediaPath) + ": " + ex.Message);
            return null;
        }
    }
}
