using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;

namespace DiskAnalyzer.Services.Mft;

/// <summary>Parsed information from one in-use base MFT record.</summary>
public readonly record struct MftRecordInfo(
    uint RecordNumber,
    uint ParentRecord,
    string Name,
    bool IsDirectory,
    long Size,
    DateTime LastModified);

/// <summary>Location of a base record's $ATTRIBUTE_LIST (0x20), used to resolve attributes stored in extension records.</summary>
internal readonly struct MftAttrListInfo
{
    public bool Present { get; init; }
    public bool IsResident { get; init; }
    public byte[]? ResidentData { get; init; }
    public List<MftDataRun>? Runs { get; init; }
    public long DataSize { get; init; }
    public bool DataMissing { get; init; }
}

/// <summary>
/// Pure parser for NTFS FILE records (Master File Table entries).
/// Kept separate from I/O so it can be unit-tested with synthetic records.
/// Only in-use base records are parsed: extension records and system metadata
/// records are ignored by the caller / this parser.
/// </summary>
internal static class MftRecordParser
{
    private const uint AttrStandardInformation = 0x10;
    private const uint AttrFileName = 0x30;
    private const uint AttrData = 0x80;
    private const uint AttrReparsePoint = 0xC0;
    private const uint AttrAttributeList = 0x20;
    private const uint AttrEnd = 0xFFFFFFFF;

    /// <summary>
    /// Applies the update-sequence-array fixup in place. Returns false for
    /// non-FILE records (unused/zeroed) or records that fail the fixup check.
    /// </summary>
    public static bool TryFixupRecord(Span<byte> record)
    {
        if (record.Length < 48) return false;
        if (record[0] != (byte)'F' || record[1] != (byte)'I' || record[2] != (byte)'L' || record[3] != (byte)'E')
            return false;

        var usaOffset = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(4, 2));
        var usaCount = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(6, 2));
        if (usaCount < 2) return false;
        var usaBytes = usaCount * 2;
        if (usaOffset < 0 || usaOffset + usaBytes > record.Length) return false;

        var usn = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(usaOffset, 2));
        var sectors = usaCount - 1;
        var sectorSize = record.Length / sectors;
        if (sectorSize < 2) return false;

        for (var i = 1; i <= sectors; i++)
        {
            var pos = i * sectorSize - 2;
            if (pos < 0 || pos + 2 > record.Length) return false;
            if (BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(pos, 2)) != usn)
                return false; // torn/corrupt record
            var replacement = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(usaOffset + 2 * i, 2));
            BinaryPrimitives.WriteUInt16LittleEndian(record.Slice(pos, 2), replacement);
        }
        return true;
    }

    /// <summary>
    /// Parses an in-use, non-extension FILE record. Reparse points (junctions,
    /// symlinks, cloud placeholders) are skipped — matching directory traversal.
    /// </summary>
    public static bool TryParseInUseRecord(Span<byte> record, uint recordNumber, out MftRecordInfo info)
    {
        return TryParseInUseRecord(record, recordNumber, out info, out _);
    }

    /// <summary>
    /// Parses an in-use, non-extension FILE record and reports its $ATTRIBUTE_LIST
    /// (if any) so the caller can resolve attributes that live in extension records.
    /// </summary>
    public static bool TryParseInUseRecord(Span<byte> record, uint recordNumber, out MftRecordInfo info, out MftAttrListInfo attrList)
    {
        info = default;
        attrList = default;
        if (!TryFixupRecord(record)) return false;

        var flags = BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(0x16, 2));
        if ((flags & 0x01) == 0) return false;  // not in use
        var isDirectory = (flags & 0x02) != 0;
        // Non-zero base reference => extension record (attributes of another record).
        if (BinaryPrimitives.ReadUInt64LittleEndian(record.Slice(0x20, 8)) != 0) return false;

        var attrOffset = (int)BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(0x14, 2));
        if (attrOffset < 0x2A || attrOffset >= record.Length) return false;

        string? bestName = null;
        var bestRank = -1;
        uint parent = 0;
        long fileNameMtime = 0;
        long dataSize = -1;
        long stdMtime = 0;
        uint stdAttributes = 0;
        var isReparse = false;
        byte[]? attrListResidentBytes = null;
        byte[]? attrListRunBytes = null;
        long attrListNonResSize = 0;

        while (attrOffset + 4 <= record.Length)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset, 4));
            if (type == AttrEnd) break;
            var attrLengthU = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset + 4, 4));
            // Compare as unsigned against the remaining record length: casting a huge
            // corrupt length to int would wrap attrOffset + attrLength negative and pass.
            if (attrLengthU < 16 || attrLengthU > (uint)(record.Length - attrOffset)) break;
            var attrLength = (int)attrLengthU;

            var nonResident = record[attrOffset + 8];
            var nameLength = record[attrOffset + 9];
            var attr = record.Slice(attrOffset, attrLength);

            if (type == AttrStandardInformation && nonResident == 0 && attrLength >= 24)
            {
                var valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
                var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(20, 2));
                if (valueLength >= 36 && valueOffset + 36 <= attrLength)
                {
                    var v = attr.Slice(valueOffset);
                    stdMtime = BinaryPrimitives.ReadInt64LittleEndian(v.Slice(8, 8));
                    stdAttributes = BinaryPrimitives.ReadUInt32LittleEndian(v.Slice(32, 4));
                }
            }
            else if (type == AttrFileName && nonResident == 0 && attrLength >= 24)
            {
                var valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
                var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(20, 2));
                if (valueLength >= 66 && valueOffset + 66 <= attrLength)
                {
                    var v = attr.Slice(valueOffset);
                    var nLen = v[64];
                    var ns = v[65];
                    if (nLen > 0 && 66 + nLen * 2 <= valueLength)
                    {
                        // Prefer a Win32 name (1) / Win32&DOS (3), then POSIX (0), then DOS-only (2).
                        var rank = ns switch { 1 => 3, 3 => 3, 0 => 2, _ => 1 };
                        if (ns == 2) rank = 0;
                        if (rank > bestRank)
                        {
                            bestRank = rank;
                            bestName = Encoding.Unicode.GetString(v.Slice(66, nLen * 2));
                            parent = (uint)(BinaryPrimitives.ReadUInt64LittleEndian(v.Slice(0, 8)) & 0x0000FFFFFFFFFFFFUL);
                            fileNameMtime = BinaryPrimitives.ReadInt64LittleEndian(v.Slice(16, 8));
                        }
                    }
                }
            }
            else if (type == AttrData)
            {
                // Only the unnamed stream is the file's logical size; named streams
                // (Zone.Identifier, etc.) are ignored, like FileInfo.Length.
                if (nameLength == 0)
                {
                    if (nonResident == 0 && attrLength >= 24)
                    {
                        dataSize = BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
                    }
                    else if (nonResident != 0 && attrLength >= 64)
                    {
                        var ds = BinaryPrimitives.ReadInt64LittleEndian(attr.Slice(48, 8));
                        dataSize = ds >= 0 ? ds : 0;
                    }
                }
            }
            else if (type == AttrReparsePoint)
            {
                isReparse = true;
            }
            else if (type == AttrAttributeList)
            {
                if (nonResident == 0 && attrLength >= 24)
                {
                    var valueLength = (int)BinaryPrimitives.ReadUInt32LittleEndian(attr.Slice(16, 4));
                    var valueOffset = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(20, 2));
                    if (valueLength > 0 && valueOffset + valueLength <= attrLength)
                        attrListResidentBytes = attr.Slice(valueOffset, valueLength).ToArray();
                }
                else if (nonResident != 0 && attrLength >= 64)
                {
                    var listSize = BinaryPrimitives.ReadInt64LittleEndian(attr.Slice(48, 8));
                    var runOffset = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(32, 2));
                    if (runOffset < attrLength)
                    {
                        attrListNonResSize = listSize;
                        attrListRunBytes = attr.Slice(runOffset).ToArray();
                    }
                }
            }

            attrOffset += attrLength;
        }

        if (isReparse || (stdAttributes & 0x400) != 0) return false;
        if (bestName is null) return false;

        // Only files whose unnamed $DATA was not found in the base record need the
        // attribute list resolved later (pagefile/hiberfil, heavily-attributed files).
        if (dataSize < 0)
        {
            if (attrListResidentBytes is not null)
            {
                attrList = new MftAttrListInfo { Present = true, IsResident = true, ResidentData = attrListResidentBytes, DataMissing = true };
            }
            else if (attrListRunBytes is not null)
            {
                var runs = MftDataRuns.Parse(attrListRunBytes);
                if (runs.Count > 0)
                    attrList = new MftAttrListInfo { Present = true, IsResident = false, Runs = runs, DataSize = attrListNonResSize, DataMissing = true };
            }
        }

        var mtime = stdMtime != 0 ? stdMtime : fileNameMtime;
        var lastModified = default(DateTime);
        if (mtime > 0)
        {
            try { lastModified = DateTime.FromFileTime(mtime); } catch { /* out-of-range FILETIME */ }
        }

        info = new MftRecordInfo(
            recordNumber,
            parent,
            bestName,
            isDirectory,
            isDirectory ? 0 : Math.Max(0, dataSize),
            lastModified);
        return true;
    }

    /// <summary>Extracts the unnamed non-resident $DATA runlist from the $MFT record (record 0).</summary>
    public static bool TryGetDataRuns(Span<byte> record, out List<MftDataRun> runs, out long dataSize)
    {
        runs = new List<MftDataRun>();
        dataSize = 0;
        if (!TryFixupRecord(record)) return false;

        var attrOffset = (int)BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(0x14, 2));
        if (attrOffset < 0x2A || attrOffset >= record.Length) return false;

        while (attrOffset + 4 <= record.Length)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset, 4));
            if (type == AttrEnd) break;
            var attrLengthU = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset + 4, 4));
            if (attrLengthU < 16 || attrLengthU > (uint)(record.Length - attrOffset)) break;
            var attrLength = (int)attrLengthU;

            if (type == AttrData && record[attrOffset + 8] != 0 && record[attrOffset + 9] == 0 && attrLength >= 64)
            {
                var attr = record.Slice(attrOffset, attrLength);
                dataSize = BinaryPrimitives.ReadInt64LittleEndian(attr.Slice(48, 8));
                var runOffset = BinaryPrimitives.ReadUInt16LittleEndian(attr.Slice(32, 2));
                if (runOffset >= 0 && runOffset < attrLength)
                    runs = MftDataRuns.Parse(attr.Slice(runOffset));
                return runs.Count > 0;
            }
            attrOffset += attrLength;
        }
        return false;
    }

    /// <summary>
    /// Reads the logical size of the unnamed $DATA attribute in a (possibly extension)
    /// record. Used to resolve files whose data attribute lives in an extension record.
    /// </summary>
    public static bool TryReadUnnamedDataSize(Span<byte> record, out long size)
    {
        size = 0;
        if (!TryFixupRecord(record)) return false;
        var attrOffset = (int)BinaryPrimitives.ReadUInt16LittleEndian(record.Slice(0x14, 2));
        if (attrOffset < 0x2A || attrOffset >= record.Length) return false;
        while (attrOffset + 4 <= record.Length)
        {
            var type = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset, 4));
            if (type == AttrEnd) break;
            var attrLengthU = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset + 4, 4));
            if (attrLengthU < 16 || attrLengthU > (uint)(record.Length - attrOffset)) break;
            var attrLength = (int)attrLengthU;
            if (type == AttrData && record[attrOffset + 9] == 0)
            {
                if (record[attrOffset + 8] == 0 && attrLength >= 24)
                {
                    size = BinaryPrimitives.ReadUInt32LittleEndian(record.Slice(attrOffset + 16, 4));
                    return true;
                }
                if (record[attrOffset + 8] != 0 && attrLength >= 64)
                {
                    var ds = BinaryPrimitives.ReadInt64LittleEndian(record.Slice(attrOffset + 48, 8));
                    size = ds >= 0 ? ds : 0;
                    return true;
                }
                // malformed attribute; keep scanning
            }
            attrOffset += attrLength;
        }
        return false;
    }
}
