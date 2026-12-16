using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Mcp;
using Xunit;

namespace DiskAnalyzer.Tests;

/// <summary>MCP 工具层：只读工具正确性 + 清理必须显式确认。</summary>
public class McpToolTests
{
    [Fact]
    public void ListCleanRules_ShowsTrustBadges()
    {
        var text = DiskTools.ListCleanRules(null);
        Assert.Contains("清理规则库", text);
        Assert.Contains("✅ 已实测", text);   // 本机实测过的规则
        Assert.Contains("⚠️ 未实测", text);  // 诚实标注未安装软件的规则
    }

    [Fact]
    public void ListCleanRules_FiltersByCategory()
    {
        var text = DiskTools.ListCleanRules("browser");
        Assert.Contains("浏览器缓存", text);
        Assert.DoesNotContain("用户临时文件", text);
    }

    [Fact]
    public void ListCleanRules_InvalidCategory_ReturnsAll()
    {
        var text = DiskTools.ListCleanRules("nonexistent-category");
        Assert.Contains("用户临时文件", text);
    }

    [Fact]
    public async Task CleanGarbage_WithoutConfirm_DoesNotDelete()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DiskAnalyzer.Mcp." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "keep.txt");
        File.WriteAllText(file, "important");
        try
        {
            // 未确认 → 只返回预览，文件必须还在
            var text = await DiskTools.CleanGarbage("user.temp", confirm: false, CancellationToken.None);
            Assert.Contains("未执行任何删除", text);
            Assert.True(File.Exists(file));
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task AnalyzeDisk_TempDir_ReportsTotals()
    {
        var dir = Path.Combine(Path.GetTempPath(), "DiskAnalyzer.Analyze." + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(dir, "a"));
        Directory.CreateDirectory(Path.Combine(dir, "b"));
        File.WriteAllText(Path.Combine(dir, "a", "x.bin"), new string('x', 100));
        File.WriteAllText(Path.Combine(dir, "b", "y.bin"), new string('y', 10));
        try
        {
            var text = await DiskTools.AnalyzeDisk(dir, 5, CancellationToken.None);
            Assert.Contains("磁盘分析", text);
            Assert.Contains("文件数：2", text);
            Assert.Contains("文件夹数：2", text);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
    }

    [Fact]
    public async Task AnalyzeDisk_NonexistentPath_ReturnsError()
    {
        var text = await DiskTools.AnalyzeDisk("Z:/definitely/not/here", 5, CancellationToken.None);
        Assert.Contains("不存在", text);
    }
}
