using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiskAnalyzer.Services.Cleaning.Rules;
using Xunit;

namespace DiskAnalyzer.Tests.Rules;

public class RuleLoaderTests : System.IDisposable
{
    private readonly string _userDir =
        Path.Combine(Path.GetTempPath(), "DiskAnalyzer.Rules." + System.Guid.NewGuid().ToString("N"));

    public RuleLoaderTests() => Directory.CreateDirectory(_userDir);
    public void Dispose() { try { Directory.Delete(_userDir, recursive: true); } catch { } }

    [Fact]
    public void LoadAll_ContainsAllBuiltInRuleIds()
    {
        var (rules, errors) = RuleLoader.LoadAll(_userDir);
        Assert.Empty(errors);

        var ids = rules.Select(r => r.Rule.Id).OrderBy(x => x).ToArray();
        Assert.Contains("user.temp", ids);
        Assert.Contains("system.temp", ids);
        Assert.Contains("windows.update.cache", ids);
        Assert.Contains("explorer.thumbnail.cache", ids);
        Assert.Contains("system.crash.dumps", ids);
        Assert.Contains("browser.cache", ids);
        Assert.Contains("user.old.logs", ids);
        // 扩充的软件清理库（阶段 6.1.4）
        Assert.Contains("chat.discord.cache", ids);
        Assert.Contains("dev.vscode.cache", ids);
        Assert.Contains("dev.jetbrains.cache", ids);
        Assert.Contains("media.netease.cache", ids);
        Assert.Contains("browser.brave.cache", ids);
        // 2026-12-17 扩充的国内常用应用规则（均为本机实测路径）
        foreach (var id in new[]
                 {
                     "chat.wechat.cache", "chat.qq.cache", "chat.wecom.cache", "office.wps.cache",
                     "office.tencentmeeting.logs", "office.yuque.cache", "other.baidunetdisk.cache",
                     "other.baidutranslate.cache", "browser.quark.cache", "media.ximalaya.cache",
                     "game.wegame.cache",
                 })
            Assert.Contains(id, ids);
        Assert.Equal(42, rules.Count);   // 31 条基础规则 + 11 条国内常用应用规则
        Assert.All(rules, r => Assert.Equal(RuleSource.BuiltIn, r.Source));
    }

    [Fact]
    public void LoadAll_NullLocationInUserRule_ReportsErrorAndKeepsLoadingOthers()
    {
        // A malformed user rule must never crash app startup (CleanViewModel field init).
        File.WriteAllText(Path.Combine(_userDir, "bad-null-location.json"),
            """{"id":"user.bad","name":"bad","description":"bad","risk":"safe","locations":[null]}""");

        var (rules, errors) = RuleLoader.LoadAll(_userDir);

        Assert.Contains(errors, e => e.Contains("bad-null-location.json"));
        Assert.DoesNotContain(rules, r => r.Rule.Id == "user.bad");
        Assert.Contains("user.temp", rules.Select(r => r.Rule.Id));
    }

    [Fact]
    public void LoadAll_UserRuleWithParentTraversalMatch_IsRejected()
    {
        File.WriteAllText(Path.Combine(_userDir, "escape.json"),
            """{"id":"user.escape","name":"escape","description":"escape","risk":"safe","locations":[{"root":"%LOCALAPPDATA%","match":"../../.."}]}""");

        var (rules, errors) = RuleLoader.LoadAll(_userDir);

        Assert.Contains(errors, e => e.Contains("escape.json"));
        Assert.DoesNotContain(rules, r => r.Rule.Id == "user.escape");
    }

    [Fact]
    public void LoadAll_UserRuleOverridesBuiltInBySameId()
    {
        var custom = """{"id":"user.temp","name":"自定义临时","description":"覆盖内置","risk":"safe","locations":[{"root":"%TEMP%","match":""}]}""";
        File.WriteAllText(Path.Combine(_userDir, "override.json"), custom);

        var (rules, _) = RuleLoader.LoadAll(_userDir);
        var userTemp = rules.Single(r => r.Rule.Id == "user.temp");
        Assert.Equal(RuleSource.User, userTemp.Source);
        Assert.Equal("自定义临时", userTemp.Rule.Name);
    }

    [Fact]
    public void LoadAll_BrokenUserRule_SkippedWithError()
    {
        File.WriteAllText(Path.Combine(_userDir, "broken.json"), "{ not json !!");
        var (rules, errors) = RuleLoader.LoadAll(_userDir);
        Assert.Single(errors);
        Assert.Equal(42, rules.Count);   // 内置规则不受损坏的用户规则影响
    }

    [Fact]
    public void LoadAll_UserRuleWithAbsoluteRoot_Allowed()
    {
        var ok = """{"id":"x.y","name":"用户规则","description":"允许绝对路径","risk":"safe","locations":[{"root":"D:\\MyApps","match":"Cache"}]}""";
        File.WriteAllText(Path.Combine(_userDir, "ok.json"), ok);
        var (rules, errors) = RuleLoader.LoadAll(_userDir);
        Assert.True(errors.Count == 0, string.Join(" | ", errors));
        Assert.Contains(rules, r => r.Rule.Id == "x.y" && r.Source == RuleSource.User);
    }

    [Fact]
    public void LoadAll_BuiltInRulesCarryCategoryMetadata()
    {
        var (rules, errors) = RuleLoader.LoadAll(_userDir);
        Assert.Empty(errors);

        var browser = rules.Single(r => r.Rule.Id == "browser.cache");
        Assert.Equal(DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.Browser, browser.Rule.Category);
        Assert.Equal("Edge / Chrome / Firefox", browser.Rule.AppName);
        Assert.False(string.IsNullOrEmpty(browser.Rule.Icon));
        Assert.False(string.IsNullOrEmpty(browser.Rule.LastVerified));

        var temp = rules.Single(r => r.Rule.Id == "user.temp");
        Assert.Equal(DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.System, temp.Rule.Category);
        Assert.Equal("Windows", temp.Rule.AppName);

        var logs = rules.Single(r => r.Rule.Id == "user.old.logs");
        Assert.Equal(DiskAnalyzer.Services.Cleaning.Rules.RuleCategory.Other, logs.Rule.Category);
    }

    [Fact]
    public void DiskCleanerService_AggregatesRuleAndSpecialCleaners()
    {
        var svc = new DiskAnalyzer.Services.Cleaning.DiskCleanerService(_userDir);
        Assert.Empty(svc.LoadErrors);
        Assert.Equal(44, svc.Cleaners.Count);  // 42 条内置规则 + 回收站 + 卸载残留

        Assert.Contains(svc.Cleaners, c => c is DiskAnalyzer.Services.Cleaning.Rules.RuleBasedCleaner rc && rc.Rule.Id == "browser.cache");
        Assert.Contains(svc.Cleaners, c => c.Name == "回收站");
        Assert.Contains(svc.Cleaners, c => c.Name == "卸载残留目录");
    }
}
