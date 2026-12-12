using ScreenObserver.Core.Encoding;
using ScreenObserver.Core.Runtime;
using ScreenObserver.Core.Scheduling;
using ScreenObserver.Core.Upload;
using Xunit;

namespace Core.Tests;

public class MediaLayoutTests
{
    [Fact]
    public void VideoBitrate_ClampsToSaneRange()
    {
        // Tiny video → minimum floor.
        Assert.Equal(300_000, MediaLayout.VideoBitrate("balanced", 64, 64, 1));
        // Huge video → maximum ceiling.
        Assert.Equal(12_000_000, MediaLayout.VideoBitrate("high", 7680, 4320, 60));
    }

    [Fact]
    public void VideoBitrate_QualityOrdering()
    {
        var compact = MediaLayout.VideoBitrate("compact", 1920, 1080, 10);
        var balanced = MediaLayout.VideoBitrate("balanced", 1920, 1080, 10);
        var high = MediaLayout.VideoBitrate("high", 1920, 1080, 10);
        Assert.True(compact < balanced);
        Assert.True(balanced < high);
    }

    [Fact]
    public void VideoBitrate_ScalesWithFps()
    {
        var low = MediaLayout.VideoBitrate("balanced", 1920, 1080, 5);
        var high = MediaLayout.VideoBitrate("balanced", 1920, 1080, 30);
        Assert.True(low < high);
    }

    [Fact]
    public void PipeName_IsUniquePerSegmentAndStream()
    {
        var video = MediaLayout.PipeName("ScreenObserver", 1, 2, "v0");
        var audio = MediaLayout.PipeName("ScreenObserver", 1, 2, "a0");
        var nextSeg = MediaLayout.PipeName("ScreenObserver", 1, 3, "v0");

        Assert.StartsWith("\\\\.\\pipe\\so-", video);
        Assert.NotEqual(video, audio);
        Assert.NotEqual(video, nextSeg);
    }

    [Fact]
    public void BuildArgs_SingleVideoTwoAudio_HasExpectedShape()
    {
        var args = MediaLayout.BuildArgs(
            outputPath: @"C:\out\seg.mp4",
            videos: [new VideoSourceFormat(1920, 1080, 10)],
            audios: [new AudioSourceFormat(48000, 2), new AudioSourceFormat(48000, 1)],
            quality: "balanced",
            videoEncoder: "libopenh264",
            identity: "ScreenObserver",
            sessionSeq: 1,
            segmentSeq: 2,
            maxWidth: 0);

        var joined = string.Join(" ", args);

        Assert.Contains("-f rawvideo", joined);
        Assert.Contains("-pix_fmt bgra", joined);
        Assert.Contains("-video_size 1920x1080", joined);
        Assert.Contains("-framerate 10", joined);
        Assert.Contains("-f s16le", joined);
        Assert.Contains("-ar 48000", joined);
        Assert.Contains("-ac 2", joined);
        Assert.Contains("-ac 1", joined);
        Assert.Contains("-map 0:v", joined);
        Assert.Contains("-map 1:a", joined);
        Assert.Contains("-map 2:a", joined);
        Assert.Contains("libopenh264", joined);
        Assert.Contains("-c:a:0 aac", joined);
        Assert.Contains("-c:a:1 aac", joined);
        Assert.Contains("-metadata:s:a:0 title=System", joined);
        Assert.Contains("-metadata:s:a:1 title=Microphone", joined);
        Assert.Contains("+frag_keyframe+empty_moov+default_base_moof", joined);
        Assert.Contains("-f mp4", joined);
        Assert.EndsWith(@"C:\out\seg.mp4", joined);
        // No scale filter when maxWidth = 0.
        Assert.DoesNotContain("-vf", joined);
    }

    [Fact]
    public void BuildArgs_MaxWidth_AddsScaleFilter()
    {
        var args = MediaLayout.BuildArgs(
            @"C:\out\seg.mp4",
            [new VideoSourceFormat(3840, 2160, 10)],
            [],
            "balanced",
            "libopenh264",
            "ScreenObserver",
            1,
            2,
            maxWidth: 1920);

        var joined = string.Join(" ", args);
        Assert.Contains("-vf", joined);
        Assert.Contains("scale=", joined);
        Assert.Contains("1920", joined);
    }

    [Fact]
    public void BuildArgs_Mpeg4Fallback_UsesQuantizer()
    {
        var args = MediaLayout.BuildArgs(
            @"C:\out\seg.mp4",
            [new VideoSourceFormat(640, 360, 10)],
            [],
            "balanced",
            "mpeg4",
            "ScreenObserver",
            1,
            2,
            maxWidth: 0);

        var joined = string.Join(" ", args);
        Assert.Contains("-q:v:0", joined);
        Assert.DoesNotContain("libopenh264", joined);
    }

    [Fact]
    public void EncoderOrder_HardwareFirstThenSoftwareFallback()
    {
        var order = MediaLayout.EncoderOrder.ToList();
        // Hardware encoders preferred, libopenh264 before mpeg4, mpeg4 last resort.
        Assert.Equal("mpeg4", order[^1]);
        Assert.True(order.IndexOf("libopenh264") < order.IndexOf("mpeg4"));
    }
}

public class UploadModeParserTests
{
    [Theory]
    [InlineData("immediate", UploadMode.Immediate)]
    [InlineData("Immediate", UploadMode.Immediate)]
    [InlineData("aftersession", UploadMode.AfterSession)]
    [InlineData("after_session", UploadMode.AfterSession)]
    [InlineData("manual", UploadMode.Manual)]
    [InlineData("off", UploadMode.Off)]
    [InlineData(null, UploadMode.Immediate)]
    [InlineData("", UploadMode.Immediate)]
    [InlineData("bogus", UploadMode.Immediate)]
    public void Parse_Variants(string? text, UploadMode expected)
    {
        Assert.Equal(expected, UploadModeParser.Parse(text));
    }
}

public class RuntimeIdentityTests
{
    [Fact]
    public void MutexName_FollowsIdentity()
    {
        RuntimeIdentity.Override("SoTest");
        Assert.Equal(@"Global\SoTestAgent", RuntimeIdentity.MutexName);
        RuntimeIdentity.Override("ScreenObserver");
        Assert.Equal(@"Global\ScreenObserverAgent", RuntimeIdentity.MutexName);
        RuntimeIdentity.Override(null);
        // Process-name default: whatever the test host is called, it gets the Agent suffix.
        Assert.EndsWith("Agent", RuntimeIdentity.MutexName);
    }
}

public class MiscSmokeTests
{
    [Fact]
    public void IdleMonitor_ReturnsNonNegative()
    {
        // The test process itself counts as input; idle time is real but non-negative.
        Assert.True(IdleMonitor.GetIdleMilliseconds() >= 0);
    }
}
