using ScreenObserver.Core.Capture;
using ScreenObserver.Core.Encoding;
using ScreenObserver.Core.Runtime;
using ScreenObserver.Core.Storage;
using Xunit;
using Xunit.Abstractions;

namespace ScreenObserver.Integration.Tests;

/// <summary>
/// End-to-end pipeline: synthetic BGRA frames + silent PCM audio through a real
/// nxenc (ffmpeg) process via named pipes, then validation, manifest, thumbnail
/// and upload-sink hand-off — exactly what the host does per segment.
/// Skips silently when no encoder binary is present on this machine.
/// </summary>
public class NxencPipelineTests : IDisposable
{
    private readonly ITestOutputHelper _output;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "so-nxenc-" + Guid.NewGuid().ToString("N"));

    public NxencPipelineTests(ITestOutputHelper output)
    {
        _output = output;
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try { Directory.Delete(_root, true); } catch { /* best effort */ }
    }

    private static string? FindEncoder()
    {
        var env = Environment.GetEnvironmentVariable("SO_NXENC");
        if (!string.IsNullOrWhiteSpace(env) && File.Exists(env)) return env;
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "tools", "ffmpeg", "nxenc.exe");
            if (File.Exists(candidate)) return candidate;
            dir = dir.Parent;
        }
        return null;
    }

    [Fact]
    public async Task Pipeline_ProducesValidatedSegment()
    {
        var encoderPath = FindEncoder();
        if (encoderPath is null)
        {
            _output.WriteLine("nxenc.exe not found - pipeline test skipped (expected on CI before ffmpeg fetch).");
            return;
        }
        _output.WriteLine($"encoder: {encoderPath}");

        var probe = EncoderProbe.Get(encoderPath);
        Assert.True(probe.Available, $"nxenc should run: {probe.VersionLine}");

        var paths = AppPaths.ForRoot(_root);
        paths.EnsureDirectories();
        var dayDir = paths.DayDir(DateOnly.FromDateTime(DateTime.Now));
        Directory.CreateDirectory(dayDir);
        var outPath = Path.Combine(dayDir, "120000_0001_DISPLAY1.part.mp4");

        const int width = 320, height = 240, fps = 10, frames = 30;
        var videos = new[] { new VideoSourceFormat(width, height, fps) };
        var audios = new[] { new AudioSourceFormat(48000, 2), new AudioSourceFormat(48000, 1) };

        using var encoder = new SegmentEncoder(
            outPath, segmentIndex: 1, videos, audios,
            quality: "balanced", encoderPath, probe.VideoEncoder,
            identity: "SoTest", sessionSeq: 1);
        encoder.Start();

        for (var i = 0; i < frames; i++)
        {
            var frame = CapturedFrame.Rent(width, height, Qpc.Now());
            FillGradient(frame.Pixels, width, height, i);
            encoder.WriteVideoFrame(0, frame);

            encoder.WriteAudio(0, Silence(48000, 2, 0.1));
            encoder.WriteAudio(1, Silence(48000, 1, 0.1));
        }

        var exitOk = await encoder.FinishAsync(5000);
        Assert.True(exitOk, $"nxenc should exit cleanly (exit code {encoder.ExitCode})");
        Assert.Equal(0, encoder.DroppedVideoFrames);
        Assert.True(File.Exists(outPath), "segment .part.mp4 should exist");

        // Finalize: rename, probe-validate, hash, thumbnail, manifest, sink.
        var sink = new CapturingSink();
        var finalizer = new SegmentFinalizer(paths, sink);
        var startIso = DateTime.Now.AddMinutes(-1).ToString("o");
        var endIso = DateTime.Now.ToString("o");
        var entry = await finalizer.FinalizeAsync(
            encoder,
            monitors: [new MonitorSummary("\\\\.\\DISPLAY1", width, height)],
            audio: new AudioDetail(System: true, Mic: true, DroppedMs: 0),
            fps: fps,
            startIso: startIso,
            endIso: endIso,
            deviceId: "testdevice",
            tz: "+08:00");

        Assert.NotNull(entry);
        var finalPath = Path.Combine(dayDir, entry!.File);
        Assert.True(File.Exists(finalPath), "finalized .mp4 should exist");
        Assert.DoesNotContain(".part", entry.File);
        Assert.True(entry.DurationSec > 2, $"duration should be ~{frames / (double)fps:0.0}s, got {entry.DurationSec}");
        Assert.True(entry.Bytes > 1000);
        Assert.Matches("^[0-9a-f]{64}$", entry.Sha256 ?? "");
        Assert.Equal("pending", entry.Upload);
        Assert.False(string.IsNullOrEmpty(entry.Thumb), "thumbnail should have been extracted");
        Assert.True(File.Exists(Path.Combine(dayDir, entry.Thumb!)), "thumbnail file should exist");
        Assert.Equal(probe.VideoEncoder, entry.Encoder);
        Assert.Single(sink.Captured);

        // Manifest persisted and readable back.
        var manifest = DailyManifest.OpenRead(dayDir);
        Assert.NotNull(manifest);
        Assert.Contains(manifest!.Segments, s => s.File == entry.File);
        Assert.Equal("testdevice", manifest.DeviceId);
    }

    /// <summary>
    /// Regression (2026-12-12 field bug): WASAPI loopback emits no packets while the system plays
    /// no sound; a dry s16le input stalled ffmpeg's interleaving - the segment stayed 0 bytes and
    /// the video pipe backed up (frames dropped). The encoder now synthesizes silence for dry
    /// audio inputs, so the segment must progress and nothing may be dropped.
    /// </summary>
    [Fact]
    public async Task DrySystemAudio_SilenceFill_KeepsSegmentProgressing()
    {
        var encoderPath = FindEncoder();
        if (encoderPath is null)
        {
            _output.WriteLine("nxenc.exe not found - dry-audio test skipped.");
            return;
        }
        var probe = EncoderProbe.Get(encoderPath);
        Assert.True(probe.Available, $"nxenc should run: {probe.VersionLine}");
        var paths = AppPaths.ForRoot(_root);
        paths.EnsureDirectories();
        var dayDir = paths.DayDir(DateOnly.FromDateTime(DateTime.Now));
        Directory.CreateDirectory(dayDir);
        var outPath = Path.Combine(dayDir, "130000_0001_DISPLAY1.part.mp4");
        const int width = 320, height = 240, fps = 10;
        const int seconds = 5;
        var videos = new[] { new VideoSourceFormat(width, height, fps) };
        var audios = new[] { new AudioSourceFormat(48000, 2), new AudioSourceFormat(48000, 1) };
        using var encoder = new SegmentEncoder(
            outPath, segmentIndex: 1, videos, audios,
            quality: "balanced", encoderPath, probe.VideoEncoder,
            identity: "SoTest", sessionSeq: 2);
        encoder.Start();
        // feed video + mic (stream 1); system audio (stream 0) gets NOTHING - the dry input
        for (var i = 0; i < seconds * fps; i++)
        {
            var frame = CapturedFrame.Rent(width, height, Qpc.Now());
            FillGradient(frame.Pixels, width, height, i);
            encoder.WriteVideoFrame(0, frame);
            encoder.WriteAudio(1, Silence(48000, 1, 0.1));
            await Task.Delay(100);
        }
        var exitOk = await encoder.FinishAsync(5000);
        Assert.True(exitOk, $"nxenc should exit cleanly (exit code {encoder.ExitCode})");
        Assert.Equal(0, encoder.DroppedVideoFrames); // a stall backs the pipe up and drops frames
        Assert.Equal(seconds * fps, encoder.WrittenVideoFrames);
        Assert.True(encoder.AudioSilenceFilledMs >= (seconds - 1) * 1000,
            $"silence fill should cover the dry seconds, got {encoder.AudioSilenceFilledMs}ms");
        var finalizer = new SegmentFinalizer(paths, new CapturingSink());
        var entry = await finalizer.FinalizeAsync(
            encoder,
            monitors: [new MonitorSummary("\\\\.\\DISPLAY1", width, height)],
            audio: new AudioDetail(System: true, Mic: true, DroppedMs: 0),
            fps: fps,
            startIso: DateTime.Now.AddSeconds(-seconds).ToString("o"),
            endIso: DateTime.Now.ToString("o"),
            deviceId: "testdevice",
            tz: "+08:00");
        Assert.NotNull(entry);
        Assert.True(entry!.DurationSec >= seconds - 1.5,
            $"segment duration should track wall time ({seconds}s), got {entry.DurationSec}s");
    }

    /// <summary>
    /// A segment where no video frame ever reached the encoder (instant idle-pause / capture never
    /// started) must be discarded instead of finalized and queued for upload as a video-less stub.
    /// </summary>
    [Fact]
    public async Task EmptySegment_IsDiscarded_NotQueued()
    {
        var encoderPath = FindEncoder();
        if (encoderPath is null)
        {
            _output.WriteLine("nxenc.exe not found - empty-segment test skipped.");
            return;
        }
        var probe = EncoderProbe.Get(encoderPath);
        Assert.True(probe.Available, $"nxenc should run: {probe.VersionLine}");
        var paths = AppPaths.ForRoot(_root);
        paths.EnsureDirectories();
        var dayDir = paths.DayDir(DateOnly.FromDateTime(DateTime.Now));
        Directory.CreateDirectory(dayDir);
        var outPath = Path.Combine(dayDir, "140000_0001_DISPLAY1.part.mp4");
        var videos = new[] { new VideoSourceFormat(320, 240, 10) };
        var audios = new[] { new AudioSourceFormat(48000, 2), new AudioSourceFormat(48000, 1) };
        using var encoder = new SegmentEncoder(
            outPath, segmentIndex: 1, videos, audios,
            quality: "balanced", encoderPath, probe.VideoEncoder,
            identity: "SoTest", sessionSeq: 3);
        encoder.Start();
        // audio only, never a video frame
        for (var i = 0; i < 30; i++)
        {
            encoder.WriteAudio(0, Silence(48000, 2, 0.1));
            encoder.WriteAudio(1, Silence(48000, 1, 0.1));
            await Task.Delay(100);
        }
        await encoder.FinishAsync(5000);
        Assert.True(File.Exists(outPath), "audio-only part file should exist before finalize");
        Assert.Equal(0, encoder.WrittenVideoFrames);
        var sink = new CapturingSink();
        var finalizer = new SegmentFinalizer(paths, sink);
        var entry = await finalizer.FinalizeAsync(
            encoder,
            monitors: [new MonitorSummary("\\\\.\\DISPLAY1", 320, 240)],
            audio: new AudioDetail(System: true, Mic: true, DroppedMs: 0),
            fps: 10,
            startIso: DateTime.Now.AddMinutes(-1).ToString("o"),
            endIso: DateTime.Now.ToString("o"),
            deviceId: "testdevice",
            tz: "+08:00");
        Assert.Null(entry);
        Assert.False(File.Exists(outPath), "empty segment file should be deleted");
        Assert.Empty(sink.Captured);
    }

    [Fact]
    public async Task ValidateDurationAsync_ReturnsPositiveForValidMedia()
    {
        var encoderPath = FindEncoder();
        if (encoderPath is null)
        {
            _output.WriteLine("nxenc.exe not found - validation test skipped.");
            return;
        }
        // Produce a tiny valid file via the encoder itself.
        var tmp = Path.Combine(_root, "probe.mp4");
        var psi = new System.Diagnostics.ProcessStartInfo
        {
            FileName = encoderPath,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-loglevel");
        psi.ArgumentList.Add("error");
        psi.ArgumentList.Add("-f");
        psi.ArgumentList.Add("lavfi");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add("color=c=red:s=64x64:d=1");
        psi.ArgumentList.Add("-c:v");
        psi.ArgumentList.Add("libopenh264");
        psi.ArgumentList.Add("-movflags");
        psi.ArgumentList.Add("+empty_moov");
        psi.ArgumentList.Add("-y");
        psi.ArgumentList.Add(tmp);
        using (var p = System.Diagnostics.Process.Start(psi)!)
        {
            await p.WaitForExitAsync();
            Assert.Equal(0, p.ExitCode);
        }

        var paths = AppPaths.ForRoot(_root);
        var finalizer = new SegmentFinalizer(paths, sink: null);
        var probeExe = Path.Combine(Path.GetDirectoryName(encoderPath)!, "nxprobe.exe");
        var duration = await finalizer.ValidateDurationAsync(tmp, File.Exists(probeExe) ? probeExe : null);
        Assert.InRange(duration, 0.5, 1.5);
    }

    private static void FillGradient(byte[] pixels, int width, int height, int frame)
    {
        // BGRA gradient with a moving white bar — encoder-friendly synthetic content.
        var bar = (frame * 12) % width;
        for (var y = 0; y < height; y++)
        {
            for (var x = 0; x < width; x++)
            {
                var idx = (y * width + x) * 4;
                pixels[idx] = (byte)(x * 255 / width);       // B
                pixels[idx + 1] = (byte)(y * 255 / height);  // G
                pixels[idx + 2] = (byte)((frame * 8) % 256);   // R
                pixels[idx + 3] = 255;                        // A
                if (x >= bar && x < bar + 8)
                {
                    pixels[idx] = pixels[idx + 1] = pixels[idx + 2] = 255;
                }
            }
        }
    }

    private static AudioChunk Silence(int sampleRate, int channels, double seconds)
    {
        var samples = (int)(sampleRate * seconds);
        var data = new byte[samples * channels * 2];
        // A faint tone instead of pure silence keeps the audio stream non-trivial.
        const double freq = 440.0;
        for (var i = 0; i < samples; i++)
        {
            var v = (short)(Math.Sin(2 * Math.PI * freq * i / sampleRate) * 800);
            for (var c = 0; c < channels; c++)
            {
                data[(i * channels + c) * 2] = (byte)(v & 0xFF);
                data[(i * channels + c) * 2 + 1] = (byte)(v >> 8);
            }
        }
        return new AudioChunk
        {
            Data = data,
            Length = data.Length,
            SampleRate = sampleRate,
            Channels = channels,
            TimestampQpc = Qpc.Now(),
        };
    }

    private sealed class CapturingSink : ISegmentSink
    {
        public List<SegmentEntry> Captured { get; } = [];

        public void Enqueue(string dayDirectory, SegmentEntry entry)
        {
            Captured.Add(entry);
        }
    }
}
