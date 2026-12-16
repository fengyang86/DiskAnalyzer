using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using DiskAnalyzer.ViewModels;

namespace DiskAnalyzer.Views;

/// <summary>清理前确认窗口：ShowDialog&lt;bool&gt; 返回用户是否确认清理。</summary>
public partial class CleanConfirmView : Window
{
    public CleanConfirmView()
    {
        InitializeComponent();
    }

    public CleanConfirmView(CleanConfirmViewModel vm) : this()
    {
        DataContext = vm;
    }

    /// <summary>Esc 等同取消，不改变确认结果语义（仍返回 false）。</summary>
    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Close(false);
            return;
        }
        base.OnKeyDown(e);
    }

    private void OnCancel(object? sender, RoutedEventArgs e) => Close(false);

    private void OnConfirm(object? sender, RoutedEventArgs e) => Close(true);
}