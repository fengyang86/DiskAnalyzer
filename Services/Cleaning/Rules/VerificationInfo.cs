using System;
using System.Globalization;
using DiskAnalyzer.Localization;

namespace DiskAnalyzer.Services.Cleaning.Rules;

/// <summary>
/// 规则可信度的计算与展示：把"验证等级 + 验证日期 + 验证环境"聚合成
/// UI 上的一个徽标。AI 可以批量生成规则，但"实测过、敢删"这个事实只能靠人积累，
/// 这里就是把它变成用户可见的信任信号。
/// </summary>
public static class VerificationInfo
{
    /// <summary>超过这个天数未复核，标记为"可能过时"（软件更新常导致路径变更）。</summary>
    public const int StaleDays = 180;

    /// <summary>可信度状态。</summary>
    public enum Trust
    {
        /// <summary>未实测。</summary>
        Unverified,

        /// <summary>已实测且在时效内。</summary>
        Verified,

        /// <summary>已实测但超过复核周期，可能因软件升级而过时。</summary>
        Stale,
    }

    /// <summary>计算规则当前的可信度状态。</summary>
    public static Trust Evaluate(CleanRule rule, DateTime? now = null)
    {
        if (rule.Verification == VerificationLevel.Unverified)
            return Trust.Unverified;

        var date = ParseDate(rule.LastVerified);
        if (date is null)
            return Trust.Unverified;   // 声称验证过但没有日期，不可信

        var today = now ?? DateTime.Today;
        return (today - date.Value).TotalDays > StaleDays ? Trust.Stale : Trust.Verified;
    }

    /// <summary>徽标文本（列表/卡片上显示）。</summary>
    public static string Badge(CleanRule rule) => Loc.T(Evaluate(rule) switch
    {
        Trust.Verified => "✅ 已实测",
        Trust.Stale => "🕐 待复核",
        _ => "⚠️ 未实测",
    });

    /// <summary>悬停详情：告诉用户凭什么相信这条规则。</summary>
    public static string Detail(CleanRule rule)
    {
        var trust = Evaluate(rule);
        if (trust == Trust.Unverified)
            return Loc.T("这条规则尚未在真实环境实测，清理前请自行确认路径内容。");

        var date = ParseDate(rule.LastVerified);
        var parts = new System.Collections.Generic.List<string>();
        parts.Add(Loc.F("验证日期：{0:yyyy-MM-dd}", date));
        if (!string.IsNullOrWhiteSpace(rule.VerifiedEnvironment))
            parts.Add(Loc.F("验证环境：{0}", Loc.T(rule.VerifiedEnvironment)));
        if (!string.IsNullOrWhiteSpace(rule.VerifiedBy))
            parts.Add(Loc.F("验证者：{0}", Loc.T(rule.VerifiedBy)));

        if (trust == Trust.Stale)
        {
            var days = (int)(DateTime.Today - date!.Value).TotalDays;
            parts.Add(Loc.F("⚠ 距今 {0} 天未复核，软件可能已变更缓存位置。", days));
        }
        return string.Join("\n", parts);
    }

    /// <summary>解析 yyyy-MM-dd；格式错误返回 null（视为未验证）。</summary>
    public static DateTime? ParseDate(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        return DateTime.TryParseExact(text.Trim(), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d : null;
    }
}
