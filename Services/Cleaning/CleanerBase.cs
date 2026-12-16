using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Localization;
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
            // The root itself is the cleanup target whenever it exists — even if it
            // contains only empty directories / zero-byte files (size == 0).
            _items.Add(new CleanItem { Path = root, Size = size, IsDirectory = true });
            total += size;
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
        // 判定空目录时不能忽略不可访问目录：否则“没权限看到内容”的子树会被当作
        // 不存在，进而把仍有数据的目录判为空目录。枚举异常时跳过空目录判定（仍保留
        // 已收集到的匹配文件），只做安全的清理。
        var enumerationComplete = true;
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
            }, FastTreeWalk.StrictOptions);

            foreach (var _ in enumerable)
                token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (FastTreeWalk.IsBenign(ex)) { enumerationComplete = false; }

        // Only empty directories (no non-zero-byte file in the subtree) are themselves cleanable.
        // Files inside non-empty dirs are already counted individually above, so don't add the
        // dir's size here (would double-count).
        if (enumerationComplete)
            FastTreeWalk.EmitEmptyDirectories(dirs, dirIndex, pendingParents, items, token);
        return total;
    }

    public Task<CleanResult> CleanAsync(IProgress<int>? progress, CancellationToken token)
    {
        long freed = 0;
        int processed = 0, failed = 0;
        var errors = new List<string>();
        var failedPaths = new List<string>();

        try
        {
            foreach (var item in _items)
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    // 回收站优先（可撤销）。清理器不再自行调用永久删除：
                    //  - 若项目无法进入回收站（过大/回收站已关闭/无回收站），
                    //    FileDeleter 的 FOF_WANTNUKEWARNING 会让 Windows 弹窗确认，
                    //    用户明确同意后才会永久删除，取消则返回 false 并跳过；
                    //  - 其余失败（占用/权限）跳过并写入报告，绝不在用户不知情时永久删除。
                    //  - 扫描后已消失的项目不算“已释放”，也不计入已处理。
                    var exists = item.IsDirectory ? Directory.Exists(item.Path) : File.Exists(item.Path);
                    if (!exists)
                    {
                        progress?.Report(processed + failed);
                        continue;
                    }
                    var deleted = FileDeleter.TryDelete(item.Path, item.IsDirectory, sendToRecycleBin: true);
                    if (deleted)
                    {
                        freed += item.Size;
                        processed++;
                    }
                    else
                    {
                        failed++;
                        failedPaths.Add(item.Path);
                        errors.Add(Loc.F("跳过(被占用、已取消或权限不足): {0}", item.Path));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (System.Exception ex)
                {
                    failed++;
                    failedPaths.Add(item.Path);
                    errors.Add($"{item.Path}: {ex.Message}");
                }
                progress?.Report(processed + failed);
            }
        }
        finally
        {
            // Even when cancelled part-way, the stale item snapshot must not survive:
            // otherwise a later retry would count already-removed items as freed again.
            _items.Clear();
        }

        _reclaimableSize = 0;
        return Task.FromResult(new CleanResult(freed, processed, failed, errors, failedPaths));
    }
}
