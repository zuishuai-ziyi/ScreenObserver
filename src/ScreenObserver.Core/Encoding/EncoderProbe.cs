using System.Collections.Concurrent;
using System.Diagnostics;
using ScreenObserver.Core.Logging;

namespace ScreenObserver.Core.Encoding;

/// <summary>
/// Probes the nxenc binary: version, available encoders, and hardware-accelerated H.264
/// selection (PLN-001 §3.6). Results cached per executable path.
/// </summary>
public sealed record EncoderInfo(
    bool Available,
    string VersionLine,
    string VideoEncoder,
    bool HasOpenH264)
{
    public static EncoderInfo Unavailable(string reason) => new(false, reason, "mpeg4", false);
}

public static class EncoderProbe
{
    private static readonly ConcurrentDictionary<string, EncoderInfo> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static EncoderInfo Get(string encoderPath)
    {
        return Cache.GetOrAdd(encoderPath, Probe);
    }

    private static EncoderInfo Probe(string encoderPath)
    {
        if (!File.Exists(encoderPath))
        {
            return EncoderInfo.Unavailable("encoder not found: " + encoderPath);
        }

        var version = Run(encoderPath, ["-hide_banner", "-version"], out var versionOk);
        if (!versionOk || string.IsNullOrWhiteSpace(version))
        {
            return EncoderInfo.Unavailable("encoder -version failed");
        }

        var hasOpenH264 = Run(encoderPath,
            ["-hide_banner", "-encoders"], out var encOk)
            .Contains("libopenh264", StringComparison.Ordinal);

        foreach (var encoder in MediaLayout.EncoderOrder)
        {
            if (encoder == "mpeg4") break; // always available in these builds
            if (encoder == "libopenh264" && !hasOpenH264) continue;

            Run(encoderPath, MediaLayout.EncoderProbeArgs(encoder), out var ok);
            if (ok)
            {
                Log.Info("encoder probe: using " + encoder);
                return new EncoderInfo(true, FirstLine(version), encoder, hasOpenH264);
            }
        }

        Log.Info("encoder probe: no h264 encoder available, falling back to mpeg4");
        return new EncoderInfo(true, FirstLine(version), "mpeg4", hasOpenH264);
    }

    private static string FirstLine(string text)
    {
        var idx = text.IndexOf('\n');
        return idx > 0 ? text[..idx].Trim() : text.Trim();
    }

    /// <summary>Run the encoder, return combined stdout+stderr, success flag via exit code 0.</summary>
    internal static string Run(string exePath, IReadOnlyList<string> args, out bool exitedZero)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                StandardOutputEncoding = System.Text.Encoding.UTF8,
                StandardErrorEncoding = System.Text.Encoding.UTF8,
            };
            foreach (var a in args) psi.ArgumentList.Add(a);

            using var process = Process.Start(psi);
            if (process == null)
            {
                exitedZero = false;
                return string.Empty;
            }

            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(15000))
            {
                try { process.Kill(true); } catch { }
                exitedZero = false;
                return string.Empty;
            }

            exitedZero = process.ExitCode == 0;
            return outputTask.Result + errorTask.Result;
        }
        catch (Exception ex)
        {
            Log.Warn("encoder probe run failed: " + ex.Message);
            exitedZero = false;
            return string.Empty;
        }
    }
}
