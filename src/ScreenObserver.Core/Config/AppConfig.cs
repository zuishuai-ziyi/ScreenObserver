namespace ScreenObserver.Core.Config;

/// <summary>
/// Root configuration schema (PLN-001 §4.3 + §3.8/§3.9/§3.11/§3.6).
/// Persisted encrypted (AES-256-GCM + DPAPI) in config.dat. Versioned for linear migrations.
/// </summary>
public sealed class AppConfig
{
    public int ConfigVersion { get; set; } = 1;

    public ScheduleConfig Schedule { get; set; } = new();
    public CaptureConfig Capture { get; set; } = new();
    public UploadConfig Upload { get; set; } = new();
    public DiskConfig Disk { get; set; } = new();
    public PromptConfig Prompts { get; set; } = new();
    public SecurityConfig Security { get; set; } = new();
    public HotkeyConfig Hotkeys { get; set; } = new();
}

public sealed class ScheduleConfig
{
    public List<ScheduleRule> Rules { get; set; } = new();
    public List<ExceptionDay> Exceptions { get; set; } = new();
    public IdleConfig Idle { get; set; } = new();
    public ManualConfig Manual { get; set; } = new();
}

public sealed class ScheduleRule
{
    public string Name { get; set; } = "";
    public bool Enabled { get; set; } = true;
    /// <summary>Higher wins for audio selection when several rules are active (PLN-001 §3.2).</summary>
    public int Priority { get; set; } = 10;
    /// <summary>Empty = every weekday.</summary>
    public List<string> Weekdays { get; set; } = new();
    /// <summary>Specific dates ("2026-12-20") or ranges ("2026-12-25..2026-12-31"). Empty = unrestricted.</summary>
    public List<string> Dates { get; set; } = new();
    public List<TimeWindow> Windows { get; set; } = new();
    /// <summary>"primary" or monitor device paths; empty = primary only.</summary>
    public List<string> Monitors { get; set; } = new();
    public AudioSelection Audio { get; set; } = new();
}

public sealed class TimeWindow
{
    /// <summary>"HH:mm" local time.</summary>
    public string From { get; set; } = "09:00";
    /// <summary>"HH:mm" local time; From &gt; To means crossing midnight.</summary>
    public string To { get; set; } = "18:00";
}

public sealed class AudioSelection
{
    public bool System { get; set; } = true;
    public bool Mic { get; set; }
}

public sealed class ExceptionDay
{
    public List<string> Dates { get; set; } = new();
    public string Note { get; set; } = "";
}

public sealed class IdleConfig
{
    /// <summary>Pause recording after N minutes without input. 0 = disabled.</summary>
    public int PauseAfterMin { get; set; } = 3;
}

public sealed class ManualConfig
{
    public List<string> DefaultMonitors { get; set; } = new() { "primary" };
    public AudioSelection DefaultAudio { get; set; } = new() { System = true, Mic = true };
}

public sealed class CaptureConfig
{
    /// <summary>Frames per second target: 5/10/15/24.</summary>
    public int Fps { get; set; } = 10;
    /// <summary>0 = native resolution; otherwise downscale to max width preserving aspect.</summary>
    public int MaxWidth { get; set; }
    /// <summary>Segment length minutes (5..30).</summary>
    public int SegmentMinutes { get; set; } = 10;
    /// <summary>Quality preset: native | balanced | compact.</summary>
    public string Quality { get; set; } = "balanced";
    /// <summary>Preferred backend order, probe-driven. auto | wgc | dda | gdi.</summary>
    public string Backend { get; set; } = "auto";
}

public sealed class UploadConfig
{
    /// <summary>immediate | afterSession | manual | off.</summary>
    public string Mode { get; set; } = "immediate";
    public string Server { get; set; } = "";
    public DavAuth Auth { get; set; } = new();
    /// <summary>size | none.</summary>
    public string Verify { get; set; } = "size";
    public UploadRetry Retry { get; set; } = new();
    /// <summary>Serial upload worker only (WebDAV compatibility).</summary>
    public int Concurrency { get; set; } = 1;
    /// <summary>Optional SHA-256 fingerprint (hex) of a self-signed server certificate to trust.</summary>
    public string CertFingerprint { get; set; } = "";
}

public sealed class DavAuth
{
    /// <summary>basic | none.</summary>
    public string Type { get; set; } = "basic";
    public string User { get; set; } = "";
    /// <summary>DPAPI-encrypted secret (machine+user bound). Never stored in plaintext.</summary>
    public string Secret { get; set; } = "";
}

public sealed class UploadRetry
{
    /// <summary>0 = unlimited attempts.</summary>
    public int MaxAttempts { get; set; }
    public int InitialBackoffSec { get; set; } = 30;
    public int MaxBackoffSec { get; set; } = 900;
}

public sealed class DiskConfig
{
    /// <summary>Local data directory quota in bytes. 0 = default 20 GB.</summary>
    public long QuotaBytes { get; set; } = 20L * 1024 * 1024 * 1024;
    /// <summary>Minimum free disk space in bytes. 0 = default 10 GB.</summary>
    public long MinFreeBytes { get; set; } = 10L * 1024 * 1024 * 1024;
    /// <summary>Also stop recording when free space falls below MinFreeBytes / (drive size) fraction.</summary>
    public int MinFreePercent { get; set; } = 10;
}

public sealed class PromptConfig
{
    /// <summary>Bubble text when a recording session ends (D06: neutral wording by default).</summary>
    public string EndText { get; set; } = "录制已结束";
    /// <summary>Mini feedback text when manual hotkey toggles recording.</summary>
    public string ManualOnText { get; set; } = "手动录制：开";
    public string ManualOffText { get; set; } = "手动录制：关";
    /// <summary>Bubble display duration in seconds.</summary>
    public int BubbleSeconds { get; set; } = 5;
}

public sealed class SecurityConfig
{
    /// <summary>PBKDF2-SHA256 (600k iterations) hash of the master password, base64. Empty until first run.</summary>
    public string PasswordHash { get; set; } = "";
    public string PasswordSalt { get; set; } = "";
}

public sealed class HotkeyConfig
{
    /// <summary>D16: settings window hotkey.</summary>
    public string Settings { get; set; } = "Ctrl+Alt+Shift+F9";
    /// <summary>D16: manual start/stop toggle.</summary>
    public string Toggle { get; set; } = "Ctrl+Alt+Shift+F10";
}
