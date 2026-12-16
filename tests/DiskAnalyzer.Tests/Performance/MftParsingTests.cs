using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using DiskAnalyzer.Models;
using DiskAnalyzer.Services.Mft;
using Xunit;

namespace DiskAnalyzer.Tests.Performance;

/// <summary>
/// Offline tests for the NTFS MFT parser / data-run decoder / tree builder.
/// Records are synthesized in memory, so no raw-volume access or admin rights
/// are required; real-volume parsing is exercised separately by an elevated run.
/// </summary>
public class MftParsingTests
{
    // ------------------------------------------------------------ data runs
    [Fact]
    public void DataRuns_ParsesFragmentedSparseAndNegativeOffsets()
    {
        // run1: len 0x10 @ LCN 0x20
        // run2: len 0x05 @ +0x03 -> LCN 0x23
        // sparse: len 0x07 (no LCN)
        // run3: len 0x02 @ -16 (0xF0 signed byte) -> LCN 0x13
        var runlist = new byte[]
        {
            0x11, 0x10, 0x20,
            0x11, 0x05, 0x03,
            0x01, 0x07,
            0x11, 0x02, 0xF0,
            0x00,
        };
        var runs = MftDataRuns.Parse(runlist);

        Assert.Equal(4, runs.Count);
        Assert.Equal((0x20L, 0x10L, false), (runs[0].StartLcn, runs[0].ClusterCount, runs[0].IsSparse));
        Assert.Equal((0x23L, 0x05L, false), (runs[1].StartLcn, runs[1].ClusterCount, runs[1].IsSparse));
        Assert.True(runs[2].IsSparse);
        Assert.Equal(0x07L, runs[2].ClusterCount);
        Assert.Equal((0x13L, 0x02L, false), (runs[3].StartLcn, runs[3].ClusterCount, runs[3].IsSparse));
    }

    [Fact]
    public void DataRuns_HandlesMultiByteLengthsAndStopsOnZeroOrMalformed()
    {
        // header 0x22: length size 2, offset size 2 -> len 0x0100, offset 0x0002
        var runs = MftDataRuns.Parse(new byte[] { 0x22, 0x00, 0x01, 0x02, 0x00, 0x00 });
        Assert.Single(runs);
        Assert.Equal(256, runs[0].ClusterCount);
        Assert.Equal(2, runs[0].StartLcn);

        // Truncated run / zero length byte -> no runs, no exception.
        Assert.Empty(MftDataRuns.Parse(new byte[] { 0x11, 0x05 }));
        Assert.Empty(MftDataRuns.Parse(new byte[] { 0x00, 0x11, 0x05, 0x01 }));
        Assert.Empty(MftDataRuns.Parse(ReadOnlySpan<byte>.Empty));
    }

    // ------------------------------------------------------------ records
    [Fact]
    public void Record_ParsesResidentFile()
    {
        var modified = new DateTime(2025, 3, 4, 5, 6, 7, DateTimeKind.Local);
        var record = MftRecordFactory.Build(100, parent: 5, "report.log", dataSize: 123, isDirectory: false,
            modified: modified, resident: true);

        Assert.True(MftRecordParser.TryParseInUseRecord(record, 100, out var info));
        Assert.Equal(100u, info.RecordNumber);
        Assert.Equal(5u, info.ParentRecord);
        Assert.Equal("report.log", info.Name);
        Assert.False(info.IsDirectory);
        Assert.Equal(123, info.Size);
        // FILETIMEs have 100ns resolution and the factory writes local wall-clock time.
        Assert.Equal(modified, info.LastModified);
    }

    [Fact]
    public void Record_ParsesNonResidentLargeFile()
    {
        var record = MftRecordFactory.Build(101, parent: 42, "huge.bin", dataSize: 5_000_000_000, isDirectory: false,
            resident: false);

        Assert.True(MftRecordParser.TryParseInUseRecord(record, 101, out var info));
        Assert.Equal(5_000_000_000, info.Size);
        Assert.Equal(42u, info.ParentRecord);
        Assert.False(info.IsDirectory);
    }

    [Fact]
    public void Record_ParsesDirectory()
    {
        var record = MftRecordFactory.Build(102, parent: 5, "Users", dataSize: 0, isDirectory: true);
        Assert.True(MftRecordParser.TryParseInUseRecord(record, 102, out var info));
        Assert.True(info.IsDirectory);
        Assert.Equal("Users", info.Name);
        Assert.Equal(0, info.Size);
    }

    [Fact]
    public void Record_PrefersWin32NameOverDosAlias()
    {
        var record = MftRecordFactory.Build(103, parent: 5, "LONGNA~1.TXT", dataSize: 10, isDirectory: false,
            secondName: "LongName.txt", secondNamespace: 1, firstNamespace: 2);

        Assert.True(MftRecordParser.TryParseInUseRecord(record, 103, out var info));
        Assert.Equal("LongName.txt", info.Name);
    }

    [Fact]
    public void Record_SkipsReparsePointsUnusedAndExtensionRecords()
    {
        var reparse = MftRecordFactory.Build(104, parent: 5, "link", 0, isDirectory: true, reparse: true);
        Assert.False(MftRecordParser.TryParseInUseRecord(reparse, 104, out _));

        var unused = MftRecordFactory.Build(105, parent: 5, "gone.txt", 10, isDirectory: false, inUse: false);
        Assert.False(MftRecordParser.TryParseInUseRecord(unused, 105, out _));

        var extension = MftRecordFactory.Build(106, parent: 5, "ext.txt", 10, isDirectory: false, baseRecord: 100);
        Assert.False(MftRecordParser.TryParseInUseRecord(extension, 106, out _));

        var zeros = new byte[1024];
        Assert.False(MftRecordParser.TryParseInUseRecord(zeros, 107, out _));
    }

    [Fact]
    public void Record_FixupRejectsCorruptSectorTail()
    {
        var record = MftRecordFactory.Build(108, parent: 5, "ok.txt", 5, isDirectory: false);
        // Corrupt the update-sequence number written at the end of sector 1.
        record[510] ^= 0xFF;
        Assert.False(MftRecordParser.TryParseInUseRecord(record, 108, out _));
    }

    [Fact]
    public void Record_ResidentAttributeList_ReportedOnlyWhenDataMissingInBase()
    {
        var entries = MftRecordFactory.BuildAttributeListEntries((0x80, 0, 9014), (0x30, 0, 100));
        var record = MftRecordFactory.Build(100, parent: 5, "big.sys", dataSize: 0, isDirectory: false,
            includeData: false, residentAttributeList: entries);

        Assert.True(MftRecordParser.TryParseInUseRecord(record, 100, out var info, out var attrList));
        Assert.Equal(0, info.Size); // base record has no $DATA
        Assert.True(attrList.Present);
        Assert.True(attrList.IsResident);
        Assert.True(attrList.DataMissing);
        Assert.NotNull(attrList.ResidentData);
        Assert.Equal(entries.Length, attrList.ResidentData!.Length);

        // Extension record carrying the real $DATA size.
        var ext = MftRecordFactory.Build(9014, parent: 5, "big.sys", dataSize: 5_000_000_000, isDirectory: false,
            resident: false);
        Assert.True(MftRecordParser.TryReadUnnamedDataSize(ext, out var size));
        Assert.Equal(5_000_000_000, size);

        // Base record that already has $DATA needs no attribute-list resolution.
        var complete = MftRecordFactory.Build(101, parent: 5, "ok.bin", dataSize: 42, isDirectory: false,
            residentAttributeList: entries);
        Assert.True(MftRecordParser.TryParseInUseRecord(complete, 101, out var info2, out var attrList2));
        Assert.Equal(42, info2.Size);
        Assert.False(attrList2.Present);
    }

    [Fact]
    public void Record_NonResidentAttributeList_ExposesRunsAndSize()
    {
        var runlist = new byte[] { 0x11, 0x02, 0x40, 0x00 };
        var record = MftRecordFactory.Build(102, parent: 5, "huge.sys", dataSize: 0, isDirectory: false,
            includeData: false, nonResidentAttributeList: runlist, attributeListSize: 96);

        Assert.True(MftRecordParser.TryParseInUseRecord(record, 102, out _, out var attrList));
        Assert.True(attrList.Present);
        Assert.False(attrList.IsResident);
        Assert.Equal(96, attrList.DataSize);
        Assert.NotNull(attrList.Runs);
        Assert.Single(attrList.Runs!);
        Assert.Equal(2, attrList.Runs![0].ClusterCount);
        Assert.Equal(0x40, attrList.Runs[0].StartLcn);
    }

    [Fact]
    public void MftRecord0_ExtractsDataRunsAndSize()
    {
        var runlist = new byte[] { 0x22, 0x00, 0x08, 0x00, 0x0C, 0x00 }; // 0x800 clusters @ LCN 0xC00
        var record0 = MftRecordFactory.Build(0, parent: 5, "$MFT", dataSize: 2_000_000_000, isDirectory: false,
            resident: false, runlist: runlist, includeFileName: false, includeStandardInfo: false);
        // TryGetDataRuns fixes up the record itself.
        Assert.True(MftRecordParser.TryGetDataRuns(record0, out var runs, out var size));
        Assert.Equal(2_000_000_000, size);
        Assert.Single(runs);
        Assert.Equal(0x800, runs[0].ClusterCount);
        Assert.Equal(0xC00, runs[0].StartLcn);
    }

    // ------------------------------------------------------------ tree builder
    [Fact]
    public void TreeBuilder_SumsSizesCountsAndDropsOrphans()
    {
        var records = new List<MftRecordInfo>
        {
            Rec(100, 5, "A", isDir: true),
            Rec(200, 100, "a.bin", size: 2000),
            Rec(101, 5, "B", isDir: true),
            Rec(201, 101, "b.bin", size: 3000),
            Rec(102, 101, "C", isDir: true),
            Rec(202, 102, "c.bin", size: 500),
            Rec(300, 5, "root.bin", size: 1000),
            // Orphan subtree under an unknown parent (e.g. metadata dir) -> must be dropped.
            Rec(400, 999, "orphan", isDir: true),
            Rec(401, 400, "orphan.bin", size: 999_999),
        };

        var built = MftTreeBuilder.Build(records, @"C:\", default);

        Assert.Equal(6500, built.TotalBytes);
        Assert.Equal(4, built.FileCount);
        Assert.Equal(3, built.DirectoryCount); // A, B, C (root excluded)
        Assert.Equal(6500, built.Root.Size);
        Assert.Equal(3, built.Root.DirectoryCount);
        Assert.Equal(1, built.Root.FileCount);
        Assert.Equal("C:\\", built.Root.FullPath);
        Assert.Equal(2, built.Root.Children.Count(c => c.IsDirectory)); // A, B (C is under B) + root.bin file
        Assert.Contains(built.Root.Children, c => c.Name == "root.bin" && c.Size == 1000);

        var a = built.Root.Children.Single(c => c.Name == "A");
        Assert.Equal(2000, a.Size);
        Assert.Equal(0, a.DirectoryCount);
        Assert.Equal(1, a.FileCount);
        Assert.Equal(@"C:\A\a.bin", a.Children.Single().FullPath);

        var b = built.Root.Children.Single(c => c.Name == "B");
        Assert.Equal(3500, b.Size);
        Assert.Equal(1, b.DirectoryCount); // C
        Assert.Equal(1, b.FileCount);      // b.bin only (C's file is in C)
        var c = b.Children.Single(x => x.Name == "C");
        Assert.Equal(500, c.Size);
        Assert.Equal(@"C:\B\C\c.bin", c.Children.Single().FullPath);
    }

    [Fact]
    public void TreeBuilder_CapsChildrenAt200WithExactSummary()
    {
        var records = new List<MftRecordInfo> { Rec(100, 5, "Many", isDir: true) };
        for (var i = 1; i <= 250; i++)
            records.Add(Rec((uint)(1000 + i), 100, $"f{i:D3}.bin", size: i));

        var built = MftTreeBuilder.Build(records, @"C:\", default);
        var many = built.Root.Children.Single(c => c.Name == "Many");

        Assert.Equal(250, many.FileCount);
        Assert.Equal(250, many.RecursiveFileCount); // files in subtree, for delete roll-back
        Assert.Equal(250, built.Root.RecursiveFileCount);
        Assert.Equal(201, many.Children.Count); // 200 largest files + summary
        var files = many.Children.Where(c => !c.Name.StartsWith("…")).ToList();
        Assert.Equal(200, files.Count);
        Assert.Equal(250, files[0].Size);
        Assert.Equal(51, files[^1].Size);
        var summary = many.Children.Single(c => c.Name.StartsWith("…"));
        Assert.Contains("50", summary.Name);
        Assert.True(summary.IsSummary);
        Assert.Equal("已折叠", summary.TypeText);
        Assert.Contains("汇总", summary.TooltipText);
        Assert.Equal(Enumerable.Range(1, 50).Sum(), summary.Size); // 1275 = sum(1..50)
        Assert.Equal(250, many.DirectEntryCount); // true direct-entry count, not the 201 visible rows
        Assert.Equal(Enumerable.Range(1, 250).Sum(), many.Size);
        Assert.Equal(Enumerable.Range(1, 250).Sum(), built.TotalBytes);
        Assert.Equal(250, built.FileCount);
        Assert.Equal(1, built.DirectoryCount);
    }

    [Fact]
    public void TreeBuilder_HandlesManySubdirectoriesWithMixedContent()
    {
        var records = new List<MftRecordInfo>();
        // 220 subdirectories directly under root, each with a file whose size encodes its index.
        for (uint i = 0; i < 220; i++)
        {
            records.Add(Rec(500 + i, 5, $"d{i:D3}", isDir: true));
            records.Add(Rec(5000 + i, 500 + i, $"f{i:D3}.tmp", size: 100 + i));
        }

        var built = MftTreeBuilder.Build(records, @"C:\", default);
        Assert.Equal(220, built.Root.DirectoryCount);
        Assert.Equal(220, built.FileCount);
        // Root has 220 child dirs -> capped at 200 + summary of 20.
        Assert.Equal(201, built.Root.Children.Count);
        var summary = built.Root.Children.Single(c => c.Name.StartsWith("…"));
        Assert.Contains("20", summary.Name);
        Assert.True(summary.IsSummary);
        Assert.Equal(220, built.Root.DirectEntryCount);
        // The 20 smallest child dirs (d000..d019) fold into the summary.
        var keptDirs = built.Root.Children.Where(c => c.IsDirectory).ToList();
        Assert.Equal(200, keptDirs.Count);
        Assert.DoesNotContain(keptDirs, d => d.Name == "d000");
        Assert.Contains(keptDirs, d => d.Name == "d219");
        Assert.Equal(Enumerable.Range(0, 20).Sum(i => 100 + i), summary.Size);
        long totalExpected = Enumerable.Range(0, 220).Sum(i => 100 + i);
        Assert.Equal(totalExpected, built.TotalBytes);
    }

    [Fact]
    public void TreeBuilder_ExtractsSubdirectorySubtree()
    {
        var records = new List<MftRecordInfo>
        {
            Rec(100, 5, "Users", isDir: true),
            Rec(101, 100, "Alice", isDir: true),
            Rec(102, 101, "AppData", isDir: true),
            Rec(200, 102, "a.bin", size: 1000),
            Rec(201, 101, "b.bin", size: 2000),
            Rec(202, 100, "c.bin", size: 3000),
            Rec(300, 5, "root.bin", size: 500),
        };

        // Target = C:\Users\Alice: totals/counts are computed for that subtree only.
        Assert.True(MftTreeBuilder.TryBuild(records, @"C:\Users\Alice", default, @"Users\Alice", out var alice));
        Assert.NotNull(alice);
        Assert.Equal(3000, alice!.TotalBytes); // a.bin (1000) + b.bin (2000); c.bin/root.bin excluded
        Assert.Equal(2, alice.FileCount);
        Assert.Equal(1, alice.DirectoryCount); // AppData (root "Alice" excluded)
        Assert.Equal("Alice", alice.Root.Name);
        Assert.Equal(@"C:\Users\Alice", alice.Root.FullPath);
        Assert.Equal(NodeKind.Directory, alice.Root.Kind);
        Assert.Equal(1, alice.Root.FileCount); // b.bin is direct child
        Assert.Equal(2, alice.Root.Children.Count); // AppData + b.bin
        var appData = alice.Root.Children.Single(c => c.Name == "AppData");
        Assert.Equal(1000, appData.Size);
        Assert.Equal(@"C:\Users\Alice\AppData\a.bin", appData.Children.Single().FullPath);

        // Path segments are matched case-insensitively.
        Assert.True(MftTreeBuilder.TryBuild(records, @"C:\USERS\alice", default, "users\\ALICE", out var alice2));
        Assert.Equal(3000, alice2!.TotalBytes);

        // Deeper target.
        Assert.True(MftTreeBuilder.TryBuild(records, @"C:\Users\Alice\AppData", default, @"Users\Alice\AppData", out var deep));
        Assert.Equal(1000, deep!.TotalBytes);
        Assert.Equal(1, deep.FileCount);
        Assert.Equal(0, deep.DirectoryCount);
        Assert.Single(deep.Root.Children); // only a.bin
        Assert.Equal("AppData", deep.Root.Name);
        Assert.Equal(@"C:\Users\Alice\AppData", deep.Root.FullPath);

        // Unknown target -> false (caller falls back to the directory scanner).
        Assert.False(MftTreeBuilder.TryBuild(records, @"C:\Nope", default, "Nope", out var missing));
        Assert.Null(missing);

        // Null/empty relative target still builds the drive root.
        Assert.True(MftTreeBuilder.TryBuild(records, @"C:\", default, null, out var all));
        Assert.Equal(6500, all!.TotalBytes);
        Assert.Equal(3, all.DirectoryCount);
        Assert.Equal(4, all.FileCount);
    }

    [Fact]
    public void TreeBuilder_EmptyOrUnreachableRecords_ReturnsFalseInsteadOfEmptySuccess()
    {
        // No records at all: a zero-byte "success" would hide a broken MFT read.
        Assert.False(MftTreeBuilder.TryBuild(new List<MftRecordInfo>(), @"C:\", default, null, out var empty));
        Assert.Null(empty);
        Assert.False(MftTreeBuilder.TryBuild(new List<MftRecordInfo>(), @"C:\Users", default, "Users", out _));

        // Only orphans (parent not reachable from record 5) → root has no entries → suspicious → fallback.
        var orphanOnly = new List<MftRecordInfo> { Rec(500, 999, "orphan.bin", size: 10) };
        Assert.False(MftTreeBuilder.TryBuild(orphanOnly, @"C:\", default, null, out var orphan));
        Assert.Null(orphan);
    }

    [Fact]
    public void TreeBuilder_AppliesDisplayOrder_AndKeepsSummaryLast()
    {
        var records = new List<MftRecordInfo> { Rec(100, 5, "Many", isDir: true) };
        for (var i = 1; i <= 205; i++)
            records.Add(Rec((uint)(1000 + i), 100, $"f{i:D3}.bin", size: i));

        Comparison<FileSystemNode> byNameDesc = (a, b) => string.Compare(b.Name, a.Name, StringComparison.OrdinalIgnoreCase);
        Assert.True(MftTreeBuilder.TryBuild(records, @"C:\", default, null, out var built, byNameDesc));
        var many = built!.Root.Children.Single(c => c.Name == "Many");

        // Top-200 selection is still by size (f006..f205); display order follows the sort option.
        Assert.Equal(201, many.Children.Count);
        Assert.True(many.Children[^1].IsSummary);
        Assert.Equal("f205.bin", many.Children[0].Name);
        Assert.Equal("f006.bin", many.Children[199].Name);
    }

    [Fact]
    public void Record_HugeCorruptAttributeLength_IsRejectedWithoutThrowing()
    {
        var rec = MftRecordFactory.Build(110, 5, "corrupt.bin", dataSize: 10, isDirectory: false);
        var attrOffset = BinaryPrimitives.ReadUInt16LittleEndian(rec.AsSpan(0x14, 2));
        // Used to wrap (attrOffset + attrLength) negative as int and throw ArgumentOutOfRangeException,
        // aborting the whole MFT pass for one corrupt record.
        BinaryPrimitives.WriteUInt32LittleEndian(rec.AsSpan(attrOffset + 4, 4), 0x7FFFFF00u);
        Assert.False(MftRecordParser.TryParseInUseRecord(rec, 110, out _));
        Assert.False(MftRecordParser.TryReadUnnamedDataSize(rec, out _));
    }

    // ------------------------------------------------------------ helpers
    private static MftRecordInfo Rec(uint record, uint parent, string name, bool isDir = false, long size = 0)
        => new(record, parent, name, isDir, isDir ? 0 : size, default);
}

/// <summary>Builds synthetic NTFS FILE records (with valid USA fixup) for parser tests.</summary>
internal static class MftRecordFactory
{
    private const int RecordSize = 1024;

    public static byte[] Build(
        uint recordNumber,
        uint parent,
        string name,
        long dataSize,
        bool isDirectory,
        DateTime? modified = null,
        bool resident = true,
        bool reparse = false,
        bool inUse = true,
        ulong baseRecord = 0,
        string? secondName = null,
        int secondNamespace = 1,
        int firstNamespace = 1,
        byte[]? runlist = null,
        bool includeFileName = true,
        bool includeStandardInfo = true,
        bool includeData = true,
        byte[]? residentAttributeList = null,
        byte[]? nonResidentAttributeList = null,
        long attributeListSize = 0)
    {
        var rec = new byte[RecordSize];
        // Header
        rec[0] = (byte)'F'; rec[1] = (byte)'I'; rec[2] = (byte)'L'; rec[3] = (byte)'E';
        WriteU16(rec, 4, 0x30);   // USA offset
        WriteU16(rec, 6, 3);      // USA count (2 sectors + USN)
        WriteU16(rec, 20, 0x38);  // first attribute offset
        ushort flags = 0;
        if (inUse) flags |= 0x01;
        if (isDirectory) flags |= 0x02;
        WriteU16(rec, 22, flags);
        WriteU16(rec, 28, RecordSize);
        WriteU32(rec, 44, recordNumber);
        if (baseRecord != 0) WriteU64(rec, 32, baseRecord);

        var pos = 0x38;
        var stamp = (modified ?? new DateTime(2025, 1, 2, 3, 4, 5, DateTimeKind.Local));
        var fileTime = stamp.ToFileTime();

        if (includeStandardInfo)
        {
            // $STANDARD_INFORMATION, resident, 72-byte value.
            const int valueLen = 72;
            var attrLen = Align8(24 + valueLen);
            WriteU32(rec, pos, 0x10);
            WriteU32(rec, pos + 4, (uint)attrLen);
            rec[pos + 8] = 0; // resident
            WriteU16(rec, pos + 20, 24);
            WriteU32(rec, pos + 16, valueLen);
            var v = pos + 24;
            WriteI64(rec, v + 0, fileTime);   // creation
            WriteI64(rec, v + 8, fileTime);   // altered (modified)
            WriteI64(rec, v + 16, fileTime);  // mft changed
            WriteI64(rec, v + 24, fileTime);  // read
            WriteU32(rec, v + 32, reparse ? 0x400u : 0u);
            pos += attrLen;
        }

        if (includeFileName)
        {
            pos = AddFileNameAttr(rec, pos, parent, name, firstNamespace, stamp);
            if (secondName is not null)
                pos = AddFileNameAttr(rec, pos, parent, secondName, secondNamespace, stamp);
        }

        if (includeData && !isDirectory)
        {
            if (resident)
            {
                var valueLen = (int)Math.Max(0, dataSize);
                var attrLen = Align8(24 + Math.Max(valueLen, 8));
                WriteU32(rec, pos, 0x80);
                WriteU32(rec, pos + 4, (uint)attrLen);
                rec[pos + 8] = 0;
                WriteU16(rec, pos + 20, 24);
                WriteU32(rec, pos + 16, (uint)valueLen);
                pos += attrLen;
            }
            else
            {
                var rl = runlist ?? new byte[] { 0x11, 0x04, 0x10, 0x00 };
                var attrLen = Align8(64 + rl.Length);
                WriteU32(rec, pos, 0x80);
                WriteU32(rec, pos + 4, (uint)attrLen);
                rec[pos + 8] = 1; // non-resident
                rec[pos + 9] = 0; // unnamed
                WriteU16(rec, pos + 32, 64); // runlist offset
                WriteI64(rec, pos + 40, dataSize + 4096); // allocated
                WriteI64(rec, pos + 48, dataSize);        // real size
                WriteI64(rec, pos + 56, dataSize);        // initialized
                Array.Copy(rl, 0, rec, pos + 64, rl.Length);
                pos += attrLen;
            }
        }

        if (residentAttributeList is not null)
        {
            var attrLen = Align8(24 + residentAttributeList.Length);
            WriteU32(rec, pos, 0x20);
            WriteU32(rec, pos + 4, (uint)attrLen);
            rec[pos + 8] = 0;
            WriteU16(rec, pos + 20, 24);
            WriteU32(rec, pos + 16, (uint)residentAttributeList.Length);
            Array.Copy(residentAttributeList, 0, rec, pos + 24, residentAttributeList.Length);
            pos += attrLen;
        }
        else if (nonResidentAttributeList is not null)
        {
            var attrLen = Align8(64 + nonResidentAttributeList.Length);
            WriteU32(rec, pos, 0x20);
            WriteU32(rec, pos + 4, (uint)attrLen);
            rec[pos + 8] = 1;
            WriteU16(rec, pos + 32, 64);
            WriteI64(rec, pos + 40, attributeListSize + 4096);
            WriteI64(rec, pos + 48, attributeListSize);
            WriteI64(rec, pos + 56, attributeListSize);
            Array.Copy(nonResidentAttributeList, 0, rec, pos + 64, nonResidentAttributeList.Length);
            pos += attrLen;
        }

        if (reparse)
        {
            var attrLen = 24;
            WriteU32(rec, pos, 0xC0);
            WriteU32(rec, pos + 4, (uint)attrLen);
            rec[pos + 8] = 0;
            WriteU32(rec, pos + 16, 0);
            WriteU16(rec, pos + 20, 24);
            pos += attrLen;
        }

        // End marker.
        WriteU32(rec, pos, 0xFFFFFFFF);
        pos += 4;
        WriteU32(rec, 24, (uint)pos); // used size

        // Build USA: store original sector tails, then stamp USN into both tails.
        const ushort usn = 0x1234;
        WriteU16(rec, 0x30, usn);
        WriteU16(rec, 0x32, ReadU16(rec, 510));
        WriteU16(rec, 0x34, ReadU16(rec, 1022));
        WriteU16(rec, 510, usn);
        WriteU16(rec, 1022, usn);
        return rec;
    }

    private static int AddFileNameAttr(byte[] rec, int pos, uint parent, string name, int ns, DateTime stamp)
    {
        var nameBytes = Encoding.Unicode.GetBytes(name);
        var valueLen = 66 + nameBytes.Length;
        var attrLen = Align8(24 + valueLen);
        WriteU32(rec, pos, 0x30);
        WriteU32(rec, pos + 4, (uint)attrLen);
        rec[pos + 8] = 0; // resident
        WriteU16(rec, pos + 20, 24);
        WriteU32(rec, pos + 16, (uint)valueLen);
        var v = pos + 24;
        WriteU64(rec, v + 0, parent);
        var ft = stamp.ToFileTime();
        WriteI64(rec, v + 8, ft);
        WriteI64(rec, v + 16, ft);
        WriteI64(rec, v + 24, ft);
        WriteI64(rec, v + 32, ft);
        WriteU64(rec, v + 40, 0);
        WriteU64(rec, v + 48, 0);
        rec[v + 64] = (byte)name.Length;
        rec[v + 65] = (byte)ns;
        Array.Copy(nameBytes, 0, rec, v + 66, nameBytes.Length);
        return pos + attrLen;
    }

    private static int Align8(int value) => (value + 7) & ~7;

    /// <summary>Builds $ATTRIBUTE_LIST entries: type(4) len(2) nameLen(1) nameOff(1) startVcn(8) baseRef(8) attrId(2).</summary>
    public static byte[] BuildAttributeListEntries(params (uint Type, long StartVcn, ulong BaseRecord)[] entries)
    {
        var result = new byte[entries.Length * 32];
        for (var i = 0; i < entries.Length; i++)
        {
            var o = i * 32;
            WriteU32(result, o, entries[i].Type);
            WriteU16(result, o + 4, 26);
            result[o + 6] = 0; // name length
            result[o + 7] = 26; // name offset
            WriteI64(result, o + 8, entries[i].StartVcn);
            WriteU64(result, o + 16, entries[i].BaseRecord);
            WriteU16(result, o + 24, 1);
        }
        return result;
    }
    private static void WriteU16(byte[] b, int o, ushort v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
    private static void WriteU32(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
    private static void WriteU64(byte[] b, int o, ulong v) { for (var i = 0; i < 8; i++) b[o + i] = (byte)(v >> (8 * i)); }
    private static void WriteI64(byte[] b, int o, long v) => WriteU64(b, o, (ulong)v);
    private static ushort ReadU16(byte[] b, int o) => (ushort)(b[o] | (b[o + 1] << 8));
}
