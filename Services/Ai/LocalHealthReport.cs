using System;
using System.Linq;
using System.Text;
using DiskAnalyzer.Localization;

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
        sb.AppendLine(usedFallback
            ? Loc.F("本地体检：{0}（自动选择）", path)
            : Loc.F("本地体检：{0}", path));
        sb.AppendLine(Loc.T("（不联网、不调用模型；仅扫描，未删除任何文件）"));
        sb.AppendLine();

        // ── 一、空间占用 ──
        sb.AppendLine(Loc.T("一、空间占用"));
        if (analysis is null)
        {
            sb.AppendLine(Loc.F("空间占用分析失败：{0}",
                string.IsNullOrWhiteSpace(analysisError) ? Loc.T("路径不存在或不可访问。") : analysisError));
        }
        else
        {
            sb.AppendLine(Loc.F("总计 {0}，共 {1} 个文件 / {2} 个文件夹。",
                SizeFormatter.Format(analysis.TotalBytes),
                analysis.FileCount.ToString("N0"),
                analysis.DirectoryCount.ToString("N0")));
            var top = analysis.TopDirectories.Take(3).ToList();
            if (top.Count == 0)
            {
                sb.AppendLine(Loc.T("没有可显示的子目录（目录可能为空或全部无访问权限）。"));
            }
            else
            {
                sb.AppendLine(Loc.T("占用最大的目录："));
                var rank = 1;
                foreach (var d in top)
                {
                    sb.AppendLine(Loc.F("  {0}. {1} — {2}（{3}%）",
                        rank++, d.Path, SizeFormatter.Format(d.Size), d.Percent.ToString("0.0")));
                }
            }
        }
        sb.AppendLine();

        // ── 二、可清理垃圾 ──
        sb.AppendLine(Loc.T("二、可清理垃圾"));
        if (scan is null)
        {
            sb.AppendLine(Loc.F("垃圾扫描未完成：{0}",
                string.IsNullOrWhiteSpace(scanError) ? Loc.T("没有匹配的清理规则。") : scanError));
        }
        else if (scan.Entries.Count == 0)
        {
            sb.AppendLine(Loc.T("没有发现可清理的内容（所有规则均未命中本机）。"));
        }
        else
        {
            sb.AppendLine(Loc.F("可释放 {0}，共 {1} 类可清理项：",
                SizeFormatter.Format(scan.TotalBytes), scan.Entries.Count));
            var rank = 1;
            foreach (var c in scan.Entries.Take(3))
            {
                sb.Append(Loc.F("  {0}. {1}（{2}）— {3} · {4} 项 · 风险{5}",
                    rank++, c.Name, c.Id, SizeFormatter.Format(c.ReclaimableBytes), c.ItemCount, c.Risk));
                if (!string.IsNullOrWhiteSpace(c.TrustBadge)) sb.Append(" · ").Append(c.TrustBadge);
                sb.AppendLine();
            }
            if (scan.Entries.Count > 3)
                sb.AppendLine(Loc.F("  … 另有 {0} 类，详见「清理」页。", scan.Entries.Count - 3));

            // 风险等级 / 可信度徽标的值来自规则数据（"安全"、"已实测" 等），是数据比较而非展示文案，不能本地化。
            var pick = scan.Entries.FirstOrDefault(e => e.Risk == "安全" && e.TrustBadge.Contains("已实测"))
                       ?? scan.Entries[0];
            if (string.IsNullOrWhiteSpace(pick.TrustBadge))
            {
                sb.AppendLine(Loc.F("  建议优先查看：{0}（{1}，风险{2}）。",
                    pick.Name, SizeFormatter.Format(pick.ReclaimableBytes), pick.Risk));
            }
            else
            {
                sb.AppendLine(Loc.F("  建议优先查看：{0}（{1}，风险{2}，{3}）。",
                    pick.Name, SizeFormatter.Format(pick.ReclaimableBytes), pick.Risk, pick.TrustBadge));
            }
        }
        sb.AppendLine();

        // ── 三、下一步建议 ──
        sb.AppendLine(Loc.T("三、下一步建议"));
        sb.AppendLine(Loc.T("  - 清理：打开「清理」页扫描并勾选项目 → 点击清理 → 在确认页核对影响与风险后才执行；删除优先进入回收站。"));
        if (analysis is not null && analysis.TopDirectories.Count > 0)
        {
            var biggest = analysis.TopDirectories[0];
            if (biggest.Percent >= 40)
            {
                sb.AppendLine(Loc.F("  - 占用集中在 {0}（占总量的 {1}%），可以继续深入分析该目录。",
                    biggest.Path, biggest.Percent.ToString("0.0")));
            }
        }
        if (scan is not null && scan.TotalBytes > 0)
        {
            sb.AppendLine(Loc.F("  - 可清理空间约 {0}；清理前请优先核对「未实测」或「注意/危险」类目。",
                SizeFormatter.Format(scan.TotalBytes)));
        }
        sb.AppendLine(Loc.T("  - 想进一步解释这些数字：在右上角「设置」配置模型（DeepSeek / OpenAI / Ollama 等）后直接提问；不配置也可以随时使用本地体检。"));
        return sb.ToString().TrimEnd();
    }
}
