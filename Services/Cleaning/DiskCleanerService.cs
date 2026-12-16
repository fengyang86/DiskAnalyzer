using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning.Cleaners;
using DiskAnalyzer.Services.Cleaning.Rules;

namespace DiskAnalyzer.Services.Cleaning;

/// <summary>单条清理器在扫描阶段失败的信息（被隔离，不影响其余清理器）。</summary>
public sealed record ScanErrorInfo(ICleaner Cleaner, string Message)
{
    public string CleanerName => Cleaner.Name;
}

/// <summary>
/// 聚合所有清理器：规则引擎实例（每条内置/用户规则一个）+ 特殊清理器
/// （回收站、卸载残留，P/Invoke/注册表逻辑无法用路径规则表达）。
/// 两阶段：ScanAsync 只测量，CleanAsync 只清理选中的清理器。
/// </summary>
public sealed class DiskCleanerService
{
    public IReadOnlyList<ICleaner> Cleaners { get; }

    /// <summary>规则加载/校验失败的错误信息（供 UI 展示，不影响其他规则）。</summary>
    public IReadOnlyList<string> LoadErrors { get; }

    private readonly List<ScanErrorInfo> _scanErrors = new();

    /// <summary>
    /// 最近一次 ScanAsync 中单条清理器抛出的非取消异常（错误被隔离，其余清理器照常返回结果）。
    /// 每次 ScanAsync 开始时清空。
    /// </summary>
    public IReadOnlyList<ScanErrorInfo> ScanErrors => _scanErrors;

    public DiskCleanerService(string? userRulesDir = null)
    {
        var (rules, errors) = RuleLoader.LoadAll(userRulesDir);
        LoadErrors = errors;

        var list = new List<ICleaner>();
        foreach (var lr in rules)
            list.Add(new RuleBasedCleaner(lr.Rule, lr.Source));
        list.Add(new RecycleBinCleaner());
        list.Add(new UninstallResidueCleaner());
        Cleaners = list;
    }

    /// <summary>扫描所有清理器（或子集）。返回可释放字节总数。</summary>
    /// <param name="subset">要扫描的清理器子集；null 表示全部。</param>
    /// <param name="token">取消令牌。</param>
    /// <param name="progress">
    /// 可选进度回调：每完成一个清理器报告一次 (已完成数, 总数)，供 UI 展示扫描进度。
    /// 旧的两参数调用方式保持兼容。
    /// </param>
    public async Task<long> ScanAsync(IEnumerable<ICleaner>? subset, CancellationToken token,
        IProgress<(int done, int total)>? progress = null)
    {
        var targets = (subset ?? Cleaners).ToList();
        // 在后台线程执行，避免枚举卡顿 UI。
        return await Task.Run(async () =>
        {
            _scanErrors.Clear();
            long total = 0;
            // 顺序执行，避免并行枚举对磁盘的压力。
            for (var i = 0; i < targets.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var cleaner = targets[i];
                try
                {
                    total += await cleaner.ScanAsync(token);
                }
                catch (OperationCanceledException)
                {
                    throw;   // 用户取消：终止整次扫描，不当作单条规则失败。
                }
                catch (Exception ex)
                {
                    // 隔离单条清理器的异常（权限/IO/规则异常等），其余清理器继续扫描。
                    _scanErrors.Add(new ScanErrorInfo(cleaner, ex.Message));
                }
                progress?.Report((i + 1, targets.Count));
            }
            return total;
        }, token);
    }

    /// <summary>清理给定清理器，聚合进度。</summary>
    public async Task<CleanResult> CleanAsync(IEnumerable<ICleaner> targets,
        IProgress<(int done, int total)>? progress, CancellationToken token)
    {
        var list = targets.ToList();
        return await Task.Run(async () =>
        {
            long freed = 0;
            int processed = 0, failed = 0;
            var errors = new List<string>();
            var failedPaths = new List<string>();

            for (var i = 0; i < list.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var result = await list[i].CleanAsync(null, token);
                freed += result.BytesFreed;
                processed += result.ItemsProcessed;
                failed += result.ItemsFailed;
                errors.AddRange(result.Errors);
                failedPaths.AddRange(result.FailedPaths);
                progress?.Report((i + 1, list.Count));
            }
            return new CleanResult(freed, processed, failed, errors, failedPaths);
        }, token);
    }
}