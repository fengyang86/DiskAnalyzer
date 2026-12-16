using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using DiskAnalyzer.Cli;
using Xunit;

namespace DiskAnalyzer.Tests;

/// <summary>CLI 命令：参数解析、文本/JSON 输出、退出码与清理确认语义。</summary>
public class CliCommandTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "DiskAnalyzer.Cli." + Guid.NewGuid().ToString("N"));

    public CliCommandTests() => Directory.CreateDirectory(_root);
    public void Dispose() { try { Directory.Delete(_root, true); } catch { } }

    private static async Task<(int Code, string Out, string Err)> RunAsync(params string[] args)
    {
        var o = new StringWriter();
        var e = new StringWriter();
        var code = await CliCommands.RunAsync(args, o, e);
        return (code, o.ToString(), e.ToString());
    }

    private string CreateDataDir(int sizeA = 1000, int sizeB = 2)
    {
        var data = Path.Combine(_root, "data-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(data, "a"));
        Directory.CreateDirectory(Path.Combine(data, "b"));
        File.WriteAllText(Path.Combine(data, "a", "big.bin"), new string('x', sizeA));
        File.WriteAllText(Path.Combine(data, "b", "small.bin"), new string('y', sizeB));
        return data;
    }

    private string CreateRulesDir(string targetDir, string id = "test.cli")
    {
        var rules = Path.Combine(_root, "rules-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(rules);
        var rule = new
        {
            id,
            name = "CLI 测试规则",
            description = "临时测试规则",
            risk = "safe",
            category = "other",
            locations = new[] { new { root = targetDir, match = "" } },
        };
        File.WriteAllText(Path.Combine(rules, id + ".json"), JsonSerializer.Serialize(rule));
        return rules;
    }

    [Fact]
    public async Task Help_ReturnsZeroAndListsCommands()
    {
        var (code, stdout, _) = await RunAsync("--help");
        Assert.Equal(CliCommands.ExitOk, code);
        Assert.Contains("--scan", stdout);
        Assert.Contains("--clean", stdout);
        Assert.Contains("--list-rules", stdout);
    }

    [Fact]
    public async Task Scan_Json_ReturnsStructuredResult()
    {
        var data = CreateDataDir();
        var (code, stdout, _) = await RunAsync("--scan", data, "--json", "--top", "2");
        Assert.Equal(CliCommands.ExitOk, code);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal(data, root.GetProperty("path").GetString());
        Assert.Equal(1002, root.GetProperty("totalBytes").GetInt64());
        Assert.Equal(2, root.GetProperty("fileCount").GetInt32());
        Assert.Equal(2, root.GetProperty("directoryCount").GetInt32());
        var dirs = root.GetProperty("directories");
        Assert.Equal(2, dirs.GetArrayLength());
        Assert.True(dirs[0].GetProperty("sizeBytes").GetInt64() >= dirs[1].GetProperty("sizeBytes").GetInt64());
    }

    [Fact]
    public async Task Scan_Text_ContainsTotals()
    {
        var data = CreateDataDir();
        var (code, stdout, _) = await RunAsync("--scan", data);
        Assert.Equal(CliCommands.ExitOk, code);
        Assert.Contains("磁盘分析", stdout);
        Assert.Contains("文件数：2", stdout);
        Assert.Contains("文件夹数：2", stdout);
    }

    [Fact]
    public async Task Scan_Nonexistent_ReturnsError()
    {
        var missing = Path.Combine(_root, "no-such-dir");
        var (code, _, stderr) = await RunAsync("--scan", missing);
        Assert.Equal(CliCommands.ExitError, code);
        Assert.Contains("不存在", stderr);
    }

    [Fact]
    public async Task ListRules_Json_ContainsTrustBadges()
    {
        var (code, stdout, _) = await RunAsync("--list-rules", "--json");
        Assert.Equal(CliCommands.ExitOk, code);

        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.Equal(31, root.GetProperty("count").GetInt32());
        Assert.Equal(0, root.GetProperty("loadErrors").GetArrayLength());

        var rules = root.GetProperty("rules").EnumerateArray().ToList();
        Assert.Contains(rules, r => r.GetProperty("trustBadge").GetString()!.Contains("已实测"));
        Assert.Contains(rules, r => r.GetProperty("trustBadge").GetString()!.Contains("未实测"));
    }

    [Fact]
    public async Task ListRules_CategoryFilter_OnlyBrowser()
    {
        var (code, stdout, _) = await RunAsync("--list-rules", "--category", "browser", "--json");
        Assert.Equal(CliCommands.ExitOk, code);
        using var doc = JsonDocument.Parse(stdout);
        var rules = doc.RootElement.GetProperty("rules").EnumerateArray().ToList();
        Assert.NotEmpty(rules);
        Assert.All(rules, r => Assert.Equal("浏览器", r.GetProperty("categoryName").GetString()));
    }

    [Fact]
    public async Task Clean_WithoutConfirm_ReturnsNeedConfirm_AndKeepsFile()
    {
        var data = CreateDataDir();
        var rules = CreateRulesDir(data);
        var victim = Path.Combine(data, "a", "big.bin");

        var (code, stdout, _) = await RunAsync("--clean", "test.cli", "--rules-dir", rules);
        Assert.Equal(CliCommands.ExitNeedConfirm, code);
        Assert.Contains("未执行任何删除", stdout);
        Assert.True(File.Exists(victim));
    }

    [Fact]
    public async Task Clean_WithConfirm_DeletesAndReportsJson()
    {
        var data = CreateDataDir();
        var rules = CreateRulesDir(data);
        var victim = Path.Combine(data, "a", "big.bin");

        var (code, stdout, _) = await RunAsync("--clean", "test.cli", "--rules-dir", rules, "--confirm", "--json");
        Assert.Equal(CliCommands.ExitOk, code);
        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("executed").GetBoolean());
        Assert.Equal(2, root.GetProperty("itemsProcessed").GetInt32());
        Assert.Equal(0, root.GetProperty("itemsFailed").GetInt32());
        Assert.False(File.Exists(victim));
    }

    [Fact]
    public async Task ScanGarbage_WithRulesDir_Json_ReportsReclaimable()
    {
        var data = CreateDataDir();
        var rules = CreateRulesDir(data);

        var (code, stdout, _) = await RunAsync("--scan-garbage", "--rules", "test.cli", "--rules-dir", rules, "--json");
        Assert.Equal(CliCommands.ExitOk, code);
        using var doc = JsonDocument.Parse(stdout);
        var root = doc.RootElement;
        Assert.True(root.GetProperty("totalBytes").GetInt64() > 0);
        var entries = root.GetProperty("entries").EnumerateArray().ToList();
        Assert.Contains(entries, e => e.GetProperty("id").GetString() == "test.cli");
    }

    [Fact]
    public async Task Clean_UnknownRule_ReturnsError()
    {
        var rules = Path.Combine(_root, "empty-rules");
        Directory.CreateDirectory(rules);
        var (code, _, stderr) = await RunAsync("--clean", "no.such.rule", "--rules-dir", rules);
        Assert.Equal(CliCommands.ExitError, code);
        Assert.Contains("没有匹配", stderr);
    }

    [Fact]
    public async Task UnknownArgument_ReturnsError()
    {
        var (code, _, stderr) = await RunAsync("--nope");
        Assert.Equal(CliCommands.ExitError, code);
        Assert.Contains("未知参数", stderr);
    }
}
