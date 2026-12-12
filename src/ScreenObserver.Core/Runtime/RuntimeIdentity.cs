namespace ScreenObserver.Core.Runtime;

/// <summary>
/// The runtime identity of an installed ScreenObserver host.
/// Derived from the host process name (the installer names the exe after the identity, see PLN-001 §3.13 / D15).
/// Everything user-visible at runtime derives from this single string: data directory, mutex, log file names,
/// scheduled task names and window titles.
/// </summary>
public static class RuntimeIdentity
{
    /// <summary>Fallback identity used when the process name cannot be determined.</summary>
    public const string Default = "ScreenObserver";

    private static string? _cached;

    /// <summary>Current runtime identity (host process base name). Never empty.</summary>
    public static string Current
    {
        get
        {
            if (_cached is not null) return _cached;
            string name;
            try { name = Environment.ProcessPath is { } p ? Path.GetFileNameWithoutExtension(p) : Default; }
            catch { name = Default; }
            if (string.IsNullOrWhiteSpace(name)) name = Default;
            _cached = name;
            return _cached;
        }
    }

    /// <summary>Allow tests / soctl to pin an explicit identity.</summary>
    public static void Override(string? identity)
    {
        _cached = string.IsNullOrWhiteSpace(identity) ? null : identity;
    }

    public static string MutexName => $@"Global\{Current}Agent";
    public static string EnsureMutexName => $@"Global\{Current}Ensure";
}
