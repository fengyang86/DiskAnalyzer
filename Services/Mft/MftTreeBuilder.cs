using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Threading.Tasks;
using DiskAnalyzer.Models;

namespace DiskAnalyzer.Services.Mft;

/// <summary>Result of building a <see cref="FileSystemNode"/> tree from parsed MFT records.</summary>
public sealed record MftTreeBuildResult(FileSystemNode Root, long TotalBytes, int FileCount, int DirectoryCount);

/// <summary>
/// Pure builder: turns flat MFT records (record number + parent record + name +
/// size) into the same <see cref="FileSystemNode"/> shape the directory scanner
/// produces — recursive sizes, directory/file counts, and the 200-children cap
/// with a "… 其余 N 项" summary node.
/// </summary>
internal static class MftTreeBuilder
{
    public const int MaxChildrenPerDirectory = 200;
    private const uint RootRecord = 5; // NTFS root directory "."

    private readonly record struct DirInfo(uint Parent, string Name, DateTime LastModified);
    private readonly record struct FileInfo(uint Parent, string Name, long Size, DateTime LastModified);

    /// <param name="records">Parsed in-use base records (system records &lt; 24 already excluded).</param>
    /// <param name="rootPath">Normalized drive root, e.g. <c>C:\</c>.</param>
    /// <param name="rootLastModified">Last-write time for the synthetic root node.</param>
    public static MftTreeBuildResult Build(IReadOnlyList<MftRecordInfo> records, string rootPath, DateTime rootLastModified,
        Comparison<FileSystemNode>? displayOrder = null)
        => BuildCore(records, rootPath, rootLastModified, null, displayOrder)
           ?? throw new InvalidOperationException("MFT root directory record not found");

    /// <summary>
    /// Builds the tree for a drive root (<paramref name="relativeTargetPath"/> null/empty)
    /// or for a subdirectory below the volume root (e.g. <c>Users\Alice</c>). Returns
    /// false when the target directory cannot be resolved from the MFT (for example
    /// it is a reparse point or inaccessible metadata).
    /// </summary>
    public static bool TryBuild(
        IReadOnlyList<MftRecordInfo> records, string rootPath, DateTime rootLastModified,
        string? relativeTargetPath, out MftTreeBuildResult? result,
        Comparison<FileSystemNode>? displayOrder = null)
    {
        result = BuildCore(records, rootPath, rootLastModified, relativeTargetPath, displayOrder);
        return result is not null;
    }

    private static MftTreeBuildResult? BuildCore(
        IReadOnlyList<MftRecordInfo> records, string rootPath, DateTime rootLastModified, string? relativeTargetPath,
        Comparison<FileSystemNode>? displayOrder)
    {
        if (records.Count == 0) return null;
        var dirs = new Dictionary<uint, DirInfo>(records.Count / 4 + 16);
        var files = new List<FileInfo>(records.Count);
        foreach (var r in records)
        {
            if (r.IsDirectory)
            {
                if (r.RecordNumber != RootRecord)
                    dirs[r.RecordNumber] = new DirInfo(r.ParentRecord, r.Name, r.LastModified);
            }
            else
            {
                files.Add(new FileInfo(r.ParentRecord, r.Name, r.Size, r.LastModified));
            }
        }

        // Parent -> child directories. Directories whose parent is neither the root
        // nor a known directory (e.g. the $Extend metadata subtree) are dropped.
        var dirChildren = new Dictionary<uint, List<uint>>(dirs.Count);
        foreach (var kv in dirs)
        {
            var parent = kv.Value.Parent;
            if (parent != RootRecord && !dirs.ContainsKey(parent)) continue;
            if (!dirChildren.TryGetValue(parent, out var list))
            {
                list = new List<uint>();
                dirChildren[parent] = list;
            }
            list.Add(kv.Key);
        }

        // Resolve the target directory: drive root = record 5, or a subdirectory by path.
        var rootRecord = RootRecord;
        var isDriveRoot = IsDriveRootPath(rootPath);
        string? targetName = null;
        var targetMtime = rootLastModified;
        if (!string.IsNullOrEmpty(relativeTargetPath))
        {
            var segments = relativeTargetPath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length > 0)
            {
                var cur = RootRecord;
                foreach (var seg in segments)
                {
                    if (!dirChildren.TryGetValue(cur, out var kids)) return null;
                    uint found = 0;
                    foreach (var k in kids)
                    {
                        if (string.Equals(dirs[k].Name, seg, StringComparison.OrdinalIgnoreCase))
                        {
                            found = k;
                            break;
                        }
                    }
                    if (found == 0) return null;
                    cur = found;
                }
                rootRecord = cur;
                isDriveRoot = false;
                targetName = dirs[cur].Name;
                targetMtime = dirs[cur].LastModified;
            }
        }

        // Reachable directories from the root (pre-order: parents before children).
        var reachable = new HashSet<uint>();
        var order = new List<uint>();
        var stack = new Stack<uint>();
        stack.Push(rootRecord);
        while (stack.Count > 0)
        {
            var id = stack.Pop();
            if (!reachable.Add(id)) continue;
            order.Add(id);
            if (dirChildren.TryGetValue(id, out var kids))
                foreach (var k in kids) stack.Push(k);
        }

        // Direct files per reachable directory (all files, for accurate counts/totals).
        var directFiles = new Dictionary<uint, List<FileInfo>>();
        var totalFiles = 0;
        foreach (var f in files)
        {
            if (!reachable.Contains(f.Parent)) continue;
            totalFiles++;
            if (!directFiles.TryGetValue(f.Parent, out var list))
            {
                list = new List<FileInfo>();
                directFiles[f.Parent] = list;
            }
            list.Add(f);
        }

        // An MFT result where the root/target has no entries at all is far more likely
        // a parse/read failure than a truly empty drive — return null so the caller
        // falls back to the directory scanner instead of reporting an empty disk.
        if (order.Count == 1 && !directFiles.ContainsKey(rootRecord)) return null;

        // Bottom-up totals (order reversed = children before parents).
        var totalSize = new Dictionary<uint, long>(order.Count);
        var dirCount = new Dictionary<uint, int>(order.Count);
        var fileCount = new Dictionary<uint, int>(order.Count);
        for (var i = order.Count - 1; i >= 0; i--)
        {
            var id = order[i];
            long size = 0;
            var filesHere = 0;
            if (directFiles.TryGetValue(id, out var fl))
            {
                foreach (var f in fl) size += f.Size;
                filesHere = fl.Count;
            }

            var count = 0;
            var nestedFiles = 0;
            if (dirChildren.TryGetValue(id, out var kids))
            {
                foreach (var k in kids)
                {
                    if (!reachable.Contains(k)) continue;
                    size += totalSize[k];
                    count += 1 + dirCount[k];
                    nestedFiles += fileCount[k];
                }
            }
            totalSize[id] = size;
            dirCount[id] = count;
            fileCount[id] = filesHere + nestedFiles;
        }

        // Synthetic root node.
        var rootName = isDriveRoot ? rootPath : Path.GetFileName(rootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!isDriveRoot && targetName is not null) rootName = targetName;
        if (string.IsNullOrEmpty(rootName)) rootName = rootPath;
        var root = new FileSystemNode
        {
            Name = rootName,
            FullPath = rootPath,
            Kind = isDriveRoot ? NodeKind.Drive : NodeKind.Directory,
            LastModified = targetMtime,
        };
        root.Size = totalSize.GetValueOrDefault(rootRecord);
        root.DirectoryCount = dirCount.GetValueOrDefault(rootRecord);
        root.FileCount = directFiles.TryGetValue(rootRecord, out var rootFiles) ? rootFiles.Count : 0;
        root.RecursiveFileCount = fileCount.GetValueOrDefault(rootRecord);

        // Create directory nodes top-down.
        var nodes = new Dictionary<uint, FileSystemNode>(order.Count) { [rootRecord] = root };
        var childNodes = new Dictionary<uint, List<FileSystemNode>>(order.Count);
        foreach (var id in order)
        {
            if (id == rootRecord) continue;
            if (!nodes.TryGetValue(dirs[id].Parent, out var parentNode)) continue;
            var di = dirs[id];
            var node = new FileSystemNode
            {
                Name = di.Name,
                FullPath = Combine(parentNode.FullPath, di.Name),
                Kind = NodeKind.Directory,
                Parent = parentNode,
                LastModified = di.LastModified,
            };
            node.Size = totalSize[id];
            node.DirectoryCount = dirCount[id];
            node.RecursiveFileCount = fileCount[id];
            node.FileCount = directFiles.TryGetValue(id, out var df) ? df.Count : 0;
            nodes[id] = node;
            if (!childNodes.TryGetValue(di.Parent, out var plist))
            {
                plist = new List<FileSystemNode>();
                childNodes[di.Parent] = plist;
            }
            plist.Add(node);
        }

        // Assemble children: directory nodes + largest file nodes, capped at 200
        // with a summary node describing everything else. This is the most
        // allocation-heavy phase (millions of file nodes / path strings), so it is
        // parallelized across directories; all shared dictionaries are read-only here.
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 4, 8) };
        Parallel.For(0, order.Count, options, index =>
        {
            var id = order[index];
            var node = nodes[id];
            var all = childNodes.TryGetValue(id, out var dirList) ? dirList : new List<FileSystemNode>();
            var totalChildCount = all.Count;

            if (directFiles.TryGetValue(id, out var fl))
            {
                totalChildCount += fl.Count;
                var selected = fl.Count > MaxChildrenPerDirectory ? TopLargest(fl, MaxChildrenPerDirectory) : fl;
                var basePath = node.FullPath;
                foreach (var f in selected)
                {
                    var fn = new FileSystemNode
                    {
                        Name = f.Name,
                        FullPath = Combine(basePath, f.Name),
                        Kind = NodeKind.File,
                        Parent = node,
                        LastModified = f.LastModified,
                    };
                    fn.Size = f.Size;
                    all.Add(fn);
                }
            }

            if (all.Count > 1) all.Sort(static (a, b) => b.Size.CompareTo(a.Size));
            if (totalChildCount > MaxChildrenPerDirectory)
            {
                var kept = new List<FileSystemNode>(MaxChildrenPerDirectory + 1);
                long keptSum = 0;
                for (var i = 0; i < all.Count && i < MaxChildrenPerDirectory; i++)
                {
                    kept.Add(all[i]);
                    keptSum += all[i].Size;
                }
                var otherCount = Math.Max(0, totalChildCount - kept.Count);
                var summary = new FileSystemNode
                {
                    Name = $"… 其余 {otherCount:N0} 项",
                    FullPath = node.FullPath,
                    Kind = NodeKind.File,
                    IsSummary = true,
                    Parent = node,
                };
                summary.Size = Math.Max(0, node.Size - keptSum);
                kept.Add(summary);
                if (displayOrder is not null && kept.Count > 2)
                    SortDisplayOrder(kept, displayOrder);
                node.Children = new ObservableCollection<FileSystemNode>(kept);
            }
            else
            {
                // Top-200 selection above is by size; the final display order can follow the
                // user's active sort column (computed on this background thread, so the UI
                // thread doesn't have to re-sort a 350k-directory tree after an MFT scan).
                if (displayOrder is not null && all.Count > 1) all.Sort(displayOrder);
                node.Children = new ObservableCollection<FileSystemNode>(all);
            }
            node.DirectEntryCount = totalChildCount;
        });

        return new MftTreeBuildResult(root, totalSize.GetValueOrDefault(rootRecord), totalFiles, dirCount.GetValueOrDefault(rootRecord));
    }

    private static List<FileInfo> TopLargest(List<FileInfo> items, int k)
    {
        // Min-heap of size k: dequeuing drops the smallest when full.
        var heap = new PriorityQueue<FileInfo, long>(k + 1);
        foreach (var f in items)
        {
            heap.Enqueue(f, f.Size);
            if (heap.Count > k) heap.Dequeue();
        }
        var result = new List<FileInfo>(k);
        while (heap.Count > 0) result.Add(heap.Dequeue());
        return result;
    }

    /// <summary>Sorts real rows by the requested display order while keeping the summary row last.</summary>
    private static void SortDisplayOrder(List<FileSystemNode> items, Comparison<FileSystemNode> displayOrder)
    {
        var last = items[^1];
        if (!last.IsSummary)
        {
            items.Sort(displayOrder);
            return;
        }
        items.RemoveAt(items.Count - 1);
        items.Sort(displayOrder);
        items.Add(last);
    }

    private static bool IsDriveRootPath(string path)
        => path.Length >= 3 && path[1] == ':' && (path[2] == '\\' || path[2] == '/');

    private static string Combine(string parent, string name)
        => parent.EndsWith(Path.DirectorySeparatorChar) || parent.EndsWith(Path.AltDirectorySeparatorChar)
            ? string.Concat(parent, name)
            : string.Concat(parent, Path.DirectorySeparatorChar, name);
}
