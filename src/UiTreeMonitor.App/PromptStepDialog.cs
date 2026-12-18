// 弹窗步骤的模态交互窗（录制任务 prompt 步骤）：确定 / 是·否 / 输入文本·数值 四种模式
// ShowDialog() 阻塞回放线程（经 Dispatcher.Invoke 调度到主线程），应答经 Answer 属性带回
using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;

namespace UiTreeMonitor.App;

/// <summary>用户应答弹窗：按 PromptMode 渲染按钮/输入区，ShowDialog 后读 Answer。</summary>
public sealed class PromptStepDialog : Window
{
    private readonly TextBox _input;
    private readonly PromptAnswer? _yesNo; // yes/no 按钮各自的应答（ok/text/number 模式为 null）
    private readonly TextBlock _error;
    private readonly string _mode;

    /// <summary>用户应答（ShowDialog 返回后读取；未点击任何按钮=取消）。</summary>
    public PromptAnswer Answer { get; private set; } = PromptAnswer.Cancel();

    public PromptStepDialog(StepNode node, string taskName)
    {
        _mode = node.PromptMode;
        Title = string.IsNullOrEmpty(node.PromptTitle) ? taskName : node.PromptTitle;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 420;
        WindowStyle = WindowStyle.ToolWindow;
        Topmost = true;

        var root = new StackPanel { Margin = new Thickness(14) };

        if (!string.IsNullOrEmpty(node.PromptText))
            root.Children.Add(new TextBlock
            {
                Text = node.PromptText,
                TextWrapping = TextWrapping.Wrap,
                FontSize = 13,
                Margin = new Thickness(0, 0, 0, 10),
            });

        _input = new TextBox { Padding = new Thickness(3), Margin = new Thickness(0, 0, 0, 4), Text = node.PromptDefault };
        _error = new TextBlock { Foreground = Brushes.Red, FontSize = 11, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 4) };

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        Button Mk(string content, RoutedEventHandler onClick, bool isDefault = false) => new()
        {
            Content = content,
            Width = 72,
            Padding = new Thickness(0, 4, 0, 4),
            Margin = new Thickness(8, 0, 0, 0),
            IsDefault = isDefault,
        };
        var isInputMode = _mode is PromptModes.Text or PromptModes.Number;

        if (_mode == PromptModes.YesNo)
        {
            var yes = new PromptAnswer(true, null);
            var no = new PromptAnswer(false, null);
            _yesNo = yes;
            var btnYes = Mk("是", (_, _) => { Answer = yes; DialogResult = true; Close(); }, isDefault: true);
            var btnNo = Mk("否", (_, _) => { Answer = no; DialogResult = true; Close(); });
            buttons.Children.Add(btnYes);
            buttons.Children.Add(btnNo);
        }
        else
        {
            var btnOk = Mk("确定", (_, _) => OnConfirm(), isDefault: true);
            var btnCancel = Mk("取消", (_, _) => Close());
            btnCancel.IsCancel = true;
            buttons.Children.Add(btnOk);
            buttons.Children.Add(btnCancel);
        }

        if (isInputMode)
        {
            root.Children.Add(new TextBlock
            {
                Text = _mode == PromptModes.Number ? "请输入数值：" : "请输入：",
                FontWeight = FontWeights.Bold,
                FontSize = 12,
                Margin = new Thickness(0, 0, 0, 4),
            });
            root.Children.Add(_input);
            _input.Loaded += (_, _) => _input.Focus();
        }
        root.Children.Add(_error);
        root.Children.Add(buttons);
        Content = root;
    }

    /// <summary>自动化应答通道：WM_APP+0x33，wParam=1 确认（text/number 取当前输入框内容，
    /// number 非法则留在弹窗显示错误）/ 2 取消；lParam 保留。
    /// 为什么需要：实测部分环境下 ShowDialog 模态期间 SendInput/PostMessage 的鼠标键盘输入
    /// 与 UIA InvokePattern 全部失活（hover 移动与 WM_CLOSE 消息仍通），自动化（uamcp/windows-mcp
    /// 端到端测试）无路应答会永久卡住任务；此消息走已验证可达的消息通道，真人交互不受影响。</summary>
    private const int WmAppPromptAnswer = 0x8033;   // WM_APP(0x8000) + 0x33

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ((HwndSource?)PresentationSource.FromVisual(this))?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg != WmAppPromptAnswer) return IntPtr.Zero;
        handled = true;
        switch (wParam.ToInt64())
        {
            case 1: OnConfirm(); break;   // 确认（number 模式校验失败会留在弹窗并显示错误）
            case 2: Close(); break;       // 取消
        }
        return IntPtr.Zero;
    }

    /// <summary>确定：number 模式校验数值，非法留在弹窗；其余直接返回输入。</summary>
    private void OnConfirm()
    {
        if (_mode == PromptModes.Number && !double.TryParse(_input.Text.Trim(), out _))
        {
            _error.Text = "请输入合法数值（如 42 或 -3.5）";
            return;
        }
        Answer = new PromptAnswer(true, _input.Text.Trim());
        DialogResult = true;
        Close();
    }
}
