using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using DiskAnalyzer.Localization;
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
        RiskLevel.Safe => Loc.T("安全"),
        RiskLevel.Caution => Loc.T("谨慎"),
        _ => Loc.T("危险"),
    };
    public string ReclaimableText => Reclaimable > 0 ? SizeFormatter.Format(Reclaimable) : "—";
    public bool RequiresElevation => Cleaner.RequiresElevation;
    public string RequiresElevationText => RequiresElevation ? Loc.T("（需管理员权限）") : "";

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
    public string ItemCountText => Loc.F("{0:N0} 项", ItemCount);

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
        MoreText = remaining > 0 ? Loc.F("… 另有 {0:N0} 项", remaining) : "";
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

    /// <summary>可能被占用或权限不足的文件数（由后台探测填充；初始为 0）。</summary>
    [ObservableProperty] private int _lockedCount;
    [ObservableProperty] private bool _isDetectingLocks = true;
    [ObservableProperty] private string _lockedHint = "";
    public bool HasLockedFiles => LockedCount > 0;
    partial void OnLockedCountChanged(int value) => OnPropertyChanged(nameof(HasLockedFiles));

    /// <summary>后台占用探测任务；测试/调用方可以 await（对话框本身不等待它）。</summary>
    public Task LockDetectionTask { get; }

    /// <summary>风险分布（安全 / 谨慎 / 危险 的类目数），用于顶部摘要标签。</summary>
    public int SafeCount { get; }
    public int CautionCount { get; }
    public int DangerousCount { get; }
    public bool HasSafe => SafeCount > 0;
    public bool HasCaution => CautionCount > 0;
    public string SafeSummary => Loc.F("安全 {0}", SafeCount);
    public string CautionSummary => Loc.F("谨慎 {0}", CautionCount);
    public string DangerousSummary => Loc.F("危险 {0}", DangerousCount);
    public int RowCount => Rows.Count;
    public string RowCountText => Loc.F("共 {0} 类", RowCount);

    public string RiskSummary => Loc.F("安全 {0} · 谨慎 {1} · 危险 {2}", SafeCount, CautionCount, DangerousCount);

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

        // 占用探测放到后台线程：确认页先立即弹出，不会被慢盘/网络路径或大量文件打开卡住 UI。
        LockDetectionTask = DetectLocksAsync(selected);
    }

    private async Task DetectLocksAsync(IReadOnlyList<ICleaner> selected)
    {
        try
        {
            // 在 UI 线程上快照候选（只读 Items），实际打开文件/探测全部在后台线程进行。
            var samples = FileLockDetector.SelectSamples(selected);
            var blocked = await Task.Run(() => FileLockDetector.ProbeSamples(samples)).ConfigureAwait(true);
            LockedCount = blocked.Count;
            LockedHint = blocked.Count > 0
                ? Loc.F("检测到 {0:N0} 个文件可能被占用或权限不足（如：{1}）。建议先关闭相关应用后再清理；清理时被占用/权限不足的项会被跳过并写入报告。",
                    blocked.Count, string.Join(Loc.T("；"), blocked.Take(2)))
                : "";
        }
        catch (Exception ex)
        {
            // 探测只是提示，失败不能影响确认/清理流程。
            LockedHint = Loc.F("占用检测未能完成（{0}）；不影响清理，失败项会在报告中列出。", ex.Message);
        }
        finally
        {
            IsDetectingLocks = false;
        }
    }
}
