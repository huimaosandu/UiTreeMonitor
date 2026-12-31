// RecordingPanel：操作录制与回放控制面板
//
// 双录制模式：
//   1. 手动模式：用户通过 Actions 对话框执行的操作自动记录到当前脚本
//   2. 自动模式（默认）：
//      a. 输入动作捕获（InputHookCore 低级钩子）：鼠标左键/右键点击 + 键盘按键（可 SendInput 回放）
//      b. UIA 事件监听（EventListenerCore，可选）：目标窗口 Invoke/菜单/窗口等事件（仅记录）
//      两类均由设置（BtnSettings）控制开关，默认 a 开 b 关
//
// ★ UIA 语义模式双通道（tkinter/Qt 等自绘框架不推送 UIA 事件，纯监听收不到）：
//   通道1 被动：EventListenerCore COM 事件监听（UIA-aware 应用：原生 Win32/WPF/WinForms）
//   通道2 主动：输入钩子 + 元素 Pattern 语义化（点击→InvokePattern.Invoke；文本键→防抖 pending
//              停顿 800ms/回车/鼠标动作时读终值 SetValue(Value/RangeValue，merge)——低级钩子先于
//              目标处理按键，KeyDown 即时读值必为旧值；拖动→RangeValuePattern 终值；回车无值类→Invoke/键盘兜底）
//   两通道同元素同方法记录经 merge 合并（spec 定位忽略 rect 抖动），不会重复
//
// 回放：Pattern 记录经 ElementPath 重定位后调用 PatternActionRunner；
//       Input 记录（Input_Mouse/Input_Keyboard）直接 SendInput 模拟。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Microsoft.Win32;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Sampler;
using UiTreeMonitor.Core.Tasks;
using UiTreeMonitor.Core.Uia;
using UIAutomationClient;

namespace UiTreeMonitor.App.Controls;

public partial class RecordingPanel : UserControl
{
    private ActionScript _script = new();          // 旧格式兼容（导出 JSON 用；树形 _steps 为主数据）
    private readonly List<StepNode> _steps = new(); // ★ 步骤树（action/loop/delay/timer/trigger，可嵌套）
    private RecordingTask? _currentTask;            // 当前打开的录制任务（保存任务按钮用）
    // 步骤编辑撤销栈（20261230 用户指令：Ctrl+Z 撤回操作）——操作前深拷贝快照，只在变更真正落账时入栈
    private readonly List<List<StepNode>> _undoStack = new();
    private const int UndoCap = 50;                 // 上限=快照份数（深拷贝有内存成本，超出砍最旧）
    /// <summary>落盘时的内容快照（SnapshotForDirtyCheck）——之后每次刷新比对，驱动标题"（未保存）"标记。</summary>
    private string _savedJson = "";
    private bool _isRecording;
    private bool _isAutoMode;           // true=自动(输入钩子+可选UIA事件), false=手动(Actions执行)
    private int _stepIndex = -1;
    private StepVm? _selectedVm;        // 步骤树当前选中节点（右键操作目标）
    private StepVm? _anchorVm;          // Shift 范围多选锚点（上次单选项）
    private StepVm? _contextVm;         // 右键命中的行（"查看结果"/菜单分派用它，未命中则回落到 _selectedVm）
    private bool _listSelected;         // 项7：选中列表控件本身（空白点击态；灰框指示，行选中时清除）
    private bool _screenshotPickSolo;   // 截图捕获由右键插入发起（非录制中）：完成/取消后停止静默捕获并恢复烧杯
    /// <summary>任务变量声明表（无打开任务时的编辑缓冲；"保存为新任务"时随任务落盘）。</summary>
    private readonly List<TaskVariable> _sessionVariables = new();
    private StepNode? _insertAnchor;    // "插入动作"录制锚点：新录动作依次插到该节点之后（null=根级末尾追加）
    private StepNode? _lastAppendedNode; // 录制链路上最后追加/合并的动作节点（merge 判定与锚点插入用）
    private RecordingTaskRunner? _playRunner; // 面板内"全部回放"的执行器（可停止）

    /// <summary>任务已落盘（创建/保存/改名成功）→ 任务管理列表同步刷新（20261230 用户需求：
    /// 列表里已加载的同任务直接换新副本，跑的就是最新脚本，不再"移除再重新添加"）。
    /// 参数为脱离面板编辑状态的副本 + 落盘文件路径。</summary>
    internal event Action<RecordingTask, string>? TaskSaved;
    private EventListenerCore? _autoListener; // UIA 事件监听器（设置开启时）
    private InputHookCore? _inputHook;        // 低级输入钩子（默认：鼠标左右键+键盘）
    private int _listenerPid;           // 当前监听器锁定/瞄准的进程（0=自由模式：全桌面+排除自己）
    private int _hoverProcessId;        // 最近一次悬停捕获的进程（补挂/切换监听用）
    private Guid? _hoverEcId;           // 最近一次悬停元素的 ElementContext id（窗口级挂载：爬到顶层窗口）
    private DateTime _lastAttach = DateTime.MinValue; // 上次挂载时刻（重挂防抖）
    private bool _uiaSemanticMode;      // UIA 语义模式录制中（双通道：事件监听+输入语义化）
    private readonly Dictionary<string, byte> _patternProbeLogged = new(); // 语义化失败探针日志节流（同元素只打一次 pattern 列表）

    // ★ 文本键防抖终值（键盘录制核心机制）：
    //   低级键盘钩子先于目标进程处理按键，KeyDown 时刻读值必为旧值（敲"65"读第二键时只有"6"）。
    //   连续文本键进入 pending，800ms 停顿/回车/非文本键/鼠标动作触发 flush——此刻所有键已被目标处理，
    //   读到的是终值，生成一条 SetValue(merge)，既解决时序又天然合并连击。
    private DispatcherTimer? _keyDebounce;     // 防抖定时器（停顿 800ms → flush）
    private IUIAutomationElement? _pendingKeyElem; // 防抖中的键入目标元素（null=解析失败，flush 时重试解析链）
    private string _pendingKeyName = "", _pendingKeyProc = "", _pendingKeyType = "";
    private DateTime _pendingKeyAt = DateTime.MinValue; // 最近一次文本键时刻

    // ★ KeyDown 焦点解析失败回退链缓存：FocusedElement 对 Qt 等自绘窗口实测返回 null（不抛异常），
    //   回退"最近一次鼠标动作命中的元素"（键入前刚点击过输入框，命中率极高）
    private IUIAutomationElement? _recentClickElem;
    private DateTime _recentClickTick = DateTime.MinValue;

    // ★ 鼠标"按下"瞬间的元素快照（弹出菜单/页内弹层在"抬起"时就被目标关闭，
    //   等 Up 回调再解析必然拿到 null 或新页面元素 —— Chromium 弹出菜单录制丢步的根因）
    private IUIAutomationElement? _primedElem;
    private string _primedName = "", _primedCtrlType = "";
    private int _primedPid;
    private string? _primedSpec;
    // ★ 按下时刻探测到的点击语义（与 spec 同理：Chromium 菜单项抬手即关，
    //   Up 时 Pattern 全集探测为空且不抛异常 → 只能退化成坐标）。
    private string? _primedPattern, _primedMethod;
    private int _primedX, _primedY;
    private DateTime _primedTick = DateTime.MinValue;

    // ★ 右键"按下"时刻的窗口身份（项3）：右键抬起后目标立刻弹出上下文菜单（瞬态浮层），
    //   Up 时刻 WindowAtPoint 会命中「主机弹出窗口」这类浮层 → pixels spec 锚瞬态窗，回放必 window_not_found。
    //   Down 时刻菜单尚未创建，锚的是持久窗。回放新鲜度校验（±4px/3s）通过才采纳，否则回退 Up 时刻解析。
    private (IntPtr Hwnd, string Title, int L, int T, int W, int H, int X, int Y, DateTime Tick)? _primedRightWin;

    // ★ "输入锚"：最近一次用户输入（点击/键入/拖动）命中的元素 RuntimeId。
    //   UIA 属性变化事件是**结果**而不是动作：一次操作会连带触发大量后代元素的连锁事件
    //   （实测展开一行 → 139 条 ExpandCollapse Changed，元素名甚至是 "AccessKey: Property does not exist"
    //    这种属性行文本）。只有与最近输入命中同一元素的事件才是用户真正做的动作。
    private string _lastInputRuntimeId = "";
    private DateTime _lastInputTick = DateTime.MinValue;

    /// <summary>录制状态变化通知。</summary>
    public event Action<bool>? RecordingStateChanged;

    /// <summary>请求解析元素的回调（MainWindow 注入：ElementPath → 实时 A11yElement）。</summary>
    public Func<string, A11yElement?>? ResolveElement { get; set; }

    /// <summary>带徽章版解析回调（定位缓存 B 方案，MainWindow 注入）：命中元素 + rid 活性徽章，
    /// 供读路径快校验；null=回退旧解析器（无徽章，快校验禁用）。</summary>
    public Func<string, Core.Uia.LocatedElement?>? ResolveElementLocated { get; set; }

    /// <summary>截图步骤的屏幕高亮（MainWindow 注入：主线程上显示/关闭空心框；on=false 关闭）。</summary>
    public static Action<System.Drawing.Rectangle, bool>? ShowScreenHighlight { get; set; }
    /// <summary>通知步骤的弹窗通道（MainWindow 注入，主线程 Dispatcher 上弹右下角通知；level=NotifyLevels 四级）。</summary>
    public static Action<string, string, int, string>? ShowNotify { get; set; }
    /// <summary>弹窗步骤的模态应答通道（MainWindow 注入；ShowDialog 阻塞回放线程直至用户应答）。</summary>
    public static Func<StepNode, Core.Tasks.PromptAnswer>? ShowPrompt { get; set; }

    /// <summary>获取当前目标元素的 UniqueId（自动模式需要，MainWindow 注入）。</summary>
    public Func<int?>? GetTargetElementUniqueId { get; set; }

    /// <summary>获取当前目标 A11yElement 引用（自动模式+手动录制都需要，MainWindow 注入）。</summary>
    public Func<Axe.Windows.Core.Bases.A11yElement?>? GetCurrentA11yElement { get; set; }

    /// <summary>获取当前目标窗口信息（MainWindow 注入：自动模式监听挂到目标窗口子树 + 按进程过滤）。</summary>
    public Func<TargetWindowInfo?>? GetTargetWindowInfo { get; set; }

    /// <summary>获取录制捕获选项（MainWindow 注入：设置持久化的鼠标/键盘/UIA 开关）。</summary>
    public Func<CaptureOptions>? GetCaptureOptions { get; set; }

    /// <summary>启动截图目标捕获（MainWindow 注入：蓝框右上角烧杯换剪刀按钮；点剪刀→选目录→插入截图步骤）。</summary>
    public Func<bool>? StartScreenshotCapture { get; set; }

    /// <summary>停止截图目标捕获（MainWindow 注入：恢复烧杯图标；右键插入且未录制时用）。</summary>
    public Action? StopScreenshotCapture { get; set; }

    // ★ 监控采样步骤无独立捕获/执行通道（2026-12-21 拍板）：录制中裸点蓝框烧杯=监控采样步骤
    //   （OnCaptureResult 监控分叉）是唯一捕获入口；回放执行在 Core Runner 内单拍直读
    //   （读值同款 TryReadProperty → 提取 → 存 StepNode.VarName），不再注入委托

    /// <summary>截取标记（MainWindow 注入：设置里的全局 ExtractMarker，提取规则提示文案用）。</summary>
    public Func<string>? GetExtractMarker { get; set; }

    public RecordingPanel()
    {
        InitializeComponent();
        _isAutoMode = true; // ★ 默认自动模式
        _logFlushTimer.Tick += (_, _) => FlushLogBatch();
        RefreshUI();
    }

    /// <summary>日志节流缓冲（任意线程 Push；UI 定时器批量刷）。20261225 卡顿归因：
    /// 5ms 档逐行 BeginInvoke+AppendText+ScrollToEnd ≈400 项/秒打满 UI 线程=步骤标注饿死
    /// （界面卡住但任务能跑完，实测 UIA 读树 159→561ms），隐藏日志恢复。</summary>
    private readonly Core.Tasks.RunLogBuffer _logBuffer = new();

    /// <summary>日志批量刷出定时器：窗期内所有行一次 Append+一次滚动（调度项每行一个→每 200ms 一个）。</summary>
    private readonly System.Windows.Threading.DispatcherTimer _logFlushTimer = new()
    {
        Interval = TimeSpan.FromMilliseconds(200),
    };

    private void FlushLogBatch()
    {
        var batch = _logBuffer.Drain();
        if (batch.Length == 0) return;
        LogPanel.AppendText(batch);
        if (LogPanel.Text.Length > RunLogMaxChars)
            LogPanel.Text = LogPanel.Text[(RunLogMaxChars / 2)..]; // 砍半重建从逐行降到逐批（≤5 次/秒）
        LogPanel.ScrollToEnd();
    }

    /// <summary>追加一条录制记录（手动模式：由 PatternActionDialog 执行后调用）。</summary>
    public void RecordAction(ActionRecord record)
    {
        if (!_isRecording || _isAutoMode) return; // 自动模式不使用此入口
        _script.Records.Add(record);
        _steps.Add(new StepNode { Kind = StepKinds.Action, Action = record, Route = StepRoutes.FromSpec(record.ElementPath) });
        RefreshTree();
        TxtStatus.Text = $"已录制 {_steps.Count} 条操作（手动模式）";
    }

    // ==== 录制控制 ====

    private void BtnToggleRecord_Click(object sender, RoutedEventArgs e)
    {
        _isAutoMode = ((RadioButton)RbModeAuto).IsChecked == true;

        if (!_isRecording)
        {
            // 开始录制
            _script = new ActionScript { CreatedAt = DateTime.Now };
            _steps.Clear();
            _undoStack.Clear(); // 新录制会话：撤销栈随之作废（旧快照回不到另一份脚本里）
            _currentTask = null; // 新录制会话脱离已打开任务（保存为新任务）
            _stepIndex = -1;
            _insertAnchor = null;      // 新录制会话重置插入锚点
            _lastAppendedNode = null;
            RefreshTree();
            RefreshTaskTitle();

            // ★ 先统一设置 _isRecording=true（确保 RecordingStateChanged 传递 true → 启动静默捕获）
            // 无论手动/自动模式，静默捕获（鼠标跟踪+树高亮）都是必需的
            _isRecording = true;

            if (_isAutoMode)
            {
                StartAutoRecording();
            }
            else
            {
                TxtStatus.Text = "● 手动录制中…执行 Actions 将自动记录";
            }

            BtnToggleRecord.Content = "■ 停止录制";
            BtnToggleRecord.Foreground = System.Windows.Media.Brushes.Red;
        }
        else
        {
            // 停止录制（先把防抖中的键入终值落盘——最后一段输入不能因停止而丢失）
            FlushPendingKeys(reason: "stop");
            StopInputHook();
            StopUiaListenerQuiet();
            _uiaSemanticMode = false;

            _isRecording = false;
            _insertAnchor = null;      // 停止录制退出插入模式
            _lastAppendedNode = null;
            BtnToggleRecord.Content = "● 开始录制";
            BtnToggleRecord.Foreground = System.Windows.Media.Brushes.Black;
            TxtStatus.Text = $"录制停止，共 {_steps.Count} 条操作" +
                             (_isAutoMode ? "（自动模式）" : "（手动模式）");
        }

        RefreshUI();
        RecordingStateChanged?.Invoke(_isRecording);
    }

    /// <summary>
    /// 启动自动模式录制（按设置的模式）：
    /// ① UIA 语义模式（默认，双通道）：
    ///    通道1 被动监听：EventListenerCore COM 事件（Invoke/Value/RangeValue/Toggle/ExpandCollapse）；
    ///    通道2 主动语义化：输入钩子命中元素 Pattern（点击→Invoke、文本键→SetValue、拖动→RangeValue 终值）。
    ///    ★ tkinter/Qt 等自绘框架不推送 UIA 事件，通道2 是它们唯一的语义录制来源；
    ///    不支持任何 Pattern 的控件自动回退坐标记录（回放 SendInput）。
    ///    挂载目标：抓过树（hwnd）→ 目标窗口子树；悬停（ecId）→ 爬顶层窗口子树；
    ///    无目标 → 不挂监听（避免桌面根洪水），悬停后 TryAttachAutoListener 秒级锁定
    /// ② 输入动作模式：InputHookCore 低级钩子捕获鼠标左/右键、长按拖动与键盘按键（坐标回放）
    /// </summary>
    private void StartAutoRecording()
    {
        var opt = GetCaptureOptions?.Invoke() ?? new CaptureOptions();
        if (opt.IsUiaMode)
        {
            _uiaSemanticMode = true;
            AppLog.Write("RECORD", "StartAutoRecording: mode=uia (dual-channel: COM events + input semanticization)");
            // ★ 语义模式钩子全开（左键/右键/键盘）：全部语义化处理，无语义的操作不录入（模式不混合）
            StartInputHook(opt with { MouseLeft = true, MouseRight = true, Keyboard = true });
            StartUiaListener();
            TxtAutoHint.Text = "自动模式（UIA 语义·纯语义录制）：点击按钮、输入文字（含回车提交）、拖动滑块、选择、开关等" +
                               "只录制为语义步骤（Invoke/SetValue，回放不依赖坐标、不动光标）；无法语义化的控件操作不会录入（详见日志）。";
            // 监听注册异步完成（目标窗口 <1s），就绪回调 OnListenerStarted 会再次更新文案；
            // 即使监听未就绪，输入钩子通道已可录制（语义化/坐标）
            TxtStatus.Text = "● 录制中…（UIA 监听启动中；若未抓取过目标树，将鼠标移到目标窗口上即自动锁定）";
        }
        else
        {
            _uiaSemanticMode = false;
            StopUiaListenerQuiet();
            var caps = new List<string>();
            if (opt.MouseLeft) caps.Add(opt.MouseDouble ? "左键/双击" : "左键");
            if (opt.MouseRight) caps.Add("右键");
            if (opt.MouseWheel) caps.Add("滚轮");
            if (opt.Keyboard) caps.Add("键盘");
            AppLog.Write("RECORD", $"StartAutoRecording: mode=input (left={opt.MouseLeft}, dbl={opt.MouseDouble}, right={opt.MouseRight}, wheel={opt.MouseWheel}, keys={opt.Keyboard})");
            if (caps.Count > 0)
                StartInputHook(opt);
            else
                AppLog.Write("RECORD", "InputHook disabled by settings (no capture kind checked)");

            var capsText = caps.Count > 0 ? string.Join("/", caps) : "无";
            TxtAutoHint.Text = $"自动模式（鼠标键盘动作）：正在捕获 {capsText} 输入动作（含长按拖动）。按记录时的屏幕坐标回放。";
            TxtStatus.Text = $"● 自动录制中…捕获 {capsText}（坐标模式）";
        }
    }

    /// <summary>静默停掉 UIA 监听（模式切换/停止时；忽略未运行）。</summary>
    private void StopUiaListenerQuiet()
    {
        if (_autoListener is null) return;
        _autoListener.Stop();
        _autoListener.Dispose();
        _autoListener = null;
        _listenerPid = 0;
    }

    /// <summary>启动低级输入钩子（按设置开关过滤左右键/键盘）。
    /// ★ 双击/滚轮仅输入（坐标）模式开启：UIA 语义模式无对应可回放语义（双击=两次独立语义点击，滚轮不录）。</summary>
    private void StartInputHook(CaptureOptions opt)
    {
        StopInputHook();
        _inputHook = new InputHookCore
        {
            CaptureMouseLeft = opt.MouseLeft,
            CaptureMouseRight = opt.MouseRight,
            CaptureKeyboard = opt.Keyboard,
            CaptureMouseDouble = opt.MouseDouble && !opt.IsUiaMode,
            CaptureWheel = opt.MouseWheel && !opt.IsUiaMode,
        };
        _inputHook.ActionCaptured += OnInputAction;
        _inputHook.Start();
    }

    private void StopInputHook()
    {
        if (_inputHook is null) return;
        _inputHook.ActionCaptured -= OnInputAction;
        _inputHook.Dispose();
        _inputHook = null;
    }

    /// <summary>启动 UIA 事件监听（设置开启时；挂载目标解析降级链见类注释）。</summary>
    private void StartUiaListener()
    {
        // ★ 覆盖前必须先释放旧监听：多个 EventListenerCore 同时活着会并行回调，
        //   同一个 UIA 事件被录成多条 —— 这是"点一下按钮自动录出上百个动作"的直接原因
        //   （每次 TryAttachAutoListener 重挂/切换目标都会重新 new，旧对象若不 Stop 会一直监听）。
        if (_autoListener is not null)
        {
            try { _autoListener.Stop(); } catch { /* 已丢弃 */ }
            try { _autoListener.Dispose(); } catch { /* 已丢弃 */ }
            _autoListener = null;
            AppLog.Write("RECORD", "StartUiaListener: 释放旧 UIA 监听（避免多监听并行导致事件重复录制）");
        }

        var uniqueId = GetTargetElementUniqueId?.Invoke();
        var target = GetTargetWindowInfo?.Invoke();

        var hwnd = target?.Handle ?? IntPtr.Zero;
        var pid = target?.ProcessId ?? 0;
        if (pid == 0 && _hoverProcessId != 0) pid = _hoverProcessId; // 无抓树目标时用悬停进程
        // ★ 悬停 ec 仅在悬停进程有效且非自己时使用：
        //   点"开始录制"按钮时鼠标在自己 UI 上，最近悬停 POI 已是自己面板元素，爬窗会挂到自己窗口
        var hoverEc = _hoverProcessId != 0 && _hoverProcessId != Environment.ProcessId ? _hoverEcId : null;

        if (hwnd == IntPtr.Zero && pid == 0 && hoverEc is null)
        {
            // ★ 无任何目标不挂监听（桌面根=自己进程事件洪水 150条/s + 注册 1.6s）：
            //   输入钩子通道已可录制；鼠标悬停到目标窗口后 TryAttachAutoListener 会秒级锁定挂载
            AppLog.Write("RECORD", "StartUiaListener: no target (no hwnd/hover) → skip mount, waiting for hover attach (desktop flood avoided)");
            TxtStatus.Text = "● 录制中…请将鼠标移到目标窗口上，悬停后自动锁定并开始 UIA 监听";
            return;
        }

        var listenMode = hwnd != IntPtr.Zero
            ? $"window-subtree (hwnd={hwnd}, pid={pid}, proc={target?.ProcessName})"
            : hoverEc is not null
                ? $"hover-poi → climb top-level window (pid={pid})"
                : $"pid-target (pid={pid} → attach process window subtree)";
        AppLog.Write("RECORD", $"StartUiaListener: uniqueId={uniqueId}, listen={listenMode}");

        try
        {
            // ★ 语义模式统一只注册可回放事件（4 事件+属性变化；Menu/ToolTip/Window/Text/Structure 无回放价值已砍）
            var eventIds = EventListenerCore.SemanticEventIds;
            // 挂载解析（EventListenerCore 内部）：hwnd（抓树目标）→ 悬停元素爬顶层窗口 → 进程顶层窗口
            _autoListener = new EventListenerCore(uniqueId ?? 0,
                EventListenScope.Descendants, OnAutoEvent,
                hwnd, pid, OnListenerStarted,
                hoverElementContextId: hwnd == IntPtr.Zero ? hoverEc : null);
            _autoListener.Start(eventIds);
            _listenerPid = pid;
            // 注册在 UIA 管道线程异步执行（窗口级 <1s / 全桌面数秒）；
            // 完成后 OnListenerStarted 回调更新状态文案（此时才真正开始捕获）
            AppLog.Write("RECORD", $"StartUiaListener → listener starting (async): {listenMode}, element {uniqueId}");
        }
        catch (Exception ex)
        {
            // UIA 监听失败不影响录制（输入钩子仍工作），只记录日志
            _autoListener?.Dispose();
            _autoListener = null;
            _listenerPid = 0;
            TxtStatus.Text = "● 自动录制中…UIA 事件监听启动失败（输入捕获仍正常）";
            AppLog.Write("RECORD", $"StartUiaListener → FAILED (input capture continues): {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>监听注册完成回调（管道线程 → UI 线程）：明确告知用户何时可以开始操作（注册期操作会漏录）。</summary>
    private void OnListenerStarted(bool ok)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isRecording) return;
            TxtStatus.Text = ok
                ? "● UIA 监听就绪：在目标窗口中点击/输入/拖动即可录制"
                : "● UIA 事件监听启动失败（详见日志）";
            AppLog.Write("RECORD", $"ListenerStarted → {(ok ? "ready" : "failed")} (pid={_listenerPid})");
        });
    }

    /// <summary>鼠标"按下"瞬间抓一份元素快照（不录步骤）。窗口标题栏/弹层按钮/弹出菜单项此刻都还在，
    /// 是这一整次点击里唯一可靠的取样时刻——抬起后 Chromium 常常已经把菜单关掉或已经跳转页面。</summary>
    private void PrimeClickElement(InputActionRecord input)
    {
        try
        {
            var elem = UiaGateway.ElementFromPoint(input.X, input.Y); // 20261222 阶段B：原生 interop（托管桥会污染全进程原生通道 Name）
            if (elem is null) return;

            _primedPid = elem.CurrentProcessId;
            if (_primedPid == Environment.ProcessId) { _primedElem = null; return; } // 自己 UI 不预热
            try { _primedName = elem.CurrentName ?? ""; } catch { _primedName = ""; }
            try { _primedCtrlType = TreeSampler.ControlTypeName(elem.CurrentControlType); } catch { _primedCtrlType = ""; }
            _primedSpec = BuildSpec(elem);
            // ★ 点击语义也要在"按下"时刻探测完：同一个 Chromium 菜单项，Up 后
            //   Pattern 全集探测返回空且不抛异常（实测连续三次录制，
            //   只有第一次 supported=[InvokePattern] 成功，其余都是 []→坐标）。
            (_primedPattern, _primedMethod) = ProbeClickAction(elem);
            _primedElem = elem;
            _primedX = input.X;
            _primedY = input.Y;
            _primedTick = DateTime.Now;
        }
        catch { _primedElem = null; /* 预热失败不影响正式录制（Up 回调还会再解析一次） */ }
    }

    /// <summary>右键"按下"时刻抓窗口身份（项3，纯 Win32 不碰 UIA）：此刻上下文菜单尚未弹出
    /// （目标在 Up 处理后才创建），WindowAtPoint 命中的必然是持久窗。pixels 回放锚这个身份，
    /// 不再锚抬起时刻的瞬态浮层（「主机弹出窗口」→ window_not_found 的根因）。</summary>
    private void PrimeRightWindow(InputActionRecord input)
    {
        try
        {
            var (hwnd, title, l, t, w, h) = PixelRouteWin32.WindowAtPoint(input.X, input.Y);
            _primedRightWin = hwnd != IntPtr.Zero ? (hwnd, title, l, t, w, h, input.X, input.Y, DateTime.Now) : null;
        }
        catch { _primedRightWin = null; /* 预热失败不影响 Up 回退 */ }
    }

    /// <summary>
    /// 输入动作回调（钩子线程 → UI 线程）：UIA 定位动作目标元素（鼠标=坐标命中、键盘=当前焦点），
    /// 过滤本软件自己的 UI。UIA 语义模式下先尝试 Pattern 语义化（点击→Invoke、文本键→SetValue、
    /// 拖动→RangeValue 终值），不支持 Pattern 的控件回退 Input_Mouse/Input_Keyboard 坐标记录。
    /// </summary>
    private void OnInputAction(InputActionRecord input)
    {
        // ★ 按下预热：只抓快照，绝不产生录制步骤。
        //   用 Send 优先级立即执行——从"按下"到"目标处理并关掉菜单"通常只有几十毫秒，
        //   排到普通优先级队列里往往就晚了（那时菜单已经关了，抓到的是新页面元素）。
        //   右键同款：Down 时刻上下文菜单尚未创建，抓窗口身份锚持久窗（项3）。
        if (input.Kind is InputActionKind.MouseLeftDown or InputActionKind.MouseRightDown)
        {
            if (!_isRecording) return;
            var kind = input.Kind; // 闭包捕获局部副本
            Dispatcher.BeginInvoke(DispatcherPriority.Send, new Action(() =>
            {
                if (kind == InputActionKind.MouseLeftDown) PrimeClickElement(input);
                else PrimeRightWindow(input);
            }));
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (!_isRecording) return;

            // ★ 鼠标动作先落盘防抖中的键入终值（顺序保证：输入的值先记录，点击动作后追加；
            //   典型场景：数字框键入 → 点 OK → OK 的 Invoke 记录前必须已有 SetValue(终值)）
            if (input.Kind != InputActionKind.KeyDown) FlushPendingKeys(reason: "mouse");

            // ★ 元素解析全程防御（ElementFromPoint 也不例外）：点击"关闭弹窗"类按钮时目标窗口瞬间销毁，
            //   interop 对销毁中元素读属性直接抛 COMException——若不捕获会吞掉整个动作
            //   （连坐标兜底都丢）。解析失败 → elem=null/pid=0 → 语义化跳过、坐标记录保底。
            // ★ KeyDown 走回退链：FocusedElement 对 Qt 等自绘窗口实测返回 null（不抛异常）→
            //   历史上在此静默丢弃（日志零痕迹）；依次回退：最近鼠标命中元素(15s) → 鼠标位置 ElementFromPoint
            IUIAutomationElement? elem = null;
            int pid = 0;
            string elemName = "", ctrlType = "", procName = "";
            string? specAtClick = null;   // ★ 元素新鲜时刻的定位 spec（见下方说明）
            string? primedPattern = null, primedMethod = null;  // ★ 按下时刻探测到的点击语义
            bool fromPrimed = false;      // ★ 元素来源可信级：按下时刻快照=true（捕获时窗口必然存在，
                                          //   Up 时刻存活校验对它不适用——见下方竞态校验注释）
            try
            {
                // 20261222 阶段B：原生 interop（托管桥 FromPoint 会污染全进程原生通道 Name）
                elem = input.Kind == InputActionKind.KeyDown
                    ? TryResolveKeyTarget()
                    : UiaGateway.ElementFromPoint(input.X, input.Y); // 拖动取按下点元素
            }
            catch (Exception ex)
            {
                AppLog.Write("RECORD", $"Input {input.Kind}: element resolve failed (window closed by click?) → 坐标保底: {ex.Message}");
            }
            try
            {
                if (elem is not null)
                {
                    pid = elem.CurrentProcessId;
                    try { elemName = elem.CurrentName ?? ""; } catch { }
                    try { ctrlType = TreeSampler.ControlTypeName(elem.CurrentControlType); } catch { }
                    procName = Process.GetProcessById(pid).ProcessName;

                    // ★ 定位 spec 必须在这里抓（点击后**立刻**，元素还新鲜）。
                    //   Chromium 弹出菜单：点完菜单项菜单就关，几百毫秒后再去读该元素的
                    //   Name/ControlType/ClassName/BoundingRectangle 全是空，只剩 RuntimeId 侥幸可读
                    //   （实测 spec 变成 autoId=|name=|type=|class=|rect=|rid=42.…），回放必然"元素未找到"。
                    specAtClick = BuildSpec(elem);
                }
            }
            catch { /* 元素可能已销毁/进程已退出；已读到的部分继续用 */ }

            // ★ 抬起时刻解析的元素经常已经不对了：Chromium 弹出菜单/页内弹层在"抬起"时就关闭，
            //   此刻 FromPoint 要么 null（走坐标兜底），要么落到跳转后的新页面元素（会录成错误语义）。
            //   按下那一刻的屏幕内容一定还是原样，所以 Down 回调里抓的快照最可信，优先用它。
            var primedFresh = input.Kind == InputActionKind.MouseLeftClick
                              && _primedElem is not null
                              && (DateTime.Now - _primedTick).TotalSeconds <= 3.0
                              && Math.Abs(input.X - _primedX) <= 4
                              && Math.Abs(input.Y - _primedY) <= 4;
            if (primedFresh)
            {
                elem = _primedElem;
                pid = _primedPid;
                elemName = _primedName;
                ctrlType = _primedCtrlType;
                specAtClick = _primedSpec;
                primedPattern = _primedPattern;
                primedMethod = _primedMethod;
                fromPrimed = true; // 快照元素自带最高可信级：跳过 Up 时刻竞态校验
                try { procName = Process.GetProcessById(pid).ProcessName; } catch { }
                AppLog.Write("RECORD", $"Input {input.Kind}: 采用按下时刻的元素快照 elem='{TruncLog(elemName, 40)}'" +
                    $" type={ctrlType} pid={pid}（抬起后元素已失效/已切换页面时以此为准）");
                _primedElem = null;   // 用后即清，避免连续点击复用旧快照
                _primedPattern = null;
                _primedMethod = null;
            }

            // ★ 鼠标动作命中元素缓存（KeyDown 焦点解析失败的回退源：键入前刚点过输入框）
            if (input.Kind != InputActionKind.KeyDown && elem is not null && pid != 0)
            {
                _recentClickElem = elem;
                _recentClickTick = DateTime.Now;
            }

            // ★ 更新输入锚：UIA 事件只认"与本次输入同一元素"的那些（过滤连锁噪声）
            if (elem is not null && pid != 0)
            {
                try
                {
                    var ids = elem.GetRuntimeId();
                    _lastInputRuntimeId = ids is { Length: > 0 } ? string.Join(".", ids) : "";
                }
                catch { _lastInputRuntimeId = ""; }
                _lastInputTick = DateTime.Now;
            }

            // ★ 自己 UI 的动作最先拦（点"停止录制"按钮本身也是一次左键点击）——必须在校验丢弃之前：
            //   若先做 hwnd 校验把 pid 清零，own 过滤失效，自己 UI 的点击会被当成"元素销毁"误录
            if (pid != 0 && pid == Environment.ProcessId)
            {
                AppLog.Write("RECORD", $"Input {input.Kind} on own UI → filtered");
                return;
            }

            // ★ 竞态校验：点击"确定/关闭弹窗"类按钮时目标窗口被瞬间销毁，晚到的 FromPoint 会落到
            //   其后的窗口（曾把弹窗 OK 的 Invoke 记到主界面无关 Text 上）。钩子线程在 WM_LBUTTONUP
            //   时刻快照了真实目标顶层窗口句柄（input.Hwnd）——FromPoint 结果的顶层窗口不一致 → 元素不可信，丢弃
            //
            // ★ 来源可信级（20261223 归因实锤：tkinter"跳步确认"否(N) 被误杀成 pixels）：
            //   按下时刻快照（fromPrimed）跳过本校验——校验依赖 Up 时刻还能读到窗口句柄，而点击即关窗
            //   目标在 Up 时刻 元素 hwnd=0 + click 窗口句柄已死（GetAncestor/GetWindowThreadProcessId 全返 0），
            //   "读不到"会被误判成"元素属于背后窗口"，把捕获时窗口必然存在的最可信快照丢掉
            //   （日志铁证：FromPoint top-level 0 = 0 ≠ click-time window 3084292 root 0）。
            //   快照与 Up 坐标已 ±4px 匹配 = 同一次点击同一目标，身份天然成立。
            //   非 primed 元素（Up 时刻 FromPoint 所得）维持全量校验——"落到背后活窗口"场景靠它拦截。
            //
            // ★ 但 Chromium（Edge/Chrome）会误杀：WindowFromPoint 拿到的是**子窗口**
            //   （Chrome_RenderWidgetHostHWND 之类），而 UIA 元素向上只能爬到**顶层**窗口句柄，
            //   两者本来就不相等 → 每次点击都被判成"窗口已关闭"，整场录制全变 coord。
            //   所以先各自 GetAncestor(GA_ROOT) 归一到顶层再比；元素拿不到 hwnd 时退化为"同进程"判断。
            if (elem is not null && !fromPrimed && input.Hwnd != IntPtr.Zero && pid != 0)
            {
                var topHwnd = TopLevelHwndOf(elem);
                var sameWindow = topHwnd != IntPtr.Zero
                                 && GetAncestor(input.Hwnd, GA_ROOT) == GetAncestor(topHwnd, GA_ROOT);
                if (!sameWindow && topHwnd == IntPtr.Zero)
                {
                    // 元素没有任何原生窗口句柄（Chromium 自绘层常见）：只能按进程判断
                    GetWindowThreadProcessId(input.Hwnd, out var clickPid);
                    sameWindow = clickPid != 0 && (int)clickPid == pid;
                }
                if (!sameWindow)
                {
                    AppLog.Write("RECORD", $"Input {input.Kind}: FromPoint top-level {GetAncestor(topHwnd, GA_ROOT)} = {topHwnd}" +
                        $" ≠ click-time window {input.Hwnd} root {GetAncestor(input.Hwnd, GA_ROOT)}" +
                        $" (clicked window vanished, elem='{elemName}' is BEHIND it) → 丢弃元素，语义化走 coord 定位");
                    elem = null;
                    pid = 0; elemName = ""; ctrlType = ""; procName = "";
                }
            }

            // ★ 模式严格二选一（设置即铁律，不混合）：
            //   UIA 语义模式 → 只产语义记录（Pattern 方法 / coord:v1 延迟定位），绝不产 Input_* 坐标记录
            //   鼠标键盘模式 → 只产坐标记录（SendInput 回放），绝不语义化
            if (_uiaSemanticMode)
            {
                HandleUiaSemanticInput(input, elem, pid, elemName, procName, ctrlType, specAtClick,
                    primedPattern, primedMethod);
                return;
            }

            // 鼠标键盘模式：坐标记录（Input 模式主路径）
            ActionRecord record = input.Kind switch
                {
                    InputActionKind.MouseLeftClick => new ActionRecord
                    {
                        Timestamp = input.Timestamp,
                        ElementName = elemName,
                        PatternName = InputSimulator.MousePattern,
                        MethodName = InputSimulator.LeftClickMethod,
                        Parameters = new object?[] { $"{input.X},{input.Y}" },
                        Success = true,
                        Result = $"{procName} {ctrlType} ({input.X},{input.Y})",
                    },
                    InputActionKind.MouseRightClick => new ActionRecord
                    {
                        Timestamp = input.Timestamp,
                        ElementName = elemName,
                        PatternName = InputSimulator.MousePattern,
                        MethodName = InputSimulator.RightClickMethod,
                        Parameters = new object?[] { $"{input.X},{input.Y}" },
                        Success = true,
                        Result = $"{procName} {ctrlType} ({input.X},{input.Y})",
                    },
                    InputActionKind.MouseDoubleClick => new ActionRecord
                    {
                        Timestamp = input.Timestamp,
                        ElementName = elemName,
                        PatternName = InputSimulator.MousePattern,
                        MethodName = InputSimulator.DoubleClickMethod,
                        Parameters = new object?[] { $"{input.X},{input.Y}" },
                        Success = true,
                        Result = $"{procName} {ctrlType} 双击 ({input.X},{input.Y})",
                    },
                    InputActionKind.MouseWheel => new ActionRecord
                    {
                        Timestamp = input.Timestamp,
                        ElementName = elemName,
                        PatternName = InputSimulator.MousePattern,
                        MethodName = InputSimulator.WheelMethod,
                        // 参数：坐标 + delta（±120 倍数）+ "H"（横向滚轮标记，纵向为空串）
                        Parameters = new object?[] { $"{input.X},{input.Y}", input.Delta.ToString(), input.Horizontal ? "H" : "" },
                        Success = true,
                        Result = $"{procName} {ctrlType} {(input.Horizontal ? "横向" : "")}滚轮 {input.Delta:+0;-0} @({input.X},{input.Y})",
                    },
                    InputActionKind.MouseLeftDrag or InputActionKind.MouseRightDrag => new ActionRecord
                    {
                        Timestamp = input.Timestamp,
                        ElementName = elemName,
                        PatternName = InputSimulator.MousePattern,
                        MethodName = input.Kind == InputActionKind.MouseLeftDrag
                            ? InputSimulator.DragMethod
                            : InputSimulator.RightDragMethod,
                        Parameters = new object?[] { $"{input.X},{input.Y}", $"{input.EndX},{input.EndY}" },
                        Success = true,
                        Result = $"{procName} {ctrlType} ({input.X},{input.Y})→({input.EndX},{input.EndY})",
                    },
                    _ => new ActionRecord
                    {
                        Timestamp = input.Timestamp,
                        ElementName = elemName,
                        PatternName = InputSimulator.KeyboardPattern,
                        MethodName = InputSimulator.ComboText(input.Ctrl, input.Shift, input.Alt, input.VkCode),
                        Success = true,
                        Result = $"{procName} {ctrlType}",
                    },
                };

            AppendRecord(record, replacePrevious: false, source: "input-coord");
            AppLog.Write("RECORD", $"OnInputAction #{_steps.Count}: {record.MethodName} elem={elemName} type={ctrlType} pid={pid} proc={procName} at=({input.X},{input.Y})" +
                (record.MethodName is InputSimulator.DragMethod or InputSimulator.RightDragMethod ? $"→({input.EndX},{input.EndY})" : "") +
                (pid == 0 ? " [element vanished → coord only]" : ""));
        });
    }

    /// <summary>
    /// UIA 语义模式输入处理（严格纯语义，零坐标记录）：
    /// - 左键点击：元素有 InvokePattern → Invoke；元素销毁（点击即关窗的 OK/确定按钮竞态）→
    ///   coord:v1 延迟定位的 Invoke（回放时弹窗已被前置步骤重新打开，FromPoint 命中该按钮语义执行，光标不动）；
    ///   元素无 InvokePattern → 不记录（探针日志注明控件无语义能力）
    /// - 文本键：防抖 pending（键入中不即时读值——低级钩子先于目标处理按键，即时读必为旧值），
    ///   800ms 停顿/回车/非文本键/鼠标动作时读终值 → SetValue(merge)；Value（文本）/RangeValue（数字框）双通道
    /// - 回车：flush pending 后即时语义化——值类 SetValue(终值) / 按钮焦点 Invoke；全无 → 键盘 Enter 兜底记录
    /// - 左键拖动：起点元素 RangeValuePattern 终值 → SetValue(merge)；无 → 不记录
    /// - 右键点击：pixels 物理点击记录（回放真右键 SendInput；右键弹出的上下文菜单项随后照常语义化）——项8
    /// - 右键拖动/其他键（Tab/方向/F 键等）：无 UIA 语义等价且无回放语义，不记录（Tab 先 flush 键入）
    /// </summary>
    private void HandleUiaSemanticInput(InputActionRecord input, IUIAutomationElement? elem,
        int pid, string elemName, string procName, string ctrlType, string? specAtClick,
        string? primedPattern, string? primedMethod)
    {
        switch (input.Kind)
        {
            case InputActionKind.MouseLeftClick:
            {
                // ★ clickProbeFailed：语义探测**本身**失败（元素已失效/属性读不出来），
                //   区别于"元素活着但确实没有点击语义"（点空白/纯文本展示）。只有前者才兜底坐标——
                //   否则每次点页面空白都会留一条回放垃圾步骤。
                bool clickProbeFailed = false;
                if (elem is not null && TryBuildSemanticRecord(input, elem, elemName, procName, ctrlType, specAtClick,
                        primedPattern, primedMethod, out clickProbeFailed, out var semantic, out var replacePrev))
                {
                    // ★ 语义探测成功但**定位 spec 构建不出来**：这样的语义步骤回放时无从定位元素，
                    //   必然报「元素未找到」。改录 pixels 物理点击——回放按标题找窗+相对坐标真点击，
                    //   不依赖 UIA 定位（spec v3 拍板：coord 延迟定位通道停用）。
                    if (string.IsNullOrEmpty(semantic.ElementPath))
                    {
                        AppendRecord(MakePixelsRecord(input, "元素定位属性读取失败"), replacePrevious: false,
                            source: "input-semantic pixels-fallback");
                        AppLog.Write("RECORD", $"OnInputAction→pixels-fallback @({input.X},{input.Y}): " +
                            $"语义已探测但定位属性全空，改录 pixels（原语义 {semantic.PatternName}.{semantic.MethodName} elem={elemName} type={ctrlType} pid={pid}）");
                        return;
                    }
                    AppendRecord(semantic, replacePrev, source: $"input-semantic {input.Kind}");
                    AppLog.Write("RECORD", $"OnInputAction→semantic: {semantic.PatternName}.{semantic.MethodName}" +
                        $"({string.Join(", ", semantic.Parameters ?? Array.Empty<object?>())}) elem={elemName} type={ctrlType} pid={pid} proc={procName}");
                    return;
                }
                if (elem is null || clickProbeFailed)
                {
                    // ★ 点击即关窗竞态（Qt accept()/tk destroy）、或 Chromium 弹出菜单"点完即关"导致
                    //   元素在回调时已经失效：录制时读不到语义，但**点击真实发生了**。改录 pixels
                    //   物理点击（标题+winrect+相对点），回放按窗口锚点真点击——宁可留一条步骤，
                    //   也不能静默丢步（丢步用户根本不知道漏了什么）。
                    var pixels = MakePixelsRecord(input, elem is null ? "录制时元素已消失" : "点击瞬间元素已失效");
                    AppendRecord(pixels, replacePrevious: false, source: "input-semantic pixels-deferred");
                    AppLog.Write("RECORD", $"OnInputAction→pixels-deferred @({input.X},{input.Y}) " +
                        $"[{ (elem is null ? "录制时元素已消失" : "语义探测失败/元素已失效") }] 回放按窗口标题锚点物理点击");
                    return;
                }
                // 元素活着但探测不到点击语义的情况已在 TryBuildClickSemantic 里兜底成坐标步骤
                //（唯一例外是纯文本叶子），能走到这里说明是 Text/StaticText 或窗口级点击，不录
                return;
            }

            case InputActionKind.KeyDown:
            {
                // ★ 键盘录制三分类（Qt/tkinter 等自绘框架的数字框/文本框唯一录入通道）：
                //   1) 回车：即时处理——先 flush 防抖键入（前面字符已处理完，读到终值），
                //      再按 值类 SetValue / Invoke（表单提交）语义化；全无 → 键盘动作兜底（回放真实按键，
                //      值类 SetValue 无法触发 Qt 弹窗 accept 关闭，回车必须真实送达）
                //   2) 文本键（数字/字母/退格/空格/标点）：进入防抖 pending，停顿 800ms/回车/
                //      非文本键/鼠标动作时读终值 → 一条 SetValue(merge)——KeyDown 时刻按键尚未被
                //      目标处理，读值必为旧值，这是"输入数字变成旧值 65"的根因之一
                //   3) 其他键（Tab/方向/F 键）：无值语义，但 Tab/回车切换焦点 → flush pending 后不录
                var isEnter = input.VkCode == 0x0D;
                var isText = IsTextVk(input.VkCode);
                if (isEnter)
                {
                    FlushPendingKeys(reason: "enter");
                    if (elem is not null && TryBuildSemanticRecord(input, elem, elemName, procName, ctrlType, specAtClick,
                            primedPattern, primedMethod, out _, out var keyRecord, out var keyMerge))
                    {
                        // ★ 空 spec（逐层身份构建失败）→ 回放无从定位，改走键盘 Enter 兜底（真实按键）
                        if (string.IsNullOrEmpty(keyRecord.ElementPath))
                        {
                            AppLog.Write("RECORD", $"OnInputAction Enter: spec 构建失败（空串）→ 键盘 Enter 兜底 elem={elemName} type={ctrlType}");
                        }
                        else
                        {
                            AppendRecord(keyRecord, keyMerge, source: $"input-semantic {input.Kind}");
                            AppLog.Write("RECORD", $"OnInputAction→semantic: {keyRecord.PatternName}.{keyRecord.MethodName}" +
                                $"({string.Join(", ", keyRecord.Parameters ?? Array.Empty<object?>())}) elem={elemName} type={ctrlType} pid={pid} proc={procName}");
                            return;
                        }
                    }
                    // 回车兜底：键盘动作记录（UIA 语义模式唯一允许的 Input_Keyboard 记录——回车承载
                    // "提交"语义不可丢；回放 SendKeyCombo 真实按键）
                    var enter = new ActionRecord
                    {
                        Timestamp = input.Timestamp,
                        ElementName = elemName,
                        PatternName = InputSimulator.KeyboardPattern,
                        MethodName = "Enter",
                        Parameters = null,
                        Success = true,
                        Result = $"{procName} {ShortType(ctrlType)} Enter(回车兜底)",
                    };
                    AppendRecord(enter, replacePrevious: false, source: "input-semantic key-enter-fallback");
                    AppLog.Write("RECORD", $"OnInputAction→semantic: 键盘 Enter 兜底 elem={elemName} type={ctrlType} pid={pid} proc={procName}");
                    return;
                }
                if (isText)
                {
                    QueuePendingKey(elem, elemName, procName, ctrlType);
                    return;
                }
                // Tab/方向/F 键等：切焦点信号 → 先落盘键入终值，本身无语义不录
                FlushPendingKeys(reason: "non-text-key");
                return;
            }

            case InputActionKind.MouseLeftDrag:
                if (elem is not null && TryBuildSemanticRecord(input, elem, elemName, procName, ctrlType, specAtClick,
                        primedPattern, primedMethod, out _, out var dragRecord, out var dragMerge))
                {
                    // ★ 空 spec（逐层身份构建失败）→ 回放无从定位，拖动不录（滑块终值丢给探针日志）
                    if (string.IsNullOrEmpty(dragRecord.ElementPath))
                    {
                        AppLog.Write("RECORD", $"OnInputAction drag: spec 构建失败（空串）→ 不录 elem={elemName} type={ctrlType}");
                        return;
                    }
                    AppendRecord(dragRecord, dragMerge, source: $"input-semantic {input.Kind}");
                    AppLog.Write("RECORD", $"OnInputAction→semantic: {dragRecord.PatternName}.{dragRecord.MethodName}" +
                        $"({string.Join(", ", dragRecord.Parameters ?? Array.Empty<object?>())}) elem={elemName} type={ctrlType} pid={pid} proc={procName}");
                    return;
                }
                return; // 无 RangeValuePattern 的拖动：探针日志已注明（drag-no-rangevalue），不录

            case InputActionKind.MouseRightClick:
            {
                // 项8：右键无 UIA 语义等价，但点击真实发生 → pixels 物理点击（录制时窗口身份锚点，
                // 回放真右键 SendInput）。右键弹出的上下文菜单随后照常语义化录制（菜单项逐个左键可录）。
                // 项3：优先用按下时刻窗口身份——Up 时刻上下文菜单已弹出（瞬态浮层），
                // WindowAtPoint 会锚到「主机弹出窗口」→ 回放 window_not_found（用户实测）。
                // 新鲜度校验（±4px/3s，与左键预热同款）通过才采纳；失败回退 Up 时刻解析。
                var up = PixelRouteWin32.WindowAtPoint(input.X, input.Y);
                (IntPtr Hwnd, string Title, int Left, int Top, int Width, int Height)? win = up;
                var anchoredAtDown = false;
                var pw = _primedRightWin;
                _primedRightWin = null; // 用后即清，连续右键不复用旧快照
                if (pw is { Hwnd: not 0 } q
                    && (DateTime.Now - q.Tick).TotalSeconds <= 3.0
                    && Math.Abs(input.X - q.X) <= 4 && Math.Abs(input.Y - q.Y) <= 4)
                {
                    win = (q.Hwnd, q.Title, q.L, q.T, q.W, q.H);
                    anchoredAtDown = true;
                }
                var pixels = MakePixelsRecord(input, "右键点击（UIA 无语义等价，物理点击回放）", rightClick: true, win);
                AppendRecord(pixels, replacePrevious: false, source: "input-semantic pixels-rightclick");
                AppLog.Write("RECORD", $"OnInputAction→pixels-rightclick @({input.X},{input.Y}) elem={elemName} type={ctrlType} pid={pid} " +
                    $"窗口「{win.Value.Title}」{(anchoredAtDown ? "（按下时刻锚定，浮层未弹出）" : "（Up 时刻回退）")}");
                return;
            }

            default:
                // 右键拖动/双击/滚轮：无 UIA 可回放语义（双击已由两次独立语义点击覆盖），UIA 模式不录
                AppLog.Write("RECORD", $"UIA mode: {input.Kind} @({input.X},{input.Y}) 无语义等价，不记录");
                return;
        }
    }

    /// <summary>
    /// 自动录制补挂/切换监听（MainWindow 静默捕获链路在悬停元素有效时调用）。
    /// ★ 桌面根挂载：就地切换 pid 过滤（零真空期）；窗口级挂载：同 pid 不动、换 pid 重挂（窗口级注册 &lt;1s）。
    /// </summary>
    public void TryAttachAutoListener(int hoverProcessId, Guid? hoverElementContextId = null)
    {
        if (!_isRecording || !_isAutoMode) return;
        // 仅 UIA 语义模式需要按目标挂监听（输入钩子不依赖目标窗口）
        if ((GetCaptureOptions?.Invoke() ?? new CaptureOptions()).IsUiaMode != true) return;
        // 悬停自己 UI（如点停止按钮）不升级：挂到自己窗口子树后所有事件都会被"排除自己"过滤，录不到任何东西
        if (hoverProcessId == Environment.ProcessId) return;
        _hoverProcessId = hoverProcessId;
        if (hoverElementContextId.HasValue) _hoverEcId = hoverElementContextId;

        if (_autoListener is not null)
        {
            if (_listenerPid == hoverProcessId) return; // 目标未变（含窗口级/桌面根通用）

            if (_autoListener.IsDesktopScope)
            {
                // ★ 就地切换过滤目标：桌面根监听在岗时只改 pid，绝不重启（零真空期）
                _autoListener.UpdateTargetProcess(hoverProcessId);
                _listenerPid = hoverProcessId;
                return;
            }
            // 窗口级挂载范围固定，切进程需重挂（注册 <1s，窗口期小）
        }
        // 监听未启动（首次悬停）或窗口级需换目标 → 新起/重挂
        if ((DateTime.Now - _lastAttach).TotalSeconds < 2) return; // 防抖：鼠标扫过窗口不疯狂重挂

        if (_autoListener is not null)
        {
            AppLog.Write("RECORD", $"AutoListener re-attach: pid {_listenerPid} → {hoverProcessId} (window-subtree scope, must re-attach)");
            _autoListener.Stop();
            _autoListener.Dispose();
            _autoListener = null;
        }
        else
        {
            AppLog.Write("RECORD", $"AutoListener attach by hover: pid={hoverProcessId} (listener was not running)");
        }
        _lastAttach = DateTime.Now;
        StartUiaListener(); // 只重挂 UIA 监听（输入钩子不依赖目标，无需重启）
    }

    /// <summary>自动模式事件回调：UIA 事件 → UiaEventRecord → ActionRecord → 追加到脚本。
    /// 值类连续变化（逐字符输入/拖动过程）ReplacePrevious：替换上一条同元素同 Pattern 记录，只保留最终值。</summary>
    private void OnAutoEvent(UiaEventRecord uiaEvent)
    {
        // ★ 用 BeginInvoke 而不是 Invoke：UIA 回调在管道线程，Invoke 会让它同步等 UI 线程，
        //   UI 一忙（刷新列表/抓树）事件就排队，卡顿后成批涌出来，看起来就是"点一下刷出很多动作"。
        Dispatcher.BeginInvoke(() =>
        {
            if (!_isRecording) return;

            var record = uiaEvent.ToActionRecord();

            // ★ 输入锚过滤（最关键的一道）：属性变化事件是"结果"，一次用户操作会连带触发大量
            //   后代元素的连锁事件——实测展开一行刷出 139 条 ExpandCollapse Changed，元素名甚至是
            //   "AccessKey: Property does not exist" 这种属性行文本，全录下来就是"点一下录上百个动作"。
            //   只有"与最近一次用户输入命中同一元素"的事件才可能是真正要录的动作。
            var sinceInput = (DateTime.Now - _lastInputTick).TotalMilliseconds;
            if (sinceInput > 1500)
            {
                AppLog.Write("RECORD", $"[anchor] 丢弃无输入锚事件 {uiaEvent.EventName} " +
                    $"elem='{TruncLog(uiaEvent.ElementName, 30)}'（距上次用户输入 {sinceInput:F0}ms > 1500ms）");
                return;
            }
            if (!string.IsNullOrEmpty(_lastInputRuntimeId) && !string.IsNullOrEmpty(uiaEvent.RuntimeId)
                && uiaEvent.RuntimeId != _lastInputRuntimeId)
            {
                AppLog.Write("RECORD", $"[anchor] 丢弃非本元素事件 {uiaEvent.EventName} " +
                    $"elem='{TruncLog(uiaEvent.ElementName, 30)}' rid={uiaEvent.RuntimeId} ≠ 输入锚 {_lastInputRuntimeId}");
                return;
            }
            // ★ 事件洪水节流：同元素（spec 忽略 rect 抖动）同 Pattern 同方法在 400ms 内重复触发只留一条。
            //   部分控件一次点击会连带触发多条属性事件，这些不是用户操作，回放也是无意义的重复动作。
            //   值类（ReplacePrevious=true，逐字符输入/拖动）不走节流，靠 merge 保留最终值。
            if (!uiaEvent.ReplacePrevious
                && _lastAppendedNode is { Kind: StepKinds.Action } tail
                && tail.Action is not null
                && tail.Action.PatternName == record.PatternName
                && tail.Action.MethodName == record.MethodName
                && MergeKey(tail.Action) == MergeKey(record)
                && (record.Timestamp - tail.Action.Timestamp).TotalMilliseconds < 400)
            {
                AppLog.Write("RECORD", $"[throttle] 丢弃重复事件 {record.PatternName}.{record.MethodName} elem={record.ElementName}");
                return;
            }

            var detail = record.Parameters is { Length: > 0 }
                ? $"{record.MethodName}({string.Join(", ", record.Parameters)})"
                : record.MethodName;

            // ★ 双通道合流：与输入语义化记录共用 merge（同元素同 Pattern 同方法只留一条）
            AppendRecord(record, uiaEvent.ReplacePrevious, source: $"uia {uiaEvent.EventName}",
                statusText: $"● 已捕获 {_steps.Count} 个动作: {detail} ({TextFit.OneLine(uiaEvent.ElementName, 60)})");
        });
    }

    /// <summary>统一追加记录（UIA 事件/输入语义化/坐标回退共用）：
    /// replacePrevious=true 时若链路上最后一条同元素（spec 忽略 rect 抖动）同 Pattern 同方法 → 原位替换（值类合并去抖）。
    /// ★ 树形步骤为 UI 主数据（_steps）；_script.Records 同步维护（旧格式导出/计数兼容）。
    /// ★ "插入动作"锚点（_insertAnchor）生效时：新动作依次插到锚点之后（选中行下方连续插入，项5b 同语义），并推进锚点。</summary>
    private void AppendRecord(ActionRecord record, bool replacePrevious, string source, string? statusText = null)
    {
        var merged = false;
        if (replacePrevious && _lastAppendedNode is { Kind: StepKinds.Action } lastNode
            && lastNode.Action is not null && MergeKey(lastNode.Action) == MergeKey(record))
        {
            lastNode.Action = record;
            if (_script.Records.Count > 0) _script.Records[^1] = record;
            merged = true;
        }
        else
        {
            // ★ Route 固化点：录制时按 spec 前缀判定并写进节点（spec v3 拍板：路线录制时定，运行时不降级）
            var node = new StepNode { Kind = StepKinds.Action, Action = record, Route = StepRoutes.FromSpec(record.ElementPath) };
            InsertRecordedNode(node);
            _script.Records.Add(record);
        }

        RefreshTree();
        var detail = record.Parameters is { Length: > 0 }
            ? $"{record.MethodName}({string.Join(", ", record.Parameters)})"
            : record.MethodName;
        TxtStatus.Text = statusText ?? $"● 已捕获 {_steps.Count} 个动作: {detail}" +
                         (record.ElementName != "" ? $" ({TextFit.OneLine(record.ElementName, 60)})" : "") +
                         (_insertAnchor is not null ? "（插入模式）" : "");
        if (merged)
            AppLog.Write("RECORD", $"AppendRecord merge[{source}]: {record.PatternName}.{record.MethodName}" +
                $"({string.Join(", ", record.Parameters ?? Array.Empty<object?>())}) elem={record.ElementName}");
    }

    /// <summary>录制动作落树：锚点模式下插到锚点节点之后（连续保持录制顺序），否则根级末尾追加。</summary>
    private void InsertRecordedNode(StepNode node)
    {
        if (_insertAnchor is not null)
        {
            var list = FindParentList(_insertAnchor, _steps, out var idx);
            if (list is not null)
            {
                list.Insert(idx + 1, node);
                _insertAnchor = node;
                _lastAppendedNode = node;
                return;
            }
            _insertAnchor = null; // 锚点被外部删除（如清空）→ 回落根级末尾
        }
        _steps.Add(node);
        _lastAppendedNode = node;
    }

    /// <summary>merge 判定键：spec 去掉 rect 段（双通道对同一元素读 rect 时机不同会差 1~2px）+ Pattern.方法。</summary>
    private static string MergeKey(ActionRecord r)
    {
        var path = r.ElementPath ?? "";
        var cut = path.IndexOf("|rect=", StringComparison.Ordinal);
        if (cut > 0) path = path[..cut];
        return $"{path}|{r.PatternName}.{r.MethodName}";
    }

    /// <summary>
    /// 输入动作 → 元素 Pattern 语义化（UIA 语义模式通道2）：
    /// 左键点击 → InvokePattern.Invoke；文本类按键 → 焦点元素 ValuePattern 实时完整值 SetValue（merge）；
    /// 左键拖动 → 起点元素 RangeValuePattern 抬起时刻终值 SetValue（merge）。
    /// 元素不支持对应 Pattern 或读取失败 → 返回 false（调用方回退坐标记录）。
    /// </summary>
    private bool TryBuildSemanticRecord(InputActionRecord input, IUIAutomationElement? elem,
        string elemName, string procName, string ctrlType, string? specOverride,
        string? primedPattern, string? primedMethod,
        out bool clickProbeFailed, out ActionRecord record, out bool replacePrevious)
    {
        record = null!;
        replacePrevious = false;
        clickProbeFailed = false;
        if (elem is null) return false;
        try
        {
            switch (input.Kind)
            {
                case InputActionKind.MouseLeftClick:
                {
                    // ★ 窗口级元素点击（标题栏/空白客户区 ElementFromPoint 命中 Window）：Qt 窗口误报 InvokePattern，
                    //   记录只会成为回放垃圾步骤（日志实锤：点主窗口空白 → Invoke on Window 被回放）→ 不录
                    //   （20261222 阶段B：ctrlType 已是 TreeSampler 短名，"Window" 全等判定）
                    if (ctrlType == "Window")
                    {
                        var wkey = $"{procName}|{elemName}|click-window";
                        if (_patternProbeLogged.TryAdd(wkey, 1))
                            AppLog.Write("RECORD", $"[semantic-probe] click-on-window: elem='{TruncLog(elemName, 40)}' 窗口级点击无控件语义（激活窗口）→ 不记录");
                        break;
                    }
                    // ★ 按点击语义优先级探测真实 Pattern（不能默认 Invoke）：
                    //   Chromium 的菜单项/自绘按钮常常只有 ExpandCollapse、没有 Invoke，
                    //   以前一律只认 Invoke → 这些点击要么被丢弃、要么回放必然失败。
                    if (TryBuildClickSemantic(elem, elemName, procName, ctrlType, input.Timestamp, input.X, input.Y,
                            specOverride, primedPattern, primedMethod, out clickProbeFailed, out record))
                    {
                        replacePrevious = false;
                        return true;
                    }

                    // ★ 语义化失败也不能静默丢步：Chromium 弹出菜单项"抬起即关"，此时
                    //   Pattern 全集探测返回**空且不抛异常**（日志实锤：MenuItem 'New issue'
                    //   supported=[]）。以前这里直接 break → 用户明明点了菜单项，第 2 步却没有。
                    //   现在一律留一条 pixels 物理点击步骤（标题+winrect+相对点），回放真点击。
                    //   唯一例外：命中纯文本叶子（Text/StaticText），点它没有可执行语义，录下来只是噪声。
                    var clickShortType = ShortType(ctrlType);
                    if (clickShortType is "Text" or "StaticText")
                    {
                        LogPatternProbe(elem, elemName, ctrlType, procName, "click-text-no-op");
                        break;
                    }
                    LogPatternProbe(elem, elemName, ctrlType, procName, "click-no-semantic");
                    record = MakePixelsRecord(input, $"点击未探测到可执行语义（{clickShortType}）");
                    replacePrevious = false;
                    return true;
                }

                case InputActionKind.KeyDown:
                {
                    // ★ 仅回车走此分支（文本键已分流到防抖 pending——KeyDown 时刻按键尚未被目标处理，
                    //   即时读值必为旧值；回车时刻前面字符均已处理完，读到的是终值）。
                    //   回车语义：值类控件 → SetValue 终值（Qt 数字框回车=提交编辑，值不变）；
                    //   按钮焦点 → Invoke（表单提交）。RangeValue 是 Qt QDoubleSpinBox/QSlider 等
                    //   数字控件的关键通道（它们没有 ValuePattern），此前缺失导致数字框回车无记录。
                    if (input.VkCode != 0x0D) break;
                    var vp = GetPattern<IUIAutomationValuePattern>(elem, PatternIds.Value);
                    if (vp is not null && vp.CurrentIsReadOnly == 0)
                    {
                        var value = vp.CurrentValue;
                        if (value is not null)
                        {
                            replacePrevious = true;
                            record = BuildSemantic(elem, "ValuePattern", "SetValue", new object?[] { value },
                                result: $"{procName} {ShortType(ctrlType)} → \"{value}\"", elemName, input.Timestamp, specOverride);
                            return true;
                        }
                    }
                    var rp = GetPattern<IUIAutomationRangeValuePattern>(elem, PatternIds.RangeValue);
                    if (rp is not null && rp.CurrentIsReadOnly == 0)
                    {
                        var value = rp.CurrentValue;
                        replacePrevious = true;
                        record = BuildSemantic(elem, "RangeValuePattern", "SetValue", new object?[] { value },
                            result: $"{procName} {ShortType(ctrlType)} → {value}", elemName, input.Timestamp, specOverride);
                        return true;
                    }
                    // 回车且焦点无值类 Pattern（按钮焦点）→ Invoke（表单提交语义）
                    if (GetPattern<IUIAutomationInvokePattern>(elem, PatternIds.Invoke) is not null)
                    {
                        replacePrevious = false;
                        record = BuildSemantic(elem, "InvokePattern", "Invoke", null,
                            result: $"{procName} {ShortType(ctrlType)} Invoke(Enter)", elemName, input.Timestamp, specOverride);
                        return true;
                    }
                    LogPatternProbe(elem, elemName, ctrlType, procName, "key-no-value");
                    break;
                }

                case InputActionKind.MouseLeftDrag:
                {
                    // 拖动：抬起时刻起点元素（滑块）的 RangeValue 已是终值（merge 合并拖动过程）
                    var rp = GetPattern<IUIAutomationRangeValuePattern>(elem, PatternIds.RangeValue);
                    if (rp is not null && rp.CurrentIsReadOnly == 0)
                    {
                        var value = rp.CurrentValue;
                        replacePrevious = true;
                        record = BuildSemantic(elem, "RangeValuePattern", "SetValue", new object?[] { value },
                            result: $"{procName} {ShortType(ctrlType)} → {value}", elemName, input.Timestamp, specOverride);
                        return true;
                    }
                    LogPatternProbe(elem, elemName, ctrlType, procName, "drag-no-rangevalue");
                    break;
                }
            }
        }
        catch { /* pattern 查询/读值失败 → 坐标回退 */ }
        return false;
    }

    /// <param name="specOverride">**点击发生瞬间**抓到的定位 spec（见 OnInputAction）。Chromium 弹出菜单项
    /// 在点击后几百毫秒就失效，此时才去读 Name/ControlType/Rect 全是空（实测只剩 RuntimeId 侥幸可读），
    /// 所以必须在元素还新鲜的那一刻先抓一份，语义化时直接用。传 null 表示没抓到，按当下现读。</param>
    private static ActionRecord BuildSemantic(IUIAutomationElement elem, string pattern, string method,
        object?[]? parameters, string result, string elemName, DateTime timestamp,
        string? specOverride = null) => new()
    {
        Timestamp = timestamp,
        ElementName = elemName,
        ElementPath = specOverride ?? BuildSpec(elem),   // spec 定位（回放经 ResolveBySpec 重定位，不依赖坐标）
        PatternName = pattern,
        MethodName = method,
        Parameters = parameters,
        Success = true,
        Result = result,
    };

    /// <summary>
    /// 点击语义探测：**直接读元素实际支持的 Pattern 全集**（interop 无批量查询 API，
    /// 按 UiaPatternCatalog.All 全表逐个试，见 SupportedPatterns），
    /// 再按 UiaPatternCatalog.ClickActions 的优先级挑一个"点一下这个元素"最贴切的动作用，
    /// 并把真实 Pattern 名 + 该元素支持的全部 Pattern 写进脚本。
    /// 之所以不能固定枚举几类：浏览器/Chromium 的自绘控件、Win32 老控件、Qt 自绘控件的
    /// 能力组合千差万别（只有 ExpandCollapse、只有 LegacyIAccessible、只有 SelectionItem…），
    /// 固定探测链必然漏；能力全集同时进 Result，回放失败时一眼能看出该元素到底能干什么。
    /// </summary>
    private bool TryBuildClickSemantic(IUIAutomationElement elem, string elemName, string procName,
        string ctrlType, DateTime ts, int ptX, int ptY, string? specOverride,
        string? primedPattern, string? primedMethod,
        out bool probeFailed, out ActionRecord record)
    {
        record = null!;
        var failed = false;
        var walker = UiaGateway.CreateUia().ControlViewWalker; // 20261222 阶段B：原生 interop walker（父链上溯/下钻共用）

        // ① 先试 ElementFromPoint 命中的元素本身
        var hit = TryOn(elem, elemName, ctrlType, specOverride);
        if (hit is not null) { record = hit; probeFailed = failed; return true; }
        if (failed) { probeFailed = true; return false; }  // 元素已失效 → 调用方走坐标兜底

        // ② ElementFromPoint 在 Qt / Chromium 上常常返回最上层的 **Text**（Qt 树项的文字、网页里的链接文字），
        //    真正可交互的是它的祖先（TreeItem / ListItem / Hyperlink）。沿父链向上找第一个"高置信
        //    可点击"的祖先再试一次——否则点树项永远录不出步骤
        //    （日志实锤：elem='树项目' type=ControlType.Text，而它父链上的 TreeItem 有 SelectionItem）。
        IUIAutomationElement? ancestor = null;
        try
        {
            var cur = elem;
            for (var i = 0; i < 6 && cur is not null; i++)
            {
                cur = walker.GetParentElement(cur);
                if (cur is null) break;
                if (HasHighConfidenceClickPattern(cur)) { ancestor = cur; break; }
            }
        }
        catch { /* 父链读不到就放弃 */ }

        if (ancestor is not null)
        {
            var ancName = elemName;
            var ancType = ctrlType;
            try { var n = ancestor.CurrentName; if (!string.IsNullOrEmpty(n)) ancName = n; } catch { }
            try { var t = TreeSampler.ControlTypeName(ancestor.CurrentControlType); if (!string.IsNullOrEmpty(t)) ancType = t; } catch { }

            // ★ 祖先必须现读 spec：叶子的 spec 会定位到 Text 上，回放点它等于没点
            hit = TryOn(ancestor, ancName, ancType, null);
            if (hit is not null)
            {
                record = hit;
                AppLog.Write("RECORD", $"[semantic-probe] click 上溯到可交互祖先: '{TruncLog(elemName, 30)}'({ShortType(ctrlType)})" +
                    $" → '{TruncLog(ancName, 30)}'({ShortType(ancType)}) {record.PatternName}.{record.MethodName}");
                probeFailed = failed;
                return true;
            }
        }

        // ②½ ElementFromPoint 在 XAML 岛（Win11 任务栏/开始菜单）上穿不进去：命中测试只返回顶层容器
        //    （实测 WPF 与 raw UIA ElementFromPoint 在任务栏按钮中心都只回 Shell_TrayWnd Pane，
        //    supported=[]；按钮的 Pattern 全集只有树遍历能看到）。向下做"点在矩形内"最深命中
        //    搜索（ControlView，深度≤6，每层只走含点的分支），对最深命中及其上溯 2 层逐个试
        //    语义——点任务栏图标由此录成 structure（身份齐全：Name+AutomationId+Invoke）。
        var deep = FindDeepestAtPoint(elem, ptX, ptY);
        if (deep is not null && !ReferenceEquals(deep, elem))
        {
            var walkCur = deep;
            for (var up = 0; up < 3 && walkCur is not null; up++)
            {
                var dName = elemName;
                var dType = ctrlType;
                try { var n = walkCur.CurrentName; if (!string.IsNullOrEmpty(n)) dName = n; } catch { }
                try { var t = TreeSampler.ControlTypeName(walkCur.CurrentControlType); if (!string.IsNullOrEmpty(t)) dType = t; } catch { }
                hit = TryOn(walkCur, dName, dType, null);
                if (hit is not null)
                {
                    record = hit;
                    AppLog.Write("RECORD", $"[semantic-probe] click 下钻命中(命中测试穿不透的容器，XAML 岛): " +
                        $"'{TruncLog(dName, 30)}'({ShortType(dType)}) {record.PatternName}.{record.MethodName}");
                    probeFailed = failed;
                    return true;
                }
                try { walkCur = walker.GetParentElement(walkCur); } catch { walkCur = null; }
                if (ReferenceEquals(walkCur, elem)) walkCur = null; // 上溯不越过 FromPoint 命中层
            }
        }

        // ③ 按下时刻缓存的语义：Up 时刻 Chromium 菜单项已销毁，Pattern 全集探测返回空
        //   （实测连续三次录制 New issue，只有第一次 supported=[InvokePattern]，其余全 []→坐标）。
        //   Down 那一刻元素一定还在，那次探测就是唯一可靠的依据。
        if (primedPattern is not null)
        {
            var method = primedMethod ?? "Invoke";
            record = BuildSemantic(elem, primedPattern, method, null,
                $"{procName} {ShortType(ctrlType)} {method}　patterns=[按下时刻探测]", elemName, ts, specOverride);
            AppLog.Write("RECORD", $"[semantic-probe] 采用按下时刻缓存的语义: {primedPattern}.{method} " +
                $"elem='{TruncLog(elemName, 30)}'（抬起时元素已失效，现场探测不可用）");
            probeFailed = failed;
            return true;
        }

        LogPatternProbe(elem, elemName, ctrlType, procName, "click-no-semantic");
        probeFailed = failed;
        return false;

        /// <summary>在某一个元素上按 ClickActions 优先级挑点击语义（成功返回记录，否则 null）。
        /// 每个 Pattern 独立容错：Toggle 状态 / ExpandCollapse 状态读不到不影响其它能力。</summary>
        ActionRecord? TryOn(IUIAutomationElement target, string targetName, string targetType, string? spec)
        {
            var shortType = ShortType(targetType);
            try
            {
                // ★ 元素支持的 Pattern 全集（interop 无批量查询 API，按 All 全表逐个试，
                //   WAF 内部同样是拿全表逐个试，这里一次拿到，不再自己维护探测链）
                var (ids, names) = SupportedPatterns(target);
                var capability = names.Count > 0 ? string.Join(",", names) : "(none)";

                // ★ DoDefaultAction 不算可保证的点击（20261222 拍板）：Win11 任务栏按钮实测
                //   只有 LegacyIAccessible，DoDefaultAction 调用后前台纹丝不动（探针实锤空操作），
                //   录成语义步回放=静默无效。只有 LegacyIAccessible、没有 Invoke/Toggle/
                //   SelectionItem/ExpandCollapse 之一 → 放弃语义，调用方落 pixels 物理点击。
                if (!ids.Contains(PatternIds.Invoke) && !ids.Contains(PatternIds.Toggle)
                    && !ids.Contains(PatternIds.SelectionItem) && !ids.Contains(PatternIds.ExpandCollapse))
                {
                    LogPatternProbe(target, targetName, targetType, procName, "legacy-only-no-op");
                    return null;
                }

                foreach (var action in UiaPatternCatalog.ClickActions)
                {
                    if (!ids.Contains(action.PatternId)) continue;

                    var method = action.MethodName;
                    var extra = "";
                    if (action.Kind == UiaPatternCatalog.ClickKind.Toggle)
                    {
                        // Toggle 是翻转：把点击后的状态写进脚本，回放时能核对（UIA 没有 SetState，无法自动纠偏）
                        try
                        {
                            if (GetPattern<IUIAutomationTogglePattern>(target, PatternIds.Toggle) is { } tp)
                                extra = $"→{ToggleName((int)tp.CurrentToggleState)}";
                        }
                        catch { /* 状态读不到 */ }
                    }
                    else if (action.Kind == UiaPatternCatalog.ClickKind.ExpandCollapse)
                    {
                        // ★ 录制回调在点击生效之后取元素，读到的展开状态已是"点击造成的结果"，
                        //   所以动作取"达到该状态的那个动作"，不能取反（取反会把"打开菜单"录成 Collapse）。
                        var collapsed = false;
                        try
                        {
                            if (GetPattern<IUIAutomationExpandCollapsePattern>(target, PatternIds.ExpandCollapse) is { } ecp)
                                collapsed = (int)ecp.CurrentExpandCollapseState == 0; // 0=Collapsed（interop 枚举按值判）
                        }
                        catch { /* 状态读不到按展开处理 */ }
                        method = collapsed ? "Collapse" : "Expand";
                    }

                    return BuildSemantic(target, action.PatternName, method, null,
                        $"{procName} {shortType} {method}{extra}　patterns=[{capability}]", targetName, ts, spec);
                }
            }
            catch { failed = true; /* 元素已失效/属性读不出来 → 调用方用坐标兜底，不静默丢步 */ }
            return null;
        }
    }

    /// <summary>高置信"点击语义"Pattern：Invoke(10000) / SelectionItem(10010) / ExpandCollapse(10005) / Toggle(10015)。
    /// ★ 刻意不含 LegacyIAccessible(10018)：Pane/Window/Custom 这类容器几乎都报它，沿父链上会误判到容器上。</summary>
    private static bool HasHighConfidenceClickPattern(IUIAutomationElement el)
    {
        try
        {
            var (ids, _) = SupportedPatterns(el);
            return ids.Contains(10000) || ids.Contains(10010) || ids.Contains(10005) || ids.Contains(10015);
        }
        catch { /* 元素已销毁 */ }
        return false;
    }

    /// <summary>按下时刻探测一次"点击语义"（与 UP 现场探测共用同一张优先级表），
    /// 供 UP 后元素已销毁时降级使用——Chromium 弹出菜单项抬手即关，
    /// 抬手后全表探测返回空集且不抛异常，此时只有按下时刻的结果可信。
    /// ★ ExpandCollapse 的方向取"点击前状态的反面"：点击会翻转展开状态，
    ///   而 UP 现场探测是"点击后读状态直接取"，两者等价，这里不再受"点击后元素消失"影响。</summary>
    private static (string? Pattern, string? Method) ProbeClickAction(IUIAutomationElement el)
    {
        try
        {
            var (ids, _) = SupportedPatterns(el);
            if (ids.Count == 0) return (null, null);
            // ★ 与 TryOn 同规则：只有 LegacyIAccessible 的元素 DoDefaultAction 是空操作
            //  （20261222 任务栏按钮探针实锤）——按下时刻缓存也不录语义，交给 pixels 兜底
            if (!ids.Contains(PatternIds.Invoke) && !ids.Contains(PatternIds.Toggle)
                && !ids.Contains(PatternIds.SelectionItem) && !ids.Contains(PatternIds.ExpandCollapse))
                return (null, null);

            foreach (var action in UiaPatternCatalog.ClickActions)
            {
                if (!ids.Contains(action.PatternId)) continue;
                var method = action.MethodName;
                if (action.Kind == UiaPatternCatalog.ClickKind.ExpandCollapse)
                {
                    // interop 枚举按值判（Collapsed=0/Expanded=1/PartiallyExpanded=2/LeafNode=3）
                    var expanded = false;
                    try
                    {
                        if (GetPattern<IUIAutomationExpandCollapsePattern>(el, PatternIds.ExpandCollapse) is { } ecp)
                            expanded = (int)ecp.CurrentExpandCollapseState == 1;
                    }
                    catch { /* 状态读不到按展开处理 */ }
                    // 点击前 Expanded → 点击后收起 → Collapse；其余（Collapsed/PartiallyExpanded/Leaf）→ Expand
                    method = expanded ? "Collapse" : "Expand";
                }
                return (action.PatternName, method);
            }
        }
        catch { /* 元素已失效：交给坐标兜底 */ }
        return (null, null);
    }

    /// <summary>文本类虚拟键（会产生字符输入/删除的键）：主键区 0-9、A-Z、小键盘数字与运算符、空格、Back、OEM 标点。
    /// 回车在 KeyDown 分支单独处理（Value 优先、按钮焦点时 Invoke）；Tab/方向/F 键等无语义不录。
    /// ★ 小键盘 VK_NUMPAD0-9(0x60-0x69) 必须算文本键——NumLock 开时产生数字字符，
    ///   数字输入（QDoubleSpinBox 等）高频走小键盘，漏掉即"键入完全丢失"（日志实锤：captured 计数含键、零 KeyQueue）。</summary>
    private static bool IsTextVk(uint vk) =>
        vk is >= 0x30 and <= 0x5A    // 0-9、A-Z（主键区）
        or >= 0x60 and <= 0x6F       // 小键盘：NUMPAD0-9(0x60-69)、* + - . / 等运算符(0x6A-6F)
        or 0x20 or 0x08              // Space、Back（删除也改变值，读实时值即最终值）
        or >= 0xBA and <= 0xC0       // OEM 标点 ;=,-./`
        or >= 0xDB and <= 0xDE;      // OEM 标点 [\]'

    private static string ShortType(string programmaticName) =>
        programmaticName.StartsWith("ControlType.", StringComparison.Ordinal)
            ? programmaticName["ControlType.".Length..]
            : programmaticName;

    // ==== interop Pattern 探针（20261222 阶段B：托管桥 → 原生 interop 迁移配套） ====
    // WPF 桥的 GetSupportedPatterns()/TryGetCurrentPattern 在 interop 上没有对应物
    // （COM IUIAutomationElement 没有"批量查询支持哪些 Pattern"的 API），照 Axe.Windows/WAF
    // 同款手法按 UiaPatternCatalog.All 全表逐个试。

    /// <summary>元素实际支持的 Pattern 全集：id 集合 + 能力名清单（诊断/脚本记录用，
    /// 名称与托管桥 ProgrammaticName 同口径，如 "InvokePattern"）。</summary>
    private static (HashSet<int> Ids, List<string> Names) SupportedPatterns(IUIAutomationElement el)
    {
        var ids = new HashSet<int>();
        var names = new List<string>();
        foreach (var kv in UiaPatternCatalog.All)
        {
            try
            {
                if (el.GetCurrentPattern(kv.Key) is null) continue;
                ids.Add(kv.Key);
                names.Add(kv.Value);
            }
            catch { /* 单个 Pattern 查询失败按不支持算 */ }
        }
        return (ids, names);
    }

    /// <summary>按 PatternId 取强类型 Pattern（托管桥 TryGetCurrentPattern 等价物）；
    /// 不支持/元素已销毁返回 null。</summary>
    private static T? GetPattern<T>(IUIAutomationElement el, int patternId) where T : class
    {
        try { return el.GetCurrentPattern(patternId) as T; }
        catch { return null; }
    }

    /// <summary>ToggleState → 显示名（interop 枚举按值判：0=Off/1=On/2=Indeterminate，LiveElementReader 同口径）。</summary>
    private static string ToggleName(int s) => s switch { 1 => "On", 2 => "Indeterminate", _ => "Off" };

    /// <summary>XAML 岛下钻：从命中元素向下找"点在矩形内"的最深 ControlView 后代（深度≤maxDepth）。
    /// 每层只走含点的分支（代价 O(每层兄弟数) 次 rect 读）。命中测试（ElementFromPoint）对
    /// Win11 任务栏等 XAML 岛只返回顶层容器，树遍历才能看到真按钮（实测：WPF/raw FromPoint
    /// 都回 Shell_TrayWnd Pane，而树搜能看到 TaskListButton 全集）。</summary>
    private static IUIAutomationElement? FindDeepestAtPoint(IUIAutomationElement root, int x, int y, int maxDepth = 6)
    {
        IUIAutomationElement? deepest = null;
        IUIAutomationTreeWalker? walker = null;
        try { walker = UiaGateway.CreateUia().ControlViewWalker; } catch { return null; } // 20261222 阶段B：原生 interop walker
        try
        {
            var cur = root;
            for (var depth = 0; depth < maxDepth && cur is not null; depth++)
            {
                IUIAutomationElement? next = null;
                try
                {
                    var child = walker.GetFirstChildElement(cur);
                    while (child is not null)
                    {
                        var contains = false;
                        try
                        {
                            // interop tagRECT 为物理像素，与钩子来的 x/y 同口径（托管桥的 Rect 是 DIP）
                            var r = child.CurrentBoundingRectangle;
                            contains = x >= r.left && x < r.right && y >= r.top && y < r.bottom;
                        }
                        catch { /* 单个孩子 rect 读不到按不含点算 */ }
                        if (contains) { next = child; break; }
                        child = walker.GetNextSiblingElement(child);
                    }
                }
                catch { /* 子树枚举失败按当前命中算 */ }
                if (next is null) break;
                deepest = next;
                cur = next;
            }
        }
        catch { /* 根读不到按无下钻算 */ }
        return deepest;
    }

    /// <summary>pixels 路线记录（spec v3 阶段③，元素已消失/定位属性读不出/无点击语义时的兜底）：
    /// 身份 = sig[0]（窗口层身份，2026-12-22 拍板：认窗与 structure 同规则，标题不参与身份、只留展示）
    /// + 录制时 winrect + 窗口相对动作点 at。回放走 PixelRoute.ReplayClick 的 fail-closed 六步链
    /// （sig[0] 认窗→最小化→尺寸校验→前台化→落点遮挡预检→物理点击）。
    /// 落点取不到窗口（桌面空白等）或窗口身份读不出/无锚（无 Name/AutoId——运行时必 ambiguous）→
    /// spec 留空串，回放 ValidateSpec 显式失败（不静默丢步、不录无身份的像素步）。
    /// window 非空 = 调用方已持有窗口身份（右键按下时刻锚定，项3）——不再按 Up 时刻坐标重解析。</summary>
    private static ActionRecord MakePixelsRecord(InputActionRecord input, string why, bool rightClick = false,
        (IntPtr Hwnd, string Title, int Left, int Top, int Width, int Height)? window = null)
    {
        var (hwnd, title, l, t, w, h) = window ?? PixelRouteWin32.WindowAtPoint(input.X, input.Y);
        var spec = "";
        var anchored = false;
        if (hwnd != IntPtr.Zero)
        {
            var wl = SpecResolver.ReadWindowIdentity(hwnd);
            var enc = wl is null ? "" : PathIdentity.EncodeLayer(wl);
            if (PathIdentity.LayerHasAnchor(enc))
            {
                spec = $"spec:v3|route=pixels|title={Uri.EscapeDataString(title)}|sig={enc}|winrect={l},{t},{w},{h}|at={input.X - l},{input.Y - t}";
                anchored = true;
            }
            else
                // 20261230 拍板：窗口锚读不出（副屏任务栏等无名岛窗）不再拒录，退化为绝对坐标像素步
                AppLog.Write("RECORD", $"pixels 捕获：窗口「{title}」身份读不出或无锚（sig={enc}），退化绝对坐标像素步（回放盲点，拍板：宁盲点不拒跑）");
        }
        else
            AppLog.Write("RECORD", $"pixels 捕获：落点 ({input.X},{input.Y}) 没有顶层窗口，退化绝对坐标像素步");
        if (!anchored)
            spec = PixelRoute.BuildAbsSpec(input.X, input.Y);
        return new ActionRecord
        {
            Timestamp = input.Timestamp,
            ElementName = anchored ? $"(pixels·「{title}」)" : "(pixels·绝对坐标·无窗口锚)",
            ElementPath = spec,
            PatternName = PixelRoute.ClickPattern,
            MethodName = rightClick ? InputSimulator.RightClickMethod : "Click", // 回放端按 MethodName 分流左右键
            Parameters = null,
            Success = true,
            Result = $"pixels {(rightClick ? "右键" : "")}点击 @({input.X},{input.Y})（{why}）",
        };
    }

    /// <summary>与回放 ResolveBySpec 对齐的元素 spec（spec:v3|route=structure，spec-v3-双路线契约方案 §3.1）。
    /// ★ 必须**逐字段读** Current* 属性：Chromium 弹出菜单项只要有一个属性读不到，
    ///   整个元素就报废（原来 catch 后只剩空壳 spec）。
    /// ★ v2 契约：窗口身份（proc/pid/title）+ 从窗口根到目标的逐层 path/sig——位置升级为身份，
    ///   回放逐层校验漂移。v2 增强段构建失败 → 返回空串（调用方改录坐标），绝不做无逐层身份的
    ///   属性快照 spec（回放端已无模糊兜底通道，无身份的 spec 必然失败）。</summary>
    private static string BuildSpec(IUIAutomationElement elem)
    {
        string autoId = "", name = "", type = "", cls = "", rectStr = "", rid = "";

        try { autoId = elem.CurrentAutomationId ?? ""; } catch { }
        try { name = elem.CurrentName ?? ""; } catch { }
        try { type = TreeSampler.ControlTypeName(elem.CurrentControlType); } catch { }
        try { cls = elem.CurrentClassName ?? ""; } catch { }
        try
        {
            // interop tagRECT 为物理像素（托管桥的 Rect 是 DIP）——与钩子坐标/回放端同口径
            var r = elem.CurrentBoundingRectangle;
            if (r.right > r.left && r.bottom > r.top)
                rectStr = $"{r.left},{r.top},{r.right},{r.bottom}";
        }
        catch { }
        try
        {
            var ids = elem.GetRuntimeId();
            if (ids is { Length: > 0 }) rid = string.Join(".", ids);
        }
        catch { }

        // 定位信息一条都读不到 → 返回空串，调用方改录坐标（绝不录成空壳 spec 这种回放必死的空步）
        if (autoId.Length == 0 && name.Length == 0 && type.Length == 0
            && cls.Length == 0 && rectStr.Length == 0 && rid.Length == 0) return "";

        // ★ v2 或空串：逐层身份构建不出来就不录 spec（调用方对空串都有改录坐标/跳过的兜底）
        var v2 = TryBuildSpecV2Parts(elem);
        if (v2 is null)
        {
            AppLog.Write("RECORD", $"BuildSpec: v2 逐层身份构建失败（爬升/枚举异常）→ 返回空串改录坐标" +
                $"（autoId='{autoId}' name='{name}' type={type}）");
            return "";
        }
        return $"spec:v3|route=structure|proc={Esc(v2.Value.proc)}|pid={v2.Value.pid}|title={Esc(v2.Value.title)}" +
               $"|path={v2.Value.path}|sig={v2.Value.sig}" +
               $"|autoId={Esc(autoId) ?? ""}|name={Esc(name) ?? ""}|type={type}" +
               $"|class={Esc(cls) ?? ""}|rect={rectStr}";
        // ★ rid 不写入 spec（2026-12-22 拍板）：任务持久化 + 被测软件重启是常态，rid 落盘即死数据；
        //   定位唯一方案 = path+sig。rid 仅剩捕获瞬间内存态用途（烧杯补建）
    }

    /// <summary>v2 增强段：窗口身份 + 逐层 path/sig。失败返回 null（调用方返回空串改录坐标）。
    /// 爬升上限 24 层；窗口层自身是 path[0]=0，其余每层为该元素在父层子元素中的序号（0 基，与回放下行一致）。</summary>
    private static (string proc, uint pid, string title, string path, string sig)? TryBuildSpecV2Parts(IUIAutomationElement elem)
    {
        try
        {
            var walker = UiaGateway.CreateUia().ControlViewWalker; // 20261222 阶段B：原生 interop walker（与回放 FindRawByPathSig 同款）
            var els = new List<IUIAutomationElement>();
            IntPtr hwnd = IntPtr.Zero;
            IUIAutomationElement? winEl = null;
            // 岛内容器自带子 hwnd（如任务栏 XAML 岛 InputSite 66150）——20261222 实证：回放按 pid
            // 枚举的是**顶层窗**（BuildPathSigByPid/ResolveElement 的 EnumWindows 口径），锚在子 hwnd
            // 上的 path 相对层全盘错位（录 0/0/12，回放从顶层窗下行第 2 层就序号失效）。只认 GA_ROOT。
            IntPtr anyHwnd = IntPtr.Zero; IUIAutomationElement? anyEl = null; int anyIdx = -1;
            var cur = elem;
            for (int i = 0; i < 24; i++)
            {
                els.Add(cur);
                try
                {
                    var h = cur.CurrentNativeWindowHandle;
                    if (h != IntPtr.Zero)
                    {
                        anyHwnd = h; anyEl = cur; anyIdx = i;
                        if (GetAncestor(h, GA_ROOT) == h) { hwnd = h; winEl = cur; break; }
                    }
                }
                catch { /* 元素销毁中，继续向父级找 */ }
                var parent = walker.GetParentElement(cur);
                if (parent is null) break;
                cur = parent;
            }
            if (winEl is null && anyEl is not null)
            {
                // 兜底：24 层内没爬到顶层窗（罕见）→ 退回路上最后见到的 hwnd 锚（老行为）
                hwnd = anyHwnd; winEl = anyEl;
                els.RemoveRange(0, anyIdx); // 保持不变式：els[0] 必须==winEl（Reverse 后的窗口根）
            }
            if (hwnd == IntPtr.Zero || winEl is null) return null;

            els.Reverse(); // els[0]=窗口根 … els[^1]=目标

            GetWindowThreadProcessId(hwnd, out var pid);
            var proc = "";
            try { proc = Process.GetProcessById((int)pid).ProcessName ?? ""; } catch { /* 进程已退出 */ }
            var title = "";
            try { title = winEl.CurrentName ?? ""; } catch { }

            // path：每层在父层子元素中的序号（按 RuntimeId 认亲，不受 Name 变化影响）
            var path = new int[els.Count];
            path[0] = 0;
            for (var i = 1; i < els.Count; i++)
            {
                var childRid = string.Join(".", els[i].GetRuntimeId() ?? Array.Empty<int>());
                var idx = 0;
                var child = walker.GetFirstChildElement(els[i - 1]);
                var found = -1;
                while (child is not null)
                {
                    if (string.Join(".", child.GetRuntimeId() ?? Array.Empty<int>()) == childRid) { found = idx; break; }
                    idx++;
                    child = walker.GetNextSiblingElement(child);
                }
                if (found < 0) return null; // 爬升中途树变了：降级 v1，不冒险录错 path
                path[i] = found;
            }

            var layers = new List<LayerIdentity>(els.Count);
            foreach (var el in els)
            {
                string t = "", a = "", n = "";
                try { t = TreeSampler.ControlTypeName(el.CurrentControlType); } catch { }
                try { a = el.CurrentAutomationId ?? ""; } catch { }
                try { n = el.CurrentName ?? ""; } catch { }
                layers.Add(new LayerIdentity(t, a, n));
            }

            return (proc, pid, title,
                string.Join("/", path),
                PathIdentity.EncodeSig(layers));
        }
        catch { return null; }
    }

    /// <summary>★ 捕获补建已收拢到 Core（2026-12-21 拍板：定位唯一方案=path+sig）：
    /// 原 TryBuildCaptureV2Parts/FindByRuntimeIdInSubtree（WPF walker 按 (0,0) 坐标取窗+rid 深搜）
    /// 已删除——MouseCaptureResult 的 X/Y 恒为 0（SelectAction 不暴露光标），WindowFromPoint(0,0)
    /// 必然命中错误窗口，补建对所有目标必败且静默降级 rid-only（"监控 value=" 空值根因之一）。
    /// 现由 MainWindow.BuildSpecFromCapture 调 Core SpecResolver.BuildPathSigByPid（按 pid 枚举
    /// 顶层窗+raw walker 补建），失败 fail-closed 不插步骤，绝不产出 rid-only spec。</summary>
    private static string? Esc(string? s) => string.IsNullOrEmpty(s) ? "" : Uri.EscapeDataString(s);

    /// <summary>取元素所属顶层窗口句柄：沿控件视图向上，返回第一个非零 NativeWindowHandle。
    /// ★ 控件视图里最近的窗口句柄祖先就是所属窗口（弹窗内按钮→QDialog 句柄；主窗口按钮→主窗口句柄），
    ///   与钩子快照的 WindowFromPoint 同源可比。
    /// ★ 不能"爬到 parent 为 null 才停"——那样会爬过顶层窗口到达桌面根：日志实锤根元素返回伪句柄 65548
    ///   （恒定非零），与真实窗口句柄永不相等，导致所有正常点击被误判"窗口已销毁"全变 coord 定位。</summary>
    private static IntPtr TopLevelHwndOf(IUIAutomationElement e)
    {
        try
        {
            var walker = UiaGateway.CreateUia().ControlViewWalker; // 20261222 阶段B：原生 interop walker
            var cur = e;
            for (int i = 0; i < 16; i++)
            {
                try
                {
                    var h = cur.CurrentNativeWindowHandle;
                    if (h != IntPtr.Zero) return h;
                }
                catch { /* 元素销毁中，继续向父级找 */ }
                var parent = walker.GetParentElement(cur);
                if (parent is null) break;
                cur = parent;
            }
            return IntPtr.Zero;
        }
        catch { return IntPtr.Zero; }
    }

    /// <summary>语义化失败探针：同元素（pid+name）只打一次其支持的 Pattern 列表（诊断 tk/Qt 控件能力用）。</summary>
    private void LogPatternProbe(IUIAutomationElement elem, string elemName, string ctrlType, string procName, string tag)
    {
        try
        {
            var key = $"{procName}|{elemName}";
            if (_patternProbeLogged.ContainsKey(key)) return;
            _patternProbeLogged[key] = 1;
            var (_, names) = SupportedPatterns(elem);
            var patterns = names.Count > 0 ? string.Join(",", names) : "(none)";
            AppLog.Write("RECORD", $"[semantic-probe] {tag}: elem='{TruncLog(elemName, 40)}' type={ctrlType} proc={procName} supported=[{patterns}] → 坐标回退");
        }
        catch { /* 探针失败无碍 */ }
    }

    // ==== 键盘防抖终值（文本键 → pending → 停顿/回车/鼠标动作时读终值一条 SetValue） ====

    /// <summary>文本键进入防抖 pending：重置 800ms 定时器，停顿到期 flush 读终值。
    /// elem 为 null（焦点解析失败）也 pending——flush 时重试解析链（此时目标可能已可读）。</summary>
    private void QueuePendingKey(IUIAutomationElement? elem, string elemName, string procName, string ctrlType)
    {
        _pendingKeyElem = elem;
        _pendingKeyName = elemName; _pendingKeyProc = procName; _pendingKeyType = ctrlType;
        _pendingKeyAt = DateTime.Now;
        _keyDebounce ??= new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(800) };
        _keyDebounce.Tick -= OnKeyDebounceTick;   // 幂等订阅（防重入叠加）
        _keyDebounce.Tick += OnKeyDebounceTick;
        _keyDebounce.Stop();
        _keyDebounce.Start();
        TxtStatus.Text = $"● 键入中（{elemName}）…停顿后记录终值" + (_insertAnchor is not null ? "（插入模式）" : "");
        AppLog.Write("RECORD", $"KeyQueue: elem={elemName} type={ctrlType} pending（800ms 停顿/回车/鼠标动作时读终值）");
    }

    private void OnKeyDebounceTick(object? sender, EventArgs e) => FlushPendingKeys(reason: "debounce");

    /// <summary>落盘防抖中的键入终值：此刻所有已敲字符均已被目标进程处理，读到的是最终值。
    /// 值类 Pattern 优先 Value（文本）再 RangeValue（数字框/滑块），生成 SetValue(merge=true)——
    /// 与拖动误捕的同元素旧值记录经 MergeKey 原位替换（拖选文本误捕的 SetValue(65) 被键入终值覆盖）。
    /// 触发时机：800ms 停顿 / 回车 / 非文本键（Tab 切焦点）/ 任何鼠标动作 / 停止录制。</summary>
    private void FlushPendingKeys(string reason)
    {
        var elem = _pendingKeyElem;
        var name = _pendingKeyName; var proc = _pendingKeyProc; var type = _pendingKeyType;
        if (elem is null && name == "") return; // 无 pending
        _keyDebounce?.Stop();
        _pendingKeyElem = null; _pendingKeyName = ""; _pendingKeyProc = ""; _pendingKeyType = "";
        if (!_isRecording) return;

        // pending 时元素解析失败（FocusedElement=null 且当时无缓存）→ 此刻重试解析链
        if (elem is null)
        {
            elem = TryResolveKeyTarget();
            if (elem is not null)
            {
                try
                {
                    name = elem.CurrentName ?? "";
                    type = TreeSampler.ControlTypeName(elem.CurrentControlType);
                    proc = Process.GetProcessById(elem.CurrentProcessId).ProcessName;
                }
                catch { }
            }
        }
        if (elem is null)
        {
            AppLog.Write("RECORD", $"KeyFlush[{reason}]: element resolve still null → 键入值放弃（无值语义载体）");
            return;
        }

        try
        {
            // 值类终值：Value 优先（文本框），RangeValue 次之（QDoubleSpinBox/QSlider 等数字控件）
            var vp = GetPattern<IUIAutomationValuePattern>(elem, PatternIds.Value);
            if (vp is not null && vp.CurrentIsReadOnly == 0)
            {
                var value = vp.CurrentValue;
                if (value is not null)
                {
                    var rec = BuildSemantic(elem, "ValuePattern", "SetValue", new object?[] { value },
                        result: $"{proc} {ShortType(type)} → \"{value}\"", name, _pendingKeyAt);
                    // ★ 空 spec（逐层身份构建失败）→ 回放无从定位，键入值不落盘（显式记账，不静默丢）
                    if (string.IsNullOrEmpty(rec.ElementPath))
                    {
                        AppLog.Write("RECORD", $"KeyFlush[{reason}]: spec 构建失败（空串）→ SetValue(\"{value}\") 不落盘 elem={name} type={type}");
                        return;
                    }
                    AppendRecord(rec, replacePrevious: true, source: $"input-semantic key-flush({reason})");
                    AppLog.Write("RECORD", $"KeyFlush[{reason}]→semantic: ValuePattern.SetValue(\"{value}\") elem={name} type={type}");
                    return;
                }
            }
            var rp = GetPattern<IUIAutomationRangeValuePattern>(elem, PatternIds.RangeValue);
            if (rp is not null && rp.CurrentIsReadOnly == 0)
            {
                var value = rp.CurrentValue;
                var rec = BuildSemantic(elem, "RangeValuePattern", "SetValue", new object?[] { value },
                    result: $"{proc} {ShortType(type)} → {value}", name, _pendingKeyAt);
                if (string.IsNullOrEmpty(rec.ElementPath))
                {
                    AppLog.Write("RECORD", $"KeyFlush[{reason}]: spec 构建失败（空串）→ RangeValue SetValue({value}) 不落盘 elem={name} type={type}");
                    return;
                }
                AppendRecord(rec, replacePrevious: true, source: $"input-semantic key-flush({reason})");
                AppLog.Write("RECORD", $"KeyFlush[{reason}]→semantic: RangeValuePattern.SetValue({value}) elem={name} type={type}");
                return;
            }
            // 无值类 Pattern（纯文本展示区等）：键入无语义载体 → 探针日志注明
            LogPatternProbe(elem, name, type, proc, "key-no-value");
        }
        catch (Exception ex)
        {
            // 元素已销毁（弹窗被关）：键入值随窗口消失，无从落盘
            AppLog.Write("RECORD", $"KeyFlush[{reason}]: element gone ({ex.GetType().Name}: {ex.Message}) → 键入值放弃");
        }
    }

    /// <summary>KeyDown 焦点元素解析链：FocusedElement → 最近鼠标命中元素(15s) → 鼠标位置 FromPoint。
    /// ★ Qt/tkinter 等自绘窗口 FocusedElement 实测返回 null（不抛异常）——正是键盘输入整体丢失的根因：
    ///   历史代码 elem=null 时静默 return，日志零痕迹。键入场景鼠标通常刚点过输入框/仍停在其上，回退命中率高。</summary>
    private IUIAutomationElement? TryResolveKeyTarget()
    {
        IUIAutomationElement? elem = null;
        try { elem = UiaGateway.FocusedElement(); } catch { /* 焦点窗口销毁等，走回退 */ }
        if (elem is not null) return elem;

        if (_recentClickElem is not null && (DateTime.Now - _recentClickTick).TotalSeconds < 15)
        {
            try { _ = _recentClickElem.CurrentProcessId; return _recentClickElem; }
            catch { _recentClickElem = null; } // 元素已销毁，继续回退
        }
        try
        {
            GetCursorPos(out var pt);
            var byCursor = UiaGateway.ElementFromPoint(pt.X, pt.Y);
            AppLog.Write("RECORD", "KeyDown: FocusedElement null → 回退 ElementFromPoint(鼠标位置)");
            return byCursor;
        }
        catch { return null; }
    }

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out WinPoint pt);
    [StructLayout(LayoutKind.Sequential)] private struct WinPoint { public int X, Y; }
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(WinPoint pt);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    private const uint GA_ROOT = 2;

    private static string TruncLog(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private void BtnClearRecord_Click(object sender, RoutedEventArgs e)
    {
        // 先停止输入钩子与自动监听
        StopInputHook();
        StopUiaListenerQuiet();
        _uiaSemanticMode = false;
        _patternProbeLogged.Clear();

        _script.Records.Clear();
        _steps.Clear();
        _undoStack.Clear(); // 清空：撤销栈随之作废
        _currentTask = null;
        _stepIndex = -1;
        _isRecording = false;
        _insertAnchor = null;
        _lastAppendedNode = null;
        TxtAutoHint.Visibility = Visibility.Collapsed;
        RefreshTree();
        RefreshTaskTitle(); // 清空后回到"⚠未保存"
        TxtStatus.Text = "已清空";
        BtnToggleRecord.Content = "● 开始录制";
        BtnToggleRecord.Foreground = System.Windows.Media.Brushes.Black;
        LogPanel.Clear(); // 清空步骤的同时清日志栏（logs\ 文件不动，完整留档）
        RefreshUI();
    }

    // ==== 模式切换（★录制中也可切换：手动=停自动通道只录 Actions 对话框；自动=重启事件/输入捕获） ====

    private void RbModeManual_Checked(object sender, RoutedEventArgs e)
    {
        _isAutoMode = false;
        TxtAutoHint.Visibility = Visibility.Collapsed;
        if (_isRecording)
        {
            StopInputHook();
            StopUiaListenerQuiet();
            _uiaSemanticMode = false;
            TxtStatus.Text = "● 已切换为手动模式录制…执行 Actions 将自动记录（自动捕获已停止）";
            AppLog.Write("RECORD", "Mode switched to MANUAL while recording (auto channels stopped)");
        }
    }

    private void RbModeAuto_Checked(object sender, RoutedEventArgs e)
    {
        _isAutoMode = true;
        TxtAutoHint.Visibility = Visibility.Visible;
        if (_isRecording)
        {
            TxtStatus.Text = "● 已切换为自动模式录制…（自动捕获通道重启中）";
            AppLog.Write("RECORD", "Mode switched to AUTO while recording (auto channels restarting)");
            StartAutoRecording();
        }
    }

    // ==== 回放控制（★树形步骤执行：循环/延时/定时/触发器由 RecordingTaskRunner 驱动） ====

    private void BtnPlayAll_Click(object sender, RoutedEventArgs e)
    {
        // 再点一次 = 停止回放（触发器/定时器等待中可中断）
        if (_playRunner is not null)
        {
            _playRunner.Stop();
            // 立即给反馈：按钮先显示"停止中"并临时禁用，避免连点又启动一轮
            BtnPlayAll.Content = "■ 停止中…";
            BtnPlayAll.IsEnabled = false;
            BtnStopTask.IsEnabled = false;
            TxtStatus.Text = "■ 正在停止回放…（当前动作执行完即停，后续步骤不再继续）";
            return;
        }
        if (_steps.Count == 0) return;

        var task = _currentTask != null
            ? new RecordingTask
            {
                Name = $"{_currentTask.Name}（面板回放）", Steps = _steps, Mode = _currentTask.Mode,
                Variables = _currentTask.Variables,
                FailureContinue = _currentTask.FailureContinue, // 20261230：失败模式随回放（漏带=面板回放永远按默认截止跑，实踩）
            }
            : new RecordingTask
            {
                Name = "面板回放", Steps = _steps, Mode = _uiaSemanticMode ? "uia" : "input",
                Variables = CloneVariables(_sessionVariables),
            };
        StartPlayback(task);
    }

    /// <summary>启动回放执行器（"全部回放"与右键"运行此步骤"共用；单步=只含选中节点的单根任务）。</summary>
    private void StartPlayback(RecordingTask task)
    {
        if (_playRunner is not null) return;
        // 高速循环确认（2026-12-25 用户需求）：间隔 <10ms 可能丢拍，且日志栏开启时 UI 线程日志洪泛
        // 会卡界面（判定+阈值单源在 TaskLoopChecks，两启动入口共用）
        if (Core.Tasks.TaskLoopChecks.FastestLoopIntervalMs(task) is { } fastMs
            && System.Windows.MessageBox.Show(Window.GetWindow(this),
                $"任务「{task.Name}」含间隔 {fastMs}ms（<{Core.Tasks.TaskLoopChecks.FastLoopThresholdMs}ms）的循环步骤：\n\n" +
                "· 高拍频下可能丢拍（取帧/定位成本贴极限）\n· 日志栏开启时界面可能卡顿（日志洪泛占 UI 线程）\n\n仍要启动吗？",
                "高速循环确认", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            TxtStatus.Text = "已取消启动（高速循环未确认）";
            return;
        }
        ClearRunMarks(); // 新一轮回放：先清掉上一轮的颜色标注
        BtnPlayAll.Content = "■ 停止回放";
        BtnPlayAll.IsEnabled = true;
        BtnStep.IsEnabled = false;
        BtnStopTask.IsEnabled = true; // 独立停止入口：不必找回"全部回放"按钮（它已变成"停止回放"）
        TxtStatus.Text = "▶ 回放中…";

        _playRunner = new RecordingTaskRunner(task, ResolveElement ?? (_ => null), new Core.Tasks.PlaybackUi
        {
            ScreenHighlight = (r, on) => Dispatcher.Invoke(() => ShowScreenHighlight?.Invoke(r, on)),
            // 通知发后即忘：BeginInvoke 不阻塞回放线程；弹窗必须等用户应答：Invoke 同步阻塞
            Notify = (t, x, sec, lv) => Dispatcher.BeginInvoke(() => ShowNotify?.Invoke(t, x, sec, lv)),
            Prompt = n => Dispatcher.Invoke(() => ShowPrompt?.Invoke(n) ?? Core.Tasks.PromptAnswer.Cancel()),
        }, locatedResolver: ResolveElementLocated); // 定位缓存 B 方案：读路径带 rid 徽章（快校验+梯度全校验）
        _playRunner.StateChanged += snap => Dispatcher.BeginInvoke(() =>
        {
            // ★ 颜色标注：当前步骤黄、已执行完绿、失败红（按 NodeId 找行，循环回绕也不会错）
            if (snap.State is RecTaskRunState.Running or RecTaskRunState.WaitingTrigger or RecTaskRunState.WaitingTimer)
            {
                if (snap.CurrentNodeId is Guid runId)
                {
                    SettleRunningMarks(exceptNodeId: runId); // 上一步到此已完成
                    if (_vmById.TryGetValue(runId, out var runVm))
                    {
                        MarkStep(runVm.Node, StepMark.Running);
                        runVm.RefreshDetail(); // 上一步写回的结果/错误立即刷新到该行的详情列
                    }
                }
            }

            var stateText = snap.State switch
            {
                RecTaskRunState.WaitingTrigger => "⏳ 等待触发条件",
                RecTaskRunState.WaitingTimer => "⏰ 等待定时时刻",
                _ => "▶",
            };
            TxtStatus.Text = $"{stateText} 回放中 ({snap.CurrentIndex + 1}/{snap.TotalSteps})：{snap.CurrentStep}" +
                (snap.LoopRound > 0 ? $" [第 {snap.LoopRound} 轮]" : "");
            if (snap.State is RecTaskRunState.Completed or RecTaskRunState.Failed or RecTaskRunState.Cancelled)
            {
                switch (snap.State)
                {
                    case RecTaskRunState.Completed:
                        foreach (var vm in _vmById.Values)
                            if (vm.Node.IsEnabled) MarkStep(vm.Node, StepMark.Done);
                        DyeMarksByRunResult(); // 带 ⚠ 警告的行改橙（如采样完成但 0 点）
                        break;
                    case RecTaskRunState.Failed:
                        SettleRunningMarks(exceptNodeId: snap.CurrentNodeId);
                        if (snap.CurrentNodeId is Guid failId && _vmById.TryGetValue(failId, out var failVm))
                            MarkStep(failVm.Node, StepMark.Failed);
                        // ★ 按 RunResult 复染：并行组/循环容器行在执行流里被落定成绿色，但它们自己的
                        //   结果写着"失败: …"——终态以结果为准改红（否则"失败行显示绿色"）
                        DyeMarksByRunResult();
                        break;
                    default: // Cancelled：被打断的那步不标完成，也不标失败（保持原色）
                        SettleRunningMarks(exceptNodeId: snap.CurrentNodeId);
                        if (snap.CurrentNodeId is Guid stopId && _vmById.TryGetValue(stopId, out var stopVm) && stopVm.IsRunning)
                            MarkStep(stopVm.Node, StepMark.None);
                        break;
                }

                TxtStatus.Text = snap.State switch
                {
                    RecTaskRunState.Completed => $"✓ 回放完成（{snap.TotalSteps} 步）",
                    RecTaskRunState.Cancelled => "■ 回放已停止",
                    _ => $"✗ 回放失败：{snap.LastError}",
                };
                _playRunner?.Dispose();
                _playRunner = null;
                RefreshTree();  // 回写结果显示 + 重放颜色标记
                RefreshUI();    // 按钮文案/可用状态复位
            }
        });
        _playRunner.Start();
    }

    /// <summary>独立停止入口：停止正在运行的回放任务（与"全部回放"再点一次同语义，热键触发的
    /// 任务在面板上没有对应按钮态，靠它停）。</summary>
    private void BtnStopTask_Click(object sender, RoutedEventArgs e)
    {
        if (_playRunner is null)
        {
            TxtStatus.Text = "没有正在运行的回放任务";
            return;
        }
        _playRunner.Stop();
        BtnPlayAll.Content = "■ 停止中…";
        BtnPlayAll.IsEnabled = false;
        BtnStopTask.IsEnabled = false;
        TxtStatus.Text = "■ 正在停止任务…（当前动作执行完即停，后续步骤不再继续）";
    }

    private async void BtnStep_Click(object sender, RoutedEventArgs e)
    {
        if (_steps.Count == 0 || ResolveElement is null) return;
        if (_playRunner is not null) { TxtStatus.Text = "回放进行中，先停止再单步"; return; }

        _stepIndex++;
        if (_stepIndex >= _steps.Count)
        {
            _stepIndex = -1;
            TxtStatus.Text = "单步回放已到达末尾，重新开始";
            return;
        }

        var node = _steps[_stepIndex];
        if (node.Kind != StepKinds.Action)
        {
            TxtStatus.Text = $"→ [{_stepIndex + 1}] {node.DisplayText}：控制节点请在'全部回放'中执行";
            return;
        }
        var record = node.Action!;

        // ★ 每次单步都先清空全部颜色（与"全部回放"同规则），只把当前这一步标成"执行中"
        ClearRunMarks();
        TxtStatus.Text = $"→ 单步 [{_stepIndex + 1}/{_steps.Count}] {record.MethodName}()...";
        MarkStep(node, StepMark.Running);
        // ★ 关键：单步是在 UI 线程同步执行，不先让出一帧的话黄色根本来不及画出来
        //   （执行完立刻变成绿/红，看起来就是"当前步骤不是黄色"）
        await Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.Render);
        RevealNode(node);

        try
        {
            using var replayer = new ActionReplayer();
            // 不需要元素重定位的记录：Input 记录（直接 SendInput）、pixels 物理点击（回放按窗口标题
            // 锚定，不经 UIA）、coord:v1 旧格式（回放端显式过期失败）、UIA 事件记录（不可回放仅提示）
            // ——传 spec 会误走"窗口根兜底"解析（误导日志）
            var isInput = record.PatternName is InputSimulator.MousePattern or InputSimulator.KeyboardPattern
                || record.PatternName == PixelRoute.ClickPattern
                || (record.ElementPath?.StartsWith("coord:v1|", StringComparison.Ordinal) ?? false)
                || record.PatternName.StartsWith("UIA_Event_", StringComparison.OrdinalIgnoreCase);
            var targetElem = isInput ? null
                : ResolveElement(record.ElementPath ?? "")
                  ?? throw new Exception($"元素路径 [{record.ElementPath}] 未找到");
            var (ok, result) = replayer.ExecuteOne(record, targetElem);

            node.Action = record with { Success = ok, Result = result };
            MarkStep(node, ok ? StepMark.Done : StepMark.Failed);
            RefreshTree();
            TxtStatus.Text = ok
                ? $"→ [{_stepIndex + 1}] {record.MethodName}() ✓"
                : $"→ [{_stepIndex + 1}] {record.MethodName}() ✗ {result}";
        }
        catch (Exception ex)
        {
            MarkStep(node, StepMark.Failed);
            RefreshTree();
            TxtStatus.Text = $"→ [{_stepIndex + 1}] 错误: {ex.Message}";
        }
    }

    /// <summary>把某步骤行滚到可视区（不选中——选中态的容器高亮会盖掉进度颜色）。</summary>
    private void RevealNode(StepNode node)
    {
        try
        {
            if (!_vmById.TryGetValue(node.Id, out var vm)) return;
            TvSteps.UpdateLayout();
            var item = FindItemContainer(TvSteps, vm);
            item?.BringIntoView();
        }
        catch { /* 容器未生成（虚拟化）时忽略 */ }
    }

    private static TreeViewItem? FindItemContainer(ItemsControl parent, object dataContext)
    {
        foreach (var o in parent.Items)
        {
            if (parent.ItemContainerGenerator.ContainerFromItem(o) is not TreeViewItem item) continue;
            if (ReferenceEquals(item.DataContext, dataContext)) return item;
            var nested = FindItemContainer(item, dataContext);
            if (nested is not null) return nested;
        }
        return null;
    }

    // ==== 录制任务（JSON 存于程序目录 RecordingTasks\） ====

    /// <summary>标题行任务名 + 右上角保存状态（20261230 用户拍板：状态放右上角独立显示，不挂名字后）。
    /// 名字：已打开任务显名称（蓝色），未打开显"⚠未保存"（橙色）；右上角：与落盘内容一致="已保存"（绿），
    /// 未打开或有改动="未保存"（橙）。全名放 ToolTip（超 360px 省略时悬停可见）。</summary>
    private void RefreshTaskTitle()
    {
        if (_currentTask is null)
        {
            TxtTaskName.Text = "任务：⚠未保存";
            TxtTaskName.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0xD9, 0x77, 0x06)); // 橙：提醒还未落盘
            TxtTaskName.ToolTip = "当前尚未保存为任务（点击可命名并保存）";
            SetSaveState(false);
        }
        else
        {
            TxtTaskName.Text = $"任务：{_currentTask.Name}";
            TxtTaskName.Foreground = new System.Windows.Media.SolidColorBrush(
                System.Windows.Media.Color.FromRgb(0x25, 0x63, 0xEB)); // 蓝：已落盘任务
            TxtTaskName.ToolTip = $"{_currentTask.Name}（点击可改名）";
            // 基线缺失（尚未走过 MarkSaved 的异常态）按已保存处理：宁可漏标也不误标
            var dirty = _savedJson.Length > 0
                && _savedJson != RecordingTask.SnapshotForDirtyCheck(_currentTask.Name, _currentTask.Variables, _steps);
            SetSaveState(!dirty);
        }
    }

    /// <summary>右上角保存状态（绿=已保存与落盘一致 / 橙=未保存）。</summary>
    private void SetSaveState(bool saved)
    {
        TxtSaveState.Text = saved ? "已保存" : "未保存";
        TxtSaveState.Foreground = new System.Windows.Media.SolidColorBrush(saved
            ? System.Windows.Media.Color.FromRgb(0x16, 0xA3, 0x4A)   // 绿：与落盘一致
            : System.Windows.Media.Color.FromRgb(0xD9, 0x77, 0x06)); // 橙：有未落盘的改动
        TxtSaveState.ToolTip = saved ? "当前内容与落盘版本一致" : "有未保存的修改——点「保存任务」落盘";
    }

    /// <summary>落盘成功后记录内容快照并刷新标题（"（未保存）"标记归零）。</summary>
    private void MarkSaved()
    {
        _savedJson = _currentTask is null
            ? ""
            : RecordingTask.SnapshotForDirtyCheck(_currentTask.Name, _currentTask.Variables, _steps);
        RefreshTaskTitle();
    }

    /// <summary>当前任务的脱离副本（任务管理列表同步用）：Steps 取编辑中的 _steps 快照，
    /// 不共享任何可变对象——面板后续编辑/改名不会泄漏进列表条目。</summary>
    private RecordingTask BuildTaskSnapshot() => _currentTask is null
        ? throw new InvalidOperationException("无打开任务可快照")
        : new RecordingTask
        {
            Id = _currentTask.Id,
            Name = _currentTask.Name,
            CreatedAt = _currentTask.CreatedAt,
            UpdatedAt = _currentTask.UpdatedAt,
            Mode = _currentTask.Mode,
            FailureContinue = _currentTask.FailureContinue, // 20261230：失败模式随列表同步（启动回放走列表条目实例）
            Variables = CloneVariables(_currentTask.Variables),
            Steps = CloneSteps(_steps),
        };

    /// <summary>落盘成功后的共同收尾：快照基线归零 + 通知任务管理列表同步（需求①）。</summary>
    private void FinishSave(string file)
    {
        MarkSaved();
        RefreshUI();
        TaskSaved?.Invoke(BuildTaskSnapshot(), file);
    }

    /// <summary>点击标题行任务名：未保存 → 走"保存为新任务"（命名即落盘）；已保存 → 弹窗改名。
    /// 改名 = 写入新文件名 + 删除旧文件（同名目标已存在时拒绝，fail-closed 不覆盖别人的任务）。</summary>
    private void TxtTaskName_Click(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (_steps.Count == 0) { TxtStatus.Text = "没有可命名的步骤——先录制或打开任务"; return; }
        if (_currentTask is null)
        {
            BtnCreateTask_Click(sender, e); // 命名即保存为新任务
            return;
        }

        var newName = PromptDialog.Show("修改任务名称", "新任务名称：", _currentTask.Name)?.Trim();
        if (string.IsNullOrWhiteSpace(newName) || newName == _currentTask.Name) return;

        var oldFile = System.IO.Path.Combine(TaskDir, SafeFileName(_currentTask.Name) + ".json");
        var newFile = System.IO.Path.Combine(TaskDir, SafeFileName(newName) + ".json");
        if (string.Equals(oldFile, newFile, StringComparison.OrdinalIgnoreCase)) return;
        if (System.IO.File.Exists(newFile))
        { TxtStatus.Text = $"✗ 改名失败：同名任务已存在 {newFile}"; return; }

        try
        {
            _currentTask.Name = newName;
            _currentTask.Steps = CloneSteps(_steps); // 改名即保存：写入编辑中的步骤树（旧版写 Steps 原列表，改结构后改名会落旧步骤）
            System.IO.File.WriteAllText(newFile, _currentTask.ToJson());
            if (System.IO.File.Exists(oldFile))
                System.IO.File.Delete(oldFile); // 改名语义：旧文件随改名移除，不留幽灵条目
            FinishSave(newFile);
            TxtStatus.Text = $"✓ 已改名 '{newName}' → {newFile}";
            AppLog.Write("RECORD", $"RecordingTask renamed '{newName}' ({oldFile} → {newFile})");
        }
        catch (Exception ex) { TxtStatus.Text = $"✗ 改名失败: {ex.Message}"; }
    }

    private static string TaskDir
    {
        get
        {
            var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "RecordingTasks");
            System.IO.Directory.CreateDirectory(dir);
            return dir;
        }
    }

    private static string SafeFileName(string name)
    {
        foreach (var c in System.IO.Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
        return name.Trim();
    }

    /// <summary>任务变量深拷贝（会话缓冲 → 新任务；避免两处列表共享同一对象）。</summary>
    private static List<TaskVariable> CloneVariables(List<TaskVariable> src) =>
        src.Select(v => new TaskVariable
        {
            Name = v.Name, DefaultValue = v.DefaultValue, Note = v.Note, Type = v.Type, TimeFormat = v.TimeFormat,
        }).ToList();

    /// <summary>保存为新任务：输入名称 → 步骤树快照存 JSON。</summary>
    private void BtnCreateTask_Click(object sender, RoutedEventArgs e)
    {
        if (_steps.Count == 0) return;
        var name = PromptDialog.Show("创建录制任务", "任务名称：", _currentTask?.Name ?? $"录制任务_{DateTime.Now:yyyyMMdd_HHmmss}");
        if (string.IsNullOrWhiteSpace(name)) return;

        var task = new RecordingTask
        {
            Name = name.Trim(),
            Mode = _uiaSemanticMode ? "uia" : "input",
            Steps = CloneSteps(_steps),
            Variables = CloneVariables(CurrentVariables()),
        };
        try
        {
            var file = System.IO.Path.Combine(TaskDir, SafeFileName(task.Name) + ".json");
            System.IO.File.WriteAllText(file, task.ToJson());
            _currentTask = task;
            RefreshUI();
            RefreshTree();
            FinishSave(file);
            TxtStatus.Text = $"✓ 已创建录制任务 '{task.Name}' → {file}";
            AppLog.Write("RECORD", $"RecordingTask created: '{task.Name}' ({_steps.Count} steps) → {file}");
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"✗ 创建任务失败: {ex.Message}";
        }
    }

    /// <summary>打开任务：载入 JSON → 继续编辑（右键插控制节点/上移下移/删除）。</summary>
    private void BtnOpenTask_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Filter = "录制任务 JSON|*.json",
            InitialDirectory = TaskDir,
        };
        if (dlg.ShowDialog() != true) return;
        OpenTaskFile(dlg.FileName);
    }

    /// <summary>按路径打开任务文件载入面板（菜单对话框与任务管理页双击任务行共用入口）。
    /// 载入成功返回 true——调用方据此决定是否切到本面板（fail-closed：不把用户丢进空面板）。</summary>
    internal bool OpenTaskFile(string path)
    {
        try
        {
            if (!System.IO.File.Exists(path))
            { TxtStatus.Text = $"打开失败：任务文件不存在 {path}"; return false; }
            var json = System.IO.File.ReadAllText(path);
            var task = RecordingTask.FromJson(json);
            if (task is null || task.Steps.Count == 0)
            { TxtStatus.Text = "打开失败：无效的录制任务文件"; return false; }

            _currentTask = task;
            _steps.Clear();
            _undoStack.Clear(); // 换任务：撤销栈作废（旧快照回不到另一份任务里）
            _steps.AddRange(task.Steps);
            ConditionChain.Normalize(_steps); // 旧任务平铺条件链 → 嵌套条件结构（一个结构=一个容器 + 分支行子级）
            _stepIndex = -1;
            RefreshTree();
            MarkSaved(); // 打开即基线：此刻内容视为已落盘（需求②"未保存"标记的比对基准）
            RefreshUI();
            TxtStatus.Text = $"已打开任务 '{task.Name}'（{task.Steps.Count} 个顶层步骤）— 可右键编辑，保存写回 RecordingTasks\\{SafeFileName(task.Name)}.json";
            AppLog.Write("RECORD", $"RecordingTask opened: '{task.Name}' ({task.Steps.Count} top steps) ← {path}");
            return true;
        }
        catch (Exception ex) { TxtStatus.Text = $"打开任务失败: {ex.Message}"; return false; }
    }

    /// <summary>保存当前任务的修改（未打开任务时等同另存）。</summary>
    private void BtnSaveTask_Click(object sender, RoutedEventArgs e)
    {
        if (_steps.Count == 0) return;
        RecordingTask task;
        string file;
        if (_currentTask is not null)
        {
            task = _currentTask;
            task.Steps = CloneSteps(_steps);
            task.UpdatedAt = DateTime.Now;
            file = System.IO.Path.Combine(TaskDir, SafeFileName(task.Name) + ".json");
        }
        else
        {
            BtnCreateTask_Click(sender, e);
            return;
        }
        try
        {
            System.IO.File.WriteAllText(file, task.ToJson());
            RefreshTree();
            FinishSave(file);
            TxtStatus.Text = $"✓ 任务 '{task.Name}' 已保存 → {file}";
        }
        catch (Exception ex) { TxtStatus.Text = $"✗ 保存失败: {ex.Message}"; }
    }

    // ==== 导入/导出（旧平铺格式兼容） ====
    // 导出JSON/导入JSON按钮已移除（2026-12-19）：任务保存/打开已覆盖其场景，避免双入口歧义。
    // FlattenActions（旧平铺导出的展平器）随之删除；_script 仍在录制路径同步维护，留作旧格式计数兼容。

    // ==== 内部辅助 ====

    /// <summary>深拷贝步骤树（保存任务时快照，回放不污染编辑中的树）。
    /// 字段清单收口在 StepNode.Clone（Core）——此处手抄字段清单曾漏掉 20+ 字段，保存即丢配置。</summary>
    private static List<StepNode> CloneSteps(IEnumerable<StepNode> nodes) =>
        nodes.Select(n => n.Clone()).ToList();

    // ==== 步骤编辑撤销（20261230 用户指令：Ctrl+Z 撤回 / Ctrl+S 保存）====

    /// <summary>入栈一份操作前快照（深拷贝；超上限砍最旧）。约定：只在变更真正落账的调用点入栈——
    /// 弹窗类操作先留快照、确认后才入栈（取消不入栈，栈里不留"什么都没变"的废帧）。</summary>
    private void PushUndo(List<StepNode>? snapshot = null)
    {
        _undoStack.Add(snapshot ?? CloneSteps(_steps));
        if (_undoStack.Count > UndoCap) _undoStack.RemoveAt(0);
    }

    /// <summary>Ctrl+Z：弹栈恢复步骤树（运行记账 RunResult 是会话态不随之回滚——撤销只回滚编辑）。</summary>
    private void UndoLast()
    {
        if (_undoStack.Count == 0) { TxtStatus.Text = "没有可撤回的操作"; return; }
        var snap = _undoStack[^1];
        _undoStack.RemoveAt(_undoStack.Count - 1);
        _steps.Clear();
        _steps.AddRange(snap);
        _selectedVm = null;
        _anchorVm = null;
        RefreshTree();
        RefreshUI();
        TxtStatus.Text = $"↩ 已撤回上一步操作（还可撤 {_undoStack.Count} 次；保存后生效到任务文件）";
    }

    /// <summary>面板级快捷键（PreviewKeyDown 先于子控件）：Ctrl+S=保存任务；Ctrl+Z=撤回步骤编辑。
    /// 焦点在文本框内 Ctrl+Z 让给文本撤销（不抢系统行为）；Ctrl+S 恒拦（文本框里也没有"保存文本"语义）。</summary>
    private void Panel_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key == System.Windows.Input.Key.S && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control)
        {
            e.Handled = true;
            if (_steps.Count == 0) { TxtStatus.Text = "没有步骤可保存（先录制或插入步骤）"; return; }
            BtnSaveTask_Click(sender, e);
            return;
        }
        if (e.Key == System.Windows.Input.Key.Z && System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.Control
            && System.Windows.Input.Keyboard.FocusedElement is not System.Windows.Controls.Primitives.TextBoxBase)
        {
            e.Handled = true;
            UndoLast();
        }
    }

    private double GetSpeedMultiplier() => CboSpeed.SelectedIndex switch
    {
        0 => 0.1,
        1 => 0.5,
        2 => 1.0,
        3 => 2.0,
        4 => 5.0,
        _ => 1.0
    };

    private void RefreshUI()
    {
        var hasRecords = _steps.Count > 0;
        BtnClearRecord.IsEnabled = hasRecords;
        BtnPlayAll.IsEnabled = hasRecords && !_isRecording;
        BtnPlayAll.Content = _playRunner is not null ? "■ 停止回放" : "▶ 全部回放";
        BtnStep.IsEnabled = hasRecords && !_isRecording && _playRunner is null;
        BtnStopTask.IsEnabled = _playRunner is not null; // 终态复位靠这里（运行中=可用）
        BtnStopTask.Content = "⏹ 停止任务";
        BtnSaveTask.IsEnabled = hasRecords; // 未打开任务时点击=保存为新任务（面板唯一保存入口，见 BtnSaveTask_Click）
        // ★ 录制中允许切换模式（RbMode 事件处理热切换），不再禁用 RadioButton
    }

    // ==== 实时日志栏（"查看日志"开合；AppLog.EntryWritten 内存投递，跨线程经 Dispatcher 落 UI） ====

    /// <summary>日志栏缓冲上限：超过先砍前半，避免长任务把 TextBox 撑爆（完整内容在 logs\ 文件里）。</summary>
    private const int RunLogMaxChars = 64 * 1024;

    /// <summary>日志栏默认高度；收起前记住分割条拖出的高度，再开时恢复（尊重用户调好的尺寸）。</summary>
    private double _logRowHeight = 180;

    private void BtnToggleLog_Click(object sender, RoutedEventArgs e)
    {
        if (LogPanel.Visibility == Visibility.Visible)
        {
            // 拖动分割条改的是 LogRow 的绝对高度：收起前存下，行高压 0（否则分割条消失行还占着）
            if (LogRow.Height.IsAbsolute && LogRow.Height.Value > 0) _logRowHeight = LogRow.Height.Value;
            LogRow.Height = new GridLength(0);
            LogSplitter.Visibility = Visibility.Collapsed;
            LogPanel.Visibility = Visibility.Collapsed;
            BtnToggleLog.Content = "查看日志";
            AppLog.EntryWritten -= OnRunLogEntry;
            _logFlushTimer.Stop();
            return;
        }
        LogRow.Height = new GridLength(_logRowHeight);
        LogSplitter.Visibility = Visibility.Visible;
        LogPanel.Visibility = Visibility.Visible;
        BtnToggleLog.Content = "隐藏日志";
        AppLog.EntryWritten += OnRunLogEntry;
        _logFlushTimer.Start();
        OnRunLogEntry($"—— 日志栏已打开（{DateTime.Now:HH:mm:ss}）——{Environment.NewLine}");
    }

    private void OnRunLogEntry(string line)
    {
        // AppLog.Write 在回放 STA 线程等任意线程触发：只进缓冲零调度（UI 线程由 FlushLogBatch 定时批量消费，
        // 20261225 归因：这里逐行 BeginInvoke 会把 UI 线程打满，步骤运行标注饿死=「卡住」）
        _logBuffer.Push(line);
    }

    /// <summary>右键"清空日志"：只清 UI 缓冲，logs\ 文件不动（完整留档）。</summary>
    private void BtnClearLogPanel_Click(object sender, RoutedEventArgs e) => LogPanel.Clear();

    /// <summary>右键"打开日志文件"（项9）：资源管理器定位并选中本次运行的日志文件。</summary>
    private void MenuOpenLogFile_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start("explorer.exe", $"/select, \"{AppLog.LogFilePath}\"");
            TxtStatus.Text = $"已在资源管理器定位日志：{AppLog.LogFilePath}";
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"打开日志失败：{ex.Message}（日志文件：{AppLog.LogFilePath}）";
        }
    }

    private void RecPanel_Unloaded(object sender, RoutedEventArgs e)
    {
        AppLog.EntryWritten -= OnRunLogEntry; // 面板卸载必须退订，否则泄漏+重复追加
        _logFlushTimer.Stop(); // 面板不在了定时器也别空转
    }

    private void RecPanel_Loaded(object sender, RoutedEventArgs e)
    {
        // TabControl 每次切页都会卸载/重挂 TabItem 内容：切走时 Unloaded 已退订，
        // 切回来必须按当前开合状态重新订阅，否则日志栏可见却不再收新行（"日志不显示了"的真因）。
        if (LogPanel.Visibility == Visibility.Visible)
        {
            AppLog.EntryWritten -= OnRunLogEntry; // 先退再订，防极端时序下重复追加
            AppLog.EntryWritten += OnRunLogEntry;
            _logFlushTimer.Start();
            OnRunLogEntry($"—— 日志栏恢复订阅（{DateTime.Now:HH:mm:ss}）——{Environment.NewLine}");
        }
    }

    // ==== 步骤树（TreeView 绑定 + 右键编辑） ====

    /// <summary>步骤行的执行状态（颜色标注用）。Warn=执行完成但结果带 ⚠ 警告（如采样 0 点）。</summary>
    public enum StepMark { None, Running, Done, Warn, Failed }

    /// <summary>步骤树行 ViewModel（绑定 DisplayText/Detail/DisabledMark/Children；IsMultiSelected=Shift 范围多选高亮；
    /// IsRunning/IsDone/IsFailed=回放进度颜色标注）。</summary>
    public sealed class StepVm : System.ComponentModel.INotifyPropertyChanged
    {
        public required StepNode Node { get; init; }
        public List<StepVm> Children { get; init; } = new();
        public string DisplayText => Node.DisplayText;
        // 灰色结果默认缩略（60 字符），长定位串/解析注记不撑行；全文在实时日志栏或右键"查看结果"
        public string Detail
        {
            get
            {
                var d = Node.DetailText;
                return d.Length <= 60 ? d : d[..59] + "…";
            }
        }
        public string DisabledMark => Node.IsEnabled ? "Collapsed" : "Visible";
        public StepVm? Parent { get; init; }

        /// <summary>步骤序号：根级 1、2、3…；子级 1.1、1.1.1…（层级点分）。</summary>
        public string IndexText { get; init; } = "";

        private bool _isMultiSelected;
        /// <summary>Shift 范围多选标记（背景淡蓝；Tab 批量移入容器作用于多选集）。</summary>
        public bool IsMultiSelected
        {
            get => _isMultiSelected;
            set => SetField(ref _isMultiSelected, value, nameof(IsMultiSelected));
        }

        private bool _isRunning;
        /// <summary>正在执行（黄底加粗）。</summary>
        public bool IsRunning
        {
            get => _isRunning;
            private set => SetField(ref _isRunning, value, nameof(IsRunning));
        }

        private bool _isDone;
        /// <summary>已执行完成（浅绿）。</summary>
        public bool IsDone
        {
            get => _isDone;
            private set => SetField(ref _isDone, value, nameof(IsDone));
        }

        private bool _isWarn;
        /// <summary>执行完成但带 ⚠ 警告（浅橙）。</summary>
        public bool IsWarn
        {
            get => _isWarn;
            private set => SetField(ref _isWarn, value, nameof(IsWarn));
        }

        private bool _isFailed;
        /// <summary>执行失败（浅红）。</summary>
        public bool IsFailed
        {
            get => _isFailed;
            private set => SetField(ref _isFailed, value, nameof(IsFailed));
        }

        /// <summary>设置该行的执行标记（互斥：同一时刻只有一种颜色）。</summary>
        public void SetMark(StepMark mark)
        {
            IsRunning = mark == StepMark.Running;
            IsDone = mark == StepMark.Done;
            IsWarn = mark == StepMark.Warn;
            IsFailed = mark == StepMark.Failed;
        }

        /// <summary>回放/单步把结果写回 node.Action 后，通知详情列重新读（DetailText 是计算属性）。</summary>
        public void RefreshDetail() =>
            PropertyChanged?.Invoke(this, new(nameof(Detail)));

        private void SetField(ref bool field, bool value, string name)
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new(name));
        }

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    /// <summary>执行状态标记（NodeId → 标记）：RefreshTree 会重建 VM，靠它把颜色还原回去。</summary>
    private readonly Dictionary<Guid, StepMark> _runMarks = new();

    /// <summary>当前显示标记的步骤行索引（NodeId → VM），供回放快照快速找行。</summary>
    private readonly Dictionary<Guid, StepVm> _vmById = new();

    private void RefreshTree()
    {
        StepRefs.EnsureRefIds(_steps); // 稳定引用号（C 方案）：新插入/恢复的节点补齐唯一 RefId（已有的不变）
        StepRefs.ApplyDisplayMap(_steps); // 存储稳定引用 → 树行显示当前步骤序号（如 {@3.Ok}；换序后显示自动跟随）
        _vmById.Clear();
        TvSteps.ItemsSource = BuildVmListWithMarks(_steps, "");
        if (_currentTask is not null) RefreshTaskTitle(); // 步骤树一动即重评"（未保存）"标记（20261230 需求②）
    }

    /// <summary>构建步骤行 VM：层级序号（1 / 1.1 / 1.1.1）+ 还原执行标记。</summary>
    private List<StepVm> BuildVmListWithMarks(List<StepNode> nodes, string prefix)
    {
        var list = new List<StepVm>();
        for (var i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            var idx = prefix.Length == 0 ? $"{i + 1}" : $"{prefix}{i + 1}";
            var vm = new StepVm
            {
                Node = n,
                Parent = null,
                IndexText = idx,
                Children = BuildVmListWithMarks(n.Children, idx + "."),
            };
            vm.SetMark(_runMarks.TryGetValue(n.Id, out var m) ? m : StepMark.None);
            _vmById[n.Id] = vm;
            list.Add(vm);
        }
        return list;
    }

    /// <summary>给某个步骤行打标记（同时记进 _runMarks，RefreshTree 后仍保留颜色）。</summary>
    private void MarkStep(StepNode node, StepMark mark)
    {
        if (mark == StepMark.None) _runMarks.Remove(node.Id);
        else _runMarks[node.Id] = mark;
        _vmById.TryGetValue(node.Id, out var vm);
        vm?.SetMark(mark);
    }

    /// <summary>终态按 RunResult 复染已执行过的行："失败: …"开头 → 红（并行组/循环容器行）；
    /// 含 ⚠ → 橙（完成但有警告，如采样 0 点）；其余保持原标记。
    /// 只碰 _runMarks 里已有的行（本次回放执行过的），未执行步骤的旧结果不误染。</summary>
    private void DyeMarksByRunResult()
    {
        foreach (var (id, mark) in _runMarks)
        {
            if (mark == StepMark.Failed || !_vmById.TryGetValue(id, out var vm)) continue;
            var r = vm.Node.RunResult;
            if (string.IsNullOrEmpty(r)) continue;
            if (r.StartsWith("失败", StringComparison.Ordinal))
                MarkStep(vm.Node, StepMark.Failed);
            else if (r.Contains('⚠'))
                MarkStep(vm.Node, StepMark.Warn);
        }
    }

    /// <summary>把当前所有"执行中"（黄色）的行落定为已完成；失败行保持红色。</summary>
    private void SettleRunningMarks(Guid? exceptNodeId = null)
    {
        foreach (var (id, vm) in _vmById)
        {
            if (exceptNodeId is not null && id == exceptNodeId.Value) continue;
            if (!vm.IsRunning) continue;
            MarkStep(vm.Node, StepMark.Done);
        }
    }

    /// <summary>清空全部执行标记（新一轮回放/单步开始时）。</summary>
    private void ClearRunMarks()
    {
        _runMarks.Clear();
        foreach (var vm in _vmById.Values) vm.SetMark(StepMark.None);
    }

    private void TvSteps_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        _selectedVm = e.NewValue as StepVm;
        // 项7：行选中恢复 → 撤掉列表选中指示（灰框只在"选中列表本身"态显示）
        if (_selectedVm is not null && _listSelected)
        {
            _listSelected = false;
            TvSteps.BorderThickness = new System.Windows.Thickness(0);
        }
        if (_selectedVm is not null)
        {
            _anchorVm = _selectedVm; // Shift 范围多选的锚点跟随最近一次单选
            ClearMultiSelect();
            var n = _selectedVm.Node;
            TxtStatus.Text = n.Kind == StepKinds.Action && n.Action is not null
                ? $"[{n.Action.PatternName}.{n.Action.MethodName}] 路径={n.Action.ElementPath}"
                : $"{n.DisplayText} {n.DetailText}";
        }
    }

    // ==== Shift 范围多选 + Tab 批量移入容器 ====

    /// <summary>Shift+点击：从锚点（上次单选）到点击行的可见范围全部标记多选（阻止默认单选跳变）。</summary>
    private void TvSteps_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        if (System.Windows.Input.Keyboard.Modifiers != System.Windows.Input.ModifierKeys.Shift)
        {
            // 项7：点击步骤列表空白处 = 选中列表控件本身（清行选择 + 灰框指示）；
            // 此时右键=容器级菜单（项6），运行/编辑等步骤级操作自然不可用——语义自洽。再点行即恢复。
            if (VmFromPoint(e.GetPosition(TvSteps)) is not null) return;
            e.Handled = true;
            ClearTreeViewSelection(TvSteps);
            _selectedVm = null;
            _listSelected = true;
            TvSteps.Focus();
            TvSteps.BorderBrush = System.Windows.Media.Brushes.Gray;
            TvSteps.BorderThickness = new System.Windows.Thickness(1);
            TxtStatus.Text = "已选中步骤列表（右键空白=插入等容器级操作；点击步骤行恢复步骤选中）";
            return;
        }
        var vm = VmFromPoint(e.GetPosition(TvSteps));
        if (vm is null) return;
        e.Handled = true; // 阻止 TreeView 默认单选改变（保持多选集）
        SelectRange(_anchorVm ?? _selectedVm, vm);
    }

    /// <summary>递归清除 TreeView 全部行选中（TreeView 不支持 SelectedItem=null，只能逐容器置回）。</summary>
    private static void ClearTreeViewSelection(ItemsControl parent)
    {
        foreach (var obj in parent.Items)
            if (parent.ItemContainerGenerator.ContainerFromItem(obj) is TreeViewItem tvi)
            {
                tvi.IsSelected = false;
                ClearTreeViewSelection(tvi);
            }
    }

    /// <summary>↑↓：上下移动选中步骤（用户指定直按方向键=移动；Shift 多选/删除不受影响）。
    /// Tab / →：把多选（或单选）步骤批量移入上方最近的循环/触发器容器；
    /// Shift+Tab / ←：移出上层容器（插到容器之后）；
    /// Del：删除多选（或单选）步骤——直接删无确认弹窗（项4 用户拍板；右键菜单删除保留确认）。</summary>
    private void TvSteps_PreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key is System.Windows.Input.Key.Up or System.Windows.Input.Key.Down)
        {
            if (_selectedVm is null) return;
            e.Handled = true;
            MoveSelected(e.Key == System.Windows.Input.Key.Up ? -1 : 1);
            return;
        }
        var shift = (System.Windows.Input.Keyboard.Modifiers & System.Windows.Input.ModifierKeys.Shift) != 0;
        if (e.Key == System.Windows.Input.Key.Tab && shift || e.Key == System.Windows.Input.Key.Left)
        {
            var targets = MultiOrSingleNodes();
            if (targets.Count == 0) return;
            e.Handled = true;
            MoveNodesOutOfContainer(targets);
            return;
        }
        if (e.Key == System.Windows.Input.Key.Tab || e.Key == System.Windows.Input.Key.Right)
        {
            var targets = MultiOrSingleNodes();
            if (targets.Count == 0) return;
            e.Handled = true;
            MoveNodesIntoContainer(targets);
            return;
        }
        if (e.Key != System.Windows.Input.Key.Delete) return;
        var nodes = MultiOrSingleNodes();
        if (nodes.Count == 0) return;
        e.Handled = true;
        PushUndo();
        int deleted = 0;
        foreach (var node in nodes)
        {
            // 祖先容器已被先删的节点在树里找不到父列表 → 自然跳过（与右键删除同款）
            var list = FindParentList(node, _steps, out var idx);
            if (list is null) continue;
            list.RemoveAt(idx);
            deleted++;
        }
        _selectedVm = null;
        _anchorVm = null;
        RefreshTree();
        RefreshUI();
        TxtStatus.Text = deleted == 1 ? $"已删除 {nodes[0].DisplayText}（Del）" : $"已删除 {deleted} 个步骤（Del）";
    }

    /// <summary>命中坐标处的行 ViewModel（沿可视树向上找 TreeViewItem.Header）。</summary>
    private StepVm? VmFromPoint(Point p)
    {
        var dep = TvSteps.InputHitTest(p) as DependencyObject;
        while (dep is not null && !ReferenceEquals(dep, TvSteps))
        {
            if (dep is TreeViewItem tvi && tvi.Header is StepVm vm) return vm;
            dep = System.Windows.Media.VisualTreeHelper.GetParent(dep);
        }
        return null;
    }

    /// <summary>标记锚点→目标之间的全部行为多选（可见顺序扁平化取范围）。</summary>
    private void SelectRange(StepVm? anchor, StepVm target)
    {
        var flat = FlattenVms(TvSteps.ItemsSource as List<StepVm>);
        int a = flat.IndexOf(anchor ?? target);
        int b = flat.IndexOf(target);
        if (a < 0 || b < 0) return;
        for (int i = 0; i < flat.Count; i++)
            flat[i].IsMultiSelected = i >= Math.Min(a, b) && i <= Math.Max(a, b);
    }

    private void ClearMultiSelect()
    {
        foreach (var vm in FlattenVms(TvSteps.ItemsSource as List<StepVm>))
            vm.IsMultiSelected = false;
    }

    /// <summary>可见顺序扁平化全部行 VM（含子级，用于范围多选与多选收集）。</summary>
    private static List<StepVm> FlattenVms(List<StepVm>? roots)
    {
        var list = new List<StepVm>();
        void Walk(List<StepVm> vms)
        {
            foreach (var vm in vms) { list.Add(vm); Walk(vm.Children); }
        }
        if (roots is not null) Walk(roots);
        return list;
    }

    private void TvSteps_MouseRightButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // TreeView 右键默认不改变选中：保持 _selectedVm（未选中时操作目标=根级末尾）
        // 但"查看结果/复制结果"要作用于用户右键点中的那一行，菜单分派也按命中行判定——单独记一份
        _contextVm = VmFromPoint(e.GetPosition(TvSteps));
    }

    /// <summary>项6：右键菜单按命中对象分派——步骤行=全菜单；空白区=仅容器级动作
    /// （变量列表/插入组/全部展开折叠），步骤级项隐藏（不是置灰——少即是明确）。</summary>
    private void MenuSteps_Opened(object sender, RoutedEventArgs e)
    {
        var onRow = _contextVm is not null;
        System.Windows.Visibility vis = onRow ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        MenuRunStep.Visibility = vis;
        MenuEditStep.Visibility = vis;
        MenuViewResult.Visibility = vis;
        SepStepB.Visibility = vis;
        // 条件分支行顺序由条件结构固定：不提供单行上下移
        var isBranchRow = _contextVm?.Node.Kind == StepKinds.ConditionBranch;
        MenuMoveUp.Visibility = isBranchRow ? System.Windows.Visibility.Collapsed : vis;
        MenuMoveDown.Visibility = isBranchRow ? System.Windows.Visibility.Collapsed : vis;
        MenuMoveInto.Visibility = vis;
        MenuMoveOut.Visibility = vis;
        SepStepC.Visibility = vis;
        MenuToggleEnabled.Visibility = vis;
        MenuDeleteStep.Visibility = vis;
        // 插入值出现在两类行（20261230 从"仅动作行"扩展）：含字符串参数的动作行（键入 SetValue 等）、
        // 截图行（文件名模板可 {变量}）；纯点击动作无文本参数不出现
        var ctxNode = _contextVm?.Node;
        var valueVis = ctxNode is { Kind: StepKinds.Screenshot }
            || (ctxNode?.Action is { } act && Array.Exists(act.Parameters ?? [], p => p is string))
            ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        MenuInsertValue.Visibility = valueVis;
        // 多选激活时删除项显式报数（用户能看出"删的是这一批"而非单行）
        var multiCount = FlattenVms(TvSteps.ItemsSource as List<StepVm>).Count(vm => vm.IsMultiSelected);
        MenuDeleteStep.Header = multiCount > 1 ? $"🗑 删除（已选 {multiCount} 个）" : "🗑 删除";
        // 展开折叠只在空白菜单出现（行菜单已有步骤级操作，再加通用项反而长）
        System.Windows.Visibility expandVis = onRow ? System.Windows.Visibility.Collapsed : System.Windows.Visibility.Visible;
        SepExpand.Visibility = expandVis;
        MenuExpandAll.Visibility = expandVis;
        MenuCollapseAll.Visibility = expandVis;
    }

    /// <summary>全部展开/折叠（容器级动作，空白右键菜单）。</summary>
    private void MenuExpandAll_Click(object sender, RoutedEventArgs e) => SetAllRowsExpanded(true);
    private void MenuCollapseAll_Click(object sender, RoutedEventArgs e) => SetAllRowsExpanded(false);

    private void SetAllRowsExpanded(bool expanded)
    {
        foreach (var obj in TvSteps.Items)
            if (TvSteps.ItemContainerGenerator.ContainerFromItem(obj) is TreeViewItem tvi)
                SetSubtreeExpanded(tvi, expanded);
    }

    private static void SetSubtreeExpanded(TreeViewItem item, bool expanded)
    {
        item.IsExpanded = expanded;
        foreach (var obj in item.Items)
            if (item.ItemContainerGenerator.ContainerFromItem(obj) is TreeViewItem child)
                SetSubtreeExpanded(child, expanded);
    }

    /// <summary>右键"查看结果"（项2）：弹窗展示该步骤最近一次执行——结果文本 + 变量变化（传入/传出）
    /// + 数据产物（打开所在文件夹）；弹窗内保留"复制结果文本"按钮（原复制入口的延续）。</summary>
    private void MenuViewResult_Click(object sender, RoutedEventArgs e)
    {
        var vm = _contextVm ?? _selectedVm;
        if (vm is null) { TxtStatus.Text = "先在步骤树里选中一行再查看结果"; return; }
        var dlg = new ViewResultDialog(vm.Node, vm.IndexText ?? "", vm.DisplayText)
        { Owner = Window.GetWindow(this) };
        dlg.ShowDialog();
    }

    // ---- 右键菜单：插入控制节点（项5b 统一契约：插到选中步骤下方；未选中→根级末尾） ----

    private (List<StepNode> List, int Index) ResolveInsertPosition()
    {
        if (_selectedVm is null)
            return (_steps, _steps.Count); // 未选中：根级末尾（录制中新动作会续在其后）
        // 条件分支行是结构内部行：选中它插入=插入该分支的子步骤（不能插成容器下的兄弟行）
        if (_selectedVm.Node.Kind == StepKinds.ConditionBranch)
            return (_selectedVm.Node.Children, _selectedVm.Node.Children.Count);
        // 选中任意节点（含容器）：插到它父列表中它的下方（同级之后）——20261222 项5b 拍板：
        // 全部插入入口（右键插入/插入动作锚点/触发器/监控/截图捕获）统一"下方"语义，不留混合态
        var parentList = FindParentList(_selectedVm.Node, _steps, out var idx);
        return parentList is not null ? (parentList, idx + 1) : (_steps, _steps.Count);
    }

    /// <summary>找某节点所属的条件结构容器（分支行 → 容器；其它节点 → null）。</summary>
    private static StepNode? FindCondContainer(StepNode node, List<StepNode> list)
    {
        foreach (var n in list)
        {
            if (n.Kind == StepKinds.Condition && n.Children.Contains(node)) return n;
            var hit = FindCondContainer(node, n.Children);
            if (hit is not null) return hit;
        }
        return null;
    }

    private static List<StepNode>? FindParentList(StepNode node, List<StepNode> list, out int index)
    {
        for (int i = 0; i < list.Count; i++)
        {
            if (ReferenceEquals(list[i], node)) { index = i; return list; }
            var sub = FindParentList(node, list[i].Children, out index);
            if (sub is not null) return sub;
        }
        index = -1;
        return null;
    }

    private void InsertNode(string kind)
    {
        var (list, index) = ResolveInsertPosition();
        var node = new StepNode { Kind = kind };
        var before = CloneSteps(_steps); // 撤销快照：确认编辑才入栈（取消不入栈）
        list.Insert(index, node);

        // 新控制节点立即弹编辑（循环/延时/定时可改默认值；取消=放弃插入）
        if (EditNodeDialog(node, isNew: true))
        {
            PushUndo(before);
            RefreshTree();
            RefreshUI();
            TxtStatus.Text = $"已插入 {node.DisplayText}（共 {_steps.Count} 个顶层步骤）";
        }
        else
        {
            list.RemoveAt(index); // 取消编辑=放弃插入
        }
    }

    /// <summary>步骤编辑弹窗：position=步骤树序号（标题标识编辑哪一步）；isNew=插入流程（标题用"新增"）。</summary>
    private bool EditNodeDialog(StepNode node, string position = "", bool isNew = false)
    {
        // 条件分支行：编辑整条条件结构 → 目标切到所属容器（行式编辑器会列出整条分支链）
        if (node.Kind == StepKinds.ConditionBranch)
            node = FindCondContainer(node, _steps) ?? node;
        // 监控采样步骤：专用配置窗（复用"添加监控任务"弹窗，改目标=删除后重新插入捕获）
        if (node.Kind == StepKinds.Monitor)
            return node.Monitor is not null && EditMonitorDialog(node);
        // 触发器/截图：目标元素来自已保存配置（重配置元素=删除后重新插入捕获）；读值经 ResolveElement 实时解析
        string spec = node.Kind == StepKinds.Screenshot ? node.ScreenshotSpec : node.Trigger?.ElementSpec ?? "";
        string name = node.Kind == StepKinds.Screenshot ? node.ScreenshotName : node.Trigger?.ElementName ?? "";
        var siblingSteps = FindParentList(node, _steps, out _); // 跳转步骤的候选目标=同层兄弟（引擎契约：只许同层向后跳）
        // C 方案 UI 投影：编辑弹窗显示当前步骤序号引用 {@3.Ok}；关闭后（确认/取消）回写存储的稳定 RefId 引用
        var idToPath = StepRefs.BuildIdToPath(_steps);
        StepRefs.ProjectStableToPositional(node, idToPath);
        var dlg = new StepEditDialog(node, spec, name,
            // ★ 方案B（2026-12-23 AppHangB1）：弹窗内"读当前值"按钮同样走有界读——超时回 null（弹窗按读不到处理）
            prop => UiBoundedReader.Read(() =>
                RecordingTaskRunner.TryReadProperty(ResolveElement, spec, prop, out var v) ? v : null).Value,
            CurrentVariables(), position, isNew,
            // 步骤产出变量目录（20261225）：本步之前的产出才可选（当前步自己的产出在它执行前不可用）
            StepVarCatalog.Build(_steps, node), siblingSteps)
        { Owner = Window.GetWindow(this) };
        var ok = false;
        try
        {
            ok = dlg.ShowDialog() == true;
        }
        finally
        {
            // 无论确认还是取消都回写为稳定引用（弹窗内新增条件分支行/手打 {@N.Field} 均按当前序号映射回原节点 RefId）
            StepRefs.EnsureRefIds(_steps);
            StepRefs.ProjectPositionalToStable(node, StepRefs.BuildPathToId(_steps));
        }
        if (ok)
            RegisterStepWrittenVar(node); // 项2：写入型步骤（计算/条件存变量等）确认后自动登记变量表
        return ok;
    }

    /// <summary>监控采样步骤编辑弹窗（AddMonitorDialog 步骤模式反填）：确认后把 属性/提取规则/变量名 写回步骤
    /// （单拍语义：无间隔/时长可编辑——重复采样由外层 循环/定时器 控制）。
    /// 目标元素已固化——属性下拉只含原属性，重选目标=删除后重新插入。</summary>
    private bool EditMonitorDialog(StepNode node)
    {
        var m = node.Monitor!;
        // 项4：编辑界面与录制（插入）时同一弹窗、同一形态——传实时读到的裸值作示例（与运行时读值
        // 同过 StripNodeValueDisplay 的形态），规则行可在当前真实值上重新圈标记，无需先跑一次任务
        // ★ 方案B（2026-12-23 AppHangB1）：UI 线程禁止无界跨进程读值——包后台+2s 超时，
        //   超时给空示例并明示（此前目标 UI 线程不响应时此处无限阻塞主窗=整个应用挂起）
        var (sample, readOk) = UiBoundedReader.Read(() =>
            RecordingTaskRunner.TryReadProperty(ResolveElement, m.ElementSpec, m.Property, out var live)
                ? live ?? "" : "");
        if (!readOk)
        {
            TxtStatus.Text = "⚠ 监控步编辑弹窗：实时读值 2s 超时（目标无响应），示例为空——可在弹窗内重试";
            AppLog.Write("UI", $"编辑弹窗实时读值 2s 超时（spec={TruncLog(m.ElementSpec, 60)}），空示例打开");
        }
        var dlg = new AddMonitorDialog(m.Property, "", GetExtractMarker?.Invoke(), sample,
            stepMode: true, prefill: m, varName: node.VarName, windowName: m.WindowName)
        { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true || !dlg.Confirmed) return false;
        m.Property = dlg.MonitorProperty;
        m.Extractors = dlg.Extractors.ToList();
        m.VarNames = dlg.VarNames.ToList(); // 多变量：各规则的显式存入变量名
        m.AutoSaveData = dlg.AutoSaveData; // 项3：自动保存/报告勾选随编辑写回
        m.AutoReport = dlg.AutoReport;
        // 二改"默认不存"：全空名 → 保留原基础名（仅元数据/CSV 列头用，不落值）；有显式名 → 首个非空名
        node.VarName = dlg.VarName.Length > 0 ? dlg.VarName : node.VarName;
        RegisterStepWrittenVar(node); // 项2：变量改名/新增后同步登记进任务变量表
        return true;
    }

    /// <summary>步骤写入变量自动登记进任务变量表（项2：子步骤存入的变量都能在变量列表里找到）。
    /// 名字不合法或已声明（不区分大小写）的跳过；登记为字符串类型并注明来源。
    /// 运行期传递本就走全局变量总线（前置步骤写入、后置步骤 {名} 引用），这里补的是"声明表可见性"。</summary>
    private void RegisterStepWrittenVar(StepNode node)
    {
        var name = node.Kind switch
        {
            // 显式模式（VarNames 非空）基础名不再落值，仅按下方 VarNames 登记；旧任务仍按基础名登记
            StepKinds.Monitor when node.Monitor is { VarNames.Count: > 0 } => "",
            StepKinds.Monitor or StepKinds.ReadValue or StepKinds.Calc or StepKinds.SetVar => node.VarName.Trim(),
            StepKinds.Prompt when node.PromptMode is PromptModes.Text or PromptModes.Number => node.VarName.Trim(),
            _ => "",
        };
        if (UiTreeMonitor.Core.Tasks.TaskExpression.IsValidVarName(name))
        {
            var vars = CurrentVariables();
            if (!vars.Any(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                vars.Add(new TaskVariable { Name = name, Type = VarTypes.Text, Note = "步骤写入自动登记" });
        }
        // 多变量（2026-12-25）：监控步各规则的显式存入变量同步登记（值2..N 不再只在 {名.N} 派生里隐身）
        if (node.Monitor is not null)
        {
            var vars = CurrentVariables();
            foreach (var vn in node.Monitor.VarNames)
            {
                var n2 = vn.Trim();
                if (!UiTreeMonitor.Core.Tasks.TaskExpression.IsValidVarName(n2)) continue;
                if (vars.Any(v => v.Name.Equals(n2, StringComparison.OrdinalIgnoreCase))) continue;
                vars.Add(new TaskVariable { Name = n2, Type = VarTypes.Text, Note = "监控规则变量自动登记" });
            }
        }
    }

    /// <summary>扫描步骤树收集全部"步骤写入"变量名（监控/读值/计算/设置变量/输入弹窗；项2 变量列表只读分组数据源）。</summary>
    private static List<string> CollectStepWrittenVars(List<StepNode> steps)
    {
        var names = new List<string>();
        void Walk(List<StepNode> list)
        {
            foreach (var n in list)
            {
                var name = n.Kind switch
                {
                    // 同 RegisterStepWrittenVar：显式模式基础名不落值不登记
                    StepKinds.Monitor when n.Monitor is { VarNames.Count: > 0 } => "",
                    StepKinds.Monitor or StepKinds.ReadValue or StepKinds.Calc or StepKinds.SetVar => n.VarName.Trim(),
                    StepKinds.Prompt when n.PromptMode is PromptModes.Text or PromptModes.Number => n.VarName.Trim(),
                    _ => "",
                };
                if (UiTreeMonitor.Core.Tasks.TaskExpression.IsValidVarName(name)
                    && !names.Contains(name, StringComparer.OrdinalIgnoreCase))
                    names.Add(name);
                // 多变量（2026-12-25）：监控步各规则的显式存入变量同为"步骤写入"变量
                if (n.Monitor is not null)
                    foreach (var vn in n.Monitor.VarNames)
                        if (UiTreeMonitor.Core.Tasks.TaskExpression.IsValidVarName(vn.Trim())
                            && !names.Contains(vn.Trim(), StringComparer.OrdinalIgnoreCase))
                            names.Add(vn.Trim());
                Walk(n.Children);
            }
        }
        Walk(steps);
        return names;
    }

    /// <summary>监控采样目标捕获完成（MainWindow OnSnapshotAddTarget 监控分叉调用，UI 线程）：
    /// monitor=null=用户取消配置。确认后按"下方插入"规则（项5b）加入步骤树（录制不中断）。
    /// varName=弹窗"存入变量"值（单拍语义：读到并提取的值存入该变量，回放时 Runner 落 StepNode.VarName）。</summary>
    internal void OnMonitorElementCaptured(string spec, string elementName, MonitorStepSpec? monitor, string varName)
    {
        if (monitor is null)
        {
            TxtStatus.Text = "已取消监控采样步骤插入";
            return;
        }
        var node = new StepNode
        {
            Kind = StepKinds.Monitor,
            Route = StepRoutes.FromSpec(spec), // spec v3：路线录制时固化
            Monitor = monitor,
            VarName = string.IsNullOrWhiteSpace(varName) ? "value" : varName.Trim(),
        };
        RegisterStepWrittenVar(node); // 项2：捕获插入的监控变量同步登记进任务变量表
        var (list, index) = ResolveInsertPosition();
        list.Insert(index, node);
        RefreshTree();
        RefreshUI();
        TxtStatus.Text = $"已插入 {node.DisplayText}（共 {_steps.Count} 个顶层步骤）";
    }

    private void MenuInsertLoop_Click(object sender, RoutedEventArgs e) => InsertNode(StepKinds.Loop);
    private void MenuInsertDelay_Click(object sender, RoutedEventArgs e) => InsertNode(StepKinds.Delay);
    private void MenuInsertNotification_Click(object sender, RoutedEventArgs e) => InsertNode(StepKinds.Notification);
    private void MenuInsertPrompt_Click(object sender, RoutedEventArgs e) => InsertNode(StepKinds.Prompt);
    private void MenuInsertCalc_Click(object sender, RoutedEventArgs e) => InsertNode(StepKinds.Calc);
    private void MenuInsertCondition_Click(object sender, RoutedEventArgs e) => InsertNode(StepKinds.Condition);

    /// <summary>插入并行组：无参数可配（子步骤=后续插入/移入），直接落节点不弹编辑。</summary>
    private void MenuInsertParallel_Click(object sender, RoutedEventArgs e)
    {
        var (list, index) = ResolveInsertPosition();
        var node = new StepNode { Kind = StepKinds.Parallel };
        PushUndo();
        list.Insert(index, node);
        RefreshTree();
        RefreshUI();
        TxtStatus.Text = $"已插入 {node.DisplayText}（共 {_steps.Count} 个顶层步骤）— Shift 多选步骤按 Tab 移入组内，或右键组内插入子步骤";
    }

    /// <summary>右键"模式设置"（20261230）：任务失败处理模式——失败截止运行（默认）/ 失败继续运行。
    /// 模式随任务落盘，需已打开任务；启动回放从任务实例读取（运行中改不影响进行中的这一轮）。</summary>
    private void MenuFailureMode_Click(object sender, RoutedEventArgs e)
    {
        if (_currentTask is null)
        { TxtStatus.Text = "先打开或保存任务后再设置模式（失败模式随任务保存）"; return; }
        var dlg = new FailureModeDialog(_currentTask.FailureContinue) { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        _currentTask.FailureContinue = dlg.FailureContinue;
        TxtStatus.Text = _currentTask.FailureContinue
            ? "已设为失败继续运行（失败步骤跳过继续跑；保存任务后持久化）"
            : "已设为失败截止运行（默认：任一步骤失败任务中止）";
    }

    /// <summary>右键"变量列表"：弹任务变量管理窗（查看/新增/编辑/删除；变量=步骤间的通用数据总线）。</summary>
    private void MenuVariables_Click(object sender, RoutedEventArgs e)
    {
        var vars = CurrentVariables();
        VariablesDialog.Show(Window.GetWindow(this), vars, CollectStepWrittenVars(_steps)); // 项2：步骤写入只读分组
        RefreshTree(); // 变量名可能变了，弹窗下拉提示的 ToolTip 依赖变量表（下次打开编辑器时生效）
        TxtStatus.Text = $"变量列表已更新（当前 {vars.Count} 个任务变量）";
    }

    /// <summary>当前生效的任务变量表：打开的任务优先，否则用会话缓冲（保存为新任务时随任务落盘）。</summary>
    private List<TaskVariable> CurrentVariables() => _currentTask?.Variables ?? _sessionVariables;

    /// <summary>插入触发器（20261229 表达式改版②）：不再走烧杯捕获——直接建通用触发器节点，立即弹编辑弹窗；
    /// 表达式默认空、不预写变量（用户明示，由保存校验逼出配置 fail-closed）；取消=放弃插入（与 InsertNode 同款回滚）。
    /// 旧版元素触发器节点仍可加载/编辑/运行（兼容保留），但已无插入入口。</summary>
    private void MenuInsertGenTrigger_Click(object sender, RoutedEventArgs e)
    {
        var (list, index) = ResolveInsertPosition();
        var node = new StepNode { Kind = StepKinds.Trigger };
        node.GeneralTrigger = new GeneralTriggerSpec();
        var before = CloneSteps(_steps); // 撤销快照：确认编辑才入栈（取消不入栈）
        list.Insert(index, node); // 先挂树再查目录：stopAt=node 才能把"本步之后"的产出排除在外
        if (EditNodeDialog(node, isNew: true))
        {
            PushUndo(before);
            RefreshTree();
            RefreshUI();
            TxtStatus.Text = $"已插入 {node.DisplayText}（共 {_steps.Count} 个顶层步骤）";
        }
        else
            list.RemoveAt(index); // 取消编辑=放弃插入
    }

    // ---- 插入响应动作（项5，批2）：无参数可配，直接落节点不弹编辑（与并行组同款） ----

    private void MenuInsertStopTask_Click(object sender, RoutedEventArgs e) => InsertResponseAction(StepKinds.StopTask);
    private void MenuInsertBreak_Click(object sender, RoutedEventArgs e) => InsertResponseAction(StepKinds.Break);
    private void MenuInsertContinue_Click(object sender, RoutedEventArgs e) => InsertResponseAction(StepKinds.Continue);

    /// <summary>插入步骤跳转（20261230）：直接弹编辑弹窗选目标（跳转不配目标没有意义）；
    /// 取消编辑=放弃插入（与触发器同款流程）。</summary>
    private void MenuInsertGoto_Click(object sender, RoutedEventArgs e)
    {
        var (list, index) = ResolveInsertPosition();
        var node = new StepNode { Kind = StepKinds.Goto };
        var before = CloneSteps(_steps); // 撤销快照：确认编辑才入栈（取消不入栈）
        list.Insert(index, node);
        if (EditNodeDialog(node, isNew: true))
        {
            PushUndo(before);
            RefreshTree();
            RefreshUI();
            TxtStatus.Text = $"已插入 {node.DisplayText}（共 {_steps.Count} 个顶层步骤）";
        }
        else
            list.RemoveAt(index);
    }

    /// <summary>插入值（20261230）：编辑动作步骤的首个字符串参数（键入 SetValue 的写入值等）或截图步骤的文件名模板，
    /// 文本框右键可插入 {变量}——运行期自动做变量替换（引擎既有通道），无需新机制。</summary>
    private void MenuInsertValue_Click(object sender, RoutedEventArgs e)
    {
        var node = _contextVm?.Node;
        if (node is null) return;
        // 截图行：编辑文件名模板（目录同理可 {变量}，但目录已有浏览按钮+插入下拉，不重复做入口）
        if (node.Kind == StepKinds.Screenshot)
        {
            var idToPath = StepRefs.BuildIdToPath(_steps);
            var shotDlg = new ActionValueDialog("截图文件名（留空=默认 img-时间戳.png；运行期 {变量} 替换后保存）",
                StepRefs.ProjectTextForDisplay(node.ScreenshotFile, idToPath), CurrentVariables())
            { Owner = Window.GetWindow(this) };
            if (shotDlg.ShowDialog() != true) return;
            PushUndo();
            StepRefs.EnsureRefIds(_steps);
            node.ScreenshotFile = StepRefs.ProjectTextPositionalToStable(shotDlg.ValueText.Trim(), StepRefs.BuildPathToId(_steps));
            RefreshTree();
            RefreshUI();
            TxtStatus.Text = "已更新截图文件名（运行期 {变量} 会替换为变量值）";
            return;
        }
        if (node.Action is null) return;
        var paramIdx = Array.FindIndex(node.Action.Parameters ?? [], p => p is string);
        if (paramIdx < 0) return;
        var pathMap = StepRefs.BuildIdToPath(_steps);
        var initial = node.Action.Parameters![paramIdx] as string ?? "";
        var dlg = new ActionValueDialog(
            $"动作：{node.Action.PatternName}.{node.Action.MethodName}",
            StepRefs.ProjectTextForDisplay(initial, pathMap), CurrentVariables())
        { Owner = Window.GetWindow(this) };
        if (dlg.ShowDialog() != true) return;
        PushUndo();
        StepRefs.EnsureRefIds(_steps);
        var ps = (object?[])node.Action.Parameters!.Clone();
        ps[paramIdx] = StepRefs.ProjectTextPositionalToStable(dlg.ValueText, StepRefs.BuildPathToId(_steps));
        node.Action = node.Action with { Parameters = ps }; // ActionRecord 不可变：整体替换
        RefreshTree();
        RefreshUI();
        TxtStatus.Text = $"已更新动作参数（运行时 {{变量}} 会替换为变量值）";
    }

    private void InsertResponseAction(string kind)
    {
        var (list, index) = ResolveInsertPosition();
        var node = new StepNode { Kind = kind };
        PushUndo();
        list.Insert(index, node);
        RefreshTree();
        RefreshUI();
        TxtStatus.Text = $"已插入 {node.DisplayText}（共 {_steps.Count} 个顶层步骤）— 执行到它即向执行栈发信号";
    }

    /// <summary>插入截图步骤：启动随鼠标捕获（蓝框右上角=剪刀按钮），点剪刀→选保存目录→试截一张→上方插入。</summary>
    private void MenuInsertScreenshot_Click(object sender, RoutedEventArgs e)
    {
        if (StartScreenshotCapture?.Invoke() != true)
        {
            TxtStatus.Text = "无法启动捕获（正常\"随鼠标捕获\"进行中？先停止它再插入截图步骤）";
            return;
        }
        _screenshotPickSolo = !_isRecording; // 录制中静默捕获本就在跑（用完不停）；未录制则为插入而启动（完成即停）
        TxtStatus.Text = "📷 截图：把鼠标移到要截图的元素上，点蓝框右上角 ✂ 剪刀按钮选定目标…";
    }

    /// <summary>剪刀捕获完成（MainWindow OnSnapshotAddTarget 截图分叉调用，UI 线程）：
    /// 弹目录选择 → 立即试截一张 img-时间戳.png（与运行时同链路：有句柄走窗口内容离屏捕获，无句柄屏幕拷贝）
    /// → 按"上方插入"规则加入截图步骤。</summary>
    internal void OnScreenshotCaptured(Func<string> spec, string elementName, System.Drawing.Rectangle captureRect, IntPtr nativeHwnd = default)
    {
        try
        {
            var dlg = new Microsoft.Win32.OpenFolderDialog
            {
                Title = "选择截图保存目录（任务运行时自动保存到该目录，不再弹窗）",
            };
            if (dlg.ShowDialog(Window.GetWindow(this)) != true)
            {
                TxtStatus.Text = "已取消截图步骤插入";
                return;
            }
            var dir = dlg.FolderName;
            var specStr = spec(); // 延迟构建（v2 补建含子树遍历，不挡目录弹窗）
            AppLog.Write("RECORD", $"[SHOT-PICK] scissors on '{elementName}' → spec={TruncLog(specStr, 80)}");

            // 立即试截一张（img-时间戳.png 存入所选目录）：与任务运行时同一捕获路线（有句柄 PrintWindow 离屏，
            // 拿不到句柄才屏幕拷贝）——预览即运行时真相，验证的链路和任务跑的时候一致
            // ★ 方案B（2026-12-23 AppHangB1）：PrintWindow 会同步等目标渲染，目标挂死=UI 线程无限等——
            //   包后台+5s 超时，超时按既有"预览失败"分支收场（步骤照常插入）
            var (preview, previewOk) = UiBoundedReader.Read(() => nativeHwnd != IntPtr.Zero
                ? ScreenCapture.CaptureWindow(nativeHwnd, captureRect, dir)
                : ScreenCapture.CaptureRegion(captureRect, dir), timeoutMs: 5000);
            var (ok, file) = previewOk ? preview : (false, "试截超时（目标 5s 无响应）");

            var node = new StepNode
            {
                Kind = StepKinds.Screenshot,
                ScreenshotSpec = specStr,
                ScreenshotName = elementName,
                ScreenshotDir = dir,
                // 项2a：捕获插入默认快速模式（红框瞬时标记不占采集周期，与监控采集同拍）；
                // 用户实测 50ms 循环因 flash 1500ms 变 1.7s/轮——旧默认已在并行组才自动开，覆盖不全。
                // 需要高亮演示效果的可右键编辑取消勾选。
                ScreenshotFastMode = true,
                Route = StepRoutes.FromSpec(specStr), // spec v3：路线录制时固化
            };
            var (list, index) = ResolveInsertPosition();
            PushUndo();
            list.Insert(index, node);
            RefreshTree();
            RefreshUI();
            TxtStatus.Text = ok
                ? $"📷 已插入截图步骤（预览已保存 → {file}）"
                : $"📷 已插入截图步骤（预览失败：{file}；运行时将按元素定位重试）";
            AppLog.Write("RECORD", ok
                ? $"Screenshot step inserted (elem='{elementName}'), preview → {file}"
                : $"Screenshot step inserted (elem='{elementName}'), preview FAILED: {file}");
        }
        finally
        {
            // 右键插入发起的捕获（非录制中）：完成后停止静默捕获并恢复烧杯图标；录制中则录制继续
            if (_screenshotPickSolo)
            {
                _screenshotPickSolo = false;
                StopScreenshotCapture?.Invoke();
            }
        }
    }

    /// <summary>插入动作：未录制时自动开启录制（★保留当前步骤树不清空），此后录制的动作依次插到选中行上方。</summary>
    private void MenuInsertAction_Click(object sender, RoutedEventArgs e)
    {
        if (!_isRecording)
        {
            // 与"开始录制"按钮启动分支一致，但不清空步骤树（插入场景=往现有脚本中插）
            _isAutoMode = ((RadioButton)RbModeAuto).IsChecked == true;
            _script = new ActionScript { CreatedAt = DateTime.Now }; // 计数重置，_steps 保留
            _stepIndex = -1;
            _isRecording = true;
            _lastAppendedNode = null;
            if (_isAutoMode)
                StartAutoRecording();
            else
                TxtStatus.Text = "● 手动录制中…执行 Actions 将自动记录";
            BtnToggleRecord.Content = "■ 停止录制";
            BtnToggleRecord.Foreground = System.Windows.Media.Brushes.Red;
            RefreshUI();
            RecordingStateChanged?.Invoke(true); // 触发 MainWindow 启动静默捕获
        }
        // 锚点=当前选中节点（录制中再次点此菜单=换插入位置；未选中→根级末尾追加）
        _insertAnchor = _selectedVm?.Node;
        _lastAppendedNode = _insertAnchor; // merge 基点跟随锚点（非动作节点时 merge 判定自动跳过）
        TxtStatus.Text = _insertAnchor is not null
            ? $"● 插入动作：录制中，新动作将依次插到「{_insertAnchor.DisplayText}」上方（停止录制自动退出插入模式）"
            : "● 插入动作：录制中，新动作将追加到末尾（先选中一行可插到它上方）";
    }

    /// <summary>右键运行选中步骤（含子树：循环/触发器按展开语义执行；运行中再点=停止）。</summary>
    private void MenuRunStep_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedVm is null) { TxtStatus.Text = "请先选中要运行的步骤"; return; }
        if (_isRecording) { TxtStatus.Text = "录制中不能运行步骤（先停止录制）"; return; }
        if (_playRunner is not null) { _playRunner.Stop(); return; }
        var node = _selectedVm.Node;
        if (node.Kind == StepKinds.ConditionBranch)
            node = FindCondContainer(node, _steps) ?? node; // 分支行不能单独跑：运行所属条件结构
        if (!node.IsEnabled) { TxtStatus.Text = $"该步骤已禁用（⏸）：{node.DisplayText}"; return; }
        var task = new RecordingTask
        {
            Name = $"单步运行：{node.DisplayText}", Steps = new List<StepNode> { node },
            FailureContinue = _currentTask?.FailureContinue ?? false, // 20261230：失败模式与整任务回放同口径
        };
        StartPlayback(task);
        TxtStatus.Text = $"▶ 运行此步骤：{node.DisplayText}…";
    }

    private void MenuEditStep_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedVm is null) return;
        var node = _selectedVm.Node;
        if (node.Kind == StepKinds.Action) { TxtStatus.Text = "动作步骤由录制产生，无编辑项"; return; }
        if (node.Kind == StepKinds.Parallel) { TxtStatus.Text = "并行组无参数可编辑：右键组内插入子步骤，或 Shift 多选步骤按 Tab 移入"; return; }
        var before = CloneSteps(_steps); // 撤销快照：确认编辑才入栈（取消不入栈）
        if (EditNodeDialog(node, position: _selectedVm.IndexText)) { PushUndo(before); RefreshTree(); TxtStatus.Text = $"已更新 {node.DisplayText}"; }
    }

    private void MenuDeleteStep_Click(object sender, RoutedEventArgs e)
    {
        // Shift 多选优先（与 Tab 移入同一目标集）；单选保持原行为
        var nodes = MultiOrSingleNodes();
        if (nodes.Count == 0) return;
        if (nodes.Any(n => n.Kind == StepKinds.ConditionBranch))
        {
            TxtStatus.Text = "条件分支行不能直接删除——请右键条件结构打开编辑弹窗，用分支行右侧的「－」删除（确认后落账）";
            return;
        }
        if (nodes.Count > 1)
        {
            // 批量删除有确认（可 Ctrl+Z 撤回；容器会连同其子步骤一并删除，含在提示里）
            var r = System.Windows.MessageBox.Show(Window.GetWindow(this),
                $"确定删除选中的 {nodes.Count} 个步骤？\n（容器步骤会连同其子步骤一并删除；删后可按 Ctrl+Z 撤回）",
                "批量删除", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (r != MessageBoxResult.Yes) return;
        }
        var desc = nodes.Count == 1 ? nodes[0].DisplayText : $"{nodes.Count} 个步骤";
        int deleted = 0;
        PushUndo();
        foreach (var node in nodes)
        {
            // 祖先容器已被先删的节点在树里找不到父列表 → 自然跳过（不重复计数）
            var list = FindParentList(node, _steps, out var idx);
            if (list is null) continue;
            list.RemoveAt(idx);
            deleted++;
        }
        _selectedVm = null;
        _anchorVm = null;
        RefreshTree();
        RefreshUI();
        TxtStatus.Text = nodes.Count == 1 ? $"已删除 {desc}" : $"已删除 {deleted} 个步骤（Shift 多选）";
    }

    private void MenuMoveUp_Click(object sender, RoutedEventArgs e) => MoveSelected(-1);
    private void MenuMoveDown_Click(object sender, RoutedEventArgs e) => MoveSelected(1);

    private void MoveSelected(int delta)
    {
        if (_selectedVm is null) return;
        var node = _selectedVm.Node;
        if (node.Kind == StepKinds.ConditionBranch)
        {
            TxtStatus.Text = "条件分支行顺序由条件结构固定——请右键条件结构打开编辑弹窗，用＋/−调整分支";
            return;
        }
        var before = CloneSteps(_steps); // 撤销快照：移动成功才入栈（失败/到头不入栈）
        if (!StepTreeOps.Move(_steps, node, delta)) return;
        PushUndo(before);
        RefreshTree();
        RestoreSelection(node); // ↑↓ 连续移动不丢选中
    }

    /// <summary>RefreshTree 重建后恢复某节点的选中并滚到可视区。</summary>
    private void RestoreSelection(StepNode node)
    {
        if (!_vmById.TryGetValue(node.Id, out var vm)) return;
        _selectedVm = vm;
        try
        {
            TvSteps.UpdateLayout();
            if (FindItemContainer(TvSteps, vm) is { } tvi)
            {
                tvi.IsSelected = true;
                tvi.BringIntoView();
            }
        }
        catch { /* 容器未生成（虚拟化）时忽略 */ }
    }

    /// <summary>把选中（或多选）步骤移入各自上方最近的循环/触发器容器（右键与 Tab 键共用；保持原有顺序）。</summary>
    private void MenuMoveIntoContainer_Click(object sender, RoutedEventArgs e) => MoveNodesIntoContainer(MultiOrSingleNodes());

    /// <summary>参与批量操作的目标节点：Shift 多选优先，否则当前单选。</summary>
    private List<StepNode> MultiOrSingleNodes()
    {
        var multi = FlattenVms(TvSteps.ItemsSource as List<StepVm>)
            .Where(vm => vm.IsMultiSelected)
            .Select(vm => vm.Node)
            .ToList();
        if (multi.Count > 0) return multi;
        return _selectedVm is not null ? new List<StepNode> { _selectedVm.Node } : new List<StepNode>();
    }

    /// <summary>逐个把节点移入其父列表上方最近的循环/触发器容器（按列表顺序处理保持进入容器的先后）。</summary>
    private void MoveNodesIntoContainer(List<StepNode> nodes)
    {
        if (nodes.Count == 0) return;
        var before = CloneSteps(_steps); // 撤销快照：有实际移动才入栈（全被拒不入栈）
        int moved = 0, blocked = 0, fastSwitched = 0;
        foreach (var node in nodes)
        {
            var wasFast = node.ScreenshotFastMode;
            if (StepTreeOps.MoveIntoNearestContainer(_steps, node))
            {
                moved++;
                if (node.ScreenshotFastMode && !wasFast) fastSwitched++;
            }
            else blocked++;
        }
        if (moved == 0) return; // 无实际变化不入栈（快照留作下次用没意义，丢弃）
        PushUndo(before);
        RefreshTree();
        TxtStatus.Text = moved > 0
            ? $"已把 {moved} 个步骤移入上方容器{(blocked > 0 ? $"（{blocked} 个无上方容器/不可移）" : "")}{(fastSwitched > 0 ? $"（{fastSwitched} 个截图步已切快速模式）" : "")}（Tab/→=移入，Shift+Tab/←=移出，多选生效）"
            : "上方没有循环/条件判断/并行组/触发器容器";
    }

    /// <summary>把选中（或多选）步骤移出各自父容器，插到容器之后（"移入上方容器"的反向操作）。</summary>
    private void MenuMoveOutContainer_Click(object sender, RoutedEventArgs e) => MoveNodesOutOfContainer(MultiOrSingleNodes());

    private void MoveNodesOutOfContainer(List<StepNode> nodes)
    {
        if (nodes.Count == 0) return;
        var before = CloneSteps(_steps); // 撤销快照：有实际移动才入栈（全被拒不入栈）
        int moved = 0, blocked = 0;
        foreach (var node in nodes)
        {
            if (StepTreeOps.MoveOutOfContainer(_steps, node)) moved++;
            else blocked++;
        }
        if (moved == 0) return; // 无实际变化不入栈
        PushUndo(before);
        RefreshTree();
        TxtStatus.Text = moved > 0
            ? $"已把 {moved} 个步骤移出上层容器（插到容器之后）{(blocked > 0 ? $"（{blocked} 个已在根级，无需移出）" : "")}（Shift+Tab/←=移出）"
            : "选中步骤不在容器内（根级无需移出）";
    }

    private void MenuToggleEnabled_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedVm is null) return;
        PushUndo();
        _selectedVm.Node.IsEnabled = !_selectedVm.Node.IsEnabled;
        RefreshTree();
        TxtStatus.Text = _selectedVm.Node.IsEnabled
            ? $"已启用 {_selectedVm.Node.DisplayText}"
            : $"已禁用（⏸）{_selectedVm.Node.DisplayText} — 回放时跳过";
    }
}

/// <summary>简易文本输入弹窗（任务命名等；代码构造，无需 XAML）。</summary>
public static class PromptDialog
{
    public static string? Show(string title, string label, string defaultValue = "")
    {
        var input = new TextBox { Text = defaultValue, Padding = new Thickness(4) };
        string? result = null;
        var win = new Window
        {
            Title = title,
            Width = 380,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
            ShowInTaskbar = false,
            Content = new StackPanel { Margin = new Thickness(12), Children =
            {
                new TextBlock { Text = label, FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 6) },
                input,
                new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    HorizontalAlignment = HorizontalAlignment.Right,
                    Margin = new Thickness(0, 10, 0, 0),
                    Children =
                    {
                        new System.Windows.Controls.Button { Content = "确定", Width = 70, Padding = new Thickness(0, 4, 0, 4), IsDefault = true },
                        new System.Windows.Controls.Button { Content = "取消", Width = 70, Padding = new Thickness(0, 4, 0, 4), Margin = new Thickness(8, 0, 0, 0), IsCancel = true },
                    },
                },
            }},
        };
        // 简易事件接线（代码构造按钮无 Click 处理器）：Enter=确定 Esc=取消 + 按钮行为
        var okBtn = ((StackPanel)win.Content).Children.OfType<StackPanel>().First()
            .Children.OfType<System.Windows.Controls.Button>().First(b => b.Content is "确定");
        var cancelBtn = ((StackPanel)win.Content).Children.OfType<StackPanel>().First()
            .Children.OfType<System.Windows.Controls.Button>().First(b => b.Content is "取消");
        okBtn.Click += (_, _) => { result = input.Text; win.Close(); };
        cancelBtn.Click += (_, _) => win.Close();
        win.ShowDialog();
        return result;
    }
}
