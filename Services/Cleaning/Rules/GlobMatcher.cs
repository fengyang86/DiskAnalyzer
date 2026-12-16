using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace DiskAnalyzer.Services.Cleaning.Rules;

/// <summary>
/// 受限 glob 匹配：仅支持 *（段内任意字符）、?（段内单个字符）、{A,B}（分组，可嵌套）。
/// 不支持 ** 递归匹配（递归需求由 Filter 表达）；大小写不敏感（Windows 约定）。
/// </summary>
public static class GlobMatcher
{
    private static readonly char[] Separators = { '/', '\\' };

    /// <summary>相对路径是否匹配模式（按分隔符分段，段数必须相等，逐段匹配）。</summary>
    public static bool IsMatch(string pattern, string path, bool ignoreCase = true)
    {
        var patSegs = SplitSegments(pattern);
        var pathSegs = SplitSegments(path);
        if (patSegs.Length != pathSegs.Length) return false;
        for (var i = 0; i < patSegs.Length; i++)
        {
            var ok = false;
            foreach (var cand in ExpandBraces(patSegs[i]))
                if (WildcardMatch(cand, pathSegs[i], ignoreCase)) { ok = true; break; }
            if (!ok) return false;
        }
        return true;
    }

    /// <summary>在 root 下枚举所有匹配相对模式的目录（供 RuleBasedCleaner 定位目标）。</summary>
    public static IEnumerable<string> EnumerateDirectories(string root, string pattern)
    {
        var segs = SplitSegments(pattern);
        return EnumerateSegments(root, segs, 0);
    }

    /// <summary>校验模式语法，返回错误描述（null 表示合法）。</summary>
    public static string? ValidatePattern(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern)) return "模式不能为空";
        for (var i = 1; i < pattern.Length; i++)
            if ((pattern[i] == '/' || pattern[i] == '\\') && (pattern[i - 1] == '/' || pattern[i - 1] == '\\'))
                return $"模式含连续分隔符: '{pattern}'";
        var segs = SplitSegments(pattern);
        if (segs.Length == 0) return "模式不能为空";
        foreach (var seg in segs)
        {
            if (seg.Length == 0) return $"模式含空段: '{pattern}'";
            var open = seg.IndexOf('{');
            if (open >= 0 && FindMatchingBrace(seg, open) < 0)
                return $"模式 '{seg}' 中花括号未闭合";
        }
        return null;
    }

    private static IEnumerable<string> EnumerateSegments(string baseDir, string[] segs, int index)
    {
        if (index >= segs.Length)
        {
            if (Directory.Exists(baseDir)) yield return baseDir;
            yield break;
        }
        var seg = segs[index];
        IEnumerable<string> candidates;
        if (ContainsWildcard(seg))
        {
            string[] dirs;
            try { dirs = Directory.GetDirectories(baseDir); }
            catch (UnauthorizedAccessException) { yield break; }
            catch (IOException) { yield break; }
            candidates = dirs;
        }
        else
        {
            candidates = new[] { Path.Combine(baseDir, seg) };
        }

        var expanded = ExpandBraces(seg).ToList();
        foreach (var c in candidates)
        {
            string name;
            try { name = Path.GetFileName(c); } catch { continue; }
            var ok = false;
            foreach (var cand in expanded)
                if (WildcardMatch(cand, name, ignoreCase: true)) { ok = true; break; }
            if (!ok) continue;
            if (index == segs.Length - 1)
            {
                if (Directory.Exists(c)) yield return c;
            }
            else
            {
                foreach (var d in EnumerateSegments(c, segs, index + 1)) yield return d;
            }
        }
    }

    private static string[] SplitSegments(string s)
        => s.Split(Separators, StringSplitOptions.RemoveEmptyEntries);

    private static bool ContainsWildcard(string seg)
        => seg.IndexOfAny(new[] { '*', '?', '{' }) >= 0;

    /// <summary>展开段内 {A,B} 分组为多个候选模式（可嵌套，递归展开）。</summary>
    private static IEnumerable<string> ExpandBraces(string segment)
    {
        var open = segment.IndexOf('{');
        if (open < 0) { yield return segment; yield break; }
        var close = FindMatchingBrace(segment, open);
        if (close < 0) { yield return segment; yield break; }   // 未闭合按字面处理
        var prefix = segment.Substring(0, open);
        var suffix = segment.Substring(close + 1);
        var inner = segment.Substring(open + 1, close - open - 1);
        foreach (var option in SplitOptions(inner))
        {
            var combined = prefix + option + suffix;
            foreach (var e in ExpandBraces(combined)) yield return e;
        }
    }

    private static int FindMatchingBrace(string s, int open)
    {
        var depth = 0;
        for (var i = open; i < s.Length; i++)
        {
            if (s[i] == '{') depth++;
            else if (s[i] == '}') { depth--; if (depth == 0) return i; }
        }
        return -1;
    }

    /// <summary>按深度 0 的逗号分割分组选项（支持嵌套分组）。</summary>
    private static IEnumerable<string> SplitOptions(string inner)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i < inner.Length; i++)
        {
            if (inner[i] == '{') depth++;
            else if (inner[i] == '}') depth--;
            else if (inner[i] == ',' && depth == 0)
            {
                yield return inner.Substring(start, i - start);
                start = i + 1;
            }
        }
        yield return inner.Substring(start);
    }

    /// <summary>段内通配匹配（不含分隔符）。* 贪婪，递归回溯。</summary>
    private static bool WildcardMatch(string pattern, string text, bool ignoreCase)
    {
        return WildcardMatchCore(pattern, text, 0, 0, ignoreCase);
    }

    private static bool WildcardMatchCore(string p, string t, int pi, int ti, bool ignoreCase)
    {
        while (pi < p.Length)
        {
            var pc = p[pi];
            if (pc == '*')
            {
                while (pi + 1 < p.Length && p[pi + 1] == '*') pi++;   // 合并连续 *
                if (pi + 1 == p.Length) return true;                   // 尾部 * 吞掉剩余
                for (var k = ti; k <= t.Length; k++)
                    if (WildcardMatchCore(p, t, pi + 1, k, ignoreCase)) return true;
                return false;
            }
            if (pc == '?')
            {
                if (ti >= t.Length) return false;
                pi++; ti++;
                continue;
            }
            if (ti >= t.Length) return false;
            var tc = t[ti];
            if (ignoreCase ? char.ToUpperInvariant(pc) != char.ToUpperInvariant(tc) : pc != tc) return false;
            pi++; ti++;
        }
        return ti == t.Length;
    }
}
