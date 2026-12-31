// 条件结构容器化（20261231 用户指令）：条件判断不再拆成多个平级大步骤——
// 一个条件结构 = 一个 Condition 容器步骤（如步骤 3），其子级为分支行（ConditionBranch：3.1 if / 3.2 elif / 3.3 else），
// 每个分支行的子级才是该分支的动作步骤（3.1.1 / 3.2.1 / 3.3.1 …）。
// 旧任务（同层连续平铺的 Condition 链）由 Normalize 原地归并为嵌套结构（幂等）；
// 运行器同时保留旧平铺链兼容路径（不迁移也能跑）。
using System;
using System.Collections.Generic;
using System.Linq;

namespace UiTreeMonitor.Core.Models;

/// <summary>条件结构容器化辅助（纯函数；UI 载入与运行器共用口径）。</summary>
public static class ConditionChain
{
    /// <summary>是否分支行节点（if/elif/else 行；只作为条件容器的子级出现）。</summary>
    public static bool IsBranch(StepNode n) => n.Kind == StepKinds.ConditionBranch;

    /// <summary>是否嵌套条件结构容器（Kind=condition 且所有子级都是 ConditionBranch）。空子级容器不算（新建未保存）。</summary>
    public static bool IsContainer(StepNode n)
        => n.Kind == StepKinds.Condition && n.Children.Count > 0
           && n.Children.All(c => c.Kind == StepKinds.ConditionBranch);

    /// <summary>把旧版平铺条件链（同层连续 Kind=condition 节点）原地归并为嵌套条件结构：
    /// 每个链 → 一个 Condition 容器，链成员原 Id/字段/子步骤转为 ConditionBranch 子级。
    /// 递归处理所有子列表；已是嵌套结构的节点不动（幂等）。</summary>
    public static void Normalize(List<StepNode> steps)
    {
        foreach (var n in steps)
            Normalize(n.Children);

        var i = 0;
        while (i < steps.Count)
        {
            if (steps[i].Kind != StepKinds.Condition || IsContainer(steps[i]))
            {
                i++;
                continue;
            }
            // 旧链口径：每个 if 起头一条链，后面跟同层连续的 elseif/else（遇下一个 if 或非条件节点断链）
            var start = i;
            var end = start + 1;
            while (end < steps.Count
                   && steps[end].Kind == StepKinds.Condition
                   && !IsContainer(steps[end])
                   && steps[end].CondRole != CondRoles.If)
                end++;

            var container = new StepNode { Kind = StepKinds.Condition, IsEnabled = true, CondRole = CondRoles.If };
            for (var k = start; k < end; k++)
            {
                var old = steps[k];
                var role = old.CondRole is null or "" ? CondRoles.If : old.CondRole;
                container.Children.Add(new StepNode
                {
                    Id = old.Id,
                    Kind = StepKinds.ConditionBranch,
                    IsEnabled = old.IsEnabled,
                    CondRole = role,
                    ConditionExpr = old.ConditionExpr,
                    ConditionLeft = old.ConditionLeft,
                    ConditionOp = old.ConditionOp,
                    ConditionRight = old.ConditionRight,
                    ConditionMode = old.ConditionMode,
                    Children = old.Children,
                });
            }
            steps.RemoveRange(start, end - start);
            steps.Insert(start, container);
            i = start + 1;
        }
    }
}
