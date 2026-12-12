namespace ScreenObserver.Core.Encoding;

/// <summary>Video input description (per monitor, raw BGRA pipe).</summary>
public sealed record VideoSourceFormat(int Width, int Height, int Fps);

/// <summary>Audio input description (s16le pipe).</summary>
public sealed record AudioSourceFormat(int SampleRate, int Channels);

/// <summary>
/// ffmpeg (nxenc) command line layout for one segment (PLN-001 §3.6/§3.7).
/// One encoder process per segment; all monitors + both audio tracks map into the same fMP4.
/// </summary>
public static class MediaLayout
{
    public const string DefaultQuality = "balanced";

    /// <summary>Bitrate in bps for the given quality preset ("high"/"balanced"/"compact").</summary>
    public static int VideoBitrate(string quality, int width, int height, int fps)
    {
        var bpp = quality.ToLowerInvariant() switch
        {
            "high" => 0.25,
            "compact" => 0.06,
            _ => 0.15,
        };
        var bitrate = (int)(width * (long)height * fps * bpp);
        return Math.Clamp(bitrate, 300_000, 12_000_000);
    }

    /// <summary>GOP = 2 s for timeline scrubbing (D18).</summary>
    public static int Gop(int fps) => Math.Max(2, fps * 2);

    public static string PipeName(string identity, long sessionSeq, long segmentSeq, string suffix)
    {
        return $"\\\\.\\pipe\\so-{identity}-{sessionSeq}-{segmentSeq}-{suffix}";
    }

    public static IReadOnlyList<string> VideoPipeNames(string identity, long sessionSeq, long segmentSeq, int count)
    {
        var names = new string[count];
        for (var i = 0; i < count; i++) names[i] = PipeName(identity, sessionSeq, segmentSeq, "v" + i);
        return names;
    }

    public static string AudioPipeName(string identity, long sessionSeq, long segmentSeq, int index)
    {
        return PipeName(identity, sessionSeq, segmentSeq, "a" + index);
    }

    /// <summary>
    /// Build the full nxenc argument list (no "ffmpeg" executable name, no output "-y").
    /// </summary>
    public static IReadOnlyList<string> BuildArgs(
        string outputPath,
        IReadOnlyList<VideoSourceFormat> videos,
        IReadOnlyList<AudioSourceFormat> audios,
        string quality,
        string videoEncoder,
        string identity,
        long sessionSeq,
        long segmentSeq,
        int maxWidth)
    {
        var args = new List<string>
        {
            "-hide_banner",
            "-loglevel", "warning",
            "-nostats",
        };

        // ---- inputs: video pipes then audio pipes ----
        for (var i = 0; i < videos.Count; i++)
        {
            var v = videos[i];
            args.AddRange([
                "-f", "rawvideo",
                "-pix_fmt", "bgra",
                "-framerate", v.Fps.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-video_size", $"{v.Width}x{v.Height}",
                "-i", PipeName(identity, sessionSeq, segmentSeq, "v" + i),
            ]);
        }
        for (var j = 0; j < audios.Count; j++)
        {
            var a = audios[j];
            args.AddRange([
                "-f", "s16le",
                "-ar", a.SampleRate.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-ac", a.Channels.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "-i", PipeName(identity, sessionSeq, segmentSeq, "a" + j),
            ]);
        }

        // ---- stream mapping ----
        for (var i = 0; i < videos.Count; i++) args.AddRange(["-map", $"{i}:v"]);
        for (var j = 0; j < audios.Count; j++) args.AddRange(["-map", $"{videos.Count + j}:a"]);

        // ---- video codec ----
        var gop = Gop(videos.Count > 0 ? videos[0].Fps : 10);
        for (var i = 0; i < videos.Count; i++)
        {
            var v = videos[i];
            var bitrate = VideoBitrate(quality, v.Width, v.Height, v.Fps);
            switch (videoEncoder)
            {
                case "libopenh264":
                    args.AddRange(["-c:v:" + i, "libopenh264", "-b:v:" + i, bitrate.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                    break;
                case "h264_nvenc":
                case "h264_amf":
                case "h264_qsv":
                    args.AddRange(["-c:v:" + i, videoEncoder, "-b:v:" + i, bitrate.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                    break;
                default: // mpeg4 fallback
                    var q = quality.ToLowerInvariant() switch { "high" => 3, "compact" => 7, _ => 5 };
                    args.AddRange(["-c:v:" + i, "mpeg4", "-q:v:" + i, q.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                    break;
            }
            args.AddRange(["-g", gop.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
        }

        // optional downscale (keeps aspect, even height)
        if (maxWidth > 0)
        {
            args.AddRange(["-vf", $"scale=min(iw\\,{maxWidth}):-2"]);
        }

        // ---- audio codec ----
        for (var j = 0; j < audios.Count; j++)
        {
            var kbps = j == 0 ? 96 : 64; // system 96k, mic 64k
            args.AddRange([
                "-c:a:" + j, "aac",
                "-b:a:" + j, kbps + "k",
                "-metadata:s:a:" + j, "title=" + (j == 0 ? "System" : "Microphone"),
            ]);
        }

        // ---- crash-safe fragmented output ----
        args.AddRange([
            "-movflags", "+frag_keyframe+empty_moov+default_base_moof",
            "-f", "mp4",
            outputPath,
        ]);
        return args;
    }

    /// <summary>Encoder selection order (PLN-001 §3.6).</summary>
    public static readonly IReadOnlyList<string> EncoderOrder = ["h264_nvenc", "h264_amf", "h264_qsv", "libopenh264", "mpeg4"];

    /// <summary>Probe command arguments testing whether an encoder works in this build.</summary>
    public static IReadOnlyList<string> EncoderProbeArgs(string encoder)
    {
        return
        [
            "-hide_banner", "-loglevel", "error",
            "-f", "lavfi", "-i", "color=c=black:s=64x64:d=0.2",
            "-c:v", encoder, "-f", "null", "-",
        ];
    }
}
