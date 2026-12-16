using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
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

        // Option A: delete the root directory itself entirely.
        if (DeleteRootItself)
        {
            var size = FastTreeWalk.SumFileBytes(root, token);
            if (size > 0)
            {
                _items.Add(new CleanItem { Path = root, Size = size, IsDirectory = true });
                total += size;
            }
            return total;
        }

        // Option B: scan contents, matching individual files.
        // 单次 FileSystemEnumerable 递归遍历（不物化 FileInfo/DirectoryInfo）：
        // 跳过不可访问目录与重解析点（junction/符号链接），避免 Access Denied 中断扫描与循环；
        // 空目录判定在遍历结束后自底向上统一完成。
        var items = _items;
        var dirs = new List<FastTreeWalk.DirEntry>();
        var dirIndex = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        HashSet<string>? pendingParents = null;
        try
        {
            var enumerable = new FileSystemEnumerable<byte>(root, (ref FileSystemEntry entry) =>
            {
                if (entry.IsDirectory)
                {
                    FastTreeWalk.AddDirectory(dirs, dirIndex, ref entry);
                    return 0;
                }

                var length = entry.Length;
                if (length > 0)
                    FastTreeWalk.MarkParentHasBytes(dirs, dirIndex, entry.Directory, ref pendingParents);

                var fullPath = entry.ToFullPath();
                if (MatchesFile(fullPath))
                {
                    items.Add(new CleanItem { Path = fullPath, Size = length, IsDirectory = false });
                    total += length;
                }
                return 0;
            }, FastTreeWalk.Options);

            foreach (var _ in enumerable)
                token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (FastTreeWalk.IsBenign(ex)) { }

        // Only empty directories (no non-zero-byte file in the subtree) are themselves cleanable.
        // Files inside non-empty dirs are already counted individually above, so don't add the
        // dir's size here (would double-count).
        FastTreeWalk.EmitEmptyDirectories(dirs, dirIndex, pendingParents, items, token);
        return total;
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
