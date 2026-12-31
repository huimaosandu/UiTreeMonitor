// 步骤编辑弹窗：按 Kind 显示循环/延时/定时/触发器配置区，写回 StepNode
// 触发器目标元素由蓝框烧杯捕获（随鼠标捕获/录制中悬停点烧杯），弹窗只读展示 + 实时读值验证
// pixels 帧差通道（spec v3 阶段④）：监控点由"取鼠标落点"现取（sig[0]+winrect+相对点），阈值/去抖可调
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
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
    /// <summary>任务变量声明（名称 → 初值/说明）：下拉选择用；null/空=级联只有步骤条目、bare 下拉为空。</summary>
    private readonly IReadOnlyList<TaskVariable>? _taskVars;
    /// <summary>步骤产出变量目录（20261225；20261228 字段英文化）：之前每步的 Result/Ok/StartTime/EndTime + 特有产出；
    /// null/空=无目录（级联步骤下拉只剩「任务变量」项）。</summary>
    private readonly IReadOnlyList<StepVarEntry>? _stepVars;
    /// <summary>跳转步骤所在层列表（20261230）：候选目标=本步之后启用的兄弟步骤；null=非跳转步骤。</summary>
    private readonly List<StepNode>? _siblingSteps;

    public bool Saved { get; private set; }

    /// <summary>触发器节点须传入烧杯捕获的元素定位；循环/延时/定时元素参数可传空；
    /// taskVariables=任务变量声明（编辑弹窗的"选变量"下拉数据源）；
    /// position=步骤序号文案（如 "3" 或 "1.2"，标题里标识编辑的是哪一步）；isNew=插入流程（标题用"新增"）；
    /// stepVars=步骤产出变量目录（StepVarCatalog.Build 产物，全弹窗"选变量"下拉的步骤条目来源）；
    /// siblingSteps=跳转步骤所在父列表（候选目标来源，只列其后的启用步骤）。</summary>
    public StepEditDialog(StepNode node, string elementSpec = "", string elementName = "",
        Func<string, string?>? readProperty = null, IReadOnlyList<TaskVariable>? taskVariables = null,
        string position = "", bool isNew = false, IReadOnlyList<StepVarEntry>? stepVars = null,
        List<StepNode>? siblingSteps = null)
    {
        InitializeComponent();
        _node = node;
        _elementSpec = elementSpec;
        _elementName = elementName;
        _readProperty = readProperty;
        _taskVars = taskVariables;
        _stepVars = stepVars;
        _siblingSteps = siblingSteps;

        WireVarCombos();
        RebuildVarPickers();      // 统一级联：步骤下拉条目（"选择步骤…"占位 + 各步 + 任务变量）+ bare 下拉任务变量
        RebuildGenStepCombo();    // 触发变量下拉（占位 + 之前各步；选中后再级联该步变量）
        RebuildCondStepCombo();   // 条件变量下拉（20261230 表达式版：默认聚合 + 之前各步，与触发器同款级联）
        FillGenOpClass();         // 计算符号分类下拉（XAML 无条目；构造期 SelectedIndex 事件里符号下拉未建，须显式填）

        // ★ 标题必须标识"编辑的是哪一步"：头部=种类 + 序号 + 显示名全文；
        // 窗口标题栏只留短标题（动词+种类+序号）——与头部一字不差会把头部文字整行重复一遍
        var kindText = node.Kind switch
        {
            StepKinds.Loop => "循环体",
            StepKinds.Delay => "延时",
            StepKinds.Timer => "定时器",
            StepKinds.Trigger when node.GeneralTrigger is not null => "触发器",
            StepKinds.Trigger => "元素触发器（旧版）",
            StepKinds.Monitor => "监控采样步骤",
            StepKinds.Screenshot => "截图步骤",
            StepKinds.Notification => "通知步骤",
            StepKinds.Prompt => "弹窗步骤",
            StepKinds.ReadValue => "读值步骤",
            StepKinds.Calc => "计算步骤",
            StepKinds.Condition => node.CondRole switch
            {
                CondRoles.ElseIf => "否则若（elseif）",
                CondRoles.Else => "否则（else）",
                _ => "条件判断",
            },
            StepKinds.Parallel => "并行组",
            StepKinds.Goto => "步骤跳转",
            StepKinds.SetVar => "变量步骤",
            _ => "步骤",
        };
        var verb = isNew ? "新增" : "编辑";
        var at = position.Length > 0 ? $"（第 {position} 步）" : "";
        TxtTitle.Text = $"{verb}{kindText}{at} · {node.DisplayText}";
        Title = $"{verb}{kindText}{at}";
        // 副标题=该类步骤的执行语义（第一眼就知道这步是干什么的）
        TxtSubtitle.Text = node.Kind switch
        {
            StepKinds.Loop => "运行到此步重复执行子步骤，直到结束条件满足；每轮间隔可调",
            StepKinds.Delay => "运行到此步暂停指定时长后继续",
            StepKinds.Timer => "运行到此步等待到指定时刻再继续；时刻已过=立即继续",
            StepKinds.Trigger when node.GeneralTrigger is not null => "触发器=when：在超时时限内轮询判断触发条件，满足即执行其子步骤（「值触发」页签=插入变量与计算符号组合表达式，可手编辑；「定时器」页签=等间隔/到时刻的纯时间触发；「键盘触发」页签=按下快捷键组合即触发，后台也响应）。超时可调（秒/分/时，0=永远等待），超时=该步失败并中止任务；只判断一次的 if 结构请用「条件判断」步骤。元素触发请用「元素监控采样 + 条件判断」组合",
            StepKinds.Trigger => "轮询监控目标（元素属性 / pixels 帧差），条件满足后执行其子步骤；超时=该步失败并中止任务（旧版触发器，仍兼容运行）",
            StepKinds.Monitor => "运行到此步读一次目标属性，按提取规则出值（默认不存变量；哪条规则需要引用就在哪条填存入变量名；旧任务按 {首名}/{首名.序} 回落）；重复采样用外层 循环/定时器 控制（单拍语义）",
            StepKinds.Screenshot => "运行到此步按目标元素定位实时截图保存；完整路径存入 {lastResult}，后续步骤可在步骤下拉选 Result 引用",
            StepKinds.Notification => "运行到此步右下角弹 Windows 式通知，任务继续不等待",
            StepKinds.Prompt => "运行到此步暂停任务、弹窗等待用户应答；用户点取消=该步失败、任务中止",
            StepKinds.ReadValue => "按目标元素定位读取属性值存入变量，供后续步骤以 {变量名} 引用",
            StepKinds.Calc => "算术表达式（可引用 {变量}）求值后存入变量，供条件判断与动作参数使用",
            StepKinds.Condition => "分支链=每行一个分支（if → elif… → else）：执行到链头时逐行判断，满足=执行该分支子步骤，不满足=顺延下一分支，全不满足=整段跳过继续",
            StepKinds.Parallel => "组内子步骤各自线程并发执行，全部结束才继续；任一失败=组失败（编辑入口已拦截：本步骤无参数可配）",
            StepKinds.Goto => "执行到此步跳过中间步骤、从目标步骤继续；只允许向后跳（同层内；在循环/触发器里可跳到容器外根级目标=提前结束容器）",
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
                // 20261229 表达式改版：载入触发条件（表达式/旧结构化条件自动转换/纯时间条件反填时间面板）
                PnlGenTrigger.Visibility = Visibility.Visible;
                FillClockCombo(CboGenHour, 23, 9);   // 时钟选择默认 09:30:00（纯时间条件载入时反填）
                FillClockCombo(CboGenMinute, 59, 30);
                FillClockCombo(CboGenSecond, 59, 0);
                var g = node.GeneralTrigger;
                // 高级编辑区（边沿/防抖/冷却/轮询）已删：沿用已存值，不反填不覆盖；超时可编辑（20261230）——反填数值+最合适单位
                LoadGenTriggerBody(g);
                LoadGenTimeout(g.TimeoutSec);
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
                ChkShotAppendTime.IsChecked = node.ScreenshotAppendTime; // 20261230：时间后缀勾选态回显
                UpdateShotAppendTimeGate(); // 文件名留空=强制勾选且禁用（先于用户改文件名也要成立）
                ChkShotFastMode.IsChecked = node.ScreenshotFastMode; // 项3：快速捕获勾选态回显
                TxtShotBeatEveryN.Text = Math.Max(1, node.ScreenshotBeatEveryN).ToString(); // 方案A2：每 N 拍一张回显
                break;

            case StepKinds.Notification:
                PnlNotify.Visibility = Visibility.Visible;
                TxtNotifyTitle.Text = node.NotifyTitle;
                TxtNotifyText.Text = node.NotifyText;
                TxtNotifyDuration.Text = node.NotifyDurationSec.ToString();
                CboNotifyLevel.SelectedIndex = node.NotifyLevel switch
                {
                    NotifyLevels.Success => 1, NotifyLevels.Fail => 2, NotifyLevels.Warn => 3, _ => 0,
                };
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
                // 20261230 行式分支链编辑器：按 _node 所在链建行（每行=角色+表达式+＋/−）；
                // 旧任务 Left/Op/Right 单比较 → 行内自动转表达式文本（确认后写 ConditionExpr 清旧字段）
                LoadCondChainRows();
                FillCondOpClass(); // 计算符号分类下拉（XAML 无条目——构造期显式填）
                break;

            case StepKinds.SetVar:
                PnlSetVar.Visibility = Visibility.Visible;
                TxtSetVarName.Text = node.VarName;
                TxtSetValue.Text = node.VarValue;
                break;

            case StepKinds.Goto:
                PnlGoto.Visibility = Visibility.Visible;
                LoadGotoTargets();
                break;
        }
    }

    /// <summary>跳转候选目标：同层列表里位于本步之后、且启用的步骤（引擎契约：只许同层向后跳；
    /// 目标是容器步骤也可以——跳进去从头执行）。已配置的目标若不在候选里（如被禁用）仍列出并标注，便于改配。</summary>
    private void LoadGotoTargets()
    {
        _gotoCandidates.Clear();
        CboGotoTarget.Items.Clear();
        if (_siblingSteps is null) return;
        var selfIdx = _siblingSteps.IndexOf(_node);
        for (var i = selfIdx + 1; i < _siblingSteps.Count; i++)
        {
            var s = _siblingSteps[i];
            if (!s.IsEnabled && s.Id != _node.TargetStepId) continue;
            _gotoCandidates.Add(s);
            CboGotoTarget.Items.Add($"[{i - selfIdx}] {(s.IsEnabled ? "" : "（已禁用）")}{s.DisplayText}");
        }
        // 反填已配置目标
        var cur = _gotoCandidates.FindIndex(s => s.Id == _node.TargetStepId);
        if (cur >= 0) CboGotoTarget.SelectedIndex = cur;
    }

    private readonly List<StepNode> _gotoCandidates = new();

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

    // ==== 通用触发器条件编辑（20261229 表达式改版，用户草图）：多行表达式 + 插入变量 + 计算符号 ====
    // 触发条件=表达式单源（TriggerExpression 语法：&& || ! ( )、== != > >= < <=、包含/不包含/正则匹配）；
    // ⏱时间=纯时间触发（存旧版 Time 条件）；保存时 TriggerExpression.DryRun 校验语法（错误带位置）。

    /// <summary>计算符号分类下拉填充：比较/计算/布尔/集合（XAML 无条目——构造期显式填一次并置 0 级联）。</summary>
    private void FillGenOpClass()
    {
        if (CboGenOpClass is null || CboGenOpSym is null) return;
        PopulateOpClasses(CboGenOpClass);
        CboGenOpClass.SelectedIndex = 0; // 触发级联填符号下拉
        if (CboGenOpSym.Items.Count == 0) PopulateOpSyms(CboGenOpSym, 0); // 兜底：SelectionChanged 未触发时也保证符号有值
    }

    /// <summary>计算符号分类下拉条目（触发器/条件判断共用；之前 XAML 无条目且未填 → 下拉是空的）。</summary>
    private static void PopulateOpClasses(System.Windows.Controls.ComboBox classCombo)
    {
        if (classCombo.Items.Count > 0) return;
        foreach (var label in new[] { "比较", "计算", "布尔", "集合" })
            classCombo.Items.Add(new System.Windows.Controls.ComboBoxItem { Content = label });
    }

    /// <summary>计算符号集（20261229 用户指令二改：比较符号归「比较」；「计算」=加减乘除取余等常用算术；
    /// 布尔/集合保留。20261229 用户明示"使用符号不要使用文字"——仅 包含/不包含/正则匹配 是无通用符号的保留短词）。
    /// 二元符插入时两侧带空格，! 与括号原样。</summary>
    private static readonly (string Label, string Sym)[] GenSymsCmp =
    {
        ("== 等于", "=="), ("!= 不等于", "!="), ("> 大于", ">"), (">= 大于等于", ">="), ("< 小于", "<"), ("<= 小于等于", "<="),
        ("包含", "包含"), ("不包含", "不包含"), ("正则匹配", "正则匹配"),
    };
    private static readonly (string Label, string Sym)[] GenSymsCalc =
    {
        ("+ 加", "+"), ("- 减", "-"), ("* 乘", "*"), ("/ 除", "/"), ("% 取余", "%"), ("( 括号开", "("), (") 括号闭", ")"),
    };
    private static readonly (string Label, string Sym)[] GenSymsBool =
    {
        ("! 取反", "!"), ("（裸写变量=为真）", ""),
    };
    private static readonly (string Label, string Sym)[] GenSymsSet =
    {
        ("&& 且", "&&"), ("|| 或", "||"), ("! 非", "!"), ("( 括号开", "("), (") 括号闭", ")"),
    };

    /// <summary>符号集填入指定符号下拉（触发器与条件判断编辑器共用，20261230 表达式版）。</summary>
    private static void PopulateOpSyms(System.Windows.Controls.ComboBox symCombo, int classIndex)
    {
        var set = classIndex switch { 1 => GenSymsCalc, 2 => GenSymsBool, 3 => GenSymsSet, _ => GenSymsCmp };
        symCombo.Items.Clear();
        foreach (var (label, sym) in set)
            symCombo.Items.Add(new System.Windows.Controls.ComboBoxItem
            { Content = label, Tag = sym, ToolTip = sym.Length > 0 ? sym : null });
    }

    /// <summary>选中的符号插到目标表达式光标处（二元符带空格；空 Tag=说明条目不插入），插完符号下拉复位。</summary>
    private static void InsertSelectedSym(System.Windows.Controls.TextBox target, System.Windows.Controls.ComboBox symCombo)
    {
        if (symCombo.SelectedItem is not System.Windows.Controls.ComboBoxItem it) return;
        if (it.Tag is not string sym || sym.Length == 0) { symCombo.SelectedIndex = -1; return; }
        var padded = sym is "&&" or "||" or "==" or "!=" or ">" or ">=" or "<" or "<="
            or "+" or "-" or "*" or "/" or "%"
            or "包含" or "不包含" or "正则匹配" ? $" {sym} " : sym;
        InsertText(target, padded);
        symCombo.SelectedIndex = -1; // 复位：同一符号可反复插入
    }

    /// <summary>计算符号分类下拉切换 → 级联填充符号下拉（构造期未建完放行，同 CboLoopEnd 模式）。</summary>
    private void CboGenOpClass_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CboGenOpSym is null || CboGenOpClass is null) return;
        PopulateOpSyms(CboGenOpSym, CboGenOpClass.SelectedIndex);
        CboGenOpSym.SelectedIndex = -1;
    }

    /// <summary>「插入」按钮：把选中的符号插到触发表达式光标处。</summary>
    private void BtnGenOpInsert_Click(object sender, RoutedEventArgs e)
        => InsertSelectedSym(TxtGenExpr, CboGenOpSym);

    /// <summary>「插入」按钮（用户草图）：把选中的变量引用插到表达式光标处（不整替——可多次插入组合条件）。
    /// 未选中=静默不动。</summary>
    private void BtnGenVarInsert_Click(object sender, RoutedEventArgs e)
    {
        if (CboGenVar.SelectedItem is System.Windows.Controls.ComboBoxItem it && it.Tag is StepVarEntry entry)
            InsertText(TxtGenExpr, entry.Insert);
    }

    /// <summary>时钟下拉填充："00".."max" 两位数（构造期反填当前值）。</summary>
    private static void FillClockCombo(System.Windows.Controls.ComboBox combo, int max, int selected)
    {
        for (var i = 0; i <= max; i++)
            combo.Items.Add(i.ToString("00"));
        combo.SelectedIndex = Math.Min(selected, max);
    }

    /// <summary>时钟三下拉的当前时刻（未选=0）。</summary>
    private TimeSpan ClockTime => new(
        CboGenHour.SelectedIndex < 0 ? 0 : CboGenHour.SelectedIndex,
        CboGenMinute.SelectedIndex < 0 ? 0 : CboGenMinute.SelectedIndex,
        CboGenSecond.SelectedIndex < 0 ? 0 : CboGenSecond.SelectedIndex);

    /// <summary>时钟三下拉反填。</summary>
    private void SetClock(TimeSpan tod)
    {
        CboGenHour.SelectedIndex = Math.Min(tod.Hours, 23);
        CboGenMinute.SelectedIndex = Math.Min(tod.Minutes, 59);
        CboGenSecond.SelectedIndex = Math.Min(tod.Seconds, 59);
    }

    /// <summary>触发变量下拉选中（级联第一级）：占位=列出任务级变量（时间变量等）；
    /// 实际步骤=刷新出该步产出变量 + 任务级变量（「插入」按钮填入光标处）。
    /// 纯时间触发走「定时器」页签，与本下拉无关。</summary>
    private void CboGenVarStep_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        // 构造期（后续面板未创建）放行（同 CboLoopEnd 模式）
        if (CboGenVar is null || TxtGenExpr is null) return;
        if (CboGenVarStep.SelectedItem is not System.Windows.Controls.ComboBoxItem it) return;
        var tag = it.Tag as string;
        if (!string.IsNullOrEmpty(tag))
        {
            CboGenVar.IsEnabled = true;
            FillGenVarCombo(tag);
        }
        else
        {
            // 「步骤」占位：也列出任务级变量（时间变量等不来源于步骤；没有任务变量时禁用品）
            FillGenVarCombo("");
        }
    }

    /// <summary>时间方式切换：间隔 / 绝对时刻（日历+时钟）。SelectedIndex="0" 构造期触发 → 放行。</summary>
    private void CboGenTimeMode_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (PnlGenTimeInterval is null || PnlGenTimeAbs is null) return;
        PnlGenTimeInterval.Visibility = CboGenTimeMode.SelectedIndex == 1 ? Visibility.Collapsed : Visibility.Visible;
        PnlGenTimeAbs.Visibility = CboGenTimeMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>载入触发条件体（构造期）：表达式优先；旧版变量条件自动转表达式文本；纯时间条件反填时间面板。
    /// 时间/元素等无法进表达式的旧条件 → 橙色警告「保存后随表达式生效移除」。</summary>
    private void LoadGenTriggerBody(GeneralTriggerSpec g)
    {
        var varConds = g.Conditions.Where(c => c.Source == TriggerSources.Var).ToList();
        var warn = false;
        if (g.Expression.Length > 0 || varConds.Count > 0)
        {
            TxtGenExpr.Text = g.Expression.Length > 0 ? g.Expression : GenExpressionFromConditions(g);
            CboGenVarStep.SelectedIndex = 0; // 占位中性态（表达式框恒可直接编辑，无「手写」条目）
            TabGenMode.SelectedIndex = 0; // 值触发页签
            warn = g.Conditions.Any(c => c.Source is TriggerSources.Time or TriggerSources.Element or TriggerSources.Key);
        }
        else if (g.Conditions.FirstOrDefault(c => c.Source == TriggerSources.Key) is { } kc)
        {
            // ⌨ 键盘条件 → 反填键盘触发页签（多条键盘条件只取第一条，其余保存时丢弃——键盘条件单条）
            TxtGenKey.Text = kc.KeyCombo;
            CboGenVarStep.SelectedIndex = 0;
            TabGenMode.SelectedIndex = 2; // 键盘触发页签
            warn = g.Conditions.Any(c => c.Source is TriggerSources.Time or TriggerSources.Element);
        }
        else if (g.Conditions.FirstOrDefault(c => c.Source == TriggerSources.Time) is { } tc)
        {
            // 纯时间条件 → 反填定时器页签（多条时间条件只取第一条进面板，其余保存时丢弃——时间条件单条）
            LoadTimeCondToEditor(tc);
            CboGenVarStep.SelectedIndex = 0;
            TabGenMode.SelectedIndex = 1; // 定时器页签
            warn = g.Conditions.Any(c => c.Source is TriggerSources.Element or TriggerSources.Key);
        }
        else
        {
            CboGenVarStep.SelectedIndex = 0;
            TabGenMode.SelectedIndex = 0;    // 值触发页签
        }
        TxtGenLegacyWarn.Visibility = warn ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>旧版结构化变量条件 → 表达式文本：逐条转片段（比较符归一为符号），按 Logic 用 && / || 连接，
    /// Not=整体 !(...) 包裹。时间/元素条件无法进表达式，不参与转换（载入侧已警告移除）。</summary>
    private static string GenExpressionFromConditions(GeneralTriggerSpec g)
    {
        var parts = g.Conditions.Where(c => c.Source == TriggerSources.Var)
            .Select(ConditionToExprText).ToList();
        if (parts.Count == 0) return "";
        var joined = string.Join(g.Logic == TriggerLogic.Or ? " || " : " && ", parts);
        return g.Not ? $"!({joined})" : joined;
    }

    /// <summary>单条旧版变量条件 → 表达式片段（布尔=裸写/取反；包含族=保留短词；其余=符号比较，阈值一律单引号字符串）。</summary>
    private static string ConditionToExprText(TriggerCondition c)
    {
        var e = c.Expression.Trim();
        return c.Op switch
        {
            TriggerOps.IsTrue => $"({e})",
            TriggerOps.IsFalse => $"!({e})",
            TriggerOps.NotContains => $"{e} 不包含 '{c.Threshold}'",
            TriggerOps.Regex => $"{e} 正则匹配 '{c.Threshold}'",
            ConditionOps.Contains => $"{e} 包含 '{c.Threshold}'",
            _ => $"{e} {SymbolOfOp(c.Op)} '{c.Threshold}'",
        };
    }

    /// <summary>引擎比较键 → 表达式符号（= → ==、≠ → !=、≥ → >=、≤ → <=；> < 原样）。</summary>
    private static string SymbolOfOp(string op) => op switch
    {
        ConditionOps.Equal => "==", ConditionOps.NotEqual => "!=",
        ConditionOps.GreaterOrEqual => ">=", ConditionOps.LessOrEqual => "<=",
        ConditionOps.Less => "<", _ => ">",
    };

    /// <summary>旧版时间条件 → 反填时间面板（间隔自动选最合适单位；绝对时刻=日历+时钟）。</summary>
    private void LoadTimeCondToEditor(TriggerCondition c)
    {
        if (c.TimeMode == TriggerTimeModes.Absolute)
        {
            CboGenTimeMode.SelectedIndex = 1;
            var at = c.At == default ? DateTime.Now.AddMinutes(5) : c.At;
            DpGenAtDate.SelectedDate = at.Date;
            SetClock(at.TimeOfDay);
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
    }

    /// <summary>时间面板当前内容 → Time 条件（校验失败=null + 错误文案；保存路径专用）。</summary>
    private TriggerCondition? BuildTimeCondFromEditor(out string error)
    {
        error = "";
        if (CboGenTimeMode.SelectedIndex == 1)
        {
            // 绝对时刻：日历选日期 + 时/分/秒时钟选择（未选日期=今天；已过不拦——等待开始已过=立即满足是合法语义）
            if (DpGenAtDate.SelectedDate is null) { error = "请选择时刻的日期（日历）"; return null; }
            return new TriggerCondition
            {
                Source = TriggerSources.Time,
                TimeMode = TriggerTimeModes.Absolute,
                At = DpGenAtDate.SelectedDate.Value.Date + ClockTime,
            };
        }
        if (!double.TryParse(TxtGenInterval.Text.Trim(), out var iv) || iv <= 0)
        { error = "等待间隔须为 >0 的数值"; return null; }
        var unitMs = CboGenIntervalUnit.SelectedIndex switch { 2 => 60_000.0, 1 => 1_000.0, _ => 1.0 };
        var totalMs = (int)Math.Round(iv * unitMs);
        if (totalMs <= 0) { error = "等待间隔数值过小（换算后不足 1 毫秒）"; return null; }
        return new TriggerCondition
        {
            Source = TriggerSources.Time,
            TimeMode = TriggerTimeModes.Interval,
            IntervalMs = totalMs,
        };
    }

    /// <summary>超时反填（20261230）：从大到小选"整除不丢精度"的单位（时→分→秒），小数 0.### 兜底；
    /// 0=永远等待（原样显示 0）。</summary>
    private void LoadGenTimeout(int timeoutSec)
    {
        if (timeoutSec <= 0)
        {
            TxtGenTimeout.Text = "0";
            CboGenTimeoutUnit.SelectedIndex = 0;
            return;
        }
        if (timeoutSec % 3_600 == 0)
        { CboGenTimeoutUnit.SelectedIndex = 2; TxtGenTimeout.Text = (timeoutSec / 3_600).ToString(); }
        else if (timeoutSec % 60 == 0)
        { CboGenTimeoutUnit.SelectedIndex = 1; TxtGenTimeout.Text = (timeoutSec / 60).ToString(); }
        else
        { CboGenTimeoutUnit.SelectedIndex = 0; TxtGenTimeout.Text = timeoutSec.ToString(); }
    }

    /// <summary>超时当前内容 → 秒数（校验失败=null + 错误文案；保存路径专用；0=永远等待）。</summary>
    private int? BuildGenTimeoutSec(out string error)
    {
        error = "";
        if (!double.TryParse(TxtGenTimeout.Text.Trim(), out var v) || v < 0)
        { error = "超时须为 ≥0 的数值（0=永远等待）"; return null; }
        var unitSec = CboGenTimeoutUnit.SelectedIndex switch { 1 => 60.0, 2 => 3_600.0, _ => 1.0 };
        var total = (int)Math.Round(v * unitSec);
        if (total < 0) { error = "超时数值过大"; return null; }
        return total;
    }

    // ==== 变量选择（统一级联契约，20261228）：全弹窗"插变量"下拉一律 [步骤▼][变量▼] 两级——
    //      先选步骤，变量下拉只列该步产出（步骤字段 Result/Ok/StartTime/EndTime + 特有产出）。
    //      默认不特意选步骤=聚合三件套 {ok}/{startTime}/{endTime}（20261228 用户定口径）；编辑第一步（前面无步骤）=灰字占位。
    //      步骤下拉只列步骤（占位/任务变量项不进列表）；「存入变量名」类（bare）只列任务变量。
    //      全局内置变量不再进选择列表（lastResult/lastOk 引擎仍维护供旧引用；index/total 只在循环语境由运行器写入）。====

    /// <summary>全部"选变量"注册表：(变量下拉, 步骤下拉, 目标输入框, bare)。
    /// StepCombo=null（bare=true，"存入变量名"字段）=只列任务变量名；其余=级联（步骤下拉选中后刷新变量下拉）。</summary>
    private readonly List<(System.Windows.Controls.ComboBox VarCombo, System.Windows.Controls.ComboBox? StepCombo, System.Windows.Controls.TextBox Target, bool Bare)> _varCombos = new();

    private void WireVarCombos()
    {
        // 插入类：级联（步骤下拉 → 变量下拉 → 插入光标处）。XAML 约定：步骤下拉紧跟在同 DockPanel 变量下拉之后
        (System.Windows.Controls.ComboBox Var, System.Windows.Controls.TextBox Target)[] cascades =
        {
            (CboInsNotifyTitle, TxtNotifyTitle),
            (CboInsNotifyText, TxtNotifyText),
            (CboInsShotDir, TxtShotDir),
            (CboInsShotFile, TxtShotFile),
            (CboInsPromptTitle, TxtPromptTitle),
            (CboInsPromptText, TxtPromptText),
            (CboInsPromptDefault, TxtPromptDefault),
            (CboInsCalcExpr, TxtCalcExpression),
            (CboInsSetValue, TxtSetValue),
        };
        foreach (var (varCombo, target) in cascades)
        {
            var stepCombo = StepPickerOf(varCombo);
            _varCombos.Add((varCombo, stepCombo, target, Bare: false));
            if (stepCombo is not null)
                stepCombo.SelectionChanged += (_, _) => FillCascadeVarCombo(varCombo, stepCombo);
        }
        // 存入变量名类：只列任务变量名（写目标；步骤字段引用不适用于"声明一个名字"）
        _varCombos.Add((CboPickPromptVar, null, TxtPromptVarName, true));
        _varCombos.Add((CboPickReadVar, null, TxtReadVarName, true));
        _varCombos.Add((CboPickCalcVar, null, TxtCalcVarName, true));
        _varCombos.Add((CboPickSetVarName, null, TxtSetVarName, true));
        foreach (var (varCombo, _, target, bare) in _varCombos)
        {
            varCombo.SelectionChanged += (_, _) =>
            {
                if (varCombo.SelectedItem is not System.Windows.Controls.ComboBoxItem it) return;
                if (it.Tag as string == "(PLACEHOLDER)") return; // 禁用态占位条目：不插入、不复位（保持占位可见）
                // 步骤产出条目（Tag=含花括号的插入文本）字面插入；普通变量按 bare 决定是否包 {}
                var text = it.Tag as string
                    ?? (it.Content as string is string name ? (bare ? name : "{" + name + "}") : null);
                if (text is not null)
                    InsertText(target, text);
                varCombo.SelectedIndex = -1; // 复位：同一变量可反复点选
            };
        }
    }

    /// <summary>变量下拉左侧的级联步骤下拉（XAML 约定：同 DockPanel 里声明在变量下拉之后的第一个 ComboBox）。</summary>
    private static System.Windows.Controls.ComboBox? StepPickerOf(System.Windows.Controls.ComboBox varCombo)
    {
        if (varCombo.Parent is not System.Windows.Controls.DockPanel panel) return null;
        var after = false;
        foreach (var child in panel.Children)
        {
            if (ReferenceEquals(child, varCombo)) { after = true; continue; }
            if (after && child is System.Windows.Controls.ComboBox c) return c;
        }
        return null;
    }

    /// <summary>级联第二级：步骤下拉选中 → 变量下拉刷新出该步产出（并始终追加任务变量）；未选（默认态）→
    /// 列聚合条目 + 任务变量（见 FillAggregateVarCombo）。</summary>
    private void FillCascadeVarCombo(System.Windows.Controls.ComboBox varCombo, System.Windows.Controls.ComboBox stepCombo)
    {
        varCombo.Items.Clear();
        varCombo.SelectedIndex = -1;
        if (stepCombo.SelectedItem is not System.Windows.Controls.ComboBoxItem it || it.Tag is not string pos || _stepVars is null)
        {
            FillAggregateVarCombo(varCombo); // 默认态：不特意选步骤=聚合结果变量 + 任务变量
            return;
        }
        foreach (var e in _stepVars.Where(e => e.StepPos == pos))
            varCombo.Items.Add(new System.Windows.Controls.ComboBoxItem
            { Content = e.VarLabel, Tag = e.Insert, ToolTip = $"{e.Desc}，点选插入 {e.Insert}" });
        AddTaskVarsToCascade(varCombo);
        varCombo.IsEnabled = true;
    }

    /// <summary>把任务级变量（变量列表声明）追加到级联变量下拉：时间变量等不来源于步骤，任何步骤都可选。</summary>
    private void AddTaskVarsToCascade(System.Windows.Controls.ComboBox varCombo)
    {
        if (_taskVars is null) return;
        foreach (var v in _taskVars)
            varCombo.Items.Add(TaskVarItem(v));
    }

    /// <summary>默认态（未特意选步骤）变量下拉：有前置步骤时列聚合三件套（{ok}/{startTime}/{endTime}），
    /// 并始终追加任务级变量（时间变量等）；仅当两者都没有时才显示灰字占位“← 前面没有步骤”。</summary>
    private void FillAggregateVarCombo(System.Windows.Controls.ComboBox varCombo)
    {
        var hasPrior = _stepVars?.Any(e => e.StepPos.Length > 0) == true;
        if (hasPrior && _stepVars is not null)
            foreach (var e in _stepVars.Where(e => e.StepPos.Length == 0))
                varCombo.Items.Add(new System.Windows.Controls.ComboBoxItem
                { Content = e.VarLabel, Tag = e.Insert, ToolTip = $"{e.Desc}，点选插入 {e.Insert}" });
        AddTaskVarsToCascade(varCombo);
        if (varCombo.Items.Count > 0)
        {
            varCombo.IsEnabled = true;
            return;
        }
        varCombo.Items.Add(new System.Windows.Controls.ComboBoxItem
        { Content = "← 前面没有步骤", Foreground = System.Windows.Media.Brushes.Gray, Tag = "(PLACEHOLDER)" });
        varCombo.SelectedIndex = 0;
        varCombo.IsEnabled = false;
    }

    /// <summary>任务变量下拉条目（名字 + 类型/说明/初值 tooltip），级联「任务变量」与 bare 下拉共用。</summary>
    private static System.Windows.Controls.ComboBoxItem TaskVarItem(TaskVariable v) => new()
    {
        Content = v.Name,
        ToolTip = v.Type == VarTypes.Time
            ? $"任务变量（时间，引用时取运行此刻时间，格式 {v.TimeFormat}）{(v.Note.Length > 0 ? $"：{v.Note}" : "")}"
            : $"任务变量（{VarTypes.DisplayName(v.Type)}）{(v.Note.Length > 0 ? $"：{v.Note}" : "")}{(v.DefaultValue.Length > 0 ? $"（初值 {v.DefaultValue}）" : "")}",
    };

    /// <summary>初始化全部注册表下拉：级联步骤下拉填条目（默认「选择步骤…」占位），bare 下拉填任务变量。</summary>
    private void RebuildVarPickers()
    {
        foreach (var (varCombo, stepCombo, _, bare) in _varCombos)
        {
            if (stepCombo is null)
            {
                if (bare && _taskVars is not null)
                    foreach (var v in _taskVars)
                        varCombo.Items.Add(TaskVarItem(v));
                continue;
            }
            // 只列之前各步骤（20261228 三改：「选择步骤…」占位与「任务变量」不再进列表——列表里重复出现是噪音；
            // 任务变量走"存入变量名"下拉与变量列表，引用可手打 {名}）。默认态（不选步骤）=聚合 ok/startTime/endTime
            foreach (var (pos, label) in StepPosLabels())
                stepCombo.Items.Add(new System.Windows.Controls.ComboBoxItem
                { Content = $"步骤{pos}·{label}", Tag = pos, ToolTip = $"选中后右边列出步骤{pos}产出的变量；不选（默认）=全部聚合：ok / startTime / endTime" });
            stepCombo.SelectedIndex = -1;
            FillCascadeVarCombo(varCombo, stepCombo); // 初始即填默认态（聚合条目/占位），不等首次选择
        }
    }

    /// <summary>之前步骤去重清单（序号·短标签），触发步骤下拉与各插入级联的步骤下拉共用。
    /// StepPos=""（聚合 {ok}/{startTime}/{endTime}）不是步骤，不进此清单。</summary>
    private IEnumerable<(string Pos, string Label)> StepPosLabels()
    {
        if (_stepVars is null) yield break;
        foreach (var g in _stepVars.Where(e => e.StepPos.Length > 0).GroupBy(e => e.StepPos))
            yield return (g.Key, g.First().StepLabel);
    }

    /// <summary>触发变量下拉（级联第一级）条目重建（用户草图）：「步骤」占位 + 之前各步骤（序号·短标签）；
    /// 默认停在占位——表达式框空且可编辑（新建不预写变量）。表达式框恒可直接手编，不设「手写」条目（用户指令）。
    /// 纯时间触发在「定时器」页签（定时器=特殊触发器），不占本下拉条目。
    /// 选中实际步骤后由 FillGenVarCombo 级联填充第二级（该步产出变量，「插入」按钮填入表达式光标处）。</summary>
    private void RebuildGenStepCombo()
    {
        if (CboGenVarStep is null) return; // 构造期放行
        CboGenVarStep.Items.Clear();
        CboGenVarStep.Items.Add(new System.Windows.Controls.ComboBoxItem
        { Content = "步骤", Tag = "", ToolTip = "选步骤=级联列出该步产出变量；表达式框可直接手编；纯时间触发请切「定时器」页签" });
        foreach (var (pos, label) in StepPosLabels())
            CboGenVarStep.Items.Add(new System.Windows.Controls.ComboBoxItem
            { Content = $"步骤{pos}·{label}", Tag = pos, ToolTip = $"选中后中间下拉列出步骤{pos}产出的变量" });
        CboGenVarStep.SelectedIndex = 0; // 默认占位：表达式框空且可编辑（新建不预写变量，用户草图）
    }

    /// <summary>级联第二级：触发变量下拉填充所选步骤（pos）产出的条目 + 任务级变量（时间变量等不来源于步骤）；
    /// 未选步骤（pos 空）时也列任务变量，保证第一步也能选时间变量。</summary>
    private void FillGenVarCombo(string pos)
    {
        CboGenVar.Items.Clear();
        CboGenVar.SelectedIndex = -1;
        if (!string.IsNullOrEmpty(pos) && _stepVars is not null)
            foreach (var e in _stepVars.Where(e => e.StepPos == pos))
                CboGenVar.Items.Add(new System.Windows.Controls.ComboBoxItem
                { Content = e.VarLabel, Tag = e, ToolTip = $"{e.Desc}，点选填入 {e.Insert}" });
        if (_taskVars is not null)
            foreach (var e in StepVarCatalog.TaskVarEntries(_taskVars))
                CboGenVar.Items.Add(new System.Windows.Controls.ComboBoxItem
                { Content = e.VarLabel, Tag = e, ToolTip = $"{e.Desc}，点选填入 {e.Insert}" });
        CboGenVar.IsEnabled = CboGenVar.Items.Count > 0;
    }

    /// <summary>把文本插入输入框光标处（光标停在其后）。</summary>
    private static void InsertText(System.Windows.Controls.TextBox box, string text)
    {
        var caret = Math.Min(box.CaretIndex, box.Text.Length);
        box.Text = box.Text.Insert(caret, text);
        box.CaretIndex = caret + text.Length;
        box.Focus();
    }

    // ==== 条件判断表达式编辑器（20261230 表达式版，参考触发器「值触发」页签形态）====
    // 条件判断=if 结构（执行到才判断一次）；触发器=when（时限内轮询）——表达式引擎同源（TriggerExpression）。

    /// <summary>条件变量步骤下拉填充（默认聚合 + 之前各步；与触发器步骤下拉同款级联）。</summary>
    private void RebuildCondStepCombo()
    {
        if (CboCondVarStep is null) return; // 构造期放行
        CboCondVarStep.Items.Clear();
        foreach (var (pos, label) in StepPosLabels())
            CboCondVarStep.Items.Add(new System.Windows.Controls.ComboBoxItem
            { Content = $"步骤{pos}·{label}", Tag = pos, ToolTip = $"选中后右边列出步骤{pos}产出的变量；不选（默认）=全部聚合：ok / startTime / endTime" });
        CboCondVarStep.SelectedIndex = -1;
        FillCondVarCombo(""); // 初始即填默认态（聚合三件套）
    }

    /// <summary>条件变量步骤下拉切换 → 级联填充变量下拉（未选=聚合默认态）。</summary>
    private void CboCondVarStep_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CboCondVar is null || CboCondVarStep is null) return; // 构造期放行
        var pos = CboCondVarStep.SelectedItem is System.Windows.Controls.ComboBoxItem it && it.Tag is string p ? p : "";
        FillCondVarCombo(pos);
    }

    /// <summary>级联第二级：条件变量下拉填充所选步骤（pos）产出的条目（pos 空=聚合三件套）+ 任务级变量
    /// （时间变量等不来源于步骤，前面没有步骤也可选）。</summary>
    private void FillCondVarCombo(string pos)
    {
        CboCondVar.Items.Clear();
        CboCondVar.SelectedIndex = -1;
        if (_stepVars is not null)
            foreach (var e in _stepVars.Where(e => e.StepPos == pos))
                CboCondVar.Items.Add(new System.Windows.Controls.ComboBoxItem
                { Content = e.VarLabel, Tag = e, ToolTip = $"{e.Desc}，点「插入」填入 {e.Insert}" });
        if (_taskVars is not null)
            foreach (var e in StepVarCatalog.TaskVarEntries(_taskVars))
                CboCondVar.Items.Add(new System.Windows.Controls.ComboBoxItem
                { Content = e.VarLabel, Tag = e, ToolTip = $"{e.Desc}，点「插入」填入 {e.Insert}" });
        CboCondVar.IsEnabled = CboCondVar.Items.Count > 0;
    }

    /// <summary>「插入」按钮：把选中的条件变量引用插到表达式光标处（最近点过的行；不整替——可多次插入组合条件）。</summary>
    private void BtnCondVarInsert_Click(object sender, RoutedEventArgs e)
    {
        if (CboCondVar.SelectedItem is System.Windows.Controls.ComboBoxItem it && it.Tag is StepVarEntry entry)
            InsertText(TargetCondExprBox(), entry.Insert);
    }

    /// <summary>条件判断符号分类下拉填充（XAML 无条目——构造期显式填一次；符号集与触发器同源）。</summary>
    private void FillCondOpClass()
    {
        if (CboCondOpClass is null || CboCondOpSym is null) return;
        PopulateOpClasses(CboCondOpClass);
        CboCondOpClass.SelectedIndex = 0; // 级联填符号下拉
        if (CboCondOpSym.Items.Count == 0) PopulateOpSyms(CboCondOpSym, 0); // 兜底：SelectionChanged 未触发时也保证符号有值
    }

    /// <summary>条件判断符号分类下拉切换 → 级联填充符号下拉（构造期放行）。</summary>
    private void CboCondOpClass_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CboCondOpSym is null || CboCondOpClass is null) return;
        PopulateOpSyms(CboCondOpSym, CboCondOpClass.SelectedIndex);
        CboCondOpSym.SelectedIndex = -1;
    }

    /// <summary>「插入」按钮：把选中的符号插到表达式光标处（最近点过的行）。</summary>
    private void BtnCondOpInsert_Click(object sender, RoutedEventArgs e)
        => InsertSelectedSym(TargetCondExprBox(), CboCondOpSym);

    // ==== 行式分支链编辑器（20261230：每行=角色下拉 if/elif/else + 单行表达式 + ＋/−）====
    // 一行对应步骤树里一个条件节点（同层连续启用成员=一条链，引擎契约不变）；
    // ＋行=确认时新建链成员，−行=确认时移除（取消弹窗=零变化）；结构契约单源在 CondRoles.ValidateChain。

    /// <summary>编辑器里的一行：Node=null 表示确认时新建的分支（取消不落账）。</summary>
    private sealed class CondRow
    {
        public System.Windows.Controls.ComboBox Role = null!;
        public System.Windows.Controls.TextBox Expr = null!;
        public System.Windows.Controls.Grid Root = null!;
        public StepNode? Node;
    }

    private readonly List<CondRow> _condRows = new();
    private readonly List<StepNode> _condRemoved = new(); // − 删掉的已有链成员（确认才从列表移除）
    private System.Windows.Controls.TextBox? _activeCondExprBox; // 变量/符号插入的目标行（最近点过的表达式框）

    /// <summary>按 _node（条件结构容器）建行（构造期 Load case 调用一次；此后＋/− 现场增删行）。
    /// 容器 Children=分支行（ConditionBranch）；新建空容器 → 默认 1 行 if（均为待新建行）。</summary>
    private void LoadCondChainRows()
    {
        PnlCondRows.Children.Clear();
        _condRows.Clear();
        _condRemoved.Clear();
        _activeCondExprBox = null;
        var chain = CollectCondChain();
        if (chain.Count == 0)
            chain = new List<StepNode> { new() { Kind = StepKinds.ConditionBranch, CondRole = CondRoles.If } };
        for (var i = 0; i < chain.Count; i++)
        {
            var m = chain[i];
            var isNewPlaceholder = m.Kind == StepKinds.ConditionBranch && !_node.Children.Contains(m);
            AddCondRow(RoleIndexOf(m.CondRole),
                m.ConditionExpr.Length > 0 ? m.ConditionExpr : LegacyCondToExprText(m), isNewPlaceholder ? null : m,
                lockRole: i == 0); // 首行=链头固定 if（结构契约第 1 条）
        }
    }

    /// <summary>收集 _node 的分支链：嵌套结构=容器 Children 里的分支行（按顺序）；旧平铺任务兜底从 _siblingSteps 收集。</summary>
    private List<StepNode> CollectCondChain()
    {
        if (_node.Kind == StepKinds.Condition)
        {
            if (_node.Children.Count > 0 && _node.Children.All(c => c.Kind == StepKinds.ConditionBranch))
                return _node.Children.ToList();
            if (_node.Children.Count == 0) return new List<StepNode>(); // 新建容器：Load 会补默认 if 行
            // 旧平铺链兜底（未经过 UI 归一化的极端场景）：同层连续 Condition 成员
            var flush = new List<StepNode>();
            var list0 = _siblingSteps;
            var idx0 = list0?.IndexOf(_node) ?? -1;
            if (list0 is not null && idx0 >= 0)
            {
                var head = idx0;
                while (head > 0 && list0[head - 1] is { Kind: StepKinds.Condition, IsEnabled: true } p
                    && p.CondRole is CondRoles.If or CondRoles.ElseIf) head--;
                for (var i = head; i < list0.Count; i++)
                {
                    if (list0[i] is not { Kind: StepKinds.Condition, IsEnabled: true } m) break;
                    if (i > head && m.CondRole == CondRoles.If) break;
                    flush.Add(m);
                    if (m.CondRole == CondRoles.Else) break;
                }
            }
            if (flush.Count == 0) flush.Add(_node);
            return flush;
        }
        return new List<StepNode> { _node };
    }

    /// <summary>建一行（角色下拉 if/elif/else 只读选择 + 单行表达式 + ＋/− 两钮）；insertAt&lt;0=追加末尾。</summary>
    private CondRow AddCondRow(int roleIdx, string expr, StepNode? node, bool lockRole = false, int insertAt = -1)
    {
        var row = new CondRow { Node = node };
        var role = new System.Windows.Controls.ComboBox { Width = 76, SelectedIndex = roleIdx, IsEditable = false };
        role.Items.Add(CondRoles.If);
        role.Items.Add("elif"); // 显示名：elif（存储值 elseif 在 SaveCondChain 映射）
        role.Items.Add(CondRoles.Else);
        role.ToolTip = "if=链头（满足才执行）；elif=前面不满足且本条件满足；else=兜底（末行，无条件式）";
        if (lockRole) role.IsEnabled = false; // 首行固定 if
        var exprBox = new System.Windows.Controls.TextBox
        {
            Text = expr,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
            Padding = new Thickness(4, 3, 4, 3),
            VerticalContentAlignment = System.Windows.VerticalAlignment.Center,
            IsEnabled = roleIdx != 2, // else=兜底无条件式
            ToolTip = "条件表达式：({变量}) && ({变量} 包含 '成功') 等；比较 == != > >= < <= 包含 不包含 正则匹配；else 行不可填",
        };
        exprBox.GotKeyboardFocus += (_, _) => _activeCondExprBox = exprBox;
        role.SelectionChanged += (_, _) =>
        {
            exprBox.IsEnabled = role.SelectedIndex != 2;
            if (!exprBox.IsEnabled) exprBox.Text = ""; // 切 else 清残留（确认时也不参与求值）
        };
        var addBtn = new System.Windows.Controls.Button { Content = "＋", Width = 28, Padding = new Thickness(0, 3, 0, 3), Margin = new Thickness(6, 0, 0, 0) };
        var delBtn = new System.Windows.Controls.Button { Content = "－", Width = 28, Padding = new Thickness(0, 3, 0, 3), Margin = new Thickness(4, 0, 0, 0) };
        addBtn.Click += (_, _) => AddRowBelow(row);
        delBtn.Click += (_, _) => RemoveRow(row);
        addBtn.ToolTip = "在本行下方添加一个分支（默认 elif，可在下拉改）";
        delBtn.ToolTip = "删除本行（首行 if 链头不可删；确认后生效）";

        var grid = new System.Windows.Controls.Grid { Margin = new Thickness(0, 0, 0, 4) };
        grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = System.Windows.GridLength.Auto });
        grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = new System.Windows.GridLength(1, System.Windows.GridUnitType.Star) });
        grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = System.Windows.GridLength.Auto });
        grid.ColumnDefinitions.Add(new System.Windows.Controls.ColumnDefinition { Width = System.Windows.GridLength.Auto });
        System.Windows.Controls.Grid.SetColumn(role, 0);
        System.Windows.Controls.Grid.SetColumn(exprBox, 1);
        System.Windows.Controls.Grid.SetColumn(addBtn, 2);
        System.Windows.Controls.Grid.SetColumn(delBtn, 3);
        grid.Children.Add(role);
        grid.Children.Add(exprBox);
        grid.Children.Add(addBtn);
        grid.Children.Add(delBtn);

        row.Role = role;
        row.Expr = exprBox;
        row.Root = grid;
        if (insertAt >= 0)
        {
            _condRows.Insert(insertAt, row);
            PnlCondRows.Children.Insert(insertAt, grid);
        }
        else
        {
            _condRows.Add(row);
            PnlCondRows.Children.Add(grid);
        }
        return row;
    }

    /// <summary>＋：在 row 下方加一行（新分支默认 elif、表达式空；确认时新建对应链成员），焦点直接进表达式框。</summary>
    private void AddRowBelow(CondRow row)
    {
        var at = _condRows.IndexOf(row) + 1;
        var added = AddCondRow(1, "", node: null, insertAt: at);
        added.Expr.Focus();
        _activeCondExprBox = added.Expr;
    }

    /// <summary>−：删除本行（首行=链头 if 不可删；已有链成员记入 _condRemoved，确认才落账）。</summary>
    private void RemoveRow(CondRow row)
    {
        var at = _condRows.IndexOf(row);
        if (at <= 0)
        {
            TxtError.Text = at == 0 ? "第 1 行是 if 链头，不能删除（可在该行表达式框编辑条件）" : "行位置异常";
            return;
        }
        if (_activeCondExprBox == row.Expr) _activeCondExprBox = null;
        if (row.Node is { } n) _condRemoved.Add(n); // 已有成员：确认时从列表移除（取消不落账）
        _condRows.RemoveAt(at);
        PnlCondRows.Children.Remove(row.Root);
        TxtError.Text = "";
    }

    /// <summary>变量/符号插入目标行：最近点过的表达式框；没点过=第 1 行。</summary>
    private System.Windows.Controls.TextBox TargetCondExprBox()
        => _activeCondExprBox ?? (_condRows.Count > 0 ? _condRows[0].Expr
            : throw new InvalidOperationException("条件编辑器无行（异常状态）"));

    private static int RoleIndexOf(string role) => role switch
    {
        CondRoles.ElseIf => 1, CondRoles.Else => 2, _ => 0,
    };

    private static string RoleValueOf(int index) => index switch
    {
        1 => CondRoles.ElseIf, 2 => CondRoles.Else, _ => CondRoles.If,
    };

    /// <summary>确认保存分支链：结构校验（CondRoles.ValidateChain 单源）→ 逐行表达式校验（非 else 非空 + DryRunBool）
    /// → 落账到条件结构容器的 Children（分支行 ConditionBranch：− 行移除、＋行新建、已有行写回）。失败=TxtError 报错不关窗。</summary>
    private bool SaveCondChain()
    {
        var roles = _condRows.Select(r => RoleValueOf(r.Role.SelectedIndex)).ToList();
        var structErr = CondRoles.ValidateChain(roles);
        if (structErr is not null) { TxtError.Text = structErr; return false; }

        if (_node.Kind != StepKinds.Condition)
        { TxtError.Text = "当前编辑对象不是条件结构（无法保存）"; return false; }
        var list = _node.Children;

        // 逐行表达式校验：非 else 行必须非空 + 最终为 bool（DryRunBool：语法 + 根节点布尔型判定，错误带行号与位置）
        for (var i = 0; i < _condRows.Count; i++)
        {
            if (roles[i] == CondRoles.Else) continue; // else 兜底无条件式
            var expr = _condRows[i].Expr.Text.Trim();
            var dryErr = Core.Tasks.TriggerExpression.DryRunBool(expr);
            if (dryErr is not null) { TxtError.Text = $"第 {i + 1} 行表达式有误：{dryErr}"; return false; }
        }

        // 落账：旧平铺链若走到这里（未被归一化），先把现有成员从原列表迁移进容器（本弹窗只服务嵌套结构）
        foreach (var removed in _condRemoved) list.Remove(removed);
        StepNode? prevNode = null;
        for (var i = 0; i < _condRows.Count; i++)
        {
            var row = _condRows[i];
            var role = roles[i];
            var expr = role == CondRoles.Else ? "" : row.Expr.Text.Trim();
            if (row.Node is { } n)
            {
                n.Kind = StepKinds.ConditionBranch;
                n.CondRole = role;
                n.ConditionExpr = expr;
                n.ConditionLeft = ""; n.ConditionRight = ""; n.ConditionMode = CompareModes.Auto; // 表达式=唯一条件源
                if (list.IndexOf(n) < 0)
                {
                    var at0 = prevNode is null ? list.Count : list.IndexOf(prevNode) + 1;
                    list.Insert(at0, n);
                }
                prevNode = n;
            }
            else
            {
                var nn = new StepNode { Kind = StepKinds.ConditionBranch, CondRole = role, ConditionExpr = expr, ConditionMode = CompareModes.Auto };
                var at = prevNode is null ? list.Count : list.IndexOf(prevNode) + 1;
                list.Insert(at, nn);
                row.Node = nn;
                prevNode = nn;
            }
        }
        return true;
    }

    /// <summary>旧版单比较字段 → 表达式文本（载入反填用）：op 映射符号，右值一律单引号字面量
    /// （TriggerCondEval Auto 口径下可解析数值仍按数值比，语义不变）；任一侧空=空串（新建未配置）。</summary>
    private static string LegacyCondToExprText(StepNode node)
    {
        var left = node.ConditionLeft.Trim();
        var right = node.ConditionRight.Trim();
        if (left.Length == 0 || right.Length == 0) return "";
        var sym = node.ConditionOp switch
        {
            ConditionOps.NotEqual => "!=",
            ConditionOps.GreaterOrEqual => ">=",
            ConditionOps.LessOrEqual => "<=",
            ConditionOps.Greater => ">",
            ConditionOps.Less => "<",
            ConditionOps.Contains => "包含",
            _ => "==",
        };
        return $"{left} {sym} '{right}'";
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

    // ==== 键盘触发页签（20261230）====

    /// <summary>快捷键捕获：输入框内直接按下组合即记入（修饰键单独按不入账，Esc 清空）。</summary>
    private void TxtGenKey_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        e.Handled = true;
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftShift or Key.RightShift
            or Key.LeftAlt or Key.RightAlt or Key.LWin or Key.RWin)
            return; // 只按了修饰键：等待主键
        if (key == Key.Escape) { TxtGenKey.Text = ""; return; }
        var parts = new List<string>();
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Control)) parts.Add("Ctrl");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift)) parts.Add("Shift");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Alt)) parts.Add("Alt");
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Windows)) parts.Add("Win");
        parts.Add(MainKeyName(key));
        TxtGenKey.Text = string.Join("+", parts);
    }

    private void BtnGenKeyClear_Click(object sender, RoutedEventArgs e) => TxtGenKey.Text = "";

    // ==== 截图页：名称添加时间后缀（20261230）====

    /// <summary>文件名留空=本就按时间命名（img-时间戳）：勾选框强制勾选并禁用；填了名=用户勾选态自由改。</summary>
    private void TxtShotFile_TextChanged(object sender, TextChangedEventArgs e) => UpdateShotAppendTimeGate();

    private void UpdateShotAppendTimeGate()
    {
        if (ChkShotAppendTime is null) return; // XAML 名,构造期 TextChanged 早于控件字段初始化的兜底
        var empty = string.IsNullOrWhiteSpace(TxtShotFile.Text);
        ChkShotAppendTime.IsEnabled = !empty;
        if (empty) ChkShotAppendTime.IsChecked = true;
    }

    /// <summary>WPF Key → 组合文本主键名（与 KeyboardHotkey 解析表同口径）。</summary>
    private static string MainKeyName(Key k) => k switch
    {
        Key.Space => "Space", Key.Enter or Key.Return => "Enter", Key.Escape => "Esc", Key.Tab => "Tab",
        Key.Back => "Backspace", Key.Delete => "Delete", Key.Insert => "Insert", Key.Home => "Home", Key.End => "End",
        Key.PageUp => "PageUp", Key.PageDown => "PageDown",
        Key.Up => "Up", Key.Down => "Down", Key.Left => "Left", Key.Right => "Right",
        Key.Pause => "Pause",
        Key.NumPad0 => "Num0", Key.NumPad1 => "Num1", Key.NumPad2 => "Num2", Key.NumPad3 => "Num3",
        Key.NumPad4 => "Num4", Key.NumPad5 => "Num5", Key.NumPad6 => "Num6", Key.NumPad7 => "Num7",
        Key.NumPad8 => "Num8", Key.NumPad9 => "Num9",
        Key.Add => "Num+", Key.Subtract => "Num-", Key.Multiply => "Num*", Key.Divide => "Num/", Key.Decimal => "Num.",
        _ when k >= Key.D0 && k <= Key.D9 => ((char)('0' + (k - Key.D0))).ToString(),
        _ => k.ToString(), // A-Z / F1-F24 的 ToString 即规范名；其余键原样（KeyboardHotkey 校验兜底）
    };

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
                // 20261229 表达式改版③ + 20261230 页签三选一：页签=0 表达式（DryRun 校验语法）、=1 纯时间、
                // =2 键盘快捷键——过关写 Expression 清条件（单条件源=当前页签）；
                // 超时可编辑（20261230，秒/分/时，0=永远等待）——三页签共用；边沿/防抖/冷却/轮询沿用载入值不覆盖
                var timeoutSec = BuildGenTimeoutSec(out var toErr);
                if (timeoutSec is null) { TxtError.Text = toErr; return; }
                TriggerCondition? singleCond = null;
                switch (TabGenMode.SelectedIndex)
                {
                    case 1: // 定时器页签
                        singleCond = BuildTimeCondFromEditor(out var terr);
                        if (singleCond is null) { TxtError.Text = terr; return; }
                        break;
                    case 2: // 键盘触发页签
                        var keyErr = Core.Tasks.KeyboardHotkey.Validate(TxtGenKey.Text);
                        if (keyErr is not null) { TxtError.Text = $"快捷键无效：{keyErr}"; return; }
                        singleCond = new TriggerCondition
                        {
                            Source = TriggerSources.Key,
                            KeyCombo = Core.Tasks.KeyboardHotkey.Normalize(TxtGenKey.Text),
                        };
                        break;
                    default: // 值触发页签（表达式）
                        var exprErr = Core.Tasks.TriggerExpression.DryRun(TxtGenExpr.Text);
                        if (exprErr is not null) { TxtError.Text = $"触发条件有误：{exprErr}"; return; }
                        break;
                }
                _node.GeneralTrigger.Conditions.Clear();
                if (singleCond is not null)
                {
                    _node.GeneralTrigger.Expression = "";
                    _node.GeneralTrigger.Conditions.Add(singleCond);
                }
                else
                {
                    _node.GeneralTrigger.Expression = TxtGenExpr.Text.Trim();
                }
                _node.GeneralTrigger.TimeoutSec = timeoutSec.Value;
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
                // 20261230：时间后缀勾选写回——文件名留空=强制按时间命名（勾选恒真，勾选框此时已禁用）
                _node.ScreenshotAppendTime = TxtShotFile.Text.Trim().Length == 0 || ChkShotAppendTime.IsChecked == true;
                _node.ScreenshotFastMode = ChkShotFastMode.IsChecked == true; // 项3：快速捕获随确认写回
                if (!int.TryParse(TxtShotBeatEveryN.Text.Trim(), out var beatN) || beatN < 1)
                { TxtError.Text = "每 N 拍一张须为 ≥1 的整数（1=每拍）"; return; }
                _node.ScreenshotBeatEveryN = beatN; // 方案A2：截图频率解耦随确认写回
                break;

            case StepKinds.Notification:
                if (!int.TryParse(TxtNotifyDuration.Text.Trim(), out var nd) || nd < 0)
                { TxtError.Text = "自动关闭秒数须为 ≥0 的整数（0=常驻）"; return; }
                _node.NotifyTitle = TxtNotifyTitle.Text.Trim();
                _node.NotifyText = TxtNotifyText.Text.Trim();
                _node.NotifyDurationSec = nd;
                _node.NotifyLevel = CboNotifyLevel.SelectedIndex switch
                {
                    1 => NotifyLevels.Success, 2 => NotifyLevels.Fail, 3 => NotifyLevels.Warn, _ => NotifyLevels.Info,
                };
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
                // 可静态校验的纯字面量表达式直接试算（含 {变量} 或 {N.Result} 的只能运行期校验）
                var expr = TxtCalcExpression.Text.Trim();
                if (!Core.Tasks.TaskExpression.VarPattern.IsMatch(expr)
                    && !Core.Tasks.TaskExpression.StepResultPattern.IsMatch(expr))
                {
                    try { _ = Core.Tasks.TaskExpression.EvalAny(expr); }
                    catch (Exception ex) { TxtError.Text = $"表达式无效：{ex.Message}"; return; }
                }
                _node.VarName = TxtCalcVarName.Text.Trim();
                _node.CalcExpression = expr;
                break;

            case StepKinds.Condition:
                // 20261230 行式分支链编辑器：结构契约（1 行=if；2 行=if+else；n 行=if+elif…+else）单源
                // CondRoles.ValidateChain；逐行 DryRun（引擎与触发器同源）；链成员增删改确认时一次落账
                if (!SaveCondChain()) return;
                break;

            case StepKinds.SetVar:
                if (!Core.Tasks.TaskExpression.IsValidVarName(TxtSetVarName.Text.Trim()))
                { TxtError.Text = "变量名不合法：须字母/下划线开头，仅字母数字下划线"; return; }
                _node.VarName = TxtSetVarName.Text.Trim();
                _node.VarValue = TxtSetValue.Text;
                break;

            case StepKinds.Goto:
                if (CboGotoTarget.SelectedIndex < 0 || CboGotoTarget.SelectedIndex >= _gotoCandidates.Count)
                { TxtError.Text = "请选择跳转目标步骤（同层、位于本步之后）"; return; }
                var gotoTarget = _gotoCandidates[CboGotoTarget.SelectedIndex];
                if (!gotoTarget.IsEnabled)
                { TxtError.Text = "跳转目标已禁用——请先启用目标步骤或改选其他目标"; return; }
                _node.TargetStepId = gotoTarget.Id; // 只存 Id：目标改名/插步不断链
                _node.TargetName = gotoTarget.DisplayText; // 显示名快照（仅树行展示）
                break;
        }
        Saved = true;
        DialogResult = true;
        Close();
    }
}
