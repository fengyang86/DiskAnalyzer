using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Platform.Storage;
using DiskAnalyzer.Models.Cleaning;
using DiskAnalyzer.Services.Cleaning;
using DiskAnalyzer.ViewModels;

namespace DiskAnalyzer.Views;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;

        // Whole-window drag & drop: drop a folder to analyze it immediately.
        DragDrop.SetAllowDrop(this, true);
        AddHandler(DragDrop.DragOverEvent, OnDragOver);
        AddHandler(DragDrop.DragLeaveEvent, OnDragLeave);
        AddHandler(DragDrop.DropEvent, OnDrop);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (DataContext is MainWindowViewModel vm)
        {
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
            Title = "选择要分析的目录",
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
                    vm.ShowToast("正在扫描中，请稍候或先取消当前扫描");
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
