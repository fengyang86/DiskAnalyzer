using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia.Media;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Services;

namespace DiskAnalyzer.Models;

public enum NodeKind
{
    Directory,
    File,
    Drive
}

public sealed class FileSystemNode : INotifyPropertyChanged
{
    public required string Name { get; init; }
    public required string FullPath { get; init; }
    public NodeKind Kind { get; init; }

    /// <summary>
    /// True for the synthetic "… 其余 N 项" placeholder row that folds entries
    /// beyond the per-directory cap. It does not correspond to a real file, so
    /// opening / deleting it must be refused and it must never be counted in totals.
    /// </summary>
    public bool IsSummary { get; init; }

    /// <summary>
    /// True number of direct entries (subdirectories + files) as reported by the
    /// scanner/builder. 0 means "not provided" and the visible Children count is used.
    /// </summary>
    public int DirectEntryCount { get; set; }

    /// <summary>
    /// Number of files contained in this node's subtree (for a file: 1). Populated by
    /// the MFT builder / finalize pass so deleting a folder can roll back TotalFiles
    /// even when some subdirectories were folded into the summary row.
    /// </summary>
    public int RecursiveFileCount { get; set; }

    public DateTime LastModified { get; set; }

    // Background scanner accumulates here via Interlocked (no UI touch).
    private long _bgSize;
    public void AddBgSize(long delta) => Interlocked.Add(ref _bgSize, delta);
    public long ReadBgSize() => Interlocked.Read(ref _bgSize);

    // Likewise for the live file counter.
    private int _bgFileCount;
    public void IncrementBgFileCount() => Interlocked.Increment(ref _bgFileCount);
    public int ReadBgFileCount() => Volatile.Read(ref _bgFileCount);

    // And for the recursive directory counter (parallel scanner accumulates).
    private int _bgDirCount;
    public void AddBgDirectoryCount(int delta) => Interlocked.Add(ref _bgDirCount, delta);
    public int ReadBgDirectoryCount() => Volatile.Read(ref _bgDirCount);

    private int _directoryCount;
    public int DirectoryCount
    {
        get => _directoryCount;
        set
        {
            if (_directoryCount == value) return;
            _directoryCount = value;
            OnPropertyChanged();
        }
    }
    public bool IsAccessDenied { get; set; }

    // Background-collected file children (attached top-N at finalize time).
    private readonly List<FileSystemNode> _bgFiles = new();
    private readonly object _bgFilesLock = new();
    public void AddFileChild(FileSystemNode file)
    {
        lock (_bgFilesLock) { _bgFiles.Add(file); }
    }
    public List<FileSystemNode> TakeBgFiles()
    {
        lock (_bgFilesLock) { var copy = new List<FileSystemNode>(_bgFiles); _bgFiles.Clear(); return copy; }
    }

    // Observable, UI-thread-only properties below.
    private long _size;
    public long Size
    {
        get => _size;
        set
        {
            if (_size == value) return;
            _size = value;
            OnPropertyChanged(nameof(Size));
            OnPropertyChanged(nameof(SizeText));
            OnPropertyChanged(nameof(PercentOfRoot));
            OnPropertyChanged(nameof(PercentText));
            OnPropertyChanged(nameof(BarBrush));
        }
    }

    private int _fileCount;
    public int FileCount
    {
        get => _fileCount;
        set
        {
            if (_fileCount == value) return;
            _fileCount = value;
            OnPropertyChanged(nameof(FileCountText));
        }
    }

    private bool _isExpanded;
    public bool IsExpanded
    {
        get => _isExpanded;
        set { if (_isExpanded != value) { _isExpanded = value; OnPropertyChanged(); } }
    }

    // Live tree filter: when a filter term is active, nodes whose name (or a
    // descendant's name) matches stay visible; the rest are hidden in the tree.
    private bool _isFilterMatch = true;
    public bool IsFilterMatch
    {
        get => _isFilterMatch;
        set { if (_isFilterMatch != value) { _isFilterMatch = value; OnPropertyChanged(); } }
    }

    public FileSystemNode? Parent { get; set; }

    // Lazily created: file nodes (the vast majority of tree nodes on a full-drive
    // scan) never need a child collection; allocating one per file wastes millions
    // of bytes and GC time.
    private ObservableCollection<FileSystemNode>? _children;
    public ObservableCollection<FileSystemNode> Children
    {
        get => _children ??= new ObservableCollection<FileSystemNode>();
        set
        {
            if (ReferenceEquals(_children, value)) return;
            _children = value;
            OnPropertyChanged();
        }
    }

    public bool IsDirectory => Kind != NodeKind.File;
    public bool IsFileNode => Kind == NodeKind.File;
    public bool IsFolderNode => Kind == NodeKind.Directory;
    public bool IsDrive => Kind == NodeKind.Drive;
    public string SizeText => SizeFormatter.Format(Size);
    public string FileCountText => FileCount > 0 ? Loc.F("{0:N0} 个文件", FileCount) : "";
    public string PercentText => $"{PercentOfRoot:0.0}%";

    public string Extension => Kind == NodeKind.File
        ? (Path.GetExtension(Name) is { Length: > 0 } e ? e.ToLowerInvariant() : "")
        : "";

    /// <summary>Type column text: "文件夹" for directories, extension (or "文件") for files.</summary>
    public string TypeText => Kind != NodeKind.File
        ? (IsAccessDenied ? Loc.T("无权限") : Loc.T("文件夹"))
        : IsSummary
            ? Loc.T("已折叠")
            : (Extension.Length > 0 ? Extension : Loc.T("文件"));

    /// <summary>Tooltip for the row: real items show their full path; summary rows explain themselves.</summary>
    public string TooltipText => IsSummary
        ? Loc.T("已折叠的条目汇总（不指向具体文件，仅展示最大的 200 项）；筛选只作用于当前显示的条目，全部内容请在资源管理器中查看")
        : FullPath;

    /// <summary>Accessible name for the row (used by ListBoxItem automation / screen readers).</summary>
    public string AccessibilityText => $"{Name}, {TypeText}, {SizeText}";
    public override string ToString() => AccessibilityText;

    public string LastModifiedText =>
        LastModified == default ? "" : LastModified.ToString("yyyy-MM-dd HH:mm");

    // Color the percentage bar by how big this item is relative to the root,
    // using the app's dark-theme palette: red = huge, amber = large,
    // cyan = medium, green = small.
    private static readonly IBrush BarRed = new SolidColorBrush(Color.Parse("#F87171"));
    private static readonly IBrush BarAmber = new SolidColorBrush(Color.Parse("#F5B83D"));
    private static readonly IBrush BarCyan = new SolidColorBrush(Color.Parse("#22D3EE"));
    private static readonly IBrush BarGreen = new SolidColorBrush(Color.Parse("#34D399"));

    public IBrush BarBrush
    {
        get
        {
            var p = PercentOfRoot;
            if (p >= 25) return BarRed;
            if (p >= 10) return BarAmber;
            if (p >= 3) return BarCyan;
            return BarGreen;
        }
    }

    public string Icon => Kind switch
    {
        NodeKind.Drive => "🖴",
        NodeKind.Directory => IsAccessDenied ? "🔒" : "📁",
        _ => IsSummary ? "…" : "📄"
    };

    public double PercentOfRoot
    {
        get
        {
            var root = this;
            while (root.Parent is not null) root = root.Parent;
            if (root.Size <= 0) return 0;
            return (double)Size / root.Size * 100.0;
        }
    }

    // Publish accumulated bg values to observable props (called on UI tick).
    public bool PublishFromBackground()
    {
        var changed = false;
        var s = ReadBgSize();
        if (s != _size)
        {
            _size = s;
            changed = true;
            // Only raise events for nodes that are actually bound to the UI.
            // Deep-tree nodes (the majority while scanning a whole drive) have
            // no subscribers; skipping the event storm saves tens of ms per tick.
            if (PropertyChanged is not null)
            {
                OnPropertyChanged(nameof(Size));
                OnPropertyChanged(nameof(SizeText));
                OnPropertyChanged(nameof(PercentOfRoot));
                OnPropertyChanged(nameof(PercentText));
                OnPropertyChanged(nameof(BarBrush));
            }
        }
        var f = ReadBgFileCount();
        if (f != _fileCount)
        {
            _fileCount = f;
            changed = true;
            if (PropertyChanged is not null) OnPropertyChanged(nameof(FileCountText));
        }
        var d = ReadBgDirectoryCount();
        if (d != _directoryCount)
        {
            _directoryCount = d;
            changed = true;
            if (PropertyChanged is not null) OnPropertyChanged(nameof(DirectoryCount));
        }
        return changed;
    }

    public void RefreshPercent()
    {
        if (PropertyChanged is null) return;
        OnPropertyChanged(nameof(PercentOfRoot));
        OnPropertyChanged(nameof(PercentText));
        OnPropertyChanged(nameof(BarBrush));
    }

    public void SortChildrenBySizeDescending()
    {
        var ordered = new List<FileSystemNode>(Children);
        ordered.Sort((a, b) => b.Size.CompareTo(a.Size));
        Children.Clear();
        foreach (var c in ordered) Children.Add(c);
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? name = null)
        => PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
