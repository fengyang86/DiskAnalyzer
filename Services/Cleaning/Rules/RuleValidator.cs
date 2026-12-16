using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace DiskAnalyzer.Services.Cleaning.Rules;

/// <summary>
/// 规则校验：结构、必填、枚举、glob 语法、Root 白名单（内置规则）。
/// 校验失败的错误列表由加载器收集，单条失败不阻断其他规则。
/// </summary>
public static class RuleValidator
{
    private static readonly Regex IdPattern =
        new("^[a-z0-9][a-z0-9._-]{0,63}$", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>内置规则允许的根（白名单环境变量）。用户规则可任意路径。</summary>
    public static readonly string[] WhitelistedRoots =
    {
        "%LOCALAPPDATA%", "%APPDATA%", "%TEMP%", "%TMP%", "%WINDIR%",
        "%USERPROFILE%", "%PUBLIC%", "%PROGRAMFILES%", "%PROGRAMFILES(X86)%", "%PROGRAMDATA%",
    };

    public static List<string> Validate(CleanRule rule, bool allowAbsoluteRoots)
    {
        var errors = new List<string>();
        if (rule is null)
        {
            errors.Add("规则为空（null）");
            return errors;
        }

        if (string.IsNullOrWhiteSpace(rule.Id) || !IdPattern.IsMatch(rule.Id))
            errors.Add($"Id 非法: '{rule.Id}'（需 1-64 位字母数字及 ._-，且不能以符号开头）");
        if (string.IsNullOrWhiteSpace(rule.Name)) errors.Add("Name 必填");
        if (string.IsNullOrWhiteSpace(rule.Description)) errors.Add("Description 必填");
        if (!Enum.IsDefined(typeof(Models.Cleaning.RiskLevel), rule.Risk))
            errors.Add($"Risk 非法: '{rule.Risk}'");
        if (rule.Locations is null || rule.Locations.Count == 0)
            errors.Add("至少需要一个 Location");

        if (rule.Locations is not null)
        {
            for (var i = 0; i < rule.Locations.Count; i++)
            {
                var loc = rule.Locations[i];
                var where = $"Locations[{i}]";
                if (loc is null)
                {
                    errors.Add($"{where}: Location 为 null");
                    continue;
                }
                if (string.IsNullOrWhiteSpace(loc.Root))
                {
                    errors.Add($"{where}: Root 必填");
                }
                else if (!allowAbsoluteRoots && !IsWhitelistedRoot(loc.Root))
                {
                    errors.Add($"{where}: 内置规则 Root 必须在白名单内（{string.Join(", ", WhitelistedRoots)}），实际 '{loc.Root}'");
                }

                if (loc.Match is null)
                {
                    errors.Add($"{where}: Match 必填");
                }
                else
                {
                    // 空串 / "." 表示 Root 自身（合法）；其余按受限 glob 校验。
                    var m = loc.Match.Trim();
                    if (m.Length > 0 && m is not "." and not "/" and not "\\")
                    {
                        var gerr = GlobMatcher.ValidatePattern(m);
                        if (gerr is not null) errors.Add($"{where}: {gerr}");
                        // Match 只能定位 Root 之下的相对目录：禁止盘符/根路径与 . / .. 段，
                        // 否则 ".." 可逃出 Root 白名单（例如 root=%LOCALAPPDATA%, match=../../..）。
                        if (m.StartsWith('/') || m.StartsWith('\\') || m.Contains(':'))
                        {
                            errors.Add($"{where}: Match 必须是 Root 下的相对路径（不允许根路径或盘符）");
                        }
                        foreach (var seg in m.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries))
                        {
                            if (seg is ".." or ".")
                            {
                                errors.Add($"{where}: Match 不允许包含 . 或 .. 路径段（会超出 Root 范围）");
                                break;
                            }
                        }
                    }
                }

                var f = loc.Filter;
                if (f is not null)
                {
                    if (f.MinAgeDays < 0) errors.Add($"{where}.Filter: MinAgeDays 不能为负");
                    if (f.MinSizeBytes is <= 0) errors.Add($"{where}.Filter: MinSizeBytes 必须为正");
                }
            }
        }
        return errors;
    }

    private static bool IsWhitelistedRoot(string root)
    {
        foreach (var w in WhitelistedRoots)
            if (string.Equals(root.Trim(), w, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }
}
