using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using UiTreeMonitor.Core.Filters;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Persistence;

namespace UiTreeMonitor.App;

/// <summary>
/// 值提取规则行 VM：Sample 预填当前值，用户在其中插入截取标记（或改为 re:正则）；
/// Preview 实时显示提取结果；Rule 编译为锚点正则（存入任务配置）。
/// </summary>
public sealed class ExtractRuleItem : INotifyPropertyChanged
{
    private readonly string _marker;
    private string _sample = "";
    private string _liveValue = "";

    public ExtractRuleItem(string marker, string sample)
    {
        _marker = marker;
        _sample = sample;
        _liveValue = sample; // 标记行预览用 Sample 自身；re: 行的实时值随后由弹窗刷新
    }

    /// <summary>示例文本（含用户插入的标记对；或 re: 开头的正则）。</summary>
    public string Sample
    {
        get => _sample;
        set
        {
            _sample = value;
            // 必须同时通知 Sample（程序赋值时 TextBox 回读）与 Preview（预览刷新）
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Sample)));
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Preview)));
        }
    }

    /// <summary>本条规则的存入变量名（步骤模式；2026-12-25 多变量）。空=回落旧约定 {首变量名.序号} 派生。</summary>
    public string VarName { get; set; } = "";

    /// <summary>当前实时裸值（re: 正则行的预览样本——re: 行的 Sample 是规则文本本身，
    /// 拿它当样本=正则套在自己身上，预览恒显示"re:…（文本）"假象；项1 预览修复）。</summary>
    public string LiveValue
    {
        get => _liveValue;
        set
        {
            _liveValue = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Preview)));
        }
    }

    /// <summary>
    /// 编译后的提取规则：re: 开头 → 剥前缀存正则；含成对标记 → 锚点正则；均否 → null（无效行，不保存）。
    /// </summary>
    public string? Rule => Sample.TrimStart().StartsWith("re:", StringComparison.OrdinalIgnoreCase)
        ? Sample.Trim()[3..]
        : ValueExtractor.CompileFromMarkedSample(Sample, _marker);

    /// <summary>
    /// 提取预览（对实时裸值应用规则），随 Sample/LiveValue 变化实时刷新。
    /// 自动识别提取值类型并标注：数值（可画数据图）/ 文本。
    /// </summary>
    public string Preview
    {
        get
        {
            var rule = Rule;
            if (rule is null)
                return $"（未识别规则：请在值中用 {_marker}…{_marker} 圈出要提取的部分，或以 re: 开头写正则）";
            var isRegex = Sample.TrimStart().StartsWith("re:", StringComparison.OrdinalIgnoreCase);
            // re: 行对实时裸值求预览；标记行对示例去标记后的原文求预览
            var plain = isRegex ? LiveValue : Sample.Replace(_marker, "");
            var result = ValueExtractor.ExtractOne(plain, rule);
            if (result.Length == 0) return "提取预览：（空，请检查标记位置或正则）";
            var type = double.TryParse(result.Trim(), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out _) ? "数值" : "文本";
            return $"提取预览：{result}（{type}）";
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;
}

/// <summary>监控目标下拉选项（Properties/Patterns 属性名 + 当前值示例）。</summary>
public sealed record TargetOption(string Name, string? Value);

/// <summary>"添加监控对象"弹窗（右键 Details 属性/Pattern 时弹出）。</summary>
public partial class AddMonitorDialog : Window
{
    private readonly ObservableCollection<ExtractRuleItem> _rules = new();
    private string _marker = "@@"; // 当前截取标记（构造时按全局设置初始化）
    private readonly Func<string, bool>? _nameExists; // 重名校验（弹窗内提示，不关弹窗）
    private readonly string _monitorProperty; // 下拉初始选中项（兜底：下拉无此项时用）
    private readonly bool _stepMode; // 步骤模式（插入/编辑监控采样步骤）：单拍语义——隐藏 间隔/时长/数据保存，显示"存入变量"
    private readonly string _initialVarName = "value"; // 传入的基变量名（编辑旧任务回填第 1 条规则用；多变量回落基名）

    public string TaskName { get; private set; } = "";
    /// <summary>监控目标：下拉选择（Properties 属性名 / Pattern.子属性 路径）。</summary>
    public string MonitorProperty => (CmbMonitorProperty.SelectedItem as TargetOption)?.Name ?? _monitorProperty;
    public string ProcessName { get; private set; } = "";
    public int IntervalMs { get; private set; } = 500;
    public int DurationSec { get; private set; } = 0; // 0=无限
    /// <summary>步骤模式：值1 的存入变量名（=第 1 条规则的显式变量名；后续步骤以 {变量} 引用）。</summary>
    public string VarName { get; private set; } = "";
    /// <summary>值提取规则（锚点正则 / 正则），空=记录原始值。</summary>
    public IReadOnlyList<string> Extractors { get; private set; } = Array.Empty<string>();
    /// <summary>各规则的显式存入变量名（与 Extractors 一一对应；步骤模式产出，任务模式全空）。</summary>
    public IReadOnlyList<string> VarNames { get; private set; } = Array.Empty<string>();
    /// <summary>步骤模式（规则行内显示"存入变量"输入框；任务模式监控页无变量概念，XAML 绑定用）。</summary>
    public bool StepMode => _stepMode;
    /// <summary>项3：自动保存采样数据（回放结束生成带时间戳 CSV，落 RecordingData\）。</summary>
    public bool AutoSaveData { get; private set; }
    /// <summary>项3：随 CSV 一并生成 HTML 绘图报告（依赖自动保存）。</summary>
    public bool AutoReport { get; private set; }
    /// <summary>保存策略：每 N 个采样点批量写盘（未按点保存时=int.MaxValue，即不启用）。</summary>
    public int SaveBatchPoints { get; private set; } = 1;
    /// <summary>保存策略：最长 T 秒写盘一次（未按时间保存时=0，即不启用）。</summary>
    public int SaveIntervalSec { get; private set; } = 0;
    public bool Confirmed { get; private set; }

    public AddMonitorDialog(string monitorProperty, string processName, string? defaultMarker = null,
        string? sampleValue = null, Func<string, bool>? nameExists = null,
        IReadOnlyList<TargetOption>? targetOptions = null,
        bool stepMode = false, MonitorStepSpec? prefill = null, string? varName = null,
        string? windowName = null)
    {
        InitializeComponent();
        // 打开即完整显示全部内容（超出屏幕时仍可滚动/拉伸：MaxHeight 限制 + 用户拖动后自动转手动尺寸）
        MaxHeight = SystemParameters.WorkArea.Height - 60;
        _nameExists = nameExists;
        _initialVarName = string.IsNullOrWhiteSpace(varName) ? "value" : varName.Trim();
        _monitorProperty = monitorProperty;
        TxtProcessName.Text = processName;
        ProcessName = processName;
        TxtSampleValue.Text = sampleValue ?? "";

        // 监控目标下拉：当前元素 Properties + Patterns 的全部可监控属性；初始选中右键项
        var options = targetOptions is { Count: > 0 }
            ? targetOptions.ToList()
            : new List<TargetOption> { new(monitorProperty, sampleValue) };
        if (options.All(o => o.Name != monitorProperty))
            options.Insert(0, new TargetOption(monitorProperty, sampleValue));
        CmbMonitorProperty.ItemsSource = options;
        // ★ 先挂 SelectionChanged 再设选中项：初始选中也要把当前值刷成所选属性的实时值——
        //   旧序先设后挂，初始选中从不触发刷新，示例值永远停在入参 sampleValue（调用方传的元素
        //   Name="深度/μm："这类标签文本），用户没法在数字上圈 @@ 提取标记（2026-12-21 用户实测）
        CmbMonitorProperty.SelectionChanged += CmbMonitorProperty_SelectionChanged;
        CmbMonitorProperty.SelectedItem = options.First(o => o.Name == monitorProperty);

        // 任务名默认：进程-属性（属性中的 . 换成 -，可自由编辑）
        TxtTaskName.Text = $"{processName}-{monitorProperty.Replace('.', '-')}";
        // 默认一条规则：预填当前值（用户在其中插入标记圈出要提取的部分）；步骤模式带首变量名
        _marker = UiTreeMonitor.Persistence.AppSettings.NormalizeMarker(defaultMarker);
        _rules.Add(new ExtractRuleItem(_marker, TxtSampleValue.Text)
        {
            VarName = stepMode ? (string.IsNullOrEmpty(varName) ? "value" : varName) : "", // 多变量：值1 名（必填；用参数非字段——_stepMode 此时还未赋值）
        });
        ExtractRules.ItemsSource = _rules;
        TxtExtractHint.Text = $"规则：点「插入标记」在示例值中要提取部分的前后各插一次 {_marker}" +
            $"（如 {_marker}614.466{_marker} → 614.466，程序解析两处标记位置生成规则）；" +
            "或把文本改为 re:(\\d+\\.?\\d*) 形式的正则（取第一捕获组）。多条规则依次产出 值1、值2…，" +
            "每条规则各自存入自己的变量（第 1 条必填；2..N 留空=按旧约定 {首变量名.2}..{首变量名.N} 派生），供后续步骤引用；删除全部规则则记录原始值。" +
            "示例值与回放读到的值同形态（裸值，无引号/前缀）；标记夹在任意位置均可提取，值类型自动识别（数值可画数据图，文本/布尔仅采集）。";

        // 保存策略候选联动：切换单选时启用/禁用对应输入
        RbSaveByPoints.Checked += (_, _) => SetSaveModeEnabled(byPoints: true);
        RbSaveByTime.Checked += (_, _) => SetSaveModeEnabled(byPoints: false);

        // 步骤模式（单拍语义，2026-12-21 拍板）：步骤不自带 采集间隔/监控时长/落盘循环——重复采样
        // 由外层 循环/定时器 控制；弹窗只留 属性/提取规则/存入变量。任务模式（监控页）不受影响
        _stepMode = stepMode;
        if (stepMode)
        {
            Title = "插入监控采样步骤";
            BtnOK.Content = "确定插入";
            // 多变量（2026-12-25）：存入变量移到每条规则行内（首条必填、2..N 可留空派生）——
            // 旧的单一"存入变量"行（GridVarName）保持隐藏，避免两处同名输入打架
            GridInterval.Visibility = Visibility.Collapsed;
            GridDuration.Visibility = Visibility.Collapsed;
            SepAfterDuration.Visibility = Visibility.Collapsed;
            LblSaveTitle.Visibility = Visibility.Collapsed;
            PnlSave.Visibility = Visibility.Collapsed;
            TxtSaveHint.Visibility = Visibility.Collapsed;
            TxtTaskOnlyHint.Visibility = Visibility.Collapsed;
            PnlMonitorExport.Visibility = Visibility.Visible; // 项3：步骤模式的自动保存/报告勾选（任务模式有自己的保存面板）

            // 项1 同源重构：步骤模式不显示目标进程（稳定标识是窗口不是进程）；
            // "任务名称"行改为"监控窗口"只读展示捕获时固化的顶层窗口名
            GridProcessName.Visibility = Visibility.Collapsed;
            LblTaskName.Text = "监控窗口：";
            TxtTaskName.IsReadOnly = true;
            TxtTaskName.Background = new SolidColorBrush(Color.FromRgb(0xF4, 0xF9, 0xFF));
            TxtTaskName.ToolTip = "捕获时固化的目标顶层窗口名（监控目标所在的窗口）";
            TxtTaskName.Text = string.IsNullOrWhiteSpace(windowName)
                ? "（未记录窗口名——旧任务编辑不回填，重录后固化）"
                : windowName;
        }
        if (prefill is not null)
            PrefillForEdit(prefill);
    }

    /// <summary>编辑已有监控采样步骤：反填 提取规则（目标元素已固化，属性下拉仅含原属性；变量名由调用方经 varName 传入）。</summary>
    private void PrefillForEdit(MonitorStepSpec m)
    {
        // 项1a 同源回填：与插入态同形态——用编辑时实时裸值重建标记样本（在捕获组位置插标记对）。
        // 重建成功=用户看到的就是插入态那种"样本+标记"；确认后重新编译为锚点规则（语义等价的泛化形态）。
        // 重建失败（空样本/无匹配/无捕获组）回退 re: 文本（与只读查看同款）。
        if (m.Extractors.Count > 0)
        {
            _rules.Clear();
            for (var i = 0; i < m.Extractors.Count; i++)
            {
                var rx = m.Extractors[i];
                var marked = RemarkFromRegex(TxtSampleValue.Text, rx);
                _rules.Add(new ExtractRuleItem(_marker, marked ?? $"re:{rx}")
                {
                    LiveValue = TxtSampleValue.Text,
                    // 多变量回填：显式名原样回显；旧任务无名 → 第1条回落基名（=varName，行为零变化），2..N 空=派生
                    VarName = i < m.VarNames.Count && !string.IsNullOrWhiteSpace(m.VarNames[i])
                        ? m.VarNames[i]!
                        : i == 0 ? _initialVarName : "",
                });
            }
        }
        ChkAutoSaveData.IsChecked = m.AutoSaveData; // 项3：勾选态随编辑回显
        ChkAutoReport.IsChecked = m.AutoReport;
    }

    /// <summary>re: 正则 → 标记样本（项1a）：在实时裸值的捕获组位置插标记对，使编辑态与插入态同源显示。
    /// 无捕获组时圈整个匹配。返回 null = 无法重建（空样本/编译失败/无匹配/空匹配）→ 调用方回退 re: 文本。</summary>
    private string? RemarkFromRegex(string liveValue, string rx)
    {
        if (string.IsNullOrEmpty(liveValue) || string.IsNullOrWhiteSpace(rx)) return null;
        try
        {
            var m = System.Text.RegularExpressions.Regex.Match(liveValue, rx);
            if (!m.Success) return null;
            var g = m.Groups.Count > 1 && m.Groups[1].Success ? m.Groups[1] : m.Groups[0];
            if (g.Length == 0) return null;
            return liveValue[..g.Index] + _marker + g.Value + _marker + liveValue[(g.Index + g.Length)..];
        }
        catch { return null; }
    }

    /// <summary>
    /// 切换监控目标：所有规则行示例跟随新目标的当前值。
    /// re: 正则行与值无关 → 保留；带标记行 → 用旧锚点在新值上重新定位标记（迁移失败则重置为纯新值）。
    /// </summary>
    private void CmbMonitorProperty_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (CmbMonitorProperty.SelectedItem is not TargetOption opt || opt.Value is null) return;
        string newSample = opt.Value;
        TxtSampleValue.Text = newSample;
        foreach (var r in _rules)
        {
            r.LiveValue = newSample; // re: 行预览样本跟随实时值（项1 预览修复）
            if (r.Sample.TrimStart().StartsWith("re:", StringComparison.OrdinalIgnoreCase))
                continue; // 正则规则与具体值无关，保留
            r.Sample = RemarkSample(newSample, r.Sample) ?? newSample;
        }
    }

    /// <summary>
    /// 标记迁移：用旧示例（带标记）编译出的锚点正则在新值上定位捕获组位置，
    /// 在新值对应位置重插标记对。迁移成功返回新示例（带标记）；锚点匹配失败返回 null（调用方重置为纯新值）。
    /// </summary>
    private string? RemarkSample(string newSample, string oldMarkedSample)
    {
        var pattern = UiTreeMonitor.Core.Filters.ValueExtractor.CompileFromMarkedSample(oldMarkedSample, _marker);
        if (pattern is null) return null;
        var m = System.Text.RegularExpressions.Regex.Match(newSample, pattern);
        if (!m.Success || m.Groups.Count < 2 || !m.Groups[1].Success) return null;

        var g = m.Groups[1];
        return newSample[..g.Index] + _marker + g.Value + _marker + newSample[(g.Index + g.Length)..];
    }

    private void SetSaveModeEnabled(bool byPoints)
    {
        TxtSavePoints.IsEnabled = byPoints;
        TxtSaveSeconds.IsEnabled = !byPoints;
        CmbSaveTimeUnit.IsEnabled = !byPoints;
    }

    private void BtnAddRule_Click(object sender, RoutedEventArgs e)
    {
        // 多变量：新行建议名 = 首变量名+序号（width2/width3…），可自由改；清空=回落 {首名.序} 派生
        var baseName = _rules.Count > 0 ? _rules[0].VarName.Trim() : "";
        if (baseName.Length == 0 || !UiTreeMonitor.Core.Tasks.TaskExpression.IsValidVarName(baseName))
            baseName = "value";
        _rules.Add(new ExtractRuleItem(_marker, TxtSampleValue.Text) { VarName = $"{baseName}{_rules.Count + 1}" });
    }

    private void BtnRemoveRule_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is ExtractRuleItem item)
            _rules.Remove(item);
    }

    /// <summary>
    /// 在规则行文本框中插入截取标记：选中文本 → 两端包裹标记；未选中 → 光标处插入一个标记
    /// （用户在要提取部分的前后各插一次，程序解析两处标记位置生成锚点规则）。
    /// </summary>
    private void BtnInsertMarker_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        // 向上找到本规则行的 ContentPresenter（ItemsControl 项容器），再向下找其中唯一的示例 TextBox
        // （多行布局后按钮与文本框不在同一 Panel，不能再用 Parent.Children 定位）
        DependencyObject? cur = fe;
        while (cur is not null and not ContentPresenter)
            cur = VisualTreeHelper.GetParent(cur);
        var box = FindDescendantTextBox(cur);
        if (box is null) return;

        if (box.SelectionLength > 0)
        {
            int start = box.SelectionStart;
            string sel = box.SelectedText;
            box.Text = box.Text.Remove(start, box.SelectionLength)
                .Insert(start, _marker + sel + _marker);
            box.Select(start + _marker.Length, sel.Length);
        }
        else
        {
            int caret = box.CaretIndex;
            box.Text = box.Text.Insert(caret, _marker);
            box.CaretIndex = caret + _marker.Length;
        }
        box.Focus();
    }

    /// <summary>在可视化子树中深度查找第一个 TextBox（规则行内唯一示例框）。</summary>
    private static TextBox? FindDescendantTextBox(DependencyObject? root)
    {
        if (root is null) return null;
        int n = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < n; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox tb) return tb;
            var deeper = FindDescendantTextBox(child);
            if (deeper is not null) return deeper;
        }
        return null;
    }

    /// <summary>取"数字 + 单位下拉"组合的换算系数（ComboBoxItem.Tag）。</summary>
    private static double UnitFactor(ComboBox combo)
        => (combo.SelectedItem as ComboBoxItem)?.Tag is string s && double.TryParse(s, out var f) ? f : 1;

    private void BtnOK_Click(object sender, RoutedEventArgs e)
    {
        // 任务名称（空则回退默认；步骤模式=监控窗口只读展示，不走进程-属性回退——项1 同源重构）
        TaskName = _stepMode
            ? TxtTaskName.Text.Trim()
            : string.IsNullOrWhiteSpace(TxtTaskName.Text)
                ? $"{ProcessName}-{MonitorProperty.Replace('.', '-')}"
                : TxtTaskName.Text.Trim();

        // ★ 重名检查：弹窗内提示并留在本弹窗（保留已编辑内容），用户改完再点确定
        if (_nameExists?.Invoke(TaskName) == true)
        {
            MessageBox.Show(this, $"任务名称 \"{TaskName}\" 已存在。\n请修改任务名称后重新点击\"确定添加\"。",
                "任务名称重复", MessageBoxButton.OK, MessageBoxImage.Warning);
            TxtTaskName.Focus();
            TxtTaskName.SelectAll();
            return;
        }

        // 采集间隔：数字 × 单位（最小 100ms）
        if (!double.TryParse(TxtIntervalValue.Text.Trim(), out var iv)) iv = 500;
        IntervalMs = (int)Math.Max(100, iv * UnitFactor(CmbIntervalUnit));

        // 监控时长：数字 × 单位（0=无限）
        if (!double.TryParse(TxtDurationValue.Text.Trim(), out var dv)) dv = 0;
        DurationSec = (int)Math.Max(0, dv * UnitFactor(CmbDurationUnit));

        // 步骤模式（单拍语义）：没有时长概念；变量校验改到规则配对后统一做（下方）
        if (_stepMode)
        {
            // 项3：自动保存/报告勾选（报告依赖保存；只勾报告=不生效）
            AutoSaveData = ChkAutoSaveData.IsChecked == true;
            AutoReport = AutoSaveData && ChkAutoReport.IsChecked == true;
        }

        // 值提取规则：编译为锚点正则，与各规则变量名配对收集（无效行剔除保持顺序；
        // 完全重复的（规则,变量）对去重——同规则不同变量各算一条，不破坏配对）
        var pairs = new List<(string Rule, string Var)>();
        foreach (var r in _rules)
        {
            var rule = r.Rule?.Trim();
            if (string.IsNullOrWhiteSpace(rule)) continue;
            pairs.Add((rule, _stepMode ? r.VarName.Trim() : ""));
        }
        var distinctPairs = pairs.Distinct().ToList();
        Extractors = distinctPairs.Select(p => p.Rule).ToList();
        VarNames = distinctPairs.Select(p => p.Var).ToList();

        // 多变量 fail-closed（回放端 Runner 同款校验，提前到弹窗内拦截）：第 1 条必填；
        // 显式名须合法且互不重复；2..N 留空=回落 {首名.序} 派生（旧任务行为零变化）
        if (_stepMode)
        {
            if (VarNames.Count == 0)
            {
                MessageBox.Show(this, "至少需要一条有效的提取规则（标记对或 re:正则）。\n请修改后重新点击\"确定插入\"。",
                    "提取规则缺失", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (var i = 0; i < VarNames.Count; i++)
            {
                var vn = VarNames[i];
                if (i == 0 && vn.Length == 0)
                {
                    MessageBox.Show(this, "第 1 条规则的存入变量不能为空（后续步骤以 {变量} 引用）。\n请填写后重新点击\"确定插入\"。",
                        "存入变量缺失", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (vn.Length == 0) continue; // 2..N 留空=派生回落，合法
                if (!UiTreeMonitor.Core.Tasks.TaskExpression.IsValidVarName(vn))
                {
                    MessageBox.Show(this, $"第 {i + 1} 条规则的存入变量名不合法：'{vn}'（须字母/下划线开头，仅字母、数字、下划线）。\n请修改后重新点击\"确定插入\"。",
                        "变量名无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                if (!seen.Add(vn))
                {
                    MessageBox.Show(this, $"第 {i + 1} 条规则的存入变量重名：'{vn}'（各规则须存不同变量）。\n请修改后重新点击\"确定插入\"。",
                        "变量名重复", MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
            }
            VarName = VarNames[0];
        }

        // 保存策略（候选二选一）：按点 或 按时间（单位换算成秒）
        if (RbSaveByPoints.IsChecked == true)
        {
            if (!int.TryParse(TxtSavePoints.Text.Trim(), out var pts)) pts = 1;
            SaveBatchPoints = Math.Max(1, pts);
            SaveIntervalSec = 0;
        }
        else
        {
            if (!int.TryParse(TxtSaveSeconds.Text.Trim(), out var secs)) secs = 5;
            SaveIntervalSec = Math.Max(1, (int)Math.Round(secs * UnitFactor(CmbSaveTimeUnit)));
            SaveBatchPoints = int.MaxValue; // 不按点数（缓冲点数永不达到）
        }

        Confirmed = true;
        DialogResult = true;
        Close();
    }

    private void BtnCancel_Click(object sender, RoutedEventArgs e)
    {
        Confirmed = false;
        DialogResult = false;
        Close();
    }
}
