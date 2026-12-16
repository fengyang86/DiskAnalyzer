using System;
using Avalonia;
using Avalonia.Controls;

namespace DiskAnalyzer.Views;

/// <summary>
/// 垃圾清理页。交互全部通过 CleanViewModel / CleanerRow 的命令与绑定完成；
/// 规则卡片的展开按钮使用 CleanerRow.ToggleDetailsCommand（Button 会处理点击，
/// 不会触发外层 CheckBox 的勾选切换），因此这里不需要额外的事件处理器。
/// 仅额外处理响应式布局（窄窗口 / 高缩放下的 2x2 统计卡与紧凑分类栏）。
/// </summary>
public partial class CleanView : UserControl
{
    public CleanView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
    }

    private bool? _compactLayout;

    private void UpdateResponsiveLayout()
    {
        var width = Bounds.Width;
        if (width <= 0) return;
        var compact = width < 940;
        if (_compactLayout == compact) return;
        _compactLayout = compact;

        RootGrid.Margin = compact ? new Thickness(14, 12, 14, 10) : new Thickness(22, 18, 22, 14);
        BodyGrid.ColumnDefinitions[0].Width = new GridLength(compact ? 150 : 190);
        BodyGrid.ColumnSpacing = compact ? 10 : 14;
        CleanSearchCapsule.Width = compact ? Math.Min(230, Math.Max(150, width - 560)) : 300;

        // Header: keep title + actions on one line when wide; move the action buttons onto
        // their own row when narrow so long localized labels never collide with the title.
        HeaderGrid.RowDefinitions.Clear();
        if (compact)
        {
            HeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            HeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            HeaderGrid.RowSpacing = 8;
            Grid.SetRow(HeaderActions, 1);
            Grid.SetColumn(HeaderActions, 0);
            Grid.SetColumnSpan(HeaderActions, 2);
            HeaderActions.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
            HeaderActions.Margin = new Thickness(0, 0, 0, 0);
        }
        else
        {
            HeaderGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            HeaderGrid.RowSpacing = 0;
            Grid.SetRow(HeaderActions, 0);
            Grid.SetColumn(HeaderActions, 1);
            Grid.SetColumnSpan(HeaderActions, 1);
            HeaderActions.HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right;
        }

        var cards = new[] { CleanStatCard0, CleanStatCard1, CleanStatCard2, CleanStatCard3 };
        CleanStatsGrid.ColumnDefinitions.Clear();
        CleanStatsGrid.RowDefinitions.Clear();
        if (compact)
        {
            CleanStatsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            CleanStatsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            CleanStatsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            CleanStatsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            CleanStatsGrid.ColumnSpacing = 10;
            CleanStatsGrid.RowSpacing = 10;
            for (var i = 0; i < cards.Length; i++)
            {
                Grid.SetRow(cards[i], i / 2);
                Grid.SetColumn(cards[i], i % 2);
            }
        }
        else
        {
            for (var i = 0; i < cards.Length; i++)
                CleanStatsGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            CleanStatsGrid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            CleanStatsGrid.ColumnSpacing = 10;
            CleanStatsGrid.RowSpacing = 0;
            for (var i = 0; i < cards.Length; i++)
            {
                Grid.SetRow(cards[i], 0);
                Grid.SetColumn(cards[i], i);
            }
        }
    }
}
