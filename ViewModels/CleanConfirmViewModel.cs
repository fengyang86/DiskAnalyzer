using System;
using System.Collections.Generic;
using System.Linq;
using CommunityToolkit.Mvvm.ComponentModel;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services;
using DiskAnalyzer.Services.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;

namespace DiskAnalyzer.ViewModels;

/// <summary>确认页中一个清理类目的卡片数据。</summary>
public sealed class ConfirmRow
{
    private const int TopPreviewCount = 5;

    public ICleaner Cleaner { get; }
    public long Reclaimable { get; }

    public string Name => Cleaner.Name;
    public string Description => Cleaner.Description;
    public RiskLevel Risk => Cleaner.Risk;

    /// <summary>风险等级布尔标记（供卡片风险徽标/色条按类绑定）。</summary>
    public bool IsSafe => Cleaner.Risk == RiskLevel.Safe;
    public bool IsCaution => Cleaner.Risk == RiskLevel.Caution;
    public bool IsDangerous => Cleaner.Risk == RiskLevel.Dangerous;

    public string RiskGlyph => Cleaner.Risk switch
    {
        RiskLevel.Safe => "🟢",
        RiskLevel.Caution => "🟡",
        _ => "🔴",
    };
    public string RiskText => Cleaner.Risk switch
    {
        RiskLevel.Safe => "安全",
        RiskLevel.Caution => "谨慎",
        _ => "危险",
    };
    public string ReclaimableText => Reclaimable > 0 ? SizeFormatter.Format(Reclaimable) : "—";
    public bool RequiresElevation => Cleaner.RequiresElevation;
    public string RequiresElevationText => RequiresElevation ? "（需管理员权限）" : "";

    public string After => Cleaner.Impact?.After ?? "";
    public IReadOnlyList<string> Warnings => Cleaner.Impact?.Warnings ?? new List<string>();
    public bool Irreversible => Cleaner.Impact?.Irreversible == true;
    public bool HasWarnings => Warnings.Count > 0;
    public bool HasAfter => After.Length > 0;

    /// <summary>可信度徽标（确认页也展示，让用户在删之前看到"这条规则可不可信"）。</summary>
    public string TrustBadge => Cleaner is RuleBasedCleaner rc ? VerificationInfo.Badge(rc.Rule) : "";
    public string TrustDetail => Cleaner is RuleBasedCleaner rc ? VerificationInfo.Detail(rc.Rule) : "";
    public bool HasTrustBadge => Cleaner is RuleBasedCleaner;

    /// <summary>标题行是否还有额外元信息（权限 / 可信度徽标）。</summary>
    public bool HasMeta => RequiresElevation || HasTrustBadge;

    /// <summary>扫描后保留的清理项快照（Top-N 大文件预览）。</summary>
    public IReadOnlyList<string> TopItems { get; }
    public string MoreText { get; }
    public bool HasTopItems => TopItems.Count > 0;
    public bool HasMoreText => MoreText.Length > 0;

    /// <summary>该清理类目匹配到的条目总数（回收站等系统清理器可能为 0）。</summary>
    public int ItemCount => Cleaner.Items.Count;
    public string ItemCountText => $"{ItemCount:N0} 项";

    public ConfirmRow(ICleaner cleaner)
    {
        Cleaner = cleaner;
        Reclaimable = cleaner.ReclaimableSize;

        var items = cleaner.Items
            .OrderByDescending(i => i.Size)
            .Take(TopPreviewCount)
            .Select(i => $"{SizeFormatter.Format(i.Size)}  {i.Path}")
            .ToList();
        TopItems = items;

        var remaining = cleaner.Items.Count - TopPreviewCount;
        MoreText = remaining > 0 ? $"… 另有 {remaining:N0} 项" : "";
    }
}

/// <summary>
/// 清理前确认页：总览、逐类影响说明、Top-N 预览、锁定检测提示、
/// Dangerous 类目的独立二次确认（勾选"我已知晓风险"后才能确认清理）。
/// </summary>
public sealed partial class CleanConfirmViewModel : ObservableObject
{
    public IReadOnlyList<ConfirmRow> Rows { get; }
    public long TotalReclaimable { get; }
    public string TotalReclaimableText => SizeFormatter.Format(TotalReclaimable);
    public bool HasDangerous { get; }
    public int LockedCount { get; }
    public bool HasLockedFiles => LockedCount > 0;
    public string LockedHint { get; }

    /// <summary>风险分布（安全 / 谨慎 / 危险 的类目数），用于顶部摘要标签。</summary>
    public int SafeCount { get; }
    public int CautionCount { get; }
    public int DangerousCount { get; }
    public bool HasSafe => SafeCount > 0;
    public bool HasCaution => CautionCount > 0;
    public string SafeSummary => $"安全 {SafeCount}";
    public string CautionSummary => $"谨慎 {CautionCount}";
    public string DangerousSummary => $"危险 {DangerousCount}";
    public int RowCount => Rows.Count;
    public string RowCountText => $"共 {RowCount} 类";

    public string RiskSummary => $"安全 {SafeCount} · 谨慎 {CautionCount} · 危险 {DangerousCount}";

    [ObservableProperty] private bool _acknowledgeRisk;

    /// <summary>存在 Dangerous 类目时必须先勾选风险确认。</summary>
    public bool CanConfirm => !HasDangerous || AcknowledgeRisk;

    partial void OnAcknowledgeRiskChanged(bool value)
        => OnPropertyChanged(nameof(CanConfirm));

    public CleanConfirmViewModel(IReadOnlyList<ICleaner> selected)
    {
        var rows = selected.Select(c => new ConfirmRow(c)).ToList();
        Rows = rows;
        TotalReclaimable = selected.Sum(c => c.ReclaimableSize);

        int safe = 0, caution = 0, dangerous = 0;
        foreach (var row in rows)
        {
            switch (row.Risk)
            {
                case RiskLevel.Safe: safe++; break;
                case RiskLevel.Caution: caution++; break;
                default: dangerous++; break;
            }
        }
        SafeCount = safe;
        CautionCount = caution;
        DangerousCount = dangerous;
        HasDangerous = dangerous > 0;

        var locked = FileLockDetector.DetectLocked(selected);
        LockedCount = locked.Count;
        LockedHint = locked.Count > 0
            ? $"检测到 {locked.Count:N0} 个文件可能被占用（如：{string.Join("；", locked.Take(2))}）。建议先关闭相关应用后再清理。"
            : "";
    }
}