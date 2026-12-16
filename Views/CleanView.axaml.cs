using Avalonia.Controls;

namespace DiskAnalyzer.Views;

/// <summary>
/// 垃圾清理页。交互全部通过 CleanViewModel / CleanerRow 的命令与绑定完成；
/// 规则卡片的展开按钮使用 CleanerRow.ToggleDetailsCommand（Button 会处理点击，
/// 不会触发外层 CheckBox 的勾选切换），因此这里不需要额外的事件处理器。
/// </summary>
public partial class CleanView : UserControl
{
    public CleanView()
    {
        InitializeComponent();
    }
}