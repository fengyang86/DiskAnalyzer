using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Models.Cleaning;

namespace DiskAnalyzer.Services.Cleaning.Rules;

/// <summary>
/// 规则驱动清理器：一条 CleanRule 对应一个 ICleaner 实例。
/// 复用 CleanerBase 的 Items / ReclaimableSize / CleanAsync（删除）骨架；
/// 扫描逻辑按规则语义自行实现（CollectRoots 级别的目标定位 + Filter 匹配）。
/// </summary>
public sealed class RuleBasedCleaner : CleanerBase
{
    /// <summary>一级子目录数达到该值时按分区并行扫描（避免为小目录启动并行调度）。</summary>
    private const int ParallelPartitionThreshold = 4;

    /// <summary>单个目录树扫描内的分区并发度（与 DiskCleanerService 的清理器并发度相互独立）。</summary>
    private const int PartitionConcurrency = 4;

    private readonly CleanRule _rule;

    public RuleBasedCleaner(CleanRule rule, RuleSource source = RuleSource.BuiltIn)
    {
        _rule = rule;
        Source = source;
    }

    public CleanRule Rule => _rule;

    /// <summary>规则来源（内置/用户/远程），用于 UI 徽标与信任分级。</summary>
    public RuleSource Source { get; }

    /// <summary>
    /// 展示用的影响说明：按当前语言翻译 After / Warnings，其余标记原样保留。
    /// 规则原始元数据仍通过 <see cref="Rule"/> 访问。
    /// </summary>
    public override ImpactInfo? Impact
    {
        get
        {
            var impact = _rule.Impact;
            if (impact is null) return null;
            return new ImpactInfo
            {
                After = Loc.T(impact.After),
                Warnings = impact.Warnings is null
                    ? new List<string>()
                    : impact.Warnings.Select(w => Loc.T(w)).ToList(),
                Irreversible = impact.Irreversible,
                AffectsRunningApps = impact.AffectsRunningApps,
            };
        }
    }

    public override string Name => Loc.T(_rule.Name);
    public override string Description => Loc.T(_rule.Description);
    public override RiskLevel Risk => _rule.Risk;
    public override bool RequiresElevation => _rule.RequiresElevation;
    protected override bool AllowPermanentFallback => _rule.EffectiveAllowPermanentFallback;

    // ScanAsync is fully overridden below; CollectRoots is never invoked by it.
    protected override IEnumerable<string> CollectRoots() => Enumerable.Empty<string>();

    public override Task<long> ScanAsync(CancellationToken token)
    {
        _items.Clear();
        long total = 0;
        foreach (var loc in _rule.Locations)
        {
            token.ThrowIfCancellationRequested();
            var root = Environment.ExpandEnvironmentVariables(loc.Root);
            if (string.IsNullOrEmpty(root) || !Directory.Exists(root)) continue;

            foreach (var dir in ResolveTargets(root, loc.Match))
            {
                token.ThrowIfCancellationRequested();
                if (!Directory.Exists(dir)) continue;

                try
                {
                    if (loc.DeleteRootItself)
                    {
                        var size = FastTreeWalk.SumFileBytes(dir, token);
                        // The matched directory itself is the target whenever it exists,
                        // even if it only contains empty dirs / zero-byte files.
                        _items.Add(new CleanItem { Path = dir, Size = size, IsDirectory = true });
                        total += size;
                    }
                    else
                    {
                        total += ScanContent(dir, loc.Filter, token);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException)
                {
                    // 单个目标目录异常不应中断其它位置/规则的扫描。
                }
            }
        }
        _reclaimableSize = total;
        return Task.FromResult(total);
    }

    /// <summary>定位目标目录：空串/"." 表示 Root 自身，否则用受限 glob 枚举。</summary>
    private static IEnumerable<string> ResolveTargets(string root, string match)
    {
        var m = match.Trim();
        if (m.Length == 0 || m is "." or "/" or "\\") { yield return root; yield break; }
        List<string> dirs;
        try { dirs = GlobMatcher.EnumerateDirectories(root, m).ToList(); }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { yield break; }
        foreach (var d in dirs) yield return d;
    }

    /// <summary>
    /// 扫描目录内容：收集匹配 Filter 的文件 + 空目录（保持 CleanerBase 既有语义）。
    /// Filter.OnlyEmptyDirectories=true 时只收集空目录。
    /// <para>
    /// 性能策略（2026 优化）：
    ///  1) 全部基于 <see cref="FileSystemEnumerable{TResult}"/>，不物化 FileInfo/DirectoryInfo；
    ///  2) 先只枚举目标目录的当前层（直接文件 + 一级子目录），再把每个一级子目录当作独立分区
    ///     递归扫描（<see cref="FastTreeWalk.Options"/>：跳过不可访问目录与重解析点，保留隐藏/系统文件）；
    ///  3) 一级子目录足够多时用有界并行（4 路）扫描各分区——%LOCALAPPDATA% 这类 170 个顶级目录、
    ///     31 万条目的重规则因此从"单线程 4 秒级"降到"并行 2 秒级"；
    ///  4) 空目录判定在每个分区内一次遍历完成（子树中是否存在非零字节文件），语义与旧
    ///     <c>GetDirSize(dir) == 0</c> 完全一致（只含 0 字节文件/空子目录的目录也算空目录）。
    /// </para>
    /// </summary>
    private long ScanContent(string dir, Filter? filter, CancellationToken token)
    {
        var ctx = new ScanFilterContext(filter);
        // 带文件筛选条件的规则只清理命中文件：不再顺带收集空目录/只含 0 字节文件的目录。
        // 否则例如“清理 7 天前 .log”（根=%LOCALAPPDATA%）会把全树所有空目录乃至只剩空目录的
        // 应用目录都加入清理列表，而确认页的 Top-N 预览根本看不到这些 0 字节项。
        // 无筛选规则与 OnlyEmptyDirectories 规则仍沿用原有“空目录也可清理”的语义。
        var collectEmptyDirs = ctx.CollectEmptyDirectories;
        var merged = new List<CleanItem>();
        long total = 0;

        // ── 1) 当前层：直接文件 + 一级子目录（分区根） ─────────────────────────
        var partitions = new List<string>();
        try
        {
            var top = new FileSystemEnumerable<byte>(dir, (ref FileSystemEntry entry) =>
            {
                if (entry.IsDirectory)
                {
                    partitions.Add(entry.ToFullPath());
                    return 0;
                }

                var length = entry.Length;
                if (ctx.OnlyEmptyDirectories) return 0;
                if (ctx.HasFilter && !ctx.Matches(entry.FileName, length, entry.LastWriteTimeUtc)) return 0;

                merged.Add(new CleanItem { Path = entry.ToFullPath(), Size = length, IsDirectory = false });
                total += length;
                return 0;
            }, FastTreeWalk.OneLevelOptions);

            foreach (var _ in top)
                token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (FastTreeWalk.IsBenign(ex))
        {
            // 目标根目录本身的枚举异常：保留已处理部分，继续收尾。
        }

        // ── 2) 每个一级子目录作为独立分区递归扫描 ─────────────────────────────
        if (partitions.Count > 0)
        {
            var results = new (long Total, List<CleanItem> Items)[partitions.Count];

            if (partitions.Count >= ParallelPartitionThreshold)
            {
                var options = new ParallelOptions
                {
                    MaxDegreeOfParallelism = Math.Min(PartitionConcurrency, partitions.Count),
                    CancellationToken = token,
                };
                try
                {
                    Parallel.For(0, partitions.Count, options, i =>
                    {
                        results[i] = ScanPartition(partitions[i], ctx, collectEmptyDirs, token);
                    });
                }
                catch (OperationCanceledException) { throw; }
                catch (AggregateException agg) when (agg.InnerExceptions.All(e => e is OperationCanceledException))
                {
                    throw new OperationCanceledException("扫描已取消。", token);
                }
            }
            else
            {
                for (var i = 0; i < partitions.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    results[i] = ScanPartition(partitions[i], ctx, collectEmptyDirs, token);
                }
            }

            // 按分区顺序合并，保持结果顺序稳定（单线程）。
            foreach (var (partTotal, partItems) in results)
            {
                total += partTotal;
                merged.AddRange(partItems);
            }
        }

        _items.AddRange(merged);
        return total;
    }

    /// <summary>
    /// 扫描一个分区（一级子目录）的整棵子树：
    /// 收集匹配 Filter 的文件、嵌套空目录，以及分区根自身（子树无任何非零字节文件时作为空目录）。
    /// 分区之间互不共享状态，可安全并行；单个分区的异常不会影响其它分区。
    /// </summary>
    private static (long Total, List<CleanItem> Items) ScanPartition(string partitionRoot, ScanFilterContext ctx, bool collectEmptyDirs, CancellationToken token)
    {
        var items = new List<CleanItem>();
        var dirs = new List<FastTreeWalk.DirEntry>();
        var dirIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? pendingParents = null;
        long total = 0;
        var anyBytes = false;

        var enumerationComplete = true;
        try
        {
            var enumerable = new FileSystemEnumerable<byte>(partitionRoot, (ref FileSystemEntry entry) =>
            {
                if (entry.IsDirectory)
                {
                    FastTreeWalk.AddDirectory(dirs, dirIndex, ref entry);
                    return 0;
                }

                var length = entry.Length;
                // 空目录判定与筛选条件无关：任何非零字节文件都会让祖先目录（及分区根）不再是空目录。
                if (length > 0)
                {
                    anyBytes = true;
                    FastTreeWalk.MarkParentHasBytes(dirs, dirIndex, entry.Directory, ref pendingParents);
                }

                if (ctx.OnlyEmptyDirectories) return 0;
                if (ctx.HasFilter && !ctx.Matches(entry.FileName, length, entry.LastWriteTimeUtc)) return 0;

                items.Add(new CleanItem { Path = entry.ToFullPath(), Size = length, IsDirectory = false });
                total += length;
                return 0;
            // 需要判定空目录时必须使用不忽略不可访问目录的选项：否则权限受限的子树会被
            // 当成“不存在”，可能把仍有内容的目录误判为空目录而删除。
            }, collectEmptyDirs ? FastTreeWalk.StrictOptions : FastTreeWalk.Options);

            foreach (var _ in enumerable)
                token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (FastTreeWalk.IsBenign(ex))
        {
            // 枚举层面的异常（极端 IO/权限情况）：保留已收集到的匹配文件，但本次枚举
            // 不完整 → 绝不据此判定空目录（宁可不删空目录，也不能误删非空目录）。
            enumerationComplete = false;
        }

        if (collectEmptyDirs && enumerationComplete)
        {
            // 嵌套空目录（自底向上判定）。
            FastTreeWalk.EmitEmptyDirectories(dirs, dirIndex, pendingParents, items, token);

            // 分区根自身：语义等价于旧实现中"一级子目录 entry 的 GetDirSize(d) == 0 → 空目录条目"。
            if (!anyBytes)
                items.Add(new CleanItem { Path = partitionRoot, Size = 0, IsDirectory = true });
        }

        return (total, items);
    }

    /// <summary>
    /// 预计算的 Filter 判定上下文（一次扫描内不变、可跨分区线程共享）：
    ///   NamePrefixes（前缀）→ NamePatterns（文件名 glob）→ Extensions（最后一个 '.' 之后，大小写不敏感）
    ///   → MinAgeDays（严格早于阈值）→ MinSizeBytes（不小于阈值）。
    /// 除 NamePatterns 需要文件名 string 外，全部用 span 判定，零分配。
    /// </summary>
    private sealed class ScanFilterContext
    {
        public readonly bool OnlyEmptyDirectories;
        public readonly bool HasFilter;
        /// <summary>空目录是否属于可清理项：无文件筛选，或规则明确只清空目录。</summary>
        public readonly bool CollectEmptyDirectories;

        private readonly string[]? _prefixes;
        private readonly string[]? _patterns;
        private readonly string[]? _extensions;
        private readonly int _minAgeDays;
        private readonly DateTimeOffset _cutoffUtc;
        private readonly long _minSizeBytes;

        public ScanFilterContext(Filter? filter)
        {
            OnlyEmptyDirectories = filter?.OnlyEmptyDirectories == true;
            _prefixes = filter?.NamePrefixes is { Length: > 0 } p ? p : null;
            _patterns = filter?.NamePatterns is { Length: > 0 } pt ? pt : null;
            _extensions = filter?.Extensions is { Length: > 0 } e ? e : null;
            _minAgeDays = filter?.MinAgeDays ?? 0;
            // 旧实现：f.LastWriteTime >= DateTime.Now.AddDays(-days) 则跳过 → 用 UTC 阈值等价比较。
            _cutoffUtc = _minAgeDays > 0 ? DateTimeOffset.UtcNow.AddDays(-_minAgeDays) : default;
            _minSizeBytes = filter?.MinSizeBytes is long min && min > 0 ? min : 0;
            HasFilter = _prefixes is not null || _patterns is not null || _extensions is not null
                || _minAgeDays > 0 || _minSizeBytes > 0;
            CollectEmptyDirectories = OnlyEmptyDirectories || !HasFilter;
        }

        public bool Matches(ReadOnlySpan<char> fileName, long length, DateTimeOffset lastWriteTimeUtc)
        {
            if (_prefixes is not null)
            {
                var ok = false;
                foreach (var prefix in _prefixes)
                {
                    if (fileName.StartsWith(prefix.AsSpan(), StringComparison.OrdinalIgnoreCase)) { ok = true; break; }
                }
                if (!ok) return false;
            }

            if (_patterns is not null)
            {
                var name = fileName.ToString();
                var ok = false;
                foreach (var pattern in _patterns)
                {
                    if (GlobMatcher.IsMatch(pattern, name)) { ok = true; break; }
                }
                if (!ok) return false;
            }

            if (_extensions is not null)
            {
                // 与 Path.GetExtension 等价：最后一个 '.' 之后的部分（末尾是 '.' 时为空）；没有 '.' 时为空。
                ReadOnlySpan<char> ext = default;
                var dot = fileName.LastIndexOf('.');
                if (dot >= 0 && dot != fileName.Length - 1) ext = fileName.Slice(dot);
                var ok = false;
                foreach (var candidate in _extensions)
                {
                    if (ext.Equals(candidate.AsSpan(), StringComparison.OrdinalIgnoreCase)) { ok = true; break; }
                }
                if (!ok) return false;
            }

            if (_minAgeDays > 0 && lastWriteTimeUtc >= _cutoffUtc) return false;
            if (_minSizeBytes > 0 && length < _minSizeBytes) return false;
            return true;
        }
    }
}
