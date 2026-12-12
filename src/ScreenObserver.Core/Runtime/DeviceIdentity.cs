using System.Text.Json;

namespace ScreenObserver.Core.Runtime;

/// <summary>Stable per-installation device id stored next to the config (device.json).</summary>
public sealed class DeviceIdentity
{
    public string DeviceId { get; }

    private DeviceIdentity(string deviceId)
    {
        DeviceId = deviceId;
    }

    public static DeviceIdentity Load(AppPaths paths)
    {
        var path = paths.DeviceFile;
        try
        {
            if (File.Exists(path))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(path));
                if (doc.RootElement.TryGetProperty("deviceId", out var id))
                {
                    var value = id.GetString();
                    if (!string.IsNullOrWhiteSpace(value)) return new DeviceIdentity(value);
                }
            }
        }
        catch
        {
            // fall through to regenerate
        }

        var fresh = Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(paths.ConfigDir);
            File.WriteAllText(path, JsonSerializer.Serialize(new { deviceId = fresh }));
        }
        catch
        {
            // read-only media — id stays ephemeral for this run
        }
        return new DeviceIdentity(fresh);
    }
}
