using System.Collections.Generic;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Models.Cleaning;

namespace DiskAnalyzer.Services.Cleaning.Rules;

/// <summary>规则分类（库浏览按此分组）。</summary>
public enum RuleCategory
{
    System,    // 系统级（Windows 自身）
    Browser,   // 浏览器
    Dev,       // 开发工具
    Chat,      // 即时通讯
    Media,     // 影音媒体
    Office,    // 办公软件
    Game,      // 游戏
    Other,     // 其他
}

/// <summary>分类的显示名与图标（库浏览器分组头）。</summary>
public static class RuleCategoryInfo
{
    public static string Name(RuleCategory c) => Loc.T(c switch
    {
        RuleCategory.System => "系统",
        RuleCategory.Browser => "浏览器",
        RuleCategory.Dev => "开发工具",
        RuleCategory.Chat => "即时通讯",
        RuleCategory.Media => "影音媒体",
        RuleCategory.Office => "办公软件",
        RuleCategory.Game => "游戏",
        _ => "其他",
    });

    public static string Icon(RuleCategory c) => c switch
    {
        RuleCategory.System => "🖥️",
        RuleCategory.Browser => "🌐",
        RuleCategory.Dev => "🛠️",
        RuleCategory.Chat => "💬",
        RuleCategory.Media => "🎬",
        RuleCategory.Office => "📊",
        RuleCategory.Game => "🎮",
        _ => "📦",
    };
}
/// <summary>规则的实测验证等级（可信度信号，UI 展示徽标）。</summary>
public enum VerificationLevel
{
    /// <summary>尚未实测：路径来自文档/常识，未在真实环境确认。</summary>
    Unverified,

    /// <summary>社区贡献者实测确认。</summary>
    CommunityVerified,

    /// <summary>官方维护者实测确认（随版本发布）。</summary>
    OfficialVerified,
}

/// <summary>
/// 一条完整清理规则（JSON 反序列化目标）。路径型清理的目标位置与匹配条件
/// 全部数据化：软件缓存位置变更只需改规则数据，无需改代码、无需发版。
/// </summary>
public sealed class CleanRule
{
    /// <summary>稳定唯一标识，如 "browser.chromium.cache"。用户规则以同 Id 覆盖内置规则。</summary>
    public required string Id { get; init; }

    /// <summary>显示名，如 "浏览器缓存 (Chromium)"。</summary>
    public required string Name { get; init; }

    /// <summary>一句话说明（展示在清理列表）。</summary>
    public required string Description { get; init; }

    /// <summary>静态风险分级，驱动默认勾选状态与确认强度。</summary>
    public RiskLevel Risk { get; init; }

    /// <summary>是否需要管理员权限才能完整清理。</summary>
    public bool RequiresElevation { get; init; }

    /// <summary>
    /// 回收站失败时是否允许永久删除。不填时按风险分级默认：
    /// Safe=true，Caution/Dangerous=false（回收失败则跳过，避免不可逆删除）。
    /// </summary>
    public bool? AllowPermanentFallback { get; init; }

    /// <summary>结构化影响说明（清理前确认页展示）。</summary>
    public ImpactInfo? Impact { get; init; }

    /// <summary>目标位置列表（至少一条）。</summary>
    public List<LocationRule> Locations { get; init; } = new();

    /// <summary>库分类（默认 Other），清理页按此分组展示。</summary>
    public RuleCategory Category { get; init; } = RuleCategory.Other;

    /// <summary>所属软件名（如 "Google Chrome"），用于库浏览按软件定位。</summary>
    public string? AppName { get; init; }

    /// <summary>图标（emoji，可选）。</summary>
    public string? Icon { get; init; }

    /// <summary>最后验证日期（yyyy-MM-dd，可选），库浏览中提示规则时效。</summary>
    public string? LastVerified { get; init; }

    /// <summary>实测验证等级（默认 Unverified）。这是"敢删"的可信度来源。</summary>
    public VerificationLevel Verification { get; init; } = VerificationLevel.Unverified;

    /// <summary>验证环境（如 "Windows 11 24H2, Chrome 131"），让用户看到验证依据。</summary>
    public string? VerifiedEnvironment { get; init; }

    /// <summary>验证者（官方 / 社区贡献者标识）。</summary>
    public string? VerifiedBy { get; init; }

    public bool EffectiveAllowPermanentFallback => AllowPermanentFallback ?? Risk == RiskLevel.Safe;
}

/// <summary>规则内的一个目标位置：在 Root 下按 Match 定位目录，可选 Filter 筛文件。</summary>
public sealed class LocationRule
{
    /// <summary>根：环境变量占位符（%LOCALAPPDATA% 等）或用户规则的绝对路径。</summary>
    public required string Root { get; init; }

    /// <summary>
    /// 相对路径 glob（如 Google/Chrome/User Data/{Default,Profile*}）。
    /// 空串 / "." 表示 Root 自身（在其内递归筛选）。支持 * ? {A,B}，不支持 **。
    /// </summary>
    public required string Match { get; init; }

    /// <summary>可选：在匹配到的目录内按条件筛选文件。</summary>
    public Filter? Filter { get; init; }

    /// <summary>true=删除整个匹配目录；false=仅清理其中匹配的文件与空目录。</summary>
    public bool DeleteRootItself { get; init; }
}

/// <summary>文件级筛选条件（均可选，多个条件同时满足才匹配）。</summary>
public sealed class Filter
{
    /// <summary>扩展名（带点，如 ".log"），大小写不敏感。</summary>
    public string[]? Extensions { get; init; }

    /// <summary>文件名前缀，如 ["thumbcache_", "iconcache_"]。</summary>
    public string[]? NamePrefixes { get; init; }

    /// <summary>文件名 glob（段内通配），如 ["*.tmp"]。</summary>
    public string[]? NamePatterns { get; init; }

    /// <summary>最小修改年龄（天），只匹配早于该阈值的文件；0=不限制。</summary>
    public int MinAgeDays { get; init; }

    /// <summary>最小文件大小（字节），只匹配不小于该值的文件。</summary>
    public long? MinSizeBytes { get; init; }

    /// <summary>true=只收集空目录（不收集文件）。</summary>
    public bool OnlyEmptyDirectories { get; init; }
}
