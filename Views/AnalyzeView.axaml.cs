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
using Avalonia.VisualTree;
using DiskAnalyzer.Models;
using DiskAnalyzer.Localization;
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
        SizeChanged += (_, _) => UpdateResponsiveLayout();
    }

    private bool? _compactLayout;

    /// <summary>
    /// Responsive tuning for narrow / high-DPI logical widths (e.g. 1920x1080@150% = 1280x720 DIP,
    /// 1366x768@125% = ~1093x614 DIP): tighter page margins, 2x2 stat cards, compact search box,
    /// and the redundant context path hidden (the breadcrumb already shows the full location).
    /// </summary>
    private void UpdateResponsiveLayout()
    {
        var width = Bounds.Width;
        if (width <= 0) return;
        var compact = width < 900;
        if (_compactLayout == compact) return;
        _compactLayout = compact;

        RootDock.Margin = compact ? new Thickness(14, 12, 14, 10) : new Thickness(22, 18, 22, 14);
        SearchCapsule.Width = compact ? Math.Min(240, Math.Max(160, width - 520)) : 300;
        PathContextText.IsVisible = !compact;

        var cards = new[] { StatCard0, StatCard1, StatCard2, StatCard3 };
        StatsGrid.ColumnDefinitions.Clear();
        StatsGrid.RowDefinitions.Clear();
        if (compact)
        {
            StatsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            StatsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            StatsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            StatsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            StatsGrid.ColumnSpacing = 10;
            StatsGrid.RowSpacing = 10;
            for (var i = 0; i < cards.Length; i++)
            {
                Grid.SetRow(cards[i], i / 2);
                Grid.SetColumn(cards[i], i % 2);
            }
        }
        else
        {
            for (var i = 0; i < cards.Length; i++)
                StatsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            StatsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            StatsGrid.ColumnSpacing = 12;
            StatsGrid.RowSpacing = 0;
            for (var i = 0; i < cards.Length; i++)
            {
                Grid.SetRow(cards[i], 0);
                Grid.SetColumn(cards[i], i);
            }
        }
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

    /// <summary>
    /// Keyboard operation for the folder list (rows are ListBoxItems, so arrow keys move
    /// selection natively): Enter/Space open a folder (Enter opens a file with its default
    /// app), Delete recycles the selected row, Apps / Shift+F10 opens its context menu.
    /// </summary>
    private void OnListKeyDown(object? sender, KeyEventArgs e)
    {
        if (DataContext is not MainWindowViewModel vm) return;
        var node = vm.SelectedNode;
        switch (e.Key)
        {
            case Key.Enter:
            case Key.Space:
                if (node is null) return;
                e.Handled = true;
                if (node.IsDirectory)
                {
                    if (node.IsAccessDenied)
                    {
                        if (e.Key == Key.Enter) Notify(Loc.T("此文件夹无权访问，无法打开。"));
                    }
                    else
                    {
                        vm.NavigateToNode(node);
                    }
                }
                else if (e.Key == Key.Enter)
                {
                    OpenNode(node);
                }
                return;

            case Key.Delete:
                if (node is null) return;
                e.Handled = true;
                _ = DeleteNodeAsync(node);
                return;

            case Key.Apps:
            case Key.F10 when e.KeyModifiers.HasFlag(KeyModifiers.Shift):
                if (node is null) return;
                e.Handled = true;
                OpenRowMenu(sender as ListBox, node);
                return;
        }
    }

    /// <summary>Opens the selected row's context menu at the row (for Apps / Shift+F10).</summary>
    private void OpenRowMenu(ListBox? list, FileSystemNode node)
    {
        if (node.IsSummary)
        {
            Notify(Loc.T("这是已折叠的汇总行（仅展示最大的 200 项），不对应具体文件，无法打开或删除。"));
            return;
        }
        if (list is null) return;
        list.ScrollIntoView(node);
        var container = list.ContainerFromItem(node) as Control;
        var row = container?.GetVisualDescendants().OfType<Border>()
            .FirstOrDefault(b => b.Classes.Contains("treeRow"));
        row?.ContextMenu?.Open(row);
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
        OpenNode(node);
    }

    private void OpenNode(FileSystemNode node)
    {
        if (node.IsSummary) return;
        try { Process.Start(new ProcessStartInfo(node.FullPath) { UseShellExecute = true }); }
        catch (Exception ex) { Notify(Loc.F("无法打开：{0}", ex.Message)); }
    }

    private async void OnCopyPath(object? sender, RoutedEventArgs e)
    {
        var node = NodeOf(sender);
        if (node is null) return;
        if (node.IsSummary)
        {
            // A summary row's FullPath is the containing folder, not a real item path;
            // copying it silently would mislead. Tell the user what this row is instead.
            Notify(Loc.T("这是已折叠的汇总行，不对应具体文件路径"));
            return;
        }
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is not null) await clipboard.SetTextAsync(node.FullPath);
        Notify(Loc.F("已复制路径：{0}", node.FullPath));
    }

    private async void OnDelete(object? sender, RoutedEventArgs e)
    {
        var node = NodeOf(sender);
        if (node is null) return;
        await DeleteNodeAsync(node);
    }

    private async Task DeleteNodeAsync(FileSystemNode node)
    {
        if (node.Parent is null) return; // never delete the scan root
        if (RejectSummary(node)) return;
        // Deleting while a scan is still running would make the displayed totals
        // disagree with what the scanner has already counted.
        if (DataContext is MainWindowViewModel scanningVm && scanningVm.IsScanning)
        {
            Notify(Loc.T("正在扫描中，请等待扫描结束或取消后再删除，否则统计会失真。"));
            return;
        }

        var kind = node.IsDirectory ? Loc.T("文件夹", "lower") : Loc.T("文件", "lower");
        var confirmed = await ConfirmDeleteAsync(
            Loc.T("移入回收站"),
            Loc.F("确定要将这个{0}移至回收站吗？\n\n{1}\n\n通常在回收站中可恢复；若体积超过回收站上限，Windows 会先弹出提示，确认后才会永久删除（选择“否”即取消）。", kind, node.FullPath));
        if (!confirmed) return;

        // Route through FileDeleter so deletions go to the Recycle Bin (undoable)
        // and locked/in-use files are skipped instead of throwing.
        if (!FileDeleter.TryDelete(node.FullPath, node.IsDirectory, sendToRecycleBin: true))
        {
            Notify(Loc.T("未删除：可能已取消、文件被占用、权限不足或已不存在。"));
            return;
        }

        (DataContext as MainWindowViewModel)?.RemoveNode(node);
        Notify(Loc.F("已删除：{0}", node.Name));
    }

    /// <summary>Summary ("… 其余 N 项") rows have no real target: don't offer a menu of actions that can only fail.</summary>
    private void OnRowContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        if ((sender as Control)?.DataContext is FileSystemNode { IsSummary: true })
        {
            Notify(Loc.T("这是已折叠的汇总行（仅展示最大的 200 项），不对应具体文件，无法打开或删除。"));
            e.Handled = true;
        }
    }

    /// <summary>Guard for synthetic "… 其余 N 项" rows: they have no real path and must not be acted on.</summary>
    private bool RejectSummary(FileSystemNode node)
    {
        if (!node.IsSummary) return false;
        Notify(Loc.T("这是已折叠的汇总行（… 其余 N 项），不对应真实文件，无法执行该操作；全部内容请在资源管理器中查看。"));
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
        var yes = new Button { Content = Loc.T("移入回收站"), Classes = { "primary" }, MinWidth = 104 };
        var no = new Button { Content = Loc.T("取消"), Classes = { "ghost" }, MinWidth = 80 };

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
        // Esc cancels; Enter activates whichever button has focus (focus starts on 取消).
        dialog.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Escape)
            {
                e.Handled = true;
                tcs.TrySetResult(false);
                dialog.Close();
            }
        };
        dialog.Opened += (_, _) => no.Focus();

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
