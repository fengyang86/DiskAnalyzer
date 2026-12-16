using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services;
using DiskAnalyzer.Services.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;

namespace DiskAnalyzer.ViewModels;

/// <summary>风险筛选档位（"全部" + 三档风险）。</summary>
public enum RiskFilter
{
    All,
    Safe,
    Caution,
    Dangerous,
}

public partial class CleanViewModel : ObservableObject
{
    private readonly DiskCleanerService _service = new();
    private CancellationTokenSource? _cts;
    private bool _suppressRebuild;
    private IReadOnlyList<ScanErrorInfo> _lastScanErrors = Array.Empty<ScanErrorInfo>();

    public ObservableCollection<CleanerRow> Rows { get; } = new();

    /// <summary>按分类分组的库浏览集合（完整库；Rows 为内部数据，测试依赖其结构）。</summary>
    public ObservableCollection<CategoryGroup> Groups { get; } = new();

    /// <summary>按当前筛选条件重建的分组视图（清空/搜索/分类/风险/已实测过滤的结果）。</summary>
    public ObservableCollection<VisibleCategoryGroup> VisibleGroups { get; } = new();

    /// <summary>左侧分类导航："全部" + 各分类（带条数与可释放大小）。</summary>
    public ObservableCollection<CategoryFilterItem> Categories { get; } = new();

    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private bool _isCleaning;
    [ObservableProperty] private string _statusText = Loc.T("点击「扫描垃圾」查看每项可释放空间。");
    [ObservableProperty] private long _totalReclaimable;
    [ObservableProperty] private long _totalFreed;
    [ObservableProperty] private bool _isElevated = ElevationService.IsRunningAsAdministrator();

    /// <summary>是否至少完成过一次扫描（用于"尚未扫描"占位与"很干净"提示）。</summary>
    [ObservableProperty] private bool _hasScanned;

    /// <summary>扫描/清理进度（ProgressBar 绑定）。</summary>
    [ObservableProperty] private double _progressValue;
    [ObservableProperty] private double _progressMaximum = 1;

    // ── 筛选状态 ─────────────────────────────────────────────
    [ObservableProperty] private string _searchText = "";
    [ObservableProperty] private RuleCategory? _selectedCategory;
    [ObservableProperty] private RiskFilter _riskFilter = RiskFilter.All;
    [ObservableProperty] private bool _onlyVerified;

    // ── 选中汇总 ─────────────────────────────────────────────
    [ObservableProperty] private int _selectedCount;
    /// <summary>勾选行中真正有可清理内容（含 0 字节空目录命中）的行数。</summary>
    [ObservableProperty] private int _selectedFindingCount;
    [ObservableProperty] private long _selectedReclaimable;

    // Re-evaluate command availability whenever the busy flags flip.
    partial void OnIsScanningChanged(bool value)
    {
        ScanCommand.NotifyCanExecuteChanged();
        CleanCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(OrIsScanningCleaning));
        OnPropertyChanged(nameof(ScanButtonText));
        OnPropertyChanged(nameof(ShowAllCleanHint));
        OnPropertyChanged(nameof(ReclaimableHintText));
        OnPropertyChanged(nameof(CanModifySelection));
    }
    partial void OnIsCleaningChanged(bool value)
    {
        ScanCommand.NotifyCanExecuteChanged();
        CleanCommand.NotifyCanExecuteChanged();
        OnPropertyChanged(nameof(OrIsScanningCleaning));
        OnPropertyChanged(nameof(ShowAllCleanHint));
        OnPropertyChanged(nameof(CanModifySelection));
    }

    partial void OnTotalReclaimableChanged(long value)
    {
        OnPropertyChanged(nameof(TotalReclaimableText));
        OnPropertyChanged(nameof(ReclaimableCardText));
        OnPropertyChanged(nameof(ShowAllCleanHint));
    }
    partial void OnTotalFreedChanged(long value)
        => OnPropertyChanged(nameof(TotalFreedText));
    partial void OnHasScannedChanged(bool value)
    {
        OnPropertyChanged(nameof(ReclaimableCardText));
        OnPropertyChanged(nameof(ReclaimableHintText));
        OnPropertyChanged(nameof(SelectedHintText));
        OnPropertyChanged(nameof(ShowAllCleanHint));
        CleanCommand.NotifyCanExecuteChanged();
    }
    partial void OnProgressValueChanged(double value) => OnPropertyChanged(nameof(ProgressText));
    partial void OnProgressMaximumChanged(double value) => OnPropertyChanged(nameof(ProgressText));

    partial void OnSearchTextChanged(string value)
    {
        OnPropertyChanged(nameof(HasSearchText));
        OnPropertyChanged(nameof(HasActiveFilters));
        RebuildVisibleGroups();
    }
    partial void OnSelectedCategoryChanged(RuleCategory? value)
    {
        SyncCategorySelection();
        OnPropertyChanged(nameof(HasActiveFilters));
        RebuildVisibleGroups();
    }
    partial void OnRiskFilterChanged(RiskFilter value)
    {
        OnPropertyChanged(nameof(IsRiskAllSelected));
        OnPropertyChanged(nameof(IsRiskSafeSelected));
        OnPropertyChanged(nameof(IsRiskCautionSelected));
        OnPropertyChanged(nameof(IsRiskDangerousSelected));
        OnPropertyChanged(nameof(HasActiveFilters));
        RebuildVisibleGroups();
    }
    partial void OnOnlyVerifiedChanged(bool value)
    {
        OnPropertyChanged(nameof(HasActiveFilters));
        RebuildVisibleGroups();
    }

    partial void OnSelectedCountChanged(int value)
    {
        OnPropertyChanged(nameof(SelectedCountText));
        OnPropertyChanged(nameof(CleanSelectedText));
        OnPropertyChanged(nameof(SelectedHintText));
        CleanCommand.NotifyCanExecuteChanged();
    }
    partial void OnSelectedFindingCountChanged(int value)
    {
        OnPropertyChanged(nameof(CleanSelectedText));
        OnPropertyChanged(nameof(SelectedHintText));
        CleanCommand.NotifyCanExecuteChanged();
    }
    partial void OnSelectedReclaimableChanged(long value)
    {
        OnPropertyChanged(nameof(SelectedReclaimableText));
        OnPropertyChanged(nameof(SelectedHintText));
        CleanCommand.NotifyCanExecuteChanged();
    }

    public string TotalReclaimableText => SizeFormatter.Format(TotalReclaimable);
    public string TotalFreedText => SizeFormatter.Format(TotalFreed);

    /// <summary>顶部"可释放"统计卡：首次扫描前显示占位符。</summary>
    public string ReclaimableCardText => HasScanned ? TotalReclaimableText : "—";
    public string ReclaimableHintText => !HasScanned
        ? Loc.T("尚未扫描")
        : Loc.F("全部 {0} 项扫描结果", Rows.Count);

    /// <summary>当前磁盘分析的路径上下文（由主窗口同步，用于展示"基于哪次分析"）。</summary>
    private string _analysisPath = "";
    public string AnalysisPath { get => _analysisPath; set { if (SetProperty(ref _analysisPath, value)) OnPropertyChanged(nameof(AnalysisPathText)); } }
    public string AnalysisPathText => string.IsNullOrEmpty(AnalysisPath) ? Loc.T("未指定分析路径") : AnalysisPath;

    /// <summary>清理完成事件（主窗口订阅后自动重新分析磁盘占用，实现"清理→分析联动"）。</summary>
    public event Action? CleanCompleted;

    /// <summary>规则加载/校验失败信息（UI 横幅提示，不影响其他规则）。</summary>
    public IReadOnlyList<string> LoadErrors => _service.LoadErrors;
    public bool HasLoadErrors => _service.LoadErrors.Count > 0;
    public string LoadErrorsText => _service.LoadErrors.Count == 1
        ? _service.LoadErrors[0]
        : Loc.F("{0} 条规则加载失败：{1}", _service.LoadErrors.Count, _service.LoadErrors[0]);

    /// <summary>
    /// 最近一次扫描中被隔离的单条规则失败（磁盘访问受限/规则异常等）。
    /// 失败项不会阻断其它规则：其余结果照常展示，这里仅做轻量提示。
    /// </summary>
    public IReadOnlyList<ScanErrorInfo> ScanErrors => _lastScanErrors;
    public bool HasScanErrors => _lastScanErrors.Count > 0;
    public string ScanErrorsText => _lastScanErrors.Count == 1
        ? Loc.F("1 条规则扫描受限：{0}", _lastScanErrors[0].CleanerName)
        : Loc.F("{0} 条规则扫描受限，其余结果不受影响", _lastScanErrors.Count);
    public string ScanErrorsDetailText => string.Join("\n",
        _lastScanErrors.Select(e => $"{e.CleanerName}: {e.Message}"));

    private void NotifyScanErrors()
    {
        OnPropertyChanged(nameof(ScanErrors));
        OnPropertyChanged(nameof(HasScanErrors));
        OnPropertyChanged(nameof(ScanErrorsText));
        OnPropertyChanged(nameof(ScanErrorsDetailText));
        OnPropertyChanged(nameof(ShowAllCleanHint));
    }

    // True when either a scan or a clean is running - drives the Cancel button visibility.
    public bool OrIsScanningCleaning => IsScanning || IsCleaning;

    /// <summary>由视图注入：清理前打开确认页，返回用户是否确认（null 时跳过确认直接清理）。</summary>
    public Func<IReadOnlyList<ICleaner>, Task<bool>>? ConfirmCleanAsync { get; set; }

    /// <summary>由视图注入：清理完成后展示报告页。</summary>
    public Func<CleanResult, Task>? ShowReportAsync { get; set; }

    // ── 派生状态：按钮/统计卡/工具栏 ─────────────────────────
    public string ScanButtonText => IsScanning ? Loc.T("扫描中…") : Loc.T("扫描垃圾");
    public string ProgressText => $"{ProgressValue:0}/{ProgressMaximum:0}";

    public string SelectedCountText => Loc.F("{0} 项", SelectedCount);
    public string SelectedReclaimableText => SelectedReclaimable > 0 ? SizeFormatter.Format(SelectedReclaimable) : "—";
    /// <summary>已勾选但被当前筛选条件隐藏的行数（全选类操作只作用于可见行，隐藏的已选项仍会被清理）。</summary>
    public int HiddenSelectedCount
    {
        get
        {
            if (Rows.Count == 0) return 0;
            var visible = new HashSet<CleanerRow>();
            foreach (var g in VisibleGroups)
                foreach (var r in g.Rows) visible.Add(r);
            return Rows.Count(r => r.IsChecked && !visible.Contains(r));
        }
    }

    public string SelectedHintText
    {
        get
        {
            if (SelectedCount == 0) return Loc.T("勾选卡片加入清理");
            var hidden = HiddenSelectedCount;
            var suffix = hidden > 0 ? Loc.F("（含 {0} 项被筛选隐藏）", hidden) : "";
            if (SelectedFindingCount == 0)
                return (HasScanned ? Loc.T("所选暂无可清理项") : Loc.T("先扫描再勾选")) + suffix;
            if (SelectedReclaimable > 0)
                return Loc.F("预计释放 {0}", SizeFormatter.Format(SelectedReclaimable)) + suffix;
            return Loc.T("所选为 0 字节空目录/文件，预计释放 0 B") + suffix;
        }
    }
    public string CleanSelectedText => Loc.F("清理选中 · {0} 项", SelectedFindingCount);

    /// <summary>规则库统计卡：34 项 · 7 分类 / 32 条规则 + 2 个系统清理器。</summary>
    public string LibrarySummaryText => Loc.F("{0} 项 · {1} 分类", Rows.Count, Groups.Count);
    public string LibraryDetailText => Loc.F("{0} 规则 + {1} 系统项", RuleCount, SystemCleanerCount);
    public int RuleCount => Rows.Count(r => r.IsRuleBased);
    public int SystemCleanerCount => Rows.Count(r => !r.IsRuleBased);

    /// <summary>扫描完成且总量为 0、且没有受限规则时显示"很干净"提示。</summary>
    public bool ShowAllCleanHint => HasScanned && !IsScanning && !IsCleaning
        && TotalReclaimable == 0 && !HasScanErrors
        && !Rows.Any(r => r.HasFindings); // 只有空目录/0 字节命中时不算“很干净”

    /// <summary>扫描/清理期间禁止批量修改勾选（避免取消后留下误导性的选中态）。</summary>
    public bool CanModifySelection => !IsScanning && !IsCleaning;

    // ── 派生状态：筛选 ───────────────────────────────────────
    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);
    public bool HasActiveFilters => HasSearchText || SelectedCategory is not null
        || RiskFilter != RiskFilter.All || OnlyVerified;
    public int VisibleRowCount => VisibleGroups.Sum(g => g.Rows.Count);
    public bool IsFilterEmpty => VisibleRowCount == 0;
    public string ResultCountText => HasActiveFilters
        ? Loc.F("筛选结果 {0} / {1} 项", VisibleRowCount, Rows.Count)
        : Loc.F("共 {0} 项", Rows.Count);

    public bool IsRiskAllSelected => RiskFilter == RiskFilter.All;
    public bool IsRiskSafeSelected => RiskFilter == RiskFilter.Safe;
    public bool IsRiskCautionSelected => RiskFilter == RiskFilter.Caution;
    public bool IsRiskDangerousSelected => RiskFilter == RiskFilter.Dangerous;

    public CleanViewModel()
    {
        foreach (var c in _service.Cleaners)
        {
            var row = new CleanerRow(c);
            Rows.Add(row);
            row.PropertyChanged += OnRowPropertyChanged;
            var group = Groups.FirstOrDefault(g => g.Category == row.Category);
            if (group is null)
            {
                group = new CategoryGroup(row.Category);
                Groups.Add(group);
            }
            group.Rows.Add(row);
        }
        // Caution/Dangerous start unchecked; Safe starts checked.
        foreach (var row in Rows)
            row.IsChecked = row.Cleaner.Risk == RiskLevel.Safe;

        // 左侧分类导航：全部 + 各分类。
        var allItem = new CategoryFilterItem(null, Loc.T("全部"))
        {
            SelectCommand = new RelayCommand(() => SelectCategory(null)),
        };
        Categories.Add(allItem);
        foreach (var g in Groups)
        {
            var category = g.Category;
            var item = new CategoryFilterItem(category, g.Name)
            {
                SelectCommand = new RelayCommand(() => SelectCategory(category)),
            };
            Categories.Add(item);
        }

        RefreshCategoryRail();
        UpdateSelectionSummary();
        RebuildVisibleGroups();
    }

    private void OnRowPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(CleanerRow.IsChecked) || e.PropertyName == nameof(CleanerRow.Reclaimable)
            || e.PropertyName == nameof(CleanerRow.HasFindings))
            UpdateSelectionSummary();
    }

    /// <summary>把每行可释放大小汇总到所在分组（扫描完成后调用）。</summary>
    internal void RefreshGroupStats()
    {
        foreach (var g in Groups)
            g.Reclaimable = g.Rows.Sum(r => r.Reclaimable);
        RefreshCategoryRail();
    }

    /// <summary>刷新左侧分类导航的条数 / 可释放大小 / 选中态。</summary>
    private void RefreshCategoryRail()
    {
        foreach (var item in Categories)
        {
            if (item.Category is null)
            {
                item.Count = Rows.Count;
                item.Reclaimable = Rows.Sum(r => r.Reclaimable);
            }
            else
            {
                var g = Groups.FirstOrDefault(g => g.Category == item.Category);
                item.Count = g?.Rows.Count ?? 0;
                item.Reclaimable = g?.Reclaimable ?? 0;
            }
            item.IsSelected = SelectedCategory == item.Category;
        }
    }

    private void SyncCategorySelection()
    {
        foreach (var item in Categories)
            item.IsSelected = SelectedCategory == item.Category;
    }

    private void SelectCategory(RuleCategory? category)
    {
        if (SelectedCategory == category)
        {
            SyncCategorySelection();
            return;
        }
        SelectedCategory = category;   // OnSelectedCategoryChanged → Sync + Rebuild
    }

    // ── 筛选 / 可见分组重建 ─────────────────────────────────
    private void RebuildVisibleGroups()
    {
        if (_suppressRebuild) return;

        VisibleGroups.Clear();
        var query = SearchText?.Trim() ?? "";
        foreach (var g in Groups)
        {
            if (SelectedCategory is RuleCategory cat && g.Category != cat) continue;

            var rows = new List<CleanerRow>();
            foreach (var row in g.Rows)
                if (PassesFilter(row, query)) rows.Add(row);
            if (rows.Count == 0) continue;

            VisibleGroups.Add(new VisibleCategoryGroup(g, rows));
        }

        OnPropertyChanged(nameof(VisibleRowCount));
        OnPropertyChanged(nameof(ResultCountText));
        OnPropertyChanged(nameof(IsFilterEmpty));
        OnPropertyChanged(nameof(HasActiveFilters));
        // Filtering changes which rows are visible → the "hidden selected" hint must refresh.
        UpdateSelectionSummary();
    }

    private bool PassesFilter(CleanerRow row, string query)
    {
        if (RiskFilter != RiskFilter.All)
        {
            var wanted = RiskFilter switch
            {
                RiskFilter.Safe => RiskLevel.Safe,
                RiskFilter.Caution => RiskLevel.Caution,
                RiskFilter.Dangerous => RiskLevel.Dangerous,
                _ => RiskLevel.Safe,
            };
            if (row.Risk != wanted) return false;
        }
        if (OnlyVerified && !row.IsTrustVerified) return false;
        if (query.Length > 0 && !MatchesSearch(row, query)) return false;
        return true;
    }

    private static bool MatchesSearch(CleanerRow row, string query)
        => row.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
           || row.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
           || row.AppName.Contains(query, StringComparison.OrdinalIgnoreCase)
           || row.CleanerId.Contains(query, StringComparison.OrdinalIgnoreCase)
           || row.SourceText.Contains(query, StringComparison.OrdinalIgnoreCase)
           || RuleCategoryInfo.Name(row.Category).Contains(query, StringComparison.OrdinalIgnoreCase);

    private void UpdateSelectionSummary()
    {
        var checkedRows = Rows.Where(r => r.IsChecked).ToList();
        SelectedCount = checkedRows.Count;
        SelectedFindingCount = checkedRows.Count(r => r.HasFindings);
        SelectedReclaimable = checkedRows.Sum(r => r.Reclaimable);
        OnPropertyChanged(nameof(HiddenSelectedCount));
        OnPropertyChanged(nameof(SelectedHintText));
    }

    // ── 扫描 / 清理 ─────────────────────────────────────────
    [RelayCommand(CanExecute = nameof(CanScanOrClean))]
    private Task ScanAsync() => RunScanCoreAsync();

    /// <summary>
    /// 扫描全部清理器（与勾选状态无关），让每张卡片都能显示可释放大小。
    /// 扫描/清理期间显示 已完成/总数 进度与当前项名称。
    /// </summary>
    private async Task RunScanCoreAsync(string? completedPrefix = null, bool isAutoRescan = false)
    {
        using var cts = new CancellationTokenSource();
        _cts = cts;

        IsScanning = true;
        // Clear previous results up front: cleaners clear/replace their item lists while
        // scanning, so keeping old sizes visible during a cancelled/failed rescan would let
        // the user "clean" rows whose measured contents no longer match.
        foreach (var row in Rows) row.ResetScanResult();
        _lastScanErrors = Array.Empty<ScanErrorInfo>();
        NotifyScanErrors();
        TotalReclaimable = 0;
        HasScanned = false;
        RefreshGroupStats();
        RefreshCategoryRail();
        RebuildVisibleGroups();
        UpdateSelectionSummary();
        ProgressMaximum = Math.Max(1, Rows.Count);
        ProgressValue = 0;
        StatusText = Rows.Count > 0
            ? Loc.F("正在并行扫描 {0} 项规则…", Rows.Count)
            : Loc.T("正在扫描…");

        try
        {
            var all = Rows.Select(r => r.Cleaner).ToList();
            var progress = new Progress<(int done, int total)>(p =>
            {
                if (!IsScanning || cts.IsCancellationRequested) return;
                var total = Math.Max(1, p.total);
                ProgressMaximum = total;
                ProgressValue = p.done;
                // Rules are scanned in parallel, so `done` is the completed count (not a
                // rule index). Avoid naming a rule that may not be the one running.
                if (p.done < p.total)
                    StatusText = Loc.F("正在并行扫描 {0}/{1}…", p.done, p.total);
            });

            await _service.ScanAsync(all, cts.Token, progress);

            // Push per-cleaner sizes into the rows. ReclaimableSize is accurate even for
            // cleaners that don't enumerate items (e.g. the recycle bin).
            // 单条规则失败（权限/IO/规则异常）已被服务隔离：失败行标记"扫描受限"并归零，
            // 其余行照常展示结果。
            var scanErrors = _service.ScanErrors;
            foreach (var row in Rows)
            {
                var error = scanErrors.FirstOrDefault(e => ReferenceEquals(e.Cleaner, row.Cleaner));
                if (error is not null)
                    row.ApplyScanFailure(error.Message);
                else
                    row.ApplyScanResult();
            }
            _lastScanErrors = scanErrors.ToList();
            NotifyScanErrors();
            TotalReclaimable = Rows.Sum(r => r.Reclaimable);
            RefreshGroupStats();
            RefreshCategoryRail();
            RebuildVisibleGroups();
            UpdateSelectionSummary();
            HasScanned = true;
            ProgressMaximum = Math.Max(1, Rows.Count);
            ProgressValue = ProgressMaximum;

            var limitedHint = _lastScanErrors.Count > 0
                ? Loc.F(" 有 {0} 条规则扫描受限。", _lastScanErrors.Count)
                : "";
            StatusText = completedPrefix is not null
                ? Loc.F("{0} 已自动重新扫描，当前可释放 {1}。{2}",
                    completedPrefix, SizeFormatter.Format(TotalReclaimable), limitedHint)
                : TotalReclaimable > 0
                    ? Loc.F("扫描完成，可释放 {0}。{1}勾选后点击「清理选中」。",
                        SizeFormatter.Format(TotalReclaimable), limitedHint)
                    : _lastScanErrors.Count > 0
                        ? Loc.F("扫描完成，{0} 条规则扫描受限，未发现其它可清理项。", _lastScanErrors.Count)
                        : Loc.T("扫描完成，没有发现可清理的垃圾。");
        }
        catch (OperationCanceledException)
        {
            StatusText = isAutoRescan ? Loc.T("重新扫描已取消。") : Loc.T("扫描已取消。");
        }
        catch (Exception ex)
        {
            StatusText = Loc.F("扫描出错: {0}", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            IsScanning = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanClean))]
    private async Task CleanAsync()
    {
        var selected = Rows.Where(r => r.IsChecked && r.HasFindings).Select(r => r.Cleaner).ToList();
        if (selected.Count == 0)
        {
            StatusText = Loc.T("没有选中的可清理项目：请先点击「扫描垃圾」测量大小，再勾选要清理的项。");
            return;
        }

        // 1) 确认页：总览、Top-N 预览、影响说明、锁定检测、Dangerous 二次确认。
        if (ConfirmCleanAsync is not null)
        {
            var confirmed = await ConfirmCleanAsync(selected);
            if (!confirmed)
            {
                StatusText = Loc.T("已取消清理。");
                return;
            }
        }

        // 2) 执行清理。
        using var cts = new CancellationTokenSource();
        _cts = cts;
        IsCleaning = true;
        ProgressMaximum = Math.Max(1, selected.Count);
        ProgressValue = 0;
        StatusText = Loc.F("正在清理 1/{0} · {1}", selected.Count, selected[0].Name);
        var cleanFinished = false;
        var freed = 0L;
        try
        {
            var progress = new Progress<(int done, int total)>(p =>
            {
                if (!IsCleaning || cts.IsCancellationRequested) return;
                ProgressMaximum = Math.Max(1, p.total);
                ProgressValue = p.done;
                if (p.done < p.total && p.done < selected.Count)
                    StatusText = Loc.F("正在清理 {0}/{1} · {2}", p.done + 1, p.total, selected[p.done].Name);
            });

            var result = await _service.CleanAsync(selected, progress, cts.Token);
            freed = result.BytesFreed;
            TotalFreed += result.BytesFreed;
            StatusText = Loc.F("清理完成：释放 {0}，处理 {1} 项",
                              SizeFormatter.Format(result.BytesFreed), result.ItemsProcessed)
                         + (result.ItemsFailed > 0 ? Loc.F("，失败 {0} 项", result.ItemsFailed) : "")
                         + Loc.T("。");

            // Cleaners clear their item lists after cleaning; reflect that in the UI.
            foreach (var row in Rows) row.ResetScanResult();
            _lastScanErrors = Array.Empty<ScanErrorInfo>();
            NotifyScanErrors();
            TotalReclaimable = 0;
            RefreshGroupStats();
            RefreshCategoryRail();
            RebuildVisibleGroups();
            UpdateSelectionSummary();
            HasScanned = true;

            // 3) 报告页：失败明细（归类）+ 重试/提权重启。
            if (ShowReportAsync is not null)
                await ShowReportAsync(result);

            // 联动：通知主窗口重新分析磁盘占用（若当前已有分析树）。
            CleanCompleted?.Invoke();
            cleanFinished = true;
        }
        catch (OperationCanceledException)
        {
            StatusText = Loc.T("清理已取消：已处理的项目已移除，部分释放空间未计入统计；可点击「扫描垃圾」刷新剩余项。");
        }
        catch (Exception ex)
        {
            StatusText = Loc.F("清理出错: {0}", ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_cts, cts)) _cts = null;
            IsCleaning = false;
        }

        // 4) 报告关闭后自动重新扫描，让列表尺寸保持真实。
        if (cleanFinished && !IsScanning && !IsCleaning)
            await RunScanCoreAsync(
                completedPrefix: Loc.F("清理完成，已释放 {0}。", SizeFormatter.Format(freed)),
                isAutoRescan: true);
    }

    private bool CanScanOrClean() => !IsScanning && !IsCleaning;

    private bool CanClean() => !IsScanning && !IsCleaning
        && HasScanned && SelectedFindingCount > 0;

    [RelayCommand]
    private void Cancel()
    {
        _cts?.Cancel();
    }

    // ── 筛选交互命令 ───────────────────────────────────────
    [RelayCommand]
    private void SetRiskFilter(string? key)
    {
        RiskFilter = key switch
        {
            nameof(RiskFilter.Safe) => RiskFilter.Safe,
            nameof(RiskFilter.Caution) => RiskFilter.Caution,
            nameof(RiskFilter.Dangerous) => RiskFilter.Dangerous,
            _ => RiskFilter.All,
        };
    }

    [RelayCommand]
    private void ToggleOnlyVerified() => OnlyVerified = !OnlyVerified;

    [RelayCommand]
    private void ClearSearch() => SearchText = "";

    [RelayCommand]
    private void ClearFilters()
    {
        _suppressRebuild = true;
        try
        {
            SearchText = "";
            OnlyVerified = false;
            RiskFilter = RiskFilter.All;
            SelectedCategory = null;
        }
        finally
        {
            _suppressRebuild = false;
        }
        SyncCategorySelection();
        RebuildVisibleGroups();
        OnPropertyChanged(nameof(HasSearchText));
        OnPropertyChanged(nameof(HasActiveFilters));
    }

    /// <summary>打开用户规则目录（%APPDATA%\DiskAnalyzer\rules），不存在则创建。</summary>
    [RelayCommand]
    private void OpenRulesFolder()
    {
        try
        {
            var dir = RuleLoader.DefaultUserRulesDir;
            Directory.CreateDirectory(dir);
            Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText = Loc.F("无法打开规则目录：{0}", ex.Message);
        }
    }

    [RelayCommand]
    private void RestartElevated()
    {
        if (ElevationService.RelaunchElevated())
        {
            // Close this instance; the elevated one takes over.
            Environment.Exit(0);
        }
        else
        {
            StatusText = Loc.T("提权失败或被取消。");
        }
    }

    /// <summary>Check or uncheck all rows whose risk is at most the given level.</summary>
    public void SetCheckByRisk(RiskLevel maxRisk, bool value)
    {
        foreach (var row in VisibleRows())
            if (row.Cleaner.Risk <= maxRisk) row.IsChecked = value;
    }

    /// <summary>当前筛选结果内可见的行（勾选类命令只作用于可见行；隐藏行的已选状态保留）。</summary>
    private List<CleanerRow> VisibleRows()
    {
        var result = new List<CleanerRow>();
        foreach (var g in VisibleGroups) result.AddRange(g.Rows);
        return result;
    }

    /// <summary>勾选当前可见的全部行（含 Dangerous，清理前需二次确认）。</summary>
    [RelayCommand]
    private void CheckAll()
    {
        foreach (var row in VisibleRows()) row.IsChecked = true;
    }

    /// <summary>当前可见行中仅勾选安全（Safe）类目；取消 Caution/Dangerous。</summary>
    [RelayCommand]
    private void CheckSafeOnly()
    {
        foreach (var row in VisibleRows())
            row.IsChecked = row.Cleaner.Risk == RiskLevel.Safe;
    }

    /// <summary>取消勾选当前可见的行（隐藏行的已选状态保留）。</summary>
    [RelayCommand]
    private void UncheckAll()
    {
        foreach (var row in VisibleRows()) row.IsChecked = false;
    }
}

/// <summary>One row in the cleaner list.</summary>
public sealed partial class CleanerRow : ObservableObject
{
    public ICleaner Cleaner { get; }
    public string Name => Cleaner.Name;
    public string Description => Cleaner.Description;
    public RiskLevel Risk => Cleaner.Risk;
    public bool RequiresElevation => Cleaner.RequiresElevation;

    private bool _isChecked;
    public bool IsChecked { get => _isChecked; set => SetProperty(ref _isChecked, value); }

    private long _reclaimable;
    public long Reclaimable
    {
        get => _reclaimable;
        set
        {
            if (SetProperty(ref _reclaimable, value))
            {
                OnPropertyChanged(nameof(ReclaimableText));
                OnPropertyChanged(nameof(HasReclaimable));
                OnPropertyChanged(nameof(NoItemsHint));
            }
        }
    }
    public string ReclaimableText => Reclaimable > 0 ? SizeFormatter.Format(Reclaimable) : "—";
    public bool HasReclaimable => Reclaimable > 0;

    /// <summary>
    /// True when this row has something to clean after a successful scan: either
    /// reclaimable bytes or zero-byte findings (empty directories / zero-byte files).
    /// Zero-byte findings are legitimate cleanup targets (e.g. 卸载残留空目录).
    /// </summary>
    public bool HasFindings => HasScanData && !HasScanError && (Reclaimable > 0 || Cleaner.Items.Count > 0);

    public string RiskGlyph => Risk switch
    {
        RiskLevel.Safe => "🟢",
        RiskLevel.Caution => "🟡",
        _ => "🔴",
    };

    /// <summary>风险文字标签（卡片风险 pill）。</summary>
    public string RiskText => Risk switch
    {
        RiskLevel.Safe => Loc.T("安全"),
        RiskLevel.Caution => Loc.T("谨慎"),
        _ => Loc.T("危险"),
    };
    public bool IsSafe => Risk == RiskLevel.Safe;
    public bool IsCaution => Risk == RiskLevel.Caution;
    public bool IsDangerous => Risk == RiskLevel.Dangerous;

    /// <summary>规则来源徽标：内置规则 / 用户规则 / 系统清理器。</summary>
    public string SourceText => Cleaner is RuleBasedCleaner rc
        ? rc.Source switch
        {
            RuleSource.User => Loc.T("用户规则"),
            RuleSource.Remote => Loc.T("远程规则"),
            _ => Loc.T("内置规则"),
        }
        : Loc.T("系统");

    /// <summary>库分类（规则清理器取规则元数据；特殊清理器归为系统）。</summary>
    public RuleCategory Category => Cleaner is RuleBasedCleaner rc ? rc.Rule.Category : RuleCategory.System;

    /// <summary>所属软件名（规则元数据，可能为空）。</summary>
    public string AppName => Cleaner is RuleBasedCleaner rc ? Loc.T(rc.Rule.AppName ?? "") : "";
    public bool HasAppName => !string.IsNullOrEmpty(AppName);

    /// <summary>图标（规则元数据，可能为空）。</summary>
    public string Icon => Cleaner is RuleBasedCleaner rc ? rc.Rule.Icon ?? "" : "";

    /// <summary>可信度徽标："✅ 已实测" / "🕐 待复核" / "⚠️ 未实测"（系统清理器不显示）。</summary>
    public string TrustBadge => Cleaner is RuleBasedCleaner rc ? VerificationInfo.Badge(rc.Rule) : "";

    /// <summary>可信度详情（悬停提示）：验证日期、环境、验证者。</summary>
    public string TrustDetail => Cleaner is RuleBasedCleaner rc ? VerificationInfo.Detail(rc.Rule) : "";

    /// <summary>是否存在可信度信息（系统内置清理器无规则元数据）。</summary>
    public bool HasTrustBadge => Cleaner is RuleBasedCleaner;

    /// <summary>是否为已验证状态（用于上色）。</summary>
    public bool IsTrusted => Cleaner is RuleBasedCleaner rc
        && VerificationInfo.Evaluate(rc.Rule) == VerificationInfo.Trust.Verified;

    private VerificationInfo.Trust? TrustState => Cleaner is RuleBasedCleaner rc
        ? VerificationInfo.Evaluate(rc.Rule)
        : null;

    /// <summary>可信度文字标签（不含 emoji，用于卡片 pill + 矢量图标）。</summary>
    public string TrustLabel => TrustState switch
    {
        VerificationInfo.Trust.Verified => Loc.T("已实测"),
        VerificationInfo.Trust.Stale => Loc.T("待复核"),
        VerificationInfo.Trust.Unverified => Loc.T("未实测"),
        _ => "",
    };
    public bool IsTrustVerified => TrustState == VerificationInfo.Trust.Verified;
    public bool IsTrustStale => TrustState == VerificationInfo.Trust.Stale;
    public bool IsTrustUnverified => TrustState == VerificationInfo.Trust.Unverified;

    /// <summary>是否为规则驱动清理器（false = 回收站/卸载残留等系统清理器）。</summary>
    public bool IsRuleBased => Cleaner is RuleBasedCleaner;

    /// <summary>规则 Id（搜索用；系统清理器回退到显示名）。</summary>
    public string CleanerId => Cleaner is RuleBasedCleaner rc ? rc.Rule.Id : Cleaner.Name;

    // ── 展开详情（不影响勾选状态） ───────────────────────────
    [ObservableProperty] private bool _isDetailsOpen;

    [RelayCommand]
    private void ToggleDetails() => IsDetailsOpen = !IsDetailsOpen;

    /// <summary>清理影响（ImpactInfo.After）。</summary>
    public string ImpactAfter => Cleaner.Impact?.After ?? "";
    public bool HasImpactAfter => !string.IsNullOrEmpty(ImpactAfter);

    /// <summary>注意事项（ImpactInfo.Warnings）。</summary>
    public IReadOnlyList<string> Warnings => Cleaner.Impact?.Warnings is { Count: > 0 } w
        ? w
        : Array.Empty<string>();
    public bool HasWarnings => Warnings.Count > 0;

    private bool _hasScanData;
    /// <summary>本行是否已有一次扫描结果（用于区分"未扫描"与"扫描但未命中"）。</summary>
    public bool HasScanData => _hasScanData;

    /// <summary>扫描命中的前 3 项路径（按大小降序）。</summary>
    public IReadOnlyList<string> TopItems
    {
        get
        {
            var items = Cleaner.Items;
            if (items.Count == 0) return Array.Empty<string>();
            return items.OrderByDescending(i => i.Size).Take(3).Select(i => i.Path).ToList();
        }
    }
    public bool HasTopItems => Cleaner.Items.Count > 0;
    public int HiddenItemCount => Math.Max(0, Cleaner.Items.Count - 3);
    public bool HasMoreItems => HiddenItemCount > 0;
    public string MoreItemsText => HiddenItemCount > 0 ? Loc.F("另有 {0} 项未列出…", HiddenItemCount) : "";

    /// <summary>无逐项路径时的提示文案（未扫描 / 扫描未命中 / 系统接口统计）。</summary>
    public bool HasNoItemsHint => !HasTopItems && !HasScanError;
    public string NoItemsHint => HasTopItems || HasScanError
        ? ""
        : Reclaimable > 0
            ? Loc.T("此项由系统接口统计大小，不提供逐项路径。")
            : _hasScanData
                ? Loc.T("本次扫描未命中可清理项。")
                : Loc.T("点击「扫描垃圾」后，这里会显示命中的具体路径。");

    private string _scanError = "";
    /// <summary>本条规则在最近一次扫描中失败的原因（空 = 正常）。</summary>
    public string ScanError
    {
        get => _scanError;
        set
        {
            if (SetProperty(ref _scanError, value))
            {
                OnPropertyChanged(nameof(HasScanError));
                OnPropertyChanged(nameof(ScanErrorHint));
                OnPropertyChanged(nameof(HasNoItemsHint));
                OnPropertyChanged(nameof(NoItemsHint));
                OnPropertyChanged(nameof(HasDetails));
            }
        }
    }
    public bool HasScanError => !string.IsNullOrEmpty(_scanError);
    public string ScanErrorHint => HasScanError ? Loc.F("扫描受限：{0}", _scanError) : "";

    /// <summary>是否有任何可展开的详情内容。</summary>
    public bool HasDetails => HasImpactAfter || HasWarnings || HasTopItems || RequiresElevation || HasScanError;

    public CleanerRow(ICleaner cleaner) => Cleaner = cleaner;

    /// <summary>扫描完成后把 ReclaimableSize 写入行并刷新详情（VM 调用）。</summary>
    internal void ApplyScanResult()
    {
        ScanError = "";
        _hasScanData = true;
        Reclaimable = Cleaner.ReclaimableSize;
        RefreshScanDetails();
    }

    /// <summary>单条规则扫描失败：标记"扫描受限"并归零（VM 调用；其余规则不受影响）。</summary>
    internal void ApplyScanFailure(string message)
    {
        ScanError = string.IsNullOrWhiteSpace(message) ? Loc.T("未知错误") : message;
        _hasScanData = false;
        Reclaimable = 0;
        RefreshScanDetails();
    }

    /// <summary>清理完成后清空行的扫描结果（VM 调用）。</summary>
    internal void ResetScanResult()
    {
        ScanError = "";
        _hasScanData = false;
        Reclaimable = 0;
        RefreshScanDetails();
    }

    internal void RefreshScanDetails()
    {
        OnPropertyChanged(nameof(HasScanData));
        OnPropertyChanged(nameof(HasFindings));
        OnPropertyChanged(nameof(TopItems));
        OnPropertyChanged(nameof(HasTopItems));
        OnPropertyChanged(nameof(HiddenItemCount));
        OnPropertyChanged(nameof(HasMoreItems));
        OnPropertyChanged(nameof(MoreItemsText));
        OnPropertyChanged(nameof(HasNoItemsHint));
        OnPropertyChanged(nameof(NoItemsHint));
        OnPropertyChanged(nameof(HasDetails));
    }
}

/// <summary>清理库的分类分组（完整库；测试依赖其结构）。</summary>
public sealed partial class CategoryGroup : ObservableObject
{
    public RuleCategory Category { get; }
    public string Name => RuleCategoryInfo.Name(Category);
    public string Icon => RuleCategoryInfo.Icon(Category);

    /// <summary>分类单字徽标（卡片/导航的矢量风格徽标）。</summary>
    public string Glyph => CleanCategoryVisuals.Glyph(Category);

    public ObservableCollection<CleanerRow> Rows { get; } = new();

    private long _reclaimable;
    public long Reclaimable
    {
        get => _reclaimable;
        set { if (SetProperty(ref _reclaimable, value)) OnPropertyChanged(nameof(ReclaimableText)); }
    }
    public string ReclaimableText => Reclaimable > 0 ? SizeFormatter.Format(Reclaimable) : "—";

    [ObservableProperty] private bool _isExpanded = true;

    public CategoryGroup(RuleCategory category) => Category = category;
}

/// <summary>
/// 当前筛选条件下可见的分组（视图绑定用）。
/// 行实例与 <see cref="CategoryGroup.Rows"/> 共享，勾选状态实时回写。
/// </summary>
public sealed class VisibleCategoryGroup
{
    public CategoryGroup Source { get; }
    public RuleCategory Category => Source.Category;
    public string Name => Source.Name;
    public string Glyph => Source.Glyph;
    public string Icon => Source.Icon;
    public ObservableCollection<CleanerRow> Rows { get; }
    public int Count => Rows.Count;
    public string CountText => Loc.F("{0} 项", Rows.Count);
    public long Reclaimable { get; }
    public bool HasReclaimable => Reclaimable > 0;
    public string ReclaimableText => Reclaimable > 0 ? SizeFormatter.Format(Reclaimable) : "";

    public VisibleCategoryGroup(CategoryGroup source, IEnumerable<CleanerRow> rows)
    {
        Source = source;
        Rows = new ObservableCollection<CleanerRow>(rows);
        Reclaimable = Rows.Sum(r => r.Reclaimable);
    }
}

/// <summary>左侧分类导航项："全部" 或某个分类。</summary>
public sealed partial class CategoryFilterItem : ObservableObject
{
    public RuleCategory? Category { get; }
    public string Name { get; }
    public string Glyph { get; }

    public bool IsAll => Category is null;
    public bool IsSystem => Category == RuleCategory.System;
    public bool IsBrowser => Category == RuleCategory.Browser;
    public bool IsDev => Category == RuleCategory.Dev;
    public bool IsChat => Category == RuleCategory.Chat;
    public bool IsMedia => Category == RuleCategory.Media;
    public bool IsOffice => Category == RuleCategory.Office;
    public bool IsGame => Category == RuleCategory.Game;
    public bool IsOther => Category == RuleCategory.Other;

    [ObservableProperty] private int _count;
    [ObservableProperty] private long _reclaimable;
    [ObservableProperty] private bool _isSelected;

    public string CountText => Count.ToString();
    public string ReclaimableText => Reclaimable > 0 ? SizeFormatter.Format(Reclaimable) : "";
    public bool HasReclaimable => Reclaimable > 0;

    /// <summary>点击导航项时执行的选择命令（由 CleanViewModel 注入）。</summary>
    public IRelayCommand? SelectCommand { get; set; }

    public CategoryFilterItem(RuleCategory? category, string name)
    {
        Category = category;
        Name = name;
        Glyph = CleanCategoryVisuals.Glyph(category);
    }

    partial void OnCountChanged(int value) => OnPropertyChanged(nameof(CountText));
    partial void OnReclaimableChanged(long value)
    {
        OnPropertyChanged(nameof(ReclaimableText));
        OnPropertyChanged(nameof(HasReclaimable));
    }
}

internal static class CleanCategoryVisuals
{
    /// <summary>分类单字徽标：替代 emoji 的简洁字形。</summary>
    public static string Glyph(RuleCategory? category) => category switch
    {
        null => Loc.T("全"),
        RuleCategory.System => Loc.T("系"),
        RuleCategory.Browser => Loc.T("浏"),
        RuleCategory.Dev => Loc.T("开"),
        RuleCategory.Chat => Loc.T("聊"),
        RuleCategory.Media => Loc.T("影"),
        RuleCategory.Office => Loc.T("办"),
        RuleCategory.Game => Loc.T("游"),
        _ => Loc.T("其"),
    };
}
