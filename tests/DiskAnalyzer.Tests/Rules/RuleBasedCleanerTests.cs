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

public class RuleBasedCleanerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "DiskAnalyzer.Cleaner." + Guid.NewGuid().ToString("N"));
    public RuleBasedCleanerTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

    private static RuleBasedCleaner Make(CleanRule rule) => new(rule);

    private static CleanRule Rule(string match, Filter? filter = null, bool deleteItself = false) => new()
    {
        Id = "test.x",
        Name = "测试",
        Description = "测试",
        Risk = RiskLevel.Safe,
        Locations = new List<LocationRule>
        {
            new() { Root = "ROOT_PLACEHOLDER", Match = match, Filter = filter, DeleteRootItself = deleteItself },
        },
    };

    private RuleBasedCleaner Rooted(CleanRule rule)
    {
        rule.Locations[0] = new LocationRule
        {
            Root = _root,
            Match = rule.Locations[0].Match,
            Filter = rule.Locations[0].Filter,
            DeleteRootItself = rule.Locations[0].DeleteRootItself,
        };
        return Make(rule);
    }

    private static string[] Rel(IEnumerable<CleanItem> items, string root)
        => items.Select(i => Path.GetRelativePath(root, i.Path).Replace('\\', '/')).OrderBy(x => x).ToArray();

    [Fact]
    public async Task Scan_EmptyMatch_CollectsAllFilesAndEmptyDirs()
    {
        Directory.CreateDirectory(P("empty"));
        File.WriteAllText(P("a.tmp"), "x");
        Directory.CreateDirectory(P("sub"));
        File.WriteAllText(P("sub", "b.bin"), "yy");

        var c = Rooted(Rule(""));
        // a.tmp(1B) + sub/b.bin(2B) = 3 字节；空目录计入 Items 但不计入大小
        Assert.Equal(3, await c.ScanAsync(CancellationToken.None));

        var items = c.Items.ToList();
        Assert.Equal(new[] { "a.tmp", "empty", "sub/b.bin" }, Rel(items, _root));
    }

    [Fact]
    public async Task Scan_DeleteRootItself_SingleDirectoryItem()
    {
        Directory.CreateDirectory(P("cache"));
        File.WriteAllText(P("cache", "f1"), "123");
        File.WriteAllText(P("cache", "f2"), "4567");

        var c = Rooted(Rule("cache", deleteItself: true));
        var total = await c.ScanAsync(CancellationToken.None);

        Assert.Equal(7, total);
        var item = Assert.Single(c.Items);
        Assert.True(item.IsDirectory);
        Assert.Equal(P("cache"), item.Path);
    }

    [Fact]
    public async Task Scan_ExtensionFilter_OnlyMatchingFiles()
    {
        File.WriteAllText(P("a.log"), "x");
        File.WriteAllText(P("b.txt"), "y");
        File.WriteAllText(P("c.LOG"), "z");   // 大小写不敏感

        var c = Rooted(Rule("", new Filter { Extensions = new[] { ".log" } }));
        await c.ScanAsync(CancellationToken.None);

        Assert.Equal(new[] { "a.log", "c.LOG" }, Rel(c.Items, _root));
    }

    [Fact]
    public async Task Scan_NamePrefixFilter()
    {
        File.WriteAllText(P("thumbcache_1.db"), "x");
        File.WriteAllText(P("iconcache_2.db"), "y");
        File.WriteAllText(P("other.txt"), "z");

        var c = Rooted(Rule("", new Filter { NamePrefixes = new[] { "thumbcache_", "iconcache_" } }));
        await c.ScanAsync(CancellationToken.None);

        Assert.Equal(new[] { "iconcache_2.db", "thumbcache_1.db" }, Rel(c.Items, _root));
    }

    [Fact]
    public async Task Scan_MinAgeDays_SkipsRecentFiles()
    {
        var old = P("old.log");
        var fresh = P("fresh.log");
        File.WriteAllText(old, "x");
        File.WriteAllText(fresh, "y");
        File.SetLastWriteTime(old, DateTime.Now.AddDays(-10));

        var c = Rooted(Rule("", new Filter { Extensions = new[] { ".log" }, MinAgeDays = 7 }));
        await c.ScanAsync(CancellationToken.None);

        Assert.Equal(new[] { "old.log" }, Rel(c.Items, _root));
    }

    [Fact]
    public async Task Scan_BraceGlob_MultiProfileDirs()
    {
        foreach (var profile in new[] { "Default", "Profile 1", "Profile 2", "System Profile" })
        {
            Directory.CreateDirectory(P("user", "data", profile, "Cache"));
            Directory.CreateDirectory(P("user", "data", profile, "History"));
        }
        // deleteRootItself 只收集非空目录：给匹配的 3 个 Cache 各放一个文件
        foreach (var profile in new[] { "Default", "Profile 1", "Profile 2" })
            File.WriteAllText(P("user", "data", profile, "Cache", "f"), "x");

        var c = Rooted(Rule("user/data/{Default,Profile*}/Cache", deleteItself: true));
        await c.ScanAsync(CancellationToken.None);

        var rel = Rel(c.Items, _root);
        Assert.Equal(3, rel.Length);
        Assert.Contains("user/data/Default/Cache", rel);
        Assert.Contains("user/data/Profile 1/Cache", rel);
        Assert.Contains("user/data/Profile 2/Cache", rel);
        Assert.DoesNotContain("user/data/System Profile/Cache", rel);
    }

    [Fact]
    public async Task Scan_NonexistentRoot_ReturnsZero()
    {
        var c = Rooted(Rule("no/such/dir"));
        Assert.Equal(0, await c.ScanAsync(CancellationToken.None));
        Assert.Equal(0, c.ReclaimableSize);
    }

    [Theory]
    [InlineData(RiskLevel.Safe, null, true)]
    [InlineData(RiskLevel.Caution, null, false)]
    [InlineData(RiskLevel.Dangerous, null, false)]
    [InlineData(RiskLevel.Safe, false, false)]
    [InlineData(RiskLevel.Dangerous, true, true)]
    public void EffectiveFallback_FollowsRiskAndOverride(RiskLevel risk, bool? explicitValue, bool expected)
    {
        var rule = new CleanRule
        {
            Id = "t", Name = "t", Description = "t", Risk = risk,
            AllowPermanentFallback = explicitValue,
            Locations = new List<LocationRule> { new() { Root = "%TEMP%", Match = "" } },
        };
        var c = new RuleBasedCleaner(rule);
        Assert.Equal(expected, c.Rule.EffectiveAllowPermanentFallback);
    }
}
