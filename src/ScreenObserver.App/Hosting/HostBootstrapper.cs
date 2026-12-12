using System.Windows;
using System.Windows.Threading;
using ScreenObserver.Core.Config;
using ScreenObserver.Core.Logging;
using ScreenObserver.Core.Recording;
using ScreenObserver.Core.Runtime;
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
    private IDisposable? _configSubscription;
    private bool _disposed;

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

        _session = new SessionManager(_paths, _config, sink: null, device: _device);
        _session.StateChanged += state => Log.Info("state -> " + state);
        _session.SessionEnded += OnSessionEnded;
        _session.Alarm += OnAlarm;
        _session.Start();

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
        // Settings window arrives with the password gate (M2/M4, PLN-001 2.4).
        RunOnUiThread(() => EndBubble.Show("设置界面将在密码门禁模块启用后可用", 4, BubbleTone.Warning));
        Log.Info("settings hotkey pressed (UI pending)");
    }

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
            _session.Dispose();
        }
        catch (Exception ex)
        {
            Log.Error("session dispose failed: " + ex);
        }

        _hotkeys.Dispose();

        if (_instanceMutex != null)
        {
            try { _instanceMutex.ReleaseMutex(); } catch { }
            _instanceMutex.Dispose();
            _instanceMutex = null;
        }

        Log.Info("host stopped");
    }
}
