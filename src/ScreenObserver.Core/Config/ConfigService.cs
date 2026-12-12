using System.Text.Json;
using System.Text.Json.Serialization;
using ScreenObserver.Core.Runtime;

namespace ScreenObserver.Core.Config;

/// <summary>
/// Loads/saves the sealed config.dat with atomic writes, linear migrations, hot reload
/// (FileSystemWatcher + debounce) and self-write suppression (PLN-001 §3.10).
/// </summary>
public sealed class ConfigService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private readonly string _path;
    private readonly string _watchDir;
    private readonly object _lock = new();
    private readonly List<Action<AppConfig>> _subscribers = new();

    private FileSystemWatcher? _watcher;
    private volatile bool _selfWrite;
    private CancellationTokenSource? _reloadCts;
    private AppConfig _current;

    public event Action<string>? ConfigError;

    public AppConfig Current
    {
        get { lock (_lock) return _current; }
    }

    public bool ExistsOnDisk => File.Exists(_path);

    public ConfigService(AppPaths paths)
    {
        _path = paths.ConfigFile;
        _watchDir = Path.GetDirectoryName(_path)!;
        _current = Load();
        StartWatching();
    }

    public ConfigService(AppConfig seed, string filePath)
    {
        _path = filePath;
        _watchDir = Path.GetDirectoryName(_path)!;
        _current = seed;
    }

    private AppConfig Load()
    {
        try
        {
            if (!File.Exists(_path)) return new AppConfig();
            var sealedBytes = File.ReadAllBytes(_path);
            var json = ConfigCrypto.Unseal(sealedBytes);
            var config = JsonSerializer.Deserialize<AppConfig>(json, JsonOpts) ?? new AppConfig();
            return Migrations.Apply(config);
        }
        catch (Exception ex)
        {
            // Never crash the host over a broken config: log, quarantine, start fresh.
            try
            {
                if (File.Exists(_path))
                    File.Move(_path, _path + ".corrupt." + Environment.TickCount64.ToString(System.Globalization.CultureInfo.InvariantCulture), overwrite: true);
            }
            catch { /* best effort */ }
            ConfigError?.Invoke($"Config load failed, starting fresh: {ex.Message}");
            return new AppConfig();
        }
    }

    /// <summary>Persist current configuration (atomic temp+rename). Suppresses the hot-reload echo.</summary>
    public void Save()
    {
        string json;
        lock (_lock) json = JsonSerializer.Serialize(_current, JsonOpts);
        var bytes = ConfigCrypto.Seal(json);
        paths_EnsureDir();
        _selfWrite = true;
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            if (File.Exists(_path))
            {
                File.Replace(tmp, _path, null);
            }
            else
            {
                File.Move(tmp, _path);
            }
        }
        finally
        {
            // keep suppression active briefly so the watcher's echo events are ignored
            var cts = new CancellationTokenSource();
            var old = Interlocked.Exchange(ref _reloadCts, cts);
            old?.Cancel();
            old?.Dispose();
            _ = Task.Delay(700, cts.Token).ContinueWith(_ => _selfWrite = false,
                TaskScheduler.Default);
        }
    }

    private void paths_EnsureDir()
    {
        var dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    /// <summary>Register for atomic config-change notifications (debounced).</summary>
    public IDisposable Subscribe(Action<AppConfig> onChange)
    {
        lock (_lock) _subscribers.Add(onChange);
        return new Subscription(() =>
        {
            lock (_lock) _subscribers.Remove(onChange);
        });
    }

    /// <summary>Apply a mutation atomically, persist, and notify subscribers.</summary>
    public void Mutate(Action<AppConfig> mutate)
    {
        lock (_lock)
        {
            mutate(_current);
        }
        Save();
        Notify();
    }

    private void Notify()
    {
        List<Action<AppConfig>> snapshot;
        lock (_lock) snapshot = _subscribers.ToList();
        AppConfig cfg;
        lock (_lock) cfg = _current;
        foreach (var sub in snapshot)
        {
            try { sub(cfg); }
            catch (Exception ex) { ConfigError?.Invoke($"Config subscriber failed: {ex.Message}"); }
        }
    }

    private void StartWatching()
    {
        try
        {
            Directory.CreateDirectory(_watchDir);
            _watcher = new FileSystemWatcher(_watchDir, Path.GetFileName(_path))
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size,
            };
            _watcher.Changed += (_, _) => OnFileTouched();
            _watcher.Created += (_, _) => OnFileTouched();
            _watcher.EnableRaisingEvents = true;
        }
        catch (Exception ex)
        {
            ConfigError?.Invoke($"Config watcher unavailable: {ex.Message}");
        }
    }

    private void OnFileTouched()
    {
        if (_selfWrite) return;
        var cts = new CancellationTokenSource();
        var old = Interlocked.Exchange(ref _reloadCts, cts);
        old?.Cancel();
        old?.Dispose();
        _ = Task.Delay(500, cts.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            Reload();
        }, TaskScheduler.Default);
    }

    /// <summary>Explicit reload (also used by tests and soctl).</summary>
    public void Reload()
    {
        var fresh = Load();
        lock (_lock) _current = fresh;
        Notify();
    }

    private sealed class Subscription(Action dispose) : IDisposable
    {
        public void Dispose() => dispose();
    }

    public void Dispose()
    {
        _reloadCts?.Cancel();
        _reloadCts?.Dispose();
        _watcher?.Dispose();
    }
}

/// <summary>Linear config schema migrations (future versions upgrade old config.dat in place).</summary>
public static class Migrations
{
    public static AppConfig Apply(AppConfig config)
    {
        // v1 is current; future migrations chain here: while (config.ConfigVersion < Latest) { ... }
        return config;
    }
}
