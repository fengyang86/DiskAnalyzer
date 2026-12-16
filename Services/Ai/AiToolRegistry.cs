using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Services;

namespace DiskAnalyzer.Services.Ai;

/// <summary>
/// 应用内 AI 诊断助手的「只读工具注册表」。
/// 安全边界（硬约束）：
///   1. 只暴露三个只读工具：analyze_disk / list_clean_rules / scan_garbage；
///   2. 不提供 clean / delete / shell / 文件写入 等任何写操作工具；
///   3. 所有工具都映射到共用层 <see cref="DiskOperations"/>，与 GUI / MCP / CLI 行为一致；
///   4. 结果做条目与字数截断，避免上下文膨胀（也限制被诱导重复扫描的影响）。
/// 删除永远只能由用户在「清理」页核对后确认执行（默认进回收站）。
/// </summary>
public sealed class AiToolRegistry
{
    public const string AnalyzeDiskName = "analyze_disk";
    public const string ListCleanRulesName = "list_clean_rules";
    public const string ScanGarbageName = "scan_garbage";

    /// <summary>单次提问内最多执行多少轮工具调用（防止模型无限循环调用工具）。</summary>
    public const int MaxToolRounds = 6;

    /// <summary>单次工具结果回填给模型的最大字符数。</summary>
    public const int MaxResultChars = 4000;

    private static readonly string[] ToolNames = { AnalyzeDiskName, ListCleanRulesName, ScanGarbageName };
    private static readonly string[] ValidCategories = { "system", "browser", "dev", "chat", "media", "office", "game", "other" };

    private readonly IReadOnlyList<AiToolDefinition> _definitions;

    /// <summary>提供给模型的工具定义（名称 / 描述 / JSON Schema）。</summary>
    public IReadOnlyList<AiToolDefinition> Definitions => _definitions;

    /// <summary>当前注册的工具名（只读工具白名单）。</summary>
    public IReadOnlyList<string> Names { get; } = ToolNames;

    public AiToolRegistry()
    {
        _definitions = new List<AiToolDefinition>
        {
            new(AnalyzeDiskName,
                Loc.T("分析指定目录的磁盘空间占用：返回总大小、文件数、文件夹数以及占用最大的子目录排行。" +
                      "用于回答「磁盘为什么满了」「哪个文件夹最占空间」等问题。只读操作，不删除任何文件。"),
                BuildAnalyzeDiskParameters()),
            new(ListCleanRulesName,
                Loc.T("列出清理规则库，含每条规则的风险等级（安全/注意/危险）、可信度（✅ 已实测 / ⚠️ 未实测）、" +
                      "所属软件与清理后影响。用于回答「能清理哪些垃圾」「这条规则可靠吗」。只读操作。"),
                BuildListCleanRulesParameters()),
            new(ScanGarbageName,
                Loc.T("扫描垃圾清理项并报告可释放空间（只读，不删除任何文件）。" +
                      "可选指定规则 id（逗号分隔）；省略则扫描全部规则。结果只列出每类中最大的少量文件路径。"),
                BuildScanGarbageParameters()),
        };
    }

    // 工具参数 schema 的字段名 / 枚举值 / 数值约束保持不变，仅把模型可见的 description 本地化。
    private static string BuildAnalyzeDiskParameters() => JsonSerializer.Serialize(new
    {
        type = "object",
        properties = new
        {
            path = new
            {
                type = "string",
                description = Loc.T("要分析的目录绝对路径，例如 C:/ 或 C:/Users/me/Downloads"),
            },
            topDirectories = new
            {
                type = "integer",
                description = Loc.T("返回占用最大的前 N 个子目录，默认 10，范围 1-15"),
                minimum = 1,
                maximum = 15,
            },
        },
        required = new[] { "path" },
    });

    private static string BuildListCleanRulesParameters() => JsonSerializer.Serialize(new
    {
        type = "object",
        properties = new
        {
            category = new
            {
                type = "string",
                @enum = ValidCategories,
                description = Loc.T("按分类过滤：system=系统、browser=浏览器、dev=开发工具、chat=即时通讯、media=影音媒体、office=办公、game=游戏、other=其他；省略则返回全部规则"),
            },
        },
    });

    private static string BuildScanGarbageParameters() => JsonSerializer.Serialize(new
    {
        type = "object",
        properties = new
        {
            ruleIds = new
            {
                type = "string",
                description = Loc.T("要扫描的规则 id，逗号分隔（例如 browser.cache,user.temp）；省略则扫描全部规则。只读扫描，不会删除文件。"),
            },
        },
    });

    /// <summary>
    /// 执行一个只读工具。未知工具、参数错误、扫描失败都以 <see cref="AiToolResult.IsError"/> 返回（不抛异常，
    /// 让模型能如实向用户解释）；仅取消/超时透传 <see cref="OperationCanceledException"/>。
    /// </summary>
    public async Task<AiToolResult> ExecuteAsync(string name, string? argumentsJson, CancellationToken cancellationToken = default)
    {
        JsonElement args = default;
        if (!string.IsNullOrWhiteSpace(argumentsJson) && argumentsJson.Trim() != "null")
        {
            try
            {
                using var doc = JsonDocument.Parse(argumentsJson);
                args = doc.RootElement.Clone();
            }
            catch (JsonException)
            {
                return new AiToolResult(Loc.F("错误：工具 {0} 的参数不是合法 JSON。请按工具 schema 重新调用。", name), true);
            }
        }

        try
        {
            return name switch
            {
                AnalyzeDiskName => await AnalyzeDiskAsync(args, cancellationToken).ConfigureAwait(false),
                ListCleanRulesName => ListCleanRules(args),
                ScanGarbageName => await ScanGarbageAsync(args, cancellationToken).ConfigureAwait(false),
                _ => new AiToolResult(
                    Loc.F("错误：未知工具 {0}。只读诊断助手仅支持 analyze_disk / list_clean_rules / scan_garbage，没有删除、写入或执行类工具。", name),
                    true),
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new AiToolResult(Loc.F("错误：工具 {0} 执行失败：{1}", name, ex.Message), true);
        }
    }

    private static async Task<AiToolResult> AnalyzeDiskAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var path = (GetStringArgument(args, "path") ?? "").Trim();
        if (path.Length == 0)
            return new AiToolResult(Loc.T("错误：analyze_disk 缺少必填参数 path（要分析的目录绝对路径，例如 C:/）。"), true);

        var top = Math.Clamp(GetIntArgument(args, "topDirectories", 10), 1, 15);
        var (result, error) = await DiskOperations.AnalyzeDiskAsync(path, top, cancellationToken).ConfigureAwait(false);
        if (result is null) return new AiToolResult(Loc.F("错误：{0}", error ?? Loc.T("分析失败。")), true);

        var sb = new StringBuilder();
        sb.AppendLine(Loc.F("磁盘分析：{0}", result.Path));
        sb.AppendLine(Loc.F("总计：{0}｜文件：{1} 个｜文件夹：{2} 个",
            SizeFormatter.Format(result.TotalBytes),
            result.FileCount.ToString("N0"),
            result.DirectoryCount.ToString("N0")));
        if (result.TopDirectories.Count == 0)
        {
            sb.AppendLine(Loc.T("没有可显示的子目录（目录可能为空或全部无访问权限）。"));
        }
        else
        {
            sb.AppendLine(Loc.F("占用最大的 {0} 个子目录：", result.TopDirectories.Count));
            var rank = 1;
            foreach (var d in result.TopDirectories)
            {
                sb.AppendLine(Loc.F("{0}. {1} — {2}（{3}%）",
                    rank++, d.Path, SizeFormatter.Format(d.Size), d.Percent.ToString("0.0")));
            }
        }
        sb.AppendLine(Loc.T("（只读分析，未删除任何文件。）"));
        return new AiToolResult(Cap(sb.ToString()));
    }

    private static AiToolResult ListCleanRules(JsonElement args)
    {
        var rawCategory = (GetStringArgument(args, "category") ?? "").Trim();
        string? category = null;
        if (rawCategory.Length > 0)
        {
            category = ValidCategories.FirstOrDefault(c => string.Equals(c, rawCategory, StringComparison.OrdinalIgnoreCase));
            if (category is null)
            {
                return new AiToolResult(
                    Loc.F("错误：未知分类「{0}」。可选分类：{1}；省略 category 可返回全部规则。",
                        rawCategory, string.Join(" / ", ValidCategories)),
                    true);
            }
        }

        var (rules, loadErrors) = DiskOperations.ListRules(category);
        var sb = new StringBuilder();
        sb.AppendLine(category is null
            ? Loc.F("清理规则库（共 {0} 条；可信度：✅ 已实测 = 本机真实探测过，⚠️ 未实测 = 本机未安装对应软件或未验证）", rules.Count)
            : Loc.F("清理规则库（共 {0} 条，分类 {1}；可信度：✅ 已实测 = 本机真实探测过，⚠️ 未实测 = 本机未安装对应软件或未验证）", rules.Count, category));
        if (loadErrors.Count > 0)
            sb.AppendLine(Loc.F("（另有 {0} 条规则加载失败，未列出）", loadErrors.Count));

        foreach (var r in rules.OrderBy(x => (int)CategoryOrder(x.Category)).ThenBy(x => x.Id))
        {
            sb.Append(Loc.F("- {0}｜{1}｜风险:{2}｜{3}", r.Id, r.Name, r.Risk, r.TrustBadge));
            if (!string.IsNullOrWhiteSpace(r.AppName)) sb.Append(Loc.F("｜软件:{0}", r.AppName));
            if (!string.IsNullOrWhiteSpace(r.Description)) sb.Append(Loc.F("｜说明:{0}", Shorten(r.Description, 28)));
            if (!string.IsNullOrWhiteSpace(r.After)) sb.Append(Loc.F("｜清理后:{0}", Shorten(r.After, 28)));
            sb.AppendLine();
        }
        if (rules.Count == 0) sb.AppendLine(Loc.T("（该分类下没有规则。）"));
        sb.AppendLine(Loc.T("（只读查询；真正的删除只能由用户在应用的「清理」页勾选并确认，默认进回收站。）"));
        return new AiToolResult(Cap(sb.ToString()));
    }

    private static async Task<AiToolResult> ScanGarbageAsync(JsonElement args, CancellationToken cancellationToken)
    {
        var ruleIds = (GetStringArgument(args, "ruleIds") ?? "").Trim();
        var (result, error) = await DiskOperations.ScanGarbageAsync(
            ruleIds.Length == 0 ? null : ruleIds, cancellationToken).ConfigureAwait(false);
        if (result is null) return new AiToolResult(Loc.F("错误：{0}", error ?? Loc.T("扫描失败。")), true);

        var sb = new StringBuilder();
        sb.AppendLine(Loc.F("垃圾扫描：可释放 {0}（共 {1} 类可清理项；仅扫描，未删除任何文件）",
            SizeFormatter.Format(result.TotalBytes), result.Entries.Count));
        if (result.Entries.Count == 0)
        {
            sb.AppendLine(Loc.T("没有发现可清理的内容。"));
        }
        else
        {
            foreach (var c in result.Entries)
            {
                if (!string.IsNullOrWhiteSpace(c.TrustBadge))
                {
                    sb.AppendLine(Loc.F("- {0}（{1}）｜{2}｜{3} 项｜风险:{4}｜{5}",
                        c.Name, c.Id, SizeFormatter.Format(c.ReclaimableBytes), c.ItemCount, c.Risk, c.TrustBadge));
                }
                else
                {
                    sb.AppendLine(Loc.F("- {0}（{1}）｜{2}｜{3} 项｜风险:{4}",
                        c.Name, c.Id, SizeFormatter.Format(c.ReclaimableBytes), c.ItemCount, c.Risk));
                }
                foreach (var item in c.TopItems.Take(2))
                    sb.Append("    · ").Append(SizeFormatter.Format(item.Size)).Append("  ").Append(item.Path).AppendLine();
            }
        }
        sb.AppendLine(Loc.T("提示：删除只能在应用的「清理」页勾选并确认，默认进入回收站；助手不会执行删除。"));
        return new AiToolResult(Cap(sb.ToString()));
    }

    private static int CategoryOrder(string category) => category switch
    {
        "System" => 0,
        "Browser" => 1,
        "Dev" => 2,
        "Chat" => 3,
        "Media" => 4,
        "Office" => 5,
        "Game" => 6,
        _ => 7,
    };

    private static bool TryGetProperty(JsonElement obj, string name, out JsonElement value)
    {
        value = default;
        if (obj.ValueKind != JsonValueKind.Object) return false;
        foreach (var p in obj.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = p.Value;
                return true;
            }
        }
        return false;
    }

    private static string? GetStringArgument(JsonElement args, string name)
    {
        if (!TryGetProperty(args, name, out var v)) return null;
        return v.ValueKind switch
        {
            JsonValueKind.String => v.GetString(),
            JsonValueKind.Number => v.GetRawText(),
            _ => null,
        };
    }

    private static int GetIntArgument(JsonElement args, string name, int fallback)
    {
        if (!TryGetProperty(args, name, out var v)) return fallback;
        if (v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n)) return n;
        if (v.ValueKind == JsonValueKind.String && int.TryParse(v.GetString(), out var s)) return s;
        return fallback;
    }

    private static string Shorten(string text, int maxChars)
    {
        var normalized = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return normalized.Length <= maxChars ? normalized : normalized[..(maxChars - 1)] + "…";
    }

    /// <summary>把工具结果裁剪到 <see cref="MaxResultChars"/> 以内，避免上下文膨胀。</summary>
    internal static string Cap(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        if (text.Length <= MaxResultChars) return text;
        var suffix = "\n" + Loc.T("…（结果过长，已截断）");
        var keep = Math.Max(0, MaxResultChars - suffix.Length);
        return text[..keep] + suffix;
    }
}
