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
    public static void Show(Window owner, List<TaskVariable> variables)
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
        var lblMsg = new TextBlock { Foreground = System.Windows.Media.Brushes.Red, FontSize = 11, Margin = new Thickness(0, 4, 0, 0), TextWrapping = TextWrapping.Wrap };

        var list = new ListBox { Height = 180, Margin = new Thickness(0, 8, 0, 0) };
        var rows = new List<TaskVariable>(); // 与 list.Items 平行的原始对象引用（选中行反填用）

        void ReloadList(string? selectName = null)
        {
            list.Items.Clear();
            rows.Clear();
            foreach (var v in variables)
            {
                var head = v.DefaultValue.Length > 0 ? $" = {v.DefaultValue}" : "（无初值）";
                list.Items.Add($"{v.Name}{head}{(v.Note.Length > 0 ? $"   — {v.Note}" : "")}");
                rows.Add(v);
                if (selectName is not null && v.Name == selectName)
                    list.SelectedIndex = list.Items.Count - 1;
            }
        }

        void ClearInputs()
        {
            txtName.Text = txtDefault.Text = txtNote.Text = "";
            list.SelectedIndex = -1;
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
            variables.Add(new TaskVariable { Name = name, DefaultValue = txtDefault.Text, Note = txtNote.Text.Trim() });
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
            v.Name = name;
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
            txtDefault.Text = v.DefaultValue;
            txtNote.Text = v.Note;
        };

        // 编辑行：变量名 / 初值 / 说明 三列（标签列固定宽，输入框占满）
        var form = new Grid { Margin = new Thickness(0, 0, 0, 4) };
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        form.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        for (var i = 0; i < 3; i++) form.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        form.Children.Add(MakeLabel("变量名：", 0));
        form.Children.Add(MakeLabel("初值：", 1));
        form.Children.Add(MakeLabel("说明：", 2));
        Grid.SetColumn(txtName, 1); Grid.SetRow(txtName, 0);
        Grid.SetColumn(txtDefault, 1); Grid.SetRow(txtDefault, 1);
        Grid.SetColumn(txtNote, 1); Grid.SetRow(txtNote, 2);
        form.Children.Add(txtName);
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
            Text = "变量是步骤间的通用数据总线：输出侧（读值/计算/弹窗输入/截图路径存进 {last}）写进变量；" +
                   "输入侧（动作参数、通知文案、计算表达式、条件两侧、截图目录/文件名）以 {变量名} 引用。" +
                   "内置变量 last / lastOk / index / round / total 无需声明，直接可用。",
        };

        dlg.Content = new StackPanel { Margin = new Thickness(14) };
        ((StackPanel)dlg.Content).Children.Add(form);
        ((StackPanel)dlg.Content).Children.Add(buttons);
        ((StackPanel)dlg.Content).Children.Add(lblMsg);
        ((StackPanel)dlg.Content).Children.Add(list);
        ((StackPanel)dlg.Content).Children.Add(hint);

        ReloadList();
        dlg.ShowDialog();
    }

    private static TextBlock MakeLabel(string text, int row)
    {
        var l = new TextBlock { Text = text, FontWeight = FontWeights.Bold, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 6, 2) };
        Grid.SetRow(l, row);
        return l;
    }
}
