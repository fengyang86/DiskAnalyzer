using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning;
using DiskAnalyzer.Services.Cleaning.Cleaners;
using DiskAnalyzer.Services.Cleaning.Rules;
using DiskAnalyzer.ViewModels;
using Xunit;

namespace DiskAnalyzer.Tests.Rules;

public class FileLockDetectorTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "DiskAnalyzer.Lock." + Guid.NewGuid().ToString("N"));
    public FileLockDetectorTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    private sealed class StubCleaner : CleanerBase
    {
        private readonly RiskLevel _risk;
        public StubCleaner(string name, IEnumerable<CleanItem> items, RiskLevel risk = RiskLevel.Safe)
        {
            Name = name;
            _risk = risk;
            _items.AddRange(items);
        }
        public override string Name { get; }
        public override string Description => "";
        public override RiskLevel Risk => _risk;
        protected override IEnumerable<string> CollectRoots() => Array.Empty<string>();
    }

    [Fact]
    public void ConfirmViewModel_DangerousRequiresAcknowledgment()
    {
        var danger = new StubCleaner("危险", Array.Empty<CleanItem>(), RiskLevel.Dangerous);
        var vm = new DiskAnalyzer.ViewModels.CleanConfirmViewModel(new[] { danger });

        Assert.True(vm.HasDangerous);
        Assert.False(vm.CanConfirm);          // 未勾选风险确认前不可清理
        vm.AcknowledgeRisk = true;
        Assert.True(vm.CanConfirm);           // 勾选后方可清理
    }

    [Fact]
    public void ConfirmViewModel_SafeOnly_CanConfirmImmediately()
    {
        var safe = new StubCleaner("安全", Array.Empty<CleanItem>(), RiskLevel.Safe);
        var vm = new DiskAnalyzer.ViewModels.CleanConfirmViewModel(new[] { safe });

        Assert.False(vm.HasDangerous);
        Assert.True(vm.CanConfirm);
    }

    private static CleanRule SimpleRule() => new()
    {
        Id = "badge.x", Name = "徽标", Description = "测试", Risk = RiskLevel.Safe,
        Locations = new List<LocationRule> { new() { Root = "%TEMP%", Match = "" } },
    };

    [Theory]
    [InlineData(RuleSource.BuiltIn, "内置规则")]
    [InlineData(RuleSource.User, "用户规则")]
    [InlineData(RuleSource.Remote, "远程规则")]
    public void CleanerRow_RuleSourceBadge(RuleSource source, string expected)
    {
        var row = new CleanerRow(new RuleBasedCleaner(SimpleRule(), source));
        Assert.Equal(expected, row.SourceText);
    }

    [Fact]
    public void CleanerRow_SpecialCleaner_SystemBadge()
    {
        var row = new CleanerRow(new RecycleBinCleaner());
        Assert.Equal("系统", row.SourceText);
    }

    [Fact]
    public void DetectLocked_FindsExclusivelyLockedFile()
    {
        var locked = Path.Combine(_dir, "locked.tmp");
        var unlocked = Path.Combine(_dir, "unlocked.tmp");
        File.WriteAllText(locked, "x");
        File.WriteAllText(unlocked, "y");

        // 独占锁定 locked 文件
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var cleaner = new StubCleaner("stub", new[]
        {
            new CleanItem { Path = locked, Size = 1 },
            new CleanItem { Path = unlocked, Size = 1 },
        });

        var found = FileLockDetector.DetectLocked(new[] { cleaner });

        Assert.Contains(locked, found);
        Assert.DoesNotContain(unlocked, found);
    }

    [Fact]
    public void DetectLocked_NoLockedFiles_ReturnsEmpty()
    {
        var unlocked = Path.Combine(_dir, "ok.tmp");
        File.WriteAllText(unlocked, "y");

        var cleaner = new StubCleaner("stub", new[] { new CleanItem { Path = unlocked, Size = 1 } });
        Assert.Empty(FileLockDetector.DetectLocked(new[] { cleaner }));
    }

    [Fact]
    public void IsLocked_OpenFileWithShareNone_IsTrue()
    {
        var f = Path.Combine(_dir, "lock.tmp");
        File.WriteAllText(f, "x");
        using var hold = new FileStream(f, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Assert.True(FileLockDetector.IsLocked(f));
    }

    [Fact]
    public void IsLocked_ClosedFile_IsFalse()
    {
        var f = Path.Combine(_dir, "free.tmp");
        File.WriteAllText(f, "x");
        Assert.False(FileLockDetector.IsLocked(f));
    }
}

public class CleanerBaseFailureTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "DiskAnalyzer.Fail." + Guid.NewGuid().ToString("N"));
    public CleanerBaseFailureTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, recursive: true); } catch { } }

    [Fact]
    public async Task CleanAsync_LockedItem_ReportedInFailedPaths()
    {
        var locked = Path.Combine(_dir, "locked.tmp");
        File.WriteAllText(locked, "x");
        // 独占锁定，确保删除失败（回收站与永久删除都会失败）
        using var hold = new FileStream(locked, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var cleaner = new RuleBasedCleaner(new CleanRule
        {
            Id = "t.lock", Name = "测试", Description = "测试", Risk = RiskLevel.Safe,
            Locations = new List<LocationRule> { new() { Root = _dir, Match = "" } },
        });
        await cleaner.ScanAsync(CancellationToken.None);
        Assert.Single(cleaner.Items);

        var result = await cleaner.CleanAsync(null, CancellationToken.None);

        Assert.Equal(0, result.ItemsProcessed);
        Assert.Equal(1, result.ItemsFailed);
        Assert.Contains(locked, result.FailedPaths);
        Assert.Single(result.Errors);
        Assert.True(File.Exists(locked));      // 锁定文件未被删除
        Assert.Empty(cleaner.Items);           // 清理后列表清空
    }

    [Fact]
    public async Task CleanAsync_AllSucceed_EmptyFailedPaths()
    {
        var f1 = Path.Combine(_dir, "a.tmp");
        var f2 = Path.Combine(_dir, "b.tmp");
        File.WriteAllText(f1, "x");
        File.WriteAllText(f2, "yy");

        var cleaner = new RuleBasedCleaner(new CleanRule
        {
            Id = "t.ok", Name = "测试", Description = "测试", Risk = RiskLevel.Safe,
            Locations = new List<LocationRule> { new() { Root = _dir, Match = "" } },
        });
        await cleaner.ScanAsync(CancellationToken.None);
        var result = await cleaner.CleanAsync(null, CancellationToken.None);

        Assert.Equal(2, result.ItemsProcessed);
        Assert.Equal(0, result.ItemsFailed);
        Assert.Empty(result.FailedPaths);
        // 文件已移至回收站（或永久删除兜底），磁盘上应不存在
        Assert.False(File.Exists(f1));
        Assert.False(File.Exists(f2));
    }
}
