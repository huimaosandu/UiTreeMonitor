// 任务变量列表对话框：查看/新增/编辑/删除任务级变量声明（变量=步骤间的通用数据总线）
// 代码构造（与 PromptDialog 同风格，无需 XAML）；列表就地修改，调用方持有同一 List<TaskVariable>
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;

namespace UiTreeMonitor.App.Controls;

/// <summary>任务变量管理窗：上=编辑行（名称/初值/说明），中=操作按钮，下=变量表。
/// 新增校验变量名合法性（字母/下划线开头，仅字母数字下划线）与重名（fail-closed，不改名不跳过）。</summary>
public static class VariablesDialog
{
    public static void Show(Window owner, List<TaskVariable> variables, IReadOnlyList<string>? stepWrittenVars = null)
    {
        var dlg = new Window
        {
            Title = "变量列表（任务级声明；步骤输出存进来，步骤参数 {名} 引用出去）",
            Width = 560,
            // ★ 只自适应高度：WidthAndHeight 会以无限高测量底部 Wrap 提示文本→排成一行把宽度撑到 ~1300px，
            //   且声明的 Width=560 被忽略；固定宽度下提示正常换行
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
            ShowInTaskbar = false,
            Owner = owner,
        };

        var txtName = new TextBox { Padding = new Thickness(2) };
        var txtDefault = new TextBox { Padding = new Thickness(2) };
        var txtNote = new TextBox { Padding = new Thickness(2) };
        // 类型下拉（字符串/数值/布尔/时间）：赋值侧按类型 fail-closed 校验（数值变量被写文本=写入那步失败）
        var cboType = new ComboBox { Width = 120, HorizontalAlignment = HorizontalAlignment.Left, SelectedIndex = 0 };
        foreach (var t in new[] { VarTypes.Text, VarTypes.Number, VarTypes.Bool, VarTypes.Time })
            cboType.Items.Add(new ComboBoxItem
            {
                Content = VarTypes.DisplayName(t),
                ToolTip = t switch
                {
                    VarTypes.Number => "初值与运行期写入值都须为数值（如 42、-1.5）",
                    VarTypes.Bool => "初值与运行期写入值都须为 True/False（写入时自动规范化大小写）",
                    VarTypes.Time => "时间：引用该变量的步骤自动取运行时刻当前时间；新增/保存修改时弹窗确认时间戳格式（默认 YYYY-MM-DD hh:mm:ss.SSS）",
                    _ => "任意文本（默认）",
                },
            });
        string SelectedType() => cboType.SelectedIndex switch
        {
            1 => VarTypes.Number, 2 => VarTypes.Bool, 3 => VarTypes.Time, _ => VarTypes.Text,
        };
        void SelectType(string type) => cboType.SelectedIndex = type switch
        {
            VarTypes.Number => 1, VarTypes.Bool => 2, VarTypes.Time => 3, _ => 0,
        };
        var lblMsg = new TextBlock { Foreground = System.Windows.Media.Brushes.Red, FontSize = 11, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };

        // 初值框：时间类型的值不是静态初值而是时间戳格式——禁用文本框（弹窗修改），切换类型时同步状态
        void SyncDefaultBox()
        {
            var isTime = SelectedType() == VarTypes.Time;
            txtDefault.IsEnabled = !isTime;
            txtDefault.ToolTip = isTime ? "时间类型：点「新增」或「保存修改」弹窗修改时间戳格式" : null;
            if (isTime && string.IsNullOrWhiteSpace(txtDefault.Text))
                txtDefault.Text = VarTypes.DefaultTimeFormat;
        }
        cboType.SelectionChanged += (_, _) =>
        {
            if (SelectedType() == VarTypes.Time)
                txtDefault.Text = VarTypes.DefaultTimeFormat; // 选时间类型即显示默认完整格式（新增/保存时弹窗可改）
            SyncDefaultBox();
        };

        var list = new ListBox { Height = 180, Margin = new Thickness(0, 8, 0, 0) };
        var rows = new List<TaskVariable>(); // 与 list.Items 平行的原始对象引用（选中行反填用）

        void ReloadList(string? selectName = null)
        {
            list.Items.Clear();
            rows.Clear();
            foreach (var v in variables)
            {
                var head = v.Type == VarTypes.Time
                    ? $" 格式={v.TimeFormat}"
                    : v.DefaultValue.Length > 0 ? $" = {v.DefaultValue}" : "（无初值）";
                list.Items.Add($"{v.Name}（{VarTypes.DisplayName(v.Type)}）{head}{(v.Note.Length > 0 ? $"   — {v.Note}" : "")}");
                rows.Add(v);
                if (selectName is not null && v.Name == selectName)
                    list.SelectedIndex = list.Items.Count - 1;
            }
        }

        void ClearInputs()
        {
            cboType.SelectedIndex = 0;
            txtName.Text = txtDefault.Text = txtNote.Text = "";
            list.SelectedIndex = -1;
            SyncDefaultBox();
        }

        // 新增（校验后写入列表；列表就地修改，调用方持有同一引用 → 任务 JSON 自动带上）
        var btnAdd = new Button { Content = "新增", Width = 70, Padding = new Thickness(0, 4, 0, 4) };
        btnAdd.Click += (_, _) =>
        {
            lblMsg.Foreground = System.Windows.Media.Brushes.Red;
            lblMsg.Text = "";
            var name = txtName.Text.Trim();
            if (!TaskExpression.IsValidVarName(name))
            { lblMsg.Text = "变量名不合法：须字母/下划线开头，仅字母数字下划线"; return; }
            if (variables.Any(v => v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            { lblMsg.Text = $"变量重名：'{name}'（任务内须唯一）"; return; }
            var addType = SelectedType();
            if (addType == VarTypes.Time)
            {
                var initial = string.IsNullOrWhiteSpace(txtDefault.Text) ? VarTypes.DefaultTimeFormat : txtDefault.Text.Trim();
                if (!PromptTimeFormat(dlg, initial, out var fmt)) return;
                variables.Add(new TaskVariable
                {
                    Name = name, Type = VarTypes.Time, TimeFormat = fmt, DefaultValue = "", Note = txtNote.Text.Trim(),
                });
                ReloadList(selectName: name);
                ClearInputs();
                lblMsg.Foreground = System.Windows.Media.Brushes.Green;
                lblMsg.Text = $"已新增时间变量 {{{name}}}（引用时取运行此刻时间，格式 {fmt}）";
                return;
            }
            var addErr = VarTypes.Validate(addType, txtDefault.Text);
            if (addErr is not null)
            { lblMsg.Text = $"初值不符合{VarTypes.DisplayName(addType)}类型（{addErr}）"; return; }
            variables.Add(new TaskVariable { Name = name, DefaultValue = txtDefault.Text, Note = txtNote.Text.Trim(), Type = addType });
            ReloadList(selectName: name);
            ClearInputs();
            lblMsg.Foreground = System.Windows.Media.Brushes.Green;
            lblMsg.Text = $"已新增变量 {{{name}}}（任务启动时注入初值；步骤里以 {{{name}}} 引用）";
        };

        // 保存修改（选中行写回；改名的重名校验排除自身）
        var btnSave = new Button { Content = "保存修改", Width = 70, Padding = new Thickness(0, 4, 0, 4), Margin = new Thickness(8, 0, 0, 0) };
        btnSave.Click += (_, _) =>
        {
            lblMsg.Foreground = System.Windows.Media.Brushes.Red;
            lblMsg.Text = "";
            if (list.SelectedIndex < 0) { lblMsg.Text = "先在下方列表选中要修改的变量"; return; }
            var name = txtName.Text.Trim();
            if (!TaskExpression.IsValidVarName(name))
            { lblMsg.Text = "变量名不合法：须字母/下划线开头，仅字母数字下划线"; return; }
            if (variables.Any(v => !ReferenceEquals(v, rows[list.SelectedIndex]) && v.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
            { lblMsg.Text = $"变量重名：'{name}'（任务内须唯一）"; return; }
            var v = rows[list.SelectedIndex];
            var saveType = SelectedType();
            if (saveType == VarTypes.Time)
            {
                var initial = v.Type == VarTypes.Time && !string.IsNullOrWhiteSpace(v.TimeFormat)
                    ? v.TimeFormat
                    : (string.IsNullOrWhiteSpace(txtDefault.Text) ? VarTypes.DefaultTimeFormat : txtDefault.Text.Trim());
                if (!PromptTimeFormat(dlg, initial, out var fmt)) return;
                if (variables.Any(x => !ReferenceEquals(x, v) && x.Name.Equals(name, StringComparison.OrdinalIgnoreCase)))
                { lblMsg.Text = $"变量重名：'{name}'（任务内须唯一）"; return; }
                v.Name = name;
                v.Type = VarTypes.Time;
                v.TimeFormat = fmt;
                v.DefaultValue = "";
                v.Note = txtNote.Text.Trim();
                ReloadList(selectName: name);
                lblMsg.Foreground = System.Windows.Media.Brushes.Green;
                lblMsg.Text = $"已更新时间变量 {{{name}}}（格式 {fmt}）";
                return;
            }
            var saveErr = VarTypes.Validate(saveType, txtDefault.Text);
            if (saveErr is not null)
            { lblMsg.Text = $"初值不符合{VarTypes.DisplayName(saveType)}类型（{saveErr}）"; return; }
            v.Name = name;
            v.Type = saveType;
            v.DefaultValue = txtDefault.Text;
            v.Note = txtNote.Text.Trim();
            ReloadList(selectName: name);
            lblMsg.Foreground = System.Windows.Media.Brushes.Green;
            lblMsg.Text = $"已更新变量 {{{name}}}";
        };

        // 删除选中
        var btnDelete = new Button { Content = "删除选中", Width = 70, Padding = new Thickness(0, 4, 0, 4), Margin = new Thickness(8, 0, 0, 0) };
        btnDelete.Click += (_, _) =>
        {
            lblMsg.Foreground = System.Windows.Media.Brushes.Red;
            lblMsg.Text = "";
            if (list.SelectedIndex < 0) { lblMsg.Text = "先在下方列表选中要删除的变量"; return; }
            var v = rows[list.SelectedIndex];
            variables.Remove(v);
            ClearInputs();
            ReloadList();
            lblMsg.Text = $"已删除变量 {{{v.Name}}}（引用它的步骤运行时会因变量未定义而失败）";
        };

        var btnClose = new Button { Content = "关闭", Width = 70, Padding = new Thickness(0, 4, 0, 4), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };

        list.SelectionChanged += (_, _) =>
        {
            if (list.SelectedIndex < 0) return;
            var v = rows[list.SelectedIndex];
            txtName.Text = v.Name;
            SelectType(v.Type);
            txtDefault.Text = v.Type == VarTypes.Time ? v.TimeFormat : v.DefaultValue;
            txtNote.Text = v.Note;
            SyncDefaultBox();
        };

        // 编辑行：变量名 / 类型 / 初值 / 说明（标签列固定宽，输入框占满）
        var form = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 4; i++) form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        form.Children.Add(MakeLabel("变量名：", 0));
        form.Children.Add(MakeLabel("类型：", 1));
        form.Children.Add(MakeLabel("初值：", 2));
        form.Children.Add(MakeLabel("说明：", 3));
        Grid.SetColumn(txtName, 1); Grid.SetRow(txtName, 0);
        Grid.SetColumn(cboType, 1); Grid.SetRow(cboType, 1);
        Grid.SetColumn(txtDefault, 1); Grid.SetRow(txtDefault, 2);
        Grid.SetColumn(txtNote, 1); Grid.SetRow(txtNote, 3);
        form.Children.Add(txtName);
        form.Children.Add(cboType);
        form.Children.Add(txtDefault);
        form.Children.Add(txtNote);

        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 8, 0, 0) };
        foreach (var b in new[] { btnAdd, btnSave, btnDelete, btnClose }) buttons.Children.Add(b);

        var hint = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.Gray,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 8, 0, 0),
            Text = "变量是步骤间的通用数据总线：输出侧（读值/计算/弹窗输入/截图路径存进 {lastResult}）写进变量；" +
                   "输入侧（动作参数、通知文案、计算表达式、条件两侧、截图目录/文件名）以 {变量名} 引用。" +
                   "声明了类型的变量按类型校验：数值变量被步骤写入文本、布尔变量被写入非 True/False 时，写入那一步立即失败" +
                   "（错误会显示在该步骤灰字与日志里），避免静默存错值一路传到后面才炸。" +
                   "时间类型变量引用时自动取运行时刻当前时间，按声明的时间戳格式输出（默认 YYYY-MM-DD hh:mm:ss.SSS）；" +
                   "步骤结果不靠全局内置变量：在编辑弹窗的变量选择里先选步骤再选变量（{@id.Result}/{@id.Ok}/{@id.StartTime}/{@id.EndTime}，@id=稳定步骤编号，步骤换序引用仍跟随）；" +
                   "index/total 只在循环步骤里由运行器写入（当前轮次/目标轮数）。",
        };

        dlg.Content = new StackPanel { Margin = new Thickness(14) };
        ((StackPanel)dlg.Content).Children.Add(form);
        ((StackPanel)dlg.Content).Children.Add(buttons);
        ((StackPanel)dlg.Content).Children.Add(lblMsg);
        ((StackPanel)dlg.Content).Children.Add(list);

        // 项2：步骤写入只读分组——子步骤（监控/读值/计算/设置变量/输入弹窗）存入的变量
        // 无论是否手动声明都能在这里找到（编辑对应步骤改名；运行期以 {名} 引用，子值 {名.2}..{名.N}）
        if (stepWrittenVars is { Count: > 0 })
        {
            ((StackPanel)dlg.Content).Children.Add(new TextBlock
            {
                Text = "步骤写入（编辑对应步骤改名；子值以 {名.2}..{名.N} 引用）：",
                FontWeight = FontWeights.Bold,
                Margin = new Thickness(0, 10, 0, 4),
            });
            var stepList = new ListBox { Height = Math.Min(96, 24 * stepWrittenVars.Count + 10), FontSize = 12, IsEnabled = false };
            foreach (var n in stepWrittenVars)
                stepList.Items.Add("{" + n + "}");
            ((StackPanel)dlg.Content).Children.Add(stepList);
        }

        ((StackPanel)dlg.Content).Children.Add(hint);

        ReloadList();
        dlg.ShowDialog();
    }

    /// <summary>时间变量时间戳格式弹窗（选择时间类型点新增/保存修改触发）：默认完整格式 YYYY-MM-DD hh:mm:ss.SSS，
    /// 可修改并实时预览此刻格式化结果；确定返回 true（format 非空已校验）。</summary>
    private static bool PromptTimeFormat(Window owner, string initial, out string format)
    {
        format = initial;
        var txt = new TextBox
        {
            Text = initial,
            Padding = new Thickness(4),
            FontFamily = new System.Windows.Media.FontFamily("Consolas"),
        };
        var preview = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.Gray,
            FontSize = 11,
            Margin = new Thickness(0, 6, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        var err = new TextBlock
        {
            Foreground = System.Windows.Media.Brushes.Red,
            FontSize = 11,
            Margin = new Thickness(0, 4, 0, 0),
            TextWrapping = TextWrapping.Wrap,
        };
        void UpdatePreview()
        {
            preview.Text = "当前时间预览：" + VarTypes.FormatTime(DateTime.Now, txt.Text);
        }
        txt.TextChanged += (_, _) => { err.Text = ""; UpdatePreview(); };
        UpdatePreview();

        var win = new Window
        {
            Title = "时间变量：确认时间戳格式",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            WindowStyle = WindowStyle.ToolWindow,
            ShowInTaskbar = false,
            Owner = owner,
        };
        var hint = new TextBlock
        {
            Text = "默认完整格式：YYYY-MM-DD hh:mm:ss.SSS（年-月-日 时:分:秒.毫秒）；" +
                   "支持 YYYY/YY 年、MM/M 月、DD/D/d 日、hh/HH 时(24小时制)、mm/m 分、ss/s 秒、SSS/fff 毫秒，其余字符按字面量保留",
            TextWrapping = TextWrapping.Wrap,
            FontSize = 11,
            Foreground = System.Windows.Media.Brushes.Gray,
            Margin = new Thickness(0, 8, 0, 0),
        };
        var chosen = initial;
        var ok = new Button { Content = "确定", Width = 70, Padding = new Thickness(0, 5, 0, 5), IsDefault = true };
        ok.Click += (_, _) =>
        {
            var fmtErr = VarTypes.ValidateTimeFormat(txt.Text);
            if (fmtErr is not null) { err.Text = fmtErr; return; }
            chosen = txt.Text.Trim();
            win.DialogResult = true;
            win.Close();
        };
        var cancel = new Button { Content = "取消", Width = 70, Padding = new Thickness(0, 5, 0, 5), Margin = new Thickness(8, 0, 0, 0), IsCancel = true };
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        btns.Children.Add(ok);
        btns.Children.Add(cancel);

        var root = new StackPanel { Margin = new Thickness(14) };
        root.Children.Add(new TextBlock { Text = "时间戳格式：", FontWeight = FontWeights.Bold, Margin = new Thickness(0, 0, 0, 4) });
        root.Children.Add(txt);
        root.Children.Add(hint);
        root.Children.Add(preview);
        root.Children.Add(err);
        root.Children.Add(btns);
        win.Content = root;
        if (win.ShowDialog() != true) return false;
        format = chosen;
        return true;
    }

    private static TextBlock MakeLabel(string text, int row)
    {
        var l = new TextBlock { Text = text, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 2) };
        Grid.SetRow(l, row);
        return l;
    }
}
