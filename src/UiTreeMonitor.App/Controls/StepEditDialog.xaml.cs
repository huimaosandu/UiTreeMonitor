// 步骤编辑弹窗：按 Kind 显示循环/延时/定时/触发器配置区，写回 StepNode
// 触发器目标元素由蓝框烧杯捕获（随鼠标捕获/录制中悬停点烧杯），弹窗只读展示 + 实时读值验证
// pixels 帧差通道（spec v3 阶段④）：监控点由"取鼠标落点"现取（sig[0]+winrect+相对点），阈值/去抖可调
using System;
using System.Threading.Tasks;
using System.Windows;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Uia;

namespace UiTreeMonitor.App.Controls;

/// <summary>步骤节点编辑弹窗（循环体/延时/定时器/元素触发器）。</summary>
public partial class StepEditDialog : Window
{
    private readonly StepNode _node;
    private readonly string _elementSpec;              // 烧杯捕获的目标元素 spec（spec:v2|…|rid=…）
    private readonly string _elementName;              // 目标元素显示名
    private readonly Func<string, string?>? _readProperty; // 属性名 → 实时值（"读取当前值"用；闭包绑单个元素 spec）
    /// <summary>(元素 spec, 属性名) → 实时值：通用触发器元素条件的"读取当前值"（多元素条件各按自己的 spec 读）。
    /// null=无解析通道（该按钮提示后禁用）。</summary>
    private readonly Func<string, string, string?>? _readElementProperty;
    /// <summary>任务变量声明（名称 → 初值/说明）：下拉选择用；null/空=只列内置变量。</summary>
    private readonly IReadOnlyList<TaskVariable>? _taskVars;

    public bool Saved { get; private set; }

    /// <summary>触发器节点须传入烧杯捕获的元素定位；循环/延时/定时元素参数可传空；
    /// taskVariables=任务变量声明（编辑弹窗的"选变量"下拉数据源）；
    /// position=步骤序号文案（如 "3" 或 "1.2"，标题里标识编辑的是哪一步）；isNew=插入流程（标题用"新增"）。</summary>
    public StepEditDialog(StepNode node, string elementSpec = "", string elementName = "",
        Func<string, string?>? readProperty = null, IReadOnlyList<TaskVariable>? taskVariables = null,
        string position = "", bool isNew = false,
        Func<string, string, string?>? readElementProperty = null)
    {
        InitializeComponent();
        _node = node;
        _elementSpec = elementSpec;
        _elementName = elementName;
        _readProperty = readProperty;
        _readElementProperty = readElementProperty;
        _taskVars = taskVariables;

        WireVarCombos();

        // ★ 标题必须标识"编辑的是哪一步"：种类 + 序号 + 显示名（含 emoji），窗口标题与头部一致
        var kindText = node.Kind switch
        {
            StepKinds.Loop => "循环体",
            StepKinds.Delay => "延时",
            StepKinds.Timer => "定时器",
            StepKinds.Trigger when node.GeneralTrigger is not null => "通用触发器",
            StepKinds.Trigger => "元素触发器",
            StepKinds.Monitor => "监控采样步骤",
            StepKinds.Screenshot => "截图步骤",
            StepKinds.Notification => "通知步骤",
            StepKinds.Prompt => "弹窗步骤",
            StepKinds.ReadValue => "读值步骤",
            StepKinds.Calc => "计算步骤",
            StepKinds.Condition => "条件判断",
            StepKinds.Parallel => "并行组",
            StepKinds.SetVar => "变量步骤",
            _ => "步骤",
        };
        var verb = isNew ? "新增" : "编辑";
        var at = position.Length > 0 ? $"（第 {position} 步）" : "";
        TxtTitle.Text = $"{verb}{kindText}{at} · {node.DisplayText}";
        Title = TxtTitle.Text;
        // 副标题=该类步骤的执行语义（第一眼就知道这步是干什么的）
        TxtSubtitle.Text = node.Kind switch
        {
            StepKinds.Loop => "运行到此步重复执行子步骤，直到结束条件满足；每轮间隔可调",
            StepKinds.Delay => "运行到此步暂停指定时长后继续",
            StepKinds.Timer => "运行到此步等待到指定时刻再继续；时刻已过=立即继续",
            StepKinds.Trigger when node.GeneralTrigger is not null => "轮询求值多源条件（时间/变量/元素事件）AND·OR·NOT 组合，成立并过防抖后执行其子步骤；超时=该步失败并中止任务",
            StepKinds.Trigger => "轮询监控目标（元素属性 / pixels 帧差），条件满足后执行其子步骤；超时=该步失败并中止任务",
            StepKinds.Monitor => "运行到此步读一次目标属性，按提取规则出值存入变量；重复采样用外层 循环/定时器 控制（单拍语义）",
            StepKinds.Screenshot => "运行到此步按目标元素定位实时截图保存；完整路径存入 {last}",
            StepKinds.Notification => "运行到此步右下角弹 Windows 式通知，任务继续不等待",
            StepKinds.Prompt => "运行到此步暂停任务、弹窗等待用户应答；用户点取消=该步失败、任务中止",
            StepKinds.ReadValue => "按目标元素定位读取属性值存入变量，供后续步骤以 {变量名} 引用",
            StepKinds.Calc => "算术表达式（可引用 {变量}）求值后存入变量，供条件判断与动作参数使用",
            StepKinds.Condition => "求值两侧并比较：满足=执行子步骤，不满足=整段跳过继续",
            StepKinds.Parallel => "组内子步骤各自线程并发执行，全部结束才继续；任一失败=组失败（编辑入口已拦截：本步骤无参数可配）",
            StepKinds.SetVar => "把值按字面文本存入任务变量（先替换 {变量}），供后续步骤引用",
            _ => "",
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
                var dl = node.LoopDeadline == default ? DateTime.Now.AddHours(1) : node.LoopDeadline;
                DpLoopDeadlineDate.SelectedDate = dl.Date;
                TxtLoopDeadlineTime.Text = dl.ToString("HH:mm:ss");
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
                var at0 = node.TriggerAt == default ? DateTime.Now.AddHours(1) : node.TriggerAt;
                DpTriggerDate.SelectedDate = at0.Date;
                TxtTriggerTime.Text = at0.ToString("HH:mm:ss");
                break;
            case StepKinds.Trigger when node.GeneralTrigger is not null:
            {
                // 项4（批2）：通用触发器——条件列表深拷贝成工作副本（保存时整组写回；取消=不动原配置）
                PnlGenTrigger.Visibility = Visibility.Visible;
                var g = node.GeneralTrigger;
                _genConds = g.Conditions.Select(c => c.Clone()).ToList();
                _genEditIndex = -1;
                CboGenLogic.SelectedIndex = g.Logic == TriggerLogic.Or ? 1 : 0;
                ChkGenNot.IsChecked = g.Not;
                CboGenEdge.SelectedIndex = g.Edge switch
                {
                    TriggerEdges.Fall => 1, TriggerEdges.Both => 2, _ => 0,
                };
                TxtGenHold.Text = g.HoldMs.ToString();
                TxtGenCooldown.Text = g.CooldownMs.ToString();
                TxtGenTimeout.Text = g.TimeoutSec.ToString();
                TxtGenPoll.Text = g.PollIntervalMs.ToString();
                RefreshGenCondList();
                break;
            }

            case StepKinds.Trigger:
                PnlTrigger.Visibility = Visibility.Visible;
                var t = node.Trigger;
                // 目标元素：新建=烧杯刚捕获的元素；编辑=已保存的触发器配置
                var spec = t is not null && !string.IsNullOrEmpty(t.ElementSpec) ? t.ElementSpec : _elementSpec;
                var name = t is not null && !string.IsNullOrEmpty(t.ElementName) ? t.ElementName : _elementName;
                LblElementName.Text = string.IsNullOrEmpty(name) ? "(未指定)" : name;
                LblElementSpec.Text = spec;
                _elementSpecUsed = spec;
                // pixels 帧差通道反填（spec v3 阶段④）：route=pixels → 通道切 pixels、阈值/去抖/监控点回显
                var isPixels = StepRoutes.FromSpec(spec) == Routes.Pixels;
                CboTriggerChannel.SelectedIndex = isPixels ? 1 : 0;
                if (isPixels && t is not null)
                {
                    _pixelsSpecUsed = spec;
                    TxtPixelsThreshold.Text = t.PixelsThresholdPct.ToString("0.###");
                    TxtPixelsDebounce.Text = t.PixelsDebounce.ToString();
                    var pf = SpecV2.Parse(spec);
                    _pixelsTitle = pf.Title;
                    LblPixelsTarget.Text = $"监控点：「{pf.Title}」 @({pf.AtX},{pf.AtY})（录制时窗 {pf.WinWidth}x{pf.WinHeight}）";
                }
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
                ChkShotFastMode.IsChecked = node.ScreenshotFastMode; // 项3：快速捕获勾选态回显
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
                UpdatePromptRows(); // 模式反填后同步默认值/存入变量两行的可见性（仅输入模式可见）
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

    // ==== pixels 帧差通道（spec v3 阶段④）====
    /// <summary>pixels 监控点 spec（spec:v3|route=pixels|title=|sig=|winrect=|at=，"取鼠标落点"现取或编辑回显）。</summary>
    private string _pixelsSpecUsed = "";
    /// <summary>pixels 监控窗口标题（快照展示）。</summary>
    private string _pixelsTitle = "";

    /// <summary>监控通道切换：元素属性区 / pixels 帧差区二选一。
    /// ★ XAML 里 CboTriggerChannel 无默认 SelectedIndex 之外的构造期触发问题，但 InitializeComponent
    ///   解析 IsSelected="True" 时仍会触发本事件——后续控件尚未创建 → 构造期放行。</summary>
    private void CboTriggerChannel_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (PnlTriggerElement is null || PnlTriggerPixels is null) return;
        var pixels = CboTriggerChannel.SelectedIndex == 1;
        PnlTriggerElement.Visibility = pixels ? Visibility.Collapsed : Visibility.Visible;
        PnlTriggerPixels.Visibility = pixels ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>"取鼠标落点"：3 秒倒计时（弹窗仍挡着自己界面，用户把鼠标移到目标位置）→
    /// 取光标所在顶层窗口（标题+rect）与相对坐标，构建 pixels spec。</summary>
    private async void BtnPickPixelsPoint_Click(object sender, RoutedEventArgs e)
    {
        BtnPickPixelsPoint.IsEnabled = false;
        TxtError.Foreground = System.Windows.Media.Brushes.DarkOrange;
        try
        {
            for (var i = 3; i >= 1; i--)
            {
                TxtError.Text = $"{i} 秒内把鼠标移到要监控的位置…";
                await Task.Delay(1000);
            }
            var (x, y) = PixelRouteWin32.CursorPosition();
            var (hwnd, title, l, t, w, h) = PixelRouteWin32.WindowAtPoint(x, y);
            if (hwnd == IntPtr.Zero)
            {
                TxtError.Text = "该位置没有窗口（桌面空白），未取监控点";
                return;
            }
            // sig[0] 窗口身份（2026-12-22 拍板：认窗与 structure 同规则）——读不出/无锚 fail-closed 不取
            var wl = SpecResolver.ReadWindowIdentity(hwnd);
            var enc = wl is null ? "" : PathIdentity.EncodeLayer(wl);
            if (!PathIdentity.LayerHasAnchor(enc))
            {
                TxtError.Text = $"窗口「{title}」身份读不出或无锚（sig={enc}），无法录制像素监控点——该窗口没有可用的 Name/AutomationId";
                return;
            }
            _pixelsSpecUsed = $"spec:v3|route=pixels|title={Uri.EscapeDataString(title)}|sig={enc}|winrect={l},{t},{w},{h}|at={x - l},{y - t}";
            _pixelsTitle = title;
            LblPixelsTarget.Text = $"监控点：「{title}」 @({x - l},{y - t})（当前窗 {w}x{h}）";
            TxtError.Foreground = System.Windows.Media.Brushes.Green;
            TxtError.Text = "已取监控点";
        }
        catch (Exception ex)
        {
            TxtError.Foreground = System.Windows.Media.Brushes.Red;
            TxtError.Text = $"取监控点失败: {ex.Message}";
        }
        finally
        {
            BtnPickPixelsPoint.IsEnabled = true;
        }
    }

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

    // ==== 通用触发器条件编辑（项4，批2）：条件列表工作副本 + 单条件编辑区 + 组合/边沿/防抖/冷却 ====

    /// <summary>条件列表工作副本（构造期从节点深拷贝；「保存条件」就地更新/追加，「确定」整组写回节点）。</summary>
    private List<TriggerCondition> _genConds = new();
    /// <summary>正在编辑的条件下标（-1=新条件，保存时追加）。</summary>
    private int _genEditIndex = -1;
    /// <summary>元素事件条件的目标元素（插入流程烧杯捕获传入；编辑弹窗不可重捕获）。</summary>
    private string _genElementSpec = "";
    private string _genElementName = "";

    /// <summary>条件类型切换：⏰时间 / 📊变量 / ⚡元素事件 三选一。
    /// ★ CboGenSource 带 SelectedIndex="0"，InitializeComponent 解析即触发本事件，
    ///   此时 PnlGenTime 等后续控件尚未创建 → 构造期放行（同 CboLoopEnd 模式）。</summary>
    private void CboGenSource_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (PnlGenTime is null || PnlGenVar is null || PnlGenElement is null) return;
        PnlGenTime.Visibility = CboGenSource.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        PnlGenVar.Visibility = CboGenSource.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        PnlGenElement.Visibility = CboGenSource.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>时间方式切换：间隔 / 绝对时刻。SelectedIndex="0" 构造期触发 → 放行。</summary>
    private void CboGenTimeMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (PnlGenTimeInterval is null || PnlGenTimeAbs is null) return;
        PnlGenTimeInterval.Visibility = CboGenTimeMode.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
        PnlGenTimeAbs.Visibility = CboGenTimeMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>元素事件切换：属性变化时展开 监控属性+期望值 两行（出现/消失用不到）。SelectedIndex="0" 构造期触发 → 放行。</summary>
    private void CboGenEvent_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (PnlGenElemProp is null) return;
        PnlGenElemProp.Visibility = CboGenEvent.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>刷新条件列表（每行 = 序号 + Summary 短描述）；重建会清选中态，编辑区保持原状。</summary>
    private void RefreshGenCondList()
    {
        LstGenConds.Items.Clear();
        for (var i = 0; i < _genConds.Count; i++)
            LstGenConds.Items.Add($"{i + 1}. {_genConds[i].Summary()}");
    }

    /// <summary>点选条件 → 载入编辑区（就地修改模式）。</summary>
    private void LstGenConds_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (LstGenConds.SelectedIndex < 0 || LstGenConds.SelectedIndex >= _genConds.Count) return;
        LoadGenCondToEditor(_genConds[LstGenConds.SelectedIndex]);
        _genEditIndex = LstGenConds.SelectedIndex;
    }

    /// <summary>条件内容载入编辑区（按源切类型并反填字段）。</summary>
    private void LoadGenCondToEditor(TriggerCondition c)
    {
        TxtError.Foreground = System.Windows.Media.Brushes.Red;
        TxtError.Text = "";
        switch (c.Source)
        {
            case TriggerSources.Time:
                CboGenSource.SelectedIndex = 0;
                if (c.TimeMode == TriggerTimeModes.Absolute)
                {
                    CboGenTimeMode.SelectedIndex = 1;
                    var at = c.At == default ? DateTime.Now.AddMinutes(5) : c.At;
                    DpGenAtDate.SelectedDate = at.Date;
                    TxtGenAtTime.Text = at.ToString("HH:mm:ss");
                }
                else
                {
                    CboGenTimeMode.SelectedIndex = 0;
                    if (c.IntervalMs >= 60_000)
                    { CboGenIntervalUnit.SelectedIndex = 2; TxtGenInterval.Text = (c.IntervalMs / 60_000.0).ToString("0.###"); }
                    else if (c.IntervalMs >= 1_000)
                    { CboGenIntervalUnit.SelectedIndex = 1; TxtGenInterval.Text = (c.IntervalMs / 1_000.0).ToString("0.###"); }
                    else
                    { CboGenIntervalUnit.SelectedIndex = 0; TxtGenInterval.Text = c.IntervalMs.ToString(); }
                }
                break;

            case TriggerSources.Var:
                CboGenSource.SelectedIndex = 1;
                TxtGenExpr.Text = c.Expression;
                TxtGenThreshold.Text = c.Threshold;
                CboGenOp.SelectedIndex = c.Op switch
                {
                    ConditionOps.NotEqual => 1, ConditionOps.GreaterOrEqual => 3, ConditionOps.Less => 4,
                    ConditionOps.LessOrEqual => 5, ConditionOps.Contains => 6, ConditionOps.Equal => 0, _ => 2,
                };
                break;

            case TriggerSources.Element:
                CboGenSource.SelectedIndex = 2;
                _genElementSpec = c.ElementSpec;
                _genElementName = c.ElementName;
                LblGenElementName.Text = string.IsNullOrEmpty(c.ElementName) ? "(未命名)" : c.ElementName;
                LblGenElementSpec.Text = c.ElementSpec;
                CboGenEvent.SelectedIndex = c.Event switch
                {
                    TriggerEvents.Disappear => 1, TriggerEvents.PropertyChange => 2, _ => 0,
                };
                TxtGenExpected.Text = c.ExpectedValue;
                CboGenProperty.SelectedIndex = c.Property switch
                {
                    "Name" => 1, "RangeValue" => 2, "ToggleState" => 3, "IsEnabled" => 4, _ => 0,
                };
                break;
        }
    }

    /// <summary>「＋ 新条件」：清空编辑区（编辑区现有内容丢弃），进入追加模式。</summary>
    private void BtnGenCondNew_Click(object sender, RoutedEventArgs e)
    {
        _genEditIndex = -1;
        _genElementSpec = "";
        _genElementName = "";
        LblGenElementName.Text = "(未捕获)";
        LblGenElementSpec.Text = "";
        TxtGenExpr.Text = "";
        TxtGenThreshold.Text = "";
        TxtGenExpected.Text = "";
        TxtGenInterval.Text = "5";
        CboGenSource.SelectedIndex = 0; // 回默认：时间条件
        CboGenTimeMode.SelectedIndex = 0;
        LstGenConds.SelectedIndex = -1;
        TxtError.Foreground = System.Windows.Media.Brushes.Red;
        TxtError.Text = "";
    }

    /// <summary>「－ 删除选中」：从工作副本移除（未选中=提示）。</summary>
    private void BtnGenCondDel_Click(object sender, RoutedEventArgs e)
    {
        if (LstGenConds.SelectedIndex < 0)
        { TxtError.Text = "请先在条件列表中点选要删除的条件"; return; }
        var removed = _genConds[LstGenConds.SelectedIndex];
        _genConds.RemoveAt(LstGenConds.SelectedIndex);
        _genEditIndex = -1;
        RefreshGenCondList();
        TxtError.Foreground = System.Windows.Media.Brushes.Green;
        TxtError.Text = $"已删除条件：{removed.Summary()}";
    }

    /// <summary>「✔ 保存条件」：按当前条件类型校验并写编辑区内容 → 选中条件就地更新 / 追加为新条件。</summary>
    private void BtnGenCondApply_Click(object sender, RoutedEventArgs e)
    {
        TxtError.Foreground = System.Windows.Media.Brushes.Red;
        TxtError.Text = "";
        TriggerCondition cond;
        switch (CboGenSource.SelectedIndex)
        {
            case 0: // ⏰ 时间
                if (CboGenTimeMode.SelectedIndex == 1)
                {
                    // 绝对时刻：日历日期 + 时:分:秒（未选日期=今天；已过不拦——等待开始已过=立即满足是合法语义）
                    if (DpGenAtDate.SelectedDate is null) { TxtError.Text = "请选择时刻的日期（日历）"; return; }
                    if (!TimeSpan.TryParseExact(TxtGenAtTime.Text.Trim(), TimeFormats,
                            System.Globalization.CultureInfo.InvariantCulture, out var tod))
                    { TxtError.Text = "时刻格式无效：应为 时:分:秒（如 09:30:00）"; return; }
                    if (tod >= TimeSpan.FromDays(1)) { TxtError.Text = "时刻须在 24 小时内"; return; }
                    cond = new TriggerCondition
                    {
                        Source = TriggerSources.Time,
                        TimeMode = TriggerTimeModes.Absolute,
                        At = DpGenAtDate.SelectedDate.Value.Date + tod,
                    };
                }
                else
                {
                    if (!double.TryParse(TxtGenInterval.Text.Trim(), out var iv) || iv <= 0)
                    { TxtError.Text = "等待间隔须为 >0 的数值"; return; }
                    var unitMs = CboGenIntervalUnit.SelectedIndex switch { 2 => 60_000.0, 1 => 1_000.0, _ => 1.0 };
                    var totalMs = (int)Math.Round(iv * unitMs);
                    if (totalMs <= 0) { TxtError.Text = "等待间隔数值过小（换算后不足 1 毫秒）"; return; }
                    cond = new TriggerCondition
                    {
                        Source = TriggerSources.Time,
                        TimeMode = TriggerTimeModes.Interval,
                        IntervalMs = totalMs,
                    };
                }
                break;

            case 1: // 📊 变量
                if (string.IsNullOrWhiteSpace(TxtGenExpr.Text) || string.IsNullOrWhiteSpace(TxtGenThreshold.Text))
                { TxtError.Text = "左值与阈值都不能为空"; return; }
                cond = new TriggerCondition
                {
                    Source = TriggerSources.Var,
                    Expression = TxtGenExpr.Text.Trim(),
                    Op = CboGenOp.SelectedIndex switch
                    {
                        0 => ConditionOps.Equal, 1 => ConditionOps.NotEqual, 3 => ConditionOps.GreaterOrEqual,
                        4 => ConditionOps.Less, 5 => ConditionOps.LessOrEqual, 6 => ConditionOps.Contains, _ => ConditionOps.Greater,
                    },
                    Threshold = TxtGenThreshold.Text.Trim(),
                };
                break;

            case 2: // ⚡ 元素事件
                if (string.IsNullOrEmpty(_genElementSpec))
                { TxtError.Text = "该条件未捕获目标元素（元素条件在插入触发器时经烧杯捕获定位）"; return; }
                cond = new TriggerCondition
                {
                    Source = TriggerSources.Element,
                    ElementSpec = _genElementSpec,
                    ElementName = string.IsNullOrEmpty(_genElementName) ? "(元素)" : _genElementName,
                    Event = CboGenEvent.SelectedIndex switch
                    {
                        1 => TriggerEvents.Disappear, 2 => TriggerEvents.PropertyChange, _ => TriggerEvents.Appear,
                    },
                    Property = CboGenProperty.SelectedIndex switch
                    {
                        1 => "Name", 2 => "RangeValue", 3 => "ToggleState", 4 => "IsEnabled", _ => "Value",
                    },
                    ExpectedValue = TxtGenExpected.Text,
                };
                break;

            default:
                return;
        }

        if (_genEditIndex >= 0 && _genEditIndex < _genConds.Count)
        {
            _genConds[_genEditIndex] = cond; // 就地更新（保持原序）
            TxtError.Foreground = System.Windows.Media.Brushes.Green;
            TxtError.Text = $"条件已更新：{cond.Summary()}";
        }
        else
        {
            _genConds.Add(cond); // 追加为新条件
            TxtError.Foreground = System.Windows.Media.Brushes.Green;
            TxtError.Text = $"条件已添加：{cond.Summary()}（共 {_genConds.Count} 条）";
        }
        _genEditIndex = -1;
        RefreshGenCondList();
    }

    /// <summary>元素事件条件的「读取当前值」：按该条件目标元素定位实时读值填入期望值。</summary>
    private void BtnGenReadCurrent_Click(object sender, RoutedEventArgs e)
    {
        if (_readElementProperty is null)
        { TxtError.Text = "无可用的元素解析通道（开始录制或随鼠标捕获后再试）"; return; }
        if (string.IsNullOrEmpty(_genElementSpec))
        { TxtError.Text = "该条件未捕获目标元素"; return; }
        var prop = CboGenProperty.SelectedIndex switch
        {
            1 => "Name", 2 => "RangeValue", 3 => "ToggleState", 4 => "IsEnabled", _ => "Value",
        };
        try
        {
            var value = _readElementProperty(_genElementSpec, prop);
            if (value is null)
            {
                TxtError.Foreground = System.Windows.Media.Brushes.DarkOrange;
                TxtError.Text = "未读到值：元素未找到（可能已关闭/移位）或该属性无值";
                return;
            }
            TxtGenExpected.Text = value;
            TxtError.Foreground = System.Windows.Media.Brushes.Green;
            TxtError.Text = $"当前值已填入期望值：{value}";
        }
        catch (Exception ex)
        {
            TxtError.Foreground = System.Windows.Media.Brushes.Red;
            TxtError.Text = $"读取失败: {ex.Message}";
        }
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
        WireVarCombo(CboInsGenExpr, TxtGenExpr, bare: false);           // 项4 通用触发器变量条件
        WireVarCombo(CboInsGenThreshold, TxtGenThreshold, bare: false);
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
                    ToolTip = $"任务变量（{VarTypes.DisplayName(v.Type)}）{(v.Note.Length > 0 ? $"：{v.Note}" : "")}{(v.DefaultValue.Length > 0 ? $"（初值 {v.DefaultValue}）" : "")}",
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

    /// <summary>弹窗模式联动：默认值/存入变量两行仅输入模式（文本/数值）可见——
    /// 确认/是否模式用不到这两个字段，常驻可见会让人以为要填。</summary>
    private void CboPromptMode_SelectionChanged(object sender, RoutedEventArgs e)
    {
        // XAML 里 SelectedIndex="0" 在 InitializeComponent 解析时即触发本事件，后续控件尚未创建 → 构造期放行
        if (PnlPromptDefault is null || PnlPromptVar is null) return;
        UpdatePromptRows();
    }

    private void UpdatePromptRows()
    {
        var vis = CboPromptMode.SelectedIndex is 2 or 3 ? Visibility.Visible : Visibility.Collapsed;
        PnlPromptDefault.Visibility = vis;
        PnlPromptVar.Visibility = vis;
    }

    /// <summary>时:分:秒 解析（兼容 时:分 与 9:5 这样少位写法）。</summary>
    private static readonly string[] TimeFormats = { @"hh\:mm\:ss", @"h\:mm\:ss", @"hh\:mm", @"h\:mm" };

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
                    case 2: // 截至时间：日历日期 + 时:分:秒（未选日期=今天；时刻已过按次日）
                        var inv0 = System.Globalization.CultureInfo.InvariantCulture;
                        if (!TimeSpan.TryParseExact(TxtLoopDeadlineTime.Text.Trim(), TimeFormats, inv0, out var dlTod))
                        { TxtError.Text = "截至时间格式无效：应为 时:分:秒（如 18:00:00）"; return; }
                        var dlDate = DpLoopDeadlineDate.SelectedDate ?? DateTime.Now.Date;
                        var dlAt = dlDate.Date + dlTod;
                        if (dlAt <= DateTime.Now) dlAt = dlAt.AddDays(1); // 今天已过 → 次日同时刻
                        _node.LoopEndMode = LoopEndModes.Deadline;
                        _node.LoopDeadline = dlAt;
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
                if (DpTriggerDate.SelectedDate is null) { TxtError.Text = "请选择触发日期（日历）"; return; }
                if (!TimeSpan.TryParseExact(TxtTriggerTime.Text.Trim(), TimeFormats,
                        System.Globalization.CultureInfo.InvariantCulture, out var tod))
                { TxtError.Text = "触发时间格式无效：应为 时:分:秒（如 09:30:00）"; return; }
                if (tod >= TimeSpan.FromDays(1)) { TxtError.Text = "触发时间须在 24 小时内"; return; }
                _node.TriggerAt = DpTriggerDate.SelectedDate.Value.Date + tod;
                break;

            case StepKinds.Trigger when _node.GeneralTrigger is not null:
                // 项4（批2）：通用触发器——条件组 + 组合/边沿/防抖/冷却 整组写回
                if (_genConds.Count == 0)
                { TxtError.Text = "请至少配置并「保存条件」1 条触发条件"; return; }
                if (!int.TryParse(TxtGenHold.Text.Trim(), out var gh) || gh < 0)
                { TxtError.Text = "防抖须为 ≥0 的整数（毫秒，0=立即）"; return; }
                if (!int.TryParse(TxtGenCooldown.Text.Trim(), out var gcd) || gcd < 0)
                { TxtError.Text = "冷却须为 ≥0 的整数（毫秒，0=单次触发即完成）"; return; }
                if (!int.TryParse(TxtGenTimeout.Text.Trim(), out var gto) || gto < 0)
                { TxtError.Text = "超时须为 ≥0 的整数（秒）"; return; }
                if (!int.TryParse(TxtGenPoll.Text.Trim(), out var gpo) || gpo < 50)
                { TxtError.Text = "轮询间隔须为 ≥50 的整数（毫秒）"; return; }
                _node.GeneralTrigger.Conditions.Clear();
                _node.GeneralTrigger.Conditions.AddRange(_genConds);
                _node.GeneralTrigger.Logic = CboGenLogic.SelectedIndex == 1 ? TriggerLogic.Or : TriggerLogic.And;
                _node.GeneralTrigger.Not = ChkGenNot.IsChecked == true;
                _node.GeneralTrigger.Edge = CboGenEdge.SelectedIndex switch
                {
                    1 => TriggerEdges.Fall, 2 => TriggerEdges.Both, _ => TriggerEdges.Rise,
                };
                _node.GeneralTrigger.HoldMs = gh;
                _node.GeneralTrigger.CooldownMs = gcd;
                _node.GeneralTrigger.TimeoutSec = gto;
                _node.GeneralTrigger.PollIntervalMs = gpo;
                break;

            case StepKinds.Trigger:
                if (!int.TryParse(TxtTimeout.Text, out var to) || to < 0) { TxtError.Text = "超时须为 ≥0 的整数（秒）"; return; }
                if (CboTriggerChannel.SelectedIndex == 1)
                {
                    // pixels 帧差通道（spec v3 阶段④）：监控点 spec + 阈值/去抖
                    if (string.IsNullOrEmpty(_pixelsSpecUsed))
                    { TxtError.Text = "请先点「取鼠标落点」选定监控点（3 秒内移到目标位置）"; return; }
                    if (!double.TryParse(TxtPixelsThreshold.Text.Trim(), out var th) || th <= 0 || th > 100)
                    { TxtError.Text = "变化阈值须为 (0,100] 的百分比数值"; return; }
                    if (!int.TryParse(TxtPixelsDebounce.Text, out var db) || db < 1)
                    { TxtError.Text = "去抖须为 ≥1 的整数（连续超阈采样次数）"; return; }
                    _node.Trigger = new ElementTriggerSpec
                    {
                        ElementSpec = _pixelsSpecUsed,
                        ElementName = $"「{_pixelsTitle}」",
                        Property = "FrameDiff",   // pixels 通道无 UIA 属性：占位值，运行端按 IsPixels 分流
                        Condition = "Changed",
                        TimeoutSec = to,
                        PixelsThresholdPct = th,
                        PixelsDebounce = db,
                    };
                    break;
                }
                if (string.IsNullOrEmpty(_elementSpecUsed)) { TxtError.Text = "目标元素未捕获（录制/捕获中点蓝框烧杯按钮）"; return; }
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
                _node.ScreenshotFastMode = ChkShotFastMode.IsChecked == true; // 项3：快速捕获随确认写回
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
}
