using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Threading;
using Avalonia.Media;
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

    public DateTime LastModified { get; set; }

    // Background scanner accumulates here via Interlocked (no UI touch).
    private long _bgSize;
    public void AddBgSize(long delta) => Interlocked.Add(ref _bgSize, delta);
    public long ReadBgSize() => Interlocked.Read(ref _bgSize);

    // Likewise for the live file counter.
    private int _bgFileCount;
    public void IncrementBgFileCount() => Interlocked.Increment(ref _bgFileCount);
    public int ReadBgFileCount() => Volatile.Read(ref _bgFileCount);

    public int DirectoryCount { get; set; }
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

    private ObservableCollection<FileSystemNode> _children = new();
    public ObservableCollection<FileSystemNode> Children
    {
        get => _children;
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
    public string FileCountText => FileCount > 0 ? $"{FileCount:N0} 个文件" : "";
    public string PercentText => $"{PercentOfRoot:0.0}%";

    public string Extension => Kind == NodeKind.File
        ? (Path.GetExtension(Name) is { Length: > 0 } e ? e.ToLowerInvariant() : "")
        : "";

    /// <summary>Type column text: "文件夹" for directories, extension (or "文件") for files.</summary>
    public string TypeText => Kind != NodeKind.File
        ? (IsAccessDenied ? "无权限" : "文件夹")
        : (Extension.Length > 0 ? Extension : "文件");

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
        _ => "📄"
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
        if (s != _size) { Size = s; changed = true; }
        var f = ReadBgFileCount();
        if (f != _fileCount) { FileCount = f; changed = true; }
        return changed;
    }

    public void RefreshPercent()
    {
        OnPropertyChanged(nameof(PercentOfRoot));
        OnPropertyChanged(nameof(PercentText));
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
