using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Services;
using ModelContextProtocol.Server;

namespace DiskAnalyzer.Mcp;

/// <summary>
/// MCP 工具层：只做参数绑定与 Markdown 格式化，实际逻辑复用共用的 DiskOperations 层
/// （与 CLI 共用同一实现，避免两套入口行为分叉）。
/// 设计原则：
/// 1. 读操作（分析/扫描）可自由调用；
/// 2. 删除操作必须显式 confirm=true，且只走回收站（可撤销）；
/// 3. 所有风险信息（风险等级、可信度、影响说明）原样透出，由 AI 转述给用户决策。
/// </summary>
[McpServerToolType]
public static class DiskTools
{
    [McpServerTool, Description(
        "分析指定目录的磁盘空间占用：返回总大小、文件数、以及占用最大的子目录排行。" +
        "用于回答[磁盘为什么满了]/[谁占了我的空间]之类的问题。只读操作，不删除任何文件。")]
    public static async Task<string> AnalyzeDisk(
        [Description("要分析的绝对路径，如 C:/ 或 C:/Users/me/Downloads")] string path,
        [Description("返回占用最大的前 N 个子目录，默认 10")] int topDirectories = 10,
        CancellationToken cancellationToken = default)
    {
        var (result, error) = await DiskOperations.AnalyzeDiskAsync(path, topDirectories, cancellationToken);
        if (result is null) return error!;

        var sb = new StringBuilder();
        sb.AppendLine(Loc.F("## 磁盘分析：{0}", result.Path));
        sb.AppendLine(Loc.F("- 总计：{0}", SizeFormatter.Format(result.TotalBytes)));
        sb.AppendLine(Loc.F("- 文件数：{0}", result.FileCount.ToString("N0")));
        sb.AppendLine(Loc.F("- 文件夹数：{0}", result.DirectoryCount.ToString("N0")));
        sb.AppendLine();
        sb.AppendLine(Loc.F("### 占用最大的 {0} 个子目录", result.TopDirectories.Count));
        var rank = 1;
        foreach (var d in result.TopDirectories)
        {
            sb.AppendLine(Loc.F("{0}. {1} — {2}（{3}%）", rank++, d.Path, SizeFormatter.Format(d.Size),
                d.Percent.ToString("0.0")));
        }
        return sb.ToString();
    }

    [McpServerTool, Description(
        "列出内置垃圾清理规则的清单，含风险等级、可信度（是否实测验证）、影响说明。" +
        "用于回答[能清理哪些垃圾]/[这条规则可靠吗]。只读操作。")]
    public static string ListCleanRules(
        [Description("按分类过滤：system/browser/dev/chat/media/office/game/other，留空返回全部")] string? category = null)
    {
        var (rules, loadErrors) = DiskOperations.ListRules(category);

        var sb = new StringBuilder();
        sb.AppendLine(Loc.F("## 清理规则库（共 {0} 条）", rules.Count));
        if (loadErrors.Count > 0)
            sb.AppendLine(Loc.F("⚠ 有 {0} 条规则加载失败", loadErrors.Count));

        foreach (var group in rules.GroupBy(r => r.Category))
        {
            sb.AppendLine();
            sb.AppendLine("### " + group.First().CategoryIcon + " " + group.First().CategoryName);
            foreach (var r in group.OrderBy(x => x.Id))
            {
                sb.AppendLine(Loc.F("- **{0}** ({1}) — 风险：{2}｜{3}", r.Name, r.Id, r.Risk, r.TrustBadge));
                sb.AppendLine(Loc.F("  - 软件：{0}", string.IsNullOrEmpty(r.AppName) ? "—" : r.AppName));
                sb.AppendLine(Loc.F("  - 说明：{0}", r.Description));
                if (r.After.Length > 0)
                    sb.AppendLine(Loc.F("  - 清理后：{0}", r.After));
            }
        }
        return sb.ToString();
    }

    [McpServerTool, Description(
        "扫描垃圾清理项并报告可释放空间（不删除任何文件）。" +
        "可选指定规则 id 列表（逗号分隔）；不指定则扫描所有规则。只读操作。")]
    public static async Task<string> ScanGarbage(
        [Description("规则 id，逗号分隔；留空扫描全部")] string? ruleIds = null,
        CancellationToken cancellationToken = default)
    {
        var (result, error) = await DiskOperations.ScanGarbageAsync(ruleIds, cancellationToken);
        if (result is null) return error!;

        var sb = new StringBuilder();
        sb.AppendLine(Loc.F("## 垃圾扫描结果：可释放 {0}", SizeFormatter.Format(result.TotalBytes)));
        sb.AppendLine();
        foreach (var c in result.Entries)
        {
            sb.AppendLine(Loc.F("- **{0}** — {1}（{2} 项）{3}", c.Name,
                SizeFormatter.Format(c.ReclaimableBytes), c.ItemCount, c.TrustBadge));
            foreach (var item in c.TopItems)
                sb.AppendLine("  - " + SizeFormatter.Format(item.Size) + "  " + item.Path);
            if (c.ItemCount > c.TopItems.Count)
                sb.AppendLine(Loc.F("  - … 另有 {0} 项", c.ItemCount - c.TopItems.Count));
        }
        if (result.TotalBytes <= 0) sb.AppendLine(Loc.T("没有发现可清理的内容。"));
        sb.AppendLine();
        sb.AppendLine(Loc.T("> 未删除任何文件。如需清理请调用 CleanGarbage 并显式传 confirm=true（默认进回收站，可撤销）。"));
        return sb.ToString();
    }

    [McpServerTool, Description(
        "执行垃圾清理。必须显式传 confirm=true 才会执行，否则返回预览与警告。" +
        "所有删除优先进入回收站（可撤销）；Caution/Dangerous 级项目回收失败时跳过而非永久删除。")]
    public static async Task<string> CleanGarbage(
        [Description("规则 id，逗号分隔；留空表示全部已扫描规则")] string? ruleIds = null,
        [Description("必须显式传 true 表示用户已确认清理")] bool confirm = false,
        CancellationToken cancellationToken = default)
    {
        var (result, preview, error) = await DiskOperations.CleanGarbageAsync(ruleIds, confirm, cancellationToken);
        if (error is not null) return error;

        if (!confirm)
        {
            var sb = new StringBuilder();
            sb.AppendLine(Loc.F("## 待清理预览（共 {0}）", SizeFormatter.Format(preview!.TotalBytes)));
            foreach (var t in preview.Entries)
                sb.AppendLine(Loc.F("- {0}：{1}", t.Name, SizeFormatter.Format(t.ReclaimableBytes)));
            sb.AppendLine();
            sb.AppendLine(Loc.T("⚠ 未执行任何删除。请向用户确认后再以 confirm=true 调用。"));
            return sb.ToString();
        }

        var outSb = new StringBuilder();
        outSb.AppendLine(Loc.T("## 清理完成"));
        outSb.AppendLine(Loc.F("- 释放：{0}", SizeFormatter.Format(result!.BytesFreed)));
        outSb.AppendLine(Loc.F("- 成功处理：{0} 项", result.ItemsProcessed));
        outSb.AppendLine(Loc.F("- 失败：{0} 项", result.ItemsFailed));
        if (result.FailedPaths.Count > 0)
        {
            outSb.AppendLine();
            outSb.AppendLine(Loc.T("失败项（多为被占用或权限不足）："));
            foreach (var p in result.FailedPaths.Take(10)) outSb.AppendLine("- " + p);
        }
        return outSb.ToString();
    }
}
