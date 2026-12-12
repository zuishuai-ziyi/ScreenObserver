using ScreenObserver.Core.Config;
using ScreenObserver.Core.Encoding;
using ScreenObserver.Core.Logging;
using ScreenObserver.Core.Storage;

namespace ScreenObserver.Core.Upload;

/// <summary>
/// Owns the upload queue: receives finalized segments (ISegmentSink), persists
/// them into QueueDb, and continuously sweeps pending tasks to the WebDAV
/// server according to the active upload mode and retry policy.
/// </summary>
public sealed class UploadAgent : ISegmentSink, IDisposable
{
    private readonly QueueDb _db;
    private readonly Func<UploadMode> _mode;
    private readonly Func<UploadTask?, WebDavUploader?> _uploaderFactory;
    private readonly Func<UploadConfig> _configSnapshot;
    private readonly TimeSpan _pollInterval;
    private readonly ManualResetEventSlim _sweep = new(false);
    private readonly ManualResetEventSlim _shutdown = new(false);
    private readonly object _flushLock = new();
    private Task? _loop;
    private int _flushTokens;
    private bool _afterSessionPending;

    public UploadAgent(QueueDb db, Func<UploadMode> mode, Func<UploadTask?, WebDavUploader?> uploaderFactory,
        Func<UploadConfig> configSnapshot, TimeSpan? pollInterval = null)
    {
        _db = db;
        _mode = mode;
        _uploaderFactory = uploaderFactory;
        _configSnapshot = configSnapshot;
        _pollInterval = pollInterval ?? TimeSpan.FromSeconds(2);
    }

    public void Start()
    {
        if (_loop is not null) return;
        _loop = Task.Run(SweepLoopAsync);
        Log.Info("upload: agent started");
    }

    /// <summary>ISegmentSink entry: queue a finalized segment. Ignored when upload is off.</summary>
    public void Enqueue(string dayDirectory, SegmentEntry entry)
    {
        if (_mode() == UploadMode.Off) return;
        try
        {
            var day = Path.GetFileName(dayDirectory.TrimEnd(Path.DirectorySeparatorChar));
            var relative = day + "/" + entry.File;
            var absolute = Path.Combine(dayDirectory, entry.File);
            _db.Enqueue(relative, absolute, entry.Bytes, entry.Sha256);
            if (_mode() == UploadMode.Immediate)
            {
                _sweep.Set();
            }
            else
            {
                _afterSessionPending = true;
            }
            Log.Info("upload: queued " + relative);
        }
        catch (Exception ex)
        {
            Log.Warn("upload: enqueue failed for " + entry.File, ex);
        }
    }

    /// <summary>Wake the loop for one sweep bypassing the mode check (manual trigger / session end).</summary>
    public void TriggerSweep()
    {
        _sweep.Set();
    }

    /// <summary>Session ended: in afterSession mode, upload everything pending now.</summary>
    public void OnSessionEnded()
    {
        if (_mode() == UploadMode.AfterSession && _afterSessionPending)
        {
            _afterSessionPending = false;
            lock (_flushLock)
            {
                _flushTokens++;
            }
            _sweep.Set();
        }
    }

    /// <summary>Manual upload pass from the settings UI.</summary>
    public void FlushNow()
    {
        lock (_flushLock)
        {
            _flushTokens++;
        }
        _sweep.Set();
    }

    /// <summary>Retry every failed task once (manual action).</summary>
    public int RetryFailed() => _db.RetryAllFailed();

    private async Task SweepLoopAsync()
    {
        while (!_shutdown.IsSet)
        {
            var which = WaitHandle.WaitAny([_shutdown.WaitHandle, _sweep.WaitHandle],
                (int)_pollInterval.TotalMilliseconds);
            _sweep.Reset();
            if (_shutdown.IsSet) break;

            var flushToken = false;
            lock (_flushLock)
            {
                if (_flushTokens > 0)
                {
                    _flushTokens--;
                    flushToken = true;
                }
            }

            var mode = _mode();
            if (mode == UploadMode.Off && !flushToken)
            {
                continue;
            }

            try
            {
                await SweepOnceAsync(flushToken).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                Log.Warn("upload: sweep failed: " + ex.Message, ex);
            }
        }
        Log.Info("upload: agent stopped");
    }

    private async Task SweepOnceAsync(bool flushToken)
    {
        var config = _configSnapshot();
        var maxAttempts = config.Retry.MaxAttempts;
        var batch = _db.DequeueNext(8, maxAttempts);
        foreach (var task in batch)
        {
            if (_shutdown.IsSet) return;

            if (task.State == UploadState.Uploading && !flushToken)
            {
                // A previous run died mid-upload; give it another chance.
                _db.MarkState(task.Id, UploadState.Pending);
                continue;
            }

            _db.MarkUploading(task.Id);
            var uploader = _uploaderFactory(task);
            if (uploader is null)
            {
                _db.MarkFailed(task.Id, "上传器不可用（服务器未配置）", maxAttempts);
                continue;
            }

            try
            {
                using (uploader)
                {
                    await uploader.PutFileAsync(task, CancellationToken.None).ConfigureAwait(false);
                }
                _db.MarkDone(task.Id);
                Log.Info("upload: done " + task.RelativePath);
            }
            catch (Exception ex)
            {
                _db.MarkFailed(task.Id, ex.Message, maxAttempts);
                Log.Warn("upload: failed " + task.RelativePath + ": " + ex.Message, ex);

                // Exponential backoff: initial * 2^attempts, capped.
                var backoff = TimeSpan.FromSeconds(
                    Math.Min(config.Retry.MaxBackoffSec,
                        (long)(config.Retry.InitialBackoffSec * Math.Pow(2, Math.Min(task.Attempts + 1, 8)))));
                if (backoff > TimeSpan.Zero && !_shutdown.IsSet)
                {
                    await Task.Delay(backoff).ConfigureAwait(false);
                }
            }
        }
    }

    /// <summary>Queue summary for the settings UI.</summary>
    public (int Pending, int Failed, int Done) GetSummary()
    {
        return (_db.CountByState(UploadState.Pending) + _db.CountByState(UploadState.Uploading),
            _db.CountByState(UploadState.Failed),
            _db.CountByState(UploadState.Done));
    }

    public void Stop()
    {
        _shutdown.Set();
        _sweep.Set();
        try
        {
            _loop?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (AggregateException)
        {
            // loop crashed earlier; nothing to wait for
        }
    }

    public void Dispose()
    {
        Stop();
        _sweep.Dispose();
        _shutdown.Dispose();
        _db.Dispose();
    }
}
