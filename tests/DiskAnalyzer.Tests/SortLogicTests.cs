using System.Collections.ObjectModel;
using System.Linq;
using System.Reflection;
using DiskAnalyzer.Models;
using DiskAnalyzer.ViewModels;
using Xunit;

namespace DiskAnalyzer.Tests;

public class SortLogicTests
{
    private static MainWindowViewModel CreateVmWithTree(long[] sizes)
    {
        var vm = new MainWindowViewModel();
        var root = new FileSystemNode { Name = "root", FullPath = "C:\\root", Kind = NodeKind.Directory };
        var children = new ObservableCollection<FileSystemNode>();
        for (var i = 0; i < sizes.Length; i++)
        {
            var c = new FileSystemNode
            {
                Name = "item" + i,
                FullPath = "C:\\root\\item" + i,
                Kind = NodeKind.File,
                Parent = root,
            };
            c.Size = sizes[i];
            children.Add(c);
        }
        root.Children = children;
        typeof(MainWindowViewModel)
            .GetField("_root", BindingFlags.NonPublic | BindingFlags.Instance)!
            .SetValue(vm, root);
        return vm;
    }

    [Fact]
    public void SizeDescending_SortsLargestFirst()
    {
        var vm = CreateVmWithTree(new long[] { 1, 3, 2 });
        vm.ApplySort(vm.SortOptions[1]);   // 先切升序（触发重排）
        vm.ApplySort(vm.SortOptions[0]);   // 再切降序
        var root = (FileSystemNode)typeof(MainWindowViewModel)
            .GetField("_root", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(vm)!;
        Assert.Equal(new long[] { 3, 2, 1 }, root.Children.Select(c => c.Size).ToArray());
    }

    [Fact]
    public void SizeAscending_SortsSmallestFirst()
    {
        var vm = CreateVmWithTree(new long[] { 1, 3, 2 });
        vm.ApplySort(vm.SortOptions[1]);   // 大小（升序）
        var root = (FileSystemNode)typeof(MainWindowViewModel)
            .GetField("_root", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(vm)!;
        Assert.Equal(new long[] { 1, 2, 3 }, root.Children.Select(c => c.Size).ToArray());
    }

    [Fact]
    public void NameSort_OrdersByName()
    {
        var vm = CreateVmWithTree(new long[] { 9, 9, 9 });
        vm.ApplySort(vm.SortOptions[2]);   // 名称（A→Z）
        var root = (FileSystemNode)typeof(MainWindowViewModel)
            .GetField("_root", BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(vm)!;
        Assert.Equal(new string[] { "item0", "item1", "item2" }, root.Children.Select(c => c.Name).ToArray());
    }
}
