param(
    [string]$OutDir = "obj\shots",
    [string]$Exe = "bin\Release\net10.0-windows\DiskAnalyzer.exe",
    [string]$Pages = "Analyze,Clean,Assistant,Treemap",
    [string]$Sizes = "1904x1000,1600x900,1366x700,1280x680,1093x600,960x580,900x800,1500x640"
)
# QA helper: launches DiskAnalyzer with DISKANALYZER_START_PAGE, resizes the window to exact client
# (sidebar collapses to an icon rail below 1160px client width).
# sizes and captures it with PrintWindow (background-safe: no foreground activation / mouse / keys).
Add-Type -AssemblyName System.Windows.Forms
Add-Type -AssemblyName System.Drawing
Add-Type @"
using System;
using System.Runtime.InteropServices;
public static class QaWin2 {
  [StructLayout(LayoutKind.Sequential)] public struct RECT { public int Left, Top, Right, Bottom; }
  [DllImport("user32.dll")] public static extern bool MoveWindow(IntPtr h, int x, int y, int w, int hh, bool repaint);
  [DllImport("user32.dll")] public static extern bool ShowWindow(IntPtr h, int cmd);
  [DllImport("user32.dll")] public static extern bool GetWindowRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool GetClientRect(IntPtr h, out RECT r);
  [DllImport("user32.dll")] public static extern bool PrintWindow(IntPtr hwnd, IntPtr hdcBlt, uint flags);
}
"@
New-Item -ItemType Directory -Force -Path $OutDir | Out-Null
$sizeList = @()
foreach ($item in $Sizes.Split(',')) {
    $p = $item.Trim().Split('x')
    if ($p.Length -eq 2) { $sizeList += ,@([int]$p[0], [int]$p[1]) }
}

foreach ($s in $sizeList) {
    $cw = $s[0]; $ch = $s[1]
    foreach ($page in $Pages.Split(',')) {
        $page = $page.Trim()
        Get-Process DiskAnalyzer -ErrorAction SilentlyContinue | ForEach-Object { try { $_.Kill() } catch {} }
        Start-Sleep -Milliseconds 300
        $env:DISKANALYZER_START_PAGE = $page
        $p = Start-Process -FilePath $Exe -PassThru
        Remove-Item Env:DISKANALYZER_START_PAGE -ErrorAction SilentlyContinue
        # Wait for the main window.
        $h = [IntPtr]::Zero
        for ($i = 0; $i -lt 40 -and $h -eq [IntPtr]::Zero; $i++) {
            Start-Sleep -Milliseconds 150
            $p.Refresh(); $h = $p.MainWindowHandle
        }
        if ($h -eq [IntPtr]::Zero) { Write-Host "no window for $page"; continue }
        [QaWin2]::ShowWindow($h, 9) | Out-Null
        [QaWin2]::MoveWindow($h, 0, 0, $cw + 16, $ch + 39, $true) | Out-Null
        Start-Sleep -Milliseconds 700
        $rc = New-Object QaWin2+RECT
        [QaWin2]::GetWindowRect($h, [ref]$rc) | Out-Null
        $w = [Math]::Max(1, $rc.Right - $rc.Left); $hh = [Math]::Max(1, $rc.Bottom - $rc.Top)
        $bmp = New-Object System.Drawing.Bitmap $w, $hh
        $g = [System.Drawing.Graphics]::FromImage($bmp)
        $hdc = $g.GetHdc()
        $ok = [QaWin2]::PrintWindow($h, $hdc, 2)
        $g.ReleaseHdc($hdc)
        $name = ($page.ToLower()) + "-${cw}x${ch}"
        $bmp.Save((Join-Path $OutDir "$name.png"), [System.Drawing.Imaging.ImageFormat]::Png)
        $g.Dispose(); $bmp.Dispose()
        Write-Host "shot $name (${w}x${hh}) printWindow=$ok"
        try { $p.Kill() } catch {}
        Start-Sleep -Milliseconds 250
    }
}
Write-Host "done"
