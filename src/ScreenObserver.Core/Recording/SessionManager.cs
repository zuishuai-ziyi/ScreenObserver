using System.Diagnostics;
using ScreenObserver.Core.Capture;
using ScreenObserver.Core.Config;
using ScreenObserver.Core.Encoding;
using ScreenObserver.Core.Logging;
using ScreenObserver.Core.Runtime;
using ScreenObserver.Core.Scheduling;
using ScreenObserver.Core.Storage;

namespace ScreenObserver.Core.Recording;

public enum SessionState
{
    Idle = 0,
    Arming = 1,
    Recording = 2,
    Rotating = 3,
    Paused = 4,
    Closing = 5,
}

/// <summary>
/// The recording session state machine (PLN-001 §2.3). Runs its own scheduler thread (~500 ms);
/// all state transitions happen there. Segment finalization (probe/hash/thumb/manifest) runs as
/// background tasks so rotation never blocks the capture pipeline.
/// </summary>
public sealed class SessionManager : IDisposable
{
    private readonly AppPaths _paths;
    private readonly ConfigService _config;
    private readonly ISegmentSink? _sink;
    private readonly DeviceIdentity _device;
    private readonly SegmentFinalizer _finalizer;
    private readonly AudioCaptureEngine _audio;

    private Thread? _loop;
    private CancellationTokenSource? _cts;
    private readonly ManualResetEventSlim _wake = new(false);

    private readonly object _stateLock = new();
    private SessionState _state = SessionState.Idle;

    private ActiveSession? _session;
    private SegmentEncoder? _encoder;
    private long _framesDelivered;
    private DateTime _lastPipelineLogUtc = DateTime.MinValue;
    private long _audioBytesDelivered;
    private long _lastReportedFrames = -1;
    private DateTime _segmentStartLocal;
    private ScheduleEvaluator.ManualState _manual = ScheduleEvaluator.ManualState.None;
    private bool _manualStopRequested;      // hotkey stop → endedBy=manualStop + bubble
    private bool _degradeRequested;         // provider/audio failure → silent restart
    private volatile bool _diskPauseRequested; // DiskGovernor watermark → pause recording
    // crash memory: backends that failed earlier this run are skipped on restart
    // until every usable backend has failed, then the cycle starts over.
    private readonly object _backendMemoryLock = new();
    private readonly HashSet<string> _failedBackends = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<IScreenCaptureProvider> _providers = new();
    private readonly List<Task> _pendingFinalizers = new();
    private readonly IDisposable _configSubscription;

    private bool _shutdownRequested;
    private bool _stopped;
    private DateTime _lastTick;

    public SessionManager(AppPaths paths, ConfigService config, ISegmentSink? sink, DeviceIdentity device)
    {
        _paths = paths;
        _config = config;
        _sink = sink;
        _device = device;
        _finalizer = new SegmentFinalizer(paths, sink);
        _audio = new AudioCaptureEngine();
        _audio.SystemAudio += OnSystemAudio;
        _audio.MicAudio += OnMicAudio;
        _configSubscription = config.Subscribe(OnConfigChanged);
    }

    // ---- public surface ----------------------------------------------------

    public SessionState State
    {
        get { lock (_stateLock) return _state; }
        private set
        {
            lock (_stateLock) _state = value;
            StateChanged?.Invoke(value);
        }
    }

    /// <summary>Raised on the scheduler thread when the state changes.</summary>
    public event Action<SessionState>? StateChanged;

    /// <summary>(endedBy, endIsoLocal, showBubble) — the App layer turns showBubble into the end bubble.</summary>
    public event Action<string, string, bool>? SessionEnded;

    /// <summary>Non-fatal operational alarms (no monitors, encoder missing, all backends down).</summary>
    public event Action<string>? Alarm;

    public ScheduleEvaluator.ManualState Manual => _manual;

    public bool IsSessionActive =>
        State is SessionState.Recording or SessionState.Rotating or SessionState.Paused or SessionState.Arming;

    public void Start()
    {
        if (_loop != null) return;
        _cts = new CancellationTokenSource();
        _loop = new Thread(SchedulerLoop) { Name = "so-scheduler", IsBackground = true };
        _loop.Start();
    }

    /// <summary>
    /// Toggle hotkey. While active: stop (manualStop + bubble). While idle: force on;
    /// a second press returns to schedule control.
    /// </summary>
    public void ToggleManual()
    {
        lock (_stateLock)
        {
            if (IsSessionActive)
            {
                _manual = _manual == ScheduleEvaluator.ManualState.ForcedOn
                    ? ScheduleEvaluator.ManualState.None
                    : ScheduleEvaluator.ManualState.ForcedOff;
                _manualStopRequested = true;
            }
            else
            {
                _manual = _manual == ScheduleEvaluator.ManualState.ForcedOff
                    ? ScheduleEvaluator.ManualState.None
                    : ScheduleEvaluator.ManualState.ForcedOn;
            }
        }
        _wake.Set();
    }

    /// <summary>Best-effort synchronous close for WM_QUERYENDSESSION (short timeouts).</summary>
    public void OnShutdown()
    {
        _shutdownRequested = true;
        _wake.Set();
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < 2500 && State != SessionState.Idle && !_stopped)
        {
            Thread.Sleep(50);
        }
    }

    public void Dispose()
    {
        if (_stopped) return;
        _stopped = true;
        _shutdownRequested = true;
        _wake.Set();
        try { _cts?.Cancel(); } catch { }
        _loop?.Join(4000);

        StopCaptureSourcesSync();
        var encoder = _encoder;
        _encoder = null;
        var session = _session;
        _session = null;
        if (encoder != null)
        {
            try
            {
                encoder.FinishAsync(1500).Wait(2000);
                _finalizer.FinalizeAsync(encoder, session?.Monitors ?? new List<MonitorSummary>(),
                    AudioDetailFor(session, encoder), _config.Current.Capture.Fps,
                    Iso(_segmentStartLocal), Iso(DateTime.Now), _device.DeviceId, TimeZoneInfo.Local.Id).Wait(4000);
            }
            catch { }
            encoder.Dispose();
        }
        if (session != null) WriteSessionEntry(session, DateTime.Now, "shutdown");

        try { Task.WhenAll(_pendingFinalizers).Wait(3000); } catch { }
        _audio.Dispose();
        _configSubscription.Dispose();
        _wake.Dispose();
        _cts?.Dispose();
    }

    // ---- scheduler loop ------------------------------------------------------

    private void SchedulerLoop()
    {
        var ct = _cts!.Token;
        while (!ct.IsCancellationRequested)
        {
            var woke = _wake.Wait(200);
            if (woke) _wake.Reset();

            if (_shutdownRequested || _stopped)
            {
                if (IsSessionActive || _encoder != null)
                {
                    var close = CloseSessionAsync(_shutdownRequested ? "shutdown" : "appExit", showBubble: false, quick: true);
                    try { close.Wait(2500); } catch { }
                }
                return;
            }

            // tick at ~500 ms, or immediately when woken manually
            if (!woke && (DateTime.UtcNow - _lastTick).TotalMilliseconds < 450) continue;
            _lastTick = DateTime.UtcNow;

            try
            {
                Tick();
            }
            catch (Exception ex)
            {
                Log.Error("scheduler tick failed: " + ex);
            }
        }
    }

    private void Tick()
    {
        var config = _config.Current;
        var now = DateTime.Now;
        var plan = ScheduleEvaluator.Evaluate(config.Schedule, now, _manual);

        switch (State)
        {
            case SessionState.Idle:
                // a manual-off pressed during an active window survives until the window itself ends
                if (_manual == ScheduleEvaluator.ManualState.ForcedOff && !plan.ShouldRecord)
                {
                    _manual = ScheduleEvaluator.ManualState.None;
                    _manualStopRequested = false;
                }
                if (plan.ShouldRecord)
                {
                    StartSession(plan, config);
                }
                break;

            case SessionState.Recording:
            case SessionState.Rotating:
                var frames = Interlocked.Read(ref _framesDelivered);
                if (frames != _lastReportedFrames)
                {
                    _lastReportedFrames = frames;
                    var nowUtc = DateTime.UtcNow;
                    if ((nowUtc - _lastPipelineLogUtc).TotalSeconds >= 5)
                    {
                        _lastPipelineLogUtc = nowUtc;
                        Log.Info($"pipeline: frames={frames} audioBytes={Interlocked.Read(ref _audioBytesDelivered)} state={State}");
                    }
                }
                TickRecording(plan, config);
                break;

            case SessionState.Paused:
                if (!plan.ShouldRecord)
                {
                    EndPausedSession();
                    break;
                }
                if (!_diskPauseRequested && IdleMonitor.GetIdleMilliseconds() < 5000)
                {
                    ResumeSession(config);
                }
                break;

            case SessionState.Arming:
            case SessionState.Closing:
                // transient; the owning task moves us out
                break;
        }
    }

    private void TickRecording(ActivePlan plan, AppConfig config)
    {
        // disk watermark pause (PLN-001 7.4: over quota / low free → pause + alarm)
        if (_diskPauseRequested)
        {
            PauseSession("disk");
            return;
        }

        // idle pause (user gone → close segment silently, no bubble)
        var pauseAfter = config.Schedule.Idle.PauseAfterMin;
        if (pauseAfter > 0 && IdleMonitor.GetIdleMilliseconds() > pauseAfter * 60_000.0)
        {
            PauseSession("idle");
            return;
        }

        if (!plan.ShouldRecord)
        {
            var endedBy = _manualStopRequested ? "manualStop" : "windowEnd";
            var bubble = true; // both window-end and manual stop get the end bubble (§2.3)
            _manualStopRequested = false;
            var close = CloseSessionAsync(endedBy, bubble, quick: false);
            try { close.Wait(4000); } catch { }
            return;
        }

        // backend or audio failure mid-session → silent restart without the dead source
        // encoder process died mid-segment: close the dead segment and restart fresh
        if (_encoder != null && _encoder.Failed)
        {
            RestartSessionSilently(plan, config, "encoderFailure");
            return;
        }

        if (_degradeRequested)
        {
            _degradeRequested = false;
            RestartSessionSilently(plan, config, "degrade");
            return;
        }

        // monitor set / audio plan changed → close + reopen with new config, no bubble (§2.3)
        if (SessionPlanChanged(plan))
        {
            RestartSessionSilently(plan, config);
            return;
        }

        var segmentMinutes = Math.Max(1, config.Capture.SegmentMinutes);
        if ((DateTime.Now - _segmentStartLocal).TotalMinutes >= segmentMinutes)
        {
            RotateSegment(config);
        }
    }

    // ---- session lifecycle ------------------------------------------------

    private sealed class ActiveSession
    {
        public required long Seq { get; init; }
        public required DateTime StartLocal { get; init; }
        public required string Source { get; init; }
        public List<MonitorSummary> Monitors { get; } = new();
        public bool SystemAudio { get; set; }
        public bool MicAudio { get; set; }
        public long NextSegment = 1;
    }

    private void StartSession(ActivePlan plan, AppConfig config)
    {
        State = SessionState.Arming;
        try
        {
            var displays = MonitorEnumeration.Resolve(plan.Monitors, MonitorEnumeration.GetDisplays());
            if (displays.Count == 0)
            {
                Alarm?.Invoke("no-monitors");
                Log.Error("cannot resolve any monitor from plan: " + string.Join(",", plan.Monitors));
                State = SessionState.Idle;
                return;
            }

            if (!EncoderProbe.Get(_paths.EncoderPath).Available)
            {
                Alarm?.Invoke("encoder-missing");
                Log.Error("nxenc unavailable at " + _paths.EncoderPath);
                State = SessionState.Idle;
                return;
            }

            var session = new ActiveSession
            {
                Seq = DateTimeOffset.UtcNow.UtcTicks,
                StartLocal = DateTime.Now,
                Source = plan.Source ?? "schedule",
                SystemAudio = plan.SystemAudio ?? false,
                MicAudio = plan.MicAudio ?? false,
            };
            foreach (var display in displays)
            {
                session.Monitors.Add(new MonitorSummary(display.Key, display.Width, display.Height));
            }

            // audio starts first so the encoder input formats reflect the live devices
            if (session.SystemAudio && !_audio.StartSystem())
            {
                session.SystemAudio = false;
                Alarm?.Invoke("audio-system-unavailable");
            }
            if (session.MicAudio && !_audio.StartMic())
            {
                session.MicAudio = false;
                Alarm?.Invoke("audio-mic-unavailable");
            }

            _session = session;
            OpenProviders(displays, config);
            OpenEncoder(session, config);

            _segmentStartLocal = DateTime.Now;
            State = SessionState.Recording;
            Log.Info($"session {session.Seq} started (source={session.Source}, monitors={session.Monitors.Count}, sys={session.SystemAudio}, mic={session.MicAudio})");
        }
        catch (Exception ex)
        {
            Log.Error("arming failed: " + ex);
            Alarm?.Invoke("arming-failed");
            StopCaptureSourcesSync();
            _session = null;
            _encoder?.Dispose();
            _encoder = null;
            State = SessionState.Idle;
        }
    }

    private void OpenProviders(IReadOnlyList<DisplayInfo> displays, AppConfig config)
    {
        _providers.Clear();
        var order = CaptureSelector.BackendOrder(config.Capture.Backend).ToList();
        var usable = order.Where(CaptureSelector.IsBackendAvailable).ToList();
        lock (_backendMemoryLock)
        {
            if (usable.Count > 0 && usable.All(b => _failedBackends.Contains(b)))
            {
                // full cycle exhausted — start over and retry the preferred backend
                _failedBackends.Clear();
                Log.Info("all capture backends failed once this run; retrying preferred backend");
            }
        }
        foreach (var display in displays)
        {
            foreach (var backend in order)
            {
                if (!CaptureSelector.IsBackendAvailable(backend)) continue;
                lock (_backendMemoryLock)
                {
                    if (_failedBackends.Contains(backend)) continue; // crashed earlier this run
                }
                try
                {
                    var provider = CaptureSelector.Create(backend, display, config.Capture.Fps);
                    provider.BackendFailure += reason => OnProviderFailure(backend, reason);
                    provider.Start(frame => OnVideoFrame(provider, frame), _cts!.Token);
                    _providers.Add(provider);
                    break;
                }
                catch (Exception ex)
                {
                    Log.Warn($"backend {backend} failed for {display.Key}: {ex.Message}");
                    RememberBackendFailure(backend);
                }
            }
        }
        if (_providers.Count == 0)
        {
            throw new InvalidOperationException("no capture backend could start for any monitor");
        }
    }

    private void OpenEncoder(ActiveSession session, AppConfig config)
    {
        var dayDir = _paths.DayDir(DateOnly.FromDateTime(DateTime.Now));
        Directory.CreateDirectory(dayDir);

        var videos = _providers
            .Select(p => new VideoSourceFormat(p.Display.Width, p.Display.Height, config.Capture.Fps))
            .ToList();

        // audio stream order: system first, mic second — WriteAudio maps logical→physical accordingly
        var audios = new List<AudioSourceFormat>();
        if (session.SystemAudio) audios.Add(_audio.SystemFormat ?? new AudioSourceFormat(48000, 2));
        if (session.MicAudio) audios.Add(_audio.MicFormat ?? new AudioSourceFormat(48000, 1));

        var segmentIndex = session.NextSegment++;
        var time = DateTime.Now.ToString("HHmmss", System.Globalization.CultureInfo.InvariantCulture);
        var monitorTag = Sanitize(session.Monitors.Count > 0 ? session.Monitors[0].Key : "mon");
        var fileName = $"{time}_{segmentIndex:0000}_{monitorTag}.part.mp4";
        var outputPath = Path.Combine(dayDir, fileName);

        var encoderInfo = EncoderProbe.Get(_paths.EncoderPath);
        _encoder = new SegmentEncoder(outputPath, segmentIndex, videos, audios, config.Capture.Quality,
            _paths.EncoderPath, encoderInfo.VideoEncoder, RuntimeIdentity.Current, session.Seq,
            config.Capture.MaxWidth);
        _encoder.FailedEvent += OnEncoderFailed;
        _encoder.Start();
        _segmentStartLocal = DateTime.Now;
    }

    /// <summary>Encoder process died mid-segment: react instead of recording silently into nothing.</summary>
    private void OnEncoderFailed(SegmentEncoder encoder, string reason)
    {
        Log.Error("encoder failed: " + reason);
        Alarm?.Invoke("encoder-failed");
        // trigger a clean close of the current segment; the scheduler loop will decide whether to start a new one
        _wake.Set();
    }

    private static string Sanitize(string key)
    {
        var sb = new System.Text.StringBuilder(key.Length);
        foreach (var c in key)
        {
            sb.Append(char.IsLetterOrDigit(c) ? c : '_');
        }
        var s = sb.ToString().Trim('_');
        return s.Length == 0 ? "mon" : s;
    }

    private static string Iso(DateTime local) =>
        local.ToString("yyyy-MM-dd'T'HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);

    // ---- frame / audio routing ----------------------------------------------

    private void OnVideoFrame(IScreenCaptureProvider provider, CapturedFrame frame)
    {
        var encoder = _encoder;
        if (encoder == null)
        {
            frame.Return();
            return;
        }
        var index = _providers.IndexOf(provider);
        if (index < 0)
        {
            frame.Return();
            return;
        }
        Interlocked.Increment(ref _framesDelivered);
        encoder.WriteVideoFrame(index, frame);
    }

    private void OnSystemAudio(AudioChunk chunk) => WriteAudio(logicalSystem: true, chunk);
    private void OnMicAudio(AudioChunk chunk) => WriteAudio(logicalSystem: false, chunk);

    private void WriteAudio(bool logicalSystem, AudioChunk chunk)
    {
        var session = _session;
        var encoder = _encoder;
        if (session == null || encoder == null) return;
        Interlocked.Add(ref _audioBytesDelivered, chunk.Length);
        if (logicalSystem)
        {
            if (!session.SystemAudio) return;
            encoder.WriteAudio(0, chunk);
        }
        else
        {
            if (!session.MicAudio) return;
            encoder.WriteAudio(session.SystemAudio ? 1 : 0, chunk);
        }
    }

    private void OnProviderFailure(string backend, string reason)
    {
        Log.Warn("capture backend failure: " + reason);
        RememberBackendFailure(backend);
        _degradeRequested = true;
        _wake.Set();
    }

    private void RememberBackendFailure(string backend)
    {
        lock (_backendMemoryLock) _failedBackends.Add(backend);
    }

    // ---- transitions --------------------------------------------------------

    private bool SessionPlanChanged(ActivePlan plan)
    {
        var session = _session;
        if (session == null) return true;
        var displays = MonitorEnumeration.Resolve(plan.Monitors, MonitorEnumeration.GetDisplays());
        var keys = displays.Select(d => d.Key).ToList();
        if (!keys.SequenceEqual(session.Monitors.Select(m => m.Key), StringComparer.OrdinalIgnoreCase))
        {
            return true;
        }
        return (plan.SystemAudio ?? false) != session.SystemAudio || (plan.MicAudio ?? false) != session.MicAudio;
    }

    private void RestartSessionSilently(ActivePlan plan, AppConfig config, string endedBy = "configChange")
    {
        Log.Info("restarting session for new capture plan (silent)");
        var close = CloseSessionAsync(endedBy, showBubble: false, quick: false);
        try { close.Wait(4000); } catch { }
        StartSession(plan, config);
    }

    /// <summary>Disk watermark control (PLN-001 7.4): while set, an active session pauses;
    /// resumed automatically once the flag clears.</summary>
    public void SetDiskPause(bool pause)
    {
        if (_diskPauseRequested == pause) return;
        _diskPauseRequested = pause;
        Log.Info("disk pause requested: " + pause);
        if (pause && State is SessionState.Recording or SessionState.Rotating)
        {
            _wake.Set();
        }
        if (!pause && State == SessionState.Paused)
        {
            _wake.Set();
        }
    }

    private void PauseSession(string reason)
    {
        State = SessionState.Paused;
        Log.Info(reason + " pause: closing segment and pausing capture");
        StopCaptureSourcesSync();
        _pendingFinalizers.Add(CloseSegmentAsync(quick: false));
    }

    private void ResumeSession(AppConfig config)
    {
        var session = _session;
        if (session == null)
        {
            State = SessionState.Idle;
            return;
        }
        try
        {
            if (session.SystemAudio && !_audio.StartSystem()) session.SystemAudio = false;
            if (session.MicAudio && !_audio.StartMic()) session.MicAudio = false;
            var resolved = MonitorEnumeration.Resolve(
                session.Monitors.Select(m => m.Key).ToList(), MonitorEnumeration.GetDisplays());
            OpenProviders(resolved, config);
            OpenEncoder(session, config);
            State = SessionState.Recording;
            Log.Info("resumed from idle pause");
        }
        catch (Exception ex)
        {
            Log.Error("resume failed: " + ex);
            EndPausedSession();
        }
    }

    private void EndPausedSession()
    {
        var session = _session;
        _session = null;
        State = SessionState.Idle;
        if (session == null) return;
        WriteSessionEntry(session, DateTime.Now, "windowEnd");
    }

    private void RotateSegment(AppConfig config)
    {
        State = SessionState.Rotating;
        var old = _encoder;
        _encoder = null;
        try
        {
            OpenEncoder(_session!, config);
        }
        catch (Exception ex)
        {
            Log.Error("rotation open failed: " + ex);
        }
        State = SessionState.Recording;
        if (old == null) return;

        var session = _session!;
        var startIso = Iso(_segmentStartLocal);
        var fps = config.Capture.Fps;
        var detail = AudioDetailFor(session, old);
        _pendingFinalizers.Add(Task.Run(async () =>
        {
            try
            {
                await old.FinishAsync(3000);
                await _finalizer.FinalizeAsync(old, session.Monitors, detail, fps,
                    startIso, Iso(DateTime.Now), _device.DeviceId, TimeZoneInfo.Local.Id);
            }
            catch (Exception ex)
            {
                Log.Error("rotation finalize failed: " + ex);
            }
            finally
            {
                old.Dispose();
            }
        }));
        Log.Info("segment rotated");
    }

    private static AudioDetail AudioDetailFor(ActiveSession? session, SegmentEncoder encoder)
    {
        var droppedMs = encoder.DroppedAudioChunks * 50; // 50 ms audio blocks
        return new AudioDetail(session?.SystemAudio ?? false, session?.MicAudio ?? false, droppedMs);
    }

    private async Task CloseSessionAsync(string endedBy, bool showBubble, bool quick)
    {
        var session = _session;
        var encoder = _encoder;
        _session = null;
        _encoder = null;

        State = SessionState.Closing;
        StopCaptureSourcesSync();

        var end = DateTime.Now;
        try
        {
            if (session != null)
            {
                if (encoder != null)
                {
                    try
                    {
                        await encoder.FinishAsync(quick ? 1500 : 3000);
                    }
                    catch (Exception ex)
                    {
                        Log.Warn("encoder close failed: " + ex.Message);
                    }
                    try
                    {
                        await _finalizer.FinalizeAsync(encoder, session.Monitors,
                            AudioDetailFor(session, encoder), _config.Current.Capture.Fps,
                            Iso(_segmentStartLocal), Iso(end), _device.DeviceId, TimeZoneInfo.Local.Id);
                    }
                    catch (Exception ex)
                    {
                        Log.Error("finalize failed: " + ex);
                    }
                    encoder.Dispose();
                }
                WriteSessionEntry(session, end, endedBy);
                Log.Info($"session {session.Seq} ended by {endedBy} ({(end - session.StartLocal).TotalMinutes:0.#} min)");
            }
        }
        finally
        {
            State = SessionState.Idle;
        }

        if (session != null && showBubble)
        {
            SessionEnded?.Invoke(endedBy, Iso(end), true);
        }
    }

    /// <summary>Close the current segment (pause) without ending the session.</summary>
    private async Task CloseSegmentAsync(bool quick)
    {
        var encoder = _encoder;
        var session = _session;
        _encoder = null;
        if (encoder == null || session == null) return;
        var startIso = Iso(_segmentStartLocal);
        var detail = AudioDetailFor(session, encoder);
        var fps = _config.Current.Capture.Fps;
        try
        {
            await encoder.FinishAsync(quick ? 1500 : 3000);
            await _finalizer.FinalizeAsync(encoder, session.Monitors, detail, fps,
                startIso, Iso(DateTime.Now), _device.DeviceId, TimeZoneInfo.Local.Id);
        }
        catch (Exception ex)
        {
            Log.Error("segment close failed: " + ex);
        }
        finally
        {
            encoder.Dispose();
        }
    }

    private void WriteSessionEntry(ActiveSession session, DateTime end, string endedBy)
    {
        try
        {
            var dayDir = _paths.DayDir(DateOnly.FromDateTime(session.StartLocal));
            var manifest = new DailyManifest(dayDir);
            if (string.IsNullOrEmpty(manifest.DeviceId))
            {
                manifest = DailyManifest.CreateForDay(
                    dayDir,
                    _device.DeviceId,
                    DateOnly.FromDateTime(session.StartLocal).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                    TimeZoneInfo.Local.Id);
            }
            manifest.AddSession(new SessionEntry(
                Start: Iso(session.StartLocal),
                End: Iso(end),
                Source: session.Source,
                Audio: new AudioSummary(session.SystemAudio, session.MicAudio),
                EndedBy: endedBy));
        }
        catch (Exception ex)
        {
            Log.Error("manifest session entry failed: " + ex);
        }
    }

    private void StopCaptureSourcesSync()
    {
        foreach (var provider in _providers)
        {
            try { provider.Dispose(); } catch { }
        }
        _providers.Clear();
        try { _audio.Stop(); } catch { }
    }

    private void OnConfigChanged(AppConfig _)
    {
        // re-evaluation happens on the next tick; capture-affecting changes restart the session there
        _wake.Set();
    }
}
