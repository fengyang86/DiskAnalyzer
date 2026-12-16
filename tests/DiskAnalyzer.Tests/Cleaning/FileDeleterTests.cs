using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning;
using Xunit;

namespace DiskAnalyzer.Tests.Cleaning;

/// <summary>
/// FileDeleter / CleanerBase 的删除语义回归：
///  - 回收站模式（sendToRecycleBin: true）失败时绝不回退为永久删除；
///  - 永久删除只在调用方显式 sendToRecycleBin: false 时发生；
///  - AllowPermanentFallback=false（Caution/Dangerous 级）因此真正生效。
/// 所有文件操作仅限独立的临时目录；回收站失败场景用 "\\?\" 扩展路径触发
/// （Shell 的 SHFileOperation 拒绝该前缀，而 .NET 的 File.Delete 支持它）。
/// </summary>
public class FileDeleterTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(),
        "DiskAnalyzer.FileDeleter." + Guid.NewGuid().ToString("N"));

    public FileDeleterTests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, recursive: true); } catch { }
    }

    /// <summary>Dangerous 级清理器：明确禁止永久删除兜底。</summary>
    private sealed class RecycleOnlyCleaner : CleanerBase
    {
        public RecycleOnlyCleaner(string path)
        {
            _items.Add(new CleanItem { Path = path, Size = 1, IsDirectory = false });
        }

        public override string Name => "回收站-only 桩";
        public override string Description => "测试用";
        public override RiskLevel Risk => RiskLevel.Dangerous;
        protected override bool AllowPermanentFallback => false;
        protected override IEnumerable<string> CollectRoots() => Array.Empty<string>();
    }

    [Fact]
    public void TryDelete_RecycleMode_FailureNeverFallsBackToPermanentDelete()
    {
        // 修复前：SHFileOperation 失败后会静默落入 File.Delete（永久删除）并返回 true；
        // 修复后：回收模式直接返回 false，文件保持不动。
        var file = Path.Combine(_dir, "recycle-only.tmp");
        File.WriteAllText(file, "x");
        var extended = @"\\?\" + file;
        Assert.True(File.Exists(extended));   // .NET 接受扩展路径

        var deleted = FileDeleter.TryDelete(extended, isDirectory: false, sendToRecycleBin: true);

        Assert.False(deleted);
        Assert.True(File.Exists(file));       // 未被永久删除
    }

    [Fact]
    public void TryDelete_RecycleMode_LockedFile_ReturnsFalseAndKeepsFile()
    {
        var file = Path.Combine(_dir, "locked.tmp");
        File.WriteAllText(file, "x");
        using var hold = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);

        var deleted = FileDeleter.TryDelete(file, isDirectory: false, sendToRecycleBin: true);

        Assert.False(deleted);
        Assert.True(File.Exists(file));
    }

    [Fact]
    public void TryDelete_PermanentMode_RemovesFile()
    {
        var file = Path.Combine(_dir, "perm.tmp");
        File.WriteAllText(file, "x");

        Assert.True(FileDeleter.TryDelete(file, isDirectory: false, sendToRecycleBin: false));
        Assert.False(File.Exists(file));
    }

    [Fact]
    public void TryDelete_PermanentMode_RemovesDirectoryTree()
    {
        var sub = Path.Combine(_dir, "tree");
        Directory.CreateDirectory(sub);
        File.WriteAllText(Path.Combine(sub, "a.tmp"), "a");
        File.WriteAllText(Path.Combine(sub, "b.tmp"), "b");

        Assert.True(FileDeleter.TryDelete(sub, isDirectory: true, sendToRecycleBin: false));
        Assert.False(Directory.Exists(sub));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TryDelete_AlreadyGone_ReturnsTrue(bool sendToRecycleBin)
    {
        Assert.True(FileDeleter.TryDelete(Path.Combine(_dir, "missing.tmp"), isDirectory: false, sendToRecycleBin));
        Assert.True(FileDeleter.TryDelete(Path.Combine(_dir, "missing-dir"), isDirectory: true, sendToRecycleBin));
    }

    [Fact]
    public async Task CleanerBase_DangerousTier_RecycleFailureIsReportedAndNotPermanentlyDeleted()
    {
        // 回收站失败 + AllowPermanentFallback=false：修复前 FileDeleter 会偷偷永久删除
        // 并让清理器以为"已处理"；修复后应计入失败、保留文件，等待用户重试/提权。
        var file = Path.Combine(_dir, "dangerous.tmp");
        File.WriteAllText(file, "x");
        var extended = @"\\?\" + file;

        var cleaner = new RecycleOnlyCleaner(extended);
        var result = await cleaner.CleanAsync(null, CancellationToken.None);

        Assert.Equal(0, result.ItemsProcessed);
        Assert.Equal(1, result.ItemsFailed);
        Assert.Contains(extended, result.FailedPaths);
        Assert.True(File.Exists(file));
    }

    /// <summary>Safe 级清理器（未覆盖 AllowPermanentFallback，旧默认会永久删除兜底）。</summary>
    private sealed class SafeDefaultCleaner : CleanerBase
    {
        public SafeDefaultCleaner(string path)
        {
            _items.Add(new CleanItem { Path = path, Size = 1, IsDirectory = false });
        }
        public override string Name => "safe 桩";
        public override string Description => "测试用";
        public override RiskLevel Risk => RiskLevel.Safe;
        protected override IEnumerable<string> CollectRoots() => Array.Empty<string>();
    }

    [Fact]
    public async Task CleanerBase_SafeTier_RecycleFailure_NeverPermanentlyDeletes()
    {
        // 旧实现中 Safe 级回收失败会走永久删除兜底，与确认页“可撤销；失败项跳过”矛盾。
        // 现在清理器一律只走回收站语义：失败（或用户取消 Windows 的永久删除提示）→ 跳过并写报告。
        var file = Path.Combine(_dir, "safe-fallback.tmp");
        File.WriteAllText(file, "x");
        var extended = @"\\?\" + file;

        var cleaner = new SafeDefaultCleaner(extended);
        var result = await cleaner.CleanAsync(null, CancellationToken.None);

        Assert.Equal(0, result.ItemsProcessed);
        Assert.Equal(1, result.ItemsFailed);
        Assert.Contains(extended, result.FailedPaths);
        Assert.True(File.Exists(file)); // untouched — never silently permanently deleted
        Assert.Empty(cleaner.Items);    // stale item snapshot cleared for a retry
    }

    [Fact]
    public async Task CleanerBase_AlreadyMissingItem_IsNotCountedAsFreedOrProcessed()
    {
        // A file that vanished between scan and clean must not be reported as "freed".
        var cleaner = new SafeDefaultCleaner(Path.Combine(_dir, "vanished.tmp"));
        var result = await cleaner.CleanAsync(null, CancellationToken.None);

        Assert.Equal(0, result.BytesFreed);
        Assert.Equal(0, result.ItemsProcessed);
        Assert.Equal(0, result.ItemsFailed);
        Assert.Empty(cleaner.Items);
    }
}
