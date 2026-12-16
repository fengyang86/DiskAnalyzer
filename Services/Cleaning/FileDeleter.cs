using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;

namespace DiskAnalyzer.Services.Cleaning;

/// <summary>
/// Deletes files/directories with two explicit, non-overlapping modes:
/// <list type="bullet">
/// <item><description><c>sendToRecycleBin: true</c> — Recycle Bin only (undoable).
/// If the shell operation fails the item is left untouched and <c>false</c> is
/// returned. This mode NEVER falls back to a permanent delete on its own; if the
/// item is too large to fit the Recycle Bin, Windows shows its own "delete
/// permanently?" confirmation (FOF_WANTNUKEWARNING). Only an explicit user "Yes"
/// in that OS prompt causes a permanent delete, and declining leaves the item
/// untouched (<c>false</c>).</description></item>
/// <item><description><c>sendToRecycleBin: false</c> — permanent delete. Callers must
/// opt in explicitly; <c>false</c> is returned when the delete fails (locked file,
/// no permission, ...).</description></item>
/// </list>
/// "Recycle Bin first, permanent as a last resort" is therefore a caller decision:
/// <see cref="CleanerBase.CleanAsync"/> calls the recycle mode first and only calls
/// the permanent mode when the cleaner's <c>AllowPermanentFallback</c> allows it,
/// so a refused fallback is never bypassed by a hidden second attempt.
/// </summary>
[SupportedOSPlatform("windows")]
internal static class FileDeleter
{
    private const int FO_DELETE = 0x0003;
    private const int FOF_ALLOWUNDO = 0x0040;
    private const int FOF_NOCONFIRMATION = 0x0010;
    private const int FOF_SILENT = 0x0004;
    private const int FOF_NOERRORUI = 0x0400;
    // Partially overrides FOF_NOCONFIRMATION: when an item cannot be recycled
    // (e.g. larger than the Recycle Bin limit) the shell warns before permanently
    // deleting it instead of silently destroying it.
    private const int FOF_WANTNUKEWARNING = 0x4000;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct SHFILEOPSTRUCT
    {
        public IntPtr hwnd;
        public uint wFunc;
        public string pFrom;
        public string pTo;
        public ushort fFlags;
        public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public string lpszProgressTitle;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Auto)]
    private static extern int SHFileOperation(ref SHFILEOPSTRUCT lpFileOp);

    /// <summary>
    /// Attempt to delete <paramref name="path"/>. Returns true if the item is
    /// gone afterwards (or was already gone).
    /// When <paramref name="sendToRecycleBin"/> is true, the item is sent to the
    /// Recycle Bin only: a failed shell operation returns false and leaves the
    /// item in place (no permanent fallback). When false, a permanent delete is
    /// attempted and false is returned if it fails.
    /// </summary>
    public static bool TryDelete(string path, bool isDirectory, bool sendToRecycleBin)
    {
        if (isDirectory)
        {
            if (!Directory.Exists(path)) return true;
        }
        else
        {
            if (!File.Exists(path)) return true;
        }

        return sendToRecycleBin
            ? TryRecycleCore(path)
            : TryPermanentDeleteCore(path, isDirectory);
    }

    /// <summary>
    /// Recycle Bin only (FOF_ALLOWUNDO). Never deletes permanently: returns false
    /// when the shell reports an error or the operation was aborted.
    /// </summary>
    private static bool TryRecycleCore(string path)
    {
        try
        {
            // SHFileOperation requires a double-null-terminated path list.
            var op = new SHFILEOPSTRUCT
            {
                wFunc = FO_DELETE,
                pFrom = path + '\0' + '\0',
                fFlags = FOF_ALLOWUNDO | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI | FOF_WANTNUKEWARNING,
            };
            return SHFileOperation(ref op) == 0 && !op.fAnyOperationsAborted;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Permanent delete (no Recycle Bin). Only reached when the caller explicitly
    /// passed <c>sendToRecycleBin: false</c>.
    /// </summary>
    private static bool TryPermanentDeleteCore(string path, bool isDirectory)
    {
        try
        {
            if (isDirectory)
                Directory.Delete(path, recursive: true);
            else
                File.Delete(path);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
