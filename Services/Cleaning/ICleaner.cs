using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;

namespace DiskAnalyzer.Services.Cleaning;

/// <summary>
/// One category of disk waste. ScanAsync only measures what could be freed
/// (no deletion); CleanAsync performs the actual deletion. This two-phase
/// contract lets the UI preview before the user commits.
/// </summary>
public interface ICleaner
{
    /// <summary>Display name, e.g. "用户临时文件".</summary>
    string Name { get; }

    /// <summary>One-line description of what this cleaner targets.</summary>
    string Description { get; }

    /// <summary>Risk tier - drives the default check state and color.</summary>
    RiskLevel Risk { get; }

    /// <summary>True when this cleaner needs administrator rights to be fully effective.</summary>
    bool RequiresElevation { get; }

    /// <summary>结构化影响说明（清理前确认页展示；无元数据时返回 null）。</summary>
    ImpactInfo? Impact { get; }

    /// <summary>
    /// Enumerate the files/directories this cleaner would remove, accumulating
    /// their sizes. Does NOT delete anything. Returns the total reclaimable bytes.
    /// </summary>
    Task<long> ScanAsync(CancellationToken token);

    /// <summary>Delete the items found during the last ScanAsync.</summary>
    Task<CleanResult> CleanAsync(IProgress<int>? progress, CancellationToken token);

    /// <summary>The items found by the last ScanAsync (empty before first scan).</summary>
    IReadOnlyList<CleanItem> Items { get; }

    /// <summary>Total reclaimable bytes from the last ScanAsync. Used for the
    /// per-row size display; cleaners that don't enumerate individual items
    /// (e.g. the Recycle Bin) still report an accurate total here.</summary>
    long ReclaimableSize { get; }
}
