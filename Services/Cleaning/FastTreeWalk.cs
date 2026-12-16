using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Threading;
using DiskAnalyzer.Models.Cleaning;

namespace DiskAnalyzer.Services.Cleaning;

/// <summary>
/// 分配极少的目录树扫描辅助（清理扫描的性能核心）。
/// 基于 <see cref="FileSystemEnumerable{TResult}"/> 单次递归枚举：
///   - 不物化 FileInfo / DirectoryInfo（每个条目只在需要落盘为 CleanItem 或目录候选时才分配字符串）；
///   - RecurseSubdirectories + IgnoreInaccessible，仅跳过重解析点（junction/符号链接），
///     保留隐藏/系统文件（缓存与日志常带这些属性）；
///   - 目录条目按 (FullPath, ParentIndex, HasBytes) 记录，枚举结束后自底向上回推
///     “子树中是否存在非零字节文件”，一次遍历同时得到空目录集合，无需对每个目录二次枚举。
/// </summary>
internal static class FastTreeWalk
{
    /// <summary>递归枚举选项：跟随子目录、忽略不可访问目录、只跳过重解析点（保留 Hidden/System）。</summary>
    public static EnumerationOptions Options { get; } = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    /// <summary>
    /// 递归枚举选项：<b>不</b>忽略不可访问目录。用于需要判定“空目录”的扫描——
    /// 遇到权限/IO 异常时枚举会中止，调用方据此把本次枚举标记为不完整并跳过空目录
    /// 判定，避免把“没权限看到内容”的目录误判为空目录而被移入回收站。
    /// </summary>
    public static EnumerationOptions StrictOptions { get; } = new()
    {
        RecurseSubdirectories = true,
        IgnoreInaccessible = false,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    /// <summary>只枚举当前层（用于把大目录按一级子目录切分为并行分区）。</summary>
    public static EnumerationOptions OneLevelOptions { get; } = new()
    {
        RecurseSubdirectories = false,
        IgnoreInaccessible = true,
        AttributesToSkip = FileAttributes.ReparsePoint,
        ReturnSpecialDirectories = false,
    };

    /// <summary>枚举/文件系统层面的可忽略异常（不应让整条规则/整次扫描失败）。</summary>
    public static bool IsBenign(Exception ex)
        => ex is UnauthorizedAccessException or IOException or System.Security.SecurityException;

    /// <summary>目录候选：用于判定"空目录"（子树中没有任何非零字节文件）。</summary>
    public struct DirEntry
    {
        public string Path;
        /// <summary>父目录在本列表中的下标；-1 表示父目录不在本次扫描范围内（即扫描根自身）。</summary>
        public int Parent;
        /// <summary>子树中是否存在非零字节文件。</summary>
        public bool HasBytes;
    }

    /// <summary>把一个目录条目加入候选表，并尽量立即关联父目录下标。</summary>
    public static void AddDirectory(List<DirEntry> dirs, Dictionary<string, int> dirIndex, ref FileSystemEntry entry)
    {
        var full = entry.ToFullPath();
        var parentIdx = -1;
        if (dirs.Count > 0)
        {
            // 用 span 查表避免为父路径分配字符串（目录条目通常是先序到达，父目录已在表中）。
            var lookup = dirIndex.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(entry.Directory, out var pi)) parentIdx = pi;
        }
        dirIndex[full] = dirs.Count;
        dirs.Add(new DirEntry { Path = full, Parent = parentIdx });
    }

    /// <summary>
    /// 非零字节文件的父目录标记为 HasBytes。
    /// 先序枚举时父目录必已在表中；若尚未入表（防御性处理，或文件直接位于扫描根下），
    /// 把父路径记入 pending，枚举结束后再回填（扫描根自身不在表中 → 被忽略）。
    /// </summary>
    public static void MarkParentHasBytes(List<DirEntry> dirs, Dictionary<string, int> dirIndex,
        ReadOnlySpan<char> parentDir, ref HashSet<string>? pending)
    {
        if (dirs.Count > 0)
        {
            var lookup = dirIndex.GetAlternateLookup<ReadOnlySpan<char>>();
            if (lookup.TryGetValue(parentDir, out var idx))
            {
                CollectionsMarshal.AsSpan(dirs)[idx].HasBytes = true;
                return;
            }
        }
        pending ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        pending.Add(parentDir.ToString());
    }

    /// <summary>
    /// 自底向上传播 HasBytes，并把"空目录"以 Size=0 的 CleanItem 追加到 items。
    /// 语义与旧实现 <c>GetDirSize(dir) == 0</c> 完全一致：子树里只有 0 字节文件/空子目录也算空目录。
    /// </summary>
    public static void EmitEmptyDirectories(List<DirEntry> dirs, Dictionary<string, int> dirIndex,
        HashSet<string>? pending, List<CleanItem> items, CancellationToken token)
    {
        if (dirs.Count == 0) return;

        var span = CollectionsMarshal.AsSpan(dirs);

        if (pending is { Count: > 0 })
        {
            var lookup = dirIndex.GetAlternateLookup<ReadOnlySpan<char>>();
            foreach (var path in pending)
                if (lookup.TryGetValue(path.AsSpan(), out var idx))
                    span[idx].HasBytes = true;
        }

        // 子目录路径严格长于父目录路径：按路径长度降序处理即可保证先子后父。
        var order = new int[dirs.Count];
        for (var i = 0; i < order.Length; i++) order[i] = i;
        Array.Sort(order, (a, b) => dirs[b].Path.Length.CompareTo(dirs[a].Path.Length));

        foreach (var idx in order)
        {
            token.ThrowIfCancellationRequested();
            if (!span[idx].HasBytes) continue;
            var parent = span[idx].Parent;
            if (parent >= 0) span[parent].HasBytes = true;
        }

        for (var i = 0; i < dirs.Count; i++)
        {
            if (!span[i].HasBytes)
                items.Add(new CleanItem { Path = dirs[i].Path, Size = 0, IsDirectory = true });
        }
    }

    /// <summary>递归统计目录下所有文件的总字节数（忽略不可访问目录与重解析点）。</summary>
    public static long SumFileBytes(string root, CancellationToken token)
        => SumFileBytesCapped(root, long.MaxValue, token);

    /// <summary>
    /// 递归统计目录下文件字节数，达到 <paramref name="cap"/> 即短路返回
    /// （UninstallResidueCleaner 用于判断残留目录是否小于 1MB）。
    /// </summary>
    public static long SumFileBytesCapped(string root, long cap, CancellationToken token)
    {
        long size = 0;
        try
        {
            var enumerable = new FileSystemEnumerable<byte>(root, (ref FileSystemEntry entry) =>
            {
                if (!entry.IsDirectory)
                {
                    var len = entry.Length;
                    if (len > 0) size += len;
                }
                return 0;
            }, Options);

            foreach (var _ in enumerable)
            {
                token.ThrowIfCancellationRequested();
                if (size >= cap) break;
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (IsBenign(ex)) { }
        return size;
    }
}
