using System;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Services;
using DiskAnalyzer.ViewModels;

namespace DiskAnalyzer.Views;

/// <summary>清理报告窗口：释放统计 + 失败明细（可重试 / 提权重启）。</summary>
public partial class CleaningReportView : Window
{
    public CleaningReportView()
    {
        InitializeComponent();
    }

    public CleaningReportView(CleaningReportViewModel vm) : this()
    {
        DataContext = vm;
    }

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        // Clamp the report dialog to the current screen's working area (high-DPI/small screens).
        try
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen is null) return;
            var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
            var maxW = Math.Max(MinWidth, screen.WorkingArea.Width / scaling - 40);
            var maxH = Math.Max(MinHeight, screen.WorkingArea.Height / scaling - 40);
            Width = Math.Min(Width, maxW);
            Height = Math.Min(Height, maxH);
        }
        catch { /* best effort */ }
    }

    /// <summary>Esc 关闭报告窗口。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close();
            return;
        }
        base.OnKeyDown(e);
    }

    private void OnClose(object? sender, RoutedEventArgs e) => Close();

    /// <summary>复制失败项路径到剪贴板，并短暂给出"已复制"反馈。</summary>
    private async void OnCopyPath(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { DataContext: string path } button) return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null) return;
        try
        {
            await clipboard.SetTextAsync(path);
        }
        catch
        {
            return; // 剪贴板不可用时静默失败，不影响报告查看
        }

        button.Classes.Add("copied");
        ToolTip.SetTip(button, Loc.T("已复制"));
        await Task.Delay(1200);
        button.Classes.Remove("copied");
        ToolTip.SetTip(button, Loc.T("复制路径"));
    }

    private void OnRestartElevated(object? sender, RoutedEventArgs e)
    {
        if (ElevationService.RelaunchElevated()) Environment.Exit(0);
    }
}
