using System.Linq;
using DiskAnalyzer.ViewModels;
using Xunit;

namespace DiskAnalyzer.Tests;

public class CleanGroupingTests
{
    [Fact]
    public void Groups_AreBuiltByCategory()
    {
        var vm = new CleanViewModel();

        // 34 个清理器按分类分 7 组（阶段 6.1.4 扩充后）
        Assert.Equal(7, vm.Groups.Count);

        var system = vm.Groups.Single(g => g.Category == DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.System);
        Assert.Equal(8, system.Rows.Count);   // 6 系统规则 + 回收站 + 卸载残留
        Assert.Equal("系统", system.Name);
        Assert.False(string.IsNullOrEmpty(system.Icon));

        var browser = vm.Groups.Single(g => g.Category == DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.Browser);
        Assert.Equal(4, browser.Rows.Count);  // 内置浏览器缓存 + Brave/Vivaldi/Opera

        var chat = vm.Groups.Single(g => g.Category == DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.Chat);
        Assert.Equal(6, chat.Rows.Count);

        var dev = vm.Groups.Single(g => g.Category == DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.Dev);
        Assert.Equal(9, dev.Rows.Count);
    }

    [Fact]
    public void GroupStats_ReflectRowsAfterScan()
    {
        var vm = new CleanViewModel();
        var system = vm.Groups.Single(g => g.Category == DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.System);
        system.Rows[0].Reclaimable = 1024;
        vm.RefreshGroupStats();
        Assert.Equal(1024, system.Reclaimable);
    }
}