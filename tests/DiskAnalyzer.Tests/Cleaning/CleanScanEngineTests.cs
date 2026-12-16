using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;
using Xunit;

namespace DiskAnalyzer.Tests.Cleaning;

/// <summary>
/// 清理扫描引擎（FastTreeWalk / RuleBasedCleaner 单次 FileSystemEnumerable 遍历）的语义回归：
///  - Filter（extensions / prefixes / patterns / MinAgeDays / MinSizeBytes / OnlyEmptyDirectories）逐条等价；
///  - 空目录判定保持旧语义：子树中没有任何非零字节文件即算空目录（只含 0 字节文件/空子目录也算）；
///  - 一级子目录达到并行阈值后结果与串行一致；
///  - 重解析点（junction / 符号链接）不被跟随（避免循环与重复计数）。
/// </summary>
public class CleanScanEngineTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(),
        "DiskAnalyzer.FastScan." + Guid.NewGuid().ToString("N"));

    public CleanScanEngineTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            // 先移除测试里创建的 junction（若存在），避免递归删除时受影响。
            var loop = Path.Combine(_root, "loop");
            if (Directory.Exists(loop)) { try { Directory.Delete(loop); } catch { } }
            Directory.Delete(_root, recursive: true);
        }
        catch { }
    }

    private string P(params string[] parts) => Path.Combine(new[] { _root }.Concat(parts).ToArray());

    private static string[] Rel(IEnumerable<CleanItem> items, string root)
        => items.Select(i => Path.GetRelativePath(root, i.Path).Replace('\\', '/'))
            .OrderBy(x => x, StringComparer.Ordinal).ToArray();

    private RuleBasedCleaner MakeCleaner(Filter? filter, string match = "", bool deleteRootItself = false)
        => new(new CleanRule
        {
            Id = "test.fastscan",
            Name = "fastscan",
            Description = "fastscan",
            Risk = RiskLevel.Safe,
            Locations = new List<LocationRule>
            {
                new() { Root = _root, Match = match, Filter = filter, DeleteRootItself = deleteRootItself },
            },
        });

    private static void Age(string path, int daysAgo)
        => File.SetLastWriteTime(path, DateTime.Now.AddDays(-daysAgo));

    [Fact]
    public async Task Scan_FilteredTree_EmitsMatchingFilesAndEmptyDirs_PreservingOldSemantics()
    {
        // 结构：
        //   old-top.log (2B, 旧)          → 命中
        //   fresh-top.log (2B, 新)        → 年龄过滤掉
        //   note.txt (2B)                 → 扩展名不匹配
        //   a/data.bin (2B) + a/b/old.log (5B, 旧) → only old.log 命中；a/b 非空
        //   emptyTop/                     → 空目录条目
        //   nested/emptyInner/            → 空目录条目（nested 自身非空？它含子目录 emptyInner/emptyDeep，均无字节 → nested 也是空）
        //   nested/emptyDeep/leaf/        → 空目录条目
        //   zeroOnly/zero.txt (0B)        → 只含 0 字节文件：旧语义下 zeroOnly 仍算空目录
        Directory.CreateDirectory(P("a", "b"));
        Directory.CreateDirectory(P("emptyTop"));
        Directory.CreateDirectory(P("nested", "emptyInner"));
        Directory.CreateDirectory(P("nested", "emptyDeep", "leaf"));
        Directory.CreateDirectory(P("zeroOnly"));
        File.WriteAllText(P("zeroOnly", "zero.txt"), "");
        File.WriteAllText(P("a", "b", "old.log"), "12345");
        File.WriteAllText(P("a", "data.bin"), "xx");
        File.WriteAllText(P("old-top.log"), "12");
        File.WriteAllText(P("fresh-top.log"), "34");
        File.WriteAllText(P("note.txt"), "hi");
        Age(P("a", "b", "old.log"), 10);
        Age(P("old-top.log"), 10);

        var cleaner = MakeCleaner(new Filter { Extensions = new[] { ".log" }, MinAgeDays = 7 });
        var total = await cleaner.ScanAsync(CancellationToken.None);

        Assert.Equal(7, total);                 // 5 + 2
        Assert.Equal(7, cleaner.ReclaimableSize);

        var expected = new[]
        {
            "a/b/old.log", "emptyTop", "nested", "nested/emptyDeep", "nested/emptyDeep/leaf",
            "nested/emptyInner", "old-top.log", "zeroOnly",
        };
        Assert.Equal(expected, Rel(cleaner.Items, _root));

        // 命中文件的 Size 正确；空目录条目 Size=0 且 IsDirectory=true。
        var byRel = cleaner.Items.ToDictionary(i => Path.GetRelativePath(_root, i.Path).Replace('\\', '/'));
        Assert.Equal(5, byRel["a/b/old.log"].Size);
        Assert.Equal(2, byRel["old-top.log"].Size);
        Assert.False(byRel["old-top.log"].IsDirectory);
        foreach (var dir in new[] { "emptyTop", "nested", "nested/emptyDeep", "nested/emptyDeep/leaf", "nested/emptyInner", "zeroOnly" })
        {
            Assert.Equal(0, byRel[dir].Size);
            Assert.True(byRel[dir].IsDirectory, dir + " should be an empty-directory item");
        }
    }

    [Fact]
    public async Task Scan_OnlyEmptyDirectories_CollectsEmptyDirsOnly()
    {
        Directory.CreateDirectory(P("d1"));
        Directory.CreateDirectory(P("d2"));
        File.WriteAllText(P("d2", "x.bin"), "x");          // d2 非空
        Directory.CreateDirectory(P("d3", "sub"));
        File.WriteAllText(P("d3", "zero.txt"), "");          // 只有 0 字节文件 → d3、d3/sub 都算空
        File.WriteAllText(P("top.bin"), "yy");

        var cleaner = MakeCleaner(new Filter { OnlyEmptyDirectories = true });
        var total = await cleaner.ScanAsync(CancellationToken.None);

        Assert.Equal(0, total);
        Assert.Equal(new[] { "d1", "d3", "d3/sub" }, Rel(cleaner.Items, _root));
        Assert.All(cleaner.Items, i => Assert.True(i.IsDirectory));
    }

    [Fact]
    public async Task Scan_PrefixExtensionMinSize_CombinedFiltering()
    {
        File.WriteAllText(P("cache-a.bin"), new string('a', 10));
        File.WriteAllText(P("cache-b.bin"), "abc");              // < 5 字节
        File.WriteAllText(P("cache-c.tmp"), new string('c', 30));
        File.WriteAllText(P("other.bin"), new string('o', 40));

        var cleaner = MakeCleaner(new Filter
        {
            NamePrefixes = new[] { "cache-" },
            Extensions = new[] { ".bin" },
            MinSizeBytes = 5,
        });
        var total = await cleaner.ScanAsync(CancellationToken.None);

        Assert.Equal(10, total);
        Assert.Equal(new[] { "cache-a.bin" }, Rel(cleaner.Items, _root));
    }

    [Fact]
    public async Task Scan_ParallelPartitions_ProduceSameSemanticsAsSerial()
    {
        // 12 个一级子目录（>= 并行阈值）：偶数分区含空子目录，奇数分区含只装 0 字节文件的子目录；
        // 每个分区一个旧 .log 命中；另有直接位于根下的旧 .log。
        for (var i = 0; i < 12; i++)
        {
            var part = $"p{i:00}";
            Directory.CreateDirectory(P(part, "sub"));
            if (i % 2 == 0)
            {
                Directory.CreateDirectory(P(part, "sub", "leaf"));   // 空目录（嵌套）
            }
            else
            {
                File.WriteAllText(P(part, "sub", "zero.bin"), "");   // 0 字节 → sub 仍算空
            }
            File.WriteAllText(P(part, "data.bin"), "xxxx");          // 非零字节 → 分区根非空
            var log = P(part, "old.log");
            File.WriteAllText(log, "1234567890");                    // 10 字节
            Age(log, 10);
        }
        var topLog = P("top-old.log");
        File.WriteAllText(topLog, "12");
        Age(topLog, 10);

        var cleaner = MakeCleaner(new Filter { Extensions = new[] { ".log" }, MinAgeDays = 7 });
        var total = await cleaner.ScanAsync(CancellationToken.None);

        Assert.Equal(122, total);   // 12 * 10 + 2
        Assert.Equal(total, cleaner.ReclaimableSize);

        var rel = Rel(cleaner.Items, _root);
        var expectedLogs = Enumerable.Range(0, 12).Select(i => $"p{i:00}/old.log").Append("top-old.log").OrderBy(x => x, StringComparer.Ordinal).ToArray();
        Assert.Equal(expectedLogs, rel.Where(x => x.EndsWith(".log")).ToArray());

        var expectedEmptyDirs = new List<string>();
        for (var i = 0; i < 12; i++)
        {
            expectedEmptyDirs.Add($"p{i:00}/sub");
            if (i % 2 == 0) expectedEmptyDirs.Add($"p{i:00}/sub/leaf");
        }
        Assert.Equal(expectedEmptyDirs.OrderBy(x => x, StringComparer.Ordinal).ToArray(),
            rel.Where(x => !x.EndsWith(".log")).ToArray());
    }

    [Fact]
    public async Task Scan_JunctionLoop_IsNotFollowed_AndScanTerminates()
    {
        // 创建 root/loop -> root 的目录 junction（无需管理员权限）；若不支持则跳过断言。
        var loop = P("loop");
        try
        {
            var psi = new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{loop}\" \"{_root}\"")
            {
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            };
            using var proc = Process.Start(psi);
            if (proc is null) return;
            proc.WaitForExit(10000);
            if (proc.ExitCode != 0 || !Directory.Exists(loop)) return;
        }
        catch
        {
            return;   // 环境不支持 junction：跳过
        }

        var log = P("real-old.log");
        File.WriteAllText(log, "12345");
        Age(log, 10);

        var cleaner = MakeCleaner(new Filter { Extensions = new[] { ".log" }, MinAgeDays = 7 });
        var scan = cleaner.ScanAsync(CancellationToken.None);
        var finished = await Task.WhenAny(scan, Task.Delay(15000));
        Assert.Same(scan, finished);           // 若跟随 junction 会循环/超时
        var total = await scan;

        Assert.Equal(5, total);
        Assert.Equal(new[] { "real-old.log" }, Rel(cleaner.Items, _root));
    }

    [Fact]
    public async Task Scan_DeleteRootItself_SumsAllBytes()
    {
        Directory.CreateDirectory(P("cache", "nested"));
        File.WriteAllText(P("cache", "a.bin"), "123");
        File.WriteAllText(P("cache", "nested", "b.bin"), "4567");

        var cleaner = MakeCleaner(filter: null, match: "cache", deleteRootItself: true);
        var total = await cleaner.ScanAsync(CancellationToken.None);

        Assert.Equal(7, total);
        var item = Assert.Single(cleaner.Items);
        Assert.True(item.IsDirectory);
        Assert.Equal(7, item.Size);
        Assert.Equal(P("cache"), item.Path);
    }
}

/// <summary>
/// DiskCleanerService.ScanAsync 的有界并行扫描：错误隔离、ScanErrors 稳定顺序、
/// 进度回调、取消语义与错误清理。
/// </summary>
public class DiskCleanerServiceParallelTests
{
    private sealed class StubCleaner : ICleaner
    {
        private readonly Func<CancellationToken, Task<long>> _scan;

        public StubCleaner(string name, Func<CancellationToken, Task<long>> scan)
        {
            Name = name;
            _scan = scan;
        }

        public string Name { get; }
        public string Description => "";
        public RiskLevel Risk => RiskLevel.Safe;
        public bool RequiresElevation => false;
        public ImpactInfo? Impact => null;
        public IReadOnlyList<CleanItem> Items => Array.Empty<CleanItem>();
        public long ReclaimableSize => 0;
        public Task<long> ScanAsync(CancellationToken token) => _scan(token);
        public Task<CleanResult> CleanAsync(IProgress<int>? progress, CancellationToken token)
            => Task.FromResult(new CleanResult(0, 0, 0, Array.Empty<string>(), Array.Empty<string>()));
    }

    private sealed class SyncProgress : IProgress<(int done, int total)>
    {
        private readonly object _lock = new();
        public List<(int done, int total)> Reports { get; } = new();
        public void Report((int done, int total) value) { lock (_lock) Reports.Add(value); }
    }

    private static StubCleaner Ok(string name, long bytes)
        => new(name, _ => Task.FromResult(bytes));

    private static DiskCleanerService NewService()
        => new(Path.Combine(Path.GetTempPath(), "DiskAnalyzer.NoUserRules." + Guid.NewGuid().ToString("N")));

    [Fact]
    public async Task ScanAsync_RunsCleanersConcurrently()
    {
        var svc = NewService();
        using var bothEntered = new CountdownEvent(2);

        Task<long> WaitForPeer()
        {
            bothEntered.Signal();
            // 串行执行时第一个清理器会等满 5 秒并抛错（被隔离成 ScanError）→ 测试失败。
            if (!bothEntered.Wait(5000)) throw new TimeoutException("cleaners did not run concurrently");
            return Task.FromResult(7L);
        }

        var stubs = new ICleaner[]
        {
            new StubCleaner("a", _ => WaitForPeer()),
            new StubCleaner("b", _ => WaitForPeer()),
            Ok("c", 5),
        };

        var total = await svc.ScanAsync(stubs, CancellationToken.None);

        Assert.Equal(19, total);
        Assert.Empty(svc.ScanErrors);
    }

    [Fact]
    public async Task ScanAsync_BoundsConcurrency()
    {
        var svc = NewService();
        var active = 0;
        var maxActive = 0;
        var stubs = Enumerable.Range(0, 12).Select(i => new StubCleaner($"s{i}", _ =>
        {
            var now = Interlocked.Increment(ref active);
            if (now > maxActive)
            {
                // 记录观测到的最大并发（无锁更新足够用于上限断言）。
                var seen = Volatile.Read(ref maxActive);
                while (now > seen && Interlocked.CompareExchange(ref maxActive, now, seen) != seen)
                    seen = Volatile.Read(ref maxActive);
            }
            Thread.Sleep(40);
            Interlocked.Decrement(ref active);
            return Task.FromResult(1L);
        })).Cast<ICleaner>().ToArray();

        var total = await svc.ScanAsync(stubs, CancellationToken.None);

        Assert.Equal(12, total);
        Assert.Empty(svc.ScanErrors);
        Assert.InRange(Volatile.Read(ref maxActive), 1, DiskCleanerService.MaxScanConcurrency);
    }

    [Fact]
    public async Task ScanAsync_IsolatesFailures_InStableOrder_AndReportsProgress()
    {
        var svc = NewService();
        var stubs = new ICleaner[]
        {
            Ok("good-0", 10),
            new StubCleaner("bad-1", _ => throw new UnauthorizedAccessException("denied-1")),
            Ok("good-2", 20),
            new StubCleaner("bad-3", _ => throw new InvalidOperationException("boom-3")),
            Ok("good-4", 30),
        };
        var progress = new SyncProgress();

        var total = await svc.ScanAsync(stubs, CancellationToken.None, progress);

        Assert.Equal(60, total);
        Assert.Equal(2, svc.ScanErrors.Count);
        // 稳定顺序：按清理器在目标序列中的下标。
        Assert.Equal(new[] { "bad-1", "bad-3" }, svc.ScanErrors.Select(e => e.CleanerName).ToArray());
        Assert.Contains("denied-1", svc.ScanErrors[0].Message);
        Assert.Contains("boom-3", svc.ScanErrors[1].Message);

        // 进度：每个清理器完成时报告一次，done 覆盖 1..N，total 恒为 N。
        Assert.Equal(5, progress.Reports.Count);
        Assert.All(progress.Reports, r => Assert.Equal(5, r.total));
        Assert.Equal(new[] { 1, 2, 3, 4, 5 }, progress.Reports.Select(r => r.done).OrderBy(x => x).ToArray());

        // 下一次扫描开始时清空 ScanErrors。
        var total2 = await svc.ScanAsync(new ICleaner[] { Ok("x", 1), Ok("y", 2) }, CancellationToken.None);
        Assert.Equal(3, total2);
        Assert.Empty(svc.ScanErrors);
    }

    [Fact]
    public async Task ScanAsync_Cancellation_ThrowsOperationCanceled()
    {
        var svc = NewService();
        using var cts = new CancellationTokenSource();
        using var started = new ManualResetEventSlim();

        var slow = new StubCleaner("slow", async ct =>
        {
            started.Set();
            await Task.Delay(Timeout.Infinite, ct);
            return 1L;
        });
        var rest = Enumerable.Range(0, 6).Select(i => new StubCleaner($"fast-{i}", _ => Task.FromResult(1L)));
        var targets = new ICleaner[] { slow }.Concat(rest).ToArray();

        var task = svc.ScanAsync(targets, cts.Token);
        Assert.True(started.Wait(5000), "slow cleaner did not start");
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
    }

    [Fact]
    public async Task ScanAsync_OperationCanceledFromCleaner_IsNotIsolated()
    {
        var svc = NewService();
        var cancelling = new StubCleaner("cancelling", _ => throw new OperationCanceledException());
        var targets = new ICleaner[] { cancelling, Ok("good", 5) };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => svc.ScanAsync(targets, CancellationToken.None));
    }

    [Fact]
    public async Task ScanAsync_EmptySubset_ReturnsZero()
    {
        var svc = NewService();
        Assert.Equal(0, await svc.ScanAsync(Array.Empty<ICleaner>(), CancellationToken.None));
        Assert.Empty(svc.ScanErrors);
    }
}
