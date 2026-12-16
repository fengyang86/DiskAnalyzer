using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;
using Microsoft.Win32;

namespace DiskAnalyzer.Services.Cleaning.Cleaners;

/// <summary>
/// Finds directories left behind after an app was uninstalled:
/// 1. Reads the Windows Uninstall registry keys to learn each installed app's
///    InstallLocation.
/// 2. Scans the standard Program Files / LocalAppData\Programs folders.
/// 3. Any directory there that is NOT an installed app's InstallLocation and
///    is either empty or contains only residual data is flagged as residue.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class UninstallResidueCleaner : ICleaner
{
    public string Name => "卸载残留目录";
    public string Description => "扫描 Program Files 和用户程序目录，找出已卸载软件遗留的空目录或残留文件夹。";
    public RiskLevel Risk => RiskLevel.Dangerous;   // false positives possible
    public bool RequiresElevation => false;          // user-writable roots only

    public ImpactInfo? Impact => new ImpactInfo
    {
        After = "删除已卸载软件遗留的空目录或残留文件夹（小于 1MB）。",
        Warnings = new List<string>
        {
            "存在误判风险：请先浏览预览列表，确认没有仍在使用的程序目录。",
            "仅删除空目录或小于 1MB 的残留目录，正常安装的软件不受影响。",
        },
        Irreversible = false,
        AffectsRunningApps = false,
    };

    private readonly List<CleanItem> _items = new();
    public IReadOnlyList<CleanItem> Items => _items;
    private long _reclaimableSize;
    public long ReclaimableSize => _reclaimableSize;

    public Task<long> ScanAsync(CancellationToken token)
    {
        _items.Clear();
        var installed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        CollectInstallLocations(installed, token);

        long total = 0;
        foreach (var root in GetProgramRoots())
        {
            token.ThrowIfCancellationRequested();
            if (!Directory.Exists(root)) continue;
            DirectoryInfo[] children;
            try { children = new DirectoryInfo(root).GetDirectories(); }
            catch (UnauthorizedAccessException) { continue; }
            catch (IOException) { continue; }

            foreach (var sub in children)
            {
                token.ThrowIfCancellationRequested();
                // Skip if this is a known install location.
                if (installed.Contains(sub.FullName)) continue;

                // Flag only empty directories OR directories whose total size
                // is very small (< 1 MB) - likely residue, not a real install.
                var size = GetDirSizeCapped(sub, 1024 * 1024);
                if (size == 0 || (size > 0 && size < 1024 * 1024))
                {
                    _items.Add(new CleanItem
                    {
                        Path = sub.FullName,
                        Size = size,
                        IsDirectory = true,
                        Reason = size == 0 ? "空目录" : "残留数据 < 1MB"
                    });
                    total += size;
                }
            }
        }
        _reclaimableSize = total;
        return Task.FromResult(total);
    }

    public Task<CleanResult> CleanAsync(IProgress<int>? progress, CancellationToken token)
    {
        long freed = 0;
        int processed = 0, failed = 0;
        var errors = new List<string>();
        var failedPaths = new List<string>();
        var done = 0;

        foreach (var item in _items)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                // 仅尝试送入回收站（可撤销）；回收失败计为失败并保留，不做永久删除兜底。
                if (FileDeleter.TryDelete(item.Path, isDirectory: true, sendToRecycleBin: true))
                {
                    freed += item.Size;
                    processed++;
                }
                else
                {
                    failed++;
                    failedPaths.Add(item.Path);
                    errors.Add($"无法删除: {item.Path}");
                }
            }
            catch (Exception ex)
            {
                failed++;
                failedPaths.Add(item.Path);
                errors.Add($"{item.Path}: {ex.Message}");
            }
            progress?.Report(++done);
        }
        _items.Clear();
        return Task.FromResult(new CleanResult(freed, processed, failed, errors, failedPaths));
    }

    private static IEnumerable<string> GetProgramRoots()
    {
        // User-writable program locations only (no elevation needed).
        var local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(local))
        {
            var programs = Path.Combine(local, "Programs");
            if (Directory.Exists(programs)) yield return programs;
        }
        // Program Files - readable without elevation, deletion may need it
        // for some items, but the user can skip those.
        foreach (var pf in new[]
        {
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
        })
        {
            if (!string.IsNullOrEmpty(pf) && Directory.Exists(pf)) yield return pf;
        }
    }

    private static void CollectInstallLocations(HashSet<string> installed, CancellationToken token)
    {
        var keys = new[]
        {
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall",
        };
        var hives = new[] { RegistryHive.CurrentUser, RegistryHive.LocalMachine };

        foreach (var hive in hives)
        {
            foreach (var keyPath in keys)
            {
                token.ThrowIfCancellationRequested();
                using var baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Registry64);
                using var sub = baseKey.OpenSubKey(keyPath);
                if (sub is null) continue;
                foreach (var appKeyName in sub.GetSubKeyNames())
                {
                    token.ThrowIfCancellationRequested();
                    using var appKey = sub.OpenSubKey(appKeyName);
                    var loc = appKey?.GetValue("InstallLocation") as string;
                    if (!string.IsNullOrWhiteSpace(loc) && Directory.Exists(loc))
                        installed.Add(loc.TrimEnd('\\'));
                }
            }
        }
    }

    /// <summary>
    /// Size of a directory, but stops early once it reaches <paramref name="cap"/>
    /// (we only care whether it's under the threshold, not the exact total).
    /// </summary>
    private static long GetDirSizeCapped(DirectoryInfo d, long cap)
    {
        long size = 0;
        try
        {
            // 安全枚举：跳过不可访问目录与 junction/符号链接，避免单个受保护目录中断整次扫描。
            foreach (var f in SafeEnumeration.EnumerateFiles(d))
            {
                try { size += f.Length; } catch { }
                if (size >= cap) return size;   // short-circuit
            }
        }
        catch (UnauthorizedAccessException) { }
        catch (IOException) { }
        return size;
    }
}
