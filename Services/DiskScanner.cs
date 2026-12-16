using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Enumeration;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models;

namespace DiskAnalyzer.Services;

public readonly record struct ScanProgress(string CurrentPath, long BytesSoFar, int FilesSoFar);

// A newly discovered directory waiting to be attached to the tree on the UI thread.
public readonly record struct PendingNode(FileSystemNode Parent, FileSystemNode Child);

/// <summary>
/// Parallel, allocation-light directory scanner (the fallback when the elevated
/// NTFS MFT fast path is unavailable).
/// <para>
/// Design notes:
/// - Uses <see cref="FileSystemEnumerable{T}"/> so name / attributes / length /
///   last-write-time all come from the single directory-enumeration buffer —
///   no per-entry <c>File.GetAttributes</c> or <c>FileInfo</c> syscalls.
/// - Several workers consume directories from a shared work stack; per-file
///   and per-directory totals are accumulated atomically into the
///   <see cref="FileSystemNode"/> background counters.
/// - Each directory keeps only its top-200 largest files as node objects
///   (<c>FinalizeNode</c> caps children at 200 anyway); the exact "其余 N 项"
///   count/size is reconstructed from the directory's file count and total.
/// </para>
/// </summary>
public sealed class DiskScanner
{
    /// <summary>Cap of file nodes materialised per directory (mirrors the UI finalize cap).</summary>
    public const int MaxFilesPerDirectory = 200;

    private long _bytesSoFar;
    private int _filesSoFar;

    // Background-discovered directory nodes; drained by the UI timer.
    public ConcurrentQueue<PendingNode> Pending { get; } = new();

    public long BytesSoFar => Interlocked.Read(ref _bytesSoFar);
    public int FilesSoFar => Volatile.Read(ref _filesSoFar);

    /// <summary>
    /// Number of directory workers. Tuned for SSD/NVMe; override with the
    /// DISKANALYZER_SCAN_WORKERS environment variable for benchmarking.
    /// </summary>
    public static int WorkerCount { get; } = ResolveWorkerCount();

    private static int ResolveWorkerCount()
    {
        var env = Environment.GetEnvironmentVariable("DISKANALYZER_SCAN_WORKERS");
        if (int.TryParse(env, out var n) && n > 0) return Math.Clamp(n, 1, 32);
        return Math.Clamp(Environment.ProcessorCount, 2, 8);
    }

    public FileSystemNode CreateRoot(string rootPath)
    {
        var normalized = rootPath;
        var isDriveRoot = Path.GetPathRoot(rootPath)?.Equals(rootPath, StringComparison.OrdinalIgnoreCase) == true;
        var name = isDriveRoot ? rootPath : Path.GetFileName(rootPath.TrimEnd(Path.DirectorySeparatorChar));
        if (string.IsNullOrEmpty(name)) name = rootPath;

        return new FileSystemNode
        {
            Name = name,
            FullPath = normalized,
            Kind = isDriveRoot ? NodeKind.Drive : NodeKind.Directory
        };
    }

    public Task ScanAsync(FileSystemNode root, CancellationToken token)
        => Task.Run(() => RunWorkersAsync(root, token), token);

    private async Task RunWorkersAsync(FileSystemNode root, CancellationToken token)
    {
        var queue = new WorkQueue();
        queue.AddInitial(root);
        var workers = Math.Max(1, Math.Min(WorkerCount, Environment.ProcessorCount));
        var tasks = new Task[workers];
        for (var i = 0; i < workers; i++)
            tasks[i] = Task.Run(() => WorkerLoop(queue, token), token);
        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private void WorkerLoop(WorkQueue queue, CancellationToken token)
    {
        var fileBuffer = new List<FileCandidate>(16);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            if (!queue.TryTake(token, out var node)) return;
            try
            {
                ProcessDirectory(node, queue, fileBuffer, token);
            }
            finally
            {
                queue.Done();
            }
        }
    }

    private static bool IsBenign(Exception ex)
        => ex is UnauthorizedAccessException or IOException or System.Security.SecurityException;

    private void ProcessDirectory(FileSystemNode node, WorkQueue queue, List<FileCandidate> fileBuffer, CancellationToken token)
    {
        fileBuffer.Clear();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            // Skip junctions / symlinks (avoid cycles & double counting); hidden
            // and system entries are still included (matches the old scanner).
            AttributesToSkip = FileAttributes.ReparsePoint,
            ReturnSpecialDirectories = false,
            BufferSize = 16 * 1024,
        };

        IEnumerator<DirectoryEntry>? enumerator = null;
        try
        {
            var enumerable = new FileSystemEnumerable<DirectoryEntry>(
                node.FullPath,
                static (ref FileSystemEntry e) => new DirectoryEntry(
                    e.FileName.ToString(),
                    e.IsDirectory ? 0 : e.Length,
                    e.IsDirectory,
                    e.LastWriteTimeUtc.LocalDateTime),
                options);
            enumerator = enumerable.GetEnumerator();

            while (true)
            {
                token.ThrowIfCancellationRequested();
                bool moved;
                try { moved = enumerator.MoveNext(); }
                catch (Exception ex) when (IsBenign(ex))
                {
                    node.IsAccessDenied = true;
                    break;
                }
                if (!moved) break;

                var entry = enumerator.Current;
                if (entry.IsDirectory)
                {
                    var child = new FileSystemNode
                    {
                        Name = entry.Name,
                        FullPath = Combine(node.FullPath, entry.Name),
                        Kind = NodeKind.Directory,
                        Parent = node,
                        LastModified = entry.Modified,
                    };
                    Pending.Enqueue(new PendingNode(node, child));
                    for (var n = node; n is not null; n = n.Parent)
                        n.AddBgDirectoryCount(1);
                    queue.Add(child);
                }
                else
                {
                    var len = entry.Length;
                    fileBuffer.Add(new FileCandidate(entry.Name, len, entry.Modified));
                    for (var n = node; n is not null; n = n.Parent)
                        n.AddBgSize(len);
                    node.IncrementBgFileCount();
                    Interlocked.Add(ref _bytesSoFar, len);
                    Interlocked.Increment(ref _filesSoFar);
                }
            }
        }
        catch (UnauthorizedAccessException) { node.IsAccessDenied = true; }
        catch (DirectoryNotFoundException) { }
        catch (IOException) { node.IsAccessDenied = true; }
        catch (System.Security.SecurityException) { node.IsAccessDenied = true; }
        finally
        {
            enumerator?.Dispose();
        }

        if (fileBuffer.Count == 0) return;

        // Keep only the largest files per directory: FinalizeNode caps a
        // directory's children at 200 anyway, so smaller files can never be
        // displayed or kept by the UI.
        if (fileBuffer.Count > MaxFilesPerDirectory)
            fileBuffer.Sort(static (a, b) => b.Length.CompareTo(a.Length));

        var take = Math.Min(fileBuffer.Count, MaxFilesPerDirectory);
        for (var i = 0; i < take; i++)
        {
            var f = fileBuffer[i];
            var fileNode = new FileSystemNode
            {
                Name = f.Name,
                FullPath = Combine(node.FullPath, f.Name),
                Kind = NodeKind.File,
                Parent = node,
                LastModified = f.Modified,
            };
            fileNode.AddBgSize(f.Length);
            node.AddFileChild(fileNode);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string Combine(string parent, string name)
        => parent.EndsWith(Path.DirectorySeparatorChar) || parent.EndsWith(Path.AltDirectorySeparatorChar)
            ? string.Concat(parent, name)
            : string.Concat(parent, Path.DirectorySeparatorChar, name);

    private readonly struct DirectoryEntry
    {
        public readonly string Name;
        public readonly long Length;
        public readonly bool IsDirectory;
        public readonly DateTime Modified;

        public DirectoryEntry(string name, long length, bool isDirectory, DateTime modified)
        {
            Name = name;
            Length = length;
            IsDirectory = isDirectory;
            Modified = modified;
        }
    }

    private readonly struct FileCandidate
    {
        public readonly string Name;
        public readonly long Length;
        public readonly DateTime Modified;

        public FileCandidate(string name, long length, DateTime modified)
        {
            Name = name;
            Length = length;
            Modified = modified;
        }
    }

    /// <summary>Work-stealing directory queue shared by the parallel workers.</summary>
    private sealed class WorkQueue
    {
        private readonly ConcurrentStack<FileSystemNode> _stack = new();
        private readonly object _gate = new();
        private int _pending;

        public void AddInitial(FileSystemNode node)
        {
            _pending = 1;
            _stack.Push(node);
            Signal();
        }

        public void Add(FileSystemNode node)
        {
            // Increment before pushing so no worker observes "empty and idle".
            Interlocked.Increment(ref _pending);
            _stack.Push(node);
            Signal();
        }

        public void Done()
        {
            if (Interlocked.Decrement(ref _pending) == 0)
                SignalAll();
        }

        public bool TryTake(CancellationToken token, out FileSystemNode node)
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                if (_stack.TryPop(out var taken))
                {
                    node = taken;
                    return true;
                }
                if (Volatile.Read(ref _pending) == 0)
                {
                    node = null!;
                    return false;
                }
                // Idle workers block instead of busy-spinning (a slow or blocked directory
                // used to make every other worker burn a core on Thread.Yield). The short
                // timeout keeps cancellation responsive.
                lock (_gate)
                {
                    if (_stack.IsEmpty && Volatile.Read(ref _pending) > 0)
                        Monitor.Wait(_gate, 50);
                }
            }
        }

        private void Signal()
        {
            lock (_gate) Monitor.PulseAll(_gate);
        }

        private void SignalAll()
        {
            lock (_gate) Monitor.PulseAll(_gate);
        }
    }
}
