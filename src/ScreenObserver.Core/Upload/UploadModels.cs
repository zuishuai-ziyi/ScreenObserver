namespace ScreenObserver.Core.Upload;

/// <summary>Upload scheduling mode (PLN-001 2.4).</summary>
public enum UploadMode
{
    /// <summary>Enqueue + start uploading as soon as a segment is finalized.</summary>
    Immediate,
    /// <summary>Upload after the recording session ends.</summary>
    AfterSession,
    /// <summary>Only upload when the user triggers a sweep from the settings UI.</summary>
    Manual,
    /// <summary>Never upload; keep everything local.</summary>
    Off,
}

public static class UploadModeParser
{
    public static UploadMode Parse(string? text) => text?.Trim().ToLowerInvariant() switch
    {
        "immediate" => UploadMode.Immediate,
        "aftersession" or "after_session" => UploadMode.AfterSession,
        "manual" => UploadMode.Manual,
        "off" => UploadMode.Off,
        _ => UploadMode.Immediate,
    };

    public static string ToString(UploadMode mode) => mode switch
    {
        UploadMode.Immediate => "immediate",
        UploadMode.AfterSession => "afterSession",
        UploadMode.Manual => "manual",
        UploadMode.Off => "off",
        _ => "immediate",
    };
}

/// <summary>Task state machine stored in the queue database.</summary>
public enum UploadState
{
    Pending,
    Uploading,
    Done,
    Skipped,
    Failed,
    Aborted,
}

/// <summary>A queued upload task; the SQLite row is the source of truth.</summary>
public sealed record UploadTask(
    long Id,
    string RelativePath,
    string AbsolutePath,
    long Bytes,
    UploadState State,
    int Attempts,
    string? LastError,
    DateTime? QueuedAt,
    DateTime? UploadedAt,
    string? FileSha256)
{
    public override string ToString() => $"{RelativePath} ({State})";
}
