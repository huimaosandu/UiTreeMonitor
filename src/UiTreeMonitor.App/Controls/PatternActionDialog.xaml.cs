// PatternActionDialog：模态对话框，TabControl 展示某 Pattern 下所有可执行 Action 方法
// 参照原版 ControlPatternDialog（accessibility-insights-windows）
using System;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core;
using UiTreeMonitor.Core.Sampler;
using UiTreeMonitor.Core.Uia;

namespace UiTreeMonitor.App.Controls;

public partial class PatternActionDialog : Window
{
    private readonly A11yElement _element;
    private readonly A11yPattern _pattern;

    /// <summary>任一 Tab 中的 Action 执行完成后触发。</summary>
    public event Action<ActionResult>? ActionExecuted;

    public PatternActionDialog(A11yElement element, A11yPattern pattern)
    {
        InitializeComponent();
        _element = element ?? throw new ArgumentNullException(nameof(element));
        _pattern = pattern ?? throw new ArgumentNullException(nameof(pattern));

        Title = $"{pattern.Name} Actions()";
        // [ACTION诊断] 弹窗实际持有的元素身份：Unique 大于 0=POI 注册元素，=0=本地新建元素；
        // 若 pid/name 与目标软件不符，说明引用被换成了别的元素（"Succeeded 无效果"的一级嫌疑）
        // ★ A11yElement 的 ProcessId/Name 是 dynamic（SimpleProperty 缓存）：元素数据缺该属性时
        //   返回 null，裸读 int 会抛 RuntimeBinderException 直接崩进程（20261230 8:35 实锤）——诊断
        //   读值必须整体 try/catch 兜底，不许让诊断代码成为崩溃点。
        string dlgNm = "";
        int dlgPid = 0;
        try
        {
            dlgNm = TreeSampler.ReadName(element) ?? "";
            dlgPid = element.ProcessId;
        }
        catch { /* 诊断日志，元素缺属性不致命 */ }
        if (dlgNm.Length > 40) dlgNm = dlgNm[..40];
        AppLog.Write("ACTION", $"PatternActionDialog opened: element.UniqueId={element.UniqueId}, element pid={dlgPid} name='{dlgNm}', pattern={pattern.Name}");

        // 获取所有带 [PatternMethodAttribute] 的方法，每个方法一个 Tab
        var methods = PatternActionRunner.GetActionMethods(pattern);
        AppLog.Write("ACTION", $"  Found {methods.Length} action methods: [{string.Join(", ", methods.Select(m => m.Name))}]");

        if (methods.Length == 0)
        {
            TcActions.Visibility = Visibility.Collapsed;
            Content = new TextBlock
            { Text = $"No executable actions found on pattern '{pattern.Name}'.", Margin = new Thickness(12) };
            return;
        }

        // 代码创建 TabItem：每个 Tab = 一个 PatternActionView 实例
        foreach (var method in methods)
        {
            var view = new PatternActionView(_element, _pattern, method);
            // ★ 将子视图的执行完成事件冒泡到对话框级别
            view.ActionExecuted += (result) => ActionExecuted?.Invoke(result);
            TcActions.Items.Add(new TabItem
            {
                Header = $"{method.Name}()",
                Content = view,
            });
        }
    }

    private void Window_KeyUp(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) Close();
    }
}
