using System;
using System.IO;
using System.Linq;
using DiskAnalyzer.Localization;
using Xunit;

namespace DiskAnalyzer.Tests;

public class LocalizationTests
{
    [Fact]
    public void Translate_EnglishCatalog_WorksAndFallsBackToSourceForUnknownKeys()
    {
        Assert.Equal("Space Analysis", Loc.Translate("空间分析", "en"));
        Assert.Equal("Junk Cleanup", Loc.Translate("垃圾清理", "en"));
        Assert.Equal("Folder", Loc.Translate("文件夹", "en"));
        Assert.Equal("Folders", Loc.Translate("文件夹|plural", "en"));
        // Missing keys must fall back to the source text (never blank / never throw).
        Assert.Equal("未翻译的测试文本", Loc.Translate("未翻译的测试文本", "en"));
        Assert.Equal("", Loc.Translate("", "en"));
        Assert.Equal("", Loc.Translate(null, "en"));
    }

    [Fact]
    public void Translate_Chinese_ReturnsSourceUnchanged()
    {
        Assert.Equal("空间分析", Loc.Translate("空间分析", "zh-CN"));
        Assert.Equal("文件夹", Loc.Translate("文件夹", "zh-CN"));
    }

    [Theory]
    [InlineData("zh", "zh-CN")]
    [InlineData("zh-Hans", "zh-CN")]
    [InlineData("zh_CN", "zh-CN")]
    [InlineData("en", "en")]
    [InlineData("en-US", "en")]
    [InlineData("EN_gb", "en")]
    [InlineData(null, "zh-CN")]
    [InlineData("", "zh-CN")]
    [InlineData("fr-FR", "zh-CN")]
    public void NormalizeLanguage_HandlesAliasesAndUnknowns(string? raw, string expected)
    {
        Assert.Equal(expected, Loc.NormalizeLanguage(raw));
    }

    [Fact]
    public void EmbeddedFragments_AreLoadable_AndEnglishCatalogCoversAllAreas()
    {
        var names = Loc.EmbeddedFragmentNames;
        Assert.Contains(names, n => n.StartsWith("DiskAnalyzer.Localization.en.", StringComparison.Ordinal));

        var en = Loc.LoadCatalog("en");
        // All language fragments must parse (Loc ignores a broken fragment silently, so assert a
        // healthy size and key coverage across each area's catalog instead of just "not empty").
        Assert.True(en.Count > 250, $"expected the merged English catalog to be substantial, got {en.Count}");

        // shell
        Assert.Equal("Space Analysis", en["空间分析"]);
        Assert.Equal("Folders", en["文件夹|plural"]);
        // rules (rule content + categories + verification badge)
        Assert.True(en.Any(kv => kv.Key.Contains("浏览器缓存")), "rule content translations missing");
        Assert.True(en.ContainsKey("浏览器") || en.ContainsKey("系统"));
        // clean
        Assert.True(en.ContainsKey("扫描垃圾") || en.ContainsKey("可释放"));
        // assistant
        Assert.True(en.ContainsKey("本地体检") || en.ContainsKey("问问磁盘的事"));
        // assistant / core / clean values must not be empty
        Assert.All(en, kv =>
        {
            Assert.False(string.IsNullOrWhiteSpace(kv.Key));
            Assert.False(string.IsNullOrWhiteSpace(kv.Value));
        });
    }

    [Fact]
    public void TrContext_DefaultTestLanguageReturnsSource()
    {
        // Unit tests run with the default zh-CN language (Loc.Initialize is only called by Program.Main).
        Assert.Equal("文件夹", Loc.T("文件夹", "plural"));
        Assert.Equal("空间分析", Loc.T("空间分析"));
        Assert.Equal("", Loc.T(""));
    }

    [Fact]
    public void AppPreferences_RoundTripsLanguage_UsingIsolatedPath()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DiskAnalyzer.Prefs." + Guid.NewGuid().ToString("N"));
        var path = Path.Combine(dir, "settings.json");
        try
        {
            Assert.Equal("", AppPreferences.Load(path).Language);
            AppPreferences.Save(new AppPreferences { Language = "en" }, path);
            Assert.Equal("en", AppPreferences.Load(path).Language);
            // Corrupt files fall back to defaults instead of throwing.
            File.WriteAllText(path, "{ not json");
            Assert.Equal("", AppPreferences.Load(path).Language);
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
        }
    }
}