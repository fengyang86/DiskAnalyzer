using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Services.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;
using DiskAnalyzer.Services.Mft;

namespace DiskAnalyzer.Services;

/// <summary>一个占用最大的子目录。</summary>
public sealed record DirectoryUsage(string Path, long Size, double Percent);

/// <summary>目录分析结果（结构化，供 CLI / MCP 各自格式化）。</summary>
public sealed record DiskAnalysis(string Path, long TotalBytes, int FileCount, int DirectoryCount,
    IReadOnlyList<DirectoryUsage> TopDirectories, string Engine = "directory");

/// <summary>一条规则的摘要信息。</summary>
public sealed record RuleSummary(string Id, string Name, string Category, string CategoryName, string CategoryIcon, string AppName,
    string Risk, string TrustBadge, string TrustDetail, string Description, string After,
    bool RequiresElevation, string Source, bool IsVerified);

/// <summary>垃圾扫描中的一个文件/目录项。</summary>
public sealed record GarbageItem(string Path, long Size, bool IsDirectory);

/// <summary>一个清理类目的扫描结果。</summary>
public sealed record GarbageEntry(string Id, string Name, string Risk, string TrustBadge,
    long ReclaimableBytes, int ItemCount, IReadOnlyList<GarbageItem> TopItems);

/// <summary>垃圾扫描汇总。</summary>
public sealed record GarbageScanResult(long TotalBytes, IReadOnlyList<GarbageEntry> Entries);

/// <summary>清理执行结果。</summary>
public sealed record CleanExecutionResult(bool Executed, long BytesFreed, int ItemsProcessed, int ItemsFailed,
    IReadOnlyList<string> FailedPaths, IReadOnlyList<string> Errors);

/// <summary>
/// 磁盘能力的单一实现层：CLI 与 MCP 都调用这里，保证两套入口行为一致。
/// 安全约定：清理必须先 Scan 预览，且只有显式确认才执行；删除走回收站优先。
/// </summary>
public static class DiskOperations
{
    /// <summary>分析目录占用。路径不存在时返回 null 并给出错误。</summary>
    public static async Task<(DiskAnalysis? Result, string? Error)> AnalyzeDiskAsync(
        string path, int topDirectories, CancellationToken cancellationToken = default, string? engine = null)
    {
        if (string.IsNullOrWhiteSpace(path) || !System.IO.Directory.Exists(path))
            return (null, Loc.F("路径不存在或不可访问：{0}", path));

        // Fast path: NTFS MFT scan. Auto = drive roots only; "mft" forces it for
        // subdirectories too (the subtree is extracted from the volume MFT).
        // Falls back silently to the parallel directory scanner on failure.
        var preference = engine switch
        {
            "mft" => MftScanPreference.Force,
            "directory" => MftScanPreference.Disabled,
            _ => MftScanPreference.Auto,
        };
        if (MftDiskScanner.ShouldUseMft(path, preference, MftDiskScanner.CanAttempt, out _))
        {
            var (mft, _) = await MftDiskScanner.TryScanAsync(path, null, cancellationToken).ConfigureAwait(false);
            if (mft is not null)
            {
                var mftTop = mft.Root.Children
                    .Where(c => c.IsDirectory && c.Size > 0)
                    .OrderByDescending(c => c.Size)
                    .Take(Math.Clamp(topDirectories, 1, 100))
                    .Select(c => new DirectoryUsage(c.FullPath, c.Size,
                        mft.Root.Size > 0 ? (double)c.Size / mft.Root.Size * 100 : 0))
                    .ToList();
                return (new DiskAnalysis(path, mft.Root.Size, mft.FileCount, mft.DirectoryCount, mftTop, "mft"), null);
            }
        }

        var scanner = new DiskScanner();
        var root = scanner.CreateRoot(path);
        await scanner.ScanAsync(root, cancellationToken);

        // 排出扫描期间挂起的目录节点，并发布累计大小。
        while (scanner.Pending.TryDequeue(out var pending))
            pending.Parent.Children.Add(pending.Child);
        root.PublishFromBackground();
        foreach (var c in root.Children) c.PublishFromBackground();

        var top = root.Children
            .Where(c => c.Size > 0)
            .OrderByDescending(c => c.Size)
            .Take(Math.Clamp(topDirectories, 1, 100))
            .Select(c => new DirectoryUsage(c.FullPath, c.Size,
                root.Size > 0 ? (double)c.Size / root.Size * 100 : 0))
            .ToList();

        var result = new DiskAnalysis(path, root.Size, scanner.FilesSoFar, root.DirectoryCount, top, "directory");
        return (result, null);
    }

    /// <summary>列出清理规则（可按分类过滤）。</summary>
    public static (List<RuleSummary> Rules, List<string> LoadErrors) ListRules(
        string? category = null, string? userRulesDir = null)
    {
        var svc = new DiskCleanerService(userRulesDir);
        var rules = svc.Cleaners.OfType<RuleBasedCleaner>().ToList();

        if (!string.IsNullOrWhiteSpace(category)
            && Enum.TryParse<RuleCategory>(category, ignoreCase: true, out var cat))
            rules = rules.Where(r => r.Rule.Category == cat).ToList();

        var list = rules.OrderBy(r => (int)r.Rule.Category).ThenBy(r => r.Rule.Id)
            .Select(r => new RuleSummary(
            r.Rule.Id,
            r.Name,
            r.Rule.Category.ToString(),
            RuleCategoryInfo.Name(r.Rule.Category),
            RuleCategoryInfo.Icon(r.Rule.Category),
            Loc.T(r.Rule.AppName ?? ""),
            RiskText(r.Rule.Risk),
            VerificationInfo.Badge(r.Rule),
            VerificationInfo.Detail(r.Rule),
            r.Description,
            r.Impact?.After ?? "",
            r.Rule.RequiresElevation,
            r.Source.ToString(),
            VerificationInfo.Evaluate(r.Rule) == VerificationInfo.Trust.Verified))
            .ToList();

        return (list, svc.LoadErrors.ToList());
    }

    /// <summary>扫描垃圾可清理项（不删除）。</summary>
    public static async Task<(GarbageScanResult? Result, string? Error)> ScanGarbageAsync(
        string? ruleIds = null, CancellationToken cancellationToken = default, string? userRulesDir = null)
    {
        var svc = new DiskCleanerService(userRulesDir);
        var targets = SelectCleaners(svc, ruleIds);
        if (targets.Count == 0) return (null, Loc.T("没有匹配的清理规则。"));

        var total = await svc.ScanAsync(targets, cancellationToken);
        var entries = new List<GarbageEntry>();
        foreach (var c in targets.Where(x => x.ReclaimableSize > 0).OrderByDescending(x => x.ReclaimableSize))
        {
            var id = CleanerId(c);
            var trust = c is RuleBasedCleaner rc ? VerificationInfo.Badge(rc.Rule) : "";
            var risk = RiskText(c.Risk);
            var topItems = c.Items.OrderByDescending(i => i.Size).Take(3)
                .Select(i => new GarbageItem(i.Path, i.Size, i.IsDirectory)).ToList();
            entries.Add(new GarbageEntry(id, c.Name, risk, trust, c.ReclaimableSize, c.Items.Count, topItems));
        }
        return (new GarbageScanResult(total, entries), null);
    }

    /// <summary>
    /// 清理垃圾。未确认时只扫描并返回可释放量（不删除）；确认后执行删除
    /// （回收站优先；Caution/Dangerous 回收失败时跳过而非永久删除）。
    /// </summary>
    public static async Task<(CleanExecutionResult? Result, GarbageScanResult? Preview, string? Error)> CleanGarbageAsync(
        string? ruleIds, bool confirm, CancellationToken cancellationToken = default, string? userRulesDir = null)
    {
        var svc = new DiskCleanerService(userRulesDir);
        var targets = SelectCleaners(svc, ruleIds);
        if (targets.Count == 0) return (null, null, Loc.T("没有匹配的清理规则。"));

        await svc.ScanAsync(targets, cancellationToken);

        if (!confirm)
        {
            var entries = targets.Where(t => t.ReclaimableSize > 0).OrderByDescending(t => t.ReclaimableSize)
                .Select(t => new GarbageEntry(CleanerId(t), t.Name, RiskText(t.Risk),
                    t is RuleBasedCleaner rc ? VerificationInfo.Badge(rc.Rule) : "",
                    t.ReclaimableSize, t.Items.Count,
                    t.Items.OrderByDescending(i => i.Size).Take(3)
                        .Select(i => new GarbageItem(i.Path, i.Size, i.IsDirectory)).ToList()))
                .ToList();
            var preview = new GarbageScanResult(targets.Sum(t => t.ReclaimableSize), entries);
            return (null, preview, null);
        }

        var result = await svc.CleanAsync(targets, null, cancellationToken);
        return (new CleanExecutionResult(true, result.BytesFreed, result.ItemsProcessed, result.ItemsFailed,
            result.FailedPaths, result.Errors), null, null);
    }

    /// <summary>清理器标识：规则清理器用规则 Id，特殊清理器用显示名。</summary>
    public static string CleanerId(ICleaner cleaner)
        => cleaner is RuleBasedCleaner rc ? rc.Rule.Id : cleaner.Name;

    public static string RiskText(DiskAnalyzer.Models.Cleaning.RiskLevel risk) => risk switch
    {
        DiskAnalyzer.Models.Cleaning.RiskLevel.Safe => Loc.T("安全"),
        DiskAnalyzer.Models.Cleaning.RiskLevel.Caution => Loc.T("注意"),
        _ => Loc.T("危险"),
    };

    private static List<ICleaner> SelectCleaners(DiskCleanerService svc, string? ruleIds)
    {
        if (string.IsNullOrWhiteSpace(ruleIds)) return svc.Cleaners.ToList();

        var ids = ruleIds.Split(",", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        return svc.Cleaners.Where(c => ids.Contains(CleanerId(c))).ToList();
    }
}
