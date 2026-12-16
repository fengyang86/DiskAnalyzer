using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Localization;
using DiskAnalyzer.Services.Cleaning;
using DiskAnalyzer.ViewModels;

namespace DiskAnalyzer.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Opened += OnWindowOpened;
        SizeChanged += (_, _) => UpdateResponsiveLayout();

        // Whole-window drag & drop: drop a folder to analyze it immediately.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    // ------------------------------------------------------- adaptive layout

    private void OnWindowOpened(object? sender, EventArgs e)
    {
        ClampToWorkingArea();
        UpdateResponsiveLayout();
    }

    /// <summary>
    /// Keeps the initial window inside the current screen's working area (logical/DIP units).
    /// Important for small or high-DPI displays where 1200x780 would overflow the desktop
    /// (e.g. 1920x1080 at 150% = 1280x~680 DIPs, 1366x768 at 125% = ~1093x~590 DIPs).
    /// </summary>
    private void ClampToWorkingArea()
    {
        try
        {
            var screen = Screens.ScreenFromWindow(this) ?? Screens.Primary;
            if (screen is null) return;
            var scaling = screen.Scaling > 0 ? screen.Scaling : 1.0;
            var wa = screen.WorkingArea;
            var maxW = Math.Max(MinWidth, wa.Width / scaling - 24);
            var maxH = Math.Max(MinHeight, wa.Height / scaling - 24);
            if (Width > maxW) Width = maxW;
            if (Height > maxH) Height = maxH;
            var pxW = (int)Math.Round(Width * scaling);
            var pxH = (int)Math.Round(Height * scaling);
            Position = new PixelPoint(
                wa.X + Math.Max(0, (wa.Width - pxW) / 2),
                wa.Y + Math.Max(0, (wa.Height - pxH) / 2));
        }
        catch
        {
            // Screen queries are best-effort; fall back to the OS-chosen placement.
        }
    }

    /// <summary>Switches the sidebar to an icon rail when the window is narrow (high DPI / small screen / portrait).</summary>
    private void UpdateResponsiveLayout()
    {
        var width = Bounds.Width;
        if (width <= 0) return;
        // Keep the full sidebar at the default 1200px window; collapse to the icon rail below 1160px
        // (1366×768@125% ≈ 1093 DIP, 1920×1080@150% = 1280 DIP keeps the full rail).
        var compact = width < 1160;
        if (RootGrid.Classes.Contains("compact") == compact) return;
        RootGrid.Classes.Set("compact", compact);
        RootGrid.ColumnDefinitions[0].Width = new GridLength(compact ? 64 : 212);
        if (DataContext is MainWindowViewModel vm) vm.IsCompactLayout = compact;
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            vm.IsCompactLayout = Bounds.Width > 0 && Bounds.Width < 1160;
            vm.FolderPickerAsync = PickFolderAsync;
            vm.Clean.ConfirmCleanAsync = ShowConfirmAsync;
            vm.Clean.ShowReportAsync = ShowReportAsync;
        }
    }

    // ------------------------------------------------------------- dialogs

    /// <summary>清理前确认页：返回用户是否确认。</summary>
    private async Task<bool> ShowConfirmAsync(IReadOnlyList<ICleaner> selected)
    {
        var dlg = new CleanConfirmView(new CleanConfirmViewModel(selected));
        return await dlg.ShowDialog<bool>(this);
    }

    /// <summary>清理完成后的报告页。</summary>
    private async Task ShowReportAsync(CleanResult result)
    {
        // Retry successes inside the report free additional bytes; feed them back to the
        // cumulative "已释放" counter on the clean page.
        var reportVm = new CleaningReportViewModel(result, freed =>
        {
            if (DataContext is MainWindowViewModel vm) vm.Clean.TotalFreed += freed;
        });
        var dlg = new CleaningReportView(reportVm);
        await dlg.ShowDialog(this);
    }

    private async Task<string?> PickFolderAsync()
    {
        var folders = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = Loc.T("选择要分析的目录"),
            AllowMultiple = false
        });
        return folders.FirstOrDefault()?.TryGetLocalPath();
    }

    // ---------------------------------------------------------- drag & drop

    private void OnDragOver(object? sender, DragEventArgs e)
    {
        if (e.DataTransfer.Contains(DataFormat.File))
        {
            e.DragEffects = DragDropEffects.Copy;
            if (DataContext is MainWindowViewModel vm) vm.IsDragOver = true;
        }
        else
        {
            e.DragEffects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnDragLeave(object? sender, DragEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) vm.IsDragOver = false;
    }

    private async void OnDrop(object? sender, DragEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm) vm.IsDragOver = false;
        e.Handled = true;

        var files = e.DataTransfer.TryGetFiles();
        if (files is null) return;
        foreach (var f in files)
        {
            var path = f.TryGetLocalPath();
            if (!string.IsNullOrEmpty(path))
            {
                if (DataContext is MainWindowViewModel target)
                    await target.AnalyzeDroppedPathAsync(path);
                break;
            }
        }
    }

    // -------------------------------------------------------------- keys

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
            // F5 is context-aware: re-scan the current page's data instead of always
            // starting a disk scan in the background (which had no visible feedback on
            // the Clean / Assistant pages).
            if (e.Key == Key.F5 && e.KeyModifiers == KeyModifiers.None)
            {
                if ((vm.IsAnalyzePage || vm.ActivePage == AppPage.Treemap) && vm.ScanCommand.CanExecute(null))
                {
                    _ = vm.ScanCommand.ExecuteAsync(null);
                    e.Handled = true;
                    return;
                }
                if (vm.ActivePage == AppPage.Clean && vm.Clean.ScanCommand.CanExecute(null))
                {
                    _ = vm.Clean.ScanCommand.ExecuteAsync(null);
                    e.Handled = true;
                    return;
                }
                if (vm.ActivePage is AppPage.Analyze or AppPage.Treemap or AppPage.Clean && vm.IsScanning)
                {
            vm.ShowToast(Loc.T("正在扫描中，请稍候或先取消当前扫描"));
                    e.Handled = true;
                    return;
                }
            }

            // Ctrl+F focuses the current-directory filter on the analysis page.
            if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
            {
                if (vm.IsAnalyzePage)
                {
                    AnalyzePage.FocusSearch();
                    e.Handled = true;
                    return;
                }
            }

            // Backspace / Alt+Up navigates to the parent folder (unless typing).
            if (e.Source is not TextBox)
            {
                var navUp = e.Key == Key.Back || (e.Key == Key.Up && e.KeyModifiers == KeyModifiers.Alt);
                if (navUp && vm.IsAnalyzePage && vm.GoUpCommand.CanExecute(null))
                {
                    vm.GoUpCommand.Execute(null);
                    e.Handled = true;
                    return;
                }
            }
        }
        base.OnKeyDown(e);
    }
}
