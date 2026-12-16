using Avalonia.Controls;

namespace DiskAnalyzer.Views;

/// <summary>
/// 空间方块图页面。DataContext 继承自宿主的 MainWindowViewModel：
/// 控件通过 <c>Root="{Binding TreemapRoot}"</c> 与 <c>Tick="{Binding ScanTick}"</c> 绑定，
/// 页面本身不需要额外代码；交互（下钻 / 返回上级 / 悬停信息）全部由 TreemapControl 处理。
/// </summary>
public partial class TreemapView : UserControl
{
    public TreemapView()
    {
        InitializeComponent();
    }
}