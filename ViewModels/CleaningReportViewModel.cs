using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services;
using DiskAnalyzer.Services.Cleaning;

namespace DiskAnalyzer.ViewModels;

/// <summary>报告页中一条失败项（归类 + 路径）。</summary>
public sealed class FailedItem
{
    public required string Category { get; init; }
    public required string Path { get; init; }
}

/// <summary>报告页中按失败原因归类后的卡片数据（同一原因聚合展示）。</summary>
public sealed class FailureGroup
{
    // 归类标识（不本地化）：仅用于逻辑比较/分组；界面显示用 CategoryText。
    public const string MissingCategory = "已不存在";
    public const string BlockedCategory = "可能被占用或权限不足";

    public required string Category { get; init; }
    /// <summary>本地化后的归类显示名（XAML 绑定用；Category 保持不随语言变化，供 IsMissing/IsBlocked 比较）。</summary>
    public string CategoryText => Loc.T(Category);
    public required IReadOnlyList<string> Paths { get; init; }
    public int Count => Paths.Count;
    public string CountText => Loc.F("{0} 项", Count);

    /// <summary>清理时路径已不存在（通常无需处理）。</summary>
    public bool IsMissing => Category == MissingCategory;

    /// <summary>可能被占用或权限不足（可重试 / 提权重试）。</summary>
    public bool IsBlocked => !IsMissing;

    public string Hint => IsMissing
        ? Loc.T("这些路径在清理时已不存在，通常无需处理。")
        : Loc.T("可能被其他程序占用或权限不足；可关闭相关程序后重试，或以管理员身份重启。");
}

/// <summary>清理完成后报告：释放统计、失败明细（归类）、失败项重试。</summary>
public partial class CleaningReportViewModel : ObservableObject
{
    private readonly List<FailedItem> _failed = new();
    private readonly List<FailureGroup> _groups = new();
    private readonly string _completedAtText = DateTime.Now.ToString("yyyy-MM-dd HH:mm");
    private readonly Action<long>? _onFreed;

    public long BytesFreed { get; private set; }
    public string FreedText => SizeFormatter.Format(BytesFreed);
    public int Processed { get; private set; }
    public int FailedCount => _failed.Count;
    public bool HasFailures => FailedCount > 0;
    public IReadOnlyList<FailedItem> FailedItems => _failed;

    /// <summary>
    /// 失败项按原因归类后的分组（报告页按卡片展示）。
    /// 每次重建都会替换为新的列表实例，让 ItemsControl 的绑定可靠刷新。
    /// </summary>
    public IReadOnlyList<FailureGroup> FailureGroups { get; private set; } = Array.Empty<FailureGroup>();

    public string FailedCountText => Loc.F("{0} 项", FailedCount);
    public string CompletedAtText => _completedAtText;

    /// <summary>标题下方的一句话结论（随重试结果变化）。</summary>
    public string HeaderSubtitle => HasFailures
        ? Loc.F("已处理 {0:N0} 项，{1:N0} 项未能清理，可查看下方明细并重试。", Processed, FailedCount)
        : Loc.F("已处理 {0:N0} 项，所有项目均已处理完成。", Processed);

    [ObservableProperty] private string _retryStatus = "";

    public bool HasRetryStatus => RetryStatus.Length > 0;

    partial void OnRetryStatusChanged(string value)
        => OnPropertyChanged(nameof(HasRetryStatus));

    public CleaningReportViewModel(CleanResult result, Action<long>? onFreed = null)
    {
        _onFreed = onFreed;
        BytesFreed = result.BytesFreed;
        Processed = result.ItemsProcessed;
        foreach (var p in result.FailedPaths.Distinct(StringComparer.OrdinalIgnoreCase))
            _failed.Add(new FailedItem { Category = Classify(p), Path = p });
        _failed.Sort((a, b) => string.Compare(a.Category, b.Category, StringComparison.Ordinal));
        RebuildGroups();
    }

    private static string Classify(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return FailureGroup.MissingCategory;
        return FailureGroup.BlockedCategory;
    }

    /// <summary>
    /// 判断路径是否为驱动器根（如 "C:\"）。回收站清理失败时上报的是驱动器根，
    /// 重试删除绝不能递归删除整个驱动器（必须改走"以管理员重启"）。
    /// </summary>
    private static bool IsDriveRoot(string path)
    {
        try
        {
            var trimmed = path.Trim().TrimEnd('\\', '/');
            if (trimmed.Length == 2 && trimmed[1] == ':') return true; // "C:" 驱动器相对根
            var root = Path.GetPathRoot(path);
            if (string.IsNullOrEmpty(root)) return false;
            var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
            return string.Equals(full, Path.TrimEndingDirectorySeparator(root), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void RebuildGroups()
    {
        _groups.Clear();
        foreach (var group in _failed.GroupBy(f => f.Category, StringComparer.Ordinal))
        {
            _groups.Add(new FailureGroup
            {
                Category = group.Key,
                Paths = group.Select(f => f.Path).ToList(),
            });
        }
        FailureGroups = _groups.ToList();
    }

    [RelayCommand]
    private void RetryFailed()
    {
        var remaining = new List<FailedItem>();
        var ok = 0;
        var fail = 0;
        var needElevation = 0;
        var missing = 0;
        var retryProcessed = 0;
        long retryFreed = 0;
        foreach (var item in _failed)
        {
            // 回收站清理失败上报的是驱动器根：重试绝不对驱动器根调用删除，
            // 保留提示，引导用户走"以管理员重启"。
            if (IsDriveRoot(item.Path))
            {
                remaining.Add(item);
                needElevation++;
                continue;
            }
            // 每次重试都重新判断是否还存在：已不存在的项无需处理，直接从失败列表移除
            // （之前“已不存在”的项会永远留在列表里，重试按钮空转）。
            var isDir = Directory.Exists(item.Path);
            var exists = isDir || File.Exists(item.Path);
            if (!exists)
            {
                missing++;
                continue;
            }
            long size = 0;
            try
            {
                size = isDir
                    ? FastTreeWalk.SumFileBytes(item.Path, CancellationToken.None)
                    : new FileInfo(item.Path).Length;
            }
            catch { }
            // 重试仍只走回收站（可撤销；无法回收时由 Windows 弹窗确认，用户同意才会永久删除）。
            if (FileDeleter.TryDelete(item.Path, isDir, sendToRecycleBin: true))
            {
                ok++;
                retryProcessed++;
                retryFreed += size;
            }
            else
            {
                remaining.Add(item);
                fail++;
            }
        }
        if (ok > 0)
        {
            // 重试成功也是真实释放：更新统计卡片并回传主界面累计释放字节。
            BytesFreed += retryFreed;
            Processed += retryProcessed;
            _onFreed?.Invoke(retryFreed);
            OnPropertyChanged(nameof(FreedText));
        }
        _failed.Clear();
        _failed.AddRange(remaining);
        RebuildGroups();
        OnPropertyChanged(nameof(FailedCount));
        OnPropertyChanged(nameof(HasFailures));
        OnPropertyChanged(nameof(FailedItems));
        OnPropertyChanged(nameof(FailureGroups));
        OnPropertyChanged(nameof(FailedCountText));
        OnPropertyChanged(nameof(HeaderSubtitle));

        var freedText = ok > 0 ? Loc.F("，释放 {0}", SizeFormatter.Format(retryFreed)) : "";
        var missingText = missing > 0 ? Loc.F("，{0} 项已不存在（已从列表移除）", missing) : "";
        var status = ok > 0
            ? Loc.F("重试成功 {0} 项", ok)
              + freedText
              + (fail > 0 ? Loc.F("，仍有 {0} 项失败（可能仍被占用）", fail) : "")
              + missingText
            : fail > 0
                ? Loc.F("重试未成功，{0} 项仍失败（可能仍被占用）", fail) + missingText
                : missing > 0 && needElevation == 0
                    ? Loc.F("剩余 {0} 项已不存在（通常无需处理），已从失败列表移除。", missing)
                : needElevation > 0
                    ? Loc.T("剩余失败项需以管理员身份重启后重试。")
                    : Loc.T("没有可重试的项。");
        if (needElevation > 0 && (ok > 0 || fail > 0))
            status += Loc.F("；另有 {0} 项需以管理员身份重启后重试", needElevation);
        RetryStatus = status;
    }
}
