using System;
using System.Collections.Generic;

namespace DiskAnalyzer.Services.Mft;

/// <summary>One data run of an NTFS non-resident attribute (LCN in clusters).</summary>
internal readonly record struct MftDataRun(long StartLcn, long ClusterCount, bool IsSparse);

/// <summary>Decodes NTFS mapping-pair "data run" lists ($DATA / $MFT runlists).</summary>
internal static class MftDataRuns
{
    public static List<MftDataRun> Parse(ReadOnlySpan<byte> runlist)
    {
        var runs = new List<MftDataRun>();
        var pos = 0;
        long currentLcn = 0;
        while (pos < runlist.Length)
        {
            var header = runlist[pos++];
            if (header == 0) break;
            var lengthSize = header & 0x0F;
            var offsetSize = header >> 4;
            if (lengthSize == 0 || lengthSize > 8 || offsetSize > 8) break;
            if (pos + lengthSize + offsetSize > runlist.Length) break;

            var length = ReadUnsigned(runlist.Slice(pos, lengthSize));
            pos += lengthSize;
            if (length <= 0) break;

            if (offsetSize == 0)
            {
                runs.Add(new MftDataRun(0, length, IsSparse: true));
            }
            else
            {
                var delta = ReadSigned(runlist.Slice(pos, offsetSize));
                pos += offsetSize;
                currentLcn += delta;
                if (currentLcn < 0) break; // corrupt
                runs.Add(new MftDataRun(currentLcn, length, IsSparse: false));
            }
        }
        return runs;
    }

    private static long ReadUnsigned(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        for (var i = 0; i < bytes.Length; i++)
            value |= (long)bytes[i] << (8 * i);
        return value;
    }

    private static long ReadSigned(ReadOnlySpan<byte> bytes)
    {
        long value = 0;
        for (var i = 0; i < bytes.Length; i++)
            value |= (long)bytes[i] << (8 * i);
        var shift = 64 - 8 * bytes.Length;
        return (value << shift) >> shift;
    }
}