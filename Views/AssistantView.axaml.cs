using System;
using System.Collections.Specialized;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using DiskAnalyzer.ViewModels;

namespace DiskAnalyzer.Views;

/// <summary>
/// 「AI 诊断助手」页面：只读 copilot。
/// 视图只负责两件纯 UI 的事：回车发送、新消息到达时滚动到底部；所有逻辑都在 AssistantViewModel。
/// DataContext 由外壳设置为 AssistantViewModel（见 MainWindow.axaml）。
/// </summary>
public partial class AssistantView : UserControl
{
    private AssistantViewModel? _vm;

    public AssistantView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        SizeChanged += (_, _) => UpdateResponsiveLayout();
    }

    private bool? _compactLayout;

    /// <summary>Responsive page margins + header actions moved below the title when narrow.</summary>
    private void UpdateResponsiveLayout()
    {
        var width = Bounds.Width;
        if (width <= 0) return;
        var compact = width < 860;
        if (_compactLayout == compact) return;
        _compactLayout = compact;

        RootGrid.Margin = compact ? new Thickness(14, 12, 14, 10) : new Thickness(22, 18, 22, 14);
        HeaderGrid.RowDefinitions.Clear();
        HeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        if (compact)
        {
            HeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            HeaderGrid.RowSpacing = 8;
            Grid.SetRow(HeaderActions, 1);
            Grid.SetColumn(HeaderActions, 0);
            Grid.SetColumnSpan(HeaderActions, 2);
            HeaderActions.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left;
        }
        else
        {
            HeaderGrid.RowSpacing = 0;
            Grid.SetRow(HeaderActions, 0);
            Grid.SetColumn(HeaderActions, 1);
            Grid.SetColumnSpan(HeaderActions, 1);
            HeaderActions.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_vm is not null) _vm.Messages.CollectionChanged -= OnMessagesChanged;
        _vm = DataContext as AssistantViewModel;
        if (_vm is not null) _vm.Messages.CollectionChanged += OnMessagesChanged;
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add) return;
        // 等布局更新后再滚动，确保新气泡高度已经计算完成。
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                ChatScroll.ScrollToEnd();
            }
            catch
            {
                // 视图尚未完成布局时忽略；不影响任何功能。
            }
        }, DispatcherPriority.Background);
    }

    private void OnInputKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        if (_vm is null) return;
        if (_vm.SendCommand.CanExecute(null))
            _vm.SendCommand.Execute(null);
    }
}
