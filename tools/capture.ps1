param(
    [string]$Out = "docs/screenshots/shot.png",
    [string]$ProcessName = "DiskAnalyzer",
    [string]$Title = "",
    [string]$Keys = "",
    [int]$WaitMs = 1500,
    [int]$AfterKeysMs = 900,
    [switch]$FullScreen
)

Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing

Add-Type @"
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;
public static class Win32Cap
{
    [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
    public delegate bool EnumProc(IntPtr hWnd, IntPtr lParam);
    [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr hWnd, out RECT rect);
    [DllImport("user32.dll")] public static extern bool SetForegroundWindow(IntPtr hWnd);
    [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);
    [DllImport("user32.dll")] public static extern bool IsWindowVisible(IntPtr hWnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] public static extern int GetWindowText(IntPtr hWnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] public static extern bool EnumWindows(EnumProc cb, IntPtr lParam);
    [DllImport("user32.dll")] public static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);

    public static List<Tuple<IntPtr, string>> WindowsOf(uint pid)
    {
        var list = new List<Tuple<IntPtr, string>>();
        EnumWindows((h, l) =>
        {
            uint p; GetWindowThreadProcessId(h, out p);
            if (p == pid && IsWindowVisible(h))
            {
                var sb = new StringBuilder(256);
                GetWindowText(h, sb, 256);
                if (sb.Length > 0) list.Add(Tuple.Create(h, sb.ToString()));
            }
            return true;
        }, IntPtr.Zero);
        return list;
    }
}
"@

$proc = Get-Process -Name $ProcessName -ErrorAction SilentlyContinue | Where-Object { $_.MainWindowHandle -ne 0 } | Select-Object -First 1
if (-not $proc) { Write-Host "no DiskAnalyzer window"; exit 1 }

$h = [IntPtr]::Zero
if ($Title) {
    foreach ($w in [Win32Cap]::WindowsOf([uint32]$proc.Id)) {
        if ($w.Item2 -like "*$Title*") { $h = $w.Item1; break }
    }
} else {
    $h = $proc.MainWindowHandle
}
if ($h -eq [IntPtr]::Zero) { Write-Host "window not found (title=$Title)"; exit 1 }

if ($Keys) {
    [Win32Cap]::ShowWindow($h, 9) | Out-Null
    [Win32Cap]::SetForegroundWindow($h) | Out-Null
    Start-Sleep -Milliseconds 400
    [System.Windows.Forms.SendKeys]::SendWait($Keys)
    Start-Sleep -Milliseconds $AfterKeysMs
}
Start-Sleep -Milliseconds $WaitMs
[Win32Cap]::SetForegroundWindow($h) | Out-Null
Start-Sleep -Milliseconds 200

$bounds = [System.Windows.Forms.Screen]::PrimaryScreen.Bounds
$rect = New-Object Win32Cap+RECT
$ok = [Win32Cap]::GetWindowRect($h, [ref]$rect)
$gw = $rect.Right - $rect.Left
$gh = $rect.Bottom - $rect.Top
Write-Host "window rect: $($rect.Left),$($rect.Top) ${gw}x${gh}"
if ($FullScreen -or -not $ok -or $gw -le 0 -or $gh -le 0 -or $gw -gt $bounds.Width -or $gh -gt $bounds.Height) {
    $x = 0; $y = 0; $w = $bounds.Width; $hgt = $bounds.Height
} else {
    $x = $rect.Left; $y = $rect.Top; $w = $gw; $hgt = $gh
}

$bmp = New-Object System.Drawing.Bitmap $w, $hgt
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($x, $y, 0, 0, (New-Object System.Drawing.Size $w, $hgt))
$full = Join-Path (Get-Location) $Out
New-Item -ItemType Directory -Force -Path (Split-Path $full) | Out-Null
$bmp.Save($full, [System.Drawing.Imaging.ImageFormat]::Png)
$g.Dispose(); $bmp.Dispose()
Write-Host "saved $full"
