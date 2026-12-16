using System;
using System.Runtime.InteropServices;
using System.Text;

namespace DiskAnalyzer.Cli;

/// <summary>
/// 本项目是 WinExe（GUI 子系统），从控制台启动 CLI 时需主动附加到父进程控制台，
/// 否则 stdout 不可用。输出被重定向（管道/文件）时无需附加，直接写标准输出即可。
/// </summary>
internal static class ConsoleBridge
{
    private const int ATTACH_PARENT_PROCESS = -1;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    public static void EnsureAttached()
    {
        try
        {
            if (!Console.IsOutputRedirected)
                AttachConsole(ATTACH_PARENT_PROCESS);
            Console.OutputEncoding = new UTF8Encoding(false);
        }
        catch
        {
            // 无控制台或已重定向：忽略，输出仍可通过重定向工作。
        }
    }
}
