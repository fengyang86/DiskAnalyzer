using System;
using System.Collections.Generic;
using System.IO;

namespace DiskAnalyzer.Services.Cleaning;

/// <summary>
/// 锁定文件抽样检测：尝试以独占读打开目标文件，失败说明可能被其他进程占用。
/// 仅作为"建议先关闭相关应用"的提示依据，不阻断清理；被锁文件由 FileDeleter 跳过。
/// </summary>
public static class FileLockDetector
{
    /// <summary>
    /// 对清理项中的文件抽样探测（默认最多 200 个），返回疑似被占用的文件路径。
    /// 目录项跳过；权限类错误不计入占用。
    /// </summary>
    public static IReadOnlyList<string> DetectLocked(IEnumerable<ICleaner> cleaners, int sampleCap = 200)
    {
        var locked = new List<string>();
        var probed = 0;
        foreach (var c in cleaners)
        {
            foreach (var item in c.Items)
            {
                if (item.IsDirectory) continue;
                if (probed >= sampleCap) return locked;   // 达到抽样上限
                probed++;
                if (IsLocked(item.Path)) locked.Add(item.Path);
            }
        }
        return locked;
    }

    /// <summary>尝试以 FileShare.ReadWrite 打开读取句柄；失败（独占锁定）则视为被占用。</summary>
    public static bool IsLocked(string path)
    {
        try
        {
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            return false;
        }
        catch (UnauthorizedAccessException) { return false; }   // 权限问题，不计入占用
        catch (FileNotFoundException) { return false; }
        catch (DirectoryNotFoundException) { return false; }
        catch (IOException) { return true; }          // 独占锁定
    }
}
