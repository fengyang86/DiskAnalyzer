using System.Collections.Generic;

namespace DiskAnalyzer.Models.Cleaning;

public enum RiskLevel
{
    /// <summary>Safe to delete: temp files, caches that auto-rebuild. Recyclable.</summary>
    Safe,

    /// <summary>May lose session data or recent activity: browser cache, recycle bin.</summary>
    Caution,

    /// <summary>User must explicitly opt in: log files, large manual selections.</summary>
    Dangerous,
}

/// <summary>A single file or directory targeted by a cleaner.</summary>
public sealed class CleanItem
{
    public required string Path { get; init; }
    public required long Size { get; init; }
    public bool IsDirectory { get; init; }
    public string? Reason { get; init; }   // why it matched, shown in detail pane
}

/// <summary>Outcome of running one cleaner's CleanAsync.</summary>
public sealed record CleanResult(
    long BytesFreed,
    int ItemsProcessed,
    int ItemsFailed,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> FailedPaths);
