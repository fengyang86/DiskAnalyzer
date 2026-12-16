using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using DiskAnalyzer.Models.Cleaning;

namespace DiskAnalyzer.Services.Cleaning.Rules;

/// <summary>规则来源。</summary>
public enum RuleSource { BuiltIn, User, Remote }

/// <summary>一条已加载的规则及其来源。</summary>
public sealed record LoadedRule(CleanRule Rule, RuleSource Source, string SourcePath);

/// <summary>
/// 规则加载器：内置嵌入资源（Rules/Embedded/*.json）+ 用户规则目录，按 Id 合并，
/// 用户规则覆盖内置。任何单条规则的解析/校验失败仅记录错误并跳过，不阻断整体加载。
/// </summary>
public static class RuleLoader
{
    public const string UserRulesFolderName = "rules";

    public static string DefaultUserRulesDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "DiskAnalyzer", UserRulesFolderName);

    /// <summary>加载全部规则：内置 → 远程签名规则集 → 用户规则（后者覆盖前者）。</summary>
    /// <param name="userRulesDir">用户规则目录；null 时使用默认 %APPDATA%\DiskAnalyzer\rules。</param>
    /// <param name="remotePublicKey">验签公钥；null 时使用应用内置公钥（测试可注入）。</param>
    public static (List<LoadedRule> Rules, List<string> Errors) LoadAll(
        string? userRulesDir = null, RSA? remotePublicKey = null)
    {
        var byId = new Dictionary<string, LoadedRule>(StringComparer.OrdinalIgnoreCase);
        var errors = new List<string>();

        // 1) 内置规则（最低优先级）。
        foreach (var (json, name) in ReadEmbeddedRules())
        {
            if (!TryParse(json, out var rule, out var err))
            {
                errors.Add($"内置规则 {name}: {err}");
                continue;
            }
            List<string> verrs;
            try { verrs = RuleValidator.Validate(rule!, allowAbsoluteRoots: false); }
            catch (Exception ex) { errors.Add($"内置规则 {name}: 校验异常 {ex.Message}"); continue; }
            if (verrs.Count > 0)
            {
                errors.Add($"内置规则 {name} 校验失败: {string.Join("; ", verrs)}");
                continue;
            }
            byId[rule!.Id] = new LoadedRule(rule, RuleSource.BuiltIn, name);
        }

        var dir = userRulesDir ?? DefaultUserRulesDir;
        if (Directory.Exists(dir))
        {
            List<string> signedFiles;
            List<string> userFiles;
            try
            {
                signedFiles = Directory.EnumerateFiles(dir, "*.signed.json")
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
                userFiles = Directory.EnumerateFiles(dir, "*.json")
                    .Where(f => !f.EndsWith(".signed.json", StringComparison.OrdinalIgnoreCase))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (Exception ex)
            {
                errors.Add($"规则目录 {dir}: 枚举失败 {ex.Message}");
                signedFiles = new List<string>();
                userFiles = new List<string>();
            }
            // 2) 远程签名规则集（*.signed.json）：验签 + 白名单根 + 风险不升级，失败即拒绝。
            var pub = remotePublicKey ?? EmbeddedRuleSetKey.PublicKey;
            foreach (var file in signedFiles)
                LoadRemoteRuleset(file, byId, errors, pub);

            // 3) 用户规则（最高优先级，同 Id 覆盖内置/远程；排除 *.signed.json）。
            foreach (var file in userFiles)
            {
                string json;
                try { json = File.ReadAllText(file); }
                catch (Exception ex)
                {
                    errors.Add($"用户规则 {file}: 读取失败 {ex.Message}");
                    continue;
                }
                if (!TryParse(json, out var rule, out var err))
                {
                    errors.Add($"用户规则 {file}: {err}");
                    continue;
                }
                List<string> verrs;
                try { verrs = RuleValidator.Validate(rule!, allowAbsoluteRoots: true); }
                catch (Exception ex)
                {
                    errors.Add($"用户规则 {file}: 校验异常 {ex.Message}");
                    continue;
                }
                if (verrs.Count > 0)
                {
                    errors.Add($"用户规则 {file} 校验失败: {string.Join("; ", verrs)}");
                    continue;
                }
                byId[rule!.Id] = new LoadedRule(rule, RuleSource.User, file);
            }
        }

        return (byId.Values.ToList(), errors);
    }

    /// <summary>加载并验签一个远程规则集文件（fail-closed：验签失败拒绝整个文件）。</summary>
    private static void LoadRemoteRuleset(string file,
        Dictionary<string, LoadedRule> byId, List<string> errors, RSA publicKey)
    {
        string json;
        try { json = File.ReadAllText(file); }
        catch (Exception ex)
        {
            errors.Add($"远程规则集 {file}: 读取失败 {ex.Message}");
            return;
        }

        RemoteRuleset? rs;
        try
        {
            rs = JsonSerializer.Deserialize<RemoteRuleset>(json, CreateJsonOptions());
        }
        catch (JsonException ex)
        {
            errors.Add($"远程规则集 {file}: 解析失败 {ex.Message}");
            return;
        }
        if (rs is null || rs.Rules is null || rs.Rules.Count == 0)
        {
            errors.Add($"远程规则集 {file}: 不含任何规则");
            return;
        }

        if (!RuleSetCrypto.Verify(rs.RulesetVersion, rs.Rules, rs.Signature ?? "", publicKey))
        {
            errors.Add($"远程规则集 {file}: 签名验证失败，已拒绝加载");
            return;
        }

        foreach (var rule in rs.Rules)
        {
            if (rule is null)
            {
                errors.Add($"远程规则集 {file}: 含空规则项，已跳过");
                continue;
            }
            List<string> verrs;
            try { verrs = RuleValidator.Validate(rule, allowAbsoluteRoots: false); }
            catch (Exception ex)
            {
                errors.Add($"远程规则 {rule.Id}: 校验异常 {ex.Message}");
                continue;
            }
            if (verrs.Count > 0)
            {
                errors.Add($"远程规则 {rule.Id} 校验失败: {string.Join("; ", verrs)}");
                continue;
            }
            // 风险不升级：远程规则风险等级不得高于内置同名规则。
            if (byId.TryGetValue(rule.Id, out var existing) && existing.Source == RuleSource.BuiltIn
                && rule.Risk > existing.Rule.Risk)
            {
                errors.Add($"远程规则 {rule.Id}: 风险等级({rule.Risk})高于内置({existing.Rule.Risk})，已拒绝");
                continue;
            }
            byId[rule.Id] = new LoadedRule(rule, RuleSource.Remote, file);
        }
    }

    /// <summary>JSON 反序列化选项：大小写不敏感、支持注释/尾逗号、枚举大小写不敏感。</summary>
    public static JsonSerializerOptions CreateJsonOptions()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            ReadCommentHandling = JsonCommentHandling.Skip,
            AllowTrailingCommas = true,
        };
        options.Converters.Add(new FlexibleEnumConverter<RiskLevel>());
        options.Converters.Add(new FlexibleEnumConverter<RuleCategory>());
        options.Converters.Add(new FlexibleEnumConverter<VerificationLevel>());
        return options;
    }

    private static bool TryParse(string json, out CleanRule? rule, out string? error)
    {
        rule = null;
        error = null;
        try
        {
            rule = JsonSerializer.Deserialize<CleanRule>(json, CreateJsonOptions());
            if (rule is null) { error = "JSON 为空或结构不匹配"; return false; }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException or InvalidOperationException)
        {
            error = ex.Message;
            return false;
        }
    }

    private static IEnumerable<(string Json, string Name)> ReadEmbeddedRules()
    {
        var asm = typeof(RuleLoader).Assembly;
        const string prefix = "DiskAnalyzer.Services.Cleaning.Rules.Embedded.";
        foreach (var name in asm.GetManifestResourceNames())
        {
            if (!name.StartsWith(prefix, StringComparison.Ordinal)) continue;
            if (!name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
            using var stream = asm.GetManifestResourceStream(name);
            if (stream is null) continue;
            using var reader = new StreamReader(stream);
            yield return (reader.ReadToEnd(), name);
        }
    }

    /// <summary>大小写不敏感的枚举 JSON 转换器（用于 RiskLevel 等）。</summary>
    private sealed class FlexibleEnumConverter<T> : JsonConverter<T> where T : struct, Enum
    {
        public override T Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        {
            var s = reader.GetString();
            if (s is not null && Enum.TryParse<T>(s, ignoreCase: true, out var v)) return v;
            throw new JsonException($"无法解析枚举 {typeof(T).Name}: '{s}'");
        }

        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options)
            => writer.WriteStringValue(value.ToString());
    }
}
