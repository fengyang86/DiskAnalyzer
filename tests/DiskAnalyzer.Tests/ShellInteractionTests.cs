using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using DiskAnalyzer.Models;
using DiskAnalyzer.Services.Mft;
using DiskAnalyzer.ViewModels;
using Xunit;

namespace DiskAnalyzer.Tests;

/// <summary>Covers the redesigned shell + folder-browser interactions without a UI thread.</summary>
public class ShellInteractionTests
{
    private static MainWindowViewModel CreateVm(out FileSystemNode root)
    {
        var vm = new MainWindowViewModel();
        root = new FileSystemNode { Name = "root", FullPath = @"C:\root", Kind = NodeKind.Directory };
        var children = new ObservableCollection<FileSystemNode>
        {
            MakeNode(root, "bin", 300),
            MakeNode(root, "tests", 100),
            MakeNode(root, "docs", 200),
        };
        root.Children = children;
        root.Size = 600;
        typeof(MainWindowViewModel)
            .GetField("_root", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, root);
        return vm;
    }

    private static FileSystemNode MakeNode(FileSystemNode parent, string name, long size)
    {
        var n = new FileSystemNode
        {
            Name = name,
            FullPath = parent.FullPath + "\\" + name,
            Kind = NodeKind.Directory,
            Parent = parent,
        };
        n.Size = size;
        return n;
    }

    [Fact]
    public void NavigateCommand_SwitchesActivePageFlags()
    {
        var vm = new MainWindowViewModel();
        Assert.True(vm.IsAnalyzePage);

        vm.NavigateCommand.Execute("Treemap");
        Assert.True(vm.IsTreemapPage);
        Assert.False(vm.IsAnalyzePage);

        vm.NavigateCommand.Execute("clean");
        Assert.True(vm.IsCleanPage);

        vm.NavigateCommand.Execute("Assistant");
        Assert.True(vm.IsAssistantPage);

        vm.NavigateCommand.Execute("nonsense");
        Assert.True(vm.IsAssistantPage); // unknown page ignored
    }

    [Fact]
    public void SortByCommand_SortsAndTogglesDirection()
    {
        var vm = CreateVm(out var root);

        vm.SortByCommand.Execute("Name");
        Assert.Equal(new[] { "bin", "docs", "tests" }, root.Children.Select(c => c.Name).ToArray());
        Assert.True(vm.IsSortName);
        Assert.Equal("↑", vm.SortGlyphName);

        vm.SortByCommand.Execute("Name");
        Assert.Equal(new[] { "tests", "docs", "bin" }, root.Children.Select(c => c.Name).ToArray());
        Assert.Equal("↓", vm.SortGlyphName);

        // Switching to a numeric column starts descending (largest first).
        vm.SortByCommand.Execute("Size");
        Assert.Equal(new long[] { 300, 200, 100 }, root.Children.Select(c => c.Size).ToArray());
        Assert.True(vm.IsSortSize);
        Assert.Equal("↓", vm.SortGlyphSize);
        Assert.Equal("", vm.SortGlyphName);
    }

    [Fact]
    public void NavigateToNode_BuildsBreadcrumbs_AndGoUpReturnsToParent()
    {
        var vm = CreateVm(out var root);
        vm.CurrentNode = root;
        var tests = root.Children.Single(c => c.Name == "tests");

        vm.NavigateToNode(tests);

        Assert.Same(tests, vm.CurrentNode);
        Assert.Equal(new[] { "root", "tests" }, vm.Breadcrumbs.Select(b => b.Label).ToArray());
        Assert.True(vm.Breadcrumbs[^1].IsLast);
        Assert.True(vm.GoUpCommand.CanExecute(null));

        vm.GoUpCommand.Execute(null);
        Assert.Same(root, vm.CurrentNode);
        Assert.Single(vm.Breadcrumbs);
        Assert.False(vm.GoUpCommand.CanExecute(null));
    }

    [Fact]
    public void ApplyFilter_KeepsOnlyMatchingChildren_AndReportsCount()
    {
        var vm = CreateVm(out var root);
        vm.CurrentNode = root;
        var filter = typeof(MainWindowViewModel)
            .GetMethod("ApplyFilter", BindingFlags.NonPublic | BindingFlags.Instance)!;

        filter.Invoke(vm, new object[] { "te" });

        Assert.Equal("匹配 1 项", vm.FilterSummary);
        Assert.Equal(new[] { "tests" }, vm.VisibleItems.Select(c => c.Name).ToArray());
        Assert.False(root.Children.Single(c => c.Name == "bin").IsFilterMatch);
        Assert.True(root.Children.Single(c => c.Name == "tests").IsFilterMatch);
        Assert.False(root.Children.Single(c => c.Name == "docs").IsFilterMatch);

        filter.Invoke(vm, new object[] { "zzz" });
        Assert.True(vm.IsFilterNoMatch);
        Assert.Equal("没有匹配的项目", vm.FilterSummary);
        Assert.Empty(vm.VisibleItems);

        filter.Invoke(vm, new object[] { "" });
        Assert.All(root.Children, c => Assert.True(c.IsFilterMatch));
        Assert.Equal(root.Children.Count, vm.VisibleItems.Count);
        Assert.False(vm.HasFilterSummary);
    }

    [Fact]
    public void DeleteGuard_RemoveNode_RollsBackTotals_AndLeavesCurrentFolder()
    {
        var vm = CreateVm(out var root);
        vm.CurrentNode = root;
        var docs = root.Children.Single(c => c.Name == "docs");

        vm.RemoveNode(docs);

        Assert.DoesNotContain(docs, root.Children);
        Assert.Equal(400, root.Size);
        Assert.Same(root, vm.CurrentNode); // current folder itself was removed -> step out to parent
        Assert.False(vm.IsCurrentEmpty);
    }

    [Fact]
    public void DeleteGuard_RemoveNode_RefusesSummaryPlaceholder()
    {
        var vm = CreateVm(out var root);
        vm.CurrentNode = root;
        vm.TotalFiles = 7;
        var docs = root.Children.Single(c => c.Name == "docs");
        docs.DirectEntryCount = 3;
        var summary = new FileSystemNode
        {
            Name = "… 其余 99 项",
            FullPath = docs.FullPath,
            Kind = NodeKind.File,
            IsSummary = true,
            Parent = docs,
        };
        summary.Size = 12_345;
        docs.Children.Add(summary);
        var docsSize = docs.Size;
        var rootSize = root.Size;
        var rootFiles = root.FileCount;

        vm.RemoveNode(summary);

        // Nothing changes: not removed, totals untouched, no phantom file counted.
        Assert.Contains(summary, docs.Children);
        Assert.Equal(docsSize, docs.Size);
        Assert.Equal(rootSize, root.Size);
        Assert.Equal(rootFiles, root.FileCount);
        Assert.Equal(7, vm.TotalFiles);
        Assert.Equal(3, docs.DirectEntryCount);
        // And the row presents itself as a folded summary, not as a regular file.
        Assert.Equal("已折叠", summary.TypeText);
        Assert.Contains("汇总", summary.TooltipText);
        Assert.Equal("…", summary.Icon);
    }

    [Fact]
    public async Task AnalyzeDroppedPathAsync_WhileScanning_DoesNotMutateSelectedPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "da-drop-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var vm = new MainWindowViewModel();
            var original = vm.SelectedPath;
            vm.SelectedEngineIndex = 0;
            vm.IsScanning = true;
            await vm.AnalyzeDroppedPathAsync(dir);
            Assert.Equal(original, vm.SelectedPath); // old scan keeps its own path label
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public async Task Browse_WhileScanning_DoesNotOpenPickerOrMutatePath()
    {
        var vm = new MainWindowViewModel();
        var pickerCalled = false;
        vm.FolderPickerAsync = () =>
        {
            pickerCalled = true;
            return Task.FromResult<string?>(@"C:\");
        };
        var original = vm.SelectedPath;
        vm.IsScanning = true;

        await vm.BrowseCommand.ExecuteAsync(null);

        Assert.False(pickerCalled);
        Assert.Equal(original, vm.SelectedPath);
    }

    [Fact]
    public void EstimateUsedSpace_IsOnlyKnownForDriveRoots()
    {
        var method = typeof(MainWindowViewModel)
            .GetMethod("EstimateUsedSpace", BindingFlags.NonPublic | BindingFlags.Static)!;
        var dir = Path.Combine(Path.GetTempPath(), "da-progress-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var driveRoot = Path.GetPathRoot(dir)!;
            var rootEstimate = (long)method.Invoke(null, new object[] { driveRoot })!;
            var subEstimate = (long)method.Invoke(null, new object[] { dir })!;
            Assert.True(rootEstimate >= 0);
            Assert.Equal(0L, subEstimate); // subdir scans use indeterminate progress, not drive-used %
        }
        finally
        {
            try { Directory.Delete(dir, true); } catch { }
        }
    }

    [Fact]
    public void ShellStatus_IsContextualPerPage()
    {
        var vm = new MainWindowViewModel();
        vm.StatusText = "正在扫描 X";

        Assert.Equal("正在扫描 X", vm.ShellStatusText);
        vm.NavigateCommand.Execute("Clean");
        Assert.Contains("垃圾清理", vm.ShellStatusText);
        Assert.NotEqual("正在扫描 X", vm.ShellStatusText);
        vm.NavigateCommand.Execute("Assistant");
        Assert.Contains("只读", vm.ShellStatusText);
    }

    [Fact]
    public void ApplyMftResult_UpdatesShellStateAndEngineBadge()
    {
        var records = new List<MftRecordInfo>
        {
            new(100, 5, "A", IsDirectory: true, Size: 0, LastModified: default),
            new(200, 100, "a.bin", IsDirectory: false, Size: 2000, LastModified: default),
            new(300, 5, "root.bin", IsDirectory: false, Size: 1000, LastModified: default),
        };
        var built = MftTreeBuilder.Build(records, @"C:\", default);
        var mft = new MftScanResult(built.Root, built.TotalBytes, built.FileCount, built.DirectoryCount);

        var vm = new MainWindowViewModel();
        var apply = typeof(MainWindowViewModel)
            .GetMethod("ApplyMftResult", BindingFlags.NonPublic | BindingFlags.Instance)!;
        apply.Invoke(vm, new object[] { mft, TimeSpan.FromSeconds(2.34) });

        Assert.True(vm.HasAnalysis);
        Assert.Equal(3000, vm.TotalSize);
        Assert.Equal(2, vm.TotalFiles);
        Assert.Equal(1, vm.TotalFolders);
        Assert.Equal("2.3s", vm.ElapsedText);
        Assert.Equal("MFT 快速扫描", vm.ScanEngineText);
        Assert.True(vm.HasScanEngine);
        Assert.Same(built.Root, vm.CurrentNode);
        Assert.Same(built.Root, vm.TreemapRoot);
        Assert.Single(vm.Roots);
        Assert.Equal(2, vm.CurrentItems!.Count); // dir A + root.bin
        Assert.False(vm.IsCurrentEmpty);
    }

    [Fact]
    public void RemoveNode_Folder_SubtractsContainedFiles_RefreshesFilter_AndBumpsTreemapTick()
    {
        var records = new List<MftRecordInfo>
        {
            new(100, 5, "docs", IsDirectory: true, Size: 0, LastModified: default),
            new(101, 100, "sub", IsDirectory: true, Size: 0, LastModified: default),
            new(102, 101, "deep.bin", IsDirectory: false, Size: 40, LastModified: default),
            new(103, 100, "a.bin", IsDirectory: false, Size: 10, LastModified: default),
            new(104, 5, "keep.bin", IsDirectory: false, Size: 100, LastModified: default),
        };
        var built = MftTreeBuilder.Build(records, @"C:\", default);
        var mft = new MftScanResult(built.Root, built.TotalBytes, built.FileCount, built.DirectoryCount);
        var vm = new MainWindowViewModel();
        var apply = typeof(MainWindowViewModel).GetMethod("ApplyMftResult", BindingFlags.NonPublic | BindingFlags.Instance)!;
        apply.Invoke(vm, new object[] { mft, TimeSpan.FromSeconds(1) });
        Assert.Equal(3, vm.TotalFiles);

        var docs = built.Root.Children.Single(c => c.Name == "docs");
        vm.CurrentNode = docs;
        vm.FilterText = "sub"; // the bound filter term used by RemoveNode's ApplyFilter(FilterText)
        var applyFilter = typeof(MainWindowViewModel).GetMethod("ApplyFilter", BindingFlags.NonPublic | BindingFlags.Instance)!;
        applyFilter.Invoke(vm, new object[] { "sub" });
        Assert.Equal("匹配 1 项", vm.FilterSummary);

        var tickBefore = vm.ScanTick;
        var sub = docs.Children.Single(c => c.Name == "sub");
        vm.RemoveNode(sub);

        Assert.Equal(2, vm.TotalFiles);                 // deep.bin removed; a.bin + keep.bin remain
        Assert.Equal("没有匹配的项目", vm.FilterSummary); // filter state re-evaluated after removal
        Assert.True(vm.IsFilterNoMatch);
        Assert.Empty(vm.VisibleItems);
        Assert.True(vm.ScanTick > tickBefore);          // treemap repaint / stale drill-state reset
        Assert.Equal(1, docs.RecursiveFileCount);

        vm.CurrentNode = built.Root;
        vm.RemoveNode(docs);
        Assert.Equal(1, vm.TotalFiles);                 // a.bin removed with its folder; keep.bin remains
        Assert.Same(built.Root, vm.CurrentNode);
    }

    [Fact]
    public void FileSystemNode_BarBrush_IsNotifiedWhenSizeOrPercentChanges()
    {
        var root = new FileSystemNode { Name = "root", FullPath = @"C:\root", Kind = NodeKind.Directory };
        var child = new FileSystemNode { Name = "a.bin", FullPath = @"C:\root\a.bin", Kind = NodeKind.File, Parent = root };
        root.Size = 1000;
        child.Size = 10;
        var names = new List<string?>();
        child.PropertyChanged += (_, e) => names.Add(e.PropertyName);

        child.Size = 500; // 0.5% → 50%: bar colour must be re-announced too
        Assert.Contains(nameof(FileSystemNode.BarBrush), names);

        names.Clear();
        child.RefreshPercent();
        Assert.Contains(nameof(FileSystemNode.BarBrush), names);
    }
}
