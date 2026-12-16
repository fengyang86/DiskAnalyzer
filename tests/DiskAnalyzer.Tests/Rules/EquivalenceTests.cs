using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;
using Xunit;

namespace DiskAnalyzer.Tests.Rules;

/// <summary>
/// 等价性回归：规则驱动实现（RuleBasedCleaner）与基类实现（CleanerBase 扫描语义）
/// 在同一 fixture 下应产出相同的 Items 路径集合与大小。
/// 规则即内置 7 条规则语义的直译；fixture 模拟各清理器的目标目录结构。
/// </summary>
public class EquivalenceTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "DiskAnalyzer.Equiv." + Guid.NewGuid().ToString("N"));
    public EquivalenceTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, recursive: true); } catch { } }

    private string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

    /// <summary>模拟旧式 CleanerBase 子类：CollectRoots 返回固定根，MatchesFile 可自定义。</summary>
    private sealed class LegacyLikeCleaner : CleanerBase
    {
        private readonly List<string> _roots;
        private readonly Func<string, bool> _match;
        public LegacyLikeCleaner(IEnumerable<string> roots, Func<string, bool>? match = null)
        { _roots = roots.ToList(); _match = match ?? (_ => true); }
        public override string Name => "legacy";
        public override string Description => "";
        public override RiskLevel Risk => RiskLevel.Safe;
        protected override IEnumerable<string> CollectRoots() => _roots;
        protected override bool MatchesFile(string fullPath) => _match(fullPath);
    }

    private static RuleBasedCleaner RuleCleaner(string root, string match, Filter? filter = null) => new(new CleanRule
    {
        Id = "eq.x", Name = "eq", Description = "eq", Risk = RiskLevel.Safe,
        Locations = new List<LocationRule> { new() { Root = root, Match = match, Filter = filter } },
    });

    private static async Task<(string[] Paths, long Size)> Snapshot(ICleaner c)
    {
        await c.ScanAsync(CancellationToken.None);
        return (c.Items.Select(i => i.Path).OrderBy(x => x).ToArray(), c.ReclaimableSize);
    }

    private async Task AssertEquivalent(ICleaner ruleCleaner, ICleaner legacyCleaner)
    {
        var (rulePaths, ruleSize) = await Snapshot(ruleCleaner);
        var (legacyPaths, legacySize) = await Snapshot(legacyCleaner);
        var rel = (string p) => Path.GetRelativePath(_root, p).Replace('\\', '/');
        Assert.Equal(legacyPaths.Select(rel), rulePaths.Select(rel));
        Assert.Equal(legacySize, ruleSize);
    }

    [Fact]
    public async Task UserTemp_Equivalent()
    {
        File.WriteAllText(P("a.tmp"), "x");
        Directory.CreateDirectory(P("sub"));
        File.WriteAllText(P("sub", "b.bin"), "yy");
        Directory.CreateDirectory(P("empty"));

        var rule = RuleCleaner(_root, "", null);
        var legacy = new LegacyLikeCleaner(new[] { _root });
        await AssertEquivalent(rule, legacy);
    }

    [Fact]
    public async Task SystemTemp_Equivalent()
    {
        Directory.CreateDirectory(P("win", "Temp"));
        File.WriteAllText(P("win", "Temp", "x.tmp"), "z");
        Directory.CreateDirectory(P("win", "Temp", "emptydir"));

        var rule = RuleCleaner(_root, "win/Temp", null);
        var legacy = new LegacyLikeCleaner(new[] { P("win", "Temp") });
        await AssertEquivalent(rule, legacy);
    }

    [Fact]
    public async Task WindowsUpdateCache_Equivalent()
    {
        Directory.CreateDirectory(P("win", "SoftwareDistribution", "Download"));
        File.WriteAllText(P("win", "SoftwareDistribution", "Download", "u.cab"), "x");

        var rule = RuleCleaner(_root, "win/SoftwareDistribution/Download", null);
        var legacy = new LegacyLikeCleaner(new[] { P("win", "SoftwareDistribution", "Download") });
        await AssertEquivalent(rule, legacy);
    }

    [Fact]
    public async Task ThumbnailCache_Equivalent()
    {
        Directory.CreateDirectory(P("local", "Microsoft", "Windows", "Explorer"));
        File.WriteAllText(P("local", "Microsoft", "Windows", "Explorer", "thumbcache_1.db"), "x");
        File.WriteAllText(P("local", "Microsoft", "Windows", "Explorer", "iconcache_2.db"), "y");
        File.WriteAllText(P("local", "Microsoft", "Windows", "Explorer", "other.txt"), "z");

        var filter = new Filter { NamePrefixes = new[] { "thumbcache_", "iconcache_" } };
        var rule = RuleCleaner(_root, "local/Microsoft/Windows/Explorer", filter);
        var legacy = new LegacyLikeCleaner(new[] { P("local", "Microsoft", "Windows", "Explorer") },
            p => Path.GetFileName(p).StartsWith("thumbcache_", StringComparison.OrdinalIgnoreCase)
              || Path.GetFileName(p).StartsWith("iconcache_", StringComparison.OrdinalIgnoreCase));
        await AssertEquivalent(rule, legacy);
    }

    [Fact]
    public async Task CrashDumps_Equivalent()
    {
        Directory.CreateDirectory(P("local", "CrashDumps"));
        Directory.CreateDirectory(P("local", "Microsoft", "Windows", "WER"));
        File.WriteAllText(P("local", "CrashDumps", "a.dmp"), "x");
        File.WriteAllText(P("local", "CrashDumps", "b.txt"), "y");
        File.WriteAllText(P("local", "Microsoft", "Windows", "WER", "c.dmp"), "z");
        File.WriteAllText(P("local", "Microsoft", "Windows", "WER", "d.log"), "w");

        var filter = new Filter { Extensions = new[] { ".dmp" } };
        var rule = new RuleBasedCleaner(new CleanRule
        {
            Id = "eq.x", Name = "eq", Description = "eq", Risk = RiskLevel.Safe,
            Locations = new List<LocationRule>
            {
                new() { Root = _root, Match = "local/CrashDumps", Filter = filter },
                new() { Root = _root, Match = "local/Microsoft/Windows/WER", Filter = filter },
            },
        });
        var legacy = new LegacyLikeCleaner(new[]
        {
            P("local", "CrashDumps"), P("local", "Microsoft", "Windows", "WER"),
        }, p => p.EndsWith(".dmp", StringComparison.OrdinalIgnoreCase));
        await AssertEquivalent(rule, legacy);
    }

    [Fact]
    public async Task BrowserCache_Equivalent()
    {
        foreach (var profile in new[] { "Default", "Profile 1", "Profile 2", "System Profile" })
            foreach (var sub in new[] { "Cache", "Code Cache", "GPUCache" })
                Directory.CreateDirectory(P("local", "Google", "Chrome", "User Data", profile, sub));
        Directory.CreateDirectory(P("local", "Google", "Chrome", "User Data", "Default", "History"));
        File.WriteAllText(P("local", "Google", "Chrome", "User Data", "Default", "Cache", "f1"), "x");
        File.WriteAllText(P("local", "Google", "Chrome", "User Data", "Default", "History", "h"), "y");

        var match = "local/Google/Chrome/User Data/{Default,Profile*}/{Cache,Code Cache,GPUCache}";
        var rule = RuleCleaner(_root, match, null);

        // 旧实现：枚举 profile 目录（Default/Profile*），收集其下的 Cache/Code Cache/GPUCache
        var legacyRoot = P("local", "Google", "Chrome", "User Data");
        var legacyRoots = new List<string>();
        foreach (var profile in Directory.EnumerateDirectories(legacyRoot))
        {
            var name = Path.GetFileName(profile);
            if (!name.StartsWith("Profile") && name != "Default") continue;
            foreach (var sub in new[] { "Cache", "Code Cache", "GPUCache" })
            {
                var p = Path.Combine(profile, sub);
                if (Directory.Exists(p)) legacyRoots.Add(p);
            }
        }
        var legacy = new LegacyLikeCleaner(legacyRoots);
        await AssertEquivalent(rule, legacy);
    }

    [Fact]
    public async Task OldLogs_Equivalent()
    {
        Directory.CreateDirectory(P("local", "app"));
        var old1 = P("local", "old1.log");
        var old2 = P("local", "app", "old2.log");
        var fresh = P("local", "fresh.log");
        File.WriteAllText(old1, "x");
        File.WriteAllText(old2, "y");
        File.WriteAllText(fresh, "z");
        File.SetLastWriteTime(old1, DateTime.Now.AddDays(-10));
        File.SetLastWriteTime(old2, DateTime.Now.AddDays(-20));

        var filter = new Filter { Extensions = new[] { ".log" }, MinAgeDays = 7 };
        var rule = RuleCleaner(_root, "", filter);
        var legacy = new LegacyLikeCleaner(new[] { _root }, p =>
        {
            if (!p.EndsWith(".log", StringComparison.OrdinalIgnoreCase)) return false;
            try { return File.GetLastWriteTime(p) < DateTime.Now.AddDays(-7); }
            catch { return false; }
        });
        await AssertEquivalent(rule, legacy);
    }
}
