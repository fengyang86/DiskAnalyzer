using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models;

namespace DiskAnalyzer.Services;

public readonly record struct ScanProgress(string CurrentPath, long BytesSoFar, int FilesSoFar);

// A newly discovered directory waiting to be attached to the tree on the UI thread.
public readonly record struct PendingNode(FileSystemNode Parent, FileSystemNode Child);

public sealed class DiskScanner
{
    private long _bytesSoFar;
    private int _filesSoFar;

    // Background-discovered directory nodes; drained by the UI timer.
    public ConcurrentQueue<PendingNode> Pending { get; } = new();

    public long BytesSoFar => Interlocked.Read(ref _bytesSoFar);
    public int FilesSoFar => Volatile.Read(ref _filesSoFar);

    public FileSystemNode CreateRoot(string rootPath)
    {
        var isDriveRoot = Path.GetPathRoot(rootPath)?.Equals(rootPath, StringComparison.OrdinalIgnoreCase) == true;
        var name = isDriveRoot ? rootPath : Path.GetFileName(rootPath.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) name = rootPath;

        return new FileSystemNode
        {
            Name = name,
            FullPath = rootPath,
            Kind = isDriveRoot ? NodeKind.Drive : NodeKind.Directory
        };
    }

    public Task ScanAsync(FileSystemNode root, CancellationToken token)
    {
        return Task.Run(() => ScanDirectory(root, token), token);
    }

    private void ScanDirectory(FileSystemNode node, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();

        IEnumerable<string> entries;
        try
        {
            entries = Directory.EnumerateFileSystemEntries(node.FullPath);
        }
        catch (UnauthorizedAccessException) { node.IsAccessDenied = true; return; }
        catch (DirectoryNotFoundException) { return; }
        catch (IOException) { node.IsAccessDenied = true; return; }

        foreach (var entry in entries)
        {
            token.ThrowIfCancellationRequested();

            FileAttributes attr;
            try { attr = File.GetAttributes(entry); }
            catch { continue; }

            // Skip reparse points (symlinks/junctions) to avoid cycles.
            if ((attr & FileAttributes.ReparsePoint) != 0) continue;

            if ((attr & FileAttributes.Directory) != 0)
            {
                var child = new FileSystemNode
                {
                    Name = Path.GetFileName(entry),
                    FullPath = entry,
                    Kind = NodeKind.Directory,
                    Parent = node
                };
                try { child.LastModified = Directory.GetLastWriteTime(entry); } catch { }

                // Queue for the UI to attach; descend afterwards so its size
                // accumulates into the (already visible) node.
                Pending.Enqueue(new PendingNode(node, child));
                ScanDirectory(child, token);

                node.DirectoryCount += child.DirectoryCount + 1;
            }
            else
            {
                long length;
                DateTime modified;
                try
                {
                    var fi = new FileInfo(entry);
                    length = fi.Length;
                    modified = fi.LastWriteTime;
                }
                catch { continue; }

                // File-level detail: create a node for the file itself so it
                // shows up in the tree under its folder.
                var fileNode = new FileSystemNode
                {
                    Name = Path.GetFileName(entry),
                    FullPath = entry,
                    Kind = NodeKind.File,
                    Parent = node,
                    LastModified = modified
                };
                fileNode.AddBgSize(length);
                // Collect on the parent's background list; attached (top-N) at
                // finalize time so the live tree isn't flooded with file nodes.
                node.AddFileChild(fileNode);

                // Propagate this file's bytes up through every ancestor (thread-safe).
                for (var n = node; n is not null; n = n.Parent)
                {
                    n.AddBgSize(length);
                    if (n == node) n.IncrementBgFileCount();
                }

                Interlocked.Add(ref _bytesSoFar, length);
                Interlocked.Increment(ref _filesSoFar);
            }
        }
    }
}
