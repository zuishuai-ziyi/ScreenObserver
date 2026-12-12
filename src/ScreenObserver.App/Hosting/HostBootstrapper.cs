using System.IO;
using System.Windows;
using System.Windows.Threading;
using ScreenObserver.Core.Config;
using ScreenObserver.Core.Logging;
using ScreenObserver.Core.Recording;
using ScreenObserver.Core.Runtime;
using ScreenObserver.Core.Storage;
using ScreenObserver.Core.Upload;
using ScreenObserver.App.Hosting;
using ScreenObserver.App.UI;

namespace ScreenObserver.App.Hosting;

/// <summary>
/// Composition root of the hidden host (PLN-001 2.2): single-instance mutex, logging,
/// config, session manager, hotkeys, bubbles, system shutdown/power handling.
/// The host has no taskbar presence; its only visuals are bubbles and (M2) the settings window.
/// </summary>
internal sealed class HostBootstrapper : IDisposable
{
    private readonly Application _app;
    private Mutex? _instanceMutex;

    private AppPaths _paths = null!;
    private ConfigService _config = null!;
    private DeviceIdentity _device = null!;
    private SessionManager _session = null!;
    private HotkeyListener _hotkeys = null!;
    private QueueDb? _queueDb;
    private UploadAgent? _uploadAgent;
    private System.Timers.Timer? _diskTimer;
    private IDisposable? _configSubscription;
    private bool _disposed;
    private bool _diskAlarmShown;

    public HostBootstrapper(Application app)
    {
        _app = app;
    }

    public void Start()
    {
        // -- single instance (Global\{identity}Agent) --
        bool createdNew;
        _instanceMutex = new Mutex(initiallyOwned: true, RuntimeIdentity.MutexName, out createdNew);
        if (!createdNew)
        {
            try
            {
                // a previous owner crashed without releasing: the OS abandoned the mutex
                _instanceMutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                createdNew = true;
            }
        }
        if (!createdNew)
        {
            _instanceMutex.Dispose();
            _instanceMutex = null;
            _app.Shutdown(0);
            return;
        }

        // -- runtime services --
        _paths = AppPaths.ForIdentity(null);
        _paths.EnsureDirectories();
        Log.Init(_paths);

        _device = DeviceIdentity.Load(_paths);

        _config = new ConfigService(_paths);
        _config.ConfigError += error => Log.Warn("config: " + error);

        // -- upload pipeline (M3): queue db + agent, sink feeds finalized segments --
        _queueDb = new QueueDb(Path.Combine(_paths.DataDir, "queue.db"));
        _uploadAgent = new UploadAgent(
            _queueDb,
            () => UploadModeParser.Parse(_config.Current.Upload.Mode),
            CreateUploader,
            () => _config.Current.Upload);
        _uploadAgent.Start();

        _session = new SessionManager(_paths, _config, sink: _uploadAgent, device: _device);
        _session.StateChanged += state => Log.Info("state -> " + state);
        _session.SessionEnded += OnSessionEnded;
        _session.Alarm += OnAlarm;
        _session.Start();

        // -- disk governance (M3): watermark check every 60s + quota enforcement --
        _diskTimer = new System.Timers.Timer(TimeSpan.FromSeconds(60)) { AutoReset = true };
        _diskTimer.Elapsed += (_, _) => CheckDiskWatermark();
        _diskTimer.Start();

        HostContext.Bind(new HostContext
        {
            Paths = _paths,
            Config = _config,
            Device = _device,
            Session = _session,
        });

        // -- interaction surface --
        _hotkeys = new HotkeyListener();
        _hotkeys.SettingsPressed += OnSettingsRequested;
        _hotkeys.TogglePressed += OnTogglePressed;
        _hotkeys.RegistrationFailed += OnHotkeyFailed;
        ApplyHotkeys(_config.Current);

        _configSubscription = _config.Subscribe(cfg => RunOnUiThread(() => ApplyHotkeys(cfg)));

        // -- system events (logoff / shutdown / power) --
        Microsoft.Win32.SystemEvents.SessionEnding += OnSessionEnding;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        Log.Info("host started: " + RuntimeIdentity.Current + " device=" + _device.DeviceId);
    }

    private void ApplyHotkeys(AppConfig config)
    {
        if (_disposed) return;
        try
        {
            _hotkeys.Apply(config.Hotkeys.Settings, config.Hotkeys.Toggle);
        }
        catch (Exception ex)
        {
            Log.Warn("hotkey apply failed: " + ex.Message);
        }
    }

    private void OnSettingsRequested()
    {
        RunOnUiThread(() =>
        {
            try
            {
                if (_disposed) return;

                if (_settingsWindow is { IsLoaded: true })
                {
                    _settingsWindow.Activate();
                    return;
                }

                // PLN-001 2.4: password gate before the settings window
                if (!ConfigUI.PasswordGateWindow.RequestAccess(null, _config))
                {
                    Log.Info("settings gate denied");
                    return;
                }

                _settingsWindow = new SettingsWindow(HostContext.Current!);
                _settingsWindow.Show();
            }
            catch (Exception ex)
            {
                Log.Error("settings window failed: " + ex);
            }
        });
        Log.Info("settings hotkey pressed");
    }

    private SettingsWindow? _settingsWindow;

    private void OnTogglePressed()
    {
        try
        {
            _session.ToggleManual();
        }
        catch (Exception ex)
        {
            Log.Error("toggle failed: " + ex);
        }
    }

    private void OnHotkeyFailed(string reason)
    {
        Log.Warn("hotkey: " + reason);
    }

    private void OnSessionEnded(string endedBy, string endIso, bool showBubble)
    {
        Log.Info($"session ended: {endedBy} at {endIso} bubble={showBubble}");
        try { _uploadAgent?.OnSessionEnded(); } catch { /* best-effort */ }
        if (!showBubble) return;
        var prompts = _config.Current.Prompts;
        RunOnUiThread(() => EndBubble.Show(prompts.EndText, prompts.BubbleSeconds));
    }

    private void OnAlarm(string alarm)
    {
        Log.Warn("alarm: " + alarm);
        RunOnUiThread(() => EndBubble.Show(alarm, 4, BubbleTone.Warning));
    }

    private void OnSessionEnding(object? sender, Microsoft.Win32.SessionEndingEventArgs e)
    {
        Log.Info("session ending: " + e.Reason);
        try
        {
            _session.OnShutdown(); // best-effort graceful close, no bubble (PLN-001 2.3)
        }
        finally
        {
            _app.Shutdown(0);
        }
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        // sleep: the fMP4 container survives an abrupt kill; the scheduler re-evaluates on resume.
        Log.Info("power mode: " + e.Mode);
    }

    private WebDavUploader? CreateUploader(UploadTask? _)
    {
        var upload = _config.Current.Upload;
        if (upload.Mode is "off" or "" || string.IsNullOrWhiteSpace(upload.Server))
        {
            return null;
        }
        var secret = SecretProtector.Unprotect(upload.Auth.Secret);
        var verify = !string.Equals(upload.Verify, "none", StringComparison.OrdinalIgnoreCase);
        var fingerprint = string.IsNullOrWhiteSpace(upload.CertFingerprint) ? null : upload.CertFingerprint;
        return new WebDavUploader(upload.Server, upload.Auth.User, secret, fingerprint, verify);
    }

    private void CheckDiskWatermark()
    {
        try
        {
            var governor = new DiskGovernor(_paths);
            var config = _config.Current.Disk;
            var status = governor.CheckWatermark(config);

            _session.SetDiskPause(status.ShouldPauseRecording);

            if (status.ShouldPauseRecording)
            {
                Log.Warn($"disk watermark: total={status.TotalDataBytes / (1024.0 * 1024):F0}MB " +
                         $"free={status.DriveFreeBytes / (1024.0 * 1024):F0}MB pause={status.ShouldPauseRecording}");
                if (!_diskAlarmShown)
                {
                    _diskAlarmShown = true;
                    RunOnUiThread(() => EndBubble.Show("磁盘水位不足，已暂停录制", 6, BubbleTone.Warning));
                }
                // EnforceQuota only removes done/skipped uploads; never pending data.
                governor.EnforceQuota(config);
            }
            else if (_diskAlarmShown)
            {
                _diskAlarmShown = false;
            }
        }
        catch (Exception ex)
        {
            Log.Warn("disk governor failed: " + ex.Message, ex);
        }
    }

    private void RunOnUiThread(Action action)
    {
        var dispatcher = _app.Dispatcher;
        if (dispatcher.CheckAccess()) action();
        else dispatcher.BeginInvoke(action, DispatcherPriority.Normal);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        Microsoft.Win32.SystemEvents.SessionEnding -= OnSessionEnding;
        Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        _configSubscription?.Dispose();

        try
        {
            _settingsWindow?.Close();
        }
        catch { /* closing during shutdown is best-effort */ }
        _settingsWindow = null;

        HostContext.Unbind(HostContext.Current!);

        try
        {
            _diskTimer?.Stop();
            _diskTimer?.Dispose();
            _diskTimer = null;
        }
        catch { /* best-effort */ }

        try
        {
            _session?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("session dispose failed: " + ex);
        }

        try
        {
            _uploadAgent?.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("upload agent dispose failed: " + ex);
        }
        _uploadAgent = null;
        _queueDb = null;

        _hotkeys?.Dispose();

        if (_instanceMutex != null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }

        Log.Info("host stopped");
    }
}
