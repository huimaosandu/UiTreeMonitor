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
using WinForms = System.Windows.Forms; // 托盘 NotifyIcon/ContextMenuStrip（别名避免与 WPF 类型冲突）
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

public partial class MainWindow : Window
{
    private readonly ObservableCollection<TreeNodeViewModel> _treeRoots = new();
    private readonly ConcurrentQueue<MouseCaptureResult> _captureQueue = new();
    private readonly TaskScheduler _scheduler = new(workerExe: null);
    private readonly SampleBatchSaver _saver;      // 批量落盘器（内存缓冲+后台写盘，不影响采集速率）
    private readonly MouseCapture _mouseCapture = new(pollMs: 120);

    private TreeSnapshot? _currentTree;
    private Dictionary<int, TreeNodeViewModel> _nodeLookup = new();
    private TargetWindowInfo? _currentTarget;
    private DispatcherTimer? _drainTimer;
    private bool _silentCapturing; // 静默捕获模式（录制用：鼠标跟踪+树高亮+Details刷新，无捕获框/烧杯）
    private bool _observeCapture;   // 随鼠标捕获（仅观察）：复用静默捕获链但纯蓝框无烧杯，不挂录制监听
    private MouseCaptureResult? _lastHoverResult; // 当前悬停选中的元素（烧杯按钮回调用）
    private bool _screenshotPicking;  // 截图目标拾取中（蓝框右上角已临时切换为剪刀）：烧杯回调走截图分叉
    private bool _screenshotPickSolo; // 截图拾取由右键插入发起且为此单独启动了静默捕获：完成后停止并恢复烧杯图标
                                      // （监控采样步骤=录制中裸烧杯的默认语义，无需拾取标志）
    private TreeNodeViewModel? _selectedNode; // 当前树选中节点（Details 面板联动）

    // ========== 结构树关键词检索 ==========
    private readonly List<TreeNodeViewModel> _searchMatches = new(); // 当前命中的节点（按 Id 升序）
    private int _searchIndex = -1;                                    // 当前定位到第几个命中
    private DispatcherTimer? _searchTimer;                            // 输入防抖（200ms）

    // ========== 捕获→树定位 ==========
    // 定位失败自动重抓树的节流时间（★按进程分桶：全局单变量会被"其他窗口的 miss"消耗——
    // 先悬停 A 窗 miss、再悬停任务栏 miss，3 秒窗内被静默吞掉，2026-12-22 日志实锤 1.66s/2.4s 两例）
    private readonly Dictionary<int, DateTime> _lastAutoRecaptureAtByPid = new();
    private bool _selectionFromCapture;                                // 本次选中由捕获触发（Details/Actions 不被覆盖）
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
        // Name/Task/SourceFile/StepCount 可写：面板保存任务后列表条目原位换新副本（OnPanelTaskSaved，20261230）
        public required string Name { get; set; }
        public required Core.Models.RecordingTask Task { get; set; }
        public string SourceFile { get; set; } = "";
        public Core.Tasks.RecordingTaskRunner? Runner { get; set; }
        public string StateText { get; set; } = "未启动";
        public string CurrentStep { get; set; } = "";
        public string Progress { get; set; } = "-";
        public int StepCount { get; set; }
        public string StartedText { get; set; } = "";
        /// <summary>全局热键组合键文本（空=未设置；显示在"快捷键"列）。</summary>
        public string Hotkey { get; set; } = "";
        /// <summary>固定到托盘（常驻：托盘右键可见可启动，重启自动恢复；未固定仅会话内有效）。</summary>
        public bool Pinned { get; set; }
        /// <summary>固定标记列（列表视觉提示；依赖 500ms 的 Items.Refresh 刷新）。</summary>
        public string PinMark => Pinned ? "📌" : "";
    }

    private readonly System.Collections.ObjectModel.ObservableCollection<RecTaskEntry> _recTaskEntries = new();
    private DispatcherTimer? _recTaskTimer;

    // ==== 录制任务全局热键（RegisterHotKey 系统级；持久化到 settings.json 的 TaskHotkeys，key=任务 Id） ====

    private const int WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x1;
    private const uint MOD_CONTROL = 0x2;
    private const uint MOD_SHIFT = 0x4;
    private const uint MOD_NOREPEAT = 0x4000;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    /// <summary>热键 id → 任务行（id 自 1 递增；应用进程内唯一即可）。</summary>
    private readonly Dictionary<int, RecTaskEntry> _hotkeyEntries = new();
    private int _nextHotkeyId = 1;
    // ★ 启动恢复的热键必须等窗口渲染后注册（2026-12-25 实测定案）：ctor 里 RegisterTaskHotkey 经
    //   WindowInteropHelper.Handle 强制提前建句柄，WPF Show() 时以最终样式重建句柄 → 系统热键表绑在
    //   僵尸句柄上，WM_HOTKEY 投进线程队列但 DispatchMessage 无法路由到 WndProc（注册表仍显示占用，
    //   外部注册报 1409，按键任何窗口状态下都无响应）。UI 里现绑的热键（窗口已渲染后注册）不受影响。
    private readonly List<RecTaskEntry> _pendingHotkeyEntries = new();
    private bool _hotkeysReady;

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // WM_HOTKEY 经窗口消息送达：钩进 HwndSource（窗口隐藏/最小化后热键仍有效）
        var source = System.Windows.Interop.HwndSource.FromHwnd(
            new System.Windows.Interop.WindowInteropHelper(this).Handle);
        source?.AddHook(WndProc);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_HOTKEY && _hotkeyEntries.TryGetValue(wParam.ToInt32(), out var entry))
        {
            // 回主线程启动（消息在 UI 线程，但 StartRecTask 动 UI 与 Runner，规规矩矩走调度）
            Dispatcher.BeginInvoke(() =>
            {
                Log($"Hotkey fired: {entry.Hotkey} → '{entry.Name}'");
                StartRecTask(entry);
            });
            handled = true;
        }
        return IntPtr.Zero;
    }

    /// <summary>注册/换绑任务热键：列表内同键冲突 → 拒绝；系统注册失败（组合键被其他程序占用）→ 状态栏警告。</summary>
    private void RegisterTaskHotkey(RecTaskEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Hotkey)) return;
        if (!Core.Uia.InputSimulator.TryParseCombo(entry.Hotkey, out var vk, out var ctrl, out var shift, out var alt))
        {
            TxtStatus.Text = $"⚠ 热键 '{entry.Hotkey}' 无法解析，未生效（任务 '{entry.Name}'）";
            return;
        }
        // 列表内冲突：同组合键已绑到别的任务
        var occupied = _hotkeyEntries.Values.FirstOrDefault(x =>
            !ReferenceEquals(x, entry) && string.Equals(x.Hotkey, entry.Hotkey, StringComparison.OrdinalIgnoreCase));
        if (occupied is not null)
        {
            entry.Hotkey = ""; // 冲突不生效，列表列留空白避免误导
            TxtStatus.Text = $"⚠ 热键已被任务 '{occupied.Name}' 使用，'{entry.Name}' 未绑定";
            return;
        }
        UnregisterTaskHotkey(entry); // 换键场景：先注销旧键
        uint mods = MOD_NOREPEAT;
        if (ctrl) mods |= MOD_CONTROL;
        if (shift) mods |= MOD_SHIFT;
        if (alt) mods |= MOD_ALT;
        var id = _nextHotkeyId++;
        if (RegisterHotKey(new System.Windows.Interop.WindowInteropHelper(this).Handle, id, mods, vk))
        {
            _hotkeyEntries[id] = entry;
            TxtStatus.Text = $"✓ 任务 '{entry.Name}' 热键已生效：{entry.Hotkey}";
            Log($"Hotkey registered: {entry.Hotkey} → '{entry.Name}' (id={id})");
        }
        else
        {
            TxtStatus.Text = $"⚠ 热键 {entry.Hotkey} 注册失败（可能被其他程序占用），任务 '{entry.Name}' 未绑定";
            Log($"Hotkey register FAILED: {entry.Hotkey} → '{entry.Name}' (id={id})");
        }
    }

    /// <summary>注销任务热键（无绑定时静默）。</summary>
    private void UnregisterTaskHotkey(RecTaskEntry entry)
    {
        var kv = _hotkeyEntries.FirstOrDefault(x => ReferenceEquals(x.Value, entry));
        if (kv.Value is null) return;
        UnregisterHotKey(new System.Windows.Interop.WindowInteropHelper(this).Handle, kv.Key);
        _hotkeyEntries.Remove(kv.Key);
    }

    /// <summary>把 settings 里已存的热键应用到新加入列表的任务行（BtnAddRecTask / 启动加载共用）。</summary>
    private void ApplySavedHotkey(RecTaskEntry entry)
    {
        if (_settings.TaskHotkeys.TryGetValue(entry.Task.Id.ToString("D"), out var hk)
            && !string.IsNullOrWhiteSpace(hk))
        {
            entry.Hotkey = hk;
            // 启动加载路径（ctor，窗口未渲染）：挂起等 OnContentRendered 再注册——提前注册绑僵尸句柄
            if (!_hotkeysReady) { _pendingHotkeyEntries.Add(entry); return; }
            RegisterTaskHotkey(entry);
        }
    }

    /// <summary>首次渲染后注册挂起的热键（此时窗口句柄已是 Show 后的最终句柄，注册才真正可达）。</summary>
    protected override void OnContentRendered(EventArgs e)
    {
        base.OnContentRendered(e);
        _hotkeysReady = true;
        foreach (var entry in _pendingHotkeyEntries) RegisterTaskHotkey(entry);
        _pendingHotkeyEntries.Clear();
    }

    // ==== 系统托盘（❌ 不退出只隐藏；左键打开，右键菜单：打开/退出 + 任务列表点击启动） ====

    private WinForms.NotifyIcon? _trayIcon;
    private bool _trayHintShown; // 首次最小化只气泡提示一次
    private bool _trayExit;      // 托盘"退出软件"置位：OnClosing 放行真关闭（否则 ❌ 与 Close 都被拦）

    /// <summary>初始化托盘图标（ctor 调用一次；图标取打包资源 app.ico）。</summary>
    private void InitTrayIcon()
    {
        try
        {
            var icon = System.Drawing.SystemIcons.Application;
            try
            {
                var s = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico")).Stream;
                icon = new System.Drawing.Icon(s);
            }
            catch { /* 资源缺失回落系统图标 */ }
            _trayIcon = new WinForms.NotifyIcon
            {
                Icon = icon,
                Text = "UiTreeMonitor",
                Visible = true,
                ContextMenuStrip = new WinForms.ContextMenuStrip(),
            };
            _trayIcon.MouseClick += (_, e) => { if (e.Button == WinForms.MouseButtons.Left) RestoreFromTray(); };
            _trayIcon.MouseDoubleClick += (_, _) => RestoreFromTray();
            _trayIcon.ContextMenuStrip.Opening += (_, _) => RebuildTrayMenu(); // 每次打开重建：任务/状态/热键取实时值
            RebuildTrayMenu();
        }
        catch (Exception ex) { Log($"Tray init failed: {ex.Message}"); }
    }

    /// <summary>重建托盘右键菜单：打开软件 / 退出软件 / 分隔线 / 录制任务（名称+热键+状态，点击启动）。</summary>
    private void RebuildTrayMenu()
    {
        if (_trayIcon?.ContextMenuStrip is not { } menu) return;
        menu.Items.Clear();
        menu.Items.Add("打开软件", null, (_, _) => RestoreFromTray());
        menu.Items.Add("⏹ 停止所有任务", null, (_, _) => Dispatcher.BeginInvoke(StopAllRecTasks)); // 20261230：一键停全部运行中回放
        menu.Items.Add("退出软件", null, (_, _) => ExitFromTray());
        menu.Items.Add(new WinForms.ToolStripSeparator());
        // 只显示固定（📌）的任务：固定=常驻托盘
        foreach (var entry in _recTaskEntries.Where(x => x.Pinned))
        {
            var running = entry.Runner is not null
                && entry.Runner.Snapshot.State is Core.Tasks.RecTaskRunState.Running
                    or Core.Tasks.RecTaskRunState.WaitingTimer
                    or Core.Tasks.RecTaskRunState.WaitingTrigger;
            var hotkey = entry.Hotkey.Length > 0 ? entry.Hotkey : "无热键";
            var item = new WinForms.ToolStripMenuItem($"　{entry.Name}　[{hotkey}]　{(running ? "● 运行中" : "○ 空闲")}")
            {
                Enabled = !running, // 运行中禁止再启动（热键路径由 StartRecTask 自行拦截）
            };
            var captured = entry;
            item.Click += (_, _) => Dispatcher.BeginInvoke(() => StartRecTask(captured));
            menu.Items.Add(item);
        }
    }

    /// <summary>托盘恢复窗口（左键单击 / 双击 / 菜单"打开软件"）。</summary>
    private void RestoreFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    /// <summary>托盘"退出软件"：摘托盘图标 → 放行 Close → Closed 统一清理退出。</summary>
    private void ExitFromTray()
    {
        try { if (_trayIcon is not null) _trayIcon.Visible = false; } catch { }
        _trayExit = true;
        Close();
    }

    /// <summary>❌ 不退出：隐藏到托盘（真退出只走托盘"退出软件"）；首次隐藏气泡提示一次。</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_trayExit) { base.OnClosing(e); return; }
        e.Cancel = true;
        Hide(); // 热键（窗口句柄仍存活）与回放任务不受影响
        if (!_trayHintShown && _trayIcon is not null)
        {
            _trayHintShown = true;
            try
            {
                _trayIcon.ShowBalloonTip(2000, "UiTreeMonitor",
                    "已最小化到系统托盘：左键点图标打开；右键菜单可启动任务或退出软件。", WinForms.ToolTipIcon.Info);
            }
            catch { /* 气泡失败不影响隐藏 */ }
        }
    }

    private void InitRecordingTaskList()
    {
        RecTaskList.ItemsSource = _recTaskEntries;
        // 录制回放页保存任务 → 列表里同任务换新副本（20261230 需求：跑的就是最新脚本，
        // 旧流程"改完先移除再重新添加"作废；运行中的 Runner 持有自己的旧引用不受影响，下次启动用新版）
        RecordingPanel.TaskSaved += OnPanelTaskSaved;
        _recTaskTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
        _recTaskTimer.Tick += (_, _) => RefreshRecTaskStates();
        _recTaskTimer.Start();
    }

    /// <summary>录制回放页落盘任务 → 同步刷新任务管理列表条目（按 Id 认亲，改名后 Id 不变；
    /// 列表未加载该任务则无事可做）。</summary>
    private void OnPanelTaskSaved(Core.Models.RecordingTask task, string file)
    {
        var entry = _recTaskEntries.FirstOrDefault(x => x.Task.Id == task.Id);
        if (entry is null) return;
        entry.Task = task;
        entry.Name = task.Name;
        entry.SourceFile = file;
        entry.StepCount = task.Steps.Count;
        RecTaskList.Items.Refresh();
        Log($"RecTask synced from panel: '{task.Name}' ({task.Steps.Count} steps) ← {file}");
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
        AddTaskFromFile(dlg.FileName); // 失败时内部已提示；成功状态栏已报
    }

    /// <summary>从 JSON 文件加载任务加入列表（手动"添加任务"与固定任务启动恢复共用）。
    /// quiet=true（启动恢复路径）不弹窗，失败写日志；成功状态栏提示。返回新行或 null。</summary>
    private RecTaskEntry? AddTaskFromFile(string file, bool quiet = false)
    {
        try
        {
            var task = Core.Models.RecordingTask.FromJson(System.IO.File.ReadAllText(file));
            if (task is null || task.Steps.Count == 0)
            {
                if (!quiet) MessageBox.Show(this, "无效的录制任务文件（无步骤）", "添加失败");
                else Log($"Pinned task invalid (no steps): {file}");
                return null;
            }
            if (_recTaskEntries.Any(x => x.Task.Id == task.Id || x.Name == task.Name))
            {
                if (!quiet) MessageBox.Show(this, $"任务 '{task.Name}' 已在列表中", "添加失败");
                else Log($"Pinned task duplicate, skipped: '{task.Name}' ({file})");
                return null;
            }
            var entry = new RecTaskEntry { Name = task.Name, Task = task, SourceFile = file, StepCount = task.Steps.Count };
            _recTaskEntries.Add(entry);
            ApplySavedHotkey(entry); // settings 里已存的热键自动恢复（重新添加同一任务即恢复绑定）
            if (!quiet) TxtStatus.Text = $"已添加录制任务 '{task.Name}'（{task.Steps.Count} 个顶层步骤）— 右键启动";
            return entry;
        }
        catch (Exception ex)
        {
            if (!quiet) MessageBox.Show(this, $"读取任务失败: {ex.Message}", "添加失败");
            else Log($"Pinned task load failed: {file}: {ex.Message}");
            return null;
        }
    }

    /// <summary>启动时自动恢复固定任务（settings.PinnedTasks 存文件路径；文件缺失/损坏/重复静默跳过并写日志）。</summary>
    private void LoadPinnedTasks()
    {
        foreach (var file in _settings.PinnedTasks.ToList())
        {
            if (!System.IO.File.Exists(file)) { Log($"Pinned task file missing, skipped: {file}"); continue; }
            var entry = AddTaskFromFile(file, quiet: true);
            if (entry is not null) entry.Pinned = true;
        }
        var n = _recTaskEntries.Count(x => x.Pinned);
        if (n > 0) TxtStatus.Text = $"已恢复 {n} 个固定任务（托盘右键可启动，📌 列可识别）";
    }

    private void RecTaskList_MouseRightButtonUp(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // ListView 右键不自动选中：命中测试选中所在行，菜单项按 SelectedItem/选中行工作。
        // 20261230 多选（Extended）：右键已在选中集内的行=保留整批选择（批量移除/停止用）；
        // 只在点的是未选中行时才单选该行（标准多选语义）
        var item = ItemsControl.ContainerFromElement(RecTaskList, e.OriginalSource as DependencyObject) as ListViewItem;
        if (item is not null && !item.IsSelected) item.IsSelected = true;
    }

    private void RecTaskList_PreviewMouseLeftButtonDown(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 项8：点击列表空白 = 选中列表控件本身（清行选择；右键空白仍有 添加任务/清空录制任务）
        if (ItemsControl.ContainerFromElement(RecTaskList, e.OriginalSource as DependencyObject) is not null)
            return; // 命中任务行 → 交给正常行选中逻辑
        RecTaskList.SelectedItem = null;
        RecTaskList.Focus();
        TxtStatus.Text = "已选中任务列表（右键空白可添加任务 / 清空录制任务）";
    }

    /// <summary>清空录制任务（项8）：只移除未固定的任务（📌 固定契约已存在：RecTaskEntry.Pinned），
    /// 运行中的任务跳过；只从列表移除、不删 json 文件（RecordingTasks\ 留档，可重新添加）。</summary>
    private void MenuRecTaskClearAll_Click(object sender, RoutedEventArgs e)
    {
        var removable = _recTaskEntries.Where(x => !x.Pinned).ToList();
        var running = removable.Where(x => x.Runner is not null
            && x.Runner.Snapshot.State is Core.Tasks.RecTaskRunState.Running
                or Core.Tasks.RecTaskRunState.WaitingTimer
                or Core.Tasks.RecTaskRunState.WaitingTrigger).ToList();
        var targets = removable.Except(running).ToList();
        if (targets.Count == 0)
        {
            TxtStatus.Text = running.Count > 0
                ? "没有可清空的任务（未固定的任务都在运行中，已跳过）"
                : "没有可清空的任务（列表里只有固定任务）";
            return;
        }
        var names = string.Join("\n", targets.Select(x => $"  · {x.Name}"));
        var msg = $"将清空 {targets.Count} 个未固定的录制任务：\n{names}\n\n"
                  + (running.Count > 0 ? $"另有 {running.Count} 个运行中的任务将被跳过。\n" : "")
                  + "任务文件保留在 RecordingTasks\\ 文件夹（可重新添加）。确定清空？";
        if (MessageBox.Show(this, msg, "清空录制任务", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
            return;
        foreach (var entry in targets)
        {
            entry.Runner?.Dispose();
            UnregisterTaskHotkey(entry); // 单移除处已注销（MenuRecTaskRemove_Click），批量清空同族补齐：不注销则系统热键表泄漏占用
            _recTaskEntries.Remove(entry);
        }
        TxtStatus.Text = $"已清空 {targets.Count} 个录制任务（固定任务保留；任务文件未删除）";
        Log($"RecTask list cleared: removed={targets.Count}, skippedRunning={running.Count}");
    }

    private void RecTaskContextMenu_Opened(object sender, RoutedEventArgs e)
    {
        var clearCount = _recTaskEntries.Count(x => !x.Pinned);
        MenuRecTaskClearAll.IsEnabled = clearCount > 0; // 项8：无可清对象时置灰（固定任务不计入）
        MenuRecTaskClearAll.ToolTip = clearCount > 0
            ? $"移除 {clearCount} 个未固定的任务（只移出列表，不删任务文件）"
            : "没有未固定的任务可清空";
        if (RecTaskList.SelectedItem is not RecTaskEntry sel)
        {
            MenuRecTaskPin.IsEnabled = false;
            MenuRecTaskStart.IsEnabled = false;
            MenuRecTaskStop.IsEnabled = false;
            return;
        }
        var running = sel.Runner is not null
            && sel.Runner.Snapshot.State is Core.Tasks.RecTaskRunState.Running
                or Core.Tasks.RecTaskRunState.WaitingTimer
                or Core.Tasks.RecTaskRunState.WaitingTrigger;
        MenuRecTaskPin.IsEnabled = true;
        MenuRecTaskPin.IsChecked = sel.Pinned; // 勾选态跟随当前行（勾上=固定到托盘）
        MenuRecTaskStart.IsEnabled = !running;
        // 20261230 多选：停止/移除按整批工作，菜单头报数（用户能看出"操作的是这一批"）
        var selCount = RecTaskList.SelectedItems.OfType<RecTaskEntry>().Count();
        var selRunning = RecTaskList.SelectedItems.OfType<RecTaskEntry>().Count(x => x.Runner is not null
            && x.Runner.Snapshot.State is Core.Tasks.RecTaskRunState.Running
                or Core.Tasks.RecTaskRunState.WaitingTimer
                or Core.Tasks.RecTaskRunState.WaitingTrigger);
        MenuRecTaskStop.IsEnabled = selRunning > 0;
        MenuRecTaskStop.Header = selCount > 1 ? $"停止任务（选中 {selCount} 个，运行中 {selRunning} 个）" : "停止任务";
        MenuRecTaskRemove.Header = selCount > 1 ? $"移除（仅列表，已选 {selCount} 个）" : "移除（仅列表）";
    }

    /// <summary>录制任务"固定到托盘"：勾选=常驻（托盘右键可见可启动，重启自动恢复）；取消勾选还原为会话内任务。</summary>
    private void MenuRecTaskPin_Click(object sender, RoutedEventArgs e)
    {
        if (RecTaskList.SelectedItem is not RecTaskEntry entry) return;
        entry.Pinned = MenuRecTaskPin.IsChecked;
        var file = Path.GetFullPath(entry.SourceFile);
        if (entry.Pinned)
        {
            if (!_settings.PinnedTasks.Contains(file)) _settings.PinnedTasks.Add(file);
            TxtStatus.Text = $"📌 '{entry.Name}' 已固定到托盘（重启自动恢复）";
        }
        else
        {
            _settings.PinnedTasks.Remove(file);
            TxtStatus.Text = $"'{entry.Name}' 已取消固定（不再进托盘，重启后不自动加载）";
        }
        try { _settings.Save(SettingsFilePath); }
        catch (Exception ex) { TxtStatus.Text = $"⚠ 固定状态保存失败：{ex.Message}（本次会话内仍生效）"; }
        RecTaskList.Items.Refresh();
    }

    private void MenuRecTaskStart_Click(object sender, RoutedEventArgs e)
    {
        if (RecTaskList.SelectedItem is not RecTaskEntry entry)
        {
            // ★ 不再静默：右键空白处打开的菜单没有选中行，必须告诉用户为什么没动静
            TxtStatus.Text = "启动录制任务：请先右键单击任务行选中它（空白处右键只有“添加任务”）";
            return;
        }
        StartRecTask(entry);
    }

    /// <summary>启动录制任务（右键菜单 / 全局热键共用）。</summary>
    private void StartRecTask(RecTaskEntry entry)
    {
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
        // 高速循环确认（2026-12-25 用户需求）：与面板回放共用 TaskLoopChecks 判定（阈值单源），
        // 两入口必须等价——20261224 locatedResolver 漏传教训
        if (Core.Tasks.TaskLoopChecks.FastestLoopIntervalMs(entry.Task) is { } fastMs
            && MessageBox.Show(this,
                $"任务「{entry.Name}」含间隔 {fastMs}ms（<{Core.Tasks.TaskLoopChecks.FastLoopThresholdMs}ms）的循环步骤：\n\n" +
                "· 高拍频下可能丢拍（取帧/定位成本贴极限）\n· 日志栏开启时界面可能卡顿（日志洪泛占 UI 线程）\n\n仍要启动吗？",
                "高速循环确认", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
        {
            TxtStatus.Text = $"已取消启动 '{entry.Name}'（高速循环未确认）";
            return;
        }
        // 元素解析复用录制面板注入的 resolver（spec → A11yElement，回放线程 STA 调用）
        var resolver = RecordingPanel.ResolveElement ?? (_ => (Axe.Windows.Core.Bases.A11yElement?)null);
        // ★ locatedResolver 必须与面板播放同源注入（20261224 实踩：右键/热键启动漏传 → 定位缓存 B 方案
        //   退化为无徽章无宿主窗包装 → 截图步 HostHwnd 恒零（Qt alien 控件 NativeWindowHandle=0）→
        //   宿主未确定 fail-closed 必炸；同任务经面板播放正常——两入口不等价=修复没沿共享契约落地）。
        var runner = new Core.Tasks.RecordingTaskRunner(entry.Task, resolver, BuildPlaybackUi(taskName: entry.Name),
            locatedResolver: RecordingPanel.ResolveElementLocated);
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
        // 20261230 多选：按整批选中集停止（含右键前的 Shift/Ctrl 多选）
        var selected = RecTaskList.SelectedItems.OfType<RecTaskEntry>()
            .Where(x => x.Runner is not null
                && x.Runner.Snapshot.State is Core.Tasks.RecTaskRunState.Running
                    or Core.Tasks.RecTaskRunState.WaitingTimer
                    or Core.Tasks.RecTaskRunState.WaitingTrigger).ToList();
        if (selected.Count == 0)
        {
            TxtStatus.Text = "停止录制任务：请先选中任务行，且任务已启动";
            return;
        }
        foreach (var entry in selected) entry.Runner!.Stop();
        TxtStatus.Text = selected.Count == 1
            ? $"■ 录制任务 '{selected[0].Name}' 停止中…"
            : $"■ {selected.Count} 个录制任务停止中…";
    }

    /// <summary>停止所有任务（20261230 托盘入口）：逐个停掉活动中的回放，与单任务停止同一 Stop 通道
    /// （运行中/等待定时/等待触发器三种活动态才算；跑完挂账的 Runner 不动）。</summary>
    private void StopAllRecTasks()
    {
        var n = 0;
        foreach (var entry in _recTaskEntries)
        {
            if (entry.Runner is not null
                && entry.Runner.Snapshot.State is Core.Tasks.RecTaskRunState.Running
                    or Core.Tasks.RecTaskRunState.WaitingTimer
                    or Core.Tasks.RecTaskRunState.WaitingTrigger)
            {
                entry.Runner.Stop();
                n++;
            }
        }
        TxtStatus.Text = n > 0 ? $"■ 已停止 {n} 个运行中的任务" : "没有运行中的任务";
        Log($"StopAllRecTasks: stopped {n}");
    }

    private void RecTaskList_MouseDoubleClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
    {
        // 双击任务行 → 录制回放页编辑任务（步骤树右键插节点/上下移/删除 + 保存）
        if (RecTaskList.SelectedItem is not RecTaskEntry entry)
        {
            TxtStatus.Text = "编辑录制任务：请先单击任务行选中，再双击进入录制回放页";
            return;
        }
        // ★ 运行中不进编辑：Runner 正遍历 entry.Task 的副本，编辑期间保存会把列表条目换成新副本
        //   （OnPanelTaskSaved），运行中的 Runner 不受影响但状态行与实际内容错位——直接关死这个窗口
        if (entry.Runner is not null
            && entry.Runner.Snapshot.State is Core.Tasks.RecTaskRunState.Running
                or Core.Tasks.RecTaskRunState.WaitingTimer
                or Core.Tasks.RecTaskRunState.WaitingTrigger)
        {
            TxtStatus.Text = $"任务 '{entry.Name}' 运行中：先停止再双击编辑（避免运行状态与编辑内容错位）";
            return;
        }
        // 先载入成功再切页：载入失败（文件丢失/损坏）不把用户丢进空面板
        if (RecordingPanel.OpenTaskFile(entry.SourceFile))
        {
            MainTabs.SelectedItem = TabRecording;
            TxtStatus.Text = $"编辑任务 '{entry.Name}'：改完点「保存任务」（写回 RecordingTasks\\，列表自动同步最新脚本）";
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

    /// <summary>右下角弹 Windows 式通知（autoCloseSec 秒自动关闭，0=常驻点击才关；默认 4 秒，点击关闭，多条堆叠；
    /// level=NotifyLevels 四级着色：信息蓝/成功绿/失败红/警告橙）。</summary>
    private void ShowNotify(string title, string text, int autoCloseSec = 4, string level = Core.Models.NotifyLevels.Info)
        => ToastWindow.Show(title, text, autoCloseSec, level);

    /// <summary>回放 UI 交互通道：主线程实现 + Dispatcher 调度（通知发后即忘，弹窗同步等应答）。</summary>
    private Core.Tasks.PlaybackUi BuildPlaybackUi(string taskName) => new()
    {
        ScreenHighlight = ShowScreenHighlight,
        Notify = (t, x, sec, lv) => Dispatcher.BeginInvoke(() => ShowNotify(string.IsNullOrEmpty(t) ? taskName : t, x, sec, lv)),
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
        var hotkey = entry.Hotkey.Length > 0 ? entry.Hotkey : "未设置";
        var text = s is null
            ? $"任务：{entry.Name}\n热键：{hotkey}\n状态：未启动\n步骤数：{entry.StepCount}\n来源：{entry.SourceFile}"
            : $"任务：{entry.Name}\n热键：{hotkey}\n状态：{s.State}\n当前步骤：{s.CurrentStep}\n进度：{s.CurrentIndex + 1}/{s.TotalSteps}" +
              $"\n循环轮次：{s.LoopRound}\n开始：{s.StartedAt:HH:mm:ss}" +
              (s.EndedAt is not null ? $"\n结束：{s.EndedAt.Value:HH:mm:ss}" : "") +
              (s.LastError is not null ? $"\n错误：{s.LastError}" : "");
        MessageBox.Show(this, text, "录制任务状态");
    }

    private void MenuRecTaskRemove_Click(object sender, RoutedEventArgs e)
    {
        // 20261230 多选：Shift/Ctrl 选中多个 → 一并移除（>1 时先确认，防误删整批）
        var targets = RecTaskList.SelectedItems.OfType<RecTaskEntry>().ToList();
        if (targets.Count == 0) return;
        if (targets.Count > 1)
        {
            var names = string.Join("\n", targets.Select(x => $"  · {x.Name}"));
            if (MessageBox.Show(this, $"将移除 {targets.Count} 个录制任务：\n{names}\n\n任务文件保留（可重新添加）。确定移除？",
                    "移除录制任务", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK)
                return;
        }
        foreach (var entry in targets)
        {
            entry.Runner?.Stop();
            entry.Runner?.Dispose();
            UnregisterTaskHotkey(entry); // 系统热键随列表移除注销（settings 里的记录保留：重新添加同一任务自动恢复热键）
            // 移除即取消固定（否则重启又自动加载回来，"移除"不彻底）
            if (entry.Pinned)
            {
                entry.Pinned = false;
                _settings.PinnedTasks.Remove(Path.GetFullPath(entry.SourceFile));
            }
            _recTaskEntries.Remove(entry);
        }
        try { _settings.Save(SettingsFilePath); } catch { /* 保存失败仅影响下次启动 */ }
        TxtStatus.Text = targets.Count == 1
            ? $"已从列表移除录制任务 '{targets[0].Name}'（JSON 文件保留）"
            : $"已从列表移除 {targets.Count} 个录制任务（JSON 文件保留）";
    }

    /// <summary>录制任务"快捷键设置…"：捕获组合键 → 注销旧键 → 持久化 → 注册新键。</summary>
    private void MenuRecTaskHotkey_Click(object sender, RoutedEventArgs e)
    {
        if (RecTaskList.SelectedItem is not RecTaskEntry entry)
        {
            TxtStatus.Text = "设置热键：请先右键单击任务行选中它";
            return;
        }
        var dlg = new HotkeyDialog(entry.Hotkey.Length > 0 ? entry.Hotkey : null) { Owner = this };
        if (dlg.ShowDialog() != true) return; // 取消
        var newCombo = dlg.HotkeyText ?? "";   // ""=清除
        UnregisterTaskHotkey(entry);
        entry.Hotkey = newCombo;
        // 持久化（key=任务 Id "D" 格式：任务文件重存/编辑保存后热键不丢）
        var key = entry.Task.Id.ToString("D");
        if (newCombo.Length > 0) _settings.TaskHotkeys[key] = newCombo;
        else _settings.TaskHotkeys.Remove(key);
        try { _settings.Save(SettingsFilePath); }
        catch (Exception ex) { TxtStatus.Text = $"⚠ 热键保存失败：{ex.Message}（本次会话内仍生效）"; }
        if (newCombo.Length > 0) RegisterTaskHotkey(entry);
        else TxtStatus.Text = $"任务 '{entry.Name}' 热键已清除";
        RecTaskList.Items.Refresh();
    }

    public MainWindow()
    {
        InitializeComponent();
        
        // ★ 初始化 DesktopElementContext（ListenAction.CreateInstance 的前置条件）
        //   若未初始化，自动录制模式启动 EventListenerCore 时会抛 NullReferenceException
        InitDesktopElementContext();
        
        _settings = AppSettings.Load(SettingsFilePath);
        _saver = new SampleBatchSaver(DataRootDir);
        _saver.Start();
        Directory.CreateDirectory(TodayDataDir); // 启动即创建当日数据目录

        TreeView.ItemsSource = _treeRoots;

        // 录制回放面板：注入元素解析回调（ElementPath → 实时 A11yElement，需 STA 线程抓树）
        RecordingPanel.ResolveElement = ResolveElementForPlayback;
        // 带徽章版：读路径定位缓存（rid 快校验）用；动作路径仍走无徽章版
        RecordingPanel.ResolveElementLocated = ResolveElementForPlaybackLocated;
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
        // ★ 注入截图目标捕获通道（右键"插入截图步骤"用）：蓝框右上角烧杯临时切换为剪刀
        //   （✂ U+2702 用系统字体 Segoe UI Symbol 绘制——Fabric 私有字体无剪刀字形）
        //   （批2.5：触发器插入已改为直接弹编辑弹窗，不再有触发器目标捕获通道）
        RecordingPanel.StartScreenshotCapture = () =>
        {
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
        // ★ 监控采样步骤无独立捕获/执行注入通道（2026-12-21 拍板）：录制中裸点蓝框烧杯=监控采样步骤
        //   （OnCaptureResult 监控分叉）；右键"插入监控采样"入口删除，烧杯是唯一入口；
        //   回放执行并入 Core Runner 单拍直读（读值同款 TryReadProperty），不再注册监控任务
        RecordingPanel.GetExtractMarker = () => _settings.ExtractMarker;
        RecordingPanel.RecordingStateChanged += (recording) =>
        {
            var isAuto = ((System.Windows.Controls.RadioButton)RecordingPanel.RbModeAuto).IsChecked == true;
            var modeText = isAuto ? "(自动模式)" : "(手动模式)";
            TxtStatus.Text = recording ? $"● 操作录制…{modeText}" : "录制已停止";

            // 随鼠标捕获（仅观察）按钮：录制期间禁用（录制有自己的带烧杯捕获，二者不叠加）
            BtnObserveCapture.IsEnabled = !recording;
            if (!recording) BtnObserveCapture.Content = "随鼠标捕获";

            // 录制模式：自动启动/停止静默捕获（鼠标跟踪+树高亮，无捕获框）
            if (recording)
                StartSilentCapture();
            else
                StopSilentCapture();
        };

        RefreshWindows();
        InitRecordingTaskList(); // 任务管理 tab：录制任务列表 + 500ms 状态刷新
        LoadPinnedTasks();       // 启动恢复固定任务（先于托盘初始化：托盘菜单要看到它们）
        InitTrayIcon();          // 系统托盘：❌ 隐藏不退出，右键菜单启动任务

        _drainTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(100) };
        _drainTimer.Tick += (_, _) => DrainCaptureQueue();
        _drainTimer.Start();

        Closed += (_, _) =>
        {
            try { if (_trayIcon is not null) { _trayIcon.Visible = false; _trayIcon.Dispose(); } } catch { }
            _mouseCapture.Stop();
            HollowHighlightDriver.ClearAllHighlighters(); // 原版退出时清理全部高亮器
            _scheduler.Dispose();
            _saver.Dispose(); // 退出前写出全部剩余采样数据
            // 录制任务：停止全部运行中的回放
            foreach (var entry in _recTaskEntries)
            {
                try { entry.Runner?.Stop(); entry.Runner?.Dispose(); } catch { }
            }
            // 全局热键注销（窗口销毁本会自动注销，这里显式走一遍防漏）
            var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
            foreach (var id in _hotkeyEntries.Keys) { try { UnregisterHotKey(hwnd, id); } catch { } }
            _hotkeyEntries.Clear();
            // 兜底：个别环境存在残留前台线程（COM RPC 等）会悬挂进程，
            // 上述清理已同步完成后强制退出，确保点击叉号后进程一定结束
            Application.Current.Shutdown();
            Environment.Exit(0);
        };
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
                // ★ RCA 诊断（2026-12-22 任务栏树根 Name='任务栏'丢失）：抓完立即回显源头事实——
                //   传给采样的 hwnd、根节点 Name 与 RuntimeId（raw HWND 元素 Name=窗口标题''、
                //   provider 片段根 Name='任务栏'，一次区分"采样层就空"还是"显示层丢失"）
                if (snap.Nodes.TryGetValue(snap.RootId, out var rNode))
                    Dispatcher.Invoke(() => Log($"[FASTCAP] hwnd=0x{target.Handle:X} pid={target.ProcessId} rootName={(rNode.Name ?? "<null>")} rootRid={rNode.RuntimeId ?? "<null>"}"));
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
            if (_silentCapturing && _lastHoverResult is { IsValid: true } hover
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

    // ========== 鼠标捕获（静默模式：录制/插入触发器/插入截图/插入监控采样共用） ==========
    /// <summary>启动静默捕获（录制模式/触发器目标捕获用：鼠标跟踪+树高亮+Details刷新，蓝框带烧杯按钮）。</summary>
    private void StartSilentCapture()
    {
        if (_silentCapturing)
        {
            if (_observeCapture)
            {
                // 随鼠标捕获（观察）在跑，录制/插入拾取开始：就地升级为带烧杯的录制模式
                //（同一捕获链不重启——结果事件与树定位一直在岗，只换蓝框形态与烧杯回调）
                _observeCapture = false;
                _mouseCapture.FollowCursor = false; // 不重启实例也要翻转补帧语义：录制静默捕获保持去重
                var drv = HollowHighlightDriver.GetDefaultInstance();
                drv.HighlighterMode = HighlighterMode.HighlighterBeakerTooltip;
                drv.SetCallBackForSnapshot(new Action(OnSnapshotAddTarget));
                BtnObserveCapture.Content = "随鼠标捕获";
                Log("随鼠标捕获 → 升级为录制捕获（烧杯入口恢复）");
            }
            return;
        }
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
        _mouseCapture.FollowCursor = false; // 录制静默捕获保持去重语义：不按光标补帧（录制开始可从观察就地升级，实例复用必须翻转）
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
        try { HollowHighlightDriver.GetDefaultInstance().SetSnapshotIcon("\uF3A6"); } catch { /* 忽略 */ }
        Log("静默捕获已停止");
    }

    // ========== 随鼠标捕获（仅观察：随鼠标蓝框+树定位+Details，要蓝框不要漏斗/烧杯，不参与录制） ==========
    private void BtnObserveCapture_Click(object sender, RoutedEventArgs e)
    {
        if (_observeCapture) { StopObserveCapture(); return; }
        StartObserveCapture();
    }

    /// <summary>启动随鼠标捕获（观察模式）：复用静默捕获同一条链（结果事件→树定位→Details→悬停窗口自动抓树），
    /// 两处不同——① 蓝框用 Highlighter 模式（纯蓝框，右上角无烧杯按钮）且不接烧杯回调（无入口永不触发录制语义）；
    /// ② 结果处理按观察分支走（不自动挂录制监听）。录制中按钮禁用（录制有自己的带烧杯捕获）。</summary>
    private void StartObserveCapture()
    {
        if (_silentCapturing) return; // 录制/插入拾取已在跑：不叠加（按钮此时禁用，防御性兜底）
        _observeCapture = true;
        _silentCapturing = true;      // 复用 _silentCapturing 的结果处理语义（DRAIN 日志/树定位/自动抓树）
        _detailsLocked = false;
        var driver = HollowHighlightDriver.GetDefaultInstance();
        driver.HighlighterMode = HighlighterMode.Highlighter; // 要蓝框不要漏斗：纯蓝框，右上角无按钮
        driver.SetCallBackForSnapshot(null);
        driver.IsEnabled = true;
        _mouseCapture.ResultProduced -= OnCaptureResult;
        _mouseCapture.ResultProduced += OnCaptureResult;
        _mouseCapture.FollowCursor = true;  // 岛外壳同 rid 场景按光标补帧：横划任务栏蓝框能跟到相邻按钮
        _mouseCapture.Start();
        BtnObserveCapture.Content = "停止捕获";
        Log("随鼠标捕获已启动（仅观察：蓝框无烧杯，树随悬停窗口自动抓取定位，不参与录制）");
    }

    /// <summary>停止随鼠标捕获（观察模式独立启停；录制开始会先就地升级为录制捕获，不走这里）。</summary>
    private void StopObserveCapture()
    {
        if (!_observeCapture) return;
        _observeCapture = false;
        _silentCapturing = false;
        _mouseCapture.ResultProduced -= OnCaptureResult;
        _mouseCapture.FollowCursor = false; // 还原默认：后续录制/插入拾取不继承观察模式的补帧语义
        _mouseCapture.Stop();
        ClearHighlight();
        try { HollowHighlightDriver.GetDefaultInstance().Clear(); } catch { /* 忽略清理失败 */ }
        BtnObserveCapture.Content = "随鼠标捕获";
        Log("随鼠标捕获已停止");
    }

    /// <summary>
    /// 烧杯按钮点击回调（原版 Win32SnapshotButton.Clicked，经 SetCallBackForSnapshot 接线，
    /// 在 UI 线程触发）：静默捕获（录制中/插入拾取）的分叉入口——分叉优先级：
    /// 截图（剪刀）→ 触发器（右键"插入触发器"显式发起）→ 监控采样步骤（默认语义）。
    /// </summary>
    private void OnSnapshotAddTarget()
    {
        // ★ 静默分支：烧杯=步骤目标选定（录制中随时可点）
        //   ★ 随鼠标捕获（仅观察）纯蓝框无烧杯，此回调不应触发；防御性直接吞掉
        if (_observeCapture) return;
        if (_silentCapturing)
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
                    var name = string.IsNullOrEmpty(sr.Name) ? $"{sr.ControlType}（pid {sr.ProcessId}）" : sr.Name!;
                    // spec 延迟到目录选定后构建（同监控分叉：v2 补建的子树遍历不挡弹窗）
                    IntPtr shotHwnd = IntPtr.Zero;
                    if (sr.ElementContextId is Guid ecId)
                    {
                        try { shotHwnd = (IntPtr)(GetDataAction.GetElementContext(ecId)?.Element?.NativeWindowHandle ?? 0); }
                        catch { /* context 已被回收，按无句柄处理 */ }
                    }
                    RecordingPanel.OnScreenshotCaptured(() => BuildSpecFromCapture(sr), name, sr.BoundingRectangle!.Value, shotHwnd);
                }
                finally
                {
                    _mouseCapture.ResultProduced += OnCaptureResult;
                }
                return;
            }
            // ★ 监控分叉（录制中裸点烧杯=监控采样步骤，唯一入口）：目标选定 → 弹配置
            //   （批2.5：触发器分叉已删——插入触发器不再经烧杯捕获，直接弹编辑弹窗）
            //   （属性/提取规则/存入变量）→ 插入步骤树（录制不中断）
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
                var name = string.IsNullOrEmpty(mr.Name) ? $"{mr.ControlType}（pid {mr.ProcessId}）" : mr.Name!;
                // 默认选值属性（与"添加监控任务"同款）：数值可画图，更符合监控语义；无 Value 时回退 Name
                // （局部名带 pick 前缀：本方法外层作用域已有同名 options/defaultProp/dlg，CS0136）
                var pickOptions = GetTargetOptionsFromDetails();
                var pickDefaultProp = pickOptions.Any(o => o.Name == "ValuePattern.Value") ? "ValuePattern.Value" : "Name";
                // ★ 当前值取所选属性的实时值而非元素 Name：Name 是"深度/μm："这类标签文本，没法在其上
                //   圈 @@ 提取数字（2026-12-21 用户实测；构造器初始选中不触发示例刷新——示例必须由调用方给对）
                var pickSample = pickOptions.FirstOrDefault(o => o.Name == pickDefaultProp)?.Value is { Length: > 0 } pv
                    ? pv : mr.Name;
                // 项1"监控窗口"：捕获时固化目标顶层窗口名（按元素矩形中心点定根窗取标题；取不到=空串，
                // 弹窗显示占位）——编辑弹窗同源展示与 MonitorStepSpec.WindowName 的数据源
                var pickWindowName = ResolveCaptureWindowName(mr);
                var pickDlg = new AddMonitorDialog(pickDefaultProp, mr.ProcessName ?? "", _settings.ExtractMarker, pickSample,
                    targetOptions: pickOptions, stepMode: true, windowName: pickWindowName) { Owner = this };
                // ★ spec 延迟到确认后构建：v2 逐层身份补建要在目标窗口子树按 rid 精确走一遍（数百次跨进程
                //   COM 往返），弹窗前同步做=开窗卡顿（2026-12-21 用户实测"弹窗太慢"）；弹窗只依赖
                //   Details 面板缓存，不需要 spec
                if (pickDlg.ShowDialog() == true && pickDlg.Confirmed)
                {
                    var spec = BuildSpecFromCapture(mr);
                    Log($"[MONITOR-PICK] beaker on '{name}' → spec={Trunc(spec, 80)}");
                    if (spec.Length == 0)
                    {
                        // ★ fail-closed（2026-12-21 拍板：定位唯一方案=path+sig）：补建失败绝不静默降级
                        //   rid-only（那正是"回放必死/读值空串"的根因）——如实告知，不插步骤
                        TxtStatus.Text = $"无法定位 '{name}' 的逐层身份（目标窗口结构捕获失败），未插入监控步骤——请重试捕获";
                        Log($"[MONITOR-PICK] path+sig 补建失败（pid {mr.ProcessId}, rid={mr.RuntimeId}），不插步骤");
                        RecordingPanel.OnMonitorElementCaptured("", name, null, "");
                    }
                    else
                    {
                        // 单拍语义（2026-12-21 拍板）：步骤只带 属性/提取规则；读到的值存 node.VarName，
                        // 重复采样由外层 循环/定时器 控制——不再注册监控任务
                        var monitor = new Core.Models.MonitorStepSpec
                        {
                            ElementSpec = spec,
                            ElementName = name,
                            Property = pickDlg.MonitorProperty,
                            Extractors = pickDlg.Extractors.ToList(),
                            VarNames = pickDlg.VarNames.ToList(), // 多变量：各规则的显式存入变量名
                            AutoSaveData = pickDlg.AutoSaveData, // 项3：自动保存/报告随插入落配置
                            AutoReport = pickDlg.AutoReport,
                            WindowName = pickWindowName, // 项1：捕获时固化顶层窗口名
                        };
                        RecordingPanel.OnMonitorElementCaptured(spec, name, monitor, pickDlg.VarName);
                    }
                }
                else
                {
                    RecordingPanel.OnMonitorElementCaptured("", name, null, "");
                }
            }
            finally
            {
                _mouseCapture.ResultProduced += OnCaptureResult;
            }
            return;
        }
    }

    /// <summary>捕获结果的顶层窗口标题（项1"监控窗口"）：按元素矩形中心点定根窗取标题。
    /// 取不到（桌面空白/结构异常）返回空串——弹窗显示占位，不猜。</summary>
    private static string ResolveCaptureWindowName(MouseCaptureResult r)
    {
        try
        {
            if (r.BoundingRectangle is not { } rect) return "";
            var root = PixelRouteWin32.RootWindowAtPoint((rect.Left + rect.Right) / 2, (rect.Top + rect.Bottom) / 2);
            return root == IntPtr.Zero ? "" : PixelRouteWin32.GetTitle(root);
        }
        catch { return ""; }
    }

    /// <summary>从鼠标捕获结果构建捕获 spec（spec:v3|route=structure，逐层 path+sig；回放经
    /// ResolveBySpec 的 path+sig 通道逐层认亲）。★ 定位唯一方案 = path+sig（2026-12-21 拍板）：
    /// 捕获时刻以 rid 为索引在目标进程可见顶层窗子树找到捕获元素（内存态，烧杯点击暴露的唯一
    /// 句柄），Core raw walker 补建 根→元素 的子索引路径与逐层身份（SpecResolver.BuildPathSigByPid）。
    /// ★ rid 不写入 spec（2026-12-22 拍板）：任务持久化 + 被测软件重启是常态，rid 落盘即死数据，
    /// 定位与读值兜底都不消费它。旧 WPF 补建以 (0,0) 坐标取窗（X/Y 恒 0）必败且静默降级
    /// rid-only——已废；补建失败一律返回空串 fail-closed（调用方不插步骤并提示重捕）。</summary>
    private static string BuildSpecFromCapture(MouseCaptureResult r)
    {
        if (string.IsNullOrEmpty(r.RuntimeId)) return ""; // 无 rid 索引：捕获瞬间都找不到元素，无从补建
        var b = r.BoundingRectangle;
        var rect = b is { } rect2 && rect2.Width > 0 && rect2.Height > 0
            ? $"{rect2.Left},{rect2.Top},{rect2.Right},{rect2.Bottom}" : "";
        var built = SpecResolver.BuildPathSigByPid((uint)r.ProcessId, r.RuntimeId!);
        if (built is null) return ""; // 补建失败：fail-closed，不降级 rid-only
        var (_, title, path, sig) = built.Value;
        var v2Part = $"|title={Uri.EscapeDataString(title)}|path={string.Join("/", path)}|sig={string.Join(",", sig)}";
        return $"spec:v3|route=structure|proc={Uri.EscapeDataString(r.ProcessName ?? "")}|pid={r.ProcessId}" +
               v2Part +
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

        // ★ 随鼠标捕获观察分支：XAML 岛（Win11 任务栏/开始菜单）FromPoint 穿不透，捕获只回岛外壳
        //   （Shell_TrayWnd Pane，supported=[]，20 秒悬停只产 1 帧就是停壳不动的实锤）——与录制端
        //   语义探测 ②½ 同一根因同一修法：向下做"点在矩形内"最深 ControlView 命中，
        //   身份/矩形/rid 全部换成最深命中，蓝框/Details/树定位（runtime 精确）跟着到真按钮。
        //   ★ 下钻点必须是真实光标位置，不是捕获矩形中心：外壳=整条任务栏时中心会落在隔壁按钮上
        //     （2026-12-22 uamcp 实机实锤：光标悬停'网易邮箱大师'，按中心下钻命中旁边的'T3 Code'，
        //     换元后 CursorStillOn=false → ApplyTree 补定位整块静默跳过，树永不高亮）。
        if (_observeCapture && el is not null && result.BoundingRectangle is { } capRect)
        {
            try
            {
                using var session = UiTreeMonitor.Core.Uia.UiaSession.Create(); // UI 线程是 STA
                var cur = WindowEnumerator.GetCursorPosition();
                var cx = cur?.X ?? (capRect.Left + capRect.Width / 2);
                var cy = cur?.Y ?? (capRect.Top + capRect.Height / 2);
                var deep = session.FindDeepestAtPoint(el, cx, cy);
                if (deep is not null)
                {
                    var deepName = TreeSampler.ReadName(deep);
                    var deepType = TreeSampler.ControlTypeName(TreeSampler.ReadControlTypeId(deep));
                    Log($"[OBSERVE] XAML 岛下钻: '{Trunc(deepName ?? "", 40)}'({deepType}) rid={Trunc(TreeSampler.ReadRuntimeId(deep) ?? "", 30)}");
                    el = deep;
                    result = result with
                    {
                        Name = deepName,
                        ControlType = deepType,
                        AutomationId = TreeSampler.ReadAutomationId(deep),
                        ClassName = TreeSampler.ReadClassName(deep),
                        BoundingRectangle = deep.BoundingRectangle is { Width: > 0, Height: > 0 } dr
                            ? dr : result.BoundingRectangle,
                        RuntimeId = TreeSampler.ReadRuntimeId(deep),
                    };
                }
            }
            catch { /* 下钻失败沿用原捕获，不影响观察链 */ }
        }

        // ★ 静默/正常捕获统一：蓝框+烧杯+文字（静默模式的烧杯=触发器入口，OnSnapshotAddTarget 分叉处理）
        driver.SetElement(el);
        _lastHoverResult = result; // 供烧杯按钮回调（OnSnapshotAddTarget）取当前悬停元素

        // ★ 自动录制补挂：录制开始时可能无目标（监听器以自由模式启动或未启动），
        //   悬停到目标元素后自动升级/切换监听（兑现"悬停后监听自动生效"的提示）；
        //   同时传悬停元素 ElementContext id（EventListenerCore 爬到顶层窗口做窗口级挂载）
        //   ★ 随鼠标捕获（仅观察）不走这里：_silentCapturing 复用但不参与录制（不挂监听）
        if (_silentCapturing && !_observeCapture && result.ProcessId != 0)
            RecordingPanel.TryAttachAutoListener(result.ProcessId, result.ElementContextId);

        // ★ Details 跟随鼠标捕获刷新（未锁定时）
        if (!_detailsLocked) ApplyDetails(el, result);

        // 未加载树或目标进程变化 → 自动抓新窗口树（选窗照"点在谁身上抓谁"，见 SelectCaptureWindow）
        if (_currentTree is null || _currentTarget is null || _currentTarget.ProcessId != result.ProcessId)
        {
            var win = SelectCaptureWindow(result);
            if (win is not null)
                CaptureTree(win);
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
    /// <summary>自动抓树选窗："点在谁身上抓谁"。Win32 WindowFromPoint（捕获矩形中心）→ 顶层根窗。
    /// 命中的窗口不在枚举列表（Shell_TrayWnd 无标题被过滤）时按句柄直接构造；仍无窗口再按 pid 兜底。
    /// 旧写法 FirstOrDefault(pid) 在多窗进程（explorer：任务栏/Progman/若干顶层窗）上是抽签——
    /// 抓回来的树跟悬停目标对不上（任务栏悬停抓成 Progman 桌面，2026-12-22 实锤）；
    /// XAML 岛元素 NativeWindowHandle=0（实测），元素自身拿不到 hwnd，只能按点定窗。</summary>
    private TargetWindowInfo? SelectCaptureWindow(MouseCaptureResult result)
    {
        IntPtr pointHwnd = IntPtr.Zero;
        if (result.BoundingRectangle is { } rc)
            pointHwnd = UiTreeMonitor.Core.Uia.PixelRouteWin32.RootWindowAtPoint(
                rc.Left + rc.Width / 2, rc.Top + rc.Height / 2);
        var wins = WindowEnumerator.EnumerateWindows();
        var win = pointHwnd != IntPtr.Zero
            ? wins.FirstOrDefault(x => x.Handle == pointHwnd) ?? WindowEnumerator.FromHandle(pointHwnd)
            : null;
        win ??= wins.FirstOrDefault(x => x.ProcessId == result.ProcessId);
        return win is null ? null : new TargetWindowInfo(win.ProcessId, win.Handle, win.ProcessName, win.Title);
    }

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

        // 定位失败：树可能过期（元素重建/页面切换/滚动），也可能当前树抓错了窗口
        // （旧 pid 抽签遗留——同 pid 下重抓必须朝落点窗口，而不是把错窗口再抓一遍）。
        // 同一进程下自动重抓一次（节流，按进程分桶）。
        var now = DateTime.Now;
        var lastRecaptureAt = _lastAutoRecaptureAtByPid.TryGetValue(result.ProcessId, out var t) ? t : DateTime.MinValue;
        if (_currentTarget is not null && _currentTarget.ProcessId == result.ProcessId
            && (now - lastRecaptureAt).TotalSeconds > 3)
        {
            _lastAutoRecaptureAtByPid[result.ProcessId] = now;
            Log($"[HIGHLIGHT] miss → 自动重抓树 (name={result.Name} type={result.ControlType} rid={result.RuntimeId})");
            var target = SelectCaptureWindow(result) ?? _currentTarget;
            CaptureTree(target, force: true);   // 必须绕过缓存，否则"重抓"只是复用旧树，永远自愈不了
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

    /// <summary>任务重名校验（传给 AddMonitorDialog 在弹窗内提示，不关闭弹窗）：
    /// 查调度器当前注册的监控任务（回放监控采样是唯一的任务来源）。</summary>
    private bool TaskNameExists(string name)
        => _scheduler.Hosts.Any(h => string.Equals(h.Name, name, StringComparison.OrdinalIgnoreCase));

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
                    // 项1 双端同形态：示例值与运行时同过 StripNodeValueDisplay（剥前缀、引号、枚举后缀）——
                    // 旧实现只剥"属性名 = "前缀（StripPropPrefix），用户在带引号示例上圈标记编译出引号锚点，
                    // 运行时读值已是裸值 → 锚点永不匹配、提取静默落空串（20261222 归因闭环的修复点）。
                    options.AddRange(pat.SubProperties.Select(sp => new TargetOption($"{pat.Name}.{sp.Name}",
                        UiTreeMonitor.Core.Uia.EffectProbe.StripNodeValueDisplay(StripPropPrefix(sp.Name, sp.FullValue))
                            ?? StripPropPrefix(sp.Name, sp.FullValue))));
                else
                    options.Add(new TargetOption(pat.Name, pat.Value));
            }
        }
        return options;
    }

    /// <summary>去掉 MakeSubProperty 统一加的"属性名 = "前缀：监控弹窗的当前值示例必须是纯值——
    /// 用户在示例上圈 @@ 提取标记，圈的是数字本身（"Value = @@678.378@@" 多绕一层还混入非值文本）。</summary>
    private static string StripPropPrefix(string name, string full) =>
        full.StartsWith(name + " = ", StringComparison.Ordinal) ? full[(name.Length + 3)..] : full;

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
        // [ACTION诊断] 点击时刻的缓存元素身份（pid/name/矩形）——判定 Details 是否被后续悬停换成了别的元素
        // ★ 整块 try/catch：A11yElement 的 dynamic 属性（Name/BoundingRectangle）缺缓存时读值会抛
        //   RuntimeBinderException，诊断代码不许成为崩溃点（20261230 ProcessId 裸读崩进程教训）
        {
            try
            {
                string nm = "";
                try { nm = TreeSampler.ReadName(_detailsA11yElement) ?? ""; } catch { }
                var r = _detailsA11yElement.BoundingRectangle;
                UiTreeMonitor.Core.AppLog.Write("ACTION",
                    $"Actions clicked: detailsEl pid={_detailsPid} name='{Trunc(nm, 40)}' rect=({r.Left},{r.Top},{r.Right - r.Left}x{r.Bottom - r.Top}) patIdx={patIdx} pattern={patternName}");
            }
            catch { /* 诊断日志，读不到身份不致命 */ }
        }

        // ★ 执行前重解析实时元素：SelectAction 的 POI context 会被下一次捕获替换，
        //   缓存 A11yElement.Patterns 里的 COM 引用随即失效（历史上观测到调用抛 0x80131509 /
        //   0x80040201；20261230 改判后 0x80131509=InvalidOperationException，引用失效的主标记
        //   是 0x80040201，见 PatternActionRunner.ExplainHResult）。
        //   用锚点矩形中心 ElementFromPoint 重取，并用 RuntimeId（或矩形）确认是同一个元素。
        // ★ 锚点必须是 Details 元素自身（rect+rid）：_detailsLocked 后 Details 冻结而悬停继续刷新，
        //   锚 _lastHoverResult 会解析到"当前悬停的无关元素"并误标 FRESH（20261230 挂账修复）。
        //   Details 矩形读不到（dynamic 缺缓存/COM 已失效）且未锁定（此时 Details==悬停）才回落悬停结果。
        System.Drawing.Rectangle? anchorRect = null;
        string? anchorRid = null;
        string anchorSrc;
        try
        {
            var dr = _detailsA11yElement.BoundingRectangle;
            if (dr.Width > 0 && dr.Height > 0)
            {
                anchorRect = dr;
                try { anchorRid = TreeSampler.ReadRuntimeId(_detailsA11yElement); } catch { }
            }
        }
        catch { /* Details 缓存不可读 → 走回落 */ }
        if (anchorRect is not null)
            anchorSrc = "details";
        else if (!_detailsLocked && _lastHoverResult is { IsValid: true, BoundingRectangle: { } hrect }
                 && hrect.Width > 0 && hrect.Height > 0)
        {
            anchorRect = hrect;
            anchorRid = _lastHoverResult.RuntimeId;
            anchorSrc = "hover(回落)";
        }
        else
            anchorSrc = "none";

        var element = _detailsA11yElement;
        var pattern = capturedPattern;
        var liveEl = anchorRect is not null ? ResolveLiveDetailsElement(anchorRect.Value, anchorRid) : null;        // [ACTION诊断] 分支判定：FRESH=用重解析的新鲜 Pattern；MIDDLE=重解析到同一元素但无同名 Pattern（提示后沿用捕获引用）；STALE=重解析失败（沿用捕获引用）
        {
            string branch;
            if (liveEl is null) branch = "STALE(重解析失败→沿用捕获引用)";
            else if (FindPatternByName(liveEl, patternName) is not null)
            {
                branch = "FRESH(重解析成功→用新鲜 Pattern)";
                try
                {
                    var lr = liveEl.BoundingRectangle;
                    UiTreeMonitor.Core.AppLog.Write("ACTION",
                        $"Resolve FRESH: liveEl pid={liveEl.ProcessId} rect=({lr.Left},{lr.Top},{lr.Right - lr.Left}x{lr.Bottom - lr.Top})");
                }
                catch { /* 诊断日志，读不到矩形不致命 */ }
            }
            else branch = "MIDDLE(重解析到同一元素但无同名Pattern→提示后沿用捕获引用)";
            UiTreeMonitor.Core.AppLog.Write("ACTION", $"Resolve branch: {branch} anchor={anchorSrc} rect={anchorRect?.ToString()}");
        }
        if (liveEl is not null && FindPatternByName(liveEl, patternName) is { } freshPattern)
        {
            element = liveEl;
            pattern = freshPattern;
        }
        else if (liveEl is null)
        {
            TxtStatus.Text = "元素已失效，暂用捕获时的引用；若执行失败请把鼠标移回该元素重新捕获";
        }
        else
        {
            // MIDDLE：重解析确认了同一元素，但新鲜数据里没有同名 Pattern（如 Edge 网页控件 pattern 集
            // 随页面状态漂移）。不再静默沿用——给用户可见提示，沿用捕获引用试执行。
            TxtStatus.Text = $"重解析成功但新鲜数据中无 {patternName}（元素 pattern 集已变化），暂用捕获时的引用执行";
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
    /// 缓存里 A11yElement.Patterns 中的 COM 引用随之失效 —— 之后点 Actions 就会失败
    /// （0x80040201 元素不可用；历史上也观测过 0x80131509，20261230 改判见 ExplainHResult）。用调用方给的锚点矩形中心做 ElementFromPoint 重取，
    /// 再用 RuntimeId（读不到时用矩形相等）确认是同一条元素，保证拿到新鲜 Pattern。
    /// 锚点由调用方决定（Details 元素优先，读不到才回落悬停结果——见 PatternAction_Click 内注释）。
    /// </summary>
    private Axe.Windows.Core.Bases.A11yElement? ResolveLiveDetailsElement(System.Drawing.Rectangle rect, string? anchorRid)
    {
        if (rect.Width <= 0 || rect.Height <= 0) return null;

        int cx = rect.Left + rect.Width / 2;
        int cy = rect.Top + rect.Height / 2;
        try
        {
            using var session = UiTreeMonitor.Core.Uia.UiaSession.Create(); // UI 线程是 STA
            var el = session.GetElementFromPoint(cx, cy);
            if (el is null) return null;

            var rid = TreeSampler.ReadRuntimeId(el);
            bool same = !string.IsNullOrEmpty(anchorRid) && rid == anchorRid;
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
    /// spec:v2/v3 经 ResolveBySpec；其余定位串（v1 旧脚本、裸名称等）一律显式失败——
    /// 不做任何模糊兜底，宁可失败也不猜。</summary>
    private Axe.Windows.Core.Bases.A11yElement? ResolveElementForPlayback(string elementPath)
        => ResolveElementForPlaybackLocated(elementPath)?.Elem;

    /// <summary>上式的带徽章版（定位缓存 B 方案）：返回值多一枚 rid 活性徽章供读路径快校验；
    /// 定位语义与日志一字不差（同一实现体，徽章只是搭车）。</summary>
    private Core.Uia.LocatedElement? ResolveElementForPlaybackLocated(string elementPath)
    {
        if (elementPath.StartsWith("spec:", StringComparison.Ordinal))
        {
            // ★ 弹出菜单/对话框是**异步**出现的：上一步刚 Expand 了菜单，菜单项要 200~500ms 才真正
            //   进入 UIA 树。单次探测会直接判"元素未找到"，表现为浏览器回放随机失败（GitHub 弹出
            //   菜单第 2 步实测）。短重试：命中即返回（零额外开销），只有真没命中才等这 400ms。
            for (var attempt = 0; attempt < 3; attempt++)
            {
                var bySpec = ResolveBySpecLocated(elementPath);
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

    /// <summary>解析录制 spec 并在候选窗口中精确定位元素（零模糊兜底，回放契约重构方案 §6.2）。
    /// 无徽章包装：定位语义见 ResolveBySpecLocated。</summary>
    private Axe.Windows.Core.Bases.A11yElement? ResolveBySpec(string spec) => ResolveBySpecLocated(spec)?.Elem;

    /// <summary>上式的带徽章版（定位缓存 B 方案，2026-12-23）：结构路线命中时除 A11yElement 外
    /// 再发一枚 rid 活性徽章（FindLocatedByPathSig 与 FindByPathSig 同一内核，校验语义一字不差）。
    /// · spec:v3 带 path/sig → 逐层身份校验（verified/drifted 两态，drifted 一个动作都不发；
    ///   窗口层 sig[0] 按方案A：标题失配放行+记账，2026-12-29 拍板）；
    /// · spec:v1 / 无身份信息 → 显式失败（旧契约已停用，提示重录）。</summary>
    private Core.Uia.LocatedElement? ResolveBySpecLocated(string spec)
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

            // ★ 唯一定位通道：path+sig 确定性逐层校验（2026-12-22 拍板：元素层统一 IdentityPassed——
            //   ControlType+Name 或 AutomationId+Name 组合全等；2026-12-29 方案A：窗口层标题失配
            //   降级为线索放行+记账——标题随录制动作易变，不是身份漂移；type/autoId 锚全不符仍拒。
            //   仅 verified/窗口层记账放行 → 命中，drifted 一个动作都不发，失败消息带断点层号）。
            if (f.HasPathSig)
            {
                var lastDetail = "";
                var candidateDetails = new List<string>();
                var candidates = CandidateWindows(f, hasTarget, hasRect, rl, rt, rr, rb);

                // 标题一致者排最前（只排序不剔除——纯加速线索；方案A后标题对上的窗优先被试到，
                // 标题已变的窗靠窗口层判据兜住：type/autoId 相符即放行）
                if (f.Title.Length > 0)
                    candidates = candidates
                        .OrderBy(h => Core.Uia.PixelRouteWin32.GetTitle(h) == f.Title ? 0 : 1)
                        .ToList();

                foreach (var h in candidates)
                {
                    try
                    {
                        // sig[0] 先行：窗口层身份不符即 ms 级否定一个窗口，逐窗试到命中为止
                        // （FindLocatedByPathSig 与 FindByPathSig 同一内核 FindRawByPathSig，多带一枚 rid 徽章）
                        var located = Core.Uia.SpecResolver.FindLocatedByPathSig(h, f.Path!, f.Sig!, out var verdict, out var vdetail);
                        if (located is not null)
                        {
                            Log($"ResolveBySpec: {vdetail} (hwnd {h}) → 回放目标");
                            Core.Uia.PlaybackResolve.SetDetail(""); // 仅 verified 命中，无弱相符可记账
                            return located;
                        }
                        candidateDetails.Add($"hwnd {h}: {vdetail}");
                        lastDetail = vdetail;
                    }
                    catch { /* 窗口可能已关闭 */ }
                }

                // ★ 全 drifted 即拒绝执行该步（2026-12-22 拍板：无 weak/自愈/rid 任何兜底——确定性唯一）
                var allDetails = string.Join(" ┃ ", candidateDetails);
                Log($"ResolveBySpec: path+sig 判定 drifted → 拒绝执行该步（确定性唯一，无任何兜底）。逐候选: {allDetails}");
                Core.Uia.PlaybackResolve.SetDetail(lastDetail.Length > 0 ? lastDetail : "path+sig drifted");
                return null;
            }

            // ★ rid-only 定位通道已删除（2026-12-21 拍板：定位唯一方案=path+sig）：rid 只是索引不是身份
            //   （hwnd 回收误指、目标重启即变，一致性E2E 五连失败实锤）。旧 rid-only 捕获 spec
            //   （烧杯补建必败年代的产物）不再凭 rid 定位——显式失败提示重捕，
            //   绝不静默换目标（那正是"点错了也报✓"的来源）。
            var msg = f.Version == "v1"
                ? "spec:v1 旧脚本已停用（v2 契约无模糊兜底），请重新录制该任务"
                : "spec 无逐层身份（path/sig）——rid-only 定位已废弃（rid 是索引不是身份），请重新捕获该监控点";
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
            // ★ 预热 UIA：确保 UIA COM 已初始化（STA 线程）。
            // 20261222 RCA：必须走原生 COM（UiaSession.WarmUpNative）——旧写法摸
            // System.Windows.Automation（托管桥）会把旧 shim UIAutomationClient.dll 加载进进程，
            // 此后所有原生通道对 hwnd 元素的 Name 降级为窗口标题，任务栏树根 Name='任务栏'
            // 被吞成 class 名（E5 单变量实锤，AI 纯 COM 通道不受影响）。
            UiTreeMonitor.Core.Uia.UiaSession.WarmUpNative();
            Log($"InitDesktopElementContext → OK (UIA COM initialized)");
        }
        catch (Exception ex)
        {
            Log($"InitDesktopElementContext → WARNING: {ex.GetType().Name}: {ex.Message}");
        }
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

    private void BtnAbout_Click(object sender, RoutedEventArgs e)
    {
        var asm = typeof(MainWindow).Assembly;
        var os = System.Runtime.InteropServices.RuntimeInformation.OSDescription;
        MessageBox.Show(this,
            "UI 结构树监控平台\n\n" +
            $"版本：{asm.GetName().Version}\n" +
            $"运行时：.NET {Environment.Version}\n" +
            $"系统：{os}",
            "关于", MessageBoxButton.OK, MessageBoxImage.Information);
    }
}
