using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Cli;
using DiskAnalyzer.Services;
using DiskAnalyzer.Services.Mft;
using Xunit;

namespace DiskAnalyzer.Tests.Performance;

/// <summary>Covers the parallel directory scanner (fallback engine) and MFT path gating.</summary>
public class DiskScannerTests : IDisposable
{
    private readonly string _root;

    public DiskScannerTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "da_scan_test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, true); } catch { /* best-effort temp cleanup */ }
    }

    private void WriteFile(string relative, int bytes)
    {
        var path = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, new byte[bytes]);
    }

    [Fact]
    public async Task ParallelScan_ComputesTotalsCountsAndDirectoryTree()
    {
        WriteFile("root.bin", 200);
        WriteFile("a/a.bin", 100);
        WriteFile(Path.Combine("a", "b", "b.bin"), 50);
        WriteFile(Path.Combine("c", "c.bin"), 300);
        Directory.CreateDirectory(Path.Combine(_root, "empty"));

        var scanner = new DiskScanner();
        var root = scanner.CreateRoot(_root);
        await scanner.ScanAsync(root, CancellationToken.None);

        var pending = new List<PendingNode>();
        while (scanner.Pending.TryDequeue(out var p)) pending.Add(p);
        Assert.Equal(4, pending.Count); // a, a/b, c, empty
        foreach (var p in pending) p.Child.PublishFromBackground();
        root.PublishFromBackground();

        Assert.Equal(650, scanner.BytesSoFar);
        Assert.Equal(4, scanner.FilesSoFar);
        Assert.Equal(650, root.Size);
        Assert.Equal(4, root.DirectoryCount);
        Assert.Equal(1, root.FileCount);
        Assert.Equal(4, root.ReadBgDirectoryCount());
        Assert.Equal(1, root.ReadBgFileCount());

        var a = pending.Single(p => p.Child.Name == "a").Child;
        Assert.Equal(150, a.Size);
        Assert.Equal(1, a.DirectoryCount);
        Assert.Equal(1, a.ReadBgFileCount()); // a.bin only; b.bin belongs to b
        var b = pending.Single(p => p.Child.Name == "b").Child;
        Assert.Equal(50, b.Size);
        Assert.Equal(1, b.ReadBgFileCount());
        var c = pending.Single(p => p.Child.Name == "c").Child;
        Assert.Equal(300, c.Size);
        var empty = pending.Single(p => p.Child.Name == "empty").Child;
        Assert.Equal(0, empty.Size);
        Assert.Equal(0, empty.DirectoryCount);
    }

    [Fact]
    public async Task ParallelScan_KeepsOnlyTop200FileNodesPerDirectory()
    {
        for (var i = 1; i <= 230; i++)
            WriteFile(Path.Combine("many", $"f{i:D3}.bin"), i);

        var scanner = new DiskScanner();
        var root = scanner.CreateRoot(_root);
        await scanner.ScanAsync(root, CancellationToken.None);
        root.PublishFromBackground();

        Assert.True(scanner.Pending.TryDequeue(out var pending));
        var many = pending.Child;
        Assert.Equal("many", many.Name);
        many.PublishFromBackground();
        var files = many.TakeBgFiles();
        foreach (var f in files) f.PublishFromBackground();
        Assert.Equal(200, files.Count);
        Assert.Equal(230, many.FileCount);
        Assert.Equal(230, many.ReadBgFileCount());
        Assert.Equal(Enumerable.Range(1, 230).Sum(), many.Size); // 26565
        Assert.Equal(many.Size, root.Size);
        var sizes = files.Select(f => f.Size).OrderBy(s => s).ToList();
        Assert.Equal(31, sizes[0]);  // 200 largest: 31..230
        Assert.Equal(230, sizes[^1]);
    }

    [Fact]
    public async Task ParallelScan_HonorsCancellation()
    {
        for (var i = 0; i < 20; i++)
            WriteFile(Path.Combine("d" + i, "f.bin"), 10);

        var scanner = new DiskScanner();
        var root = scanner.CreateRoot(_root);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => scanner.ScanAsync(root, cts.Token));
    }

    [Fact]
    public void MftPathGate_OnlyAcceptsDriveRoots()
    {
        Assert.True(MftDiskScanner.IsDriveRootPath(@"C:\", out var normalized));
        Assert.Equal(@"C:\", normalized);
        Assert.True(MftDiskScanner.IsDriveRootPath("C:/", out normalized));
        Assert.Equal(@"C:\", normalized);
        Assert.False(MftDiskScanner.IsDriveRootPath(@"C:\Windows", out _));
        Assert.False(MftDiskScanner.IsDriveRootPath(_root, out _));
        Assert.False(MftDiskScanner.IsDriveRootPath("", out _));
    }

    [Fact]
    public async Task MftScan_NonLocalPathReturnsReasonInsteadOfThrowing()
    {
        // UNC path: rejected before any elevation/volume access, so this is safe in any environment.
        var (result, reason) = await MftDiskScanner.TryScanAsync(@"\\server\share\x", null, CancellationToken.None);
        Assert.Null(result);
        Assert.NotNull(reason);
        Assert.Contains("本地磁盘", reason);
    }

    [Fact]
    public void MftEngine_ResolvesSubdirectoriesAndPreferencePolicy()
    {
        Assert.True(MftDiskScanner.TryResolveLocalPath(@"C:\", out var volume, out var normalized, out var relative));
        Assert.Equal(@"C:\", volume);
        Assert.Equal(@"C:\", normalized);
        Assert.Null(relative);

        Assert.True(MftDiskScanner.TryResolveLocalPath(@"C:\Users\Alice", out volume, out normalized, out relative));
        Assert.Equal(@"C:\", volume);
        Assert.Equal(@"C:\Users\Alice", normalized);
        Assert.Equal(@"Users\Alice", relative);

        Assert.True(MftDiskScanner.TryResolveLocalPath("C:/Users/Alice/", out volume, out normalized, out relative));
        Assert.Equal(@"C:\Users\Alice", normalized);
        Assert.Equal(@"Users\Alice", relative);

        Assert.False(MftDiskScanner.TryResolveLocalPath(@"\\server\share\x", out _, out _, out _));
        Assert.False(MftDiskScanner.TryResolveLocalPath("", out _, out _, out _));

        // Auto: drive root only (reading the whole MFT is slower for most subdirectories).
        Assert.True(MftDiskScanner.ShouldUseMft(@"C:\", MftScanPreference.Auto, isElevated: true, out var rootRel));
        Assert.Null(rootRel);
        Assert.False(MftDiskScanner.ShouldUseMft(@"C:\Windows", MftScanPreference.Auto, isElevated: true, out _));

        // Force: any local directory; the subtree is extracted from the volume MFT.
        Assert.True(MftDiskScanner.ShouldUseMft(@"C:\Windows", MftScanPreference.Force, isElevated: true, out var subRel));
        Assert.Equal(@"Windows", subRel);
        Assert.True(MftDiskScanner.ShouldUseMft(@"C:\", MftScanPreference.Force, isElevated: true, out _));

        // Never when disabled or not elevated.
        Assert.False(MftDiskScanner.ShouldUseMft(@"C:\", MftScanPreference.Disabled, isElevated: true, out _));
        Assert.False(MftDiskScanner.ShouldUseMft(@"C:\", MftScanPreference.Auto, isElevated: false, out _));
        Assert.False(MftDiskScanner.ShouldUseMft(@"C:\", MftScanPreference.Force, isElevated: false, out _));
    }

    [Fact]
    public async Task CliScan_EngineDirectory_IsHonored_AndInvalidEngineRejected()
    {
        WriteFile("x.bin", 10);
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var code = await CliCommands.RunAsync(new[] { "--scan", _root, "--json", "--engine", "directory" }, stdout, stderr);
        Assert.Equal(0, code);
        Assert.Contains("\"engine\": \"directory\"", stdout.ToString());

        var badOut = new StringWriter();
        var badErr = new StringWriter();
        var badCode = await CliCommands.RunAsync(new[] { "--scan", _root, "--engine", "bogus" }, badOut, badErr);
        Assert.Equal(1, badCode);
        Assert.Contains("--engine", badErr.ToString());

        // Trailing/unknown tokens must not be silently ignored (a typo like --engin would
        // otherwise run with the default engine and look successful).
        var junkOut = new StringWriter();
        var junkErr = new StringWriter();
        var junkCode = await CliCommands.RunAsync(new[] { "--scan", _root, "--json", "--engin", "mft" }, junkOut, junkErr);
        Assert.Equal(1, junkCode);
        Assert.Contains("未知参数", junkErr.ToString());

        // Engine names are case-insensitive like the other CLI switches.
        var upperOut = new StringWriter();
        var upperErr = new StringWriter();
        var upperCode = await CliCommands.RunAsync(new[] { "--scan", _root, "--json", "--engine", "DIRECTORY" }, upperOut, upperErr);
        Assert.Equal(0, upperCode);
        Assert.Contains("\"engine\": \"directory\"", upperOut.ToString());
    }
}
