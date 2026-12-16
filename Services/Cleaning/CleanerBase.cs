using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;

namespace DiskAnalyzer.Services.Cleaning;

/// <summary>
/// Base class: the cleaner declares which roots to scan and which files match;
/// this class handles enumeration, size accounting, and deletion (to Recycle
/// Bin when possible). Subclasses override <see cref="CollectRoots"/> and
/// <see cref="Matches"/>.
/// </summary>
public abstract class CleanerBase : ICleaner
{
    public abstract string Name { get; }
    public abstract string Description { get; }
    public abstract RiskLevel Risk { get; }
    public virtual bool RequiresElevation => false;

    /// <summary>默认无影响元数据；子类（规则清理器/特殊清理器）按需提供。</summary>
    public virtual ImpactInfo? Impact => null;

    protected readonly List<CleanItem> _items = new();
    public IReadOnlyList<CleanItem> Items => _items;

    // Set by ScanAsync; cleared by CleanAsync. Lets the UI show a per-row
    // reclaimable size even for cleaners that don't enumerate individual items.
    protected long _reclaimableSize;
    public long ReclaimableSize => _reclaimableSize;

    /// <summary>
    /// When false, items that can't be sent to the Recycle Bin are skipped
    /// rather than permanently deleted. Dangerous-tier cleaners override this
    /// to avoid irreversible deletion if recycling fails.
    /// <para>
    /// The fallback here is explicit: <see cref="FileDeleter.TryDelete"/> in recycle
    /// mode never deletes permanently by itself; a second, permanent-mode call is
    /// made only when this property is true. So <c>false</c> is honored strictly.
    /// </para>
    /// </summary>
    protected virtual bool AllowPermanentFallback => true;

    /// <summary>Return the directories whose contents (or self) are targets.</summary>
    protected abstract IEnumerable<string> CollectRoots();

    /// <summary>True if a file should be cleaned (e.g. by extension or age).</summary>
    protected virtual bool MatchesFile(string fullPath) => true;

    /// <summary>When true, the root directory itself is deleted (not just contents).</summary>
    protected virtual bool DeleteRootItself => false;

    public virtual Task<long> ScanAsync(CancellationToken token)
    {
        _items.Clear();
        long total = 0;
        foreach (var root in CollectRoots())
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            total += ScanRoot(root, token);
        }
        _reclaimableSize = total;
        return Task.FromResult(total);
    }

    private long ScanRoot(string root, CancellationToken token)
    {
        long total = 0;
        var info = new DirectoryInfo(root);

        // Option A: delete the root directory itself entirely.
        if (DeleteRootItself)
        {
            var size = TryGetSize(info);
            if (size > 0)
            {
                _items.Add(new CleanItem { Path = root, Size = size, IsDirectory = true });
                total += size;
            }
            return total;
        }

        // Option B: scan contents, matching individual files.
        // 使用安全枚举：跳过不可访问目录与重解析点（junction/符号链接），
        // 单个目录的访问异常/枚举中断不会让整次扫描失败（也避免 junction 循环）。
        foreach (var entry in SafeEnumeration.EnumerateFileSystemInfos(info))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (entry is FileInfo f && MatchesFile(f.FullName))
                {
                    var len = f.Length;
                    _items.Add(new CleanItem { Path = f.FullName, Size = len, IsDirectory = false });
                    total += len;
                }
                else if (entry is DirectoryInfo d)
                {
                    // Only empty directories are themselves cleanable. Files
                    // inside non-empty dirs are already counted individually
                    // above, so don't add the dir's size here (would double-count).
                    var size = TryGetSize(d);
                    if (size == 0)
                        _items.Add(new CleanItem { Path = d.FullName, Size = 0, IsDirectory = true });
                }
            }
            catch (UnauthorizedAccessException) { }
            catch (IOException) { }
        }
        return total;
    }

    private static long TryGetSize(DirectoryInfo d)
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

    public Task<CleanResult> CleanAsync(IProgress<int>? progress, CancellationToken token)
    {
        long freed = 0;
        int processed = 0, failed = 0;
        var errors = new List<string>();
        var failedPaths = new List<string>();

        foreach (var item in _items)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // 优先回收站（可撤销）；回收失败时，仅 AllowPermanentFallback=true
                // 的清理器（默认 Safe 级）才显式尝试永久删除，其余跳过并记失败，
                // 避免对 Caution/Dangerous 级做不可逆删除。
                // 注意：下面的回收站调用本身绝不会永久删除（回收失败直接返回 false），
                // 永久删除只发生在显式的 sendToRecycleBin: false 调用中。
                var deleted = FileDeleter.TryDelete(item.Path, item.IsDirectory, sendToRecycleBin: true);
                if (!deleted && AllowPermanentFallback)
                    deleted = FileDeleter.TryDelete(item.Path, item.IsDirectory, sendToRecycleBin: false);
                if (deleted)
                {
                    freed += item.Size;
                    processed++;
                }
                else
                {
                    failed++;
                    failedPaths.Add(item.Path);
                    errors.Add($"跳过(锁定或不存在): {item.Path}");
                }
            }
            catch (System.Exception ex)
            {
                failed++;
                failedPaths.Add(item.Path);
                errors.Add($"{item.Path}: {ex.Message}");
            }
            // processed and failed are each incremented once above; report the
            // running total without re-incrementing.
            progress?.Report(processed + failed);
        }

        _items.Clear();
        return Task.FromResult(new CleanResult(freed, processed, failed, errors, failedPaths));
    }
}

/// <summary>
/// 安全的递归枚举：跳过不可访问目录与重解析点（junction / 符号链接），
/// 并把枚举过程中的 Access/IO 异常视为"该分支结束"，绝不向外抛出。
/// 清理规则经常以 %LOCALAPPDATA% 等大目录为根，其中存在 Application Data
/// 之类的 junction 循环与受保护目录；旧的 SearchOption.AllDirectories 在
/// foreach 迭代阶段抛异常会让整条扫描管线中断。
/// </summary>
internal static class SafeEnumeration
{
    private static EnumerationOptions CreateOptions() => new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        // 跳过 junction / 符号链接（防止循环与重复计数）；隐藏/系统文件仍需包含
        // （缓存与日志常带 Hidden/System 属性），因此 AttributesToSkip 只设 ReparsePoint。
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    private static bool IsBenign(Exception ex)
        => ex is UnauthorizedAccessException or IOException or System.Security.SecurityException;

    /// <summary>递归枚举目录下的文件与子目录（跳过重解析点；不可访问的分支被跳过）。</summary>
    public static IEnumerable<FileSystemInfo> EnumerateFileSystemInfos(DirectoryInfo root)
    {
        IEnumerator<FileSystemInfo>? enumerator = null;
        try
        {
            enumerator = root.EnumerateFileSystemInfos("*", CreateOptions()).GetEnumerator();
        }
        catch (Exception ex) when (IsBenign(ex)) { yield break; }

        using (enumerator)
        {
            while (true)
            {
                bool moved;
                try { moved = enumerator.MoveNext(); }
                catch (Exception ex) when (IsBenign(ex)) { yield break; }
                if (!moved) yield break;
                yield return enumerator.Current;
            }
        }
    }

    /// <summary>递归枚举目录下的文件（跳过重解析点；不可访问的分支被跳过）。</summary>
    public static IEnumerable<FileInfo> EnumerateFiles(DirectoryInfo root)
    {
        IEnumerator<FileInfo>? enumerator = null;
        try
        {
            enumerator = root.EnumerateFiles("*", CreateOptions()).GetEnumerator();
        }
        catch (Exception ex) when (IsBenign(ex)) { yield break; }

        using (enumerator)
        {
            while (true)
            {
                bool moved;
                try { moved = enumerator.MoveNext(); }
                catch (Exception ex) when (IsBenign(ex)) { yield break; }
                if (!moved) yield break;
                yield return enumerator.Current;
            }
        }
    }
}
