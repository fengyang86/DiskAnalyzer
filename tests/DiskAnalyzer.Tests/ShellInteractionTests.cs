using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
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
        Assert.False(root.Children.Single(c => c.Name == "bin").IsFilterMatch);
        Assert.True(root.Children.Single(c => c.Name == "tests").IsFilterMatch);
        Assert.False(root.Children.Single(c => c.Name == "docs").IsFilterMatch);

        filter.Invoke(vm, new object[] { "zzz" });
        Assert.True(vm.IsFilterNoMatch);
        Assert.Equal("没有匹配的项目", vm.FilterSummary);

        filter.Invoke(vm, new object[] { "" });
        Assert.All(root.Children, c => Assert.True(c.IsFilterMatch));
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
}
