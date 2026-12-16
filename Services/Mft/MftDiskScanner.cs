using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Models;
using Microsoft.Win32.SafeHandles;

namespace DiskAnalyzer.Services.Mft;

public enum MftPhase
{
    Opening,
    ReadingMft,
    BuildingTree,
}

/// <summary>Progress of an MFT fast scan (record counts for the read phase).</summary>
public readonly record struct MftProgress(MftPhase Phase, int RecordsProcessed, int RecordsTotal);

/// <summary>How callers want the MFT fast path to be considered.</summary>
public enum MftScanPreference
{
    /// <summary>Use MFT for drive roots only; subdirectories use the parallel directory scanner.</summary>
    Auto,
    /// <summary>Force MFT for any local directory on the volume (subtree is extracted from the MFT).</summary>
    Force,
    /// <summary>Never use MFT (parallel directory enumeration).</summary>
    Disabled,
}

/// <summary>Result of a fast MFT scan (same semantic model as the directory scanner).</summary>
public sealed record MftScanResult(FileSystemNode Root, long TotalBytes, int FileCount, int DirectoryCount);

/// <summary>
/// NTFS fast scanner: reads the Master File Table (<c>$MFT</c>) directly from the
/// raw volume and reconstructs the directory tree from MFT records. This turns a
/// full-drive scan from minutes of metadata syscalls into a few seconds of
/// sequential I/O + parsing (WizTree-style approach).
/// <para>
/// Requirements: Windows + NTFS + an elevated process (volume handles are not
/// readable by standard users). Callers must fall back to <see cref="DiskScanner"/>
/// whenever <see cref="TryScanAsync"/> returns no result.
/// </para>
/// <para>Why not USN? <c>FSCTL_ENUM_USN_DATA</c> records carry no file sizes, so
/// volume occupancy could not be computed without a stat syscall per file.</para>
/// </summary>
public static class MftDiskScanner
{
    private const int TargetReadBytes = 4 * 1024 * 1024;
    private const int ProgressInterval = 25_000;
    private const long SystemRecordLimit = 24; // records 0..23 are NTFS metadata

    /// <summary>Set DISKANALYZER_DISABLE_MFT=1 to force the directory-scan fallback (benchmarks / troubleshooting).</summary>
    public static bool IsDisabledByEnvironment
        => string.Equals(Environment.GetEnvironmentVariable("DISKANALYZER_DISABLE_MFT"), "1", StringComparison.Ordinal);

    /// <summary>True when this process could attempt an MFT read (Windows + elevated, not disabled).</summary>
    public static bool CanAttempt
        => !IsDisabledByEnvironment && OperatingSystem.IsWindows() && ElevationService.IsRunningAsAdministrator();

    private static bool DebugEnabled
        => string.Equals(Environment.GetEnvironmentVariable("DISKANALYZER_MFT_DEBUG"), "1", StringComparison.Ordinal);

    /// <summary>Verbose per-record probes for root system files (slow; diagnosis only).</summary>
    private static bool ProbeEnabled
        => string.Equals(Environment.GetEnvironmentVariable("DISKANALYZER_MFT_PROBE"), "1", StringComparison.Ordinal);

    private static void DebugLog(string message)
    {
        if (DebugEnabled) Console.Error.WriteLine("[mft] " + message);
    }

    /// <summary>
    /// Decides whether the MFT fast path should be attempted for <paramref name="path"/>.
    /// <para>
    /// Auto = drive root only: the MFT reader always consumes the whole volume's
    /// table, so for most subdirectories the parallel directory scanner (which only
    /// touches that subtree) is faster. Force = any local directory: the tree is
    /// extracted from the MFT for that subdirectory path; useful for huge subtrees
    /// (e.g. C:\Users) when the user explicitly wants it.
    /// </para>
    /// </summary>
    public static bool ShouldUseMft(string path, MftScanPreference preference, bool isElevated, out string? relativePath)
    {
        relativePath = null;
        if (preference == MftScanPreference.Disabled || !isElevated || !OperatingSystem.IsWindows()) return false;
        if (!TryResolveLocalPath(path, out _, out _, out relativePath)) return false;
        return preference == MftScanPreference.Force || relativePath is null;
    }

    /// <summary>
    /// Resolves a local drive-letter path (drive root or a subdirectory) to its
    /// volume root, normalized full path and path relative to the volume root.
    /// Returns false for UNC / device / drive-relative paths.
    /// </summary>
    public static bool TryResolveLocalPath(string path, out string volumeRoot, out string normalizedPath, out string? relativePath)
    {
        volumeRoot = "";
        normalizedPath = "";
        relativePath = null;
        try
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            var full = Path.GetFullPath(path);
            var root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root) || root.Length < 3 || root[1] != ':' || !char.IsLetter(root[0]))
                return false;
            volumeRoot = root.EndsWith('\\') ? root : root + "\\";
            var trimmedRoot = Path.TrimEndingDirectorySeparator(volumeRoot);
            var trimmedFull = Path.TrimEndingDirectorySeparator(full);
            if (string.Equals(trimmedFull, trimmedRoot, StringComparison.OrdinalIgnoreCase))
            {
                normalizedPath = volumeRoot;
                return true;
            }
            if (!trimmedFull.StartsWith(volumeRoot, StringComparison.OrdinalIgnoreCase)) return false;
            relativePath = trimmedFull.Substring(volumeRoot.Length).Trim('\\');
            if (relativePath.Length == 0)
            {
                relativePath = null;
                normalizedPath = volumeRoot;
                return true;
            }
            normalizedPath = volumeRoot + relativePath;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when <paramref name="path"/> is a drive root like <c>C:\</c>.</summary>
    public static bool IsDriveRootPath(string path, out string normalizedRoot)
    {
        if (TryResolveLocalPath(path, out _, out var normalized, out var relative) && relative is null)
        {
            normalizedRoot = normalized;
            return true;
        }
        normalizedRoot = "";
        return false;
    }

    /// <summary>
    /// Attempts a fast MFT scan. Returns (null, reason) when the fast path is not
    /// applicable/failed so the caller can transparently fall back to the
    /// directory scanner.
    /// </summary>
    public static async Task<(MftScanResult? Result, string? Reason)> TryScanAsync(
        string path, IProgress<MftProgress>? progress, CancellationToken token,
        Comparison<FileSystemNode>? displayOrder = null)
    {
        if (!OperatingSystem.IsWindows()) return (null, Loc.T("仅 Windows 支持 MFT 快速扫描"));
        if (!TryResolveLocalPath(path, out var volumeRoot, out var normalizedPath, out var relativePath))
            return (null, Loc.T("仅支持本地磁盘（盘符）下的目录"));
        if (!ElevationService.IsRunningAsAdministrator()) return (null, Loc.T("MFT 快速扫描需要管理员权限"));

        return await Task.Run<(MftScanResult? Result, string? Reason)>(() =>
        {
            try
            {
                return (ScanCore(volumeRoot, normalizedPath, relativePath, progress, token, displayOrder), null);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (UnauthorizedAccessException ex)
            {
                return (null, Loc.F("MFT 需要管理员权限：{0}", ex.Message));
            }
            catch (Exception ex)
            {
                return (null, ex.Message);
            }
        }, token).ConfigureAwait(false);
    }

    private static MftScanResult ScanCore(string volumeRoot, string rootPath, string? relativePath, IProgress<MftProgress>? progress, CancellationToken token, Comparison<FileSystemNode>? displayOrder)
    {
        var swTotal = Stopwatch.StartNew();
        progress?.Report(new MftProgress(MftPhase.Opening, 0, 0));

        var volume = @"\\.\" + volumeRoot.Substring(0, 2);
        using var handle = MftNative.CreateFileW(
            volume,
            MftNative.GenericRead,
            MftNative.FileShareReadWriteDelete,
            IntPtr.Zero,
            MftNative.OpenExisting,
            MftNative.FileFlagOverlapped | MftNative.FileFlagSequentialScan,
            IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var err = Marshal.GetLastWin32Error();
            if (err == 5) throw new UnauthorizedAccessException(Loc.T("无法打开卷句柄（Win32 错误 5：拒绝访问）"));
            throw new IOException(Loc.F("无法打开卷句柄（Win32 错误 {0}）", err));
        }

        var volumeDataSize = (uint)Marshal.SizeOf<MftNative.NtfsVolumeData>();
        if (!MftNative.DeviceIoControl(handle, MftNative.FsctlGetNtfsVolumeData, IntPtr.Zero, 0,
                out var vd, volumeDataSize, out _, IntPtr.Zero))
        {
            var err = Marshal.GetLastWin32Error();
            throw new IOException(Loc.F("无法读取 NTFS 卷信息（Win32 错误 {0}，该卷可能不是 NTFS）", err));
        }

        var recordSize = (int)vd.BytesPerFileRecordSegment;
        var cluster = vd.BytesPerCluster;
        var sectorSize = (int)Math.Max(512u, vd.BytesPerSector);
        if (recordSize is not (1024 or 4096) || cluster < 512 || vd.MftStartLcn <= 0)
            throw new IOException(Loc.F("不支持的 NTFS 卷参数（record={0}, cluster={1}, mftLcn={2}）", recordSize, cluster, vd.MftStartLcn));

        token.ThrowIfCancellationRequested();

        // ---- Record 0 is $MFT itself; its $DATA runlist tells us where the MFT lives.
        var record0 = new byte[recordSize];
        ReadVolumeAligned(handle, record0, vd.MftStartLcn * cluster, sectorSize);
        if (!MftRecordParser.TryGetDataRuns(record0, out var runs, out var mftDataSize))
            throw new IOException(Loc.T("无法解析 $MFT 的 $DATA 数据流（记录格式异常）"));

        var totalBytes = mftDataSize;
        if (vd.MftValidDataLength > 0 && vd.MftValidDataLength < totalBytes) totalBytes = vd.MftValidDataLength;
        var totalRecords = totalBytes / recordSize;
        if (totalRecords <= 0) throw new IOException(Loc.T("MFT 数据流为空"));
        long runCapacityBytes = 0;
        foreach (var r in runs) runCapacityBytes += r.ClusterCount * cluster;
        // 若 runlist 覆盖的容量小于 $MFT 的逻辑长度，说明记录 0 的 runlist 被截断/损坏：
        // 继续读取会得到一棵“成功但缺少尾部记录”的树（丢掉所有孤儿文件），因此直接失败
        // 让调用方回退到目录枚举，而不是悄悄返回不完整结果。
        if (runCapacityBytes < totalBytes)
            throw new IOException(Loc.F("MFT 数据流不完整：runlist 仅覆盖 {0:N0} 字节，数据流长度为 {1:N0} 字节", runCapacityBytes, totalBytes));
        var swRead = Stopwatch.StartNew();

        var records = new List<MftRecordInfo>((int)Math.Min(totalRecords, 2_000_000));
        var pendingAttrLists = new List<PendingAttrList>();
        var chunkRecords = Math.Max(1, TargetReadBytes / recordSize);
        var buffer = new byte[chunkRecords * recordSize];
        var carry = new byte[recordSize];
        var carryLength = 0;
        long recordNumber = 0;
        long nextProgress = ProgressInterval;
        var streamBytesRemaining = totalRecords * recordSize;
        var totalReport = (int)Math.Min(totalRecords, int.MaxValue);
        progress?.Report(new MftProgress(MftPhase.ReadingMft, 0, totalReport));

        foreach (var run in runs)
        {
            token.ThrowIfCancellationRequested();
            if (streamBytesRemaining <= 0) break;

            var runBytes = run.ClusterCount * cluster;
            var take = Math.Min(runBytes, streamBytesRemaining);
            streamBytesRemaining -= take;

            if (run.IsSparse)
            {
                // $MFT 不应包含稀疏区段；遇到即视为异常，回退目录枚举而不是假装读到零记录。
                throw new IOException(Loc.T("MFT 数据流包含稀疏区段，无法安全读取"));
            }

            var volumeOffset = run.StartLcn * cluster;
            var remaining = take;
            while (remaining > 0)
            {
                token.ThrowIfCancellationRequested();
                if (carryLength > 0) Buffer.BlockCopy(carry, 0, buffer, 0, carryLength);
                var want = (int)Math.Min(buffer.Length - carryLength, remaining);
                ReadVolumeAligned(handle, buffer.AsSpan(carryLength, want), volumeOffset, sectorSize);
                volumeOffset += want;
                remaining -= want;

                var available = carryLength + want;
                var count = (int)Math.Min(available / recordSize, totalRecords - recordNumber);
                if (count > 0)
                {
                    ParseRecordsParallel(buffer, recordNumber, count, recordSize, records, pendingAttrLists, token);
                    recordNumber += count;
                }
                var consumed = count * recordSize;
                carryLength = available - consumed;
                if (carryLength > 0) Buffer.BlockCopy(buffer, consumed, carry, 0, carryLength);
                while (recordNumber >= nextProgress)
                {
                    progress?.Report(new MftProgress(MftPhase.ReadingMft,
                        (int)Math.Min(recordNumber, int.MaxValue), totalReport));
                    nextProgress += ProgressInterval;
                }
                if (recordNumber >= totalRecords) break;
            }
        }

        if (recordNumber < totalRecords)
            throw new IOException(Loc.F("MFT 读取不完整：仅读取 {0:N0} / {1:N0} 条记录", recordNumber, totalRecords));
        token.ThrowIfCancellationRequested();
        swRead.Stop();
        var attrListPatched = 0;
        if (pendingAttrLists.Count > 0)
            attrListPatched = ResolveAttributeListFiles(handle, runs, cluster, recordSize, sectorSize, records, pendingAttrLists, token);
        DebugLog($"volume: recordSize={recordSize} sectorSize={sectorSize} cluster={cluster} mftStartLcn={vd.MftStartLcn} dataSize={mftDataSize} validLen={vd.MftValidDataLength} reportedTotal={totalBytes}");
        DebugLog($"runs={runs.Count} runCapacityBytes={runCapacityBytes} totalRecords={totalRecords} recordsScanned={recordNumber} parsedInUse={records.Count} attrListFiles={pendingAttrLists.Count} attrListPatched={attrListPatched} readMs={swRead.ElapsedMilliseconds}");
        progress?.Report(new MftProgress(MftPhase.BuildingTree, totalReport, totalReport));

        var rootLastModified = default(DateTime);
        try { rootLastModified = Directory.GetLastWriteTime(rootPath); } catch { }

        var swBuild = Stopwatch.StartNew();
        if (!MftTreeBuilder.TryBuild(records, rootPath, rootLastModified, relativePath, out var built, displayOrder) || built is null)
            throw new IOException(Loc.T("在 MFT 中找不到目标目录（可能是重解析点或受保护目录）"));
        swBuild.Stop();
        DebugLog($"build: totalBytes={built.TotalBytes} files={built.FileCount} dirs={built.DirectoryCount} rootChildren={built.Root.Children.Count} rootDirectFiles={built.Root.FileCount} buildMs={swBuild.ElapsedMilliseconds} totalMs={swTotal.ElapsedMilliseconds}");
        if (DebugEnabled)
        {
        foreach (var c in built.Root.Children)
                Console.Error.WriteLine($"[mft] root child: {c.Name} dir={c.IsDirectory} size={c.Size}");
            var statPath = Environment.GetEnvironmentVariable("DISKANALYZER_MFT_STAT");
            if (!string.IsNullOrEmpty(statPath))
            {
                var node = built.Root;
                foreach (var part in statPath.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries))
                {
                    node = node.Children.FirstOrDefault(c => string.Equals(c.Name, part, StringComparison.OrdinalIgnoreCase))!;
                    if (node is null) break;
                }
                if (node is null)
                    Console.Error.WriteLine($"[mft] stat '{statPath}': NOT FOUND");
                else
                    Console.Error.WriteLine($"[mft] stat '{statPath}': size={node.Size} files={node.FileCount} dirs={node.DirectoryCount} children={node.Children.Count}");
            }
        }
        return new MftScanResult(built.Root, built.TotalBytes, built.FileCount, built.DirectoryCount);
    }

    private static void ParseRecord(Span<byte> record, long recordNumber, List<MftRecordInfo> records, List<PendingAttrList> pendingAttrLists)
    {
        // NTFS metadata records ($MFT, $Bitmap, $Extend, ...) are not part of the
        // user-visible namespace; skip them like a directory listing would.
        if (recordNumber < SystemRecordLimit) return;
        if (record.Length < 48) return;
        if (record[0] != (byte)'F' || record[1] != (byte)'I' || record[2] != (byte)'L' || record[3] != (byte)'E') return;

        var probeCopy = ProbeEnabled ? record.ToArray() : null;
        var parsed = MftRecordParser.TryParseInUseRecord(record, (uint)recordNumber, out var info, out var attrList);
        if (ProbeEnabled)
        {
            // Diagnostic probe: log what happens to well-known root files.
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(0x16, 2));
            var baseRef = BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(0x20, 8));
            foreach (var probe in ProbeNames)
            {
                if (ContainsUtf16(record, probe))
                {
                    Console.Error.WriteLine($"[mft] probe record={recordNumber} contains='{probe}' flags=0x{flags:X4} baseRef={baseRef} parsed={parsed} name={(parsed ? info.Name : "-")} parent={(parsed ? info.ParentRecord : 0)} size={(parsed ? info.Size : 0)}");
                    Console.Error.WriteLine($"[mft]   attrs: {DescribeAttributes(probeCopy!)}");
                }
            }
        }
        if (!parsed) return;
        if (ProbeEnabled && attrList.Present && info.Name is "pagefile.sys" or "hiberfil.sys" or "swapfile.sys")
            Console.Error.WriteLine($"[mft] parse '{info.Name}': attrList present={attrList.Present} res={attrList.IsResident} runs={attrList.Runs?.Count} size={attrList.DataSize}");
        records.Add(info);
        if (attrList.Present && !info.IsDirectory)
            pendingAttrLists.Add(new PendingAttrList(records.Count - 1, attrList));
    }

    /// <summary>
    /// Parses a buffer of whole MFT records using parallel workers. Each worker
    /// produces local lists; results are merged in record order so the pending
    /// attribute-list indices stay valid.
    /// </summary>
    private static void ParseRecordsParallel(
        byte[] buffer, long baseRecordNumber, int count, int recordSize,
        List<MftRecordInfo> records, List<PendingAttrList> pending, CancellationToken token)
    {
        var workers = Math.Clamp(Environment.ProcessorCount, 4, 8);
        if (count < 256 || workers <= 1)
        {
            for (var i = 0; i < count; i++)
                ParseRecord(buffer.AsSpan(i * recordSize, recordSize), baseRecordNumber + i, records, pending);
            return;
        }

        var partitions = Math.Min(workers, Math.Max(1, count / 128));
        var recordResults = new List<MftRecordInfo>[partitions];
        var pendingResults = new List<PendingAttrList>[partitions];
        var options = new ParallelOptions { MaxDegreeOfParallelism = workers, CancellationToken = token };
        Parallel.For(0, partitions, options, p =>
        {
            var start = (int)((long)count * p / partitions);
            var end = (int)((long)count * (p + 1) / partitions);
            var localRecords = new List<MftRecordInfo>(end - start);
            var localPending = new List<PendingAttrList>();
            for (var i = start; i < end; i++)
                ParseRecord(buffer.AsSpan(i * recordSize, recordSize), baseRecordNumber + i, localRecords, localPending);
            recordResults[p] = localRecords;
            pendingResults[p] = localPending;
        });

        for (var p = 0; p < partitions; p++)
        {
            var local = recordResults[p];
            if (local is not { Count: > 0 }) continue;
            var baseIndex = records.Count;
            records.AddRange(local);
            var localPending = pendingResults[p];
            if (localPending is not { Count: > 0 }) continue;
            foreach (var item in localPending)
                pending.Add(new PendingAttrList(baseIndex + item.RecordIndex, item.Info));
        }
    }

    private sealed record PendingAttrList(int RecordIndex, MftAttrListInfo Info);

    /// <summary>
    /// Resolves files whose unnamed $DATA attribute lives in extension records listed
    /// by $ATTRIBUTE_LIST (e.g. pagefile.sys / hiberfil.sys / swapfile.sys and other
    /// heavily-attributed files). Without this their size would be parsed as 0.
    /// </summary>
    private static int ResolveAttributeListFiles(
        SafeFileHandle handle, List<MftDataRun> mftRuns, long cluster, int recordSize, int sectorSize,
        List<MftRecordInfo> records, List<PendingAttrList> pending, CancellationToken token)
    {
        var patched = 0;
        // These are scattered random reads (attribute list + extension record per
        // file); running them in parallel over the overlapped volume handle cuts the
        // resolution phase from ~10s to ~1-2s on SSD.
        var options = new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount, 4, 8), CancellationToken = token };
        Parallel.For(0, pending.Count, options, () => new byte[recordSize], (i, _, extBuffer) =>
        {
            var item = pending[i];
            try
            {
                var probeName = ProbeEnabled ? records[item.RecordIndex].Name : null;
                var probing = probeName is "pagefile.sys" or "hiberfil.sys" or "swapfile.sys";
                if (probing)
                    Console.Error.WriteLine($"[mft] resolve start '{probeName}': resident={item.Info.IsResident} runs={item.Info.Runs?.Count ?? -1} listSize={item.Info.DataSize}");
                byte[]? listData = item.Info.ResidentData;
                if (listData is null)
                {
                    if (item.Info.Runs is null || item.Info.DataSize <= 0 || item.Info.DataSize > 1_000_000) return extBuffer;
                    listData = new byte[item.Info.DataSize];
                    if (!TryReadVolumeBytes(handle, item.Info.Runs, cluster, sectorSize, listData))
                    {
                        if (probing) Console.Error.WriteLine($"[mft] resolve '{probeName}': reading attribute list failed");
                        return extBuffer;
                    }
                }
                if (probing)
                    Console.Error.WriteLine($"[mft] resolve '{probeName}': resident={item.Info.IsResident} runs={item.Info.Runs?.Count ?? 0} listSize={listData.Length} firstBytes={Convert.ToHexString(listData.AsSpan(0, Math.Min(26, listData.Length)))}");

                long size = -1;
                var p = 0;
                while (p + 26 <= listData.Length)
                {
                    var entryType = BinaryPrimitives.ReadUInt32LittleEndian(listData.AsSpan(p, 4));
                    var entryLength = BinaryPrimitives.ReadUInt16LittleEndian(listData.AsSpan(p + 4, 2));
                    var entryNameLength = listData[p + 6];
                    var startVcn = BinaryPrimitives.ReadInt64LittleEndian(listData.AsSpan(p + 8, 8));
                    if (entryType == 0x80 && startVcn == 0 && entryNameLength == 0)
                    {
                        var baseRef = BinaryPrimitives.ReadUInt64LittleEndian(listData.AsSpan(p + 16, 8));
                        var extRecord = (uint)(baseRef & 0x0000FFFFFFFFFFFFUL);
                        // The VCN-0 data attribute (carrying the real size) may sit in the base
                        // record or an extension record; reading the referenced record handles both.
                        Array.Clear(extBuffer);
                        var extCopy = probing ? new byte[recordSize] : null;
                        var readOk = TryReadMftRecord(handle, mftRuns, cluster, recordSize, sectorSize, extRecord, extBuffer);
                        if (readOk && extCopy is not null) Array.Copy(extBuffer, extCopy, recordSize);
                        var extSize = 0L;
                        var sizeOk = readOk && MftRecordParser.TryReadUnnamedDataSize(extBuffer, out extSize);
                        if (sizeOk && extSize > 0) size = extSize;
                        if (probing)
                            Console.Error.WriteLine($"[mft]   ext rec={extRecord} readOk={readOk} sizeOk={sizeOk} size={extSize} attrs={(extCopy is null ? "-" : DescribeAttributes(extCopy))}");
                        break;
                    }
                    if (entryLength < 26) break;
                    p += entryLength;
                }

                if (size > 0)
                {
                    records[item.RecordIndex] = records[item.RecordIndex] with { Size = size };
                    Interlocked.Increment(ref patched);
                }
            }
            catch (Exception ex)
            {
                // Never abort the whole scan for one odd file; log when diagnosing.
                if (DebugEnabled) Console.Error.WriteLine($"[mft] resolve exception: {ex.GetType().Name}: {ex.Message}");
            }
            return extBuffer;
        }, _ => { });
        return patched;
    }

    private static bool TryReadMftRecord(SafeFileHandle handle, List<MftDataRun> runs, long cluster, int recordSize, int sectorSize, uint recordNumber, byte[] buffer)
    {
        return TryReadVolumeBytesAt(handle, runs, cluster, sectorSize, (long)recordNumber * recordSize, buffer.AsSpan(0, recordSize));
    }

    private static bool TryReadVolumeBytes(SafeFileHandle handle, List<MftDataRun> runs, long cluster, int sectorSize, byte[] buffer)
        => TryReadVolumeBytesAt(handle, runs, cluster, sectorSize, 0, buffer);

    private static bool TryReadVolumeBytesAt(SafeFileHandle handle, List<MftDataRun> runs, long cluster, int sectorSize, long streamOffset, Span<byte> buffer)
    {
        var read = 0;
        var pos = streamOffset;
        foreach (var run in runs)
        {
            var runBytes = run.ClusterCount * cluster;
            if (pos >= runBytes)
            {
                pos -= runBytes;
                continue;
            }
            if (run.IsSparse) return false;
            var inRun = pos;
            pos = 0;
            while (read < buffer.Length && inRun < runBytes)
            {
                var chunk = (int)Math.Min(buffer.Length - read, runBytes - inRun);
                ReadVolumeAligned(handle, buffer.Slice(read, chunk), run.StartLcn * cluster + inRun, sectorSize);
                read += chunk;
                inRun += chunk;
            }
            if (read >= buffer.Length) return true;
        }
        return false;
    }

    private static readonly string[] ProbeNames = { "pagefile.sys", "hiberfil.sys", "swapfile.sys" };

    private static string DescribeAttributes(byte[] record)
    {
        var sb = new System.Text.StringBuilder();
        if (!MftRecordParser.TryFixupRecord(record)) return "fixup-failed";
        int off = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(0x14, 2));
        var guard = 0;
        while (off + 4 <= record.Length && guard++ < 40)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(off, 4));
            if (type == 0xFFFFFFFF) break;
            var len = (int)BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(off + 4, 4));
            if (len < 16 || off + len > record.Length) { sb.Append("bad-attr "); break; }
            var nonRes = record[off + 8];
            var nameLen = record[off + 9];
            var flags = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(off + 12, 2));
            if (nonRes == 0)
            {
                var vlen = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(off + 16, 4));
                var voff = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(off + 20, 2));
                sb.Append($"0x{type:X} res nlen={nameLen} flags=0x{flags:X} vlen={vlen}; ");
                if (type == 0x20 && voff + 26 <= len)
                {
                    // Attribute list entries: type(4) len(2) nameLen(1) nameOff(1) startVcn(8) baseRef(8) attrId(2)
                    var p = off + voff;
                    var end = off + voff + (int)vlen;
                    var n = 0;
                    while (p + 26 <= end && n++ < 20)
                    {
                        var et = BinaryPrimitives.ReadUInt32LittleEndian(record.AsSpan(p, 4));
                        var el = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(p + 4, 2));
                        var esv = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(p + 8, 8));
                        var ebr = BinaryPrimitives.ReadUInt64LittleEndian(record.AsSpan(p + 16, 8));
                        sb.Append($"[al:0x{et:X} vcn={esv} rec={ebr & 0xFFFFFFFFFFFFUL}]; ");
                        if (el < 26) break;
                        p += el;
                    }
                }
            }
            else
            {
                var alloc = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(off + 40, 8));
                var dsize = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(off + 48, 8));
                var vcn0 = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(off + 16, 8));
                var vcnN = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(off + 24, 8));
                sb.Append($"0x{type:X} NONRES nlen={nameLen} flags=0x{flags:X} vcn={vcn0}..{vcnN} alloc={alloc} size={dsize}; ");
                if (type == 0x20)
                {
                    var runOff = BinaryPrimitives.ReadUInt16LittleEndian(record.AsSpan(off + 32, 2));
                    if (runOff < len)
                        sb.Append($"runlist={Convert.ToHexString(record.AsSpan(off + runOff, Math.Min(24, len - runOff)))}; ");
                }
            }
            off += len;
        }
        return sb.ToString();
    }

    private static bool ContainsUtf16(ReadOnlySpan<byte> haystack, string needle)
    {
        var n = System.Text.Encoding.Unicode.GetBytes(needle);
        for (var i = 0; i + n.Length <= haystack.Length; i += 2)
        {
            if (haystack.Slice(i, n.Length).SequenceEqual(n)) return true;
        }
        return false;
    }

    private static void ReadExact(SafeFileHandle handle, Span<byte> buffer, long offset)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = RandomAccess.Read(handle, buffer.Slice(read), offset + read);
            if (n <= 0) throw new IOException(Loc.T("读取卷数据时遇到意外结尾"));
            read += n;
        }
    }

    /// <summary>
    /// Raw volume reads must be aligned to the volume's sector size (both offset
    /// and length), otherwise ReadFile fails with ERROR_INVALID_PARAMETER (87).
    /// Unaligned requests are padded to sector boundaries and sliced back.
    /// </summary>
    private static void ReadVolumeAligned(SafeFileHandle handle, Span<byte> buffer, long offset, int sectorSize)
    {
        if (buffer.Length == 0) return;
        if (sectorSize <= 0) sectorSize = 512;
        if (offset % sectorSize == 0 && buffer.Length % sectorSize == 0)
        {
            ReadExact(handle, buffer, offset);
            return;
        }
        var alignedOffset = offset / sectorSize * sectorSize;
        var lead = (int)(offset - alignedOffset);
        var alignedLength = (lead + buffer.Length + sectorSize - 1) / sectorSize * sectorSize;
        var temp = new byte[alignedLength];
        ReadExact(handle, temp, alignedOffset);
        temp.AsSpan(lead, buffer.Length).CopyTo(buffer);
    }
}
