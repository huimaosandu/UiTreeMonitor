// 步骤产出变量目录：给编辑器"选变量"级联下拉提供"按步骤筛选"的数据源。
// 纯函数（读树 → 目录条目），UI 与单测共用；运行期取数走 RecordingTaskRunner 的步骤寻址替换（契约单源）。
// 基础变量：每步都有 Result/Ok/StartTime/EndTime（20261228 字段英文化；运行器对旧中文名 结果/成功/开始时间/结束时间
// 继续解析=别名兼容）；步骤特有：循环=index/total（当前轮次/目标轮数——只在循环体语境可解析）+ {loopRounds}
// （结束后实际轮次，项11 既有变量）、读值/监控/计算/变量/弹窗=各自存入的 {变量名}。
// 全局内置变量（lastResult/lastOk/round 等）不再进目录——步骤的 Result/Ok 已覆盖其用途；引擎仍维护（旧任务兼容）。
// 聚合条目（StepPos=""，20261228）：{ok}/{startTime}/{endTime}——默认不选步骤时的引用目标，见 Build 头部注释。
using System;
using System.Collections.Generic;

namespace UiTreeMonitor.Core.Models;

/// <summary>变量条目的类型口径（决定编辑器给哪组运算符）。</summary>
public enum StepVarKind { Text, Number, Bool, Time }

/// <summary>一条可选变量：Insert=点选插入文本（含花括号的引用式），Kind=类型口径，StepPos/StepLabel=来源步骤（筛选/展示），VarLabel=变量英文名。</summary>
public sealed record StepVarEntry(
    string Insert, StepVarKind Kind, string StepPos, string StepLabel, string VarLabel, string Desc);

public static class StepVarCatalog
{
    /// <summary>构建目录：树展平（编号与 UI 显示/运行器同款：根级 1..n，子级 父号.j），只收 stopAt 之前的步骤。
    /// stopAt=null=全树；禁用步骤不产出变量（运行时被跳过）但占编号位（后续步骤序号与树显示一致）。</summary>
    public static List<StepVarEntry> Build(List<StepNode> steps, StepNode? stopAt)
    {
        StepRefs.EnsureRefIds(steps); // 稳定引用号（20261231 C 方案）：插入的引用 {@RefId.Field} 依赖它
        var result = new List<StepVarEntry>();
        // 聚合条目（StepPos=""，不属于任何一步——步骤下拉按 StepPos 分组不会列出；默认态=不选步骤时的变量列表，
        // 20261228 用户定口径）：{ok}=前面已执行步骤全部成功（截图以保存完成为准）/ {startTime}=第一步骤开始 /
        // {endTime}=上一步骤（最近完成步骤）结束。取数在 RecordingTaskRunner（求值时点决定"前面"范围）。
        result.Add(new("{ok}", StepVarKind.Bool, "", "全部（聚合）", "ok", "前面已执行步骤全部成功才为 True（截图步骤以保存完成为准）"));
        result.Add(new("{startTime}", StepVarKind.Time, "", "全部（聚合）", "startTime", "第一步骤的开始时刻（HH:mm:ss）"));
        result.Add(new("{endTime}", StepVarKind.Time, "", "全部（聚合）", "endTime", "上一步骤（最近完成步骤）的结束时刻（HH:mm:ss）"));
        void Walk(List<StepNode> list, string prefix)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var node = list[i];
                if (ReferenceEquals(node, stopAt)) return; // 当前步骤（含之后）整段排除：它的产出在它执行前不可用
                var pos = prefix.Length == 0 ? $"{i + 1}" : $"{prefix}{i + 1}";
                if (node.IsEnabled)
                    result.AddRange(ForStep(node, pos));
                Walk(node.Children, prefix.Length == 0 ? $"{i + 1}." : $"{prefix}{i + 1}.");
            }
        }
        Walk(steps, "");
        return result;
    }

    /// <summary>任务级变量（变量列表声明：时间/数值/布尔/字符串）→ 步骤编辑器可选变量条目（20261231 用户反馈：
    /// 变量不一定来源于步骤，时间变量/TM 等任务变量即使前面没有步骤也必须可选）。Insert 统一 {变量名}。</summary>
    public static List<StepVarEntry> TaskVarEntries(IEnumerable<TaskVariable> variables)
    {
        var result = new List<StepVarEntry>();
        foreach (var v in variables)
        {
            if (string.IsNullOrWhiteSpace(v.Name)) continue;
            var kind = v.Type switch
            {
                VarTypes.Number => StepVarKind.Number,
                VarTypes.Bool => StepVarKind.Bool,
                VarTypes.Time => StepVarKind.Time,
                _ => StepVarKind.Text,
            };
            var desc = v.Type == VarTypes.Time
                ? $"任务变量（时间，引用时取运行此刻时间，格式 {v.TimeFormat}）{(v.Note.Length > 0 ? $"：{v.Note}" : "")}"
                : $"任务变量（{VarTypes.DisplayName(v.Type)}）{(v.Note.Length > 0 ? $"：{v.Note}" : "")}" +
                  (v.DefaultValue.Length > 0 ? $"（初值 {v.DefaultValue}）" : "");
            result.Add(new StepVarEntry($"{{{v.Name}}}", kind, "", "任务变量", v.Name, desc));
        }
        return result;
    }

    /// <summary>单步骤的可选变量：基础 4 项（英文字段）+ 按类型的特有产出（VarName 空=未配置，不产变量）。</summary>
    private static IEnumerable<StepVarEntry> ForStep(StepNode node, string pos)
    {
        var label = BriefLabel(node);
        // UI 插入的引用按当前步骤序号显示（@pos，如 {@3.Ok}）；编辑弹窗保存时再回写为稳定 RefId 引用
        yield return new($"{{@{pos}.Result}}", StepVarKind.Text, pos, label, "Result", $"步骤 {pos} 的结果文本（成功摘要或失败原因）");
        yield return new($"{{@{pos}.Ok}}", StepVarKind.Bool, pos, label, "Ok", $"步骤 {pos} 是否执行成功（True/False）");
        yield return new($"{{@{pos}.StartTime}}", StepVarKind.Time, pos, label, "StartTime", $"步骤 {pos} 开始执行的时刻（HH:mm:ss）");
        yield return new($"{{@{pos}.EndTime}}", StepVarKind.Time, pos, label, "EndTime", $"步骤 {pos} 执行结束的时刻（HH:mm:ss）");

        switch (node.Kind)
        {
            case StepKinds.Loop: // index/total 只在循环语境由运行器写入（循环体子步骤引用；循环外不存在），
                                 // {loopRounds}=运行器既有变量：循环结束后实际轮次（多循环时=最近一个）
                yield return new("{index}", StepVarKind.Number, pos, label, "index", "当前轮次（循环体内引用，第 1 轮=1）");
                yield return new("{total}", StepVarKind.Number, pos, label, "total", "目标轮数（次数模式=设定次数；时长/截至模式=目标描述文本）");
                yield return new("{loopRounds}", StepVarKind.Number, pos, label, "loopRounds", "该循环结束后的实际轮次（多循环任务=最近结束的循环）");
                break;
            case StepKinds.ReadValue when node.VarName.Length > 0:
                yield return new($"{{{node.VarName}}}", StepVarKind.Text, pos, label, node.VarName, $"读值存入的变量（步骤 {pos}）");
                break;
            case StepKinds.Monitor:
                foreach (var name in MonitorVarNames(node))
                    yield return new($"{{{name}}}", StepVarKind.Text, pos, label, name, $"监控采样存入的变量（步骤 {pos}）");
                break;
            case StepKinds.Calc when node.VarName.Length > 0:
                yield return new($"{{{node.VarName}}}", StepVarKind.Number, pos, label, node.VarName, $"计算结果存入的变量（步骤 {pos}）");
                break;
            case StepKinds.SetVar when node.VarName.Length > 0:
                yield return new($"{{{node.VarName}}}", StepVarKind.Text, pos, label, node.VarName, $"变量存入的值（步骤 {pos}）");
                break;
            case StepKinds.Prompt when node.VarName.Length > 0 && node.PromptMode is PromptModes.Text or PromptModes.Number:
                yield return new($"{{{node.VarName}}}",
                    node.PromptMode == PromptModes.Number ? StepVarKind.Number : StepVarKind.Text,
                    pos, label, node.VarName, $"用户输入存入的变量（步骤 {pos}）");
                break;
        }
    }

    /// <summary>监控步产出变量名（显式模式逐条非空名；旧任务/单值回落基础名——与 Runner 落值口径一致）。</summary>
    private static IEnumerable<string> MonitorVarNames(StepNode node)
    {
        if (node.Monitor is null) yield break;
        if (node.Monitor.VarNames.Count > 0)
        {
            foreach (var n in node.Monitor.VarNames)
                if (!string.IsNullOrWhiteSpace(n))
                    yield return n;
            yield break;
        }
        if (node.VarName.Length > 0)
            yield return node.VarName;
    }

    /// <summary>步骤短标签（下拉展示用）：种类词 + 元素名/主要参数，压成一行。</summary>
    private static string BriefLabel(StepNode node) => node.Kind switch
    {
        StepKinds.Loop => $"循环×{node.LoopCount}",
        StepKinds.Delay => $"延时 {StepNode.FormatDuration(node.DelayMs)}",
        StepKinds.Timer => "定时",
        StepKinds.Trigger => "触发器",
        StepKinds.Monitor => node.Monitor is null ? "监控采样" : $"监控采样 {Brief(node.Monitor.ElementName)}",
        StepKinds.Screenshot => "截图",
        StepKinds.Notification => "通知",
        StepKinds.Prompt => "弹窗",
        StepKinds.ReadValue => node.ReadValueTarget is null ? "读值" : $"读值 {Brief(node.ReadValueTarget.ElementName)}",
        StepKinds.Calc => "计算",
        StepKinds.Condition => "条件",
        StepKinds.ConditionBranch => "条件分支",
        StepKinds.Parallel => "并行组",
        StepKinds.SetVar => "变量",
        _ => node.Kind,
    };

    private static string Brief(string? text, int max = 20)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var s = text.Length <= max ? text : text[..(max - 1)] + "…";
        return s;
    }
}
