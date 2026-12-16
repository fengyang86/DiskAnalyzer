using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskAnalyzer.Models;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Services;
using DiskAnalyzer.Services.Mft;

namespace DiskAnalyzer.ViewModels;

/// <summary>Top-level pages of the app shell (sidebar navigation).</summary>
public enum AppPage
{
    Analyze,
    Treemap,
    Clean,
    Assistant,
}

public partial class MainWindowViewModel : ViewModelBase
{
    private CancellationTokenSource? _cts;
    private DiskScanner? _scanner;
    private FileSystemNode? _root;
    private DispatcherTimer? _uiTimer;
    private long _estimatedTotal;
    // All nodes whose size grows during the scan, refreshed on each UI tick.
    private readonly List<FileSystemNode> _liveNodes = new();
    // Throttle counter for percent-bar refresh on large trees.
    private int _refreshTick;
    private DateTime _scanStart;
    private CancellationTokenSource? _filterCts;
    private DispatcherTimer? _toastTimer;

    // ---------------------------------------------------------------- shell

    [ObservableProperty] private AppPage _activePage = AppPage.Analyze;

    public bool IsAnalyzePage => ActivePage == AppPage.Analyze;
    public bool IsTreemapPage => ActivePage == AppPage.Treemap;
    public bool IsCleanPage => ActivePage == AppPage.Clean;
    public bool IsAssistantPage => ActivePage == AppPage.Assistant;

    partial void OnActivePageChanged(AppPage value)
    {
        OnPropertyChanged(nameof(IsAnalyzePage));
        OnPropertyChanged(nameof(IsTreemapPage));
        OnPropertyChanged(nameof(IsCleanPage));
        OnPropertyChanged(nameof(IsAssistantPage));
        OnPropertyChanged(nameof(ShellStatusText));
    }

    [RelayCommand]
    private void Navigate(string? page)
    {
        if (Enum.TryParse<AppPage>(page, ignoreCase: true, out var target))
            ActivePage = target;
    }

    // -------------------------------------------------------- toast / drop

    [ObservableProperty] private string _toastText = "";
    [ObservableProperty] private bool _isToastVisible;
    [ObservableProperty] private bool _isDragOver;

    /// <summary>Show a transient confirmation message at the bottom of the window.</summary>
    public void ShowToast(string message)
    {
        if (string.IsNullOrWhiteSpace(message)) return;
        ToastText = message;
        IsToastVisible = true;
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.6) };
        _toastTimer.Tick += OnToastTick;
        _toastTimer.Start();
    }

    private void OnToastTick(object? sender, EventArgs e)
    {
        IsToastVisible = false;
        _toastTimer?.Stop();
    }

    /// <summary>Handle a folder (or file, whose folder is used) dropped onto the window.</summary>
    public async Task AnalyzeDroppedPathAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (File.Exists(path))
            path = Path.GetDirectoryName(path) ?? path;
        if (!Directory.Exists(path))
        {
            ShowToast(Loc.T("仅支持分析文件夹路径"));
            return;
        }
        if (!CanScan())
        {
            ShowToast(Loc.T("正在扫描中，请稍候或先取消当前扫描"));
            return;
        }
        ActivePage = AppPage.Analyze;
        SelectedPath = path;
        await ScanAsync();
    }

    // ------------------------------------------------------------ analysis

    [ObservableProperty] private string? _selectedPath;
    [ObservableProperty] private bool _isScanning;
    [ObservableProperty] private string _statusText = Loc.T("选择一个磁盘或目录开始扫描");

    /// <summary>Bottom-bar text: the live scan status on the analysis page, a quiet hint elsewhere.</summary>
    public string ShellStatusText => ActivePage switch
    {
        AppPage.Analyze => StatusText,
        AppPage.Treemap => Loc.T("方块图 · 悬停查看完整路径，点击方块下钻，顶部返回上级"),
        AppPage.Clean => Loc.T("垃圾清理 · 扫描 → 勾选 → 确认清理（优先进入回收站，可撤销）"),
        _ => Loc.T("AI 诊断 · 只读诊断与建议；删除永远在「垃圾清理」页由你确认"),
    };
    partial void OnStatusTextChanged(string value) => OnPropertyChanged(nameof(ShellStatusText));
    // 列表页顶部的总览统计（扫描完成后填充）。
    [ObservableProperty] private string _statsText = "";
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private long _totalSize;
    [ObservableProperty] private double _scanPercent;
    [ObservableProperty] private bool _isPercentKnown;
    [ObservableProperty] private FileSystemNode? _treemapRoot;
    // Bumped every UI tick so the treemap re-renders live during scanning.
    [ObservableProperty] private int _scanTick;

    // Summary cards on the analysis page.
    [ObservableProperty] private bool _hasAnalysis;
    [ObservableProperty] private int _totalFiles;
    [ObservableProperty] private int _totalFolders;
    [ObservableProperty] private string _elapsedText = "—";

    /// <summary>Which engine produced the last result ("MFT 快速扫描" / "目录枚举").</summary>
    [ObservableProperty] private string _scanEngineText = "";
    [ObservableProperty] private string _scanEngineTip = "";
    public bool HasScanEngine => ScanEngineText.Length > 0;
    partial void OnScanEngineTextChanged(string value) => OnPropertyChanged(nameof(HasScanEngine));

    /// <summary>Engine choice in the analysis page: 0 = auto, 1 = force MFT, 2 = directory enumeration.</summary>
    [ObservableProperty] private int _selectedEngineIndex;
    public IReadOnlyList<string> EngineLabels { get; } = new[] { Loc.T("引擎：自动"), Loc.T("引擎：MFT 快速"), Loc.T("引擎：目录枚举") };

    private MftScanPreference EnginePreference => SelectedEngineIndex switch
    {
        1 => MftScanPreference.Force,
        2 => MftScanPreference.Disabled,
        _ => MftScanPreference.Auto,
    };

    public string TotalSizeText => SizeFormatter.Format(TotalSize);
    public string TotalFilesText => $"{TotalFiles:N0}";
    public string TotalFoldersText => $"{TotalFolders:N0}";

    partial void OnTotalSizeChanged(long value) => OnPropertyChanged(nameof(TotalSizeText));
    partial void OnTotalFilesChanged(int value) => OnPropertyChanged(nameof(TotalFilesText));
    partial void OnTotalFoldersChanged(int value) => OnPropertyChanged(nameof(TotalFoldersText));

    [ObservableProperty] private bool _isElevated = ElevationService.IsRunningAsAdministrator();
    public bool IsNotElevated => !IsElevated;

    /// <summary>Set by MainWindow when the window is narrow: sidebar collapses to an icon rail.</summary>
    [ObservableProperty] private bool _isCompactLayout;
    partial void OnIsCompactLayoutChanged(bool value)
    {
        NotifyShellTextVisibility();
        NotifyLanguageVisibility();
    }
    partial void OnIsElevatedChanged(bool value) => NotifyShellTextVisibility();
    private void NotifyShellTextVisibility()
    {
        OnPropertyChanged(nameof(ShowAdminModeLabel));
        OnPropertyChanged(nameof(ShowStandardModeLabel));
        OnPropertyChanged(nameof(ShowElevateHint));
        OnPropertyChanged(nameof(ShowVersionLine));
        OnPropertyChanged(nameof(ShowRestartElevatedText));
    }
    public bool ShowAdminModeLabel => IsElevated && !IsCompactLayout;
    public bool ShowStandardModeLabel => !IsElevated && !IsCompactLayout;
    public bool ShowElevateHint => !IsElevated && !IsCompactLayout;
    public bool ShowVersionLine => IsElevated && !IsCompactLayout;
    public bool ShowRestartElevatedText => !IsElevated && !IsCompactLayout;

    // ------------------------------------------------------------- language / i18n
    // 界面语言在启动时确定（Loc.Initialize）。切换语言后保存偏好并提示重启应用生效。
    public IReadOnlyList<string> LanguageLabels { get; } = Loc.Languages.Select(l => l.DisplayName).ToList();

    [ObservableProperty] private int _selectedLanguageIndex =
        Math.Max(0, Loc.Languages.ToList().FindIndex(l => string.Equals(l.Code, Loc.CurrentLanguage, StringComparison.OrdinalIgnoreCase)));
    [ObservableProperty] private bool _restartRequiredForLanguage;

    partial void OnSelectedLanguageIndexChanged(int value)
    {
        if (value < 0 || value >= Loc.Languages.Count) return;
        var code = Loc.Languages[value].Code;
        var prefs = AppPreferences.Load();
        prefs.Language = code;
        AppPreferences.Save(prefs);
        RestartRequiredForLanguage = !string.Equals(code, Loc.CurrentLanguage, StringComparison.OrdinalIgnoreCase);
        OnPropertyChanged(nameof(LanguageShortLabel));
    }

    partial void OnRestartRequiredForLanguageChanged(bool value) => NotifyLanguageVisibility();

    private void NotifyLanguageVisibility()
    {
        OnPropertyChanged(nameof(ShowLanguageCombo));
        OnPropertyChanged(nameof(ShowLanguageRestartHint));
        OnPropertyChanged(nameof(ShowLanguageRestartButton));
        OnPropertyChanged(nameof(ShowLanguageCompactButton));
        OnPropertyChanged(nameof(ShowLanguageCompactRestartButton));
    }

    public bool ShowLanguageCombo => !IsCompactLayout;
    public bool ShowLanguageRestartHint => RestartRequiredForLanguage && !IsCompactLayout;
    public bool ShowLanguageRestartButton => RestartRequiredForLanguage && !IsCompactLayout;
    public bool ShowLanguageCompactButton => IsCompactLayout;
    public bool ShowLanguageCompactRestartButton => RestartRequiredForLanguage && IsCompactLayout;
    /// <summary>Compact rail label: shows the *other* language's short name (click to switch).</summary>
    public string LanguageShortLabel => Loc.CurrentLanguage == Loc.English ? "中" : "EN";
    public string LanguageSwitchTip => Loc.T("界面语言（切换后需重启应用生效）");
    public string LanguageCycleTip => Loc.T("切换界面语言（重启后生效）");
    public string LanguageRestartHint => Loc.T("语言已保存，重启后生效。");
    public string RestartNowText => Loc.T("立即重启");

    [RelayCommand]
    private void CycleLanguage()
    {
        if (Loc.Languages.Count <= 1) return;
        SelectedLanguageIndex = (SelectedLanguageIndex + 1) % Loc.Languages.Count;
    }

    [RelayCommand]
    private void RestartApp()
    {
        try
        {
            var exe = Environment.ProcessPath;
            if (!string.IsNullOrEmpty(exe))
                System.Diagnostics.Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            Environment.Exit(0);
        }
        catch
        {
            ShowToast(Loc.T("重启失败，请手动关闭并重新打开应用。"));
        }
    }

    /// <summary>True when the NTFS MFT fast scanner is available in this process.</summary>
    public bool IsMftAccelerationReady => MftDiskScanner.CanAttempt;

    /// <summary>Show the "enable MFT acceleration" hint when not elevated.</summary>
    public bool ShowMftHint => OperatingSystem.IsWindows() && !IsElevated;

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
        ShowToast(Loc.T("提权失败或被取消。"));
        }
    }

    // ------------------------------------------------------------- sorting

    public enum SortKey { Size, Name, Modified, Extension }

    public record SortOption(string Label, SortKey Key, bool Ascending);

    public List<SortOption> SortOptions { get; } = new()
    {
        new(Loc.T("大小（降序）"), SortKey.Size, false),
        new(Loc.T("大小（升序）"), SortKey.Size, true),
        new(Loc.T("名称（A→Z）"), SortKey.Name, true),
        new(Loc.T("名称（Z→A）"), SortKey.Name, false),
        new(Loc.T("修改时间（新→旧）"), SortKey.Modified, false),
        new(Loc.T("修改时间（旧→新）"), SortKey.Modified, true),
        new(Loc.T("扩展名（A→Z）"), SortKey.Extension, true),
        new(Loc.T("扩展名（Z→A）"), SortKey.Extension, false),
    };

    private SortOption _selectedSort = null!;
    public SortOption SelectedSort
    {
        get => _selectedSort;
        set
        {
            if (SetProperty(ref _selectedSort, value))
            {
                OnPropertyChanged(nameof(SortDirectionGlyph));
                OnPropertyChanged(nameof(IsSortSize));
                OnPropertyChanged(nameof(IsSortName));
                OnPropertyChanged(nameof(IsSortModified));
                OnPropertyChanged(nameof(IsSortExtension));
                OnPropertyChanged(nameof(SortGlyphName));
                OnPropertyChanged(nameof(SortGlyphSize));
                OnPropertyChanged(nameof(SortGlyphModified));
                OnPropertyChanged(nameof(SortGlyphExtension));
                // 绑定路径：选择变化立即重排（扫描中也生效，扫描完成后 FinalizeTree 会再统一排一次）。
                if (_root is not null)
                    ReSortTree();
            }
        }
    }

    // ↑ ascending, ↓ descending — shown next to the active sort column.
    public string SortDirectionGlyph => SelectedSort?.Ascending == true ? "↑" : "↓";

    public bool IsSortSize => SelectedSort.Key == SortKey.Size;
    public bool IsSortName => SelectedSort.Key == SortKey.Name;
    public bool IsSortModified => SelectedSort.Key == SortKey.Modified;
    public bool IsSortExtension => SelectedSort.Key == SortKey.Extension;
    public string SortGlyphSize => IsSortSize ? SortDirectionGlyph : "";
    public string SortGlyphName => IsSortName ? SortDirectionGlyph : "";
    public string SortGlyphModified => IsSortModified ? SortDirectionGlyph : "";
    public string SortGlyphExtension => IsSortExtension ? SortDirectionGlyph : "";

    // Driven by header clicks (SortByCommand). Kept public for tests and
    // programmatic callers (e.g. Ctrl+S style presets later).
    public void ApplySort(SortOption option)
    {
        SelectedSort = option;   // setter 内完成重排
    }

    /// <summary>Click a column header: sort by that column, toggling direction when already active.</summary>
    [RelayCommand]
    private void SortBy(string? column)
    {
        if (string.IsNullOrEmpty(column) || !Enum.TryParse<SortKey>(column, ignoreCase: true, out var key))
            return;
        bool ascending;
        if (SelectedSort.Key == key)
            ascending = !SelectedSort.Ascending;
        else
            ascending = key is SortKey.Name or SortKey.Extension; // text asc, size/date largest/newest first
        var option = SortOptions.First(o => o.Key == key && o.Ascending == ascending);
        ApplySort(option);
    }

    // --------------------------------------------------------- tree filter

    [ObservableProperty] private string _filterText = "";
    [ObservableProperty] private string _filterSummary = "";
    public bool HasFilterSummary => FilterSummary.Length > 0;
    // Only meaningful when the directory itself has rows: an empty directory with an
    // active filter must show just "此目录为空", not both empty-state overlays.
    public bool IsFilterNoMatch => FilterSummary == Loc.T("没有匹配的项目") && CurrentNode is { Children.Count: > 0 };
    partial void OnFilterSummaryChanged(string value)
    {
        OnPropertyChanged(nameof(HasFilterSummary));
        OnPropertyChanged(nameof(IsFilterNoMatch));
    }

    partial void OnFilterTextChanged(string value) => ScheduleFilter(value);

    private void ScheduleFilter(string value)
    {
        _filterCts?.Cancel();
        _filterCts?.Dispose();
        var cts = new CancellationTokenSource();
        _filterCts = cts;
        var term = value;
        _ = Task.Run(async () =>
        {
            try { await Task.Delay(160, cts.Token); }
            catch (OperationCanceledException) { return; }
            if (cts.IsCancellationRequested) return;
            Dispatcher.UIThread.Post(() =>
            {
                if (!cts.IsCancellationRequested)
                    ApplyFilter(term);
            });
        });
    }

    /// <summary>
    /// Folder browser state: the current directory whose children are listed.
    /// Navigating the tree is done by double-clicking folders / breadcrumbs,
    /// which keeps every row in the flat list aligned on the same columns.
    /// </summary>
    [ObservableProperty] private FileSystemNode? _currentNode;

    public ObservableCollection<FileSystemNode>? CurrentItems => CurrentNode?.Children;
    /// <summary>Filtered rows currently displayed by the folder list (drives the ListBox binding).</summary>
    public ObservableCollection<FileSystemNode> VisibleItems { get; } = new();
    /// <summary>Keyboard/mouse selected row in the folder list (supports Enter/Space/Delete/context-menu keys).</summary>
    [ObservableProperty] private FileSystemNode? _selectedNode;
    public ObservableCollection<Crumb> Breadcrumbs { get; } = new();
    public string CurrentName => CurrentNode?.Name ?? "";
    public string CurrentPathText => CurrentNode?.FullPath ?? "";
    public string CurrentSizeText => CurrentNode is null ? "" : SizeFormatter.Format(CurrentNode.Size);
    public string CurrentCountText => CurrentNode is null
        ? ""
        : Loc.F("{0:N0} 项", CurrentNode.DirectEntryCount > 0 ? CurrentNode.DirectEntryCount : CurrentNode.Children.Count);
    public bool IsCurrentEmpty => CurrentNode is null || CurrentNode.Children.Count == 0;

    partial void OnCurrentNodeChanged(FileSystemNode? value)
    {
        SelectedNode = null;
        OnPropertyChanged(nameof(CurrentItems));
        RebuildBreadcrumbs();
        ApplyFilter(FilterText);
        if (value is null)
        {
            VisibleItems.Clear();
            FilterSummary = "";
        }
        OnPropertyChanged(nameof(IsFilterNoMatch));
        GoUpCommand.NotifyCanExecuteChanged();
        GoRootCommand.NotifyCanExecuteChanged();
        // AI 上下文与本地体检跟随“实际正在查看的目录”：扫描完成后是分析根，逐层进入子目录时同步更新。
        Assistant.CurrentPath = value?.FullPath ?? SelectedPath ?? "";
    }

    private void RebuildBreadcrumbs()
    {
        Breadcrumbs.Clear();
        if (CurrentNode is null)
        {
            OnPropertyChanged(nameof(CurrentName));
            OnPropertyChanged(nameof(CurrentPathText));
            OnPropertyChanged(nameof(CurrentSizeText));
            OnPropertyChanged(nameof(CurrentCountText));
            OnPropertyChanged(nameof(IsCurrentEmpty));
            return;
        }
        var chain = new List<FileSystemNode>();
        for (var n = CurrentNode; n is not null; n = n.Parent) chain.Add(n);
        chain.Reverse();
        for (var i = 0; i < chain.Count; i++)
            Breadcrumbs.Add(new Crumb(chain[i], chain[i].Name, i == chain.Count - 1, NavigateToNode));
        OnPropertyChanged(nameof(CurrentName));
        OnPropertyChanged(nameof(CurrentPathText));
        OnPropertyChanged(nameof(CurrentSizeText));
        OnPropertyChanged(nameof(CurrentCountText));
        OnPropertyChanged(nameof(IsCurrentEmpty));
    }

    /// <summary>Navigate the folder browser into a directory node.</summary>
    public void NavigateToNode(FileSystemNode node)
    {
        if (node.IsDirectory)
            CurrentNode = node;
    }

    private bool CanGoUp() => CurrentNode?.Parent is not null;

    [RelayCommand(CanExecute = nameof(CanGoUp))]
    private void GoUp()
    {
        if (CurrentNode?.Parent is not null)
            CurrentNode = CurrentNode.Parent;
    }

    [RelayCommand]
    private void GoRoot()
    {
        if (_root is not null)
            CurrentNode = _root;
    }

    /// <summary>Apply the name filter to the current directory's children only.</summary>
    private void ApplyFilter(string term)
    {
        if (CurrentNode is null) return;
        var t = term.Trim();
        var matches = 0;
        var hasSummary = false;
        foreach (var c in CurrentNode.Children)
        {
            if (c.IsSummary) hasSummary = true;
            var hit = t.Length == 0 || c.Name.Contains(t, StringComparison.OrdinalIgnoreCase);
            c.IsFilterMatch = hit;
            if (hit && t.Length > 0) matches++;
        }
        if (t.Length == 0)
            FilterSummary = "";
        else if (matches > 0)
            FilterSummary = Loc.F("匹配 {0:N0} 项", matches);
        else if (hasSummary)
            // Folded entries (beyond the largest 200) were never materialised as rows,
            // so filtering can't see them — say so instead of claiming "no matches".
            FilterSummary = Loc.T("当前显示的条目中无匹配（已折叠的其余条目未参与搜索）");
        else
            FilterSummary = Loc.T("没有匹配的项目");
        RefreshVisibleItems();
    }

    /// <summary>Rebuilds the filtered list shown by the ListBox and keeps the selection valid.</summary>
    private void RefreshVisibleItems()
    {
        VisibleItems.Clear();
        if (CurrentNode is not null)
        {
            foreach (var c in CurrentNode.Children)
                if (c.IsFilterMatch) VisibleItems.Add(c);
        }
        if (SelectedNode is not null && !VisibleItems.Contains(SelectedNode))
            SelectedNode = null;
        OnPropertyChanged(nameof(IsFilterNoMatch));
        OnPropertyChanged(nameof(IsCurrentEmpty));
    }

    // -------------------------------------------------------------- drives

    private ObservableCollection<FileSystemNode> _roots = new();
    public ObservableCollection<FileSystemNode> Roots
    {
        get => _roots;
        set { if (!ReferenceEquals(_roots, value)) { _roots = value; OnPropertyChanged(); } }
    }

    public ObservableCollection<string> Drives { get; } = new();

    /// <summary>Ready drives rendered as quick-start cards in the empty state.</summary>
    public ObservableCollection<DriveCard> DriveCards { get; } = new();

    /// <summary>Compact drive chips in the analysis header (click = scan that drive).</summary>
    public ObservableCollection<DriveOption> DriveOptions { get; } = new();

    // Incremented at the start of every scan; late progress callbacks from an older
    // (cancelled / superseded) scan are ignored so they can't overwrite the new status.
    private int _scanGeneration;
    // Sort option captured when the current scan started; used to tell ApplyMftResult
    // that the MFT builder already produced children in that display order.
    private SortOption? _pendingMftSort;

    // The disk-cleaning module has its own ViewModel.
    public CleanViewModel Clean { get; } = new();

    // Scoped read-only AI assistant (diagnosis + suggestions; never deletes).
    public AssistantViewModel Assistant { get; } = new();

    public Func<Task<string?>>? FolderPickerAsync { get; set; }

    public MainWindowViewModel()
    {
        _selectedSort = SortOptions[0];
        LoadDrives();
        SelectedPath = Drives.FirstOrDefault();
        // 联动：清理完成后自动重新分析磁盘占用。
        Clean.CleanCompleted += OnCleanCompleted;
        // Deep-link / QA hook: optionally start on a specific page (Analyze/Treemap/Clean/Assistant).
        var startPage = Environment.GetEnvironmentVariable("DISKANALYZER_START_PAGE");
        if (!string.IsNullOrWhiteSpace(startPage)
            && Enum.TryParse<AppPage>(startPage, ignoreCase: true, out var page)
            && page != AppPage.Analyze)
        {
            ActivePage = page;
        }
    }

    partial void OnSelectedPathChanged(string? value)
    {
        Clean.AnalysisPath = value ?? "";
        Assistant.CurrentPath = value ?? "";
    }

    private async void OnCleanCompleted()
    {
        if (_root is not null && !IsScanning)
        {
            StatusText = Loc.T("清理完成，正在重新分析磁盘占用…");
            await ScanAsync();
        }
    }

    private void LoadDrives()
    {
        Drives.Clear();
        DriveCards.Clear();
        DriveOptions.Clear();
        try
        {
            foreach (var d in DriveInfo.GetDrives())
            {
                try
                {
                    if (!d.IsReady) continue;
                    Drives.Add(d.RootDirectory.FullName);
                    DriveCards.Add(new DriveCard(d, AnalyzeDrive));
                    DriveOptions.Add(new DriveOption(d, AnalyzeDrive));
                }
                catch { /* skip unreadable drive */ }
            }
        }
        catch { /* enumeration failed; text input still works */ }
    }

    /// <summary>Quick-start: set the path (and switch to the analysis page) then scan the drive.</summary>
    private async void AnalyzeDrive(string root)
    {
        if (!CanScan())
        {
            ShowToast(Loc.T("正在扫描中，请稍候或先取消当前扫描"));
            return;
        }
        ActivePage = AppPage.Analyze;
        SelectedPath = root;
        await ScanAsync();
    }

    [RelayCommand]
    private async Task BrowseAsync()
    {
        if (!CanScan())
        {
            ShowToast(Loc.T("正在扫描中，请稍候或先取消当前扫描"));
            return;
        }
        if (FolderPickerAsync is null) return;
        var picked = await FolderPickerAsync();
        if (!string.IsNullOrEmpty(picked) && CanScan()) SelectedPath = picked;
    }

    [RelayCommand(CanExecute = nameof(CanScan))]
    private async Task ScanAsync()
    {
        if (string.IsNullOrWhiteSpace(SelectedPath) || !Directory.Exists(SelectedPath))
        {
            StatusText = Loc.T("路径无效，请选择一个有效的目录");
            return;
        }
        // Capture the target once: the scan must stay tied to this path even if the
        // editable fields are somehow changed while it runs (they are disabled during scanning).
        var scanPath = SelectedPath;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        var scanId = ++_scanGeneration;
        IsScanning = true;
        ScanCommand.NotifyCanExecuteChanged();
        CancelCommand.NotifyCanExecuteChanged();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        _scanStart = DateTime.Now;
        StatusText = Loc.F("正在扫描 {0} …", scanPath);
        ProgressText = "";
        ScanPercent = 0;
        StatsText = "";
        TotalSize = 0;
        TotalFiles = 0;
        TotalFolders = 0;
        ElapsedText = "0.0s";
        FilterText = "";
        FilterSummary = "";
        ScanEngineText = "";
        ScanEngineTip = "";
        Roots.Clear();
        _liveNodes.Clear();
        _uiTimer?.Stop();
        _uiTimer = null;
        _scanner = null;
        _root = null;
        HasAnalysis = false;
        CurrentNode = null;
        TreemapRoot = null;

        _estimatedTotal = EstimateUsedSpace(scanPath);
        IsPercentKnown = _estimatedTotal > 0;

        try
        {
            // ---- Fast path: NTFS MFT. Auto = drive roots only; "MFT 快速" forces it for
            // any local directory (the subtree is extracted from the volume's MFT).
            var preference = EnginePreference;
            string? mftFallbackReason = null;
            if (MftDiskScanner.ShouldUseMft(scanPath, preference, IsMftAccelerationReady, out _))
            {
                var mftProgress = new Progress<MftProgress>(p =>
                {
                    if (!IsScanning || scanId != _scanGeneration) return;
                    switch (p.Phase)
                    {
                        case MftPhase.Opening:
                            StatusText = Loc.T("正在打开卷并定位 MFT…");
                            break;
                        case MftPhase.ReadingMft:
                            var pct = p.RecordsTotal > 0 ? (double)p.RecordsProcessed / p.RecordsTotal * 100.0 : 0;
                            ScanPercent = Math.Clamp(pct, 0, 99.9);
                            ProgressText = Loc.F("读取 MFT 记录 {0:N0} / {1:N0}（{2:0.0}%）", p.RecordsProcessed, p.RecordsTotal, pct);
                            StatusText = Loc.F("正在读取 MFT：{0:N0} / {1:N0} 条记录…", p.RecordsProcessed, p.RecordsTotal);
                            ElapsedText = $"{sw.Elapsed.TotalSeconds:0.0}s";
                            break;
                        case MftPhase.BuildingTree:
                            ScanPercent = 99.9;
                            ProgressText = Loc.T("正在构建目录树…");
                            StatusText = Loc.T("正在根据 MFT 构建目录树…");
                            break;
                    }
                });

                var sortAtStart = SelectedSort;
                _pendingMftSort = sortAtStart;
                Comparison<FileSystemNode>? displayOrder =
                    sortAtStart.Key == SortKey.Size && !sortAtStart.Ascending
                        ? null
                        : BuildComparison(sortAtStart.Key, sortAtStart.Ascending);
                var (mft, reason) = await MftDiskScanner.TryScanAsync(scanPath, mftProgress, token, displayOrder);
                if (mft is not null)
                {
                    ApplyMftResult(mft, sw.Elapsed);
                    return;
                }
                // Fall through to the directory scanner (non-NTFS volume / parse failure / etc.).
                mftFallbackReason = reason;
                StatusText = Loc.F("正在扫描 {0} …", scanPath);
                ScanPercent = 0;
                ProgressText = "";
            }
            else if (preference == MftScanPreference.Force)
            {
                // Forced MFT but not available (not elevated / non-local path / disabled by env).
                mftFallbackReason = IsMftAccelerationReady ? Loc.T("仅支持本地磁盘（盘符）下的目录") : Loc.T("需要管理员权限");
            }

            // ---- Fallback: parallel directory enumeration with live tree updates.
            _scanner = new DiskScanner();
            _root = _scanner.CreateRoot(scanPath);
            _root.IsExpanded = true;
            HasAnalysis = true;
            Roots.Add(_root);
            CurrentNode = _root;
            _liveNodes.Add(_root);
            TreemapRoot = _root;   // feed the treemap immediately for live rendering

            // Drive the live tree updates on the UI thread at ~5 fps.
            _uiTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _uiTimer.Tick += (_, _) => PumpUi();
            _uiTimer.Start();

            await _scanner.ScanAsync(_root, token);
            _uiTimer.Stop();
            PumpUi();              // final drain
            FinalizeTree(_root);

            TotalSize = _root.Size;
            TotalFolders = _root.DirectoryCount;
            // _root.FileCount is direct children only; use the scanner's running
            // total for the real file count. DirectoryCount is already recursive.
            var totalFiles = _scanner?.FilesSoFar ?? _root.FileCount;
            TotalFiles = totalFiles;
            ScanPercent = 100;
            TreemapRoot = _root;   // feed the treemap view
            var elapsed = sw.Elapsed;
            ElapsedText = $"{elapsed.TotalSeconds:0.0}s";
            StatsText = Loc.F("总计 {0} · {1:N0} 个文件 · {2:N0} 个文件夹", SizeFormatter.Format(_root.Size), totalFiles, _root.DirectoryCount);
            StatusText = Loc.F("完成：{0} · {1:N0} 个文件 · {2:N0} 个文件夹 · 用时 {3:0.0}s",
                SizeFormatter.Format(_root.Size), totalFiles, _root.DirectoryCount, elapsed.TotalSeconds);
            ProgressText = "";
            SetScanEngine(usedMft: false);
            if (!string.IsNullOrEmpty(mftFallbackReason))
                ShowToast(Loc.F("MFT 快速扫描不可用，已回退目录枚举：{0}", mftFallbackReason));
            // If the user typed a filter while scanning, apply it to the fresh tree.
            if (!string.IsNullOrWhiteSpace(FilterText))
                ApplyFilter(FilterText);
            OnPropertyChanged(nameof(CurrentItems));
            OnPropertyChanged(nameof(IsCurrentEmpty));
            OnPropertyChanged(nameof(CurrentCountText));
            OnPropertyChanged(nameof(CurrentSizeText));
        }
        catch (OperationCanceledException)
        {
            _uiTimer?.Stop();
            if (_scanner is not null) PumpUi();
            TotalFiles = _scanner?.FilesSoFar ?? 0;
            TotalFolders = _root?.DirectoryCount ?? 0;
            if (_root is not null)
                StatsText = Loc.F("已统计 {0} · {1:N0} 个文件", SizeFormatter.Format(_root.Size), _scanner?.FilesSoFar ?? 0);
            ElapsedText = $"{sw.Elapsed.TotalSeconds:0.0}s";
            StatusText = Loc.T("扫描已取消");
            ProgressText = "";
        }
        catch (Exception ex)
        {
            _uiTimer?.Stop();
            StatsText = "";
            StatusText = Loc.F("扫描出错：{0}", ex.Message);
            ProgressText = "";
        }
        finally
        {
            IsScanning = false;
            _pendingMftSort = null;
            _uiTimer?.Stop();
            _cts?.Dispose();
            _cts = null;
            ScanCommand.NotifyCanExecuteChanged();
            CancelCommand.NotifyCanExecuteChanged();
        }
    }

    /// <summary>Applies a completed MFT fast scan to the UI state (no live tree needed).</summary>
    private void ApplyMftResult(MftScanResult mft, TimeSpan elapsed)
    {
        _root = mft.Root;
        _root.IsExpanded = true;
        Roots = new ObservableCollection<FileSystemNode> { _root };
        CurrentNode = _root;
        TreemapRoot = _root;
        TotalSize = _root.Size;
        TotalFiles = mft.FileCount;
        TotalFolders = mft.DirectoryCount;
        HasAnalysis = true;
        ScanPercent = 100;
        ProgressText = "";
        ElapsedText = $"{elapsed.TotalSeconds:0.0}s";
        StatsText = Loc.F("总计 {0} · {1:N0} 个文件 · {2:N0} 个文件夹", SizeFormatter.Format(_root.Size), mft.FileCount, mft.DirectoryCount);
        StatusText = Loc.F("完成（MFT 快速扫描）：{0} · {1:N0} 个文件 · {2:N0} 个文件夹 · 用时 {3:0.0}s",
            SizeFormatter.Format(_root.Size), mft.FileCount, mft.DirectoryCount, elapsed.TotalSeconds);
        SetScanEngine(usedMft: true);
        OnPropertyChanged(nameof(CurrentItems));
        OnPropertyChanged(nameof(IsCurrentEmpty));
        OnPropertyChanged(nameof(CurrentCountText));
        OnPropertyChanged(nameof(CurrentSizeText));
        OnPropertyChanged(nameof(IsDragOver));
        ScanTick++;
        // The MFT builder applied the sort that was active when the scan started (on its
        // background thread). Only re-sort here if the user changed the sort mid-scan, or
        // when ApplyMftResult is invoked directly without a builder-applied order.
        var orderApplied = _pendingMftSort is not null && ReferenceEquals(_pendingMftSort, SelectedSort);
        if (!orderApplied && (SelectedSort.Key != SortKey.Size || SelectedSort.Ascending))
            ReSortTree();
    }

    private void SetScanEngine(bool usedMft)
    {
        ScanEngineText = usedMft ? Loc.T("MFT 快速扫描") : Loc.T("目录枚举");
        ScanEngineTip = usedMft
            ? Loc.T("直接读取 NTFS 主文件表（$MFT），整盘扫描从分钟级降到秒级")
            : (IsElevated
                ? Loc.T("并行目录枚举（非 NTFS 卷或 MFT 不可用时的回退）")
                : Loc.T("并行目录枚举；以管理员身份重启后可启用 NTFS MFT 秒级扫描"));
    }

    // Attach newly discovered directories and publish accumulated sizes.
    private void PumpUi()
    {
        if (_scanner is null) return;

        // 当前排序比较器：扫描中发现的新节点按排序插入到正确位置，
        // 保证扫描过程中树就大致按所选排序模式显示（目录大小仍在增长，
        // 位置会随之近似，扫描完成由 FinalizeTree 精确排一次）。
        var cmp = CurrentComparison();

        var attachedAny = false;
        while (_scanner.Pending.TryDequeue(out var pending))
        {
            InsertSorted(pending.Parent.Children, pending.Child, cmp);
            if (pending.Child.IsDirectory)
            {
                // Directories keep growing; refresh them every tick.
                _liveNodes.Add(pending.Child);
            }
            else
            {
                // Files have a fixed size — publish once, don't track per-tick.
                pending.Child.PublishFromBackground();
            }
            attachedAny = true;
        }

        foreach (var n in _liveNodes)
            n.PublishFromBackground();

        if (_root is not null)
        {
            TotalSize = _root.Size;
            TotalFiles = _scanner.FilesSoFar;
            TotalFolders = _root.DirectoryCount;
            ElapsedText = $"{(DateTime.Now - _scanStart).TotalSeconds:0.0}s";
            OnPropertyChanged(nameof(CurrentSizeText));
            OnPropertyChanged(nameof(CurrentCountText));
            OnPropertyChanged(nameof(IsCurrentEmpty));
            if (attachedAny && !string.IsNullOrEmpty(FilterText))
                ApplyFilter(FilterText);
            else if (attachedAny)
                RefreshVisibleItems(); // live rows must also appear in the ListBox while scanning
        }

        if (IsPercentKnown)
        {
            var bytes = _scanner.BytesSoFar;
            var pct = (double)bytes / _estimatedTotal * 100.0;
            ScanPercent = pct > 99 ? 99 : pct;
            ProgressText = Loc.F("约 {0:0.0}% · 已统计 {1:N0} 个文件 · {2}", ScanPercent, _scanner.FilesSoFar, SizeFormatter.Format(bytes));
        }
        else
        {
            ProgressText = Loc.F("已统计 {0:N0} 个文件 · {1}", _scanner.FilesSoFar, SizeFormatter.Format(_scanner.BytesSoFar));
        }

        // Keep percentage bars meaningful as the root total climbs. On huge
        // drives _liveNodes can reach 100k+; throttle the percent refresh so we
        // don't fire a PropertyChanged storm every tick. Size updates still
        // happen every tick (PublishFromBackground already skips unchanged nodes).
        if (attachedAny || IsScanning)
        {
            if (_liveNodes.Count < 5000 || _refreshTick++ % 5 == 0)
                foreach (var n in _liveNodes) n.RefreshPercent();
        }

        // Bump the tick so the treemap re-renders this frame.
        ScanTick++;
    }

    // Cap children per folder so scanning an entire drive doesn't create
    // hundreds of thousands of TreeView nodes. Extra items fold into one summary.
    private const int MaxChildrenPerDir = 200;

    private Comparison<FileSystemNode> CurrentComparison()
        => BuildComparison(SelectedSort.Key, SelectedSort.Ascending);

    private static Comparison<FileSystemNode> BuildComparison(SortKey key, bool asc)
    {
        Comparison<FileSystemNode> cmp = key switch
        {
            SortKey.Name => (a, b) => string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase),
            SortKey.Modified => (a, b) => a.LastModified.CompareTo(b.LastModified),
            SortKey.Extension => (a, b) => string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase),
            _ => (a, b) => a.Size.CompareTo(b.Size),
        };
        return asc ? cmp : (a, b) => cmp(b, a);
    }

    // Reorder the already-built tree in place (no re-scan) per the current sort.
    private void ReSortTree()
    {
        if (_root is null) return;
        var cmp = CurrentComparison();
        ReSortNode(_root, cmp);
        _root.RefreshPercent();
        foreach (var c in EnumerateTree(_root)) c.RefreshPercent();

        // Replace the entire Roots collection so the TreeView binding
        // re-evaluates everything from scratch. The setter already fires
        // PropertyChanged, so no extra notification is needed here.
        Roots = new ObservableCollection<FileSystemNode> { _root };
        OnPropertyChanged(nameof(CurrentItems));
        OnPropertyChanged(nameof(IsCurrentEmpty));

        ScanTick++;   // nudge the treemap to repaint
    }

    private static void ReSortNode(FileSystemNode node, Comparison<FileSystemNode> cmp)
    {
        if (node.Children.Count > 1)
        {
            var ordered = new List<FileSystemNode>(node.Children);
            ordered.Sort(cmp);
            node.Children = new ObservableCollection<FileSystemNode>(ordered);
        }
        foreach (var c in node.Children)
            if (c.IsDirectory) ReSortNode(c, cmp);
    }

    // 二分定位插入：扫描中发现的新节点按当前排序插入到正确位置。
    private static void InsertSorted(ObservableCollection<FileSystemNode> children,
        FileSystemNode child, Comparison<FileSystemNode> cmp)
    {
        int lo = 0, hi = children.Count;
        while (lo < hi)
        {
            var mid = (lo + hi) / 2;
            if (cmp(child, children[mid]) <= 0) hi = mid;
            else lo = mid + 1;
        }
        children.Insert(lo, child);
    }

    private void FinalizeTree(FileSystemNode node)
    {
        var cmp = CurrentComparison();
        FinalizeNode(node, cmp);
        // Every directory's Children collection was replaced during finalize.
        OnPropertyChanged(nameof(CurrentItems));
        OnPropertyChanged(nameof(IsCurrentEmpty));
        OnPropertyChanged(nameof(CurrentCountText));
        OnPropertyChanged(nameof(CurrentSizeText));
        ApplyFilter(FilterText);
    }

    private static void FinalizeNode(FileSystemNode node, Comparison<FileSystemNode> cmp)
    {
        // Merge background-collected files with already-attached subdirectories.
        var files = node.TakeBgFiles();
        foreach (var f in files) f.PublishFromBackground();

        // The parallel scanner only materialises each directory's top-200 files
        // as nodes; FileCount still holds the true direct-file count, so the
        // "… 其余 N 项" summary can be reconstructed exactly.
        var totalChildren = node.Children.Count + node.FileCount;
        var all = new List<FileSystemNode>(node.Children.Count + files.Count);
        all.AddRange(node.Children);   // subdirectories attached during the scan
        all.AddRange(files);
        // Always keep the largest items (top-N capping is by size); display
        // order is applied afterward per the chosen sort.
        all.Sort((a, b) => b.Size.CompareTo(a.Size));

        List<FileSystemNode> kept;
        if (totalChildren <= MaxChildrenPerDir && all.Count <= MaxChildrenPerDir)
        {
            kept = all;
        }
        else
        {
            kept = new List<FileSystemNode>(MaxChildrenPerDir + 1);
            long keptSum = 0;
            for (var i = 0; i < all.Count && i < MaxChildrenPerDir; i++)
            {
                kept.Add(all[i]);
                keptSum += all[i].Size;
            }
            var otherCount = Math.Max(0, totalChildren - kept.Count);
            var summary = new FileSystemNode
            {
                Name = Loc.F("… 其余 {0:N0} 项", otherCount),
                FullPath = node.FullPath,
                Kind = NodeKind.File,
                IsSummary = true,
                Parent = node
            };
            // node.Size includes every descendant; subtracting the kept direct
            // children leaves exactly the size of the folded-away items.
            summary.Size = Math.Max(0, node.Size - keptSum);
            kept.Add(summary);
        }

        kept.Sort(cmp);
        // Newly created nodes start with IsFilterMatch = true; reset them so a
        // filter applied during scanning can be re-run by the caller.
        foreach (var k in kept) k.IsFilterMatch = true;
        node.Children = new ObservableCollection<FileSystemNode>(kept);
        node.DirectEntryCount = totalChildren;

        node.RefreshPercent();
        foreach (var c in node.Children)
            if (c.IsDirectory) FinalizeNode(c, cmp);
        // Recursive file count for future delete roll-backs (direct files + all subdirs).
        var recursiveFiles = node.FileCount;
        foreach (var c in node.Children)
            if (c.IsDirectory) recursiveFiles += c.RecursiveFileCount;
        node.RecursiveFileCount = recursiveFiles;
    }

    private static long EstimateUsedSpace(string path)
    {
        try
        {
            // Only a whole drive gives a meaningful "percent scanned" denominator.
            // For a subdirectory the drive's used bytes would be mostly unrelated to
            // the scanned subtree (progress would sit near 0% until the very end).
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(path);
            if (!string.IsNullOrEmpty(root)
                && string.Equals(Path.TrimEndingDirectorySeparator(full), Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase))
            {
                var di = new DriveInfo(root);
                if (di.IsReady) return di.TotalSize - di.TotalFreeSpace;
            }
        }
        catch { }
        return 0;
    }

    private bool CanScan() => !IsScanning;

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel()
    {
        _cts?.Cancel();
        StatusText = Loc.T("正在取消...");
    }

    private bool CanCancel() => IsScanning;

    // Remove a node after the file/folder was deleted on disk; roll back the
    // size and counts from all ancestors so totals and bars stay accurate.
    public void RemoveNode(FileSystemNode node)
    {
        var parent = node.Parent;
        // Synthetic "… 其余 N 项" rows are not real files: never roll back totals for them.
        if (parent is null || node.IsSummary) return;

        // If the folder browser is inside the removed subtree, step out first.
        for (var n = CurrentNode; n is not null; n = n.Parent)
        {
            if (ReferenceEquals(n, node))
            {
                CurrentNode = parent;
                break;
            }
        }

        var size = node.Size;
        // Files removed with this node: for a file 1; for a folder the recursive file
        // count captured at build/finalize time (fallback: walk visible subdirectories).
        var removedFiles = CountFilesInSubtree(node);
        parent.Children.Remove(node);
        _liveNodes.Remove(node);
        if (parent.DirectEntryCount > 0) parent.DirectEntryCount = Math.Max(0, parent.DirectEntryCount - 1);

        // Size rolls back through every ancestor. DirectoryCount is recursive
        // (accumulated during scan), so it rolls back through ancestors too.
        // FileCount is direct-children-only, so it only changes on the parent.
        for (var n = parent; n is not null; n = n.Parent)
        {
            n.Size -= size;
            if (node.IsDirectory)
                n.DirectoryCount -= node.DirectoryCount + 1;
            if (removedFiles > 0 && n.RecursiveFileCount > 0)
                n.RecursiveFileCount = Math.Max(0, n.RecursiveFileCount - removedFiles);
        }
        if (!node.IsDirectory)
            parent.FileCount -= 1;
        TotalFiles = Math.Max(0, TotalFiles - removedFiles);
        if (_root is not null)
        {
            TotalSize = _root.Size;
            TotalFolders = _root.DirectoryCount;
        }

        var root = parent;
        while (root.Parent is not null) root = root.Parent;
        root.RefreshPercent();
        foreach (var c in EnumerateTree(root)) c.RefreshPercent();
        // Recompute the filter state/counts after the removal (and after any step-out above).
        ApplyFilter(FilterText);
        OnPropertyChanged(nameof(IsCurrentEmpty));
        OnPropertyChanged(nameof(CurrentCountText));
        OnPropertyChanged(nameof(CurrentSizeText));
        ScanTick++; // repaint Treemap; its control also resets _current if it was detached
    }

    private static int CountFilesInSubtree(FileSystemNode node)
    {
        if (!node.IsDirectory) return node.IsSummary ? 0 : 1;
        if (node.RecursiveFileCount > 0) return node.RecursiveFileCount;
        // Fallback for nodes built without the cached count (e.g. a cancelled scan):
        // direct files (FileCount is exact) + visible subdirectories.
        var total = node.FileCount;
        foreach (var c in node.Children)
            if (c.IsDirectory) total += CountFilesInSubtree(c);
        return total;
    }

    private static IEnumerable<FileSystemNode> EnumerateTree(FileSystemNode node)
    {
        foreach (var c in node.Children)
        {
            yield return c;
            foreach (var d in EnumerateTree(c)) yield return d;
        }
    }
}
