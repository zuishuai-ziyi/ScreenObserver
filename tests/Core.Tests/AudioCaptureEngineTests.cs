using System.Diagnostics;
using ScreenObserver.Core.Capture;
using Xunit;

namespace Core.Tests;

public class AudioCaptureEngineTests
{
    private const int StopTimeoutMs = 5000;

    /// <summary>
    /// Regression for v1.0.0: Stop() tore down NAudio captures while holding the lock the
    /// RecordingStopped handler needed, and NAudio Dispose joins that same capture thread —
    /// a guaranteed deadlock (field: sessions stuck in Closing forever after a restart).
    /// </summary>
    [Fact]
    public void Stop_ReturnsPromptly_AfterStart()
    {
        using var engine = new AudioCaptureEngine();
        if (!engine.StartSystem())
        {
            return; // no audio endpoint on this machine (e.g. CI runner) — nothing to test
        }

        var sw = Stopwatch.StartNew();
        engine.Stop();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < StopTimeoutMs,
            $"Stop() blocked for {sw.ElapsedMilliseconds}ms — teardown deadlock is back");
    }

    [Fact]
    public void Stop_ThenRestart_StillStopsPromptly()
    {
        using var engine = new AudioCaptureEngine();
        if (!engine.StartSystem())
        {
            return;
        }
        engine.Stop();
        if (!engine.StartSystem())
        {
            return; // endpoint vanished between restarts — accept
        }

        var sw = Stopwatch.StartNew();
        engine.Stop();
        sw.Stop();
        Assert.True(sw.ElapsedMilliseconds < StopTimeoutMs,
            $"second Stop() blocked for {sw.ElapsedMilliseconds}ms — teardown deadlock is back");
    }
}
