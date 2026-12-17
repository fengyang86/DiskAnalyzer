using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;
using Xunit;

namespace DiskAnalyzer.Tests.Rules;

/// <summary>
/// 国内常用应用规则（2026-12-17 增加）：验证元数据、可信度，以及匹配模式只命中缓存/日志，
/// 不触碰聊天数据、Local Storage/IndexedDB、文档备份等用户数据。
/// </summary>
public class DomesticRulesTests : IDisposable
{
    private readonly string _userDir = Path.Combine(Path.GetTempPath(),
        "DiskAnalyzer.DomesticRules." + Guid.NewGuid().ToString("N"));

    public DomesticRulesTests() => Directory.CreateDirectory(_userDir);
    public void Dispose() { try { Directory.Delete(_userDir, recursive: true); } catch { } }

    private static readonly Dictionary<string, (RuleCategory Category, RiskLevel Risk)> Expected = new()
    {
        ["chat.wechat.cache"] = (RuleCategory.Chat, RiskLevel.Caution),
        ["chat.qq.cache"] = (RuleCategory.Chat, RiskLevel.Caution),
        ["chat.wecom.cache"] = (RuleCategory.Chat, RiskLevel.Caution),
        ["office.wps.cache"] = (RuleCategory.Office, RiskLevel.Caution),
        ["office.tencentmeeting.logs"] = (RuleCategory.Office, RiskLevel.Caution),
        ["office.yuque.cache"] = (RuleCategory.Office, RiskLevel.Safe),
        ["other.baidunetdisk.cache"] = (RuleCategory.Other, RiskLevel.Safe),
        ["other.baidutranslate.cache"] = (RuleCategory.Other, RiskLevel.Safe),
        ["browser.quark.cache"] = (RuleCategory.Browser, RiskLevel.Safe),
        ["media.ximalaya.cache"] = (RuleCategory.Media, RiskLevel.Safe),
        ["game.wegame.cache"] = (RuleCategory.Game, RiskLevel.Caution),
    };

    private static CleanRule Load(string id)
    {
        var dir = Path.Combine(Path.GetTempPath(), "DiskAnalyzer.DomesticRules.Load." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        try
        {
            var (rules, errors) = RuleLoader.LoadAll(dir);
            Assert.Empty(errors);
            return rules.Single(r => r.Rule.Id == id).Rule;
        }
        finally { try { Directory.Delete(dir, recursive: true); } catch { } }
    }

    private static bool Matches(CleanRule rule, string relativePath)
        => rule.Locations.Any(l => GlobMatcher.IsMatch(l.Match, relativePath));

    [Fact]
    public void NewDomesticRules_AreOfficialVerified_WithMetadata()
    {
        var (rules, errors) = RuleLoader.LoadAll(_userDir);
        Assert.Empty(errors);

        foreach (var (id, (category, risk)) in Expected)
        {
            var rule = rules.Single(r => r.Rule.Id == id).Rule;
            Assert.Equal(category, rule.Category);
            Assert.Equal(risk, rule.Risk);
            Assert.Equal(VerificationLevel.OfficialVerified, rule.Verification);
            Assert.Equal("2026-12-17", rule.LastVerified);
            Assert.Equal("Windows 11", rule.VerifiedEnvironment);
            Assert.False(rule.RequiresElevation);
            Assert.NotEmpty(rule.Locations);
            Assert.False(string.IsNullOrWhiteSpace(rule.Description));
            Assert.NotNull(rule.Impact);
            Assert.False(string.IsNullOrWhiteSpace(rule.Impact!.After));
        }
    }

    [Fact]
    public void NewDomesticRules_NeverTargetUserDataFolders()
    {
        // 绝不能被内置规则匹配到的敏感目录/关键词（聊天记录、登录态、IndexedDB、备份等）。
        var forbidden = new[]
        {
            "Local Storage", "IndexedDB", "Session Storage", "Network", "Cookies", "WebStorage",
            "xwechat_files", "WeChat Files", "FileStorage", "MsgAttach", "All Users",
            "office6/backup", "kccsdkbak", "Tencent Files", "downloads", "Download",
        };

        foreach (var id in Expected.Keys)
        {
            var rule = Load(id);
            foreach (var loc in rule.Locations)
            {
                foreach (var bad in forbidden)
                {
                    // 允许 “apollo/download/cache_idx” 这类纯缓存目录：只检查规则是否直接指向敏感目录本身。
                    var pattern = loc.Match;
                    Assert.False(
                        pattern.Equals(bad, StringComparison.OrdinalIgnoreCase)
                        || pattern.EndsWith("/" + bad, StringComparison.OrdinalIgnoreCase)
                        || pattern.Contains("/" + bad + "/", StringComparison.OrdinalIgnoreCase),
                        $"{id} 的匹配模式 '{pattern}' 不应包含敏感目录 '{bad}'");
                }
            }
        }
    }

    [Fact]
    public void Patterns_MatchCachesAndLogs_ButNotSensitiveSiblings()
    {
        var wechat = Load("chat.wechat.cache");
        Assert.True(Matches(wechat, "Tencent/xwechat/log"));
        Assert.True(Matches(wechat, "Tencent/xwechat/radium/web/profiles/multitab/Cache"));
        Assert.True(Matches(wechat, "Tencent/xwechat/radium/web/profiles/web_shell/GPUCache"));
        Assert.False(Matches(wechat, "Tencent/xwechat/login"));
        Assert.False(Matches(wechat, "Tencent/xwechat/radium/web/profiles/multitab/Local Storage"));
        // 插件缓存由单独的 chat.wechat.plugin 规则负责，不在此规则重复。
        Assert.False(Matches(wechat, "Tencent/WeChat/XPlugin"));

        var qq = Load("chat.qq.cache");
        Assert.True(Matches(qq, "QQ/Partitions/qq-browser-1689671804/Cache"));
        Assert.True(Matches(qq, "QQ/Partitions/qq-browser-tab/Code Cache"));
        Assert.True(Matches(qq, "QQ/Partitions/qqnt_9210/GPUCache"));
        Assert.True(Matches(qq, "QQ/log"));
        Assert.False(Matches(qq, "QQ/Partitions/qq-browser-1689671804/Local Storage"));
        Assert.False(Matches(qq, "QQ/Partitions/qq-browser-1689671804/IndexedDB"));
        Assert.False(Matches(qq, "QQ/Network"));

        var wps = Load("office.wps.cache");
        Assert.True(Matches(wps, "kingsoft/office6/cache"));
        Assert.True(Matches(wps, "kingsoft/office6/photo/cache"));
        Assert.True(Matches(wps, "kingsoft/office6/log"));
        Assert.False(Matches(wps, "kingsoft/office6/backup"));
        Assert.False(Matches(wps, "kingsoft/office6/kccsdkbak"));

        var quark = Load("browser.quark.cache");
        Assert.True(Matches(quark, "Quark/User Data/Default/remote_resource_cache"));
        Assert.True(Matches(quark, "Quark/User Data/Default/Cache"));
        Assert.True(Matches(quark, "Quark/User Data/GrShaderCache"));
        Assert.False(Matches(quark, "Quark/User Data/Default/Local Storage"));
        Assert.False(Matches(quark, "Quark/User Data/Default/Network"));

        var wegame = Load("game.wegame.cache");
        Assert.True(Matches(wegame, "Tencent/WeGame/qbcore109/cache/qbcore_cache_browser.exe_130005/Cache"));
        Assert.True(Matches(wegame, "Tencent/WeGame/qbcore109/cache/qbcore_cache_browser.exe_130005/Code Cache"));
        Assert.False(Matches(wegame, "Tencent/WeGame/qbcore109/cache/qbcore_cache_browser.exe_130005/IndexedDB"));
        Assert.False(Matches(wegame, "Tencent/WeGame/qbcore109/cache/qbcore_cache_browser.exe_130005/Local Storage"));
        Assert.False(Matches(wegame, "Tencent/WeGame/qbcore109/cache/qbcore_cache_browser.exe_130005/Network"));

        var baidu = Load("other.baidunetdisk.cache");
        Assert.True(Matches(baidu, "baidunetdisk/Cache"));
        Assert.True(Matches(baidu, "baidunetdisk/Code Cache"));
        Assert.False(Matches(baidu, "baidunetdisk/Local Storage"));
        Assert.False(Matches(baidu, "baidunetdisk/Network"));

        var meeting = Load("office.tencentmeeting.logs");
        Assert.True(Matches(meeting, "Tencent/WeMeet/Global/Logs"));
        Assert.True(Matches(meeting, "Tencent/WeMeet/Global/Data/WebkitCacheData/3_cache_123/GrShaderCache"));
        Assert.False(Matches(meeting, "Tencent/WeMeet/Global/Data/WebkitCacheData/3_cache_123/IndexedDB"));
    }

    [Fact]
    public async Task WeGameRule_SyntheticScan_OnlyCollectsChromiumCache_NotIndexedDb()
    {
        var root = Path.Combine(Path.GetTempPath(), "DiskAnalyzer.WeGame." + Guid.NewGuid().ToString("N"));
        var cacheDir = Path.Combine(root, "Tencent", "WeGame", "qbcore109", "cache", "profile1", "Cache");
        var indexedDir = Path.Combine(root, "Tencent", "WeGame", "qbcore109", "cache", "profile1", "IndexedDB");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(indexedDir);
        try
        {
            File.WriteAllBytes(Path.Combine(cacheDir, "data_1"), new byte[128]);
            File.WriteAllBytes(Path.Combine(indexedDir, "state.bin"), new byte[256]);

            var builtin = Load("game.wegame.cache");
            var qbcorePattern = builtin.Locations.Single(l => l.Root == "%APPDATA%").Match;
            var rule = new CleanRule
            {
                Id = "test.wegame.cache",
                Name = "test",
                Description = "test",
                Risk = RiskLevel.Caution,
                Locations = new List<LocationRule> { new() { Root = root, Match = qbcorePattern } },
            };
            var cleaner = new RuleBasedCleaner(rule);
            var total = await cleaner.ScanAsync(CancellationToken.None);

            Assert.Equal(128, total);
            var item = Assert.Single(cleaner.Items);
            Assert.EndsWith("Cache", Path.GetDirectoryName(item.Path), StringComparison.OrdinalIgnoreCase);
        }
        finally { try { Directory.Delete(root, recursive: true); } catch { } }
    }
}