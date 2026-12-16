using System.Collections.Generic;
using System.IO;
using System.Linq;
using DiskAnalyzer.Services.Cleaning.Rules;
using Xunit;

namespace DiskAnalyzer.Tests.Rules;

public class GlobMatcherTests
{
    // ---------- IsMatch ----------

    [Theory]
    [InlineData("Google/Chrome/User Data/{Default,Profile*}/{Cache,Code Cache,GPUCache}",
        "Google/Chrome/User Data/Default/Cache", true)]
    [InlineData("Google/Chrome/User Data/{Default,Profile*}/{Cache,Code Cache,GPUCache}",
        "Google/Chrome/User Data/Profile 1/Code Cache", true)]
    [InlineData("Google/Chrome/User Data/{Default,Profile*}/{Cache,Code Cache,GPUCache}",
        "Google/Chrome/User Data/System Profile/Cache", false)]
    [InlineData("Google/Chrome/User Data/{Default,Profile*}/{Cache,Code Cache,GPUCache}",
        "Google/Chrome/User Data/Default/History", false)]
    [InlineData("Mozilla/Firefox/Profiles/*/cache2", "Mozilla/Firefox/Profiles/abc123/cache2", true)]
    [InlineData("Mozilla/Firefox/Profiles/*/cache2", "Mozilla/Firefox/Profiles/abc123/cache", false)]
    [InlineData("a/b", "a/b/c", false)]           // 段数必须相等
    [InlineData("cache?", "cache2", true)]
    [InlineData("cache?", "cache", false)]
    [InlineData("cache?", "cache22", false)]      // ? 只匹配单个字符
    [InlineData("Google/Chrome/User Data/{Default,Profile*}",
        "google/chrome/user data/default", true)] // 大小写不敏感
    public void IsMatch_MatchesExpected(string pattern, string path, bool expected)
    {
        Assert.Equal(expected, GlobMatcher.IsMatch(pattern, path));
    }

    [Fact]
    public void IsMatch_NestedBraces_ExpandsAllCombinations()
    {
        Assert.True(GlobMatcher.IsMatch("x{a,{b,c}}y", "xay"));
        Assert.True(GlobMatcher.IsMatch("x{a,{b,c}}y", "xby"));
        Assert.True(GlobMatcher.IsMatch("x{a,{b,c}}y", "xcy"));
        Assert.False(GlobMatcher.IsMatch("x{a,{b,c}}y", "xdy"));
    }

    [Fact]
    public void IsMatch_EmptyPatternMatchesNothing()
    {
        Assert.False(GlobMatcher.IsMatch("", "a"));
    }

    // ---------- EnumerateDirectories ----------

    [Fact]
    public void EnumerateDirectories_ProfileGlob_FindsMatchingDirs()
    {
        using var tmp = new TempDir();
        var userData = Path.Combine(tmp.Path, "Google", "Chrome", "User Data");
        foreach (var p in new[] { "Default", "Profile 1", "Profile 2", "System Profile" })
            Directory.CreateDirectory(Path.Combine(userData, p, "Cache"));
        Directory.CreateDirectory(Path.Combine(userData, "Default", "History"));

        var found = GlobMatcher
            .EnumerateDirectories(userData, "{Default,Profile*}/Cache")
            .Select(d => Path.GetFileName(Path.GetDirectoryName(d)) + "/" + Path.GetFileName(d))
            .OrderBy(x => x)
            .ToArray();

        Assert.Equal(new[] { "Default/Cache", "Profile 1/Cache", "Profile 2/Cache" }, found);
    }

    [Fact]
    public void EnumerateDirectories_NonExistingLeaf_ReturnsNothing()
    {
        using var tmp = new TempDir();
        var root = Path.Combine(tmp.Path, "A");
        Directory.CreateDirectory(root);
        Assert.Empty(GlobMatcher.EnumerateDirectories(root, "NoSuch/Cache"));
    }

    // ---------- ValidatePattern ----------

    [Theory]
    [InlineData("", false)]
    [InlineData("a//b", false)]
    [InlineData("a/{b", false)]
    [InlineData("a/{b}/c", true)]
    [InlineData("a/*/c", true)]
    [InlineData("a/b/c", true)]
    public void ValidatePattern_ReportsSyntax(string pattern, bool valid)
    {
        if (valid) Assert.Null(GlobMatcher.ValidatePattern(pattern));
        else Assert.NotNull(GlobMatcher.ValidatePattern(pattern));
    }
}

/// <summary>临时目录辅助（实现 IDisposable，测试结束自动清理）。</summary>
public sealed class TempDir : System.IDisposable
{
    public string Path { get; } =
        System.IO.Path.Combine(System.IO.Path.GetTempPath(),
            "DiskAnalyzer.Tests." + System.Guid.NewGuid().ToString("N"));

    public TempDir() => Directory.CreateDirectory(Path);

    public void Dispose()
    {
        try { Directory.Delete(Path, recursive: true); } catch { }
    }
}
