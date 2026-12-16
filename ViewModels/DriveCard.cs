using System;
using System.IO;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskAnalyzer.Services;
using DiskAnalyzer.Localization;

namespace DiskAnalyzer.ViewModels;

/// <summary>
/// Quick-start card shown on the analysis empty state: one ready drive with
/// capacity / usage. Clicking the card starts scanning that drive.
/// </summary>
public sealed partial class DriveCard : ObservableObject
{
    private readonly Action<string> _onAnalyze;

    public string Root { get; }
    public string Label { get; }
    public string VolumeName { get; }
    public long TotalBytes { get; }
    public long FreeBytes { get; }
    public long UsedBytes { get; }
    public double UsagePercent { get; }

    public bool IsHigh => UsagePercent >= 75;
    public bool IsCritical => UsagePercent >= 90;
    public string UsedText => SizeFormatter.Format(UsedBytes);
    public string TotalText => SizeFormatter.Format(TotalBytes);
    public string FreeText => Loc.F("可用 {0}", SizeFormatter.Format(FreeBytes));
    public string UsageText => $"{UsagePercent:0}%";
    public string UsageDetail => $"{UsedText} / {TotalText}";

    private static readonly IBrush UsageCyan = new SolidColorBrush(Color.Parse("#22D3EE"));
    private static readonly IBrush UsageAmber = new SolidColorBrush(Color.Parse("#F5B83D"));
    private static readonly IBrush UsageRed = new SolidColorBrush(Color.Parse("#F87171"));
    public IBrush UsageBrush => IsCritical ? UsageRed : (IsHigh ? UsageAmber : UsageCyan);

    public DriveCard(DriveInfo drive, Action<string> onAnalyze)
    {
        _onAnalyze = onAnalyze;
        Root = drive.RootDirectory.FullName;
        Label = drive.Name.TrimEnd('\\', '/');
        VolumeName = SafeVolumeName(drive);
        TotalBytes = drive.TotalSize;
        FreeBytes = drive.TotalFreeSpace;
        UsedBytes = Math.Max(0, TotalBytes - FreeBytes);
        UsagePercent = TotalBytes > 0 ? (double)UsedBytes / TotalBytes * 100.0 : 0;
    }

    private static string SafeVolumeName(DriveInfo drive)
    {
        try { return drive.VolumeLabel ?? ""; }
        catch { return ""; }
    }

    [RelayCommand]
    private void Analyze() => _onAnalyze(Root);
}

/// <summary>Compact drive chip in the analysis page header (click to scan that drive).</summary>
public sealed partial class DriveOption : ObservableObject
{
    private readonly Action<string> _onSelect;

    public string Root { get; }
    public string Label { get; }
    public string UsageText { get; }

    public DriveOption(DriveInfo drive, Action<string> onSelect)
    {
        _onSelect = onSelect;
        Root = drive.RootDirectory.FullName;
        Label = drive.Name.TrimEnd('\\', '/');
        try
        {
            var used = Math.Max(0, drive.TotalSize - drive.TotalFreeSpace);
            UsageText = drive.TotalSize > 0 ? $"{used * 100.0 / drive.TotalSize:0}%" : "";
        }
        catch { UsageText = ""; }
    }

    [RelayCommand]
    private void Select() => _onSelect(Root);
}
