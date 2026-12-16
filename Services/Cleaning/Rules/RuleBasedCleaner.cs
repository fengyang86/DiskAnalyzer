using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;

namespace DiskAnalyzer.Services.Cleaning.Rules;

/// <summary>
/// 规则驱动清理器：一条 CleanRule 对应一个 ICleaner 实例。
/// 复用 CleanerBase 的 Items / ReclaimableSize / CleanAsync（删除）骨架；
/// 扫描逻辑按规则语义自行实现（CollectRoots 级别的目标定位 + Filter 匹配）。
/// </summary>
public sealed class RuleBasedCleaner : CleanerBase
{
    private readonly CleanRule _rule;

    public RuleBasedCleaner(CleanRule rule, RuleSource source = RuleSource.BuiltIn)
    {
        _rule = rule;
        Source = source;
    }

    public CleanRule Rule => _rule;

    /// <summary>规则来源（内置/用户/远程），用于 UI 徽标与信任分级。</summary>
    public RuleSource Source { get; }
    public override ImpactInfo? Impact => _rule.Impact;

    public override string Name => _rule.Name;
    public override string Description => _rule.Description;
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
                        var size = GetDirSize(new DirectoryInfo(dir));
                        if (size > 0)
                        {
                            _items.Add(new CleanItem { Path = dir, Size = size, IsDirectory = true });
                            total += size;
                        }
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
    /// 使用安全枚举跳过不可访问目录与 junction/符号链接（避免 Access Denied 中断扫描与循环）。
    /// </summary>
    private long ScanContent(string dir, Filter? filter, CancellationToken token)
    {
        long total = 0;
        foreach (var entry in SafeEnumeration.EnumerateFileSystemInfos(new DirectoryInfo(dir)))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (filter?.OnlyEmptyDirectories == true)
                {
                    if (entry is DirectoryInfo d && !HasAnyBytes(d))
                        _items.Add(new CleanItem { Path = d.FullName, Size = 0, IsDirectory = true });
                    continue;
                }

                if (entry is FileInfo f && MatchesFilter(filter, f))
                {
                    _items.Add(new CleanItem { Path = f.FullName, Size = f.Length, IsDirectory = false });
                    total += f.Length;
                }
                else if (entry is DirectoryInfo d)
                {
                    // 仅空目录本身可清理；非空目录内文件已单独计数，避免重复。
                    // 只需判断子树是否含非零字节文件（短路，避免对每个目录重复全量递归求和）。
                    if (!HasAnyBytes(d))
                        _items.Add(new CleanItem { Path = d.FullName, Size = 0, IsDirectory = true });
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return total;
    }

    private static bool MatchesFilter(Filter? filter, FileInfo f)
    {
        if (filter is null) return true;
        var name = f.Name;

        if (filter.NamePrefixes is { Length: > 0 } prefixes
            && !prefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (filter.NamePatterns is { Length: > 0 } patterns
            && !patterns.Any(p => GlobMatcher.IsMatch(p, name)))
            return false;

        if (filter.Extensions is { Length: > 0 } exts
            && !exts.Any(e => string.Equals(e, f.Extension, StringComparison.OrdinalIgnoreCase)))
            return false;

        if (filter.MinAgeDays > 0)
        {
            try
            {
                if (f.LastWriteTime >= DateTime.Now.AddDays(-filter.MinAgeDays)) return false;
            }
            catch { return false; }
        }

        if (filter.MinSizeBytes is long min && min > 0 && f.Length < min) return false;

        return true;
    }

    private static long GetDirSize(DirectoryInfo d)
    {
        long size = 0;
        try
        {
            foreach (var f in SafeEnumeration.EnumerateFiles(d))
            {
                try { size += f.Length; } catch { }
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        return size;
    }

    /// <summary>
    /// 目录子树中是否存在非零字节文件（用于"空目录"判定）。
    /// 语义等价于 GetDirSize(d) == 0，但找到第一个非零文件即短路返回；
    /// 对 %LOCALAPPDATA% 这类大目录的一次性扫描非常关键。
    /// </summary>
    private static bool HasAnyBytes(DirectoryInfo d)
    {
        try
        {
            foreach (var f in SafeEnumeration.EnumerateFiles(d))
            {
                try { if (f.Length > 0) return true; }
                catch { }
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        return false;
    }
}
