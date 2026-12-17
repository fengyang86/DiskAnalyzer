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

        // 44 个清理器按分类分 8 组（2026-12-17 扩充国内常用应用规则后，游戏分类首次有规则）
        Assert.Equal(8, vm.Groups.Count);

        var system = vm.Groups.Single(g => g.Category == DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.System);
        Assert.Equal(8, system.Rows.Count);   // 6 系统规则 + 回收站 + 卸载残留
        Assert.Equal("系统", system.Name);
        Assert.False(string.IsNullOrEmpty(system.Icon));

        var browser = vm.Groups.Single(g => g.Category == DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.Browser);
        Assert.Equal(5, browser.Rows.Count);  // 内置浏览器缓存 + Brave/Vivaldi/Opera + 夸克

        var chat = vm.Groups.Single(g => g.Category == DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.Chat);
        Assert.Equal(9, chat.Rows.Count);     // 原 6 条 + 微信/QQ/企业微信

        var dev = vm.Groups.Single(g => g.Category == DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.Dev);
        Assert.Equal(9, dev.Rows.Count);

        var game = vm.Groups.Single(g => g.Category == DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.Game);
        Assert.Single(game.Rows);             // WeGame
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
