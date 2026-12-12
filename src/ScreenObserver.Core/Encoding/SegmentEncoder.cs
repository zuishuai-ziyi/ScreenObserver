using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO.Pipes;
using ScreenObserver.Core.Capture;
using ScreenObserver.Core.Logging;

namespace ScreenObserver.Core.Encoding;

/// <summary>
/// One nxenc (renamed ffmpeg) process producing one fMP4 segment (PLN-001 §3.7).
/// Inputs: video pipe (rawvideo bgra) + up to two audio pipes (s16le). Writers run on the
/// thread pool; bounded queues with drop-oldest backpressure (video 60 frames, audio 10s).
/// Graceful stop via "q" on stdin with 3s kill fallback — fragmented output survives kills.
/// </summary>
public sealed class SegmentEncoder : IDisposable
{
    private const int VideoQueueLimit = 60;
    private const int AudioQueueLimit = 200; // 50ms chunks -> 10s

    public string OutputPath { get; }
    public long SegmentIndex { get; }
    public IReadOnlyList<VideoSourceFormat> Videos { get; }
    public IReadOnlyList<AudioSourceFormat> Audio { get; }
    public string Quality { get; }
    public string VideoEncoder { get; }
    /// <summary>Path of the encoder executable used by this segment (probe/ffmpeg tools live beside it).</summary>
    public string EncoderPath => _encoderPath;

    private readonly string _encoderPath;
    private readonly string _videoEncoder;
    private readonly string _identity;
    private readonly long _sessionSeq;
    private readonly int _maxWidth;

    private Process? _process;
    private readonly List<PipeChannel> _videoChannels = [];
    private readonly List<PipeChannel> _audioChannels = [];
    private List<Task>? _writerTasks;
    private CancellationTokenSource? _cts;
    private volatile bool _finishing;
    private volatile bool _failed;
    private long _exitCode = long.MinValue;

    public bool Failed => _failed;
    public long ExitCode => _exitCode;
    public long DroppedVideoFrames => _videoChannels.Sum(c => c.Dropped);
    public long DroppedAudioChunks => _audioChannels.Sum(c => c.Dropped);
    public long WrittenVideoFrames => _videoChannels.Sum(c => c.Written);
    /// <summary>Milliseconds of silence synthesized for dry audio inputs (WASAPI loopback emits nothing while silent).</summary>
    public long AudioSilenceFilledMs => _audioChannels.Sum(c => Volatile.Read(ref c.SilenceFilled)) * FillSilenceMs;

    /// <summary>Raised when the encoder process died unexpectedly (before Finish was called).</summary>
    public event Action<SegmentEncoder, string>? FailedEvent;

    // dry-audio silence fill (see RunWriterAsync)
    private const int DryFillAfterMs = 250;
    private const int FillSilenceMs = 100;

    public SegmentEncoder(
        string outputPath,
        long segmentIndex,
        IReadOnlyList<VideoSourceFormat> videos,
        IReadOnlyList<AudioSourceFormat> audio,
        string quality,
        string encoderPath,
        string videoEncoder,
        string identity,
        long sessionSeq,
        int maxWidth = 0)
    {
        OutputPath = outputPath;
        SegmentIndex = segmentIndex;
        Videos = videos;
        Audio = audio;
        Quality = quality;
        VideoEncoder = videoEncoder;
        _encoderPath = encoderPath;
        _videoEncoder = videoEncoder;
        _identity = identity;
        _sessionSeq = sessionSeq;
        _maxWidth = maxWidth;
    }

    /// <summary>Create pipes and spawn the encoder. Throws on spawn failure.</summary>
    public void Start()
    {
        if (_process != null) throw new InvalidOperationException("already started");
        _cts = new CancellationTokenSource();

        for (var i = 0; i < Videos.Count; i++)
        {
            var name = MediaLayout.VideoPipeNames(_identity, _sessionSeq, SegmentIndex, Videos.Count)[i];
            _videoChannels.Add(CreateChannel(name, VideoQueueLimit));
        }
        for (var j = 0; j < Audio.Count; j++)
        {
            var name = MediaLayout.AudioPipeName(_identity, _sessionSeq, SegmentIndex, j);
            _audioChannels.Add(CreateChannel(name, AudioQueueLimit));
        }

        Directory.CreateDirectory(Path.GetDirectoryName(OutputPath)!);
        var args = MediaLayout.BuildArgs(OutputPath, Videos, Audio, Quality, _videoEncoder, _identity, _sessionSeq, SegmentIndex, _maxWidth);

        var psi = new ProcessStartInfo
        {
            FileName = _encoderPath,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            CreateNoWindow = true,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
        };
        psi.ArgumentList.Add("-y");
        foreach (var a in args) psi.ArgumentList.Add(a);

        _process = Process.Start(psi) ?? throw new InvalidOperationException("failed to start encoder");
        _process.EnableRaisingEvents = true;
        _process.Exited += OnProcessExited;

        _ = PumpStderrAsync(_process);

        var writers = new List<Task>();
        foreach (var ch in _videoChannels) writers.Add(RunWriterAsync(ch, _cts.Token));
        for (var j = 0; j < _audioChannels.Count; j++)
        {
            var fmt = j < Audio.Count ? Audio[j] : null;
            writers.Add(RunWriterAsync(_audioChannels[j], _cts.Token, fmt));
        }
        _writerTasks = writers;
    }

    private void OnProcessExited(object? sender, EventArgs e)
    {
        try
        {
            if (_process != null)
            {
                _exitCode = _process.ExitCode;
            }
        }
        catch
        {
            // exit code unavailable
        }
        if (!_finishing)
        {
            _failed = true;
            var reason = "encoder exited early, code=" + _exitCode;
            Log.Warn(reason);
            FailedEvent?.Invoke(this, reason);
            _cts?.Cancel(); // unblock writers
        }
    }

    /// <summary>Queue one video frame for monitor <paramref name="videoIndex"/>. The frame is returned to the pool by the writer (or when dropped).</summary>
    public void WriteVideoFrame(int videoIndex, CapturedFrame frame)
    {
        if (videoIndex < 0 || videoIndex >= _videoChannels.Count)
        {
            frame.Return();
            return;
        }
        if (_finishing || _failed)
        {
            frame.Return();
            return;
        }
        _videoChannels[videoIndex].Enqueue(new OwnedBuffer(frame.Pixels, frame.Length, frame));
    }

    /// <summary>Queue an audio chunk (stream 0 = system, 1 = mic). Caller must not reuse the chunk's data.</summary>
    public void WriteAudio(int streamIndex, AudioChunk chunk)
    {
        if (streamIndex < 0 || streamIndex >= _audioChannels.Count) return;
        if (_finishing || _failed) return;
        _audioChannels[streamIndex].Enqueue(new OwnedBuffer(chunk.Data, chunk.Length, null));
    }

    /// <summary>Graceful finish: drain queues, send "q", wait, kill fallback. Returns true when the process exited cleanly.</summary>
    public async Task<bool> FinishAsync(int gracefulTimeoutMs = 3000)
    {
        if (_process == null) return false;
        _finishing = true;

        // wake writers so they observe finishing and drain
        foreach (var ch in _videoChannels) ch.Signal.Release();
        foreach (var ch in _audioChannels) ch.Signal.Release();

        if (_writerTasks != null)
        {
            try
            {
                await Task.WhenAll(_writerTasks.ToArray()).WaitAsync(TimeSpan.FromSeconds(10));
            }
            catch (TimeoutException)
            {
                _cts?.Cancel();
            }
        }

        try
        {
            await _process.StandardInput.WriteLineAsync("q");
            await _process.StandardInput.FlushAsync();
        }
        catch
        {
            // encoder may already be gone
        }

        try
        {
            if (!_process.WaitForExit(gracefulTimeoutMs))
            {
                try { _process.Kill(true); } catch { }
                _process.WaitForExit(3000);
            }
        }
        catch
        {
            // already exited
        }

        _cts?.Cancel();
        var fill = _audioChannels
            .Where(c => Volatile.Read(ref c.SilenceFilled) > 0)
            .Select(c => $"{c.Name}={Volatile.Read(ref c.SilenceFilled) * FillSilenceMs}ms")
            .ToArray();
        if (fill.Length > 0) Log.Info("audio silence fill: " + string.Join(", ", fill));
        return _exitCode != long.MinValue && _exitCode == 0;
    }

    private async Task RunWriterAsync(PipeChannel channel, CancellationToken ct, AudioSourceFormat? audio = null)
    {
        // Silence fill: WASAPI loopback emits nothing while the system plays no sound, and a
        // dry s16le input stalls ffmpeg's interleaving forever (zero-byte segment files).
        // When an audio source goes quiet we feed 100ms of silence per 100ms of wall time so
        // the encoder keeps making progress; real data resumes seamlessly (s16le is untimestamped).
        var silence = audio == null
            ? null
            : new byte[Math.Max(2, (int)Math.Round(audio.SampleRate * audio.Channels * 2 * FillSilenceMs / 1000.0))];
        var lastFillUtc = DateTime.MinValue;
        try
        {
            await channel.Server.WaitForConnectionAsync(ct);
            while (true)
            {
                if (channel.Queue.TryDequeue(out var buffer))
                {
                    await channel.Server.WriteAsync(buffer.Data.AsMemory(0, buffer.Length), ct);
                    buffer.Release();
                    channel.Written++;
                    continue;
                }
                if (_finishing) break;
                if (silence != null)
                {
                    var now = DateTime.UtcNow;
                    var lastData = new DateTime(Volatile.Read(ref channel.LastDataUtcTicks), DateTimeKind.Utc);
                    if ((now - lastData).TotalMilliseconds >= DryFillAfterMs
                        && (now - lastFillUtc).TotalMilliseconds >= FillSilenceMs)
                    {
                        await channel.Server.WriteAsync(silence, ct);
                        lastFillUtc = now;
                        Interlocked.Increment(ref channel.SilenceFilled);
                        continue;
                    }
                }
                channel.Signal.Wait(50, ct);
            }
        }
        catch (OperationCanceledException)
        {
            // shutdown
        }
        catch (Exception ex)
        {
            _failed = true;
            FailedEvent?.Invoke(this, "writer failed on " + channel.Name + ": " + ex.Message);
            try { _process?.Kill(true); } catch { }
        }
        finally
        {
            // release anything still queued
            while (channel.Queue.TryDequeue(out var leftover)) leftover.Release();
            try { channel.Dispose(); } catch { }
        }
    }

    private static async Task PumpStderrAsync(Process process)
    {
        try
        {
            // NOTE: EndOfStream is a *synchronous* blocking read - it would deadlock the
            // caller here (ffmpeg stays silent with -loglevel warning until it has data).
            // ReadLineAsync returns null at end of stream instead.
            while (true)
            {
                var line = await process.StandardError.ReadLineAsync();
                if (line == null) break;
                if (line.Length > 0)
                {
                    Log.Info("nxenc: " + line);
                }
            }
        }
        catch
        {
            // stream closed on kill
        }
    }

    private static PipeChannel CreateChannel(string pipeName, int limit)
    {
        var server = new NamedPipeServerStream(
            pipeName.Substring(pipeName.LastIndexOf('\\') + 1),
            PipeDirection.Out,
            1,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            1_048_576, // out buffer 1MB
            64 * 1024);
        return new PipeChannel(pipeName, server, limit);
    }

    private sealed class PipeChannel : IDisposable
    {
        public readonly string Name;
        public readonly NamedPipeServerStream Server;
        public readonly ConcurrentQueue<OwnedBuffer> Queue = new();
        public readonly SemaphoreSlim Signal = new(0);
        public readonly int Limit;
        public long Written;
        public long Dropped;
        public long LastDataUtcTicks; // written by Enqueue, read by the writer thread
        public long SilenceFilled;    // count of silence chunks written (dry-input fill)

        public PipeChannel(string name, NamedPipeServerStream server, int limit)
        {
            Name = name;
            Server = server;
            Limit = limit;
            LastDataUtcTicks = DateTime.UtcNow.Ticks;
        }

        public void Enqueue(OwnedBuffer buffer)
        {
            Queue.Enqueue(buffer);
            Volatile.Write(ref LastDataUtcTicks, DateTime.UtcNow.Ticks);
            Signal.Release();
            while (Queue.Count > Limit && Queue.TryDequeue(out var dropped))
            {
                dropped.Release();
                Dropped++;
            }
        }

        public void Dispose()
        {
            Signal.Dispose();
            Server.Dispose();
        }
    }

    private sealed class OwnedBuffer
    {
        public readonly byte[] Data;
        public readonly int Length;
        private readonly CapturedFrame? _owner;

        public OwnedBuffer(byte[] data, int length, CapturedFrame? owner)
        {
            Data = data;
            Length = length;
            _owner = owner;
        }

        public void Release()
        {
            _owner?.Return();
        }
    }

    public void Dispose()
    {
        _cts?.Cancel();
        try { if (_process is { HasExited: false }) _process.Kill(true); } catch { }
        foreach (var ch in _videoChannels)
        {
            while (ch.Queue.TryDequeue(out var b)) b.Release();
            ch.Dispose();
        }
        foreach (var ch in _audioChannels)
        {
            while (ch.Queue.TryDequeue(out var b)) b.Release();
            ch.Dispose();
        }
        _process?.Dispose();
        _cts?.Dispose();
    }
}
