using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Services;

namespace DiskAnalyzer.Cli;

/// <summary>
/// 命令行入口：让 shell / 脚本 / 有 shell 的 AI agent 直接调用磁盘能力。
/// 与 MCP 共用 DiskOperations 层，行为一致。
/// 用法：
///   DiskAnalyzer.exe --scan <path> [--top N] [--json] [--engine auto|mft|directory]
///   DiskAnalyzer.exe --scan-garbage [--rules a,b] [--json]
///   DiskAnalyzer.exe --list-rules [--category browser] [--json]
///   DiskAnalyzer.exe --clean <ids> [--confirm] [--json]
/// 退出码：0 成功；1 错误/参数非法；3 需要 --confirm 确认（未删除任何文件）。
/// </summary>
public static class CliCommands
{
    public const int ExitOk = 0;
    public const int ExitError = 1;
    public const int ExitNeedConfirm = 3;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>简单参数游标：支持异步解析（异步方法不能带 ref 参数）。</summary>
    private sealed class ArgCursor
    {
        public string[] Args { get; }
        public int Index { get; set; }

        public ArgCursor(string[] args) => Args = args;

        public bool HasNext => Index + 1 < Args.Length;
        public string? PeekNext() => HasNext ? Args[Index + 1] : null;
        public string? Next() => HasNext ? Args[++Index] : null;
    }

    /// <summary>是否为 CLI 调用（有任何已知 CLI 命令/选项）。</summary>
    public static bool IsCliInvocation(string[] args)
    {
        foreach (var a in args)
        {
            if (a is "--scan" or "--scan-garbage" or "--list-rules" or "--clean" or "--help" or "-h" or "--version")
                return true;
        }
        return false;
    }

    /// <summary>执行 CLI 命令并返回退出码（输出写入给定 writer，便于测试）。</summary>
    public static async Task<int> RunAsync(string[] args, TextWriter stdout, TextWriter stderr)
    {
        if (args.Length == 0)
        {
            PrintUsage(stderr);
            return ExitError;
        }

        var cursor = new ArgCursor(args);
        var a = cursor.Args[cursor.Index];
        switch (a)
        {
            case "--help":
            case "-h":
                PrintUsage(stdout);
                return ExitOk;
            case "--version":
                stdout.WriteLine(GetVersion());
                return ExitOk;
            case "--scan":
                return await RunScanAsync(cursor, stdout, stderr);
            case "--scan-garbage":
                return await RunScanGarbageAsync(cursor, stdout, stderr);
            case "--list-rules":
                return RunListRules(cursor, stdout, stderr);
            case "--clean":
                return await RunCleanAsync(cursor, stdout, stderr);
            default:
                stderr.WriteLine("未知参数：" + a);
                stderr.WriteLine("使用 --help 查看用法。");
                return ExitError;
        }
    }

    // ---------- --scan ----------
    private static async Task<int> RunScanAsync(ArgCursor c, TextWriter stdout, TextWriter stderr)
    {
        var path = c.Next();
        if (string.IsNullOrWhiteSpace(path))
        {
            stderr.WriteLine("--scan 需要指定路径，如：--scan C:\\");
            return ExitError;
        }

        var top = 10;
        var json = false;
        string? engine = null;
        while (c.HasNext)
        {
            var a = c.PeekNext()!;
            if (a == "--json") { c.Next(); json = true; }
            else if (a == "--top")
            {
                c.Next();
                var val = c.Next();
                if (!int.TryParse(val, out top) || top < 1)
                {
                    stderr.WriteLine("--top 需要正整数");
                    return ExitError;
                }
            }
            else if (a == "--engine")
            {
                c.Next();
                var val = c.Next();
                var lower = (val ?? "").ToLowerInvariant();
                if (lower is not ("auto" or "mft" or "directory"))
                {
                    stderr.WriteLine("--engine 只支持 auto / mft / directory");
                    return ExitError;
                }
                engine = lower;
            }
            else break;
        }
        if (c.HasNext)
        {
            // Never silently ignore trailing/unknown tokens (e.g. misspelled --engine would
            // otherwise fall back to auto and confuse the result).
            stderr.WriteLine($"未知参数：{c.PeekNext()}（--scan 用法：--scan <path> [--top N] [--json] [--engine auto|mft|directory]）");
            return ExitError;
        }

        var (result, error) = await DiskOperations.AnalyzeDiskAsync(path, top, CancellationToken.None, engine);
        if (result is null)
        {
            if (json) stdout.WriteLine(JsonSerializer.Serialize(new { error }, JsonOptions));
            else stderr.WriteLine(error);
            return ExitError;
        }

        if (json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                path = result.Path,
                totalBytes = result.TotalBytes,
                totalText = SizeFormatter.Format(result.TotalBytes),
                fileCount = result.FileCount,
                directoryCount = result.DirectoryCount,
                engine = result.Engine,
                directories = result.TopDirectories.Select(d => new
                {
                    path = d.Path,
                    sizeBytes = d.Size,
                    sizeText = SizeFormatter.Format(d.Size),
                    percent = Math.Round(d.Percent, 1),
                }),
            }, JsonOptions));
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine("磁盘分析：" + result.Path);
            sb.AppendLine("  总计：" + SizeFormatter.Format(result.TotalBytes));
            sb.AppendLine("  文件数：" + result.FileCount.ToString("N0"));
            sb.AppendLine("  文件夹数：" + result.DirectoryCount.ToString("N0"));
            sb.AppendLine("  引擎：" + (result.Engine == "mft" ? "MFT 快速扫描" : "目录枚举"));
            sb.AppendLine("占用最大的 " + result.TopDirectories.Count + " 个子目录：");
            var rank = 1;
            foreach (var d in result.TopDirectories)
                sb.AppendLine("  " + rank++ + ". " + d.Path + " — " + SizeFormatter.Format(d.Size)
                    + "（" + d.Percent.ToString("0.0") + "%）");
            stdout.Write(sb.ToString());
        }
        return ExitOk;
    }

    // ---------- --list-rules ----------
    private static int RunListRules(ArgCursor c, TextWriter stdout, TextWriter stderr)
    {
        string? category = null;
        string? rulesDir = null;
        var json = false;
        while (c.HasNext)
        {
            var a = c.PeekNext()!;
            if (a == "--json") { c.Next(); json = true; }
            else if (a == "--category")
            {
                c.Next();
                category = c.Next();
                if (category is null) { stderr.WriteLine("--category 需要分类名"); return ExitError; }
            }
            else if (a == "--rules-dir")
            {
                c.Next();
                rulesDir = c.Next();
                if (rulesDir is null) { stderr.WriteLine("--rules-dir 需要目录路径"); return ExitError; }
            }
            else break;
        }

        var (rules, loadErrors) = DiskOperations.ListRules(category, rulesDir);
        if (json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                count = rules.Count,
                category = category ?? "all",
                loadErrors,
                rules = rules.Select(r => new
                {
                    id = r.Id,
                    name = r.Name,
                    category = r.Category,
                    categoryName = r.CategoryName,
                    appName = r.AppName,
                    risk = r.Risk,
                    trustBadge = r.TrustBadge,
                    trustDetail = r.TrustDetail,
                    description = r.Description,
                    after = r.After,
                    requiresElevation = r.RequiresElevation,
                    source = r.Source,
                    isVerified = r.IsVerified,
                }),
            }, JsonOptions));
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine("清理规则库（共 " + rules.Count + " 条）");
            if (loadErrors.Count > 0)
                sb.AppendLine("⚠ 有 " + loadErrors.Count + " 条规则加载失败");
            foreach (var group in rules.GroupBy(r => r.Category))
            {
                sb.AppendLine();
                sb.AppendLine(group.First().CategoryIcon + " " + group.First().CategoryName);
                foreach (var r in group)
                {
                    sb.AppendLine("  " + r.Id + "  —  " + r.Name + "  ｜风险：" + r.Risk + " ｜" + r.TrustBadge);
                    if (r.AppName.Length > 0) sb.AppendLine("      软件：" + r.AppName);
                    sb.AppendLine("      说明：" + r.Description);
                }
            }
            stdout.Write(sb.ToString());
        }
        return ExitOk;
    }

    // ---------- --scan-garbage ----------
    private static async Task<int> RunScanGarbageAsync(ArgCursor c, TextWriter stdout, TextWriter stderr)
    {
        string? ruleIds = null;
        string? rulesDir = null;
        var json = false;
        while (c.HasNext)
        {
            var a = c.PeekNext()!;
            if (a == "--json") { c.Next(); json = true; }
            else if (a == "--rules")
            {
                c.Next();
                ruleIds = c.Next();
                if (ruleIds is null) { stderr.WriteLine("--rules 需要规则 id 列表"); return ExitError; }
            }
            else if (a == "--rules-dir")
            {
                c.Next();
                rulesDir = c.Next();
                if (rulesDir is null) { stderr.WriteLine("--rules-dir 需要目录路径"); return ExitError; }
            }
            else break;
        }

        var (result, error) = await DiskOperations.ScanGarbageAsync(ruleIds, CancellationToken.None, rulesDir);
        if (result is null)
        {
            if (json) stdout.WriteLine(JsonSerializer.Serialize(new { error }, JsonOptions));
            else stderr.WriteLine(error);
            return ExitError;
        }

        if (json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                totalBytes = result.TotalBytes,
                totalText = SizeFormatter.Format(result.TotalBytes),
                entries = result.Entries.Select(e => new
                {
                    id = e.Id,
                    name = e.Name,
                    risk = e.Risk,
                    trustBadge = e.TrustBadge,
                    reclaimableBytes = e.ReclaimableBytes,
                    reclaimableText = SizeFormatter.Format(e.ReclaimableBytes),
                    itemCount = e.ItemCount,
                    topItems = e.TopItems.Select(t => new
                    {
                        path = t.Path,
                        sizeBytes = t.Size,
                        sizeText = SizeFormatter.Format(t.Size),
                        isDirectory = t.IsDirectory,
                    }),
                }),
            }, JsonOptions));
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine("垃圾扫描结果：可释放 " + SizeFormatter.Format(result.TotalBytes));
            foreach (var e in result.Entries)
            {
                sb.AppendLine("  " + e.Name + " (" + e.Id + ") — " + SizeFormatter.Format(e.ReclaimableBytes)
                    + "（" + e.ItemCount + " 项）" + e.TrustBadge);
                foreach (var t in e.TopItems)
                    sb.AppendLine("      " + SizeFormatter.Format(t.Size) + "  " + t.Path);
                if (e.ItemCount > e.TopItems.Count)
                    sb.AppendLine("      … 另有 " + (e.ItemCount - e.TopItems.Count) + " 项");
            }
            if (result.TotalBytes <= 0) sb.AppendLine("没有发现可清理的内容。");
            sb.AppendLine();
            sb.AppendLine("未删除任何文件。使用 --clean <ids> --confirm 执行清理。");
            stdout.Write(sb.ToString());
        }
        return ExitOk;
    }

    // ---------- --clean ----------
    private static async Task<int> RunCleanAsync(ArgCursor c, TextWriter stdout, TextWriter stderr)
    {
        string? ruleIds = null;
        string? rulesDir = null;
        var confirm = false;
        var json = false;

        // 允许 --clean <ids> 或 --clean --rules <ids>
        if (c.PeekNext() is { } first && !first.StartsWith("-"))
        {
            ruleIds = c.Next();
        }
        while (c.HasNext)
        {
            var a = c.PeekNext()!;
            if (a == "--confirm") { c.Next(); confirm = true; }
            else if (a == "--json") { c.Next(); json = true; }
            else if (a == "--rules")
            {
                c.Next();
                ruleIds = c.Next();
                if (ruleIds is null) { stderr.WriteLine("--rules 需要规则 id 列表"); return ExitError; }
            }
            else if (a == "--rules-dir")
            {
                c.Next();
                rulesDir = c.Next();
                if (rulesDir is null) { stderr.WriteLine("--rules-dir 需要目录路径"); return ExitError; }
            }
            else break;
        }

        if (string.IsNullOrWhiteSpace(ruleIds))
        {
            stderr.WriteLine("--clean 必须指定规则 id（逗号分隔，可先用 --scan-garbage 查看），例如：--clean user.temp --confirm");
            return ExitError;
        }

        var (result, preview, error) = await DiskOperations.CleanGarbageAsync(ruleIds, confirm, CancellationToken.None, rulesDir);
        if (error is not null)
        {
            if (json) stdout.WriteLine(JsonSerializer.Serialize(new { error }, JsonOptions));
            else stderr.WriteLine(error);
            return ExitError;
        }

        if (!confirm)
        {
            if (json)
            {
                stdout.WriteLine(JsonSerializer.Serialize(new
                {
                    executed = false,
                    confirmationRequired = true,
                    totalBytes = preview!.TotalBytes,
                    totalText = SizeFormatter.Format(preview.TotalBytes),
                    entries = preview.Entries.Select(e => new
                    {
                        id = e.Id,
                        name = e.Name,
                        reclaimableBytes = e.ReclaimableBytes,
                        reclaimableText = SizeFormatter.Format(e.ReclaimableBytes),
                        itemCount = e.ItemCount,
                    }),
                    message = "未执行任何删除；确认后请追加 --confirm。",
                }, JsonOptions));
            }
            else
            {
                var sb = new StringBuilder();
                sb.AppendLine("待清理预览（共 " + SizeFormatter.Format(preview!.TotalBytes) + "）：");
                foreach (var t in preview.Entries)
                    sb.AppendLine("  " + t.Id + "  " + t.Name + " — " + SizeFormatter.Format(t.ReclaimableBytes));
                sb.AppendLine();
                sb.AppendLine("未执行任何删除。确认后请追加 --confirm。");
                stdout.Write(sb.ToString());
            }
            return ExitNeedConfirm;
        }

        if (json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(new
            {
                executed = true,
                bytesFreed = result!.BytesFreed,
                freedText = SizeFormatter.Format(result.BytesFreed),
                itemsProcessed = result.ItemsProcessed,
                itemsFailed = result.ItemsFailed,
                failedPaths = result.FailedPaths,
                errors = result.Errors,
            }, JsonOptions));
        }
        else
        {
            var sb = new StringBuilder();
            sb.AppendLine("清理完成：释放 " + SizeFormatter.Format(result!.BytesFreed));
            sb.AppendLine("  成功处理：" + result.ItemsProcessed + " 项");
            sb.AppendLine("  失败：" + result.ItemsFailed + " 项");
            if (result.FailedPaths.Count > 0)
            {
                sb.AppendLine("  失败项：");
                foreach (var p in result.FailedPaths.Take(10)) sb.AppendLine("    " + p);
            }
            stdout.Write(sb.ToString());
        }
        return ExitOk;
    }

    private static string GetVersion()
        => typeof(CliCommands).Assembly.GetName().Version?.ToString() ?? "unknown";

    private static void PrintUsage(TextWriter w)
    {
        w.WriteLine("DiskAnalyzer 命令行用法：");
            w.WriteLine("  --scan <path> [--top N] [--json] [--engine auto|mft|directory]");
            w.WriteLine("                                            分析目录占用（只读）；auto=根目录用 MFT，mft=任意目录强制 MFT（需管理员）");
        w.WriteLine("  --scan-garbage [--rules a,b] [--json]     扫描可清理垃圾（只读）");
        w.WriteLine("  --list-rules [--category cat] [--json]    列出清理规则库（含风险/可信度）");
        w.WriteLine("  --clean <ids> [--confirm] [--json]        清理垃圾；未传 --confirm 时仅预览不删除");
        w.WriteLine("  --help                                     显示本帮助");
        w.WriteLine("  --rules-dir <dir>                          指定自定义规则目录（可与 list-rules/scan-garbage/clean 组合）");
        w.WriteLine("  --version                                  显示版本");
        w.WriteLine("  --mcp                                      以 MCP（stdio）服务器模式启动");
        w.WriteLine();
        w.WriteLine("分类可选：system / browser / dev / chat / media / office / game / other");
        w.WriteLine("退出码：0 成功；1 错误；3 需要 --confirm 确认（未删除任何文件）");
    }
}
