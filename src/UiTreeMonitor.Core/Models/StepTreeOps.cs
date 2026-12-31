// 步骤树移动纯函数（步骤编辑器 ↑↓ 上下移 / 移入上层容器 / 移出上层容器 共用核心）。
// UI 层（RecordingPanel）只做接线与状态提示；节点树的挪动规则全部收在这里，可单测。
// 容器口径：Loop/Trigger/Parallel/Condition 四种带子步骤的控制节点（与右键"移入上方容器"同款）。
using System;
using System.Collections.Generic;
using System.Linq;

namespace UiTreeMonitor.Core.Models;

public static class StepTreeOps
{
    /// <summary>可容纳子步骤的容器种类。</summary>
    private static bool IsContainer(string kind) =>
        kind is StepKinds.Loop or StepKinds.Trigger or StepKinds.Parallel or StepKinds.Condition
            or StepKinds.ConditionBranch;

    /// <summary>定位节点：返回所在列表、下标与归属容器（根级 Owner=null）；找不到返回 null。</summary>
    public static (List<StepNode> List, int Index, StepNode? Owner)? Locate(List<StepNode> root, StepNode node)
    {
        for (var i = 0; i < root.Count; i++)
        {
            if (ReferenceEquals(root[i], node)) return (root, i, null);
            if (Locate(root[i].Children, node) is { } inner) return (inner.List, inner.Index, root[i]);
        }
        return null;
    }

    /// <summary>同父列表内相邻交换（delta=-1 上移 / +1 下移）；到边界返回 false 不动。
    /// 条件分支行的顺序由条件结构固定（用条件编辑弹窗的＋/−调整分支），不允许单行上下移。</summary>
    public static bool Move(List<StepNode> root, StepNode node, int delta)
    {
        if (node.Kind == StepKinds.ConditionBranch) return false;
        if (Locate(root, node) is not { } pos) return false;
        var target = pos.Index + delta;
        if (target < 0 || target >= pos.List.Count) return false;
        (pos.List[pos.Index], pos.List[target]) = (pos.List[target], pos.List[pos.Index]);
        return true;
    }

    /// <summary>把节点移入其同列表上方最近的容器（防移入自身子树）。
    /// 条件结构容器（子级=分支行）→ 移入其最后一个启用分支（分支行子步骤列表），不直接挂到容器下。
    /// 截图步进并行组自动切快速捕获（项3 契约：与并行组监控同拍）。返回是否移动。</summary>
    public static bool MoveIntoNearestContainer(List<StepNode> root, StepNode node)
    {
        if (node.Kind == StepKinds.ConditionBranch) return false; // 分支行不能作为子步骤被移入
        if (Locate(root, node) is not { } pos) return false;
        for (var i = pos.Index - 1; i >= 0; i--)
        {
            var candidate = pos.List[i];
            if (candidate.Kind == StepKinds.Condition && ConditionChain.IsContainer(candidate))
            {
                var branch = candidate.Children.LastOrDefault(b => b.IsEnabled) ?? candidate.Children[^1];
                if (ContainsNode(branch, node)) continue;
                pos.List.RemoveAt(pos.Index);
                branch.Children.Add(node);
                return true;
            }
            if (!IsContainer(candidate.Kind) || ContainsNode(candidate, node)) continue;
            pos.List.RemoveAt(pos.Index);
            if (candidate.Kind == StepKinds.Parallel && node.Kind == StepKinds.Screenshot)
                node.ScreenshotFastMode = true;
            candidate.Children.Add(node);
            return true;
        }
        return false;
    }

    /// <summary>把节点移出其父容器，插到容器之后（与容器同级）；根级节点无处可移返回 false。
    /// 分支行不能单独移出（会破坏条件结构），返回 false；
    /// 分支内子步骤移出 → 越过整个条件结构，插到条件结构容器之后（同级）。</summary>
    public static bool MoveOutOfContainer(List<StepNode> root, StepNode node)
    {
        if (node.Kind == StepKinds.ConditionBranch) return false;
        if (Locate(root, node) is not { } pos || pos.Owner is null) return false;
        if (pos.Owner.Kind == StepKinds.ConditionBranch)
        {
            // 分支内子步骤 → 找到所属条件结构容器，插到容器之后（与容器同级）
            if (Locate(root, pos.Owner) is not { } branchPos || branchPos.Owner is null) return false;
            if (Locate(root, branchPos.Owner) is not { } containerPos) return false;
            pos.List.RemoveAt(pos.Index);
            containerPos.List.Insert(containerPos.Index + 1, node);
            return true;
        }
        if (Locate(root, pos.Owner) is not { } ownerPos) return false; // 容器必在树内，防御
        pos.List.RemoveAt(pos.Index);
        ownerPos.List.Insert(ownerPos.Index + 1, node);
        return true;
    }

    /// <summary>candidate 子树是否含 node（防把容器移进自身子树）。</summary>
    private static bool ContainsNode(StepNode candidate, StepNode node)
    {
        if (ReferenceEquals(candidate, node)) return true;
        foreach (var c in candidate.Children)
            if (ContainsNode(c, node)) return true;
        return false;
    }
}
