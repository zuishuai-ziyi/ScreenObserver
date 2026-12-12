namespace ScreenObserver.Core.Scheduling;

/// <summary>The evaluated plan for "what should be recording right now" (PLN-001 §3.2).</summary>
public sealed class ActivePlan
{
    public static readonly ActivePlan Inactive = new(false, Array.Empty<string>(), null, null, null);

    public bool ShouldRecord { get; }
    /// <summary>Monitor keys: "primary" resolved plus device paths; union of active rules.</summary>
    public IReadOnlyList<string> Monitors { get; }
    public bool? SystemAudio { get; }
    public bool? MicAudio { get; }
    /// <summary>Which rule won (for diagnostics), or "manual".</summary>
    public string? Source { get; }

    public ActivePlan(bool shouldRecord, IReadOnlyList<string> monitors, bool? systemAudio, bool? micAudio, string? source)
    {
        ShouldRecord = shouldRecord;
        Monitors = monitors;
        SystemAudio = systemAudio;
        MicAudio = micAudio;
        Source = source;
    }
}
