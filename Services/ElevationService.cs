using System;
using System.Diagnostics;
using System.Runtime.Versioning;
using System.Security.Principal;

namespace DiskAnalyzer.Services;

/// <summary>
/// Detects whether the process is running elevated, and can re-launch the
/// current executable with admin rights (UAC prompt) passing through the
/// command line so the relaunched instance knows it was elevated.
/// </summary>
[SupportedOSPlatform("windows")]
public static class ElevationService
{
    public static bool IsRunningAsAdministrator()
    {
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            var principal = new WindowsPrincipal(identity);
            return principal.IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    /// <summary>Re-launch the current process elevated. Returns false if the
    /// user declined the UAC prompt or an error occurred.</summary>
    public static bool RelaunchElevated()
    {
        try
        {
            var exePath = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exePath)) return false;
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                UseShellExecute = true,
                Verb = "runas",
            };
            Process.Start(startInfo);
            return true;
        }
        catch { return false; }   // user cancelled UAC
    }
}
