// 查看结果弹窗（项2）：右键步骤"查看结果"——结果文本 + 变量变化（传入=引用到的旧值 /
// 传出=被本步改写的新值）+ 数据产物（截图/监控 csv·html，一键打开所在文件夹）。
// 代码式窗口（与 VariablesDialog 同风格，无 XAML）。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using UiTreeMonitor.Core.Models;

namespace UiTreeMonitor.App;

public sealed class ViewResultDialog : Window
{
    private readonly StepNode _node;
    private readonly string _resultText;

    public ViewResultDialog(StepNode node, string indexText, string displayText)
    {
        _node = node;
        Title = "查看结果";
        Width = 640;
        MinWidth = 480;
        MaxHeight = SystemParameters.WorkArea.Height - 80;
        SizeToContent = SizeToContent.Height;

        var root = new StackPanel { Margin = new Thickness(16) };
        var idx = (indexText ?? "").Trim();
        var head = idx.Length > 0 ? $"{idx} {displayText}" : displayText;
        root.Children.Add(new TextBlock
        {
            Text = head,
            FontWeight = FontWeights.Bold,
            FontSize = 14,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 10),
        });

        // 结果文本：动作步=Action.Result（含成功/失败与执行附注），其余步=RunResult（Runner 统一记账）
        if (node.Kind == StepKinds.Action && node.Action is { } a)
            _resultText = $"状态: {(a.Success ? "成功" : "失败")}\n结果: {(string.IsNullOrWhiteSpace(a.Result) ? "(无返回值)" : a.Result)}";
        else
            _resultText = string.IsNullOrWhiteSpace(node.RunResult) ? "（本步自上次打开以来还没有运行记录）" : node.RunResult;
        root.Children.Add(MakeSection("执行结果", new TextBlock
        {
            Text = _resultText,
            TextWrapping = TextWrapping.Wrap,
            FontFamily = new FontFamily("Consolas"),
        }));

        // 变量变化（Runner 每步执行前后 VarsSnapshot diff，LastVarChanges）
        var changes = node.LastVarChanges;
        if (changes is { Count: > 0 })
        {
            var grid = new GridView();
            grid.Columns.Add(MakeCol("变量", 160, nameof(VarRow.Name)));
            grid.Columns.Add(MakeCol("类型", 70, nameof(VarRow.Kind)));
            grid.Columns.Add(MakeCol("执行前", 160, nameof(VarRow.Before)));
            grid.Columns.Add(MakeCol("执行后", 160, nameof(VarRow.After)));
            var list = new ListView
            {
                ItemsSource = changes.Select(c => new VarRow(c)).ToList(),
                View = grid,
                Height = Math.Min(190, Math.Max(60, changes.Count * 26 + 8)),
            };
            var note = node.Kind == StepKinds.Parallel
                ? "（并行组：多分支并发写入按最后写入者胜合并，仅供参考）"
                : "";
            root.Children.Add(MakeSection($"变量变化（{changes.Count} 项）{note}", list));
        }

        // 数据产物（截图 png / 监控 csv·html；Runner 执行时记入 LastArtifacts）
        // 项1：长任务产物可达几十条，全列出把弹窗撑得很长——只显示前 5 条，其余省略
        //（文件都在同一目录，"打开文件夹"一键全见）
        if (node.LastArtifacts.Count > 0)
        {
            var all = node.LastArtifacts.Distinct().ToList();
            const int showMax = 5;
            var shown = all.Take(showMax).ToList();
            var panel = new StackPanel { Margin = new Thickness(0, 4, 0, 0) };
            foreach (var file in shown)
            {
                var row = new DockPanel { Margin = new Thickness(0, 2, 0, 2), LastChildFill = true };
                var btn = new Button
                {
                    Content = "📁 打开所在文件夹",
                    Padding = new Thickness(8, 2, 8, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                var file1 = file; // 闭包捕获本地副本
                btn.Click += (_, _) => OpenContainingFolder(file1);
                ToolTipService.SetToolTip(btn, file);
                DockPanel.SetDock(btn, Dock.Right);
                var tb = new TextBlock { Text = file, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 8, 0) };
                ToolTipService.SetToolTip(tb, file);
                row.Children.Add(btn);
                row.Children.Add(tb);
                panel.Children.Add(row);
            }
            if (all.Count > shown.Count)
            {
                var dir = System.IO.Path.GetDirectoryName(shown[0]);
                var more = new DockPanel { Margin = new Thickness(0, 2, 0, 2), LastChildFill = true };
                var openAll = new Button
                {
                    Content = "📁 打开文件夹",
                    Padding = new Thickness(8, 2, 8, 2),
                    VerticalAlignment = VerticalAlignment.Center,
                };
                openAll.Click += (_, _) => OpenContainingFolder(shown[0]);
                DockPanel.SetDock(openAll, Dock.Right);
                more.Children.Add(openAll);
                more.Children.Add(new TextBlock
                {
                    Text = $"…其余 {all.Count - shown.Count} 条省略（产物都在同一目录）",
                    Foreground = Brushes.Gray,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 8, 0),
                });
                panel.Children.Add(more);
            }
            root.Children.Add(MakeSection($"数据产物（{all.Count} 个）", panel));
        }

        // 按钮：复制结果文本（原"复制结果"入口的延续） / 关闭
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 12, 0, 0) };
        var copy = new Button { Content = "📋 复制结果文本", Padding = new Thickness(12, 5, 12, 5), Margin = new Thickness(0, 0, 8, 0) };
        copy.Click += (_, _) =>
        {
            try
            {
                var sb = new System.Text.StringBuilder();
                sb.AppendLine(head);
                sb.Append(_resultText).AppendLine();
                if (changes is { Count: > 0 })
                {
                    sb.AppendLine("变量变化:");
                    foreach (var c in changes)
                        sb.AppendLine($"  {{{c.Name}}}（{c.KindText}）: '{c.Before}' → '{c.After}'"); // 项7：{名} 形态
                }
                foreach (var f in _node.LastArtifacts) sb.AppendLine($"产物: {f}");
                Clipboard.SetText(sb.ToString().TrimEnd());
                copy.Content = "✓ 已复制";
            }
            catch (Exception ex) { copy.Content = $"复制失败: {ex.Message}"; }
        };
        buttons.Children.Add(copy);
        var close = new Button { Content = "关闭", Padding = new Thickness(16, 5, 16, 5), IsCancel = true };
        buttons.Children.Add(close);
        root.Children.Add(buttons);

        Content = new ScrollViewer { VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Content = root };
    }

    /// <summary>explorer /select 定位文件（文件已不存在时退回打开目录本身）。</summary>
    private static void OpenContainingFolder(string file)
    {
        try
        {
            if (System.IO.File.Exists(file))
                Process.Start("explorer.exe", $"/select,\"{file}\"");
            else if (System.IO.Path.GetDirectoryName(file) is { } dir && System.IO.Directory.Exists(dir))
                Process.Start("explorer.exe", $"\"{dir}\"");
            else
                MessageBox.Show($"文件不存在（可能在别的机器上生成或已被清理）：\n{file}", "打开失败");
        }
        catch (Exception ex)
        {
            MessageBox.Show($"打开资源管理器失败: {ex.Message}", "打开失败");
        }
    }

    private static GridViewColumn MakeCol(string header, double width, string binding)
        => new()
        {
            Header = header,
            Width = width,
            DisplayMemberBinding = new System.Windows.Data.Binding(binding),
        };

    private static UIElement MakeSection(string title, UIElement content)
    {
        var panel = new StackPanel { Margin = new Thickness(0, 0, 0, 10) };
        panel.Children.Add(new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4), Foreground = Brushes.Gray });
        panel.Children.Add(content);
        return panel;
    }

    /// <summary>变量变化行（弹窗展示用）：Before==After=引用（传入）；Before=missing=新增；否则=改写（传出）。</summary>
    private sealed record VarRow
    {
        public VarRow(VarChange c)
        {
            Name = "{" + c.Name + "}"; // 项7：变量统一 {名} 形态展示
            Before = c.IsNew ? "（新）" : c.Before;
            After = c.After;
            Kind = c.KindText;
        }

        public string Name { get; }
        public string Before { get; }
        public string After { get; }
        public string Kind { get; }
    }
}
