// 任务模式设置弹窗（20261230）：失败处理模式二选一——失败截止运行（默认）/ 失败继续运行
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace UiTreeMonitor.App;

/// <summary>失败模式单选弹窗：确认后由调用方写回任务字段（随任务保存落盘）。</summary>
public class FailureModeDialog : Window
{
    private readonly RadioButton _rbAbort;
    private readonly RadioButton _rbContinue;

    /// <summary>确认后的失败模式：true=失败继续运行。</summary>
    public bool FailureContinue => _rbContinue.IsChecked == true;

    public FailureModeDialog(bool failureContinue)
    {
        Title = "任务模式设置（失败处理）";
        Width = 500;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SizeToContent = SizeToContent.Height;

        _rbAbort = new RadioButton
        {
            GroupName = "m",
            Content = "失败截止运行（默认）：任一步骤失败，任务立即中止并记失败",
            IsChecked = !failureContinue,
            Margin = new Thickness(0, 0, 0, 8),
        };
        _rbContinue = new RadioButton
        {
            GroupName = "m",
            Content = "失败继续运行：失败步骤跳过，继续跑后面的步骤",
            IsChecked = failureContinue,
        };

        var hint = new TextBlock
        {
            Text = "两种模式下失败原因都记进该步骤的结果与任务错误；失败继续运行的任务结束时若仍有失败，最终状态仍记失败（如实报告）。设置随任务保存。",
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            FontSize = 11,
            Margin = new Thickness(0, 10, 0, 0),
        };

        var ok = new Button { Content = "确定", Width = 70, Padding = new Thickness(0, 5, 0, 5), IsDefault = true };
        ok.Click += (_, _) => { DialogResult = true; Close(); };
        var cancel = new Button { Content = "取消", Width = 70, Padding = new Thickness(0, 5, 0, 5), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(_rbAbort);
        root.Children.Add(_rbContinue);
        root.Children.Add(hint);
        root.Children.Add(btns);
        Content = root;
    }
}
