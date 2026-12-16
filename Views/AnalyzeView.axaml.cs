using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using DiskAnalyzer.Models;
using DiskAnalyzer.Services.Cleaning;
using DiskAnalyzer.ViewModels;

namespace DiskAnalyzer.Views;

/// <summary>
/// 空间分析页：路径胶囊 + 空状态快捷磁盘卡 + 统计卡 + 可排序/可筛选的目录浏览表。
/// </summary>
public partial class AnalyzeView : UserControl
{
    public AnalyzeView()
    {
        InitializeComponent();
    }

    /// <summary>Focus the current-directory filter box (Ctrl+F from the shell).</summary>
    public void FocusSearch()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }

    private async void OnPathKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || DataContext is not MainWindowViewModel vm) return;
        if (sender is TextBox tb && tb.Text is not null)
            vm.SelectedPath = tb.Text;
        if (vm.ScanCommand.CanExecute(null))
            await vm.ScanCommand.ExecuteAsync(null);
        e.Handled = true;
    }

    private static FileSystemNode? NodeOf(object? sender)
        => (sender as Control)?.DataContext as FileSystemNode;

    private void OnRowDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm || (sender as Control)?.DataContext is not FileSystemNode node)
            return;
        if (node.IsDirectory && !node.IsAccessDenied)
        {
            vm.NavigateToNode(node);
            e.Handled = true;
        }
    }

    private void OnOpenContaining(object? sender, RoutedEventArgs e)
    {
        var node = NodeOf(sender);
        if (node is null || RejectSummary(node)) return;
        // Reveal the item in the OS file manager.
        var path = node.FullPath;
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            // /select reveals the item inside its parent folder (works for files AND folders;
            // quoting prevents paths with spaces from being split).
            TryStart("explorer.exe", $"/select,\"{path}\"");
        else if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            TryStart("open", node.IsDirectory ? $"\"{path}\"" : $"-R \"{path}\"");
        else
            TryStart("xdg-open", $"\"{(node.IsDirectory ? path : Path.GetDirectoryName(path))}\"");
    }

    private void OnOpenItem(object? sender, RoutedEventArgs e)
    {
        var node = NodeOf(sender);
        if (node is null || RejectSummary(node)) return;
        try { Process.Start(new ProcessStartInfo(node.FullPath) { UseShellExecute = true }); }
        catch (Exception ex) { Notify($"无法打开：{ex.Message}"); }
    }

    private async void OnCopyPath(object? sender, RoutedEventArgs e)
    {
        var node = NodeOf(sender);
        if (node is null) return;
        if (node.IsSummary)
        {
            // A summary row's FullPath is the containing folder, not a real item path;
            // copying it silently would mislead. Tell the user what this row is instead.
            Notify("这是已折叠的汇总行，不对应具体文件路径");
            return;
        }
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null) await clipboard.SetTextAsync(node.FullPath);
        Notify($"已复制路径：{node.FullPath}");
    }

    private async void OnDelete(object? sender, RoutedEventArgs e)
    {
        var node = NodeOf(sender);
        if (node is null || node.Parent is null) return; // never delete the scan root
        if (RejectSummary(node)) return;
        // Deleting while a scan is still running would make the displayed totals
        // disagree with what the scanner has already counted.
        if (DataContext is MainWindowViewModel scanningVm && scanningVm.IsScanning)
        {
            Notify("正在扫描中，请等待扫描结束或取消后再删除，否则统计会失真。");
            return;
        }

        var kind = node.IsDirectory ? "文件夹" : "文件";
        var confirmed = await ConfirmDeleteAsync(
            "移入回收站",
            $"确定要将这个{kind}移至回收站吗？\n\n{node.FullPath}\n\n" +
            "通常在回收站中可恢复；若体积超过回收站上限，Windows 会先弹出提示，确认后才会永久删除（选择“否”即取消）。");
        if (!confirmed) return;

        // Route through FileDeleter so deletions go to the Recycle Bin (undoable)
        // and locked/in-use files are skipped instead of throwing.
        if (!FileDeleter.TryDelete(node.FullPath, node.IsDirectory, sendToRecycleBin: true))
        {
            Notify("未删除：可能已取消、文件被占用、权限不足或已不存在。");
            return;
        }

        (DataContext as MainWindowViewModel)?.RemoveNode(node);
        Notify($"已删除：{node.Name}");
    }

    /// <summary>Summary ("… 其余 N 项") rows have no real target: don't offer a menu of actions that can only fail.</summary>
    private void OnRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((sender as Control)?.DataContext is FileSystemNode { IsSummary: true })
        {
            Notify("这是已折叠的汇总行（仅展示最大的 200 项），不对应具体文件，无法打开或删除。");
            e.Handled = true;
        }
    }

    /// <summary>Guard for synthetic "… 其余 N 项" rows: they have no real path and must not be acted on.</summary>
    private bool RejectSummary(FileSystemNode node)
    {
        if (!node.IsSummary) return false;
        Notify("这是已折叠的汇总行（… 其余 N 项），不对应真实文件，无法执行该操作；全部内容请在资源管理器中查看。");
        return true;
    }

    private static void TryStart(string file, string args)
    {
        try { Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true }); }
        catch { /* ignore launcher failures */ }
    }

    private void Notify(string message)
    {
        if (DataContext is MainWindowViewModel vm) vm.ShowToast(message);
    }

    private Task<bool> ConfirmDeleteAsync(string title, string message)
    {
        var yes = new Button { Content = "移入回收站", Classes = { "primary" }, MinWidth = 104 };
        var no = new Button { Content = "取消", Classes = { "ghost" }, MinWidth = 80 };

        var dialog = new Window
        {
            Title = title,
            Width = 480,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            CanResize = false,
            Background = (IBrush?)Application.Current?.FindResource("WindowBackdropBrush") ?? Brushes.Black,
            Content = new StackPanel
            {
                Margin = new Thickness(22),
                Spacing = 18,
                Children =
                {
                    new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, FontSize = 13 },
                    new StackPanel
                    {
                        Orientation = Orientation.Horizontal,
                        HorizontalAlignment = HorizontalAlignment.Right,
                        Spacing = 8,
                        Children = { no, yes }
                    }
                }
            }
        };

        var tcs = new TaskCompletionSource<bool>();
        yes.Click += (_, _) => { tcs.TrySetResult(true); dialog.Close(); };
        no.Click += (_, _) => { tcs.TrySetResult(false); dialog.Close(); };
        dialog.Closed += (_, _) => tcs.TrySetResult(false);

        var owner = TopLevel.GetTopLevel(this) as Window;
        if (owner is null)
        {
            tcs.TrySetResult(false);
            return tcs.Task;
        }
        _ = dialog.ShowDialog(owner);
        return tcs.Task;
    }
}
