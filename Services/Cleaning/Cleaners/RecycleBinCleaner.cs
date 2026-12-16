using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning.Rules;

namespace DiskAnalyzer.Services.Cleaning.Cleaners;

/// <summary>
/// Empties the Recycle Bin on all drives via SHEmptyRecycleBin. Caution tier
/// because the contents are user-deleted files they may still want back.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class RecycleBinCleaner : ICleaner
{
    public string Name => Loc.T("回收站");
    public string Description => Loc.T("清空所有驱动器的回收站。永久删除，不可恢复。");
    public RiskLevel Risk => RiskLevel.Caution;
    public bool RequiresElevation => false;

    public ImpactInfo? Impact => new ImpactInfo
    {
        After = Loc.T("清空所有驱动器的回收站，释放回收站占用的磁盘空间。"),
        Warnings = new List<string> { Loc.T("回收站中的文件将被永久删除，不可恢复，请确认不再需要。") },
        Irreversible = true,
        AffectsRunningApps = false,
    };

    private const uint SHERB_NOCONFIRMATION = 0x0001;
    private const uint SHERB_NOPROGRESSUI = 0x0002;
    private const uint SHERB_NOSOUND = 0x0004;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SHEmptyRecycleBin(IntPtr hwnd, string? pszRootPath, uint dwFlags);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern uint SHQueryRecycleBin(string? pszRootPath, out SHQUERYRBINFO pqi);

    [StructLayout(LayoutKind.Sequential)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    private readonly List<(string Drive, long Size, int Items)> _perDrive = new();
    private long _reclaimableSize;
    public long ReclaimableSize => _reclaimableSize;

    public IReadOnlyList<CleanItem> Items => System.Array.Empty<CleanItem>();

    public Task<long> ScanAsync(CancellationToken token)
    {
        _perDrive.Clear();
        long total = 0;
        foreach (var drive in System.IO.DriveInfo.GetDrives())
        {
            token.ThrowIfCancellationRequested();
            if (!drive.IsReady) continue;
            try
            {
                var info = new SHQUERYRBINFO { cbSize = System.Runtime.InteropServices.Marshal.SizeOf<SHQUERYRBINFO>() };
                if (SHQueryRecycleBin(drive.Name, out info) == 0)
                {
                    var items = (int)Math.Min(info.i64NumItems, int.MaxValue);
                    _perDrive.Add((drive.Name, info.i64Size, items));
                    total += info.i64Size;
                }
            }
            catch { }
        }
        _reclaimableSize = total;
        return Task.FromResult(total);
    }

    public Task<CleanResult> CleanAsync(IProgress<int>? progress, CancellationToken token)
    {
        var errors = new List<string>();
        var failedDrives = new List<string>();
        long freed = 0;
        int processed = 0, failed = 0;

        foreach (var (drive, size, items) in _perDrive)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (SHEmptyRecycleBin(IntPtr.Zero, drive,
                        SHERB_NOCONFIRMATION | SHERB_NOPROGRESSUI | SHERB_NOSOUND) == 0)
                {
                    freed += size;          // only count drives we actually emptied
                    processed += items;
                }
                else
                {
                    failed++;
                    failedDrives.Add(drive);
                    errors.Add(Loc.F("无法清空 {0} 的回收站", drive));
                }
            }
            catch (System.Exception ex)
            {
                failed++;
                failedDrives.Add(drive);
                errors.Add($"{drive}: {ex.Message}");
            }
        }
        progress?.Report(1);
        _perDrive.Clear();
        return Task.FromResult(new CleanResult(freed, processed, failed, errors, failedDrives));
    }
}
