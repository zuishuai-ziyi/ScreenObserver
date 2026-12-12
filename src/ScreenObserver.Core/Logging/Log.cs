using System.Globalization;
using Serilog;
using Serilog.Events;
using ScreenObserver.Core.Runtime;

namespace ScreenObserver.Core.Logging;

/// <summary>Central Serilog bootstrap (PLN-001 §3.16). Log files carry the runtime identity.</summary>
public static class Log
{
    private static ILogger _log = Serilog.Core.Logger.None;
    private static bool _initialized;

    public static ILogger Current => _log;

    /// <summary>Initialize rolling file logging. Falls back to a silent logger so a broken log dir never crashes the host.</summary>
    public static void Init(AppPaths paths, LogVerbosity verbosity = LogVerbosity.Information)
    {
        try
        {
            paths.EnsureDirectories();
            var level = verbosity switch
            {
                LogVerbosity.Debug => LogEventLevel.Debug,
                LogVerbosity.Verbose => LogEventLevel.Verbose,
                _ => LogEventLevel.Information,
            };
            var name = RuntimeIdentity.Current.ToLowerInvariant();
            var cfg = new LoggerConfiguration()
                .MinimumLevel.Is(level)
                .WriteTo.File(
                    Path.Combine(paths.LogsDir, $"{name}-.log"),
                    rollingInterval: RollingInterval.Day,
                    retainedFileCountLimit: 3,
                    fileSizeLimitBytes: 10 * 1024 * 1024,
                    rollOnFileSizeLimit: true,
                    outputTemplate: "{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level:u3}] {Message:lj}{NewLine}{Exception}",
                    formatProvider: CultureInfo.InvariantCulture)
                .Enrich.FromLogContext();
            _log = cfg.CreateLogger();
            _initialized = true;
        }
        catch
        {
            _log = Serilog.Core.Logger.None;
        }
    }

    /// <summary>Test hook: route logs to a provided sink.</summary>
    public static void InitForTests(ILogger logger)
    {
        _log = logger;
        _initialized = true;
    }

    public static bool IsInitialized => _initialized;

    public static void Information(string msg) => _log.Information(msg);
    public static void Warning(string msg) => _log.Warning(msg);
    public static void Error(string msg) => _log.Error(msg);
    public static void Error(string msg, Exception ex) => _log.Error(ex, "{Message}", msg);
    public static void Debug(string msg) => _log.Debug(msg);

    /// <summary>Short aliases used across the capture/encoding pipeline.</summary>
    public static void Info(string msg) => _log.Information(msg);
    public static void Warn(string msg) => _log.Warning(msg);
    public static void Info(string msg, Exception ex) => _log.Error(ex, "{Message}", msg);
    public static void Warn(string msg, Exception ex) => _log.Error(ex, "{Message}", msg);
}

public enum LogVerbosity
{
    Information = 0,
    Debug = 1,
    Verbose = 2,
}
