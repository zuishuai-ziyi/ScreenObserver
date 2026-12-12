namespace ScreenObserver.Core.Runtime;

/// <summary>
/// Canonical on-disk layout (PLN-001 §4.1):
/// <code>
/// %LocalAppData%\{runtimeId}\
///   bin\ {runtimeId}.exe  nxenc.exe  nxprobe.exe  Reviewer.exe  soctl.exe
///   config\ config.dat  device.json
///   data\ {yyyyMMdd}\ segments + manifest.json
///   data\ queue.db
///   logs\ {runtimeId}-.log
/// </code>
/// </summary>
public sealed class AppPaths
{
    public string Root { get; }
    public string BinDir { get; }
    public string ConfigDir { get; }
    public string ConfigFile { get; }
    public string DeviceFile { get; }
    public string DataDir { get; }
    public string QueueDb { get; }
    public string LogsDir { get; }

    public static string HostExeName => $"{RuntimeIdentity.Current}.exe";
    public static string SyncTaskName => $"{RuntimeIdentity.Current}Sync";
    public static string HealthTaskName => $"{RuntimeIdentity.Current}Sync-Health";

    private AppPaths(string root, string binDir)
    {
        Root = root;
        BinDir = binDir;
        ConfigDir = Path.Combine(root, "config");
        ConfigFile = Path.Combine(ConfigDir, "config.dat");
        DeviceFile = Path.Combine(ConfigDir, "device.json");
        DataDir = Path.Combine(root, "data");
        QueueDb = Path.Combine(DataDir, "queue.db");
        LogsDir = Path.Combine(root, "logs");
    }

    /// <summary>Standard installed layout under %LocalAppData%\{runtimeId}.</summary>
    public static AppPaths ForIdentity(string? identity = null)
    {
        if (!string.IsNullOrWhiteSpace(identity)) RuntimeIdentity.Override(identity);
        var root = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            RuntimeIdentity.Current);
        return new AppPaths(root, AppContext.BaseDirectory);
    }

    /// <summary>Explicit layout for tests / --archive tools.</summary>
    public static AppPaths ForRoot(string root, string? binDir = null)
    {
        return new AppPaths(root, binDir ?? Path.Combine(root, "bin"));
    }

    public string DayDir(DateOnly day) => Path.Combine(DataDir, day.ToString("yyyyMMdd", System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>Path of the encoder binary (renamed LGPL ffmpeg).</summary>
    public string EncoderPath
    {
        get
        {
            var beside = Path.Combine(BinDir, "nxenc.exe");
            if (File.Exists(beside)) return beside;
            // dev fallback: repo tools directory or PATH-named binary
            var dev = Path.Combine(AppContext.BaseDirectory, "nxenc.exe");
            return dev;
        }
    }

    /// <summary>Path of the probe binary (renamed ffprobe).</summary>
    public string ProbePath
    {
        get
        {
            var beside = Path.Combine(BinDir, "nxprobe.exe");
            if (File.Exists(beside)) return beside;
            return Path.Combine(AppContext.BaseDirectory, "nxprobe.exe");
        }
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(BinDir);
        Directory.CreateDirectory(ConfigDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogsDir);
    }
}
