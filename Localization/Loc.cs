using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.Json;

namespace DiskAnalyzer.Localization;

/// <summary>A selectable UI language (Code = file/culture code, DisplayName = shown in the language picker).</summary>
public sealed record LanguageOption(string Code, string DisplayName);

/// <summary>
/// 轻量本地化框架（无第三方依赖、可扩展多语言）：
///   • 源文本（当前默认中文）就是 key；英文等翻译放在内嵌资源 `Localization/&lt;lang&gt;.*.json` 里，
///     缺词条时自动回退到源文本（不会出现空白界面）。
///   • 新增语言：在 <see cref="SupportedCodes"/> 加一项 + 添加 `Localization/&lt;code&gt;.&lt;area&gt;.json`
///     （可拆多个分区文件，加载时合并），无需改动任何界面代码。
///   • 语言在启动时由 <see cref="Initialize"/> 决定：`--`环境变量 DISKANALYZER_LANG &gt; 用户设置
///     （%APPDATA%\DiskAnalyzer\settings.json 的 language）&gt; 系统 UI 语言（中文系→zh-CN，其余→en）。
///   • 运行中切换语言由设置页保存并提示重启（Avalonia 已构建的文本绑定不热替换，重启最稳妥）。
/// </summary>
public static class Loc
{
    public const string ChineseSimplified = "zh-CN";
    public const string English = "en";
    private const string ResourcePrefix = "DiskAnalyzer.Localization.";

    public static IReadOnlyList<LanguageOption> Languages { get; } = new[]
    {
        new LanguageOption(ChineseSimplified, "简体中文"),
        new LanguageOption(English, "English"),
    };

    private static readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> CatalogCache =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly IReadOnlyDictionary<string, string> Empty =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static volatile string _current = ChineseSimplified;
    private static volatile IReadOnlyDictionary<string, string> _catalog = Empty;

    /// <summary>Currently applied language code.</summary>
    public static string CurrentLanguage => _current;

    /// <summary>Normalizes aliases (zh, zh-Hans, zh-CN → zh-CN; en, en-US → en); unknown → zh-CN.</summary>
    public static string NormalizeLanguage(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return ChineseSimplified;
        var v = raw.Trim().Replace('_', '-').ToLowerInvariant();
        if (v.StartsWith("zh", StringComparison.Ordinal)) return ChineseSimplified;
        if (v.StartsWith("en", StringComparison.Ordinal)) return English;
        var exact = Languages.FirstOrDefault(l => string.Equals(l.Code, v, StringComparison.OrdinalIgnoreCase));
        return exact?.Code ?? ChineseSimplified;
    }

    /// <summary>Called once at process start (Program.Main) before any UI / CLI output is produced.</summary>
    public static void Initialize(string? overrideLanguage = null, string? preferencesPath = null)
    {
        var requested = overrideLanguage;
        if (string.IsNullOrWhiteSpace(requested))
            requested = Environment.GetEnvironmentVariable("DISKANALYZER_LANG");
        if (string.IsNullOrWhiteSpace(requested))
            requested = AppPreferences.Load(preferencesPath).Language;
        if (string.IsNullOrWhiteSpace(requested))
        {
            // First run: follow the OS UI language for Chinese vs non-Chinese.
            var ui = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName;
            requested = string.Equals(ui, "zh", StringComparison.OrdinalIgnoreCase) ? ChineseSimplified : English;
        }
        var lang = NormalizeLanguage(requested);
        _catalog = LoadCatalog(lang);
        _current = lang;
    }

    /// <summary>
    /// Source-text key lookup; missing translations fall back to the source text.
    /// Optional <paramref name="context"/> selects a context-specific translation whose
    /// catalog key is "source|context" (e.g. "文件夹|plural" → "Folders" while the base
    /// "文件夹" → "Folder"); zh-CN always returns the source text unchanged.
    /// </summary>
    public static string T(string? source, string? context = null)
    {
        if (string.IsNullOrEmpty(source)) return "";
        if (!string.IsNullOrEmpty(context)
            && _catalog.TryGetValue(source + "|" + context, out var contextual) && contextual.Length > 0)
            return contextual;
        return _catalog.TryGetValue(source, out var translated) && translated.Length > 0 ? translated : source;
    }

    /// <summary>Formatted lookup: the key/template and its arguments are passed to string.Format.</summary>
    public static string F(string? sourceTemplate, params object?[] args)
    {
        var template = T(sourceTemplate);
        if (args is null || args.Length == 0) return template;
        try { return string.Format(CultureInfo.CurrentCulture, template, args); }
        catch (FormatException) { return template; }
    }

    /// <summary>Pure translation helper (tests / tooling): does not change the applied language.</summary>
    public static string Translate(string? source, string language)
    {
        if (string.IsNullOrEmpty(source)) return "";
        var lang = NormalizeLanguage(language);
        if (lang == ChineseSimplified) return source;
        return LoadCatalog(lang).TryGetValue(source, out var translated) && translated.Length > 0 ? translated : source;
    }

    /// <summary>Loads and merges all embedded `Localization/&lt;lang&gt;.*.json` dictionaries.</summary>
    public static IReadOnlyDictionary<string, string> LoadCatalog(string language)
    {
        var lang = NormalizeLanguage(language);
        return CatalogCache.GetOrAdd(lang, static l =>
        {
            if (l == ChineseSimplified) return Empty;
            var merged = new Dictionary<string, string>(StringComparer.Ordinal);
            var prefix = ResourcePrefix + l + ".";
            var asm = typeof(Loc).Assembly;
            foreach (var name in asm.GetManifestResourceNames()
                         .Where(n => n.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                     && n.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
                         .OrderBy(n => n, StringComparer.OrdinalIgnoreCase))
            {
                try
                {
                    using var stream = asm.GetManifestResourceStream(name);
                    if (stream is null) continue;
                    using var reader = new StreamReader(stream);
                    var json = reader.ReadToEnd();
                    var part = JsonSerializer.Deserialize<Dictionary<string, string>>(json, new JsonSerializerOptions
                    {
                        ReadCommentHandling = JsonCommentHandling.Skip,
                        AllowTrailingCommas = true,
                    });
                    if (part is null) continue;
                    foreach (var kv in part)
                        if (!string.IsNullOrEmpty(kv.Key) && kv.Value is not null)
                            merged[kv.Key] = kv.Value;
                }
                catch
                {
                    // A broken translation fragment must never crash the app: ignore it and keep
                    // the remaining fragments + source-text fallback.
                }
            }
            return merged;
        });
    }

    /// <summary>Names of embedded translation fragments (diagnostics / tests).</summary>
    public static IReadOnlyList<string> EmbeddedFragmentNames
        => typeof(Loc).Assembly.GetManifestResourceNames()
            .Where(n => n.StartsWith(ResourcePrefix, StringComparison.OrdinalIgnoreCase))
            .OrderBy(n => n, StringComparer.OrdinalIgnoreCase).ToList();
}

/// <summary>Persisted preferences needed before the UI is built (currently the UI language).</summary>
public sealed class AppPreferences
{
    public string Language { get; set; } = "";

    public static string DefaultPath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "DiskAnalyzer", "settings.json");

    public static AppPreferences Load(string? path = null)
    {
        try
        {
            var p = path ?? DefaultPath;
            if (!File.Exists(p)) return new AppPreferences();
            var prefs = JsonSerializer.Deserialize<AppPreferences>(File.ReadAllText(p), JsonOptions);
            return prefs ?? new AppPreferences();
        }
        catch { return new AppPreferences(); }
    }

    public static void Save(AppPreferences prefs, string? path = null)
    {
        try
        {
            var p = path ?? DefaultPath;
            var dir = Path.GetDirectoryName(p);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = p + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(prefs, JsonOptions));
            File.Move(tmp, p, overwrite: true);
        }
        catch
        {
            // Best effort: failing to remember the language must not break the app.
        }
    }

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };
}
