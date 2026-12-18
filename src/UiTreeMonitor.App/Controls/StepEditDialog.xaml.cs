// 步骤编辑弹窗：按 Kind 显示循环/延时/定时/触发器配置区，写回 StepNode
// 触发器目标元素由蓝框烧杯捕获（随鼠标捕获/录制中悬停点烧杯），弹窗只读展示 + 实时读值验证
using System;
using System.Windows;
using UiTreeMonitor.Core.Models;

namespace UiTreeMonitor.App.Controls;

/// <summary>步骤节点编辑弹窗（循环体/延时/定时器/元素触发器）。</summary>
public partial class StepEditDialog : Window
{
    private readonly StepNode _node;
    private readonly string _elementSpec;              // 烧杯捕获的目标元素 spec（spec:v2|…|rid=…）
    private readonly string _elementName;              // 目标元素显示名
    private readonly Func<string, string?>? _readProperty; // 属性名 → 实时值（"读取当前值"用）
    /// <summary>任务变量声明（名称 → 初值/说明）：下拉选择用；null/空=只列内置变量。</summary>
    private readonly IReadOnlyList<TaskVariable>? _taskVars;

    public bool Saved { get; private set; }

    /// <summary>触发器节点须传入烧杯捕获的元素定位；循环/延时/定时元素参数可传空；
    /// taskVariables=任务变量声明（编辑弹窗的"选变量"下拉数据源）。</summary>
    public StepEditDialog(StepNode node, string elementSpec = "", string elementName = "",
        Func<string, string?>? readProperty = null, IReadOnlyList<TaskVariable>? taskVariables = null)
    {
        InitializeComponent();
        _node = node;
        _elementSpec = elementSpec;
        _elementName = elementName;
        _readProperty = readProperty;
        _taskVars = taskVariables;

        WireVarCombos();

        TxtTitle.Text = node.Kind switch
        {
            StepKinds.Loop => "编辑循环体",
            StepKinds.Delay => "编辑延时",
            StepKinds.Timer => "编辑定时器",
            StepKinds.Trigger => "编辑元素触发器",
            StepKinds.Screenshot => "编辑截图步骤",
            StepKinds.Notification => "编辑通知步骤",
            StepKinds.Prompt => "编辑弹窗步骤",
            StepKinds.ReadValue => "编辑读值步骤",
            StepKinds.Calc => "编辑计算步骤",
            StepKinds.Condition => "编辑条件判断",
            StepKinds.SetVar => "编辑变量步骤",
            _ => "编辑步骤",
        };

        switch (node.Kind)
        {
            case StepKinds.Loop:
                PnlLoop.Visibility = Visibility.Visible;
                TxtLoopCount.Text = node.LoopCount.ToString();
                TxtLoopInterval.Text = node.LoopIntervalMs.ToString();
                // 结束条件模式反填 + 对应输入区（SelectionChanged 由 SelectedIndex 赋值自动触发切换可见性）
                CboLoopEnd.SelectedIndex = node.LoopEndMode switch
                {
                    LoopEndModes.Duration => 1, LoopEndModes.Deadline => 2, _ => 0,
                };
                // 时长反填：与延时同款 h→min→s→ms 最合适单位（0.### 小数）
                if (node.LoopDurationMs >= 3_600_000)
                { CboLoopDurUnit.SelectedIndex = 3; TxtLoopDurValue.Text = (node.LoopDurationMs / 3_600_000.0).ToString("0.###"); }
                else if (node.LoopDurationMs >= 60_000)
                { CboLoopDurUnit.SelectedIndex = 2; TxtLoopDurValue.Text = (node.LoopDurationMs / 60_000.0).ToString("0.###"); }
                else if (node.LoopDurationMs >= 1_000)
                { CboLoopDurUnit.SelectedIndex = 1; TxtLoopDurValue.Text = (node.LoopDurationMs / 1_000.0).ToString("0.###"); }
                else
                { CboLoopDurUnit.SelectedIndex = 0; TxtLoopDurValue.Text = node.LoopDurationMs.ToString(); }
                TxtLoopDeadline.Text = node.LoopDeadline == default
                    ? DateTime.Now.AddHours(1).ToString("HH:mm:ss")
                    : node.LoopDeadline.ToString("HH:mm:ss");
                break;
            case StepKinds.Delay:
                PnlDelay.Visibility = Visibility.Visible;
                // 反填：从大到小选第一个"整除不丢精度"的人类单位（h→min→s→ms），小数最多 3 位去尾零
                if (node.DelayMs >= 3_600_000 && node.DelayMs % 3_600_000 == 0)
                { CboDelayUnit.SelectedIndex = 3; TxtDelayValue.Text = (node.DelayMs / 3_600_000).ToString(); }
                else if (node.DelayMs >= 3_600_000)
                { CboDelayUnit.SelectedIndex = 3; TxtDelayValue.Text = (node.DelayMs / 3_600_000.0).ToString("0.###"); }
                else if (node.DelayMs >= 60_000)
                { CboDelayUnit.SelectedIndex = 2; TxtDelayValue.Text = (node.DelayMs / 60_000.0).ToString("0.###"); }
                else if (node.DelayMs >= 1_000)
                { CboDelayUnit.SelectedIndex = 1; TxtDelayValue.Text = (node.DelayMs / 1_000.0).ToString("0.###"); }
                else
                { CboDelayUnit.SelectedIndex = 0; TxtDelayValue.Text = node.DelayMs.ToString(); }
                break;
            case StepKinds.Timer:
                PnlTimer.Visibility = Visibility.Visible;
                TxtTriggerAt.Text = node.TriggerAt == default
                    ? DateTime.Now.AddHours(1).ToString("yyyy-MM-dd HH:mm:ss")
                    : node.TriggerAt.ToString("yyyy-MM-dd HH:mm:ss");
                break;
            case StepKinds.Trigger:
                PnlTrigger.Visibility = Visibility.Visible;
                var t = node.Trigger;
                // 目标元素：新建=烧杯刚捕获的元素；编辑=已保存的触发器配置
                var spec = t is not null && !string.IsNullOrEmpty(t.ElementSpec) ? t.ElementSpec : _elementSpec;
                var name = t is not null && !string.IsNullOrEmpty(t.ElementName) ? t.ElementName : _elementName;
                LblElementName.Text = string.IsNullOrEmpty(name) ? "(未指定)" : name;
                LblElementSpec.Text = spec;
                _elementSpecUsed = spec;
                CboProperty.SelectedIndex = (t?.Property ?? "Value") switch
                {
                    "Name" => 1, "RangeValue" => 2, "ToggleState" => 3, "ExpandCollapseState" => 4, "IsEnabled" => 5, _ => 0,
                };
                CboCondition.SelectedIndex = (t?.Condition ?? "Equals") switch
                {
                    "NotEquals" => 1, "Contains" => 2, "Changed" => 3, "Greater" => 4, "Less" => 5, _ => 0,
                };
                TxtExpected.Text = t?.ExpectedValue ?? "";
                TxtTimeout.Text = (t?.TimeoutSec ?? 60).ToString();
                break;

            case StepKinds.Screenshot:
                PnlScreenshot.Visibility = Visibility.Visible;
                // 目标元素：新建=剪刀刚捕获的元素；编辑=已保存的截图配置（spec 不可改，重捕获=删除后重新插入）
                var shotSpec = !string.IsNullOrEmpty(node.ScreenshotSpec) ? node.ScreenshotSpec : _elementSpec;
                var shotName = !string.IsNullOrEmpty(node.ScreenshotName) ? node.ScreenshotName : _elementName;
                LblShotElementName.Text = string.IsNullOrEmpty(shotName) ? "(未指定)" : shotName;
                LblShotElementSpec.Text = shotSpec;
                _elementSpecUsed = shotSpec;
                TxtShotDir.Text = node.ScreenshotDir;
                TxtShotFile.Text = node.ScreenshotFile;
                break;

            case StepKinds.Notification:
                PnlNotify.Visibility = Visibility.Visible;
                TxtNotifyTitle.Text = node.NotifyTitle;
                TxtNotifyText.Text = node.NotifyText;
                TxtNotifyDuration.Text = node.NotifyDurationSec.ToString();
                break;

            case StepKinds.Prompt:
                PnlPrompt.Visibility = Visibility.Visible;
                CboPromptMode.SelectedIndex = node.PromptMode switch
                {
                    PromptModes.YesNo => 1, PromptModes.Text => 2, PromptModes.Number => 3, _ => 0,
                };
                TxtPromptTitle.Text = node.PromptTitle;
                TxtPromptText.Text = node.PromptText;
                TxtPromptDefault.Text = node.PromptDefault;
                TxtPromptVarName.Text = node.VarName;
                break;

            case StepKinds.ReadValue:
                PnlReadValue.Visibility = Visibility.Visible;
                // 目标元素：新建=烧杯刚捕获的元素；编辑=已保存的读值配置
                var rvSpec = !string.IsNullOrEmpty(node.ReadValueTarget?.ElementSpec) ? node.ReadValueTarget.ElementSpec : _elementSpec;
                var rvName = !string.IsNullOrEmpty(node.ReadValueTarget?.ElementName) ? node.ReadValueTarget.ElementName : _elementName;
                LblReadElementName.Text = string.IsNullOrEmpty(rvName) ? "(未指定)" : rvName;
                LblReadElementSpec.Text = rvSpec;
                _elementSpecUsed = rvSpec;
                CboReadProperty.SelectedIndex = (node.ReadValueTarget?.Property ?? "Value") switch
                {
                    "Name" => 1, "RangeValue" => 2, "ToggleState" => 3, "ExpandCollapseState" => 4, "IsEnabled" => 5, _ => 0,
                };
                TxtReadVarName.Text = node.VarName;
                break;

            case StepKinds.Calc:
                PnlCalc.Visibility = Visibility.Visible;
                TxtCalcVarName.Text = node.VarName;
                TxtCalcExpression.Text = node.CalcExpression;
                break;

            case StepKinds.Condition:
                PnlCondition.Visibility = Visibility.Visible;
                TxtCondLeft.Text = node.ConditionLeft;
                TxtCondRight.Text = node.ConditionRight;
                CboCondOp.SelectedIndex = node.ConditionOp switch
                {
                    ConditionOps.NotEqual => 1, ConditionOps.Greater => 2, ConditionOps.GreaterOrEqual => 3,
                    ConditionOps.Less => 4, ConditionOps.LessOrEqual => 5, ConditionOps.Contains => 6, _ => 0,
                };
                break;

            case StepKinds.SetVar:
                PnlSetVar.Visibility = Visibility.Visible;
                TxtSetVarName.Text = node.VarName;
                TxtSetValue.Text = node.VarValue;
                break;
        }
    }

    /// <summary>实际使用的元素 spec（编辑已有触发器时优先其保存值）。</summary>
    private string _elementSpecUsed = "";

    /// <summary>读取当前值：按烧杯捕获的元素定位实时读取，验证定位与条件配置。</summary>
    private void BtnReadCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_readProperty is null)
        {
            TxtError.Text = "无可用的元素解析通道（开始录制或随鼠标捕获后再试）";
            return;
        }
        try
        {
            var prop = SelectedPropertyName;
            var value = _readProperty(prop);
            if (value is null)
            {
                // 元素未找到（可能已关闭/移位）或该属性无值——区分由调用方闭包折叠，此处统一提示
                TxtError.Foreground = System.Windows.Media.Brushes.DarkOrange;
                TxtError.Text = "未读到值：元素未找到（可能已关闭/移位）或该属性无值";
                return;
            }
            TxtExpected.Text = value;
            TxtError.Foreground = System.Windows.Media.Brushes.Green;
            TxtError.Text = $"当前值已填入期望值：{value}";
        }
        catch (Exception ex)
        {
            TxtError.Foreground = System.Windows.Media.Brushes.Red;
            TxtError.Text = $"读取失败: {ex.Message}";
        }
    }

    /// <summary>监控属性下拉短名（Value/Name/RangeValue/ToggleState/ExpandCollapseState/IsEnabled）。</summary>
    private string SelectedPropertyName => CboProperty.SelectedIndex switch
    {
        1 => "Name", 2 => "RangeValue", 3 => "ToggleState", 4 => "ExpandCollapseState", 5 => "IsEnabled", _ => "Value",
    };

    /// <summary>选择截图保存目录（运行时自动保存到该目录；目录可 {变量}）。</summary>
    private void BtnShotBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择截图保存目录",
            InitialDirectory = System.IO.Directory.Exists(TxtShotDir.Text) ? TxtShotDir.Text : null,
        };
        if (dlg.ShowDialog(this) == true)
            TxtShotDir.Text = dlg.FolderName;
    }

    // ==== 变量下拉（输入侧联动：任务变量 + 内置变量，点选插入目标输入框；输出侧经"存入变量名"写回总线） ====

    /// <summary>内置变量（运行器每步自动维护，无需声明即可 {名} 引用）。</summary>
    private static readonly (string Name, string Desc)[] BuiltinVars =
    {
        ("last", "最近一步的输出（结果文本/错误/截图路径/用户输入）"),
        ("lastOk", "最近一步是否成功（True/False）"),
        ("index", "当前步骤序号（1 起）"),
        ("round", "当前循环轮次（循环外=0）"),
        ("total", "启用步骤总数"),
    };

    /// <summary>给全部"选变量"下拉填充并接线；bare=true 点选直接填变量名（"存入变量名"字段），false 插 {名}。</summary>
    private void WireVarCombos()
    {
        WireVarCombo(CboInsNotifyTitle, TxtNotifyTitle, bare: false);
        WireVarCombo(CboInsNotifyText, TxtNotifyText, bare: false);
        WireVarCombo(CboInsShotDir, TxtShotDir, bare: false);
        WireVarCombo(CboInsShotFile, TxtShotFile, bare: false);
        WireVarCombo(CboInsPromptTitle, TxtPromptTitle, bare: false);
        WireVarCombo(CboInsPromptText, TxtPromptText, bare: false);
        WireVarCombo(CboInsPromptDefault, TxtPromptDefault, bare: false);
        WireVarCombo(CboPickPromptVar, TxtPromptVarName, bare: true);
        WireVarCombo(CboPickReadVar, TxtReadVarName, bare: true);
        WireVarCombo(CboPickCalcVar, TxtCalcVarName, bare: true);
        WireVarCombo(CboInsCalcExpr, TxtCalcExpression, bare: false);
        WireVarCombo(CboInsCondLeft, TxtCondLeft, bare: false);
        WireVarCombo(CboInsCondRight, TxtCondRight, bare: false);
        WireVarCombo(CboPickSetVarName, TxtSetVarName, bare: true);
        WireVarCombo(CboInsSetValue, TxtSetValue, bare: false);
    }

    private void WireVarCombo(System.Windows.Controls.ComboBox combo, System.Windows.Controls.TextBox target, bool bare)
    {
        foreach (var (name, desc) in BuiltinVars)
            combo.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = name, ToolTip = $"内置变量：{desc}" });
        if (_taskVars is not null)
            foreach (var v in _taskVars)
                combo.Items.Add(new System.Windows.Controls.ComboBoxItem
                {
                    Content = v.Name,
                    ToolTip = $"任务变量{(v.Note.Length > 0 ? $"：{v.Note}" : "")}{(v.DefaultValue.Length > 0 ? $"（初值 {v.DefaultValue}）" : "")}",
                });
        combo.SelectionChanged += (_, _) =>
        {
            if (combo.SelectedItem is not System.Windows.Controls.ComboBoxItem it || it.Content is not string name) return;
            InsertText(target, bare ? name : "{" + name + "}");
            combo.SelectedIndex = -1; // 复位：同一变量可反复点选
        };
    }

    /// <summary>把文本插入输入框光标处（光标停在其后）。</summary>
    private static void InsertText(System.Windows.Controls.TextBox box, string text)
    {
        var caret = Math.Min(box.CaretIndex, box.Text.Length);
        box.Text = box.Text.Insert(caret, text);
        box.CaretIndex = caret + text.Length;
        box.Focus();
    }

    /// <summary>结束条件下拉切换：显示对应输入区（次数/时长/截至时间）。</summary>
    private void CboLoopEnd_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        // ★ XAML 里 CboLoopEnd 带 SelectedIndex="0"，InitializeComponent 解析到这一行就触发本事件，
        //   而此时 PnlLoopCount/PnlLoopDuration/PnlLoopDeadline（声明在其后）尚未创建 → 构造期必须放行
        if (PnlLoopCount is null || PnlLoopDuration is null || PnlLoopDeadline is null) return;
        PnlLoopCount.Visibility = CboLoopEnd.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PnlLoopDuration.Visibility = CboLoopEnd.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        PnlLoopDeadline.Visibility = CboLoopEnd.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void BtnOk_Click(object sender, RoutedEventArgs e)
    {
        TxtError.Foreground = System.Windows.Media.Brushes.Red;
        TxtError.Text = "";
        switch (_node.Kind)
        {
            case StepKinds.Loop:
                if (!int.TryParse(TxtLoopInterval.Text, out var li) || li < 0) { TxtError.Text = "轮间隔须为 ≥0 的整数（毫秒）"; return; }
                _node.LoopIntervalMs = li;
                switch (CboLoopEnd.SelectedIndex)
                {
                    case 1: // 运行时长（数值 × 单位 → 毫秒，支持小数）
                        if (!double.TryParse(TxtLoopDurValue.Text.Trim(), out var dur) || dur <= 0)
                        { TxtError.Text = "运行时长须为 >0 的数值"; return; }
                        var durUnitMs = CboLoopDurUnit.SelectedIndex switch { 1 => 1_000.0, 2 => 60_000.0, 3 => 3_600_000.0, _ => 1.0 };
                        var durTotal = (int)Math.Round(dur * durUnitMs);
                        if (durTotal <= 0) { TxtError.Text = "运行时长数值过小（换算后不足 1 毫秒）"; return; }
                        _node.LoopEndMode = LoopEndModes.Duration;
                        _node.LoopDurationMs = durTotal;
                        break;
                    case 2: // 截至时间：HH:mm:ss（今天已过按次日）或完整 yyyy-MM-dd HH:mm:ss
                        if (!TryParseDeadline(TxtLoopDeadline.Text.Trim(), out var deadline))
                        { TxtError.Text = "截至时间格式无效：应为 时:分:秒（如 18:00:00）或 年-月-日 时:分:秒"; return; }
                        _node.LoopEndMode = LoopEndModes.Deadline;
                        _node.LoopDeadline = deadline;
                        break;
                    default: // 次数（默认）
                        if (!int.TryParse(TxtLoopCount.Text, out var lc) || lc < 1) { TxtError.Text = "循环次数须为 ≥1 的整数"; return; }
                        _node.LoopEndMode = LoopEndModes.Count;
                        _node.LoopCount = lc;
                        break;
                }
                break;

            case StepKinds.Delay:
                if (!double.TryParse(TxtDelayValue.Text.Trim(), out var dv) || dv < 0)
                { TxtError.Text = "延时时长须为 ≥0 的数值"; return; }
                // 按所选单位换算毫秒写回（0.### 格式反填可无损还原）
                var unitMs = CboDelayUnit.SelectedIndex switch { 1 => 1_000.0, 2 => 60_000.0, 3 => 3_600_000.0, _ => 1.0 };
                var totalMs = (int)Math.Round(dv * unitMs);
                if (totalMs < 0) { TxtError.Text = "延时时长数值过大"; return; }
                _node.DelayMs = totalMs;
                break;

            case StepKinds.Timer:
                if (!DateTime.TryParse(TxtTriggerAt.Text, out var at)) { TxtError.Text = "时刻格式无效，应为 yyyy-MM-dd HH:mm:ss"; return; }
                _node.TriggerAt = at;
                break;

            case StepKinds.Trigger:
                if (string.IsNullOrEmpty(_elementSpecUsed)) { TxtError.Text = "目标元素未捕获（录制/捕获中点蓝框烧杯按钮）"; return; }
                if (!int.TryParse(TxtTimeout.Text, out var to) || to < 0) { TxtError.Text = "超时须为 ≥0 的整数（秒）"; return; }
                var cond = CboCondition.SelectedIndex switch
                {
                    1 => "NotEquals", 2 => "Contains", 3 => "Changed", 4 => "Greater", 5 => "Less", _ => "Equals",
                };
                var propName = SelectedPropertyName;
                var expected = TxtExpected.Text;
                if (cond is "Equals" or "NotEquals" or "Contains" or "Greater" or "Less" && string.IsNullOrEmpty(expected)
                    && propName is not "ToggleState" and not "ExpandCollapseState" and not "IsEnabled")
                { TxtError.Text = "该条件需要填写期望值"; return; }
                _node.Trigger = new ElementTriggerSpec
                {
                    ElementSpec = _elementSpecUsed,
                    ElementName = string.IsNullOrEmpty(_elementName) && string.IsNullOrEmpty(LblElementName.Text)
                        ? "(元素)" : (string.IsNullOrEmpty(_elementName) ? LblElementName.Text : _elementName),
                    Property = propName,
                    Condition = cond,
                    ExpectedValue = expected,
                    TimeoutSec = to,
                };
                break;

            case StepKinds.Screenshot:
                if (string.IsNullOrEmpty(_elementSpecUsed)) { TxtError.Text = "目标元素未捕获（捕获中点蓝框右上角剪刀按钮）"; return; }
                var dir = TxtShotDir.Text.Trim();
                if (dir.Length == 0) { TxtError.Text = "请填写或选择截图保存目录"; return; }
                _node.ScreenshotSpec = _elementSpecUsed;
                _node.ScreenshotName = string.IsNullOrEmpty(_elementName)
                    ? (string.IsNullOrEmpty(LblShotElementName.Text) || LblShotElementName.Text == "(未指定)" ? "(元素)" : LblShotElementName.Text)
                    : _elementName;
                _node.ScreenshotDir = dir;
                _node.ScreenshotFile = TxtShotFile.Text.Trim();
                break;

            case StepKinds.Notification:
                if (!int.TryParse(TxtNotifyDuration.Text.Trim(), out var nd) || nd < 0)
                { TxtError.Text = "自动关闭秒数须为 ≥0 的整数（0=常驻）"; return; }
                _node.NotifyTitle = TxtNotifyTitle.Text.Trim();
                _node.NotifyText = TxtNotifyText.Text.Trim();
                _node.NotifyDurationSec = nd;
                break;

            case StepKinds.Prompt:
                _node.PromptMode = CboPromptMode.SelectedIndex switch
                {
                    1 => PromptModes.YesNo, 2 => PromptModes.Text, 3 => PromptModes.Number, _ => PromptModes.Ok,
                };
                _node.PromptTitle = TxtPromptTitle.Text.Trim();
                _node.PromptText = TxtPromptText.Text.Trim();
                _node.PromptDefault = TxtPromptDefault.Text.Trim();
                var promptVar = TxtPromptVarName.Text.Trim();
                if (promptVar.Length > 0 && !Core.Tasks.TaskExpression.IsValidVarName(promptVar))
                { TxtError.Text = "变量名不合法：须字母/下划线开头，仅字母数字下划线"; return; }
                _node.VarName = promptVar;
                break;

            case StepKinds.ReadValue:
                if (string.IsNullOrEmpty(_elementSpecUsed)) { TxtError.Text = "目标元素未捕获（捕获中点蓝框烧杯按钮）"; return; }
                if (!Core.Tasks.TaskExpression.IsValidVarName(TxtReadVarName.Text.Trim()))
                { TxtError.Text = "变量名不合法：须字母/下划线开头，仅字母数字下划线"; return; }
                _node.ReadValueTarget = new ReadValueSpec
                {
                    ElementSpec = _elementSpecUsed,
                    ElementName = string.IsNullOrEmpty(_elementName)
                        ? (string.IsNullOrEmpty(LblReadElementName.Text) || LblReadElementName.Text == "(未指定)" ? "(元素)" : LblReadElementName.Text)
                        : _elementName,
                    Property = CboReadProperty.SelectedIndex switch
                    {
                        1 => "Name", 2 => "RangeValue", 3 => "ToggleState", 4 => "ExpandCollapseState", 5 => "IsEnabled", _ => "Value",
                    },
                };
                _node.VarName = TxtReadVarName.Text.Trim();
                break;

            case StepKinds.Calc:
                if (!Core.Tasks.TaskExpression.IsValidVarName(TxtCalcVarName.Text.Trim()))
                { TxtError.Text = "变量名不合法：须字母/下划线开头，仅字母数字下划线"; return; }
                if (string.IsNullOrWhiteSpace(TxtCalcExpression.Text)) { TxtError.Text = "请填写算术表达式"; return; }
                // 可静态校验的纯字面量表达式直接试算（含 {变量} 的只能运行期校验）
                var expr = TxtCalcExpression.Text.Trim();
                if (!Core.Tasks.TaskExpression.VarPattern.IsMatch(expr))
                {
                    try { _ = Core.Tasks.TaskExpression.Eval(expr); }
                    catch (Exception ex) { TxtError.Text = $"表达式无效：{ex.Message}"; return; }
                }
                _node.VarName = TxtCalcVarName.Text.Trim();
                _node.CalcExpression = expr;
                break;

            case StepKinds.Condition:
                if (string.IsNullOrWhiteSpace(TxtCondLeft.Text) || string.IsNullOrWhiteSpace(TxtCondRight.Text))
                { TxtError.Text = "左值与右值都不能为空"; return; }
                _node.ConditionLeft = TxtCondLeft.Text.Trim();
                _node.ConditionOp = CboCondOp.SelectedIndex switch
                {
                    1 => ConditionOps.NotEqual, 2 => ConditionOps.Greater, 3 => ConditionOps.GreaterOrEqual,
                    4 => ConditionOps.Less, 5 => ConditionOps.LessOrEqual, 6 => ConditionOps.Contains, _ => ConditionOps.Equal,
                };
                _node.ConditionRight = TxtCondRight.Text.Trim();
                break;

            case StepKinds.SetVar:
                if (!Core.Tasks.TaskExpression.IsValidVarName(TxtSetVarName.Text.Trim()))
                { TxtError.Text = "变量名不合法：须字母/下划线开头，仅字母数字下划线"; return; }
                _node.VarName = TxtSetVarName.Text.Trim();
                _node.VarValue = TxtSetValue.Text;
                break;
        }
        Saved = true;
        DialogResult = true;
        Close();
    }

    /// <summary>截至时间解析：含"-"按完整 yyyy-MM-dd HH:mm:ss 原样解析；
    /// 否则按时:分:秒 解析为今天的该时刻，已过则按次日（"明天 8 点跑完"场景）。</summary>
    private static bool TryParseDeadline(string text, out DateTime deadline)
    {
        deadline = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        text = text.Trim();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        if (text.Contains('-'))
            return DateTime.TryParseExact(text, new[] { "yyyy-MM-dd HH:mm:ss", "yyyy/M/d H:mm:ss" }, inv,
                System.Globalization.DateTimeStyles.None, out deadline);
        if (TimeSpan.TryParseExact(text, new[] { @"hh\:mm\:ss", @"h\:mm\:ss" }, inv, out var tod))
        {
            var now = DateTime.Now;
            deadline = now.Date + tod;
            if (deadline <= now) deadline = deadline.AddDays(1); // 今天已过 → 次日同时刻
            return true;
        }
        return false;
    }
}
