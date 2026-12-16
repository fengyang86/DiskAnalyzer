using Avalonia;
using Avalonia.Controls;

namespace DiskAnalyzer.Views;

/// <summary>
/// 空间方块图页面。DataContext 继承自主窗口的 MainWindowViewModel；
/// 控件通过 <c>Root="{Binding TreemapRoot}"</c> 与 <c>Tick="{Binding ScanTick}"</c> 绑定；
/// 交互（下钻 / 返回上级 / 悬停信息）全部由 TreemapControl 处理。
/// 这里仅负责页面边距在不同窗口宽度下的自适应。
/// </summary>
public partial class TreemapView : UserControl
{
    public TreemapView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateResponsiveLayout();
    }

    private bool? _compactLayout;

    private void UpdateResponsiveLayout()
    {
        var width = Bounds.Width;
        if (width <= 0) return;
        var compact = width < 900;
        if (_compactLayout == compact) return;
        _compactLayout = compact;
        Padding = compact ? new Thickness(14, 12, 14, 10) : new Thickness(22, 18, 22, 14);
    }
}