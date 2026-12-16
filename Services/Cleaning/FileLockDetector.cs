using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;
using Microsoft.Win32.SafeHandles;

namespace DiskAnalyzer.Services.Cleaning;

/// <summary>Result of probing whether a file can currently be deleted.</summary>
public enum FileLockState
{
    /// <summary>The path can be opened for delete (sharing-wise) — not blocked.</summary>
    Free,
    /// <summary>Another handle holds the file in a way that prevents deletion (sharing/lock violation).</summary>
    Locked,
    /// <summary>The current user lacks delete permission for the path.</summary>
    AccessDenied,
    NotFound,
    Unknown,
}

/// <summary>
/// 被占用文件探测：只做“现在是否可删除”的共享冲突探测（对文件请求 DELETE 访问并允许
/// 其他进程读写删）。相比“尝试只读打开”：
///   - 能识别 <c>FileAccess.Write + FileShare.Read</c> 这类“可读但不可删”的常见写锁
///     （浏览器数据库、日志句柄等）；这类文件只读打开会成功，却会在清理时失败；
///   - 只把共享/锁冲突（Win32 32/33）归为 <see cref="FileLockState.Locked"/>，权限不足
///     单独归为 <see cref="FileLockState.AccessDenied"/>，其余错误不再一律当成“被占用”。
/// 仅作为确认页的提示依据，不阻断清理；真正删除时仍由 FileDeleter 处理失败。
/// </summary>
public static class FileLockDetector
{
    public const int DefaultSampleCap = 200;

    private const uint DeleteAccess = 0x00010000;
    private const uint ShareReadWriteDelete = 0x00000007;
    private const uint OpenExisting = 3;
    private const uint FileFlagBackupSemantics = 0x02000000; // required to open directories with DELETE access

    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;
    private const int ErrorAccessDenied = 5;
    private const int ErrorFileNotFound = 2;
    private const int ErrorPathNotFound = 3;
    private const int ErrorInvalidParameter = 87;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    /// <summary>
    /// Probes whether <paramref name="path"/> can be deleted right now (sharing + permission test).
    /// Works for files and (via FILE_FLAG_BACKUP_SEMANTICS) directories on Windows.
    /// </summary>
    public static FileLockState Probe(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return FileLockState.Unknown;
        if (!OperatingSystem.IsWindows()) return ProbePortable(path);
        try
        {
            using var handle = CreateFileW(path, DeleteAccess, ShareReadWriteDelete, IntPtr.Zero,
                OpenExisting, FileFlagBackupSemantics, IntPtr.Zero);
            if (!handle.IsInvalid) return FileLockState.Free;
            var err = Marshal.GetLastWin32Error();
            return err switch
            {
                ErrorSharingViolation or ErrorLockViolation => FileLockState.Locked,
                ErrorAccessDenied => FileLockState.AccessDenied,
                ErrorFileNotFound or ErrorPathNotFound => FileLockState.NotFound,
                _ => FileLockState.Unknown,
            };
        }
        catch
        {
            return FileLockState.Unknown;
        }
    }

    /// <summary>Portable fallback (non-Windows, not used by the current Windows build).</summary>
    private static FileLockState ProbePortable(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return FileLockState.Free;
        }
        catch (FileNotFoundException) { return FileLockState.NotFound; }
        catch (DirectoryNotFoundException) { return FileLockState.NotFound; }
        catch (UnauthorizedAccessException) { return FileLockState.AccessDenied; }
        catch (IOException) { return FileLockState.Locked; }
        catch { return FileLockState.Unknown; }
    }

    /// <summary>True when the path is currently blocked by another handle (sharing/lock violation).</summary>
    public static bool IsLocked(string path) => Probe(path) == FileLockState.Locked;

    /// <summary>
    /// 选择要探测的候选文件（确定性抽样，最多 <paramref name="sampleCap"/> 个）：
    ///   1) 每个清理器先按大小取最大的 25%（大文件/活跃文件更可能被占用）；
    ///   2) 其余名额在剩余条目中按枚举顺序均匀间隔抽取（覆盖树中不同位置的中小文件）；
    ///   3) 多个清理器之间轮询分配名额，保证每条规则都有代表，而不是被第一条大规则占满。
    /// 只挑选非目录、路径去重后的条目；不修改清理器或其 Items。
    /// </summary>
    public static IReadOnlyList<CleanItem> SelectSamples(IEnumerable<ICleaner> cleaners, int sampleCap = DefaultSampleCap)
    {
        if (cleaners is null || sampleCap <= 0) return Array.Empty<CleanItem>();

        var pools = new List<List<CleanItem>>();
        foreach (var cleaner in cleaners)
        {
            List<CleanItem>? items = null;
            try
            {
                foreach (var item in cleaner.Items)
                {
                    if (item.IsDirectory) continue;
                    items ??= new List<CleanItem>();
                    items.Add(item);
                }
            }
            catch
            {
                // A faulty cleaner must never break the lock hint for the others.
                continue;
            }
            if (items is null || items.Count == 0) continue;
            pools.Add(Dedupe(items));
        }
        if (pools.Count == 0) return Array.Empty<CleanItem>();

        var total = pools.Sum(p => p.Count);
        var budget = Math.Min(sampleCap, total);
        var result = new List<CleanItem>(budget);
        var chosen = new HashSet<CleanItem>[pools.Count];
        for (var p = 0; p < pools.Count; p++) chosen[p] = new HashSet<CleanItem>();

        // 1) 每条有命中的清理器先取最大的一个：保证名额不被第一条大规则占满。
        for (var p = 0; p < pools.Count && result.Count < budget; p++)
        {
            var largest = pools[p].OrderByDescending(i => i.Size).First();
            chosen[p].Add(largest);
            result.Add(largest);
        }

        // 2) 剩余名额按各清理器剩余候选数比例分配。
        var remaining = budget - result.Count;
        if (remaining > 0)
        {
            var avail = new int[pools.Count];
            for (var p = 0; p < pools.Count; p++) avail[p] = pools[p].Count - chosen[p].Count;
            var totalAvail = avail.Sum();
            if (totalAvail > 0)
            {
                var quotas = new int[pools.Count];
                var assigned = 0;
                var fractions = new List<(int Pool, double Frac)>();
                for (var p = 0; p < pools.Count; p++)
                {
                    var exact = (double)remaining * avail[p] / totalAvail;
                    quotas[p] = (int)Math.Floor(exact);
                    fractions.Add((p, exact - quotas[p]));
                    assigned += quotas[p];
                }
                foreach (var (p, _) in fractions.OrderByDescending(f => f.Frac).ThenBy(f => f.Pool))
                {
                    if (assigned >= remaining) break;
                    if (quotas[p] < avail[p]) { quotas[p]++; assigned++; }
                }
                var guard = 0;
                while (assigned < remaining && guard++ < pools.Count * 2)
                {
                    var progressed = false;
                    for (var p = 0; p < pools.Count && assigned < remaining; p++)
                    {
                        if (quotas[p] < avail[p]) { quotas[p]++; assigned++; progressed = true; }
                    }
                    if (!progressed) break;
                }

                // 3) 每条清理器内部：名额的约 40% 取剩余里最大的，其余按枚举顺序均匀间隔抽取。
                for (var p = 0; p < pools.Count; p++)
                {
                    if (quotas[p] <= 0) continue;
                    var rest = pools[p].Where(i => !chosen[p].Contains(i)).ToList();
                    var quota = Math.Min(quotas[p], rest.Count);
                    if (quota <= 0) continue;
                    var picked = new HashSet<CleanItem>();
                    var topQ = quota >= 2 ? Math.Max(1, (int)Math.Round(quota * 0.4)) : 0;
                    if (topQ > 0)
                    {
                        foreach (var it in rest.OrderByDescending(i => i.Size).Take(topQ))
                        {
                            picked.Add(it);
                            result.Add(it);
                        }
                    }
                    var spreadQ = quota - picked.Count;
                    if (spreadQ > 0)
                    {
                        var spreadPool = rest.Where(i => !picked.Contains(i)).ToList();
                        var stride = (double)spreadPool.Count / spreadQ;
                        for (var k = 0; k < spreadQ && result.Count < budget; k++)
                        {
                            var at = Math.Min(spreadPool.Count - 1, (int)(k * stride));
                            var it = spreadPool[at];
                            if (picked.Add(it)) result.Add(it);
                        }
                        for (var i = 0; i < spreadPool.Count && picked.Count < quota && result.Count < budget; i++)
                            if (picked.Add(spreadPool[i])) result.Add(spreadPool[i]);
                    }
                }
            }
        }
        if (result.Count > budget) result.RemoveRange(budget, result.Count - budget);
        return result;
    }

    private static List<CleanItem> Dedupe(List<CleanItem> items)
    {
        if (items.Count <= 1) return items;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<CleanItem>(items.Count);
        foreach (var item in items)
            if (seen.Add(item.Path)) result.Add(item);
        return result;
    }

    /// <summary>Probes a pre-selected list of items; returns paths that are locked or access-denied.</summary>
    public static IReadOnlyList<string> ProbeSamples(IReadOnlyList<CleanItem> samples, CancellationToken token = default)
    {
        var blocked = new List<string>();
        if (samples is null || samples.Count == 0) return blocked;
        foreach (var item in samples)
        {
            token.ThrowIfCancellationRequested();
            var state = Probe(item.Path);
            // "Locked" = another handle prevents deletion; "AccessDenied" = the current user
            // cannot delete it (e.g. needs elevation). Both are useful warnings in the confirm
            // dialog. Unknown/NotFound/Free are not reported. Directories are skipped upstream.
            if (state is FileLockState.Locked or FileLockState.AccessDenied)
                blocked.Add(item.Path);
        }
        return blocked;
    }

    /// <summary>同步抽样探测（测试/后台线程可直接调用）。</summary>
    public static IReadOnlyList<string> DetectLocked(IEnumerable<ICleaner> cleaners, int sampleCap = DefaultSampleCap)
        => DetectLocked(cleaners, sampleCap, CancellationToken.None);

    public static IReadOnlyList<string> DetectLocked(IEnumerable<ICleaner> cleaners, int sampleCap, CancellationToken token)
        => ProbeSamples(SelectSamples(cleaners, sampleCap), token);

    /// <summary>后台线程执行探测，避免确认页在 UI 线程上打开文件（可能被慢盘/网络路径卡住）。</summary>
    public static Task<IReadOnlyList<string>> DetectLockedAsync(
        IEnumerable<ICleaner> cleaners, int sampleCap = DefaultSampleCap, CancellationToken token = default)
        => Task.Run(() => DetectLocked(cleaners, sampleCap, token), token);
}
