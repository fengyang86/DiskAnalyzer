using System;
using System.Linq;
using System.Text;

namespace DiskAnalyzer.Services.Ai;

/// <summary>
/// 「本地体检」的确定性摘要生成器：不调用模型、不联网，只把 DiskOperations 的只读结果
/// （目录占用分析 + 垃圾扫描）拼成一段中文洞察。纯函数，便于单元测试。
/// </summary>
public static class LocalHealthReport
{
    public static string Build(
        string path,
        DiskAnalysis? analysis,
        string? analysisError,
        GarbageScanResult? scan,
        string? scanError,
        bool usedFallback)
    {
        var sb = new StringBuilder();
        sb.Append("本地体检：").Append(path)
            .AppendLine(usedFallback ? "（自动选择）" : "");
        sb.AppendLine("（不联网、不调用模型；仅扫描，未删除任何文件）");
        sb.AppendLine();

        // ── 一、空间占用 ──
        sb.AppendLine("一、空间占用");
        if (analysis is null)
        {
            sb.AppendLine("空间占用分析失败：" + (string.IsNullOrWhiteSpace(analysisError) ? "路径不存在或不可访问。" : analysisError));
        }
        else
        {
            sb.Append("总计 ").Append(SizeFormatter.Format(analysis.TotalBytes))
                .Append("，共 ").Append(analysis.FileCount.ToString("N0")).Append(" 个文件 / ")
                .Append(analysis.DirectoryCount.ToString("N0")).AppendLine(" 个文件夹。");
            var top = analysis.TopDirectories.Take(3).ToList();
            if (top.Count == 0)
            {
                sb.AppendLine("没有可显示的子目录（目录可能为空或全部无访问权限）。");
            }
            else
            {
                sb.AppendLine("占用最大的目录：");
                var rank = 1;
                foreach (var d in top)
                {
                    sb.Append("  ").Append(rank++).Append(". ").Append(d.Path).Append(" — ")
                        .Append(SizeFormatter.Format(d.Size))
                        .Append("（").Append(d.Percent.ToString("0.0")).AppendLine("%）");
                }
            }
        }
        sb.AppendLine();

        // ── 二、可清理垃圾 ──
        sb.AppendLine("二、可清理垃圾");
        if (scan is null)
        {
            sb.AppendLine("垃圾扫描未完成：" + (string.IsNullOrWhiteSpace(scanError) ? "没有匹配的清理规则。" : scanError));
        }
        else if (scan.Entries.Count == 0)
        {
            sb.AppendLine("没有发现可清理的内容（所有规则均未命中本机）。");
        }
        else
        {
            sb.Append("可释放 ").Append(SizeFormatter.Format(scan.TotalBytes))
                .Append("，共 ").Append(scan.Entries.Count).AppendLine(" 类可清理项：");
            var rank = 1;
            foreach (var c in scan.Entries.Take(3))
            {
                sb.Append("  ").Append(rank++).Append(". ").Append(c.Name)
                    .Append("（").Append(c.Id).Append("）— ")
                    .Append(SizeFormatter.Format(c.ReclaimableBytes))
                    .Append(" · ").Append(c.ItemCount).Append(" 项 · 风险").Append(c.Risk);
                if (!string.IsNullOrWhiteSpace(c.TrustBadge)) sb.Append(" · ").Append(c.TrustBadge);
                sb.AppendLine();
            }
            if (scan.Entries.Count > 3)
                sb.Append("  … 另有 ").Append(scan.Entries.Count - 3).AppendLine(" 类，详见「清理」页。");

            var pick = scan.Entries.FirstOrDefault(e => e.Risk == "安全" && e.TrustBadge.Contains("已实测"))
                       ?? scan.Entries[0];
            sb.Append("  建议优先查看：").Append(pick.Name)
                .Append("（").Append(SizeFormatter.Format(pick.ReclaimableBytes))
                .Append("，风险").Append(pick.Risk);
            if (!string.IsNullOrWhiteSpace(pick.TrustBadge)) sb.Append("，").Append(pick.TrustBadge);
            sb.AppendLine("）。");
        }
        sb.AppendLine();

        // ── 三、下一步建议 ──
        sb.AppendLine("三、下一步建议");
        sb.AppendLine("  - 清理：打开「清理」页扫描并勾选项目 → 点击清理 → 在确认页核对影响与风险后才执行；删除优先进入回收站。");
        if (analysis is not null && analysis.TopDirectories.Count > 0)
        {
            var biggest = analysis.TopDirectories[0];
            if (biggest.Percent >= 40)
            {
                sb.Append("  - 占用集中在 ").Append(biggest.Path).Append("（占总量的 ")
                    .Append(biggest.Percent.ToString("0.0")).AppendLine("%），可以继续深入分析该目录。");
            }
        }
        if (scan is not null && scan.TotalBytes > 0)
        {
            sb.Append("  - 可清理空间约 ").Append(SizeFormatter.Format(scan.TotalBytes))
                .AppendLine("；清理前请优先核对「未实测」或「注意/危险」类目。");
        }
        sb.AppendLine("  - 想进一步解释这些数字：在右上角「设置」配置模型（DeepSeek / OpenAI / Ollama 等）后直接提问；不配置也可以随时使用本地体检。");
        return sb.ToString().TrimEnd();
    }
}
