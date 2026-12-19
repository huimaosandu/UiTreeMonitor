using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using AccessibilityInsights.SharedUx.Enums;
using AccessibilityInsights.SharedUx.Highlighting;
using Axe.Windows.Actions;
using Axe.Windows.Core.Bases;
using Axe.Windows.Desktop.UIAutomation;
using UiTreeMonitor.Core.Filters;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Sampler;
using UiTreeMonitor.Core.Targeting;
using UiTreeMonitor.Core.Tasks;
using UiTreeMonitor.Core.Uia;
using UiTreeMonitor.Export;
using UiTreeMonitor.Persistence;
using UiTreeMonitor.Scheduler;
using TaskScheduler = UiTreeMonitor.Scheduler.TaskScheduler;
using UiTreeMonitor.App.Controls;

namespace UiTreeMonitor.App;

/// <summary>bool → Visibility 转换器（XAML 绑定用）</summary>
public sealed class BoolToVisibilityConverter : System.Windows.Data.IValueConverter
{
    public static readonly BoolToVisibilityConverter Default = new();
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? Visibility.Visible : Visibility.Collapsed;
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is Visibility.Visible;
}

/// <summary>任务列表项 VM。</summary>
public sealed class TaskListItem : INotifyPropertyChanged
{
    public required MonitorTaskConfig Config { get; init; }
    public string Name => Config.Name;

    private string _state = "Idle";
    public string State
    {
        get => _state;
        set { _state = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(State))); }
    }

    private int _sampleCount;
    public int SampleCount
    {
        get => _sampleCount;
        set { _sampleCount = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SampleCount))); }
    }

    public string TargetText => Config.Target.ToString() ?? "";
    
    /// <summary>监控目标属性名（如 ValuePattern.Value、Name 等）</summary>
    public string MonitorProperty { get; init; } = "";
    
    /// <summary>目标进程名</summary>
    public string TargetProcessName { get; init; } = "";
    
    /// <summary>采集间隔（毫秒）——可写：同步组启动时统一覆盖并刷新显示</summary>
    private int _intervalMs = 1000;
    public int IntervalMs
    {
        get => _intervalMs;
        set { _intervalMs = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IntervalMs))); }
    }

    /// <summary>监控时长（秒），0=无限——可写：同步组启动时统一覆盖并刷新显示</summary>
    private int _durationSec = 0;
    public int DurationSec
    {
        get => _durationSec;
        set { _durationSec = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(DurationSec))); }
    }
    
    /// <summary>当前采样的实时值（定时刷新显示）</summary>
    private string _currentValue = "-";
    public string CurrentValue 
    { 
        get => _currentValue; 
        set { _currentValue = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(CurrentValue))); }
    }
    
    /// <summary>上次采样时间</summary>
    private string _lastSampleTime = "";
    public string LastSampleTime
    {
        get => _lastSampleTime;
        set { _lastSampleTime = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(LastSampleTime))); }
    }

    // ==== 同步组标识（同组同色：组列色点+标签、行背景淡色；单独启动任务时清除=脱离组） ====
    private string? _syncGroupTag; // "同步器N"（null=不属于任何组）
    public string? SyncGroupTag
    {
        get => _syncGroupTag;
        set { _syncGroupTag = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SyncGroupTag))); }
    }

    private System.Windows.Media.Brush? _syncGroupDotBrush; // 组色（色点用，实色）
    public System.Windows.Media.Brush? SyncGroupDotBrush
    {
        get => _syncGroupDotBrush;
        set { _syncGroupDotBrush = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SyncGroupDotBrush))); }
    }

    private System.Windows.Media.Brush? _syncGroupRowBrush; // 组色浅版（行背景用，~16% 透明）
    public System.Windows.Media.Brush? SyncGroupRowBrush
    {
        get => _syncGroupRowBrush;
        set { _syncGroupRowBrush = value; PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(SyncGroupRowBrush))); }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TreeNodeViewModel> _treeRoots = new();
    private readonly ObservableCollection<TaskListItem> _taskItems = new();
    private readonly ConcurrentQueue<MouseCaptureResult> _captureQueue = new();
    private readonly TaskScheduler _scheduler = new(workerExe: null);
    private readonly TaskConfigStore _configStore;
    private readonly SampleBatchSaver _saver;      // 批量落盘器（内存缓冲+后台写盘，不影响采集速率）
    private readonly ReportExporter _exporter;
    private readonly MouseCapture _mouseCapture = new(pollMs: 120);

    private TreeSnapshot? _currentTree;
    private Dictionary<int, TreeNodeViewModel> _nodeLookup = new();
    private TargetWindowInfo? _currentTarget;
    private DispatcherTimer? _drainTimer;
    private bool _capturing;
    private bool _silentCapturing; // 静默捕获模式（录制用：鼠标跟踪+树高亮+Details刷新，无捕获框/烧杯）
    private MouseCaptureResult? _lastHoverResult; // 当前悬停选中的元素（烧杯按钮回调用）
    private bool _screenshotPicking;  // 截图目标拾取中（蓝框右上角已临时切换为剪刀）：烧杯回调走截图分叉
    private bool _screenshotPickSolo; // 截图拾取由右键插入发起且为此单独启动了静默捕获：完成后停止并恢复烧杯图标
    private bool _triggerPicking;     // 触发器目标拾取中（右键"插入触发器"显式发起）：烧杯回调走触发器分叉
                                      // （监控采样步骤=录制中裸烧杯的默认语义，无需拾取标志）
    private TreeNodeViewModel? _selectedNode; // 当前树选中节点（Details 面板联动）

    // ========== 结构树关键词检索 ==========
    private readonly List<TreeNodeViewModel> _searchMatches = new(); // 当前命中的节点（按 Id 升序）
    private int _searchIndex = -1;                                    // 当前定位到第几个命中
    private DispatcherTimer? _searchTimer;                            // 输入防抖（200ms）

    // ========== 捕获→树定位 ==========
    private DateTime _lastAutoRecaptureAt = DateTime.MinValue;         // 定位失败自动重抓树的节流时间
    private bool _selectionFromCapture;                                // 本次选中由捕获触发（Details/Actions 不被覆盖）
    private object? _rightClickedItem; // 右键点击的属性/Pattern 项（ContextMenu 回调用）
    private bool _detailsLocked; // 烧杯按钮点击后锁定 Details 不再刷新
    // Details 面板当前显示元素的定位约束（右键添加监控时作目标元素，两条路径都会更新：
    // 树选中节点 / 鼠标捕获悬停元素；_selectedNode 为 null 时兜底用它）
    private string? _detailsElemName;
    private string? _detailsElemControlType;
    private string? _detailsElemAutomationId;
    // 悬停元素的屏幕矩形（"L,T,R,B"，UIA 物理像素）：创建任务时优先按矩形在树中定位算 ElementPath
    // （矩形稳定唯一——Name 是实时变化值、AutomationId 常缺失/重复，属性匹配算不出路径导致任务失捕）
    private string? _detailsElemBoundingRect;

    // Details 面板当前元素的原始 A11yElement（Actions 执行用：需实时 Pattern 引用，快照无此能力）
    private Axe.Windows.Core.Bases.A11yElement? _detailsA11yElement;
    // Details/Properties/Patterns 当前显示的是哪个进程的元素（切软件时用来判断"面板还是旧软件的残留"）
    private int _detailsPid;

    private static readonly string AppDataDir =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".ui-tree-monitor");
    private static readonly string TaskConfigDir = Path.Combine(AppDataDir, "tasks");
    private static readonly string SettingsFilePath = Path.Combine(AppDataDir, "settings.json");

    /// <summary>全局设置（截取字符等），构造时加载、设置弹窗保存。</summary>
    private AppSettings _settings = new();

    /// <summary>数据保存根目录（需求：默认 D:\uitreemonitor，不存在则新建；实际数据写入 当日日期 子目录）。</summary>
    private static readonly string DataRootDir = @"D:\uitreemonitor";

    /// <summary>当日数据子目录（启动时创建；跨天后由 saver/导出器按当天日期滚动）。</summary>
    private static string TodayDataDir => Path.Combine(DataRootDir, DateTime.Now.ToString("yyyyMMdd"));

    // ========== 日志（AppLog：源码运行写工程根\logs，发布版写 exe\logs；UI层 + 采集层统一写入同一文件） ==========
    private static void Log(string msg) => UiTreeMonitor.Core.AppLog.Write("UI", msg);

    // ========== 录制任务（脚本回放任务列表；步骤树含循环/延时/定时/触发器） ==========

    /// <summary>录制任务列表行（绑定 RecTaskList；Runner 为空=未启动）。</summary>
    public sealed class RecTaskEntry
    {
        public required string Name { get; init; }
        public required Core.Models.RecordingTask Task { get; init; }
        public string SourceFile { get; init; } = "";
        public Core.Tasks.RecordingTaskRunner? Runner { get; set; }
        public string StateText { get; set; } = "未启动";
        public string CurrentStep { get; set; } = "";
        public string Progress { get; set; } = "-";
        public int StepCount { get; init; }
        public string StartedText { get; set; } = "";
    }

    private readonly System.Collections.ObjectModel.ObservableCollection<RecTaskEntry> _recTaskEntries = new();
    private DispatcherTimer? _recTaskTimer;

    private void InitRecordingTaskList()
    {
        RecTaskList.ItemsSource = _recTaskEntries;
        _recTaskTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _recTaskTimer.Tick += (_, _) => RefreshRecTaskStates();
        _recTaskTimer.Start();
    }

    private void RefreshRecTaskStates()
    {
        foreach (var entry in _recTaskEntries)
        {
            if (entry.Runner is null) continue;
            var s = entry.Runner.Snapshot;
            entry.StateText = s.State switch
            {
                Core.Tasks.RecTaskRunState.Running => "运行中",
                Core.Tasks.RecTaskRunState.WaitingTimer => "等定时",
                Core.Tasks.RecTaskRunState.WaitingTrigger => "等触发",
                Core.Tasks.RecTaskRunState.Completed => "已完成",
                Core.Tasks.RecTaskRunState.Failed => "失败",
                Core.Tasks.RecTaskRunState.Cancelled => "已停止",
                _ => entry.StateText,
            };
            entry.CurrentStep = s.CurrentStep;
            entry.Progress = $"{s.CurrentIndex + 1}/{s.TotalSteps}";
            if (s.StartedAt != default && entry.StartedText == "") entry.StartedText = s.StartedAt.ToString("HH:mm:ss");
        }
        RecTaskList.Items.Refresh();
    }

    private void BtnAddRecTask_Click(object sender, RoutedEventArgs e)
    {
        var dir = System.IO.Path.Combine(AppContext.BaseDirectory, "RecordingTasks");
        System.IO.Directory.CreateDirectory(dir);
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "录制任务 JSON|*.json",
            InitialDirectory = dir,
        };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var task = Core.Models.RecordingTask.FromJson(System.IO.File.ReadAllText(dlg.FileName));
            if (task is null || task.Steps.Count == 0)
            { MessageBox.Show(this, "无效的录制任务文件（无步骤）", "添加失败"); return; }
            if (_recTaskEntries.Any(x => x.Task.Id == task.Id || x.Name == task.Name))
            { MessageBox.Show(this, $"任务 '{task.Name}' 已在列表中", "添加失败"); return; }
            _recTaskEntries.Add(new RecTaskEntry { Name = task.Name, Task = task, SourceFile = dlg.FileName, StepCount = task.Steps.Count });
            TxtStatus.Text = $"已添加录制任务 '{task.Name}'（{task.Steps.Count} 个顶层步骤）— 右键启动";
        }
        catch (Exception ex) { MessageBox.Show(this, $"读取任务失败: {ex.Message}", "添加失败"); }
    }

    private void RecTaskList_MouseRightButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // ListView 右键不自动选中：命中测试选中所在行，菜单项按 SelectedItem/选中行工作
        var item = ItemsControl.ContainerFromElement(RecTaskList, e.OriginalSource as DependencyObject) as ListViewItem;
        if (item is not null) item.IsSelected = true;
    }

    private void RecTaskContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        var running = RecTaskList.SelectedItem is RecTaskEntry sel && sel.Runner is not null
            && sel.Runner.Snapshot.State is Core.Tasks.RecTaskRunState.Running
                or Core.Tasks.RecTaskRunState.WaitingTimer
                or Core.Tasks.RecTaskRunState.WaitingTrigger;
        MenuRecTaskStart.IsEnabled = !running;
        MenuRecTaskStop.IsEnabled = running;
    }

    private void MenuRecTaskStart_Click(object sender, RoutedEventArgs e)
    {
        if (RecTaskList.SelectedItem is not RecTaskEntry entry)
        {
            // ★ 不再静默：右键空白处打开的菜单没有选中行，必须告诉用户为什么没动静
            TxtStatus.Text = "启动录制任务：请先右键单击任务行选中它（空白处右键只有“添加任务”）";
            return;
        }
        // ★ 跑完的任务（完成/失败/停止）Runner 还挂在 entry 上：直接复用会永远"已在运行"，
        //   必须允许终态重启——清理旧 Runner 起新的（再跑一次是常规操作）
        if (entry.Runner is not null
            && entry.Runner.Snapshot.State is not (Core.Tasks.RecTaskRunState.Completed
                or Core.Tasks.RecTaskRunState.Failed or Core.Tasks.RecTaskRunState.Cancelled))
        {
            TxtStatus.Text = $"任务 '{entry.Name}' 已在运行（状态：{entry.StateText}）";
            return;
        }
        entry.Runner?.Dispose();
        // 元素解析复用录制面板注入的 resolver（spec → A11yElement，回放线程 STA 调用）
        var resolver = RecordingPanel.ResolveElement ?? (_ => (Axe.Windows.Core.Bases.A11yElement?)null);
        var runner = new Core.Tasks.RecordingTaskRunner(entry.Task, resolver, BuildPlaybackUi(taskName: entry.Name));
        runner.StateChanged += snap => Dispatcher.BeginInvoke(() =>
        {
            RefreshRecTaskStates();
            // ★ 失败要顶到状态栏：只写任务行的话用户一眼看不到"为什么没反应"
            if (snap.State == Core.Tasks.RecTaskRunState.Failed && snap.LastError is { Length: > 0 } err)
                TxtStatus.Text = $"✗ 录制任务 '{entry.Name}' 失败：{Trunc(err, 160)}";
            else if (snap.State == Core.Tasks.RecTaskRunState.Completed)
                TxtStatus.Text = $"✓ 录制任务 '{entry.Name}' 完成";
        });
        entry.Runner = runner;
        entry.StartedText = "";
        entry.StateText = "运行中";
        runner.Start();
        TxtStatus.Text = $"▶ 录制任务 '{entry.Name}' 已启动";
        Log($"RecTask started: '{entry.Name}' ({entry.StepCount} steps)");
    }

    private void MenuRecTaskStop_Click(object sender, RoutedEventArgs e)
    {
        if (RecTaskList.SelectedItem is not RecTaskEntry entry || entry.Runner is null)
        {
            TxtStatus.Text = "停止录制任务：请先右键单击任务行选中它，且任务已启动";
            return;
        }
        entry.Runner.Stop();
        TxtStatus.Text = $"■ 录制任务 '{entry.Name}' 停止中…";
    }

    private void RecTaskList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 双击任务行 → 录制回放页编辑任务（步骤树右键插节点/上下移/删除 + 保存）
        if (RecTaskList.SelectedItem is not RecTaskEntry entry)
        {
            TxtStatus.Text = "编辑录制任务：请先单击任务行选中，再双击进入录制回放页";
            return;
        }
        // ★ 运行中不进编辑：Runner 正遍历 entry.Task，编辑本身动的是从文件重新载入的副本（不竞争），
        //   但保存后列表里的 entry.Task 就成了旧版——重启任务会静默跑旧步骤，这个坑直接关死
        if (entry.Runner is not null
            && entry.Runner.Snapshot.State is Core.Tasks.RecTaskRunState.Running
                or Core.Tasks.RecTaskRunState.WaitingTimer
                or Core.Tasks.RecTaskRunState.WaitingTrigger)
        {
            TxtStatus.Text = $"任务 '{entry.Name}' 运行中：先停止再双击编辑（保存后列表才是新版）";
            return;
        }
        // 先载入成功再切页：载入失败（文件丢失/损坏）不把用户丢进空面板
        if (RecordingPanel.OpenTaskFile(entry.SourceFile))
        {
            MainTabs.SelectedItem = TabRecording;
            TxtStatus.Text = $"编辑任务 '{entry.Name}'：改完点「保存当前任务」（写回 RecordingTasks\\）— 启动前请先移除再重新添加以刷新列表";
        }
    }

    // ==== 截图步骤的屏幕高亮框（回放线程经 Dispatcher 调用；on=false 关闭） ====

    private ScreenHighlightWindow? _screenHighlight;

    private void ShowScreenHighlight(System.Drawing.Rectangle r, bool on)
    {
        if (!on)
        {
            _screenHighlight?.Close();
            _screenHighlight = null;
            return;
        }
        _screenHighlight?.Close(); // 上一次没关干净（异常路径）先兜底
        _screenHighlight = new ScreenHighlightWindow(r);
    }

    // ==== 通知/弹窗步骤的 UI 通道（回放 STA 线程触发，这里负责调度回主线程） ====

    /// <summary>右下角弹 Windows 式通知（autoCloseSec 秒自动关闭，0=常驻点击才关；默认 4 秒，点击关闭，多条堆叠）。</summary>
    private void ShowNotify(string title, string text, int autoCloseSec = 4) => ToastWindow.Show(title, text, autoCloseSec);

    /// <summary>回放 UI 交互通道：主线程实现 + Dispatcher 调度（通知发后即忘，弹窗同步等应答）。</summary>
    private Core.Tasks.PlaybackUi BuildPlaybackUi(string taskName) => new()
    {
        ScreenHighlight = ShowScreenHighlight,
        Notify = (t, x, sec) => Dispatcher.BeginInvoke(() => ShowNotify(string.IsNullOrEmpty(t) ? taskName : t, x, sec)),
        Prompt = n => Dispatcher.Invoke(() =>
        {
            var dlg = new PromptStepDialog(n, taskName) { Owner = this };
            dlg.ShowDialog();
            return dlg.Answer;
        }),
    };

    private void MenuRecTaskStatus_Click(object sender, RoutedEventArgs e)
    {
        if (RecTaskList.SelectedItem is not RecTaskEntry entry) return;
        var s = entry.Runner?.Snapshot;
        var text = s is null
            ? $"任务：{entry.Name}\n状态：未启动\n步骤数：{entry.StepCount}\n来源：{entry.SourceFile}"
            : $"任务：{entry.Name}\n状态：{s.State}\n当前步骤：{s.CurrentStep}\n进度：{s.CurrentIndex + 1}/{s.TotalSteps}" +
              $"\n循环轮次：{s.LoopRound}\n开始：{s.StartedAt:HH:mm:ss}" +
              (s.EndedAt is not null ? $"\n结束：{s.EndedAt.Value:HH:mm:ss}" : "") +
              (s.LastError is not null ? $"\n错误：{s.LastError}" : "");
        MessageBox.Show(this, text, "录制任务状态");
    }

    private void MenuRecTaskRemove_Click(object sender, RoutedEventArgs e)
    {
        if (RecTaskList.SelectedItem is not RecTaskEntry entry) return;
        entry.Runner?.Stop();
        entry.Runner?.Dispose();
        _recTaskEntries.Remove(entry);
        TxtStatus.Text = $"已从列表移除录制任务 '{entry.Name}'（JSON 文件保留）";
    }

    public MainWindow()
    {
        InitializeComponent();
        
        // ★ 初始化 DesktopElementContext（ListenAction.CreateInstance 的前置条件）
        //   若未初始化，自动录制模式启动 EventListenerCore 时会抛 NullReferenceException
        InitDesktopElementContext();
        
        _settings = AppSettings.Load(SettingsFilePath);
        _configStore = new TaskConfigStore(TaskConfigDir);
        _saver = new SampleBatchSaver(DataRootDir);
        _saver.Start();
        _exporter = new ReportExporter(DataRootDir);
        Directory.CreateDirectory(TodayDataDir); // 启动即创建当日数据目录

        TreeView.ItemsSource = _treeRoots;
        TaskList.ItemsSource = _taskItems;

        // 录制回放面板：注入元素解析回调（ElementPath → 实时 A11yElement，需 STA 线程抓树）
        RecordingPanel.ResolveElement = ResolveElementForPlayback;
        // 截图步骤高亮：回放线程经主线程 Dispatcher 显示/关闭屏幕空心框
        RecordingPanel.ShowScreenHighlight = ShowScreenHighlight;
        // 通知/弹窗步骤：右下角通知 + 模态用户应答（均调度回主线程）
        RecordingPanel.ShowNotify = ShowNotify;
        RecordingPanel.ShowPrompt = node =>
        {
            var dlg = new PromptStepDialog(node, "") { Owner = Application.Current?.MainWindow };
            dlg.ShowDialog();
            return dlg.Answer;
        };
        RecordingPanel.GetTargetElementUniqueId = () =>
            _detailsA11yElement is not null ? (int?)_detailsA11yElement.UniqueId : null;
        // ★ 注入当前元素引用回调（RecordingPanel 用它判断是否有目标元素，不再直接访问 MainWindow 私有字段）
        RecordingPanel.GetCurrentA11yElement = () => _detailsA11yElement;
        // ★ 注入目标窗口信息（自动录制：监听挂到目标窗口子树 + 按进程过滤，不再全桌面监听）
        RecordingPanel.GetTargetWindowInfo = () => _currentTarget;
        // ★ 注入录制捕获选项（设置持久化：uia=UIA 语义事件默认 / input=鼠标键盘动作，含双击/滚轮细项）
        RecordingPanel.GetCaptureOptions = () => new Core.Uia.CaptureOptions(
            _settings.RecordMode,
            _settings.RecordMouseLeft, _settings.RecordMouseRight,
            _settings.RecordKeyboard,
            _settings.RecordMouseDouble, _settings.RecordMouseWheel);
        // ★ 注入触发器目标捕获通道（右键"插入触发器"用）：启动/停止随鼠标捕获（蓝框+烧杯）
        RecordingPanel.StartTriggerCapture = () =>
        {
            if (_capturing) return false;      // 正常"随鼠标捕获"占用中（其烧杯走添加监控路径）
            if (!_silentCapturing) StartSilentCapture();
            // 触发器拾取覆盖截图拾取（两者共用蓝框右上角按钮，后发起者优先）：退出截图模式并恢复烧杯
            if (_screenshotPicking)
            {
                _screenshotPicking = false;
                _screenshotPickSolo = false;
                try { HollowHighlightDriver.GetDefaultInstance().SetSnapshotIcon("\uF3A6"); } catch { /* 忽略 */ }
            }
            // ★ 工单②：录制中裸点烧杯默认=监控采样步骤，触发器改为仅右键显式入口（优先级：截图>触发器>监控）
            _triggerPicking = true;
            return true;
        };
        RecordingPanel.StopTriggerCapture = StopSilentCapture;
        // ★ 注入截图目标捕获通道（右键"插入截图步骤"用）：蓝框右上角烧杯临时切换为剪刀
        //   （✂ U+2702 用系统字体 Segoe UI Symbol 绘制——Fabric 私有字体无剪刀字形）
        RecordingPanel.StartScreenshotCapture = () =>
        {
            if (_capturing) return false;      // 正常"随鼠标捕获"占用中（其烧杯走添加监控路径）
            var solo = !_silentCapturing;       // 录制中静默捕获本就在跑（复用，完成后不停）；否则为截图单独启动
            if (solo) StartSilentCapture();
            _screenshotPicking = true;
            _screenshotPickSolo = solo;
            try { HollowHighlightDriver.GetDefaultInstance().SetSnapshotIcon("\u2702", "Segoe UI Symbol"); }
            catch { /* 图标切换失败不影响捕获 */ }
            return true;
        };
        RecordingPanel.StopScreenshotCapture = () =>
        {
            var solo = _screenshotPickSolo;
            _screenshotPicking = false;
            _screenshotPickSolo = false;
            try { HollowHighlightDriver.GetDefaultInstance().SetSnapshotIcon("\uF3A6"); } catch { /* 忽略 */ }
            if (solo) StopSilentCapture();     // 仅为截图启动的捕获（非录制中）用完即停
        };
        // ★ 注入监控采样步骤捕获通道（右键"插入监控采样"用）：与触发器共用蓝框烧杯——
        //   录制中裸点烧杯默认=监控采样步骤（工单②"同根同源"），触发器改为仅右键显式入口
        RecordingPanel.StartMonitorCapture = () =>
        {
            if (_capturing) return false;      // 正常"随鼠标捕获"占用中（其烧杯走添加监控路径）
            if (!_silentCapturing) StartSilentCapture();
            // 后发起者优先（共用蓝框烧杯）：退出触发器/截图拾取并还原烧杯图标
            _triggerPicking = false;
            if (_screenshotPicking)
            {
                _screenshotPicking = false;
                _screenshotPickSolo = false;
                try { HollowHighlightDriver.GetDefaultInstance().SetSnapshotIcon(""); } catch { /* 忽略 */ }
            }
            return true;
        };
        RecordingPanel.StopMonitorCapture = () =>
        {
            StopSilentCapture();               // 右键插入且未录制时用完即停（录制中 solo=false 不会走到这）
        };
        // ★ 注入监控采样步骤回放执行通道：注册真实监控任务（同"添加监控任务"管线）→ 等到期 → 返回摘要
        RecordingPanel.MonitorStepRun = RunMonitorStepTask;
        RecordingPanel.GetExtractMarker = () => _settings.ExtractMarker;
        RecordingPanel.RecordingStateChanged += (recording) =>
        {
            var isAuto = ((System.Windows.Controls.RadioButton)RecordingPanel.RbModeAuto).IsChecked == true;
            var modeText = isAuto ? "(自动模式)" : "(手动模式)";
            TxtStatus.Text = recording ? $"● 操作录制…{modeText}" : "录制已停止";

            // 录制模式：自动启动/停止静默捕获（鼠标跟踪+树高亮，无捕获框）
            if (recording)
                StartSilentCapture();
            else
                StopSilentCapture();
        };

        RefreshWindows();
        LoadSavedTasks();
        InitRecordingTaskList(); // 任务管理 tab：录制任务列表 + 500ms 状态刷新

        _drainTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _drainTimer.Tick += (_, _) => DrainCaptureQueue();
        _drainTimer.Start();

        Closed += (_, _) =>
        {
            _mouseCapture.Stop();
            HollowHighlightDriver.ClearAllHighlighters(); // 原版退出时清理全部高亮器
            _scheduler.Dispose();
            _saver.Dispose(); // 退出前写出全部剩余采样数据
            // 录制任务：停止全部运行中的回放
            foreach (var entry in _recTaskEntries)
            {
                try { entry.Runner?.Stop(); entry.Runner?.Dispose(); } catch { }
            }
            // 兜底：个别环境存在残留前台线程（COM RPC 等）会悬挂进程，
            // 上述清理已同步完成后强制退出，确保点击叉号后进程一定结束
            Application.Current.Shutdown();
            Environment.Exit(0);
        };
    }

    /// <summary>点叉号关闭：仍有任务在采集时提示用户先停止（可取消关闭）。</summary>
    protected override void OnClosing(CancelEventArgs e)
    {
        var running = _taskItems.Where(t => string.Equals(t.State, "Running", StringComparison.OrdinalIgnoreCase)).ToList();
        if (running.Count > 0)
        {
            var answer = MessageBox.Show(this,
                $"有 {running.Count} 个任务正在采集中。\n关闭软件前是否先停止全部采集任务？\n（已采集数据会自动落盘 CSV）",
                "采集进行中", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel)
            {
                e.Cancel = true; // 取消关闭，继续采集
                return;
            }
            if (answer == MessageBoxResult.Yes)
            {
                _scheduler.RequestStopAll();
                foreach (var t in running) t.State = "Stopped";
                TxtStatus.Text = $"已停止全部采集任务（{running.Count} 个），正在退出…";
            }
            // 否：直接关闭（Closed 清理中 Dispose 会停线程并落盘剩余数据）
        }
        base.OnClosing(e);
    }

    // ========== 窗口 ==========
    private void RefreshWindows()
    {
        var windows = WindowEnumerator.EnumerateWindows();
        WindowCombo.ItemsSource = windows;
        WindowCombo.DisplayMemberPath = null;
        WindowCombo.SelectedIndex = windows.Count > 0 ? 0 : -1;
    }

    private void BtnRefreshWindows_Click(object sender, RoutedEventArgs e) => RefreshWindows();

    // ========== 抓树 ==========
    private void BtnCaptureTree_Click(object sender, RoutedEventArgs e)
    {
        if (WindowCombo.SelectedItem is not TargetWindow w)
        {
            TxtStatus.Text = "请先选择目标窗口";
            return;
        }
        CaptureTree(new TargetWindowInfo(w.ProcessId, w.Handle, w.ProcessName, w.Title), force: true);
    }

    /// <summary>鼠标是否仍停在捕获的那个元素矩形内（抓树是异步的，回来时用户可能已经移走）。</summary>
    private static bool CursorStillOn(MouseCaptureResult cap)
    {
        if (cap.BoundingRectangle is not { } r || r.Width <= 0 || r.Height <= 0) return true; // 没有矩形就不拦
        var pt = WindowEnumerator.GetCursorPosition();
        if (pt is null) return true;
        var (x, y) = pt.Value;
        return x >= r.Left && x <= r.Right && y >= r.Top && y <= r.Bottom;
    }

    // 抓树串行化：切应用时多个捕获结果会各自触发抓树，并发抓出来的树互相覆盖，
    // 表现就是"第一次反应不过来、要试一两次"。同一时刻只抓一棵，后来的请求排队（只保留最新）。
    private int? _loadingTreeFor;
    private TargetWindowInfo? _pendingTreeTarget;

    private void CaptureTree(TargetWindowInfo target, bool force = false)
    {
        if (_loadingTreeFor == target.ProcessId) return; // 同一进程已在抓，忽略
        if (_loadingTreeFor is not null)
        {
            _pendingTreeTarget = target;                 // 正在抓别的进程：记下最新请求，抓完再抓
            return;
        }
        _loadingTreeFor = target.ProcessId;

        TxtStatus.Text = $"正在抓取 {target.ProcessName} 的结构树…";
        _currentTarget = target;

        var thread = new Thread(() =>
        {
            TreeSnapshot? snap = null;
            try
            {
                // 快速路径：raw UIA walker（190 节点 ~120ms；Axe 包装版要 ~2s）
                snap = new TreeSampler().CaptureWindowFast(target);
            }
            catch (Exception ex)
            {
                Dispatcher.Invoke(() =>
                {
                    TxtStatus.Text = $"抓取失败: {ex.Message}";
                    _loadingTreeFor = null;
                    RunPendingTree();
                });
                return;
            }
            Dispatcher.Invoke(() =>
            {
                ApplyTree(snap);
                _loadingTreeFor = null;
                RunPendingTree();
            });
        })
        { IsBackground = true };
        thread.SetApartmentState(System.Threading.ApartmentState.STA);
        thread.Start();
    }

    /// <summary>抓完一棵后处理排队中的目标。注意不对 _pendingTreeTarget 再 force（它本身就是新目标）。</summary>
    private void RunPendingTree()
    {
        var pending = _pendingTreeTarget;
        _pendingTreeTarget = null;
        if (pending is not null) CaptureTree(pending, force: true);
    }

    private void ApplyTree(TreeSnapshot? snap)
    {
        if (snap is null || snap.NodeCount == 0)
        {
            TxtStatus.Text = "未获取到结构树（窗口可能不支持 UIA）";
            return;
        }
        _currentTree = snap;
        _nodeLookup = new Dictionary<int, TreeNodeViewModel>();
        // 树换了：旧命中对象已失效，检索结果必须重算
        _searchMatches.Clear();
        _searchIndex = -1;

        // 构建树（只展开前两层）
        _treeRoots.Clear();
        var procName = snap.Target?.ProcessName;
        var root = snap.Nodes[snap.RootId];
        var rootVm = TreeNodeViewModel.FromNode(root, procName);
        _nodeLookup[rootVm.Id] = rootVm;
        _treeRoots.Add(rootVm);

        var stack = new Stack<(ElementNode, TreeNodeViewModel)>();
        stack.Push((root, rootVm));
        while (stack.Count > 0)
        {
            var (node, vm) = stack.Pop();
            foreach (var childId in node.Children)
            {
                if (!snap.Nodes.TryGetValue(childId, out var cn)) continue;
                var cvm = TreeNodeViewModel.FromNode(cn, procName);
                _nodeLookup[cvm.Id] = cvm;
                vm.Children.Add(cvm);
                stack.Push((cn, cvm));
            }
        }
        // 默认展开前两层（在 VM 上置位，容器生成时就带展开状态，无需等待布局）
        ExpandRoots(2);
        TreeView.UpdateLayout();
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background, new Action(() =>
        {
            TxtStatus.Text = $"结构树已加载：{snap.NodeCount} 个节点（{snap.Target?.ProcessName}）";
            // 检索框有内容时按新树重算（容器已生成，能正常展开定位）
            if (!string.IsNullOrWhiteSpace(TxtTreeSearch.Text)) RunSearch();
            // ★ 补定位：悬停触发的异步抓树完成时，悬停结果只产过一次（已被上一轮消费）——
            //   树加载+容器生成后对新树重新定位并展开高亮（悬停高亮功能的关键闭环）
            //   但只在鼠标仍停在该元素矩形内时才补，否则会把高亮补到用户早已离开的元素上
            if (_capturing && _lastHoverResult is { IsValid: true } hover
                && snap.Target is not null && snap.Target.ProcessId == hover.ProcessId
                && CursorStillOn(hover))
            {
                // ★ Details/Properties/Patterns 补刷：抓树是异步的，第一次悬停那条结果处理时
                //   POI context 往往已失效（取不到元素 → 面板被清成"正在识别…"），这里用
                //   最新悬停结果重取一次元素并补刷，切换软件后第一次就一定能出内容
                if (!_detailsLocked && _detailsA11yElement is null)
                {
                    var el = ReacquireHoverElement(hover);
                    if (el is not null) ApplyDetails(el, hover);
                }
                TryHighlightCaptureResult(hover);
            }
        }));
    }

    /// <summary>默认展开前 depth 层。
    /// ItemsSource 数据绑定下 TreeView.Items 里是 TreeNodeViewModel 而非 TreeViewItem，
    /// 遍历容器拿不到任何东西（原写法恒空，默认展开形同未实现）——
    /// 改为给 VM.IsExpanded 赋值，由 TreeViewItem 的 IsExpanded 双向绑定在容器生成时生效。</summary>
    private void ExpandRoots(int depth)
    {
        foreach (var root in _treeRoots)
            ExpandToDepth(root, depth);
    }

    private static void ExpandToDepth(TreeNodeViewModel? vm, int depth)
    {
        if (vm is null || depth <= 0) return;
        vm.IsExpanded = true;
        if (depth <= 1) return;
        foreach (var child in vm.Children)
            ExpandToDepth(child, depth - 1);
    }

    // ========== 鼠标捕获 ==========
    private void BtnMouseCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_capturing)
        {
            StopMouseCapture();
            return;
        }
        // 互斥：静默捕获（录制/插入触发器/插入截图）占用鼠标跟踪时不可再启动——
        // 两路并发会重复订阅结果事件且点烧杯语义错乱（日志已见重复投递 x2/x3）
        if (_silentCapturing)
        {
            TxtCaptureStatus.Text = "录制/插入捕获进行中——先停止录制或完成插入，再启动随鼠标捕获";
            return;
        }

        _capturing = true;
        _detailsLocked = false; // 开始捕获时解锁 Details 跟随刷新
        // 原版 HollowHighlightDriver：默认实例自带烧杯按钮（Highlighter 构造 hasSnapshot:true）
        var driver = HollowHighlightDriver.GetDefaultInstance();
        driver.HighlighterMode = HighlighterMode.HighlighterBeakerTooltip; // 原版 ConfigurationModel 默认模式：边框+烧杯+文字提示
        driver.SetCallBackForSnapshot(new Action(OnSnapshotAddTarget));    // 原版 Initialize.cs:165 同款接线
        driver.IsEnabled = true;

        _mouseCapture.Start();
        // 幂等订阅（先退订再订阅）：任何路径重复进入时保证结果事件只投递一次
        _mouseCapture.ResultProduced -= OnCaptureResult;
        _mouseCapture.ResultProduced += OnCaptureResult;
        BtnMouseCapture.Content = "停止捕获";
        TxtCaptureStatus.Text = "捕获中：悬停选中元素后，点蓝框右上角烧杯按钮将其添加为监测目标…";
    }

    private void StopMouseCapture()
    {
        _capturing = false;
        _mouseCapture.ResultProduced -= OnCaptureResult;
        _mouseCapture.Stop();
        HollowHighlightDriver.GetDefaultInstance().Clear();
        BtnMouseCapture.Content = "随鼠标捕获";
        TxtCaptureStatus.Text = "";
    }

    /// <summary>监控任务列表右键"添加监控任务（随鼠标捕获）"：与顶部"随鼠标捕获"按钮同一入口
    /// （空白处右键即可发起，不必移到窗口顶部）；已在捕获中则提示后忽略。</summary>
    private void MenuAddTaskByCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_capturing)
        {
            TxtStatus.Text = "已在随鼠标捕获中——悬停选中元素后点蓝框右上角烧杯确定目标";
            return;
        }
        BtnMouseCapture_Click(this, e); // 此处 _capturing=false，必走启动分支
    }

    /// <summary>启动静默捕获（录制模式/触发器目标捕获用：鼠标跟踪+树高亮+Details刷新，蓝框带烧杯按钮）。</summary>
    private void StartSilentCapture()
    {
        if (_capturing || _silentCapturing) return;
        _silentCapturing = true;
        _detailsLocked = false;
        // ★ 静默模式同样显示烧杯（原为无烧杯的 HighlighterTooltip）：录制中/插入触发器时
        //   点蓝框右上角烧杯 = 以当前悬停元素为目标创建触发器（OnSnapshotAddTarget 静默分支）
        var driver = HollowHighlightDriver.GetDefaultInstance();
        driver.HighlighterMode = HighlighterMode.HighlighterBeakerTooltip;
        driver.SetCallBackForSnapshot(new Action(OnSnapshotAddTarget));
        driver.IsEnabled = true;
        // 幂等订阅（先退订再订阅）：正常捕获/静默捕获交叉启停的任何路径下结果事件只投递一次
        _mouseCapture.ResultProduced -= OnCaptureResult;
        _mouseCapture.ResultProduced += OnCaptureResult;
        _mouseCapture.Start();
        Log($"静默捕获已启动（录制模式：鼠标跟踪高亮，蓝框+烧杯=触发器入口） target={_currentTarget?.ProcessName} treeLoaded={_currentTree is not null} nodeCount={_currentTree?.NodeCount}");
    }

    /// <summary>停止静默捕获。</summary>
    private void StopSilentCapture()
    {
        if (!_silentCapturing) return;
        _silentCapturing = false;
        _mouseCapture.ResultProduced -= OnCaptureResult;
        _mouseCapture.Stop();
        ClearHighlight();
        // ★ 清理 HollowHighlightDriver 蓝框（录制模式显示的蓝框需要在停止时消失）
        try { HollowHighlightDriver.GetDefaultInstance().Clear(); }
        catch { /* 忽略清理失败 */ }
        // 防御：截图拾取挂起时被停止（如停止录制）——清除拾取标志并确保烧杯图标还原（同值 SetIcon 短路，无副作用）
        _screenshotPicking = false;
        _screenshotPickSolo = false;
        _triggerPicking = false;
        try { HollowHighlightDriver.GetDefaultInstance().SetSnapshotIcon("\uF3A6"); } catch { /* 忽略 */ }
        Log("静默捕获已停止");
    }

    /// <summary>
    /// 烧杯按钮点击回调（原版 Win32SnapshotButton.Clicked，经 SetCallBackForSnapshot 接线，
    /// 在 UI 线程触发）：
    /// · 静默捕获（录制中/插入触发器的目标捕获）：以当前悬停元素为目标弹触发器编辑（录制不中断）；
    /// · 正常随鼠标捕获：把当前悬停元素填入"新建监控任务"对话框作为监测目标，并退出捕获。
    /// </summary>
    private void OnSnapshotAddTarget()
    {
        // ★ 静默分支：烧杯=步骤目标选定（录制中随时可点）。分叉优先级：截图（剪刀）→ 触发器（右键
        //   "插入触发器"显式发起）→ 监控采样步骤（默认语义，工单②"同根同源"）。
        //   _capturing（顶部按钮发起的正常捕获）优先级更高：其烧杯永远走下方"添加监控任务"路径，
        //   避免两模式并存时点烧杯语义错乱（互斥守卫正常时不会并存，此处为防御）
        if (_silentCapturing && !_capturing)
        {
            // ★ 截图分叉：剪刀（截图拾取模式，图标已切换）= 截图目标选定：
            //   弹目录选择 → 按当前悬停元素矩形试截一张 → 插入截图步骤（RecordingPanel 完成）
            if (_screenshotPicking)
            {
                var sr = _lastHoverResult;
                _detailsLocked = true;
                if (sr is null || !sr.IsValid || sr.BoundingRectangle is not { Width: > 0, Height: > 0 })
                {
                    TxtStatus.Text = "未选中有效元素，未插入截图步骤（可继续悬停后再点剪刀）";
                    return;
                }
                _mouseCapture.ResultProduced -= OnCaptureResult;
                try { HollowHighlightDriver.GetDefaultInstance().Clear(); } catch { /* 忽略 */ }
                try
                {
                    var spec = BuildSpecFromCapture(sr);
                    var name = string.IsNullOrEmpty(sr.Name) ? $"{sr.ControlType}（pid {sr.ProcessId}）" : sr.Name!;
                    Log($"[SHOT-PICK] scissors on '{name}' → spec={Trunc(spec, 80)}");
                    // 试截一张与任务运行时同链路：带捕获元素的 native 句柄（取不到=0，OnScreenshotCaptured 内按 0 走屏幕拷贝）
                    IntPtr shotHwnd = IntPtr.Zero;
                    if (sr.ElementContextId is Guid ecId)
                    {
                        try { shotHwnd = (IntPtr)(GetDataAction.GetElementContext(ecId)?.Element?.NativeWindowHandle ?? 0); }
                        catch { /* context 已被回收，按无句柄处理 */ }
                    }
                    RecordingPanel.OnScreenshotCaptured(spec, name, sr.BoundingRectangle!.Value, shotHwnd);
                }
                finally
                {
                    _mouseCapture.ResultProduced += OnCaptureResult;
                }
                return;
            }
            // ★ 触发器分叉：仅右键"插入触发器"显式入口（工单②起录制中裸烧杯默认=监控采样步骤）
            if (_triggerPicking)
            {
                _triggerPicking = false;
                var r = _lastHoverResult;
                _detailsLocked = true; // 锁定 Details（弹窗期间不跟随刷新）
                if (r is null || !r.IsValid)
                {
                    TxtStatus.Text = "未选中有效元素，未创建触发器";
                    return;
                }
                // 弹窗期间暂停悬停处理（蓝框不跟随到弹窗上），关闭后恢复——静默捕获不停（录制可继续）
                _mouseCapture.ResultProduced -= OnCaptureResult;
                try { HollowHighlightDriver.GetDefaultInstance().Clear(); } catch { /* 忽略 */ }
                try
                {
                    var spec = BuildSpecFromCapture(r);
                    var name = string.IsNullOrEmpty(r.Name) ? $"{r.ControlType}（pid {r.ProcessId}）" : r.Name!;
                    Log($"[TRIGGER-PICK] beaker on '{name}' → spec={Trunc(spec, 80)}");
                    RecordingPanel.OnTriggerElementCaptured(spec, name);
                }
                finally
                {
                    _mouseCapture.ResultProduced += OnCaptureResult;
                }
                return;
            }

            // ★ 监控分叉（默认语义）：右键"插入监控采样"拾取中，或录制中裸点烧杯（与任务管理页监控
            //   同根同源，工单②）= 监控采样步骤目标选定：弹配置 → 插入步骤树（录制不中断）
            var mr = _lastHoverResult;
            _detailsLocked = true;
            if (mr is null || !mr.IsValid)
            {
                TxtStatus.Text = "未选中有效元素，未插入监控采样步骤";
                return;
            }
            // 弹窗期间暂停悬停处理，关闭后恢复——静默捕获不停（录制可继续）
            _mouseCapture.ResultProduced -= OnCaptureResult;
            try { HollowHighlightDriver.GetDefaultInstance().Clear(); } catch { /* 忽略 */ }
            try
            {
                var spec = BuildSpecFromCapture(mr);
                var name = string.IsNullOrEmpty(mr.Name) ? $"{mr.ControlType}（pid {mr.ProcessId}）" : mr.Name!;
                Log($"[MONITOR-PICK] beaker on '{name}' → spec={Trunc(spec, 80)}");
                // 默认选值属性（与"添加监控任务"同款）：数值可画图，更符合监控语义；无 Value 时回退 Name
                // （局部名带 pick 前缀：本方法外层作用域已有同名 options/defaultProp/dlg，CS0136）
                var pickOptions = GetTargetOptionsFromDetails();
                var pickDefaultProp = pickOptions.Any(o => o.Name == "ValuePattern.Value") ? "ValuePattern.Value" : "Name";
                var pickDlg = new AddMonitorDialog(pickDefaultProp, mr.ProcessName ?? "", _settings.ExtractMarker, mr.Name,
                    nameExists: TaskNameExists, targetOptions: pickOptions, stepMode: true) { Owner = this };
                var monitor = pickDlg.ShowDialog() == true && pickDlg.Confirmed
                    ? new Core.Models.MonitorStepSpec
                    {
                        ElementSpec = spec,
                        ElementName = name,
                        Property = pickDlg.MonitorProperty,
                        IntervalMs = pickDlg.IntervalMs,
                        DurationSec = pickDlg.DurationSec,
                        Extractors = pickDlg.Extractors.ToList(),
                        TaskName = pickDlg.TaskName,
                        // 新捕获的监控步骤默认走直读路线（真节拍）；同步截图默认关（JSON/编辑器可开）
                        LiveRead = true,
                    }
                    : null;
                RecordingPanel.OnMonitorElementCaptured(spec, name, monitor);
            }
            finally
            {
                _mouseCapture.ResultProduced += OnCaptureResult;
            }
            return;
        }

        var result = _lastHoverResult;
        StopMouseCapture(); // 点击后退出随鼠标捕获
        _detailsLocked = true; // ★ 锁定 Details 不再刷新，用户可右键操作

        if (result is null || !result.IsValid)
        {
            TxtStatus.Text = "未选中有效元素，未添加监测目标";
            return;
        }

        // ★ 点烧杯即定位：结构树展开到当前捕获元素并高亮（悬停期间可能未高亮，如首悬停触发了重抓树）
        TryHighlightCaptureResult(result);

        // ★ 烧杯按钮也弹出"添加监控"对话框（与右键菜单统一体验）；传入当前值作提取规则示例。
        // 默认监控目标选 Value（捕获后默认选值属性）：数值可画图，比 Name 更符合监控语义；
        // 元素无 ValuePattern.Value 时回退 Name
        var options = GetTargetOptionsFromDetails();
        var defaultProp = options.Any(o => o.Name == "ValuePattern.Value") ? "ValuePattern.Value" : "Name";
        var dlg = new AddMonitorDialog(defaultProp, result.ProcessName ?? "", _settings.ExtractMarker, result.Name,
            nameExists: TaskNameExists, targetOptions: options);
        dlg.Owner = this;
        if (dlg.ShowDialog() != true || !dlg.Confirmed) return;

        CreateMonitorTask(
            monitorProp: dlg.MonitorProperty,
            processName: dlg.ProcessName,
            intervalMs: dlg.IntervalMs,
            durationSec: dlg.DurationSec,
            taskName: dlg.TaskName,
            saveBatchPoints: dlg.SaveBatchPoints,
            saveIntervalSec: dlg.SaveIntervalSec,
            extractors: dlg.Extractors);
    }

    /// <summary>从鼠标捕获结果构建捕获 spec（spec:v3|route=structure；回放经 ResolveBySpec 的 rid 精确通道重定位，
    /// 零模糊评分）。捕获时刻存下元素身份证 RuntimeId——位置升级为身份（回放契约重构方案 §6.2）；
    /// 无 rid 的捕获结果无身份可依，返回空串（调用方不生成定位步骤）。</summary>
    private static string BuildSpecFromCapture(MouseCaptureResult r)
    {
        if (string.IsNullOrEmpty(r.RuntimeId)) return ""; // 无身份：宁可空也不录回放必死的 spec
        var b = r.BoundingRectangle;
        var rect = b is { } rect2 && rect2.Width > 0 && rect2.Height > 0
            ? $"{rect2.Left},{rect2.Top},{rect2.Right},{rect2.Bottom}" : "";
        return $"spec:v3|route=structure|proc={Uri.EscapeDataString(r.ProcessName ?? "")}|pid={r.ProcessId}" +
               $"|rid={r.RuntimeId}" +
               $"|autoId={Uri.EscapeDataString(r.AutomationId ?? "")}" +
               $"|name={Uri.EscapeDataString(r.Name ?? "")}|type={r.ControlType}" +
               $"|class={Uri.EscapeDataString(r.ClassName ?? "")}|rect={rect}";
    }

    private static string Trunc(string s, int max) => s.Length <= max ? s : s[..max] + "…";

    private void OnCaptureResult(MouseCaptureResult result)
    {
        _captureQueue.Enqueue(result);
        // 诊断：确认鼠标事件是否到达（每秒约 8 次=120ms 间隔）
        if (_silentCapturing)
            Log($"[CAPTURE] result: pid={result.ProcessId} name={result.Name} type={result.ControlType} valid={result.IsValid}");
    }

    private void DrainCaptureQueue()
    {
        var driver = HollowHighlightDriver.GetDefaultInstance();

        // ★ 只处理"最新一条"结果：悬停约 8 次/秒，而刷新 Details 要 Populate + 重建两个面板，
        //   处理慢时队列会积压；逐条处理就会把若干帧之前的中间态刷出来（切软件时表现为
        //   "先闪一下旧元素，第一次该出来的 Properties/Patterns 却没出来"）。
        MouseCaptureResult? result = null;
        while (_captureQueue.TryDequeue(out var r)) result = r;
        if (result is null) return;

        // 诊断：静默模式下确认结果处理
        if (_silentCapturing && result.IsValid)
            Log($"[DRAIN] processing: pid={result.ProcessId} name={result.Name} ecId={result.ElementContextId}");

        // 原版高亮链路：HollowHighlightDriver.SetElement(A11yElement)
        // 内部完成 SetLocation(蓝框) + SetText(Glimpse + Focusable/NotFocusable) + 显隐控制
        // 静默捕获模式（录制中）：跳过视觉高亮，只做树定位+Details刷新
        if (!result.IsValid)
        {
            if (!_silentCapturing) driver.Clear();
            return;
        }

        // ★ 取元素：POI context 里的元素 → 取不到（下一次捕获已替换/清理了 context）就按捕获矩形
        //   FromPoint 重取一次。切换软件后第一次悬停几乎必然走到这一步，不补就会残留上一软件的面板。
        Axe.Windows.Core.Bases.A11yElement? el = null;
        if (result.ElementContextId is Guid ecId)
        {
            try { el = GetDataAction.GetElementContext(ecId)?.Element; } catch { el = null; }
        }
        el ??= ReacquireHoverElement(result);

        if (el is null)
        {
            // 已经切到别的软件但这一帧还拿不到元素：清掉旧软件的面板并给提示，
            // 否则旧内容留在界面上，看起来就是"Properties/Patterns 没刷新"
            if (!_detailsLocked && _detailsPid != 0 && _detailsPid != result.ProcessId)
                ClearDetailsPanel("正在识别…");
            if (!_silentCapturing) driver.Clear();
            return;
        }

        // ★ 静默/正常捕获统一：蓝框+烧杯+文字（静默模式的烧杯=触发器入口，OnSnapshotAddTarget 分叉处理）
        driver.SetElement(el);
        _lastHoverResult = result; // 供烧杯按钮回调（OnSnapshotAddTarget）取当前悬停元素

        // ★ 自动录制补挂：录制开始时可能无目标（监听器以自由模式启动或未启动），
        //   悬停到目标元素后自动升级/切换监听（兑现"悬停后监听自动生效"的提示）；
        //   同时传悬停元素 ElementContext id（EventListenerCore 爬到顶层窗口做窗口级挂载）
        if (_silentCapturing && result.ProcessId != 0)
            RecordingPanel.TryAttachAutoListener(result.ProcessId, result.ElementContextId);

        // ★ Details 跟随鼠标捕获刷新（未锁定时）
        if (!_detailsLocked) ApplyDetails(el, result);

        // 未加载树或目标进程变化 → 自动抓新窗口树
        if (_currentTree is null || _currentTarget is null || _currentTarget.ProcessId != result.ProcessId)
        {
            var win = WindowEnumerator.EnumerateWindows()
                .FirstOrDefault(x => x.ProcessId == result.ProcessId);
            if (win is not null)
                CaptureTree(new TargetWindowInfo(win.ProcessId, win.Handle, win.ProcessName, win.Title));
            // ★ 树是异步抓的，同一元素悬停只产一次结果——若只 continue，抓树完成后将再无结果
            //   进来定位。先用现有树尝试（多数未命中），抓树完成后由 ApplyTree 对 _lastHoverResult 补定位
            TryHighlightCaptureResult(result);
            return;
        }

        // 在已加载树中定位
        TryHighlightCaptureResult(result);
    }

    /// <summary>
    /// 按捕获矩形的中心 FromPoint 重取实时元素。
    /// 用途：鼠标捕获结果里只带 ElementContext id，而 context 会被下一次捕获替换/清理，
    /// 处理稍晚就取不到元素（切换软件后的第一帧几乎都是这种情况）；此时用矩形中心重新取一次，
    /// 再用 RuntimeId（读不到时矩形完全相等）确认取到的确实是同一个元素，避免命中遮挡层。
    /// </summary>
    private Axe.Windows.Core.Bases.A11yElement? ReacquireHoverElement(MouseCaptureResult result)
    {
        if (result.BoundingRectangle is not { } b || b.Width <= 0 || b.Height <= 0) return null;
        try
        {
            using var session = UiTreeMonitor.Core.Uia.UiaSession.Create(); // UI 线程是 STA
            var el = session.GetElementFromPoint(b.Left + b.Width / 2, b.Top + b.Height / 2);
            if (el is null) return null;

            if (!string.IsNullOrEmpty(result.RuntimeId) && TreeSampler.ReadRuntimeId(el) == result.RuntimeId)
                return el;

            var r = el.BoundingRectangle;
            return r.Left == b.Left && r.Top == b.Top && r.Right == b.Right && r.Bottom == b.Bottom ? el : null;
        }
        catch { return null; }
    }

    /// <summary>把某个实时元素填进 Details / Properties / Patterns 三个面板（Drain 与抓树补刷共用）。</summary>
    private void ApplyDetails(Axe.Windows.Core.Bases.A11yElement el, MouseCaptureResult result)
    {
        _detailsA11yElement = el; // 缓存原始元素（Actions 执行需实时 Pattern 引用）
        _detailsPid = result.ProcessId;
        var (props, pats) = TreeNodeViewModel.FromA11yElement(el, result.ProcessName, result);
        TxtDetailsTitle.Text = $"[{result.ControlType}] {TextFit.OneLine(result.Name, 160)}";
        PropertiesGrid.ItemsSource = props;
        PatternsTree.ItemsSource = pats;
        // 记录当前 Details 元素约束（右键添加监控时作目标元素定位）
        _detailsElemName = result.Name;
        _detailsElemControlType = result.ControlType;
        _detailsElemAutomationId = result.AutomationId;
        _detailsElemBoundingRect = result.BoundingRectangle is { } r
            ? $"{r.Left},{r.Top},{r.Right},{r.Bottom}" : null;
    }

    /// <summary>清空 Details/Properties/Patterns 三个面板（切换目标软件、取不到元素时用）。</summary>
    private void ClearDetailsPanel(string? title)
    {
        _detailsA11yElement = null;
        _detailsPid = 0;
        PropertiesGrid.ItemsSource = null;
        PatternsTree.ItemsSource = null;
        if (title is not null) TxtDetailsTitle.Text = title;
    }

    /// <summary>悬停/烧杯路径共用：在当前树中定位捕获元素并展开+高亮。
    /// 定位顺序：RuntimeId（精确）→ 矩形（完全相等）→ 容差 → 属性。
    /// 全部落空且树已过期时自动后台重抓一次（节流 3s），重抓完成由 ApplyTree 补定位。</summary>
    private void TryHighlightCaptureResult(MouseCaptureResult result)
    {
        if (_currentTree is null)
        {
            // ★ 诊断：树未加载时记录（自动录制模式下常见——用户可能没先抓树）
            if (_silentCapturing)
                Log($"[HIGHLIGHT] SKIPPED: tree not loaded (silent capture, name={result.Name} type={result.ControlType})");
            return;
        }
        var hit = MouseCapture.LocateInTree(_currentTree, result);
        ClearHighlight();
        if (hit is not null && _nodeLookup.TryGetValue(hit.NodeId, out var vm))
        {
            Highlight(vm);
            // 路径 = 结构树里的唯一位置（与任务/脚本的 ElementPath 同编码），直接显示便于复制使用
            var via = hit.Via == "runtime" ? "" : $"（{hit.Via} 匹配，建议刷新结构树）";
            // 顶部条只有一行且宽度有限：路径是唯一需要复制的信息，放最前；名字压到 48 字（完整名在 Details 里）
            var brief = $"[{vm.ControlType}] {TextFit.OneLine(vm.BaseLabel, 48)}";
            TxtCaptureStatus.Text = $"{result.ProcessName} — 路径={hit.Path ?? "?"}　{brief}{via}";
            Log($"[HIGHLIGHT] via={hit.Via} path={hit.Path} node={hit.NodeId} name={result.Name}");
            if (!_detailsLocked)
                TxtDetailsTitle.Text = $"{vm.Display}　路径={hit.Path ?? "?"}";
            return;
        }

        // 定位失败：树可能过期（元素重建/页面切换/滚动）。同一进程下自动重抓一次（节流）。
        var now = DateTime.Now;
        if (_currentTarget is not null && _currentTarget.ProcessId == result.ProcessId
            && (now - _lastAutoRecaptureAt).TotalSeconds > 3)
        {
            _lastAutoRecaptureAt = now;
            Log($"[HIGHLIGHT] miss → 自动重抓树 (name={result.Name} type={result.ControlType} rid={result.RuntimeId})");
            CaptureTree(_currentTarget, force: true);   // 必须绕过缓存，否则"重抓"只是复用旧树，永远自愈不了
            TxtCaptureStatus.Text = $"{result.ProcessName} — 树已过期，正在重新抓取…";
            return;
        }
        TxtCaptureStatus.Text = $"{result.ProcessName} — 未在树中定位 ({result.ControlType})；可点“抓取结构树”刷新后重试";
    }

    private void ClearHighlight()
    {
        foreach (var vm in _nodeLookup.Values)
            vm.IsHighlighted = false; // INPC + XAML DataTrigger 自动刷新背景
    }

    private void Highlight(TreeNodeViewModel vm)
    {
        vm.IsHighlighted = true;
        // 展开到该节点（关闭虚拟化后容器真实生成，这条链路才稳定）
        var item = ExpandPath(vm.Id);
        if (item is not null)
        {
            // 捕获触发的选中：Details 已由 A11yElement 路径填好（Actions 需要实时 Pattern），
            // 不能再让 SelectedItemChanged 把 _detailsA11yElement 清空
            _selectionFromCapture = true;
            try { item.IsSelected = true; } finally { _selectionFromCapture = false; }
            item.BringIntoView();     // 滚动到可见
        }
    }

    /// <summary>逐层展开到目标节点，返回目标容器（失败返回 null）。
    /// 关闭 TreeView 虚拟化是前提：容器必须真实生成，ItemContainerGenerator 才拿得到。</summary>
    private TreeViewItem? ExpandPath(int id)
    {
        if (_currentTree is null) return null;
        // 收集从根到目标的路径 id（根在前）
        var path = new List<int>();
        int cur = id;
        while (cur != -1 && _currentTree.Nodes.TryGetValue(cur, out var n))
        {
            path.Add(cur);
            cur = n.ParentId;
        }
        path.Reverse();

        // 逐层展开：数据绑定下 Items 里是 VM 而非 TreeViewItem，
        // 必须经 ItemContainerGenerator 取容器；父容器展开+UpdateLayout 后子容器才生成
        ItemsControl parent = TreeView;
        TreeViewItem? last = null;
        foreach (var nodeId in path)
        {
            var item = FindContainer(parent, nodeId);
            if (item is null)
            {
                // 容器还没生成（首次展开）：强制布局后再取一次
                parent.UpdateLayout();
                item = FindContainer(parent, nodeId);
                if (item is null) break;
            }
            item.IsExpanded = true;
            item.UpdateLayout(); // 生成子项容器后才能继续向下找
            last = item;
            parent = item;
        }
        last?.BringIntoView(); // 滚动到目标节点可见
        return last;
    }

    /// <summary>在指定父容器的 Items 中按节点 Id 找容器（找不到返回 null）。</summary>
    private static TreeViewItem? FindContainer(ItemsControl parent, int nodeId)
    {
        foreach (var o in parent.Items)
        {
            if (o is TreeNodeViewModel vm && vm.Id == nodeId)
                return parent.ItemContainerGenerator.ContainerFromItem(o) as TreeViewItem;
        }
        return null;
    }

    // ========== 结构树关键词检索 ==========

    private void TxtTreeSearch_TextChanged(object sender, TextChangedEventArgs e)
    {
        // 200ms 防抖：连续输入不逐字符跑全树
        if (_searchTimer is null)
        {
            _searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(200) };
            _searchTimer.Tick += (_, _) => { _searchTimer!.Stop(); RunSearch(); };
        }
        _searchTimer.Stop();
        _searchTimer.Start();
    }

    private void TxtTreeSearch_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            MoveSearch((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            TxtTreeSearch.Clear();
            e.Handled = true;
        }
    }

    private void BtnSearchNext_Click(object sender, RoutedEventArgs e) => MoveSearch(1);

    private void BtnSearchPrev_Click(object sender, RoutedEventArgs e) => MoveSearch(-1);

    private void BtnSearchClear_Click(object sender, RoutedEventArgs e)
    {
        TxtTreeSearch.Clear();
        ClearSearchMatches();
        TxtSearchCount.Text = "";
    }

    /// <summary>按姓名/aid/类名/控件类型检索（空格分隔多关键词取 AND），命中节点标浅绿并跳到第一个。</summary>
    private void RunSearch()
    {
        var raw = (TxtTreeSearch.Text ?? "").Trim();
        if (raw.Length == 0)
        {
            ClearSearchMatches();
            TxtSearchCount.Text = "";
            return;
        }
        if (_currentTree is null || _nodeLookup.Count == 0)
        {
            ClearSearchMatches();
            TxtSearchCount.Text = "树未加载";
            return;
        }

        var terms = raw.ToLowerInvariant().Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        ClearSearchMatches();
        foreach (var vm in _nodeLookup.Values)
        {
            var key = vm.SearchKey ?? "";
            var all = true;
            foreach (var t in terms)
            {
                if (!key.Contains(t, StringComparison.OrdinalIgnoreCase)) { all = false; break; }
            }
            if (!all) continue;
            vm.IsMatched = true;
            _searchMatches.Add(vm);
        }
        // 字典顺序不保证，按 Id 排（Id 是采样顺序，等于树的自上而下顺序）
        _searchMatches.Sort((a, b) => a.Id.CompareTo(b.Id));

        _searchIndex = _searchMatches.Count > 0 ? 0 : -1;
        UpdateSearchCount();
        if (_searchIndex >= 0) RevealNode(_searchMatches[_searchIndex]);
    }

    /// <summary>循环切换命中项（delta=+1 下一个 / -1 上一个）。</summary>
    private void MoveSearch(int delta)
    {
        if (_searchMatches.Count == 0) return;
        _searchIndex = (_searchIndex + delta) % _searchMatches.Count;
        if (_searchIndex < 0) _searchIndex += _searchMatches.Count;
        UpdateSearchCount();
        RevealNode(_searchMatches[_searchIndex]);
    }

    private void UpdateSearchCount()
        => TxtSearchCount.Text = _searchMatches.Count == 0
            ? "无匹配"
            : $"{_searchIndex + 1}/{_searchMatches.Count}";

    /// <summary>展开并选中目标节点（Details 面板联动 + 滚动可见）。</summary>
    private void RevealNode(TreeNodeViewModel vm)
    {
        var item = ExpandPath(vm.Id);
        if (item is not null)
        {
            item.IsSelected = true;
            item.BringIntoView();
        }
    }

    private void ClearSearchMatches()
    {
        foreach (var vm in _nodeLookup.Values)
            vm.IsMatched = false;
        _searchMatches.Clear();
        _searchIndex = -1;
    }

    // ========== Details 面板 ==========
    private void TreeView_SelectedItemChanged(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        // 捕获自动选中：只同步「选中节点」，Details 面板与 _detailsA11yElement 保持捕获路径写入的值
        // （否则这里会把 A11yElement 置空，Actions 按钮立刻变灰，表现为“捕获后不能操作”）
        if (_selectionFromCapture)
        {
            _selectedNode = e.NewValue as TreeNodeViewModel;
            return;
        }
        _detailsLocked = false; // 用户手动选中树节点 → 解锁 Details
        _detailsA11yElement = null; // 树选中来自快照，无原始 A11yElement → Actions 不可用
        if (e.NewValue is TreeNodeViewModel vm)
        {
            _selectedNode = vm;
            TxtDetailsTitle.Text = vm.Display;
            PropertiesGrid.ItemsSource = vm.Properties;
            PatternsTree.ItemsSource = vm.Patterns;
            // 记录当前 Details 元素约束（右键添加监控时作目标元素定位）
            _detailsElemName = vm.Name;
            _detailsElemControlType = vm.ControlType;
            _detailsElemAutomationId = vm.AutomationId;
            _detailsElemBoundingRect = vm.BoundingRectangle; // 节点自带的矩形（右键添加监控/重解析都用它）

            // ★ 快速抓树的快照不含 Pattern：选中节点时尝试用 RuntimeId + 矩形实时取回这条元素，
            //   补全 Patterns 并让 Actions 可用（取不到就保持快照视图）
            AttachLiveElementForNode(vm);
        }
        else
        {
            _selectedNode = null;
            TxtDetailsTitle.Text = "选中节点查看详情";
            PropertiesGrid.ItemsSource = null;
            PatternsTree.ItemsSource = null;
        }
    }

    /// <summary>
    /// 右键菜单："添加为监控对象"——弹出窗口让用户输入间隔和时长。
    /// </summary>
    private void MenuItem_AddAsTarget_Click(object sender, RoutedEventArgs e)
    {
        // 判断来源：PropertyItem 还是 PatternItem
        string propName;
        string propValue;
        string procName = "";
        
        var source = (sender as MenuItem)?.Parent as ContextMenu;
        if (source?.PlacementTarget is DataGrid) // 来自 Properties
        {
            if (PropertiesGrid.SelectedItem is not PropertyItem pi)
            {
                TxtStatus.Text = "请先选中一个属性";
                return;
            }
            propName = pi.Name;
            propValue = pi.FullValue;
            procName = _selectedNode?.ProcessName ?? _currentTarget?.ProcessName ?? "";
        }
        else if (source?.PlacementTarget is TreeView) // 来自 Patterns（或其子项）
        {
            // ★ 可能是 PatternItem（右键 Pattern 本身）或 PropertyItem（右键子属性如 Value）
            var clicked = PatternsTree.SelectedItem ?? _rightClickedItem;
            if (clicked is PatternItem pat)
            {
                // 右键了 Pattern 本身（如 ValuePattern）→ 用其第一个子属性作为监控目标
                propName = pat.SubProperties.Count > 0
                    ? $"{pat.Name}.{pat.SubProperties[0].Name}"  // 如 "ValuePattern.Value"
                    : pat.Name;
                propValue = pat.Value;
            }
            else if (clicked is PropertyItem pi)
            {
                // ★ 右键了 Pattern 的子属性（如 ValuePattern 下的 Value）
                // 需要找到父 Pattern 名称来构造完整属性路径
                propName = pi.Name;  // 如 "Value"
                propValue = pi.FullValue;
                // 尝试从父 TreeViewItem 获取 Pattern 名称
                var parentPat = FindParentPatternItem();
                if (!string.IsNullOrEmpty(parentPat))
                    propName = $"{parentPat}.{pi.Name}";  // 如 "ValuePattern.Value"
            }
            else
            {
                TxtStatus.Text = "请先选中一个 Pattern 或其子属性";
                return;
            }
            procName = _selectedNode?.ProcessName ?? _currentTarget?.ProcessName ?? "";
        }
        else
        {
            if (_selectedNode is null) { TxtStatus.Text = "请先选中节点"; return; }
            propName = "Name";
            propValue = _selectedNode.Name ?? "";
            procName = _selectedNode.ProcessName ?? _currentTarget?.ProcessName ?? "";
        }

        // 弹出"添加监控"对话框（传入当前值作提取规则示例）
        var dlg = new AddMonitorDialog(propName, procName, _settings.ExtractMarker, propValue,
            nameExists: TaskNameExists, targetOptions: GetTargetOptionsFromDetails());
        dlg.Owner = this;
        if (dlg.ShowDialog() != true || !dlg.Confirmed) return;

        // 创建监控任务
        CreateMonitorTask(
            monitorProp: dlg.MonitorProperty,
            processName: dlg.ProcessName,
            intervalMs: dlg.IntervalMs,
            durationSec: dlg.DurationSec,
            taskName: dlg.TaskName,
            saveBatchPoints: dlg.SaveBatchPoints,
            saveIntervalSec: dlg.SaveIntervalSec,
            extractors: dlg.Extractors);
    }

    /// <summary>任务重名校验（传给 AddMonitorDialog 在弹窗内提示，不关闭弹窗）。</summary>
    private bool TaskNameExists(string name)
        => _taskItems.Any(t => string.Equals(t.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 从 Details 面板当前元素构建监控目标下拉选项：
    /// Properties 的属性名 + Patterns 的 "Pattern.子属性" 路径（含各自当前值作示例）。
    /// </summary>
    private List<TargetOption> GetTargetOptionsFromDetails()
    {
        var options = new List<TargetOption>();
        if (PropertiesGrid.ItemsSource is IEnumerable<PropertyItem> props)
            options.AddRange(props.Select(p => new TargetOption(p.Name, p.FullValue)));
        if (PatternsTree.ItemsSource is IEnumerable<PatternItem> pats)
        {
            foreach (var pat in pats)
            {
                if (pat.SubProperties.Count > 0)
                    options.AddRange(pat.SubProperties.Select(sp => new TargetOption($"{pat.Name}.{sp.Name}", sp.FullValue)));
                else
                    options.Add(new TargetOption(pat.Name, pat.Value));
            }
        }
        return options;
    }

    /// <summary>创建监控任务（统一入口）。autoStart=false（默认）：仅创建不启动，右键任务行"启动采集"开始。</summary>
    private void CreateMonitorTask(string monitorProp, string processName, int intervalMs, int durationSec,
        string taskName, int saveBatchPoints = 10, int saveIntervalSec = 5,
        IReadOnlyList<string>? extractors = null, bool autoStart = false)
    {
        if (_currentTarget is null)
        {
            TxtStatus.Text = "请先抓取目标窗口的结构树";
            return;
        }

        // ★ 重名检查：任务栏里已存在同名任务则提示并拒绝创建
        if (_taskItems.Any(t => string.Equals(t.Name, taskName, StringComparison.OrdinalIgnoreCase)))
        {
            TxtStatus.Text = $"任务名称 [{taskName}] 已存在，请修改任务名称后重试";
            MessageBox.Show($"任务名称 \"{taskName}\" 已存在。\n请在弹窗中修改任务名称后重新添加。", "任务名称重复",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // ★ 日志：任务创建参数
        Log($"=== 创建任务: {taskName} ===");
        Log($"  目标={monitorProp}, 进程={processName}, 间隔={intervalMs}ms, 时长={durationSec}s");
        Log($"  _currentTarget={_currentTarget?.ProcessName}/{_currentTarget?.ProcessId}");
        Log($"  _selectedNode={_selectedNode?.ControlType}/{_selectedNode?.Name}");

        // ★ 结构索引路径：从根到目标节点每级子索引（如 "0/3/1/5"），运行时纯结构下钻唯一锁定——
        // 不看 Name/AutoId（值变化、AutomationId 缺失/重复均不影响）；结构变化失效时自动降级属性匹配。
        // 树选中节点直接算；悬停/烧杯元素（无选中节点）按 矩形 → 属性精确 在当前树中定位再算
        // （矩形是 UIA 同源物理像素，稳定唯一；属性匹配在 Name 为变化值时经常失败 → 路径算不出 → 任务失捕）
        string? elemPath = null;
        string? elemPathSource = null;
        if (_currentTree is not null)
        {
            int elemId = _selectedNode?.Id ?? -1;
            if (elemId >= 0) elemPathSource = "树选中节点";
            if (elemId < 0)
            {
                var rn = ElementMatcher.FindByRect(_currentTree, _detailsElemBoundingRect, _detailsElemControlType);
                if (rn is not null) { elemId = rn.Id; elemPathSource = "悬停矩形"; }
            }
            if (elemId < 0)
            {
                var dn = ElementMatcher.FindExact(
                    _currentTree.Order.Select(id => _currentTree.Nodes[id]),
                    _detailsElemName, _detailsElemAutomationId, _detailsElemControlType);
                if (dn is not null) { elemId = dn.Id; elemPathSource = "属性精确"; }
            }
            elemPath = elemId >= 0 ? ElementMatcher.BuildPath(_currentTree, elemId) : null;
        }
        Log($"  ElementPath={elemPath ?? "(无法计算: 目标不在当前树内)"}" + (elemPath is not null ? $" (定位方式: {elemPathSource})" : ""));

        var config = new MonitorTaskConfig
        {
            Name = taskName,
            Target = new MonitorTarget
            {
                Kind = TargetKind.Process,
                Value = processName,
                // ★ 元素约束：树选中节点优先，鼠标捕获的 Details 元素兜底
                // （此前只取 _selectedNode，烧杯/悬停路径下为 null → 任务匹配到树的第一个节点）
                ElementControlType = _selectedNode?.ControlType ?? _detailsElemControlType,
                ElementName = _selectedNode?.Name ?? _detailsElemName,
                ElementAutomationId = _selectedNode?.AutomationId ?? _detailsElemAutomationId,
                ElementPath = elemPath,
            },
            Properties = new[] { monitorProp },
            Timer = new TimerSpec { IntervalMs = intervalMs },
            // 限时任务：时长写入任务配置（TimeBox 到期 → 任务自身 Complete/状态一致）；
            // 此前时长只存 UI 列表字段、由 DispatcherTimer 代管 RequestStop——任务实际走 Stopped 而 UI 谎报 Completed
            TimeBox = durationSec > 0
                ? new TimeBoxSpec { Boxes = new ITimeBoxSpec[] { new DurationTimeBoxSpec { Seconds = durationSec } } }
                : new TimeBoxSpec(),
            OutputDirectory = TodayDataDir,
            // 值提取规则（@@标记对 / re:正则）：空=记录原始值
            Extractors = extractors ?? Array.Empty<string>(),
            // 定时触发：立即首采 + 每隔 intervalMs 重复（ImmediateTriggerSpec 只触发一次，任务会停在首次采样后空转）
            Trigger = new ScheduleTriggerSpec { Repeat = true, RepeatIntervalMs = intervalMs },
        };

        // 注册落盘策略：内存缓冲，后台按"每N点或每T秒（先到先写）"批量写 CSV（行式：监控对象,值1..值N,时间戳）
        _saver.SetPolicy(config.Id, taskName, new SavePolicy(saveBatchPoints, saveIntervalSec),
            monitorTarget: monitorProp, valueCount: config.Extractors.Count > 0 ? config.Extractors.Count : 1);

        // ★ 日志：注册前检查
        System.Diagnostics.Debug.WriteLine($"[MONITOR] 准备Register: config.Id={config.Id}, Properties=[{string.Join(",", config.Properties)}]");
        try { _scheduler.Register(config, start: autoStart); System.Diagnostics.Debug.WriteLine($"[MONITOR] Register成功 start={autoStart}"); }
        catch (Exception ex) { TxtStatus.Text = $"注册任务失败: {ex.Message}"; System.Diagnostics.Debug.WriteLine($"[MONITOR] Register失败: {ex}"); return; }
        var item = new TaskListItem
        {
            Config = config,
            MonitorProperty = monitorProp,
            TargetProcessName = processName,
            IntervalMs = intervalMs,
            DurationSec = durationSec,
            State = autoStart ? "Running" : "Idle",
        };
        _taskItems.Add(item);

        // ★ 启动实时值刷新定时器
        StartValueRefreshTimer(item);

        // 保存策略描述（按点 或 按时间 二选一：另一维度被禁用时不在消息里显示）
        var saveDesc = saveBatchPoints == int.MaxValue
            ? $"每 {saveIntervalSec} 秒落盘"
            : $"每 {saveBatchPoints} 点落盘";
        TxtStatus.Text = autoStart
            ? $"已添加监控任务 [{taskName}]，每 {intervalMs}ms 采样一次" +
              $"{(durationSec > 0 ? $"，共 {durationSec} 秒" : "")}；数据{saveDesc} → {TodayDataDir}"
            : $"已创建监控任务 [{taskName}]（未启动），右键任务行 →「启动采集」开始采样；数据{saveDesc} → {TodayDataDir}";
    }

    /// <summary>回放监控任务名唯一化：与任务列表重名时追加序号（添加监控弹窗内重名校验的回放侧对等物）。</summary>
    private string UniqueMonitorTaskName(string baseName)
    {
        if (!TaskNameExists(baseName)) return baseName;
        for (var i = 2; ; i++)
            if (!TaskNameExists($"{baseName}({i})")) return $"{baseName}({i})";
    }

    /// <summary>回放监控采样步骤的执行通道（RecordingPanel.MonitorStepRun 注入 Runner）：按步骤配置注册
    /// 真实监控任务——与"添加监控任务"同一 Register/落盘/任务列表线（任务保留在列表，可查看/导出，
    /// 即用户口径的"同根同源"；步骤本身是单个原子步骤，采样循环在任务内部，不展开为循环体）。
    /// 阻塞等任务到期（时长在 TimeBox——到期任务自身 Completed，UI 不代管）→ 返回摘要。
    /// 回放停止（token 取消）→ 停掉监控任务并抛 OperationCanceledException（Runner 记为取消，不误报失败）。</summary>
    private string RunMonitorStepTask(Core.Models.MonitorStepSpec m, System.Threading.CancellationToken ct)
    {
        var f = SpecV2.Parse(m.ElementSpec);
        // fail-closed：结构路径与属性约束全空 = 回放端无从定位（捕获侧保证 spec 有效，这里防御空 spec）
        if (!f.HasPathSig && string.IsNullOrEmpty(f.Name) && string.IsNullOrEmpty(f.AutomationId))
            throw new InvalidOperationException($"监控采样步骤的目标定位无效：{Trunc(m.ElementSpec, 80)}");

        // 完全信任录制配置，不再钳制下限（旧 Max(100,…) 会静默改写任务文件里的间隔——
        // E2E 实测录制 50ms 被抬到 100ms，拍距问题实为配置改写非性能）。间隔小于每拍工作量时
        // 会持续跳拍，由采集端现有"超过间隔"警告在任务日志暴露，数据不造假
        var interval = m.IntervalMs;
        var baseName = string.IsNullOrWhiteSpace(m.TaskName)
            ? $"回放-{m.ElementName}-{m.Property.Replace('.', '-')}" : m.TaskName.Trim();
        var name = Dispatcher.Invoke(() => UniqueMonitorTaskName(baseName));

        // 目标锚点：spec 带 pid 时按 pid 精确锚定窗口——proc=python 这类同名进程（本机实测 4 个）
        // 按枚举序首个命中会采错窗口（E2E 实测：抓到 1 节点覆盖层 → 全程 0 点）；
        // pid 失效（目标重启）时 Resolve 返回 null，任务日志可见，不静默换窗（宁漏勿错）
        var target = f.Pid != 0
            ? new MonitorTarget { Kind = TargetKind.ProcessId, Value = f.Pid.ToString() }
            : new MonitorTarget { Kind = TargetKind.Process, Value = f.Proc };
        // spec 内的结构路径（层级序号）+ 属性约束：与"添加监控任务"同一套定位兜底链
        target.ElementPath = f.Path is { Length: > 0 } ? string.Join("/", f.Path) : null;
        target.ElementName = string.IsNullOrEmpty(f.Name) ? null : f.Name;
        target.ElementAutomationId = string.IsNullOrEmpty(f.AutomationId) ? null : f.AutomationId;
        target.ElementControlType = string.IsNullOrEmpty(f.ControlType) ? null : f.ControlType;

        var config = new MonitorTaskConfig
        {
            Name = name,
            Target = target,
            Properties = new[] { m.Property },
            Timer = new TimerSpec { IntervalMs = interval },
            // 时长进 TimeBox：到期任务自身 Complete（与"添加监控任务"到期修复后同一契约，UI 不代管到期）
            TimeBox = new TimeBoxSpec { Boxes = new ITimeBoxSpec[] { new DurationTimeBoxSpec { Seconds = m.DurationSec } } },
            OutputDirectory = TodayDataDir,
            Extractors = m.Extractors.ToArray(),
            // 直读路线 + 同步截图槽（watch 式契约：首拍全树锚定 → 每拍直读缓存元素，真节拍；截图与采样同拍零相位差）
            LiveRead = m.LiveRead,
            SyncScreenshotEveryN = m.SyncScreenshotEveryN,
            SyncScreenshotDir = string.IsNullOrWhiteSpace(m.SyncScreenshotDir) ? "" : m.SyncScreenshotDir.Trim(),
            SyncScreenshotElementPath = m.SyncScreenshotElementPath,
            SyncScreenshotElementName = m.SyncScreenshotElementName,
            SyncScreenshotElementAutomationId = m.SyncScreenshotElementAutomationId,
            SyncScreenshotElementControlType = m.SyncScreenshotElementControlType,
            // 定时触发：立即首采 + 每隔 intervalMs 重复（ImmediateTriggerSpec 只触发一次，任务会停在首次采样后空转）
            Trigger = new ScheduleTriggerSpec { Repeat = true, RepeatIntervalMs = interval },
        };

        // 注册落盘策略：默认 每10点 或 每5秒（先到先写）批量写 CSV——回放生成的数据与手动任务同一落盘线
        _saver.SetPolicy(config.Id, name, new SavePolicy(10, 5),
            monitorTarget: m.Property, valueCount: m.Extractors.Count > 0 ? m.Extractors.Count : 1);
        _scheduler.Register(config, start: true);
        Log($"[REC-MONITOR] 回放注册监控任务 [{name}]：{m.Property} 每 {interval}ms × {m.DurationSec}s → {TodayDataDir}");

        var item = new TaskListItem
        {
            Config = config,
            MonitorProperty = m.Property,
            TargetProcessName = f.Proc,
            IntervalMs = interval,
            DurationSec = m.DurationSec,
            State = "Running",
        };
        // 任务列表/刷新定时器/UI 状态都在 UI 线程维护（本方法跑在回放 STA 线程）
        Dispatcher.Invoke(() => { _taskItems.Add(item); StartValueRefreshTimer(item); });

        // 阻塞等待终态：到期=Completed；出错=Error；意外停止=Stopped（如用户手动停了回放生成的任务）
        var host = _scheduler.GetHost(config.Id)
            ?? throw new InvalidOperationException($"监控任务 [{name}] 注册后未找到运行宿主");
        while (true)
        {
            var state = host.State;
            if (state is TaskRunState.Completed or TaskRunState.Stopped or TaskRunState.Error) break;
            if (ct.IsCancellationRequested)
            {
                _scheduler.RequestStop(config.Id);
                ct.ThrowIfCancellationRequested(); // OperationCanceledException → Runner 记为取消
            }
            System.Threading.Thread.Sleep(200);
        }
        if (host.State == TaskRunState.Error)
            throw new InvalidOperationException($"监控任务 [{name}] 运行出错（详见日志）");

        // 0 点 = 整个时长里一次都没定位到目标（窗口锚点失效/元素匹配落空）——明确告警，不以"完成"掩盖空数据
        var points = host.Records.Count;
        var summary = points == 0
            ? $"监控采样完成 [{name}]：共 0 点（{m.DurationSec}s × {interval}ms）⚠ 未采到任何数据——目标窗口未命中（目标重启后 pid 失效或元素不匹配）"
            : $"监控采样完成 [{name}]：共 {points} 点（{m.DurationSec}s × {interval}ms），数据落 {TodayDataDir}";
        Log($"[REC-MONITOR] {summary}");
        return summary;
    }

    private void PropertiesGrid_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 确保右键点击的行被选中
        var dep = e.OriginalSource as DependencyObject;
        while (dep is not null and not DataGridRow)
            dep = VisualTreeHelper.GetParent(dep);
        if (dep is DataGridRow row && row.Item is PropertyItem)
        {
            PropertiesGrid.SelectedItem = row.Item;
            _rightClickedItem = row.Item;
        }
    }

    /// <summary>Patterns 区域 "Actions..." 按钮点击：打开 Action 执行对话框。</summary>
    private void PatternAction_Click(object sender, RoutedEventArgs e)
    {
        if (_detailsA11yElement is null)
        {
            TxtStatus.Text = "Actions 执行需要原始元素引用（仅鼠标悬停/烧杯捕获场景可用，树选中快照不支持）";
            return;
        }
        if (sender is not Button btn || btn.Tag is not int patIdx) return;

        // 从缓存的 A11yElement 取对应 Pattern（A11yElement 已在悬停/烧杯时填充 Patterns 数据）
        if (_detailsA11yElement.Patterns is null || patIdx < 0 || patIdx >= _detailsA11yElement.Patterns.Count)
        {
            TxtStatus.Text = "Pattern 信息不可用（元素可能已销毁）";
            return;
        }
        var capturedPattern = _detailsA11yElement.Patterns[patIdx];
        string patternName = capturedPattern.Name;

        // ★ 执行前重解析实时元素：SelectAction 的 POI context 会被下一次捕获替换，
        //   缓存 A11yElement.Patterns 里的 COM 引用随即失效（调用直接抛 0x80131509 / 0x80040201）。
        //   用捕获时的矩形中心 ElementFromPoint 重取，并用 RuntimeId（或矩形）确认是同一个元素。
        var element = _detailsA11yElement;
        var pattern = capturedPattern;
        var liveEl = ResolveLiveDetailsElement();
        if (liveEl is not null && FindPatternByName(liveEl, patternName) is { } freshPattern)
        {
            element = liveEl;
            pattern = freshPattern;
        }
        else if (liveEl is null)
        {
            TxtStatus.Text = "元素已失效，暂用捕获时的引用；若执行失败请把鼠标移回该元素重新捕获";
        }

        // 打开 Actions 对话框
        var dlg = new Controls.PatternActionDialog(element, pattern) { Owner = this };

        // ★ 录制中：执行完成后自动追加到录制脚本
        if (RecordingPanel != null)
        {
            // 从 PatternItem.Tag 获取方法名（PatternAction_Click 设置的 btn.Tag=patIdx，但需要实际方法名）
            // 通过 patIdx 在 pattern 的 Methods 中查找——更可靠的方式是在闭包中捕获
            dlg.ActionExecuted += (result) =>
            {
                // 计算当前元素的 ElementPath（无条件尝试：UniqueId>0 用 UniqueId 查找，否则用矩形/属性兜底）
                string elemPath = "";
                string elemName = "";
                try { elemName = TreeSampler.ReadName(element) ?? ""; } catch { }

                // ★ 无条件计算 ElementPath（不再要求 UniqueId > 0）
                if (_currentTree is not null)
                {
                    // 优先用矩形匹配（最稳定），其次用属性匹配
                    var rectStr = _detailsElemBoundingRect;
                    if (!string.IsNullOrEmpty(rectStr))
                    {
                        var byRect = ElementMatcher.FindByRect(_currentTree, rectStr, _detailsElemControlType);
                        if (byRect is not null)
                            elemPath = ElementMatcher.BuildPath(_currentTree, byRect.Id) ?? "";
                    }
                    // 矩形未命中时：尝试用 Name+ControlType 属性精确匹配
                    if (string.IsNullOrEmpty(elemPath) && !string.IsNullOrEmpty(elemName))
                    {
                        var exact = ElementMatcher.FindExact(
                            _currentTree.Order.Select(id => _currentTree.Nodes[id]),
                            elemName, _detailsElemAutomationId, _detailsElemControlType);
                        if (exact is not null)
                            elemPath = ElementMatcher.BuildPath(_currentTree, exact.Id) ?? "";
                    }
                }

                // ★ 获取实际方法名（从对话框当前选中 Tab 的 PatternActionView）
                string methodName = "Unknown";
                if (dlg.TcActions.SelectedItem is TabItem ti && ti.Content is PatternActionView pav)
                    methodName = pav.MethodName;

                UiTreeMonitor.Core.AppLog.Write("RECORD", $"RecordAction: {methodName}() on [{elemName}] path={elemPath} success={result.Success}");

                RecordingPanel.RecordAction(new UiTreeMonitor.Core.Models.ActionRecord
                {
                    Timestamp = DateTime.Now,
                    ElementPath = elemPath,
                    ElementName = elemName,
                    PatternName = patternName,
                    MethodName = methodName,    // ★ 实际方法名（非 ReturnValue）
                    Parameters = null,         // TODO: 从 PatternActionView 获取实际参数值
                    Success = result.Success,
                    Result = result.Error ?? result.ReturnValue?.ToString()
                });
            };
        }

        dlg.ShowDialog();
    }

    /// <summary>
    /// 树节点选中后，尝试把快照节点"复活"成实时 A11yElement：
    /// 用节点矩形中心 ElementFromPoint 取元素，RuntimeId（读不到时矩形相等）校验是同一元素，
    /// 然后重建 Details（含实时 Patterns，Actions 便可执行）。取不到就保持快照视图。
    /// </summary>
    private void AttachLiveElementForNode(TreeNodeViewModel vm)
    {
        if (_currentTarget is null || string.IsNullOrEmpty(vm.BoundingRectangle)) return;
        var parts = vm.BoundingRectangle.Split(',');
        if (parts.Length != 4) return;
        int l, t, r, b;
        if (!int.TryParse(parts[0], out l) || !int.TryParse(parts[1], out t)
            || !int.TryParse(parts[2], out r) || !int.TryParse(parts[3], out b)) return;
        if (r - l <= 0 || b - t <= 0) return; // 不可见/无尺寸的节点取不到

        try
        {
            using var session = UiTreeMonitor.Core.Uia.UiaSession.Create();
            var el = session.GetElementFromPoint((l + r) / 2, (t + b) / 2);
            if (el is null) return;

            var rid = TreeSampler.ReadRuntimeId(el);
            bool same = !string.IsNullOrEmpty(vm.RuntimeId) && rid == vm.RuntimeId;
            if (!same)
            {
                var er = el.BoundingRectangle;
                same = er.Left == l && er.Top == t && er.Right == r && er.Bottom == b;
            }
            if (!same) return; // 取到的是被遮挡的别的元素

            try { el.PopulateAllPropertiesWithLiveData(); } catch { }
            _detailsA11yElement = el; // Actions / 录制可用
            var (props, pats) = TreeNodeViewModel.FromA11yElement(el, vm.ProcessName);
            PropertiesGrid.ItemsSource = props;
            PatternsTree.ItemsSource = pats;
        }
        catch { /* 元素已不可用：保持快照视图 */ }
    }

    /// <summary>
    /// 重新解析"Details 当前元素"的实时引用。
    /// 背景：鼠标捕获拿到的 A11yElement 由 SelectAction 的 POI context 持有，下一次捕获会替换并清理它，
    /// 缓存里 A11yElement.Patterns 中的 COM 引用随之失效 —— 之后点 Actions 就会抛
    /// 0x80131509 / 0x80040201。这里用捕获时的元素矩形中心做 ElementFromPoint 重取，
    /// 再用 RuntimeId（读不到时用矩形相等）确认是同一条元素，保证拿到新鲜 Pattern。
    /// </summary>
    private Axe.Windows.Core.Bases.A11yElement? ResolveLiveDetailsElement()
    {
        if (_lastHoverResult is not { IsValid: true, BoundingRectangle: { } rect }) return null;
        if (rect.Width <= 0 || rect.Height <= 0) return null;

        int cx = rect.Left + rect.Width / 2;
        int cy = rect.Top + rect.Height / 2;
        try
        {
            using var session = UiTreeMonitor.Core.Uia.UiaSession.Create(); // UI 线程是 STA
            var el = session.GetElementFromPoint(cx, cy);
            if (el is null) return null;

            var rid = TreeSampler.ReadRuntimeId(el);
            bool same = !string.IsNullOrEmpty(_lastHoverResult.RuntimeId) && rid == _lastHoverResult.RuntimeId;
            if (!same)
            {
                // RuntimeId 读不到（少数 provider）：退回矩形完全相等
                try
                {
                    var r = el.BoundingRectangle;
                    same = r.Left == rect.Left && r.Top == rect.Top && r.Right == rect.Right && r.Bottom == rect.Bottom;
                }
                catch { same = false; }
            }
            if (!same) return null;

            try { el.PopulateAllPropertiesWithLiveData(); } catch { /* Patterns 填充失败时仍可用基础属性 */ }
            return el;
        }
        catch { return null; }
    }

    /// <summary>在元素上按名称找 Pattern（重解析后 Pattern 顺序可能与捕获时不同，必须按名字匹配）。</summary>
    private static Axe.Windows.Core.Bases.A11yPattern? FindPatternByName(Axe.Windows.Core.Bases.A11yElement el, string name)
    {
        try
        {
            if (el.Patterns is null) return null;
            foreach (var p in el.Patterns)
                if (p.Name == name) return p;
        }
        catch { /* 元素已失效 */ }
        return null;
    }

    /// <summary>回放时的元素解析器：只认 spec 定位串（契约：回放契约重构方案 §6.2）。
    /// spec:v2（逐层 path+sig）与捕获 spec（rid 精确）经 ResolveBySpec；其余定位串（v1 旧脚本、
    /// 裸名称等）一律显式失败——不做任何模糊兜底，宁可失败也不猜。</summary>
    private Axe.Windows.Core.Bases.A11yElement? ResolveElementForPlayback(string elementPath)
    {
        if (elementPath.StartsWith("spec:", StringComparison.Ordinal))
        {
            // ★ 弹出菜单/对话框是**异步**出现的：上一步刚 Expand 了菜单，菜单项要 200~500ms 才真正
            //   进入 UIA 树。单次探测会直接判"元素未找到"，表现为浏览器回放随机失败（GitHub 弹出
            //   菜单第 2 步实测）。短重试：命中即返回（零额外开销），只有真没命中才等这 400ms。
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var bySpec = ResolveBySpec(elementPath);
                if (bySpec is not null) return bySpec;
                if (attempt < 2)
                {
                    System.Threading.Thread.Sleep(200);
                    Log($"ResolveElement: spec 第 {attempt + 1} 次未命中 → 200ms 后重试（等弹出菜单进 UIA 树）");
                }
            }
            // ★ spec 未命中（元素已消失/结构变化）→ 跳过该步：绝不盲目兜底到窗口根元素执行
            //   （曾把 SetValue(null) 打到窗口根上；ActionReplayer 对 null 记失败并继续）
            Log("ResolveElement: spec 未命中 → 跳过该步（不对窗口根元素盲目执行）");
            return null;
        }

        // ★ 非 spec 定位串（旧格式 / 空串 / 其他格式）：契约外一律失败（fail-closed）。
        //   coord:v1 已被 pixels 路线替代（spec v3 阶段③），在 ActionReplayer/RecordingTaskRunner
        //   分流前拦截，不会走到这里。
        Log($"ResolveElement: 非 spec 定位串（旧格式已停用，仅支持 spec:v3）→ 失败: '{Trunc(elementPath, 60)}'");
        Core.Uia.PlaybackResolve.SetDetail("定位串不是 spec（旧格式已停用，请重新录制为 spec:v3）");
        return null;
    }

    /// <summary>解析录制 spec 并在候选窗口中精确定位元素（零模糊兜底，回放契约重构方案 §6.2）：
    /// · spec:v2 带 path/sig → 逐层身份校验（verified/weak/drifted 三态，drifted 一个动作都不发）；
    /// · 无 path/sig 但带 rid（截图/触发器捕获 spec）→ RuntimeId 精确匹配；
    /// · spec:v1 / 无身份信息 → 显式失败（旧契约已停用，提示重录）。</summary>
    private Axe.Windows.Core.Bases.A11yElement? ResolveBySpec(string spec)
    {
        try
        {
            var f = Core.Uia.SpecV2.Parse(spec);

            // ★ 旧格式显式拒绝（spec v3 拍板：不做旧格式兼容）——v1/v2 一律失败提示重录，不静默按旧语义执行。
            if (f.Version != "v3")
            {
                var legacyMsg = $"spec 格式过期（{f.Version}；v3 起要求 route 路线声明），请重新录制该任务";
                Log($"ResolveBySpec: {legacyMsg}（spec: {Trunc(spec, 60)}）");
                Core.Uia.PlaybackResolve.SetDetail(legacyMsg);
                return null;
            }
            // ★ v3 缺 route 声明（录制端产物不完整）→ 拒绝；pixels 路线不经 UIA 元素定位（走动作回放的
            //   pixels 通道），进了这个解析器即路线错置 → 拒绝。
            if (f.Route != Core.Models.Routes.Structure)
            {
                var routeMsg = f.Route.Length == 0
                    ? "spec:v3 缺 route 路线声明（录制产物不完整），请重新录制该步"
                    : $"route={f.Route} 不经 UIA 元素定位（pixels 路线由动作回放通道执行），请重新录制该步";
                Log($"ResolveBySpec: {routeMsg}（spec: {Trunc(spec, 60)}）");
                Core.Uia.PlaybackResolve.SetDetail(routeMsg);
                return null;
            }

            // 期望矩形（未移动窗口时的窗口枚举线索；移动后失效不惩罚）
            var hasRect = f.HasRect;
            int rl = f.RectLeft, rt = f.RectTop, rr = f.RectRight, rb = f.RectBottom;

            // ★ 目标窗口不是回放的硬前提：录制用"随鼠标捕获"（静默捕获）时并不设置目标窗口。
            var hasTarget = _currentTarget is not null && _currentTarget.Handle != IntPtr.Zero;

            // ★ 通道一：逐层 path+sig 身份校验（verified/weak → 命中，weak 经 PlaybackResolve 记账；
            //   drifted → 一个动作都不发，逐层差异 + 同窗候选随失败消息带出——fail-closed）。
            if (f.HasPathSig)
            {
                var query = new Core.Uia.SpecQuery
                {
                    AutomationId = f.AutomationId,
                    Name = f.Name,
                    ControlType = f.ControlType,
                };
                var lastDetail = "";
                var candidateDetails = new List<string>();
                var candidates = CandidateWindows(f, hasTarget, hasRect, rl, rt, rr, rb);
                var ridFallbackApplicable = Core.Uia.SpecResolver.RidFastPathApplicable(f.HasPathSig, f.RuntimeId, f.Sig!);

                // ★ 标题优先排序（2026-12-19 二轮拍板）：标题与 spec 一致的窗口排最前（只排序不
                //   剔除——标题漂移不误杀，仍走完整校验链）。弹窗/新窗场景它是第一顺位 ms 级
                //   verified；无关窗口（德擎/参考臂等）不再挡在前面。GetWindowText 微秒级。
                if (f.Title.Length > 0)
                    candidates = candidates
                        .OrderBy(h => Core.Uia.PixelRouteWin32.GetTitle(h) == f.Title ? 0 : 1)
                        .ToList();

                foreach (var h in candidates)
                {
                    try
                    {
                        // ★ v3 排序契约（2026-12-19 根因分析拍板）：path+sig 先行——它沿 path 下行，
                        //   第 0 层 sig 不符即 ms 级否定一个窗口，与"rid 仅建议性加速锚"定位一致。
                        var hit = Core.Uia.SpecResolver.FindByPathSig(h, f.Path!, f.Sig!, query, out var verdict, out var vdetail);
                        if (hit is not null)
                        {
                            Log($"ResolveBySpec: {vdetail} (hwnd {h}) → 回放目标");
                            Core.Uia.PlaybackResolve.SetDetail(
                                verdict.Kind == Core.Uia.PathVerifyKind.Weak ? vdetail : "");
                            return hit;
                        }
                        candidateDetails.Add($"hwnd {h}: {vdetail}");
                        lastDetail = vdetail;
                    }
                    catch { /* 窗口可能已关闭 */ }
                }

                // ★ rid 二扫兜底：整轮 path+sig 全部失败后统一做一轮（此前按窗即时兜底，miss 场景
                //   每窗各付一次全子树遍历 = 结构性白扫描，真机实测收益趋零；收敛为二扫后每轮最多
                //   付一次）。层序整体漂移时由它救回；命中仍须叶子层 sig 校验（命中≠放行，防 hwnd 回收误指）。
                if (ridFallbackApplicable)
                {
                    foreach (var h in candidates)
                    {
                        try
                        {
                            var fast = Core.Uia.SpecResolver.FindByRuntimeId(h, f.RuntimeId, out var fastDetail, f.Sig!);
                            if (fast is not null)
                            {
                                Log($"ResolveBySpec: {fastDetail} (hwnd {h}) → 回放目标");
                                Core.Uia.PlaybackResolve.SetDetail("");
                                return fast;
                            }
                        }
                        catch { /* 窗口可能已关闭 */ }
                    }
                }

                // ★ 逐候选全量记录（只留最后一个会掩盖正确窗口上的真实失败原因）
                var allDetails = string.Join(" ┃ ", candidateDetails);
                var ridNote = ridFallbackApplicable ? "；rid 二扫亦未命中" : "";
                Log($"ResolveBySpec: path+sig 判定 drifted → 拒绝执行该步（不做模糊兜底）。逐候选: {allDetails}{ridNote}");
                Core.Uia.PlaybackResolve.SetDetail(lastDetail.Length > 0 ? lastDetail : "path+sig drifted");
                return null;
            }

            // ★ 通道二：无 path/sig 但有 rid（截图/触发器捕获 spec）→ RuntimeId 精确匹配（无评分）。
            if (f.RuntimeId.Length > 0)
            {
                var lastDetail = "";
                var candidateDetails = new List<string>();
                foreach (var h in CandidateWindows(f, hasTarget, hasRect, rl, rt, rr, rb))
                {
                    try
                    {
                        var hit = Core.Uia.SpecResolver.FindByRuntimeId(h, f.RuntimeId, out var rdetail);
                        if (hit is not null)
                        {
                            Log($"ResolveBySpec: {rdetail} (hwnd {h}) → 回放目标");
                            Core.Uia.PlaybackResolve.SetDetail("");
                            return hit;
                        }
                        candidateDetails.Add($"hwnd {h}: {rdetail}");
                        lastDetail = rdetail;
                    }
                    catch { /* 窗口可能已关闭 */ }
                }
                Log($"ResolveBySpec: rid 精确匹配未命中（元素已重建/结构已变）→ 拒绝执行该步。逐候选: {string.Join(" ┃ ", candidateDetails)}");
                Core.Uia.PlaybackResolve.SetDetail(lastDetail.Length > 0 ? lastDetail : "rid 未命中");
                return null;
            }

            // ★ 无身份信息：v1 旧脚本已停用（契约内没有"按属性评分猜"这条通道）。
            var msg = f.Version == "v1"
                ? "spec:v1 旧脚本已停用（v2 契约无模糊兜底），请重新录制该任务"
                : "spec 无逐层身份（path/sig）且无 rid，无法精确定位，请重新录制";
            Log($"ResolveBySpec: {msg}（spec: {Trunc(spec, 60)}）");
            Core.Uia.PlaybackResolve.SetDetail(msg);
            return null;
        }
        catch (Exception ex)
        {
            Log($"ResolveBySpec: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }

    /// <summary>v2 的候选窗口序列（去重保序）：目标窗口 → 录制 pid 的可见顶层窗（弹窗/主窗都可），
    /// → 同进程名可见顶层窗（应用重启后 pid 已变时靠它认亲）→ rect 中心反查窗口（含 GA_ROOT）。
    /// ★ 排除本工具自己的窗口：录制工具自身界面元素与被测应用无关，rect 中心反查落在监控工具
    ///   上时（录制时它就在被测窗口旁边），不排除会把诊断信息污染成自己控件的差异。</summary>
    private List<IntPtr> CandidateWindows(Core.Uia.SpecFields f, bool hasTarget, bool hasRect,
        int rl, int rt, int rr, int rb)
    {
        var selfPid = (uint)Environment.ProcessId;
        bool IsSelf(uint pid) => pid == selfPid;

        var hwnds = new List<IntPtr>();
        if (hasTarget && _currentTarget is not null) hwnds.Add(_currentTarget.Handle);
        if (f.Pid > 0) hwnds.AddRange(EnumTopLevelVisible(h => { GetWindowThreadProcessId(h, out var pp); return pp == f.Pid && !IsSelf(pp); }));
        if (f.Proc.Length > 0)
            hwnds.AddRange(EnumTopLevelVisible(h =>
            {
                GetWindowThreadProcessId(h, out var pp);
                if (IsSelf(pp)) return false;
                try { return string.Equals(System.Diagnostics.Process.GetProcessById((int)pp).ProcessName, f.Proc, StringComparison.OrdinalIgnoreCase); }
                catch { return false; }
            }));
        if (hasRect && rr > rl)
        {
            var seed = WindowFromPoint((rl + rr) / 2, (rt + rb) / 2);
            hwnds.Add(seed);
            hwnds.Add(RootOf(seed));
        }

        var seen = new HashSet<IntPtr>();
        var result = new List<IntPtr>();
        foreach (var h in hwnds)
        {
            if (h == IntPtr.Zero || seen.Contains(h)) continue;
            // rect 中心反查的种子可能命中自身进程窗口（录制工具紧贴被测窗口时）——过滤掉
            GetWindowThreadProcessId(h, out var seedPid);
            if (IsSelf(seedPid)) continue;
            seen.Add(h);
            result.Add(h);
        }
        return result;
    }

    /// <summary>枚举所有满足条件的可见顶层窗口。</summary>
    private List<IntPtr> EnumTopLevelVisible(Func<IntPtr, bool> predicate)
    {
        var list = new List<IntPtr>();
        try
        {
            EnumWindows((h, _) =>
            {
                if (IsWindowVisible(h) && predicate(h)) list.Add(h);
                return true;
            }, IntPtr.Zero);
        }
        catch { /* 枚举失败按空处理 */ }
        return list;
    }
    
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc cb, IntPtr lp);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr hwnd);
    private delegate bool EnumWindowsProc(IntPtr hwnd, IntPtr lp);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point { public int X; public int Y; }
    [DllImport("user32.dll", EntryPoint = "WindowFromPoint")]
    private static extern IntPtr WindowFromPointNative(Win32Point p);
    [DllImport("user32.dll")]
    private static extern IntPtr GetAncestor(IntPtr hwnd, uint flags);
    private const uint GA_ROOT = 2;

    private static IntPtr WindowFromPoint(int x, int y) =>
        WindowFromPointNative(new Win32Point { X = x, Y = y });

    private static IntPtr RootOf(IntPtr hwnd)
    {
        try { return hwnd == IntPtr.Zero ? IntPtr.Zero : GetAncestor(hwnd, GA_ROOT); }
        catch { return IntPtr.Zero; }
    }

    /// <summary>初始化 UIA 桌面元素上下文（ListenAction 的前置条件）。</summary>
    /// <remarks>
    /// ListenAction.CreateInstance 内部可能需要桌面元素引用。
    /// 若启动时未初始化，EventListenerCore.Start() 会抛异常并给出明确诊断。
    /// </remarks>
    private static void InitDesktopElementContext()
    {
        try
        {
            // ★ 预热 UIA：访问 RootElement 确保 UIA COM 已初始化（STA 线程）
            var _ = System.Windows.Automation.AutomationElement.RootElement;
            Log($"InitDesktopElementContext → OK (UIA COM initialized)");
        }
        catch (Exception ex)
        {
            Log($"InitDesktopElementContext → WARNING: {ex.GetType().Name}: {ex.Message}");
        }
    }

    private void PatternsTree_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        // 找到右键点击的 TreeViewItem（TreeView.SelectedItem 是只读的，用临时变量传给 ContextMenu）
        // ★ Pattern 的子项是 PropertyItem（HierarchicalDataTemplate ItemsSource=SubProperties）
        // 用户可能右键 Pattern 本身，也可能右键其子属性（如 ValuePattern 下的 Value）
        var dep = e.OriginalSource as DependencyObject;
        while (dep is not null and not TreeViewItem)
            dep = VisualTreeHelper.GetParent(dep);
        if (dep is TreeViewItem tvi)
        {
            if (tvi.DataContext is PatternItem || tvi.DataContext is PropertyItem)
                _rightClickedItem = tvi.DataContext;
        }
    }

    /// <summary>判断属性是否为文本类（适合用正则提取值变化）。</summary>
    private static bool IsTextProperty(string name) => name switch
    {
        "Name" or "Value" or "HelpText" or "ItemStatus" or "AccessKey" or "ToggleState" or "RangeValue" => true,
        _ => false,
    };

    /// <summary>
    /// 在 PatternsTree 中查找右键项的父 PatternItem 名称。
    /// 用于构造完整属性路径（如 "ValuePattern.Value"）。
    /// </summary>
    private string? FindParentPatternItem()
    {
        // 遍历 PatternsTree 的 TreeViewItem，找 DataContext 为 PropertyItem 且匹配 _rightClickedItem 的
        // 其父级 TreeViewItem 的 DataContext 就是 PatternItem
        foreach (var root in PatternsTree.Items.OfType<object>())
        {
            var result = FindParentPatternRecursive(PatternsTree.ItemContainerGenerator.ContainerFromItem(root) as TreeViewItem);
            if (result is not null) return result;
        }
        return null;
    }

    private string? FindParentPatternRecursive(TreeViewItem? item)
    {
        if (item is null) return null;
        // 检查子项中是否有 _rightClickedItem
        foreach (var child in item.Items.OfType<object>())
        {
            var childTvi = item.ItemContainerGenerator.ContainerFromItem(child) as TreeViewItem;
            if (childTvi?.DataContext == _rightClickedItem && item.DataContext is PatternItem pat)
                return pat.Name;
            if (childTvi is not null)
            {
                var deep = FindParentPatternRecursive(childTvi);
                if (deep is not null) return deep;
            }
        }
        return null;
    }

    // ========== 任务管理 ==========
    private void BtnAddTask_Click(object sender, RoutedEventArgs e)
    {
        // 旧入口保留兼容：如果没有选中节点，提示用户用右键
        if (_selectedNode is null)
        {
            TxtStatus.Text = "请先在左侧 Details 面板右键属性/Pattern →「添加为监控对象」";
            return;
        }
        // 兜底：直接用当前选中节点的 Name 属性
        CreateMonitorTask(
            monitorProp: "Name",
            processName: _selectedNode.ProcessName ?? _currentTarget?.ProcessName ?? "",
            intervalMs: 1000,
            durationSec: 0,
            taskName: $"{_selectedNode.ProcessName ?? "app"}-Name");
    }

    /// <summary>启动实时值刷新定时器（每个运行中的任务一个）。</summary>
    private readonly Dictionary<Guid, DispatcherTimer> _refreshTimers = new();
    
    private void StartValueRefreshTimer(TaskListItem item)
    {
        if (_refreshTimers.ContainsKey(item.Config.Id)) return;
        
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(item.IntervalMs) };
        timer.Tick += (_, _) => RefreshMonitorValue(item);
        _refreshTimers[item.Config.Id] = timer;
        timer.Start();
        
        // ★ 日志：订阅采样事件
        var host = _scheduler.GetHost(item.Config.Id);
        System.Diagnostics.Debug.WriteLine($"[MONITOR] StartValueRefresh: task={item.Name}, host={(host?.GetType().Name ?? "null")}, host.State={host?.State}");
        if (host is not null)
        {
            host.SampleTaken += (_, ev) =>
            {
                // 仅刷新 UI（INPC 实时生效）；写盘走 saver 内存缓冲（后台批量，不占 UI/采集线程）
                Dispatcher.Invoke(() =>
                {
                    item.SampleCount++;
                    item.LastSampleTime = DateTime.Now.ToString("HH:mm:ss.fff");
                    // ★ 当前值列实时显示采样值（Records 已应用提取规则 → 值1, 值2, 值3…）
                    var vals = string.Join(", ", ev.Sample.Records.Select(r => r.Value));
                    if (vals.Length > 0) item.CurrentValue = vals;
                });
                _saver.Enqueue(item.Config.Id, item.Config.Name, ev.Sample.Records);
            };
            System.Diagnostics.Debug.WriteLine($"[MONITOR] 已订阅SampleTaken事件: task={item.Name}");
            host.StateChanged += (_, s) => Dispatcher.Invoke(() =>
            {
                item.State = s.ToString();
                if (s is TaskRunState.Stopped or TaskRunState.Completed or TaskRunState.Error)
                {
                    _saver.FlushAll(); // 任务结束时立即写出该任务剩余数据
                    StopValueRefreshTimer(item.Config.Id); // 终态后当前值不再变动
                    if (s == TaskRunState.Completed && item.DurationSec > 0)
                        TxtStatus.Text = $"任务 [{item.Name}] 已完成（{item.DurationSec} 秒）";
                }
            });
        }
        
        _configStore.Save(item.Config);
    }

    /// <summary>刷新单个任务的监控值（重新抓取目标元素属性）。停止/完成/出错后不再刷新（当前值保持最后采样值）。</summary>
    private void RefreshMonitorValue(TaskListItem item)
    {
        try
        {
            // ★ 停止采集后当前值不再变动（需求1）：仅 Running 状态刷新
            if (!string.Equals(item.State, "Running", StringComparison.OrdinalIgnoreCase)) return;

            if (_currentTarget is null || _currentTree is null)
            {
                System.Diagnostics.Debug.WriteLine($"[MONITOR] RefreshValue跳过: _currentTarget={_currentTarget is null}");
                return;
            }
            
            // 在后台线程抓取目标窗口树，找到匹配元素后读取属性值
            var thread = new Thread(() =>
            {
                try
                {
                    using var session = UiaSession.Create();
                    var snap = new TreeSampler().CaptureWindow(session, _currentTarget);
                    if (snap is null || snap.NodeCount == 0) 
                    { 
                        System.Diagnostics.Debug.WriteLine($"[MONITOR] CaptureWindow返回空: task={item.Name}"); 
                        return; 
                    }
                    
                    // 定位目标节点：结构路径优先（唯一锁定，不受值变化/ID 重复影响）；未配置/失效时精确属性匹配
                    var t = item.Config.Target;
                    ElementNode? matchNode = null;
                    if (!string.IsNullOrEmpty(t.ElementPath))
                        matchNode = ElementMatcher.FindByPath(snap, t.ElementPath);
                    if (matchNode is null)
                    {
                        var nodes = snap.Nodes.Values.Where(n => n.ProcessId == _currentTarget.ProcessId);
                        matchNode = ElementMatcher.FindExact(nodes, t.ElementName, t.ElementAutomationId, t.ElementControlType);
                    }
                    
                    if (matchNode is not null)
                    {
                        // GetProperty 已支持 "ValuePattern.Value" 带点路径（ElementNode.GetProperty）
                        var foundVal = matchNode.GetProperty(item.MonitorProperty);
                        // ★ 多规则任务：当前值列显示 值1, 值2, 值3…（应用提取规则后的各值）
                        var display = foundVal is not null && item.Config.Extractors is { Count: > 0 }
                            ? string.Join(", ", ValueExtractor.ExtractAll(foundVal, item.Config.Extractors))
                            : foundVal ?? "-";
                        Dispatcher.Invoke(() => item.CurrentValue = display);
                    }
                }
                catch { /* 单次刷新失败不影响后续 */ }
            })
            { IsBackground = true };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();
        }
        catch { /* 定时器异常 */ }
    }

    private void StopValueRefreshTimer(Guid configId)
    {
        if (_refreshTimers.TryGetValue(configId, out var timer))
        {
            timer.Stop();
            _refreshTimers.Remove(configId);
        }
    }

    // ========== 任务操作（右键菜单 + 全局按钮） ==========

    /// <summary>右键任务行：先选中该行再弹菜单（菜单命令作用于选中项）。</summary>
    private void TaskList_MouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        var dep = e.OriginalSource as DependencyObject;
        while (dep is not null and not ListViewItem)
            dep = VisualTreeHelper.GetParent(dep);
        if (dep is ListViewItem row && row.DataContext is TaskListItem item)
        {
            // 多选模式：右键点在已选中的行上保留多选（用于成组操作），点在未选中的行上收敛为单选
            if (!TaskList.SelectedItems.Contains(item))
                TaskList.SelectedItem = item;
        }
    }

    /// <summary>右键菜单打开时按任务状态置灰无效项：Running→"启动/继续"灰；Idle/Stopped→"停止"灰。
    /// 多选项："同步启动"需选中≥2个且均未运行；"合并导出数据图"需选中≥2个。</summary>
    private void TaskContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        var item = TaskList.SelectedItem as TaskListItem;
        bool running = item is not null && string.Equals(item.State, "Running", StringComparison.OrdinalIgnoreCase);
        bool idle = item is not null && string.Equals(item.State, "Idle", StringComparison.OrdinalIgnoreCase);
        MenuStartTask.IsEnabled = item is not null && !running;       // 运行中不可再启动
        MenuStopTask.IsEnabled = running;                            // 未启动/已停止不可停止
        MenuResumeTask.IsEnabled = item is not null && !running && !idle; // 仅已停止过的任务可继续

        var selected = TaskList.SelectedItems.OfType<TaskListItem>().ToList();
        MenuSyncStart.IsEnabled = selected.Count >= 2
            && selected.All(s => !string.Equals(s.State, "Running", StringComparison.OrdinalIgnoreCase));
        MenuMergeReport.IsEnabled = selected.Count >= 2;
        MenuAddTaskByCapture.IsEnabled = !_capturing && !_silentCapturing; // 任一捕获进行中不可再发起（互斥）
    }

    /// <summary>同步启动选中的多个任务：先弹窗统一设置采集间隔/监控时长/数据保存方式（组内强制一致），
    /// 再成组启动（统一节拍、时间戳严格同刻、同窗口共享一次抓树）。停止后可重新框选再同步启动。</summary>
    private void MenuSyncStart_Click(object sender, RoutedEventArgs e)
    {
        var items = TaskList.SelectedItems.OfType<TaskListItem>().ToList();
        if (items.Count < 2)
        {
            TxtStatus.Text = "同步启动需先选中至少 2 个任务（Ctrl/Shift 多选）";
            return;
        }
        if (items.Any(s => string.Equals(s.State, "Running", StringComparison.OrdinalIgnoreCase)))
        {
            TxtStatus.Text = "选中任务里有正在运行的，请先停止后再同步启动";
            return;
        }

        // 弹窗统一设置组参数（默认回填：间隔取组内最大配置值）
        var dlg = new SyncStartOptionsDialog { Owner = this };
        dlg.TxtIntervalValue.Text = items.Max(i => i.IntervalMs).ToString();
        if (dlg.ShowDialog() != true || !dlg.Result.Confirmed)
        {
            TxtStatus.Text = "已取消同步启动";
            return;
        }
        var opt = dlg.Result;

        // ★ 同窗口冲突检测：组内任务的窗口若与"正在运行的其他独立任务"是同一窗口，
        // 两路会并发抓同一窗口（UIA 服务端排队）互相拖慢、双方采样都变慢——警告但不阻止
        var groupIds = items.Select(i => i.Config.Id).ToHashSet();
        var groupHandles = new HashSet<long>();
        foreach (var item in items)
        {
            var info = TargetResolver.Resolve(item.Config.Target);
            if (info is not null) groupHandles.Add(info.Handle.ToInt64());
        }
        var conflicted = new List<string>();
        foreach (var other in _taskItems.Where(t =>
                     string.Equals(t.State, "Running", StringComparison.OrdinalIgnoreCase) && !groupIds.Contains(t.Config.Id)))
        {
            var host = _scheduler.GetHost(other.Config.Id);
            if (host is not UiTreeMonitor.Hosting.ThreadHost th) continue;
            var info = TargetResolver.Resolve(th.Task.Target);
            if (info is not null && groupHandles.Contains(info.Handle.ToInt64()))
                conflicted.Add(other.Name);
        }
        if (conflicted.Count > 0)
            TxtStatus.Text = $"⚠ 独立任务 [{string.Join(", ", conflicted)}] 正在抓同一窗口，会与同步组互相拖慢——建议先停止它们再同步采集";

        // 参数应用到全组（配置/落盘策略/列表显示一致——同步组"一定一致"）
        foreach (var item in items)
        {
            item.Config.Timer.IntervalMs = opt.IntervalMs;
            item.Config.TimeBox = opt.DurationSec > 0
                ? new TimeBoxSpec { Boxes = new ITimeBoxSpec[] { new DurationTimeBoxSpec { Seconds = opt.DurationSec } } }
                : new TimeBoxSpec();
            item.IntervalMs = opt.IntervalMs;
            item.DurationSec = opt.DurationSec;
            _saver.SetPolicy(item.Config.Id, item.Name, new SavePolicy(opt.SaveBatchPoints, opt.SaveIntervalSec),
                monitorTarget: item.MonitorProperty,
                valueCount: item.Config.Extractors.Count > 0 ? item.Config.Extractors.Count : 1);
        }

        var (groupId, syncIndex) = _scheduler.StartSync(items.Select(i => i.Config.Id).ToList(),
            intervalMs: opt.IntervalMs, durationSec: opt.DurationSec);
        if (groupId is null)
        {
            TxtStatus.Text = "同步启动失败（需 ≥2 个线程模式任务且均未运行）";
            return;
        }
        // 同组同色标识：组列色点 + "同步器N" 标签 + 行背景淡色（颜色按组序号循环取色）
        var (dot, row) = SyncGroupBrushes(syncIndex);
        foreach (var it in items)
        {
            it.SyncGroupTag = $"同步器{syncIndex}";
            it.SyncGroupDotBrush = dot;
            it.SyncGroupRowBrush = row;
        }
        foreach (var it in items) it.State = "Running";
        var saveDesc = opt.SaveBatchPoints == int.MaxValue
            ? $"每 {opt.SaveIntervalSec} 秒落盘" : $"每 {opt.SaveBatchPoints} 点落盘";
        TxtStatus.Text = $"已同步启动 {items.Count} 个任务：统一 {opt.IntervalMs}ms 节拍" +
                         $"{(opt.DurationSec > 0 ? $"、时长 {opt.DurationSec}s" : "、无限时长")}、{saveDesc}（严格同刻采样），" +
                         $"组标识「同步器{syncIndex}」。多选后右键「合并导出数据报告」可导出到同一文件夹。";
    }

    // ==== 同步组配色：同组同色（组1绿、组2橙、组3蓝…循环），色点用实色、行背景用 ~16% 透明浅色 ====
    private static readonly System.Windows.Media.Color[] SyncPalette =
    {
        System.Windows.Media.Color.FromRgb(0x2E, 0x9E, 0x44), // 绿
        System.Windows.Media.Color.FromRgb(0xE8, 0x84, 0x2A), // 橙
        System.Windows.Media.Color.FromRgb(0x3D, 0x78, 0xD8), // 蓝
        System.Windows.Media.Color.FromRgb(0x9C, 0x4D, 0xC8), // 紫
        System.Windows.Media.Color.FromRgb(0x1F, 0xA0, 0xA8), // 青
        System.Windows.Media.Color.FromRgb(0xD8, 0x46, 0x7E), // 玫红
    };

    /// <summary>按组序号取（色点画刷, 行背景画刷）；序号循环取色。</summary>
    private static (System.Windows.Media.SolidColorBrush Dot, System.Windows.Media.SolidColorBrush Row)
        SyncGroupBrushes(int syncIndex)
    {
        var c = SyncPalette[(syncIndex - 1) % SyncPalette.Length];
        var dot = new System.Windows.Media.SolidColorBrush(c);
        var row = new System.Windows.Media.SolidColorBrush(
            System.Windows.Media.Color.FromArgb(0x2A, c.R, c.G, c.B));
        dot.Freeze();
        row.Freeze();
        return (dot, row);
    }

    /// <summary>合并导出多个任务的数据报告：一个总目录（当日数据目录下 merged_report_时刻），
    /// 内含每任务子目录（data.csv/metadata.json/report.html）+ 全组合并走势图 merged_chart.png + summary.txt。
    /// 同步组任务时间戳严格同刻，合并图时间轴精确对齐。</summary>
    private void MenuMergeReport_Click(object sender, RoutedEventArgs e)
    {
        var items = TaskList.SelectedItems.OfType<TaskListItem>().ToList();
        if (items.Count < 2)
        {
            TxtStatus.Text = "合并导出需先选中至少 2 个任务（Ctrl/Shift 多选）";
            return;
        }

        _saver.FlushAll(); // 先落盘，与实时数据一致

        // 收集各任务记录 + 组装合并图候选系列（每任务每值列一条线）
        var seriesItems = new List<ChartSeriesItem>();
        var seriesPoints = new Dictionary<int, List<(DateTime Ts, double V)>>();
        var taskRecords = new List<(TaskListItem Item, List<SampleRecord> Records)>();
        foreach (var item in items)
        {
            var host = _scheduler.GetHost(item.Config.Id);
            var records = host is not null ? host.Records.ToList() : new List<SampleRecord>();
            taskRecords.Add((item, records));
            if (records.Count == 0) continue;
            int n = item.Config.Extractors.Count > 0 ? item.Config.Extractors.Count : 1;

            // 与实时落盘同规则切行：(时间戳, 值1..值N)
            var rows = new List<(DateTime Ts, string?[] Vals)>();
            for (int i = 0; i + n <= records.Count; i += n)
            {
                var vals = new string?[n];
                for (int c = 0; c < n; c++) vals[c] = records[i + c].Value;
                rows.Add((records[i].Timestamp, vals));
            }

            for (int c = 0; c < n; c++)
            {
                var pts = rows
                    .Where(r => double.TryParse(r.Vals[c], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    .Select(r => (r.Ts, V: double.Parse(r.Vals[c]!, NumberStyles.Float, CultureInfo.InvariantCulture)))
                    .ToList();
                if (pts.Count < 2) continue; // 不可绘列不进候选
                int col = seriesItems.Count;
                seriesPoints[col] = pts;
                seriesItems.Add(new ChartSeriesItem
                {
                    ColumnIndex = col,
                    Key = $"{item.Name} · 值{c + 1}",
                    IsNumeric = true,
                    Selected = true,
                    Legend = $"{item.Name}·值{c + 1}",
                });
            }
        }

        var withData = taskRecords.Where(t => t.Records.Count > 0).ToList();
        if (withData.Count == 0)
        {
            MessageBox.Show(this, "选中任务均没有采样数据，无法导出。", "合并导出报告",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 总目录：当日数据目录下 merged_report_时刻
        var dir = Path.Combine(TodayDataDir, $"merged_report_{DateTime.Now:HHmmss}");
        Directory.CreateDirectory(dir);

        // 合并走势图（有候选系列时弹窗让用户勾选；跳过/无数据则不出图）
        string? mergedChartPath = null;
        if (seriesItems.Count > 0)
        {
            var dlg = new ChartOptionsDialog(seriesItems) { Owner = this };
            if (dlg.ShowDialog() == true && dlg.Result.Confirmed && dlg.Result.GenerateChart)
            {
                var series = new List<ChartSeries>();
                foreach (var (index, _, legend) in dlg.Result.SelectedSeries)
                    if (seriesPoints.TryGetValue(index, out var pts) && pts.Count > 0)
                        series.Add(new ChartSeries(legend, pts));
                if (series.Count > 0)
                {
                    try
                    {
                        mergedChartPath = Path.Combine(dir, "merged_chart.png");
                        ChartImageRenderer.RenderPng(mergedChartPath, series,
                            $"合并走势图（{series.Count} 条曲线 / {withData.Count} 个任务，时间轴同刻对齐）");
                    }
                    catch (Exception ex)
                    {
                        TxtStatus.Text = $"合并走势图生成失败（报告继续导出）: {ex.Message}";
                        mergedChartPath = null;
                    }
                }
            }
        }

        // 每任务独立子目录：data.csv / metadata.json / report.html（与单任务导出同款格式）
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"UiTreeMonitor 合并导出报告");
        sb.AppendLine($"导出时间: {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}");
        sb.AppendLine($"任务数: {withData.Count}（选中 {items.Count}，无数据任务已跳过）");
        sb.AppendLine($"合并走势图: {(mergedChartPath is not null ? "merged_chart.png（同步组时间轴严格同刻对齐）" : "未生成（无可用数值列或用户跳过）")}");
        sb.AppendLine();
        sb.AppendLine("任务清单:");
        foreach (var (item, records) in withData)
        {
            var subDir = Path.Combine(dir, SanitizeTaskName(item.Name));
            try
            {
                _exporter.ExportAll(item.Name, item.Config.Id, item.Config, records,
                    chartSourcePath: null, targetDir: subDir);
                var ts = records.Select(r => r.Timestamp).ToList();
                sb.AppendLine($"  [{item.Name}] 记录 {records.Count} 条 | {ts.Min():HH:mm:ss.fff} ~ {ts.Max():HH:mm:ss.fff} | 子目录 {SanitizeTaskName(item.Name)}\\");
            }
            catch (Exception ex)
            {
                sb.AppendLine($"  [{item.Name}] 导出失败: {ex.Message}");
            }
        }
        File.WriteAllText(Path.Combine(dir, "summary.txt"), sb.ToString(), new System.Text.UTF8Encoding(true));

        TxtStatus.Text = $"合并报告已导出到: {dir}";
        MessageBox.Show(this,
            $"合并报告已导出到：\n{dir}\n\n包含：每任务子目录（CSV/JSON/HTML）+ summary.txt" +
            $"{(mergedChartPath is not null ? " + merged_chart.png（全组合并走势图）" : "")}",
            "合并导出报告", MessageBoxButton.OK, MessageBoxImage.Information);
    }

    /// <summary>任务名转安全目录名（非法字符替换为下划线）。</summary>
    private static string SanitizeTaskName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        return new string(name.Select(c => invalid.Contains(c) ? '_' : c).ToArray());
    }

    /// <summary>启动采集：未启动（Idle）→ 首次启动；已停止（Stopped）→ 恢复采样。
    /// 原同步组任务单独启动 = 脱离同步组，回到独立线程模式。</summary>
    private void MenuStartTask_Click(object sender, RoutedEventArgs e)
    {
        if (TaskList.SelectedItem is not TaskListItem item) return;
        if (string.Equals(item.State, "Running", StringComparison.OrdinalIgnoreCase)) return; // 已在运行
        DetachFromSyncGroup(item);
        if (string.Equals(item.State, "Idle", StringComparison.OrdinalIgnoreCase))
            _scheduler.Start(item.Config.Id);
        else
            _scheduler.Resume(item.Config.Id);
        item.State = "Running";
        TxtStatus.Text = $"任务 [{item.Name}] 已启动采集（每 {item.IntervalMs}ms 采样一次）";
    }

    private void MenuStopTask_Click(object sender, RoutedEventArgs e)
    {
        if (TaskList.SelectedItem is not TaskListItem item) return;
        _scheduler.RequestStop(item.Config.Id);
        item.State = "Stopped";
    }

    private void MenuResumeTask_Click(object sender, RoutedEventArgs e)
    {
        if (TaskList.SelectedItem is not TaskListItem item) return;
        DetachFromSyncGroup(item); // 原同步组任务单独继续 = 回独立模式（外部模式无协调器驱动，直接恢复会空转）
        _scheduler.Resume(item.Config.Id);
        item.State = "Running";
        TxtStatus.Text = $"任务 [{item.Name}] 已恢复采样（独立模式）";
    }

    /// <summary>把任务从同步采集组脱离：清外部驱动标记与组色标识，后续独立线程模式运行。</summary>
    private void DetachFromSyncGroup(TaskListItem item)
    {
        if (_scheduler.GetHost(item.Config.Id) is UiTreeMonitor.Hosting.ThreadHost th && th.Task.ExternallyDriven)
            th.Task.ExternallyDriven = false;
        item.SyncGroupTag = null;   // 清组标识（组列色点/标签、行背景淡色一并消失）
        item.SyncGroupDotBrush = null;
        item.SyncGroupRowBrush = null;
    }

    private void MenuRemoveTask_Click(object sender, RoutedEventArgs e)
    {
        if (TaskList.SelectedItem is not TaskListItem item) return;

        // 有采样数据时先询问是否导出报告（移除后内存记录即销毁，只剩实时落盘的 CSV）
        var host = _scheduler.GetHost(item.Config.Id);
        var records = host is not null ? host.Records.ToList() : new List<SampleRecord>();
        if (records.Count > 0)
        {
            var answer = MessageBox.Show(this,
                $"任务 [{item.Name}] 有 {records.Count} 条采样数据。\n移除前是否导出报告（CSV/JSON/HTML）？",
                "导出报告", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Cancel) { TxtStatus.Text = "已取消移除任务"; return; }
            if (answer == MessageBoxResult.Yes)
            {
                _saver.FlushAll(); // 先落盘，报告与实时数据一致
                try
                {
                    _exporter.ExportAll(item.Config.Name, item.Config.Id, item.Config, records,
                        chartSourcePath: null);
                }
                catch { /* 导出失败不阻止移除 */ }
            }
        }

        _scheduler.Remove(item.Config.Id);
        _configStore.Delete(item.Config.Id);
        _saver.RemoveTask(item.Config.Id); // 写出剩余数据并注销
        _taskItems.Remove(item);
        StopValueRefreshTimer(item.Config.Id);
        TxtStatus.Text = $"任务 [{item.Name}] 已移除，数据已落盘";
    }

    /// <summary>右键任务行：只读打开"监控配置"弹窗（与添加监控弹窗同款，全部编辑与"确定添加"禁用）。</summary>
    private void MenuViewTask_Click(object sender, RoutedEventArgs e)
    {
        if (TaskList.SelectedItem is not TaskListItem item) return;
        var dlg = new AddMonitorDialog(item.MonitorProperty, item.TargetProcessName, _settings.ExtractMarker,
            item.CurrentValue, viewItem: item, savePolicy: _saver.GetPolicy(item.Config.Id))
        { Owner = this };
        dlg.ShowDialog();
    }

    private void MenuExportTask_Click(object sender, RoutedEventArgs e) => ExportSelectedTask();

    /// <summary>导出选中任务报告（CSV/JSON/HTML + 走势图 PNG：一图多线、可选系列、自定义图例）。</summary>
    private void ExportSelectedTask()
    {
        if (TaskList.SelectedItem is not TaskListItem item)
        {
            TxtStatus.Text = "请先选中一个任务";
            return;
        }
        _saver.FlushAll(); // 先把内存缓冲写盘，报告与实时数据一致
        var host = _scheduler.GetHost(item.Config.Id);
        var records = host is not null ? host.Records.ToList() : new List<SampleRecord>();
        if (records.Count == 0)
        {
            MessageBox.Show("该任务还没有采样数据，无法导出。", "导出报告",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var (cancelled, chartPath) = BuildChartPngIfWanted(item, records);
        if (cancelled)
        {
            TxtStatus.Text = "已取消导出";
            return;
        }

        try
        {
            var files = _exporter.ExportAll(item.Config.Name, item.Config.Id, item.Config,
                records, chartPath);
            TxtStatus.Text = $"已导出：{string.Join(" | ", files)}";
            MessageBox.Show($"报告已导出到：\n{string.Join("\n", files)}", "导出完成",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"导出失败: {ex.Message}";
        }
        finally
        {
            if (chartPath is not null)
                try { File.Delete(chartPath); } catch { /* 临时文件清理失败可忽略 */ }
        }
    }

    /// <summary>
    /// 检测各值列是否可绘制（≥2 个可解析数值点），可绘则弹窗让用户勾选系列、修改图例，
    /// 渲染 PNG 到临时文件。返回 (是否取消整个导出, PNG 路径或 null)。
    /// </summary>
    private (bool Cancelled, string? ChartPath) BuildChartPngIfWanted(TaskListItem item, List<SampleRecord> records)
    {
        int n = item.Config.Extractors.Count > 0 ? item.Config.Extractors.Count : 1;

        // 与实时落盘同规则切行：(时间戳, 值1..值N)
        var rows = new List<(DateTime Ts, string?[] Vals)>();
        for (int i = 0; i + n <= records.Count; i += n)
        {
            var vals = new string?[n];
            for (int c = 0; c < n; c++) vals[c] = records[i + c].Value;
            rows.Add((records[i].Timestamp, vals));
        }

        // 每列统计可解析数值点数
        var numericCounts = new int[n];
        foreach (var (_, vals) in rows)
            for (int c = 0; c < n; c++)
                if (double.TryParse(vals[c], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                    numericCounts[c]++;

        if (!numericCounts.Any(c => c >= 2))
        {
            TxtStatus.Text = "未检测到可绘图的数值列（时间戳/值1 均需数值且≥2个点），仅导出数据";
            return (false, null);
        }

        // 弹窗：勾选要画的曲线 + 编辑图例（非数值列禁选）
        var seriesItems = Enumerable.Range(0, n).Select(c => new ChartSeriesItem
        {
            ColumnIndex = c,
            Key = $"值{c + 1}",
            IsNumeric = numericCounts[c] >= 2,
            Selected = numericCounts[c] >= 2,   // 数值列默认全选
            Legend = $"值{c + 1}",
        }).ToList();

        var dlg = new ChartOptionsDialog(seriesItems) { Owner = this };
        if (dlg.ShowDialog() != true || !dlg.Result.Confirmed)
            return (true, null);
        if (!dlg.Result.GenerateChart)
            return (false, null);

        // 组装选中系列（跳过该列不可解析的点）
        var series = new List<ChartSeries>();
        foreach (var (index, _, legend) in dlg.Result.SelectedSeries)
        {
            var pts = rows
                .Where(r => double.TryParse(r.Vals[index], NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                .Select(r => (r.Ts, V: double.Parse(r.Vals[index]!, NumberStyles.Float, CultureInfo.InvariantCulture)))
                .ToList();
            if (pts.Count > 0)
                series.Add(new ChartSeries(legend, pts));
        }
        if (series.Count == 0)
            return (false, null);

        try
        {
            var tmp = Path.Combine(Path.GetTempPath(), $"uitm_chart_{Guid.NewGuid():N}.png");
            ChartImageRenderer.RenderPng(tmp, series, item.Name);
            return (false, tmp);
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"走势图生成失败（仅导出数据）: {ex.Message}";
            return (false, null);
        }
    }

    /// <summary>启动所有任务：Idle → 首次启动；Stopped/其他非运行态 → 恢复采样；Running 跳过。</summary>
    private void BtnStartAllTasks_Click(object sender, RoutedEventArgs e)
    {
        if (_taskItems.Count == 0)
        {
            TxtStatus.Text = "当前没有监控任务";
            return;
        }
        int started = 0;
        foreach (var item in _taskItems)
        {
            if (string.Equals(item.State, "Running", StringComparison.OrdinalIgnoreCase)) continue; // 已在运行
            if (string.Equals(item.State, "Idle", StringComparison.OrdinalIgnoreCase))
                _scheduler.Start(item.Config.Id);
            else
                _scheduler.Resume(item.Config.Id);
            item.State = "Running";
            started++;
        }
        TxtStatus.Text = started == 0
            ? "全部任务均在运行中，无需启动"
            : $"已启动 {started} 个任务（共 {_taskItems.Count} 个）";
    }

    /// <summary>统计当前有采样数据的任务数（用于批量操作前的导出询问）。</summary>
    private int CountTasksWithData()
        => _taskItems.Count(item => _scheduler.GetHost(item.Config.Id)?.Records.Count > 0);

    /// <summary>
    /// 批量导出所有有数据的任务报告（CSV/JSON/HTML，不弹数据图选项）。
    /// 返回成功导出的任务数；单任务失败跳过继续。
    /// </summary>
    private int ExportAllTasksWithData()
    {
        int exported = 0;
        foreach (var item in _taskItems.ToList())
        {
            var host = _scheduler.GetHost(item.Config.Id);
            var records = host is not null ? host.Records.ToList() : new List<SampleRecord>();
            if (records.Count == 0) continue;
            try
            {
                _exporter.ExportAll(item.Config.Name, item.Config.Id, item.Config, records,
                    chartSourcePath: null);
                exported++;
            }
            catch { /* 单任务导出失败不中断批量 */ }
        }
        return exported;
    }

    /// <summary>批量操作（停止/移除所有）前询问是否先导出报告。返回 false=用户取消操作。</summary>
    private bool AskExportBeforeBulkAction(string actionName)
    {
        int withData = CountTasksWithData();
        if (withData == 0) return true; // 无数据无需询问导出，直接执行

        var answer = MessageBox.Show(this,
            $"即将{actionName}全部任务，其中 {withData} 个任务有采样数据。\n是否先导出这些任务的报告（CSV/JSON/HTML）？",
            "导出报告", MessageBoxButton.YesNoCancel, MessageBoxImage.Question);
        if (answer == MessageBoxResult.Cancel) return false;
        if (answer == MessageBoxResult.Yes)
        {
            _saver.FlushAll(); // 先落盘，报告与实时数据一致
            int exported = ExportAllTasksWithData();
            MessageBox.Show(this, $"已导出 {exported} 个任务的报告到数据目录。", "导出完成",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        return true;
    }

    private void BtnStopAllTasks_Click(object sender, RoutedEventArgs e)
    {
        if (!AskExportBeforeBulkAction("停止")) { TxtStatus.Text = "已取消停止全部任务"; return; }
        _scheduler.RequestStopAll();
        foreach (var item in _taskItems) item.State = "Stopped";
        TxtStatus.Text = $"已停止全部任务（{_taskItems.Count} 个）";
    }

    private void BtnRemoveAllTasks_Click(object sender, RoutedEventArgs e)
    {
        if (_taskItems.Count == 0) return;
        if (!AskExportBeforeBulkAction("移除")) { TxtStatus.Text = "已取消移除全部任务"; return; }
        var count = _taskItems.Count;
        foreach (var item in _taskItems.ToList())
        {
            _scheduler.Remove(item.Config.Id);
            _configStore.Delete(item.Config.Id);
            _saver.RemoveTask(item.Config.Id); // 写出剩余数据并注销
            StopValueRefreshTimer(item.Config.Id);
        }
        _taskItems.Clear();
        TxtStatus.Text = $"已移除全部任务（{count} 个），剩余数据已落盘";
    }

    /// <summary>打开数据保存文件夹（不存在则新建，默认当日子目录）。</summary>
    private void BtnOpenDataDir_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Directory.CreateDirectory(TodayDataDir);
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = TodayDataDir,
                UseShellExecute = true,
            });
        }
        catch (Exception ex)
        {
            TxtStatus.Text = $"打开数据目录失败: {ex.Message}";
        }
    }

    /// <summary>设置弹窗：截取字符 + 自动录制模式（含双击/滚轮细项），保存后立即生效。</summary>
    private void BtnSettings_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog(_settings.ExtractMarker,
            _settings.RecordMode,
            _settings.RecordMouseLeft, _settings.RecordMouseRight,
            _settings.RecordKeyboard,
            _settings.RecordMouseDouble, _settings.RecordMouseWheel)
        { Owner = this };
        if (dlg.ShowDialog() != true || dlg.ExtractMarker is null || dlg.RecordMode is null || dlg.InputOptions is null) return;
        _settings.ExtractMarker = dlg.ExtractMarker;
        _settings.RecordMode = dlg.RecordMode;
        (_settings.RecordMouseLeft, _settings.RecordMouseDouble, _settings.RecordMouseRight,
         _settings.RecordMouseWheel, _settings.RecordKeyboard) = dlg.InputOptions.Value;
        _settings.Save(SettingsFilePath);
        var modeText = _settings.RecordMode == "input" ? "鼠标键盘动作（坐标回放）" : "UIA 事件（语义回放）";
        TxtStatus.Text = $"设置已保存：截取字符 = {_settings.ExtractMarker}；录制模式 = {modeText}（下次开始录制生效）";
    }

    private void LoadSavedTasks()
    {
        foreach (var cfg in _configStore.LoadAll())
        {
            var item = new TaskListItem { Config = cfg, State = "Idle", SampleCount = 0 };
            _taskItems.Add(item);
            // 不自动启动，仅展示
        }
    }
}
