// 稳定步骤引用（20261231 用户拍板 C 方案）：位置序号会随插入/删除/移动漂移，
// 因此步骤间引用改用稳定整型 Id：{@id.Field}（例 {@3.Ok}），随任务一起持久化在 StepNode.RefId；
// UI 变量下拉/表达式框统一显示/插入 {@id.Field}；旧任务里的历史位置型引用 {N.Field} 在载入编辑时
// 一次性迁移为 {@id.Field}（运行器仍兼容旧 {N.Field}，保证未迁移任务可直接跑）。
using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Tasks;

namespace UiTreeMonitor.Core.Models;

public static class StepRefs
{
    /// <summary>确保树内所有节点都有唯一正整型 RefId：已存在的保留（稳定），缺失/重复的按 DFS 顺序补新号（max+1）。
    /// 幂等；根列表与各层子级都会遍历。</summary>
    public static void EnsureRefIds(List<StepNode> steps)
    {
        var nodes = new List<StepNode>();
        void Collect(List<StepNode> list)
        {
            foreach (var n in list) { nodes.Add(n); Collect(n.Children); }
        }
        Collect(steps);

        var used = new HashSet<int>();
        var pending = new List<StepNode>();
        var max = 0;
        foreach (var n in nodes)
        {
            if (n.RefId > 0 && used.Add(n.RefId))
            {
                if (n.RefId > max) max = n.RefId;
            }
            else
            {
                n.RefId = 0;
                pending.Add(n);
            }
        }
        foreach (var n in pending)
        {
            n.RefId = ++max;
            used.Add(n.RefId);
        }
    }

    /// <summary>建立 树形序号（1 / 1.1 / 1.1.1）→ 节点RefId 映射（迁移旧 {N.Field} 引用用）。</summary>
    private static Dictionary<string, int> BuildPathToRefId(List<StepNode> steps)
    {
        var map = new Dictionary<string, int>(StringComparer.Ordinal);
        void Walk(List<StepNode> list, string prefix)
        {
            for (var i = 0; i < list.Count; i++)
            {
                var path = prefix.Length == 0 ? $"{i + 1}" : $"{prefix}{i + 1}";
                map[path] = list[i].RefId;
                Walk(list[i].Children, path + ".");
            }
        }
        Walk(steps, "");
        return map;
    }

    /// <summary>把整棵步骤树配置文本里的历史位置型引用 {N.Field} 就地迁移为稳定引用 {@RefId.Field}。
    /// 已带 @ 的引用不重复处理；序号在原树中不存在的引用保持原样（运行期仍 fail-closed 报错）。
    /// 返回改写的引用数量。</summary>
    public static int MigrateNumericRefsToStable(List<StepNode> steps)
    {
        EnsureRefIds(steps);
        var pathToRefId = BuildPathToRefId(steps);
        return RewriteAll(steps, raw => TaskExpression.StepResultPattern.Replace(raw, m =>
        {
            var idText = m.Groups[1].Value;
            if (idText.StartsWith("@", StringComparison.Ordinal)) return m.Value;
            var field = m.Groups[2].Value;
            if (!pathToRefId.TryGetValue(idText, out var refId)) return m.Value;
            return $"{{@{refId}.{field}}}";
        }));
    }

    /// <summary>对单个配置文本做位置引用→稳定引用迁移（编辑弹窗保存时用；返回改写后文本）。</summary>
    public static string MigrateText(string? text, List<StepNode> rootSteps)
    {
        if (string.IsNullOrEmpty(text) || !text.Contains('{')) return text ?? "";
        EnsureRefIds(rootSteps);
        var pathToRefId = BuildPathToRefId(rootSteps);
        return TaskExpression.StepResultPattern.Replace(text, m =>
        {
            var idText = m.Groups[1].Value;
            if (idText.StartsWith("@", StringComparison.Ordinal)) return m.Value;
            var field = m.Groups[2].Value;
            return pathToRefId.TryGetValue(idText, out var refId) ? $"{{@{refId}.{field}}}" : m.Value;
        });
    }

    /// <summary>改写全树所有可含步骤引用的配置字段（与 Runner 实际替换范围一致）。</summary>
    private static int RewriteAll(List<StepNode> steps, Func<string, string> rewrite)
    {
        var changed = 0;
        void Walk(List<StepNode> list)
        {
            foreach (var n in list)
            {
                changed += RewriteNode(n, rewrite);
                Walk(n.Children);
            }
        }
        Walk(steps);
        return changed;
    }

    private static int RewriteNode(StepNode n, Func<string, string> R)
    {
        var changed = 0;
        string T(string s)
        {
            var r = R(s ?? "");
            if (!string.Equals(r, s, StringComparison.Ordinal)) changed++;
            return r;
        }
        n.ScreenshotDir = T(n.ScreenshotDir);
        n.ScreenshotFile = T(n.ScreenshotFile);
        n.NotifyTitle = T(n.NotifyTitle);
        n.NotifyText = T(n.NotifyText);
        n.PromptTitle = T(n.PromptTitle);
        n.PromptText = T(n.PromptText);
        n.PromptDefault = T(n.PromptDefault);
        n.VarValue = T(n.VarValue);
        n.CalcExpression = T(n.CalcExpression);
        n.ConditionLeft = T(n.ConditionLeft);
        n.ConditionRight = T(n.ConditionRight);
        n.ConditionExpr = T(n.ConditionExpr);
        if (n.GeneralTrigger is not null)
        {
            n.GeneralTrigger.Expression = T(n.GeneralTrigger.Expression);
            foreach (var c in n.GeneralTrigger.Conditions)
            {
                c.Expression = T(c.Expression);
                c.Threshold = T(c.Threshold);
            }
        }
        if (n.Action?.Parameters is { } ps)
        {
            object?[]? copy = null;
            for (var i = 0; i < ps.Length; i++)
            {
                if (ps[i] is not string s) continue;
                var r = R(s);
                if (r == s) continue;
                copy ??= (object?[])ps.Clone();
                copy[i] = r;
                changed++;
            }
            if (copy is not null) n.Action = n.Action with { Parameters = copy };
        }
        return changed;
    }
}
