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

    /// <summary>并行扫描的并发度（多数规则只是若干路径探测；重规则 1 条，4 路足够且不打满磁盘）。</summary>
    public const int MaxScanConcurrency = 4;

    private ScanErrorInfo[] _scanErrors = Array.Empty<ScanErrorInfo>();

    /// <summary>
    /// 最近一次 ScanAsync 中单条清理器抛出的非取消异常（错误被隔离，其余清理器照常返回结果）。
    /// 每次 ScanAsync 开始时清空；扫描结束后返回稳定顺序（按清理器在目标序列中的下标）的只读快照，
    /// 可安全跨线程读取。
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
    /// 并行扫描下 done 表示"已完成数"（1..total），回调可能从线程池线程触发。
    /// 旧的两参数调用方式保持兼容。
    /// </param>
    public async Task<long> ScanAsync(IEnumerable<ICleaner>? subset, CancellationToken token,
        IProgress<(int done, int total)>? progress = null)
    {
        var targets = (subset ?? Cleaners).ToList();
        _scanErrors = Array.Empty<ScanErrorInfo>();
        if (targets.Count == 0)
        {
            token.ThrowIfCancellationRequested();
            return 0;
        }

        // 在后台线程执行，避免枚举卡顿 UI；清理器之间互不依赖，用有界并发缩短墙钟时间
        // （大部分规则是若干路径探测，重规则只有 1 条；并发度受 MaxScanConcurrency 限制）。
        return await Task.Run(async () =>
        {
            var count = targets.Count;
            var results = new long[count];
            var failures = new ScanErrorInfo?[count];
            var completed = 0;
            var next = -1;
            var workers = Math.Min(MaxScanConcurrency, count);
            var workerTasks = new Task[workers];

            for (var w = 0; w < workers; w++)
            {
                workerTasks[w] = Task.Run(async () =>
                {
                    while (true)
                    {
                        token.ThrowIfCancellationRequested();
                        var i = Interlocked.Increment(ref next);
                        if (i >= count) return;

                        var cleaner = targets[i];
                        try
                        {
                            results[i] = await cleaner.ScanAsync(token).ConfigureAwait(false);
                        }
                        catch (OperationCanceledException)
                        {
                            throw;   // 用户取消：终止整次扫描，不当作单条规则失败。
                        }
                        catch (Exception ex)
                        {
                            // 隔离单条清理器的异常（权限/IO/规则异常等），其余清理器继续扫描。
                            failures[i] = new ScanErrorInfo(cleaner, ex.Message);
                        }

                        var done = Interlocked.Increment(ref completed);
                        progress?.Report((done, count));
                    }
                }, CancellationToken.None);
            }

            try
            {
                await Task.WhenAll(workerTasks).ConfigureAwait(false);
            }
            catch
            {
                // 取消时多个 worker 可能同时抛出 OCE：统一为与传入 token 关联的
                // OperationCanceledException，保持调用方（VM/CLI）原有的取消语义。
                if (token.IsCancellationRequested)
                    throw new OperationCanceledException("扫描已取消。", token);
                throw;
            }
            finally
            {
                // 稳定顺序（按目标下标）的不可变快照；取消/失败时也保留已发生的单条错误。
                var errorList = new List<ScanErrorInfo>();
                for (var i = 0; i < count; i++)
                    if (failures[i] is { } failure) errorList.Add(failure);
                _scanErrors = errorList.ToArray();
            }

            long total = 0;
            for (var i = 0; i < count; i++) total += results[i];
            return total;
        }, CancellationToken.None);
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
