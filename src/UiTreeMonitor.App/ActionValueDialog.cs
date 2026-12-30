// 动作文本参数编辑弹窗（20261230 插入值）：编辑动作步骤的首个字符串参数（键入 SetValue 的写入值等），
// 文本框右键可插入 {变量}——运行期动作字符串参数自动做变量替换（引擎既有通道，无新机制）
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using UiTreeMonitor.Core.Models;

namespace UiTreeMonitor.App;

/// <summary>动作文本参数编辑弹窗：改写一个字符串参数，右键菜单插入任务变量引用（{名}）。</summary>
public class ActionValueDialog : Window
{
    private readonly TextBox _txt;

    /// <summary>确认后的参数新值。</summary>
    public string ValueText => _txt.Text;

    /// <summary>动作参数入口（20261230 插入值）：取动作首个字符串参数为初始值。</summary>
    public ActionValueDialog(ActionRecord action, int paramIndex, IReadOnlyList<TaskVariable>? taskVars)
        : this($"动作：{action.PatternName}.{action.MethodName}",
              action.Parameters is { Length: var len } && len > paramIndex && action.Parameters[paramIndex] is string s ? s : "",
              taskVars)
    { }

    /// <summary>通用入口：subject=说明行（步骤名/字段名），initialText=初始文本（20261230 扩展：截图步骤的文件名等）。</summary>
    public ActionValueDialog(string subject, string initialText, IReadOnlyList<TaskVariable>? taskVars)
    {
        Title = "编辑文本参数（可引用 {变量}）";
        Width = 540;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        SizeToContent = SizeToContent.Height;

        var info = new TextBlock
        {
            Text = subject,
            Margin = new Thickness(0, 0, 0, 8),
            TextWrapping = TextWrapping.Wrap,
            FontWeight = FontWeights.Bold,
        };
        _txt = new TextBox
        {
            Text = initialText,
            TextWrapping = TextWrapping.Wrap,
            VerticalContentAlignment = VerticalAlignment.Center,
            Padding = new Thickness(4),
        };
        _txt.ContextMenu = BuildVarMenu(taskVars);

        var hint = new TextBlock
        {
            Text = "右键文本框 → 插入任务变量（{名}）；运行到此步会把 {名} 替换为变量当前值后执行动作",
            Margin = new Thickness(0, 8, 0, 0),
            TextWrapping = TextWrapping.Wrap,
            Foreground = Brushes.Gray,
            FontSize = 11,
        };

        var ok = new Button { Content = "确定", Width = 70, Padding = new Thickness(0, 5, 0, 5), IsDefault = true };
        ok.Click += (_, _) => { DialogResult = true; Close(); };
        var cancel = new Button { Content = "取消", Width = 70, Padding = new Thickness(0, 5, 0, 5), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(16) };
        root.Children.Add(info);
        root.Children.Add(_txt);
        root.Children.Add(hint);
        root.Children.Add(btns);
        Content = root;
    }

    /// <summary>右键菜单：每个任务变量一项（带初值说明），点选即插到光标处。</summary>
    private ContextMenu BuildVarMenu(IReadOnlyList<TaskVariable>? taskVars)
    {
        var menu = new ContextMenu();
        if (taskVars is { Count: > 0 })
        {
            foreach (var v in taskVars)
            {
                var refText = "{" + v.Name + "}";
                var item = new MenuItem { Header = $"插入 {refText}" + (string.IsNullOrEmpty(v.DefaultValue) ? "" : $"（初值 {v.DefaultValue}）") };
                item.Click += (_, _) => InsertAtCaret(refText);
                menu.Items.Add(item);
            }
        }
        else
        {
            menu.Items.Add(new MenuItem { Header = "（任务未声明变量——可在任务变量列表添加）", IsEnabled = false });
        }
        return menu;
    }

    private void InsertAtCaret(string text)
    {
        var ins = _txt.CaretIndex;
        _txt.Text = _txt.Text.Insert(ins, text);
        _txt.CaretIndex = ins + text.Length;
        _txt.Focus();
    }
}
