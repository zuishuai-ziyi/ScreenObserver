using ScreenObserver.Core.Config;
using ScreenObserver.Core.Logging;

namespace ScreenObserver.ConfigUI;

/// <summary>Lifecycle surface implemented by all settings pages.</summary>
public interface ISettingsPage
{
    /// <summary>Runs once after the window has loaded all pages.</summary>
    void OnFirstShown() { }
    /// <summary>Runs every time this page becomes selected.</summary>
    void OnShown() { }
}

/// <summary>Shared debounced config save helper for settings pages.</summary>
internal static class SettingsSaver
{
    private static readonly Dictionary<ISettingsPage, System.Timers.Timer> Timers = [];
    private static readonly object Gate = new();

    /// <summary>Save 500ms after the last edit from this page.</summary>
    public static void SaveDebounced(ISettingsPage owner, IEditorHost host,
        Action<AppConfig> mutate)
    {
        lock (Gate)
        {
            if (Timers.Remove(owner, out var timer))
            {
                timer.Stop();
                timer.Dispose();
            }
            timer = new System.Timers.Timer(500) { AutoReset = false };
            timer.Elapsed += (_, _) =>
            {
                try
                {
                    host.Config.Mutate(mutate);
                }
                catch (Exception ex)
                {
                    Log.Warn("settings: save failed: " + ex.Message, ex);
                }
            };
            Timers[owner] = timer;
            timer.Start();
        }
    }
}
