using UiTreeMonitor.Core.Models;
using Xunit;

namespace UiTreeMonitor.Tests;

/// <summary>步骤树移动纯函数（步骤编辑器 ↑↓/移入/移出 共用；RecordingPanel.xaml.cs 接线）。
/// 容器种类契约：Loop/Trigger/Parallel/Condition 四种可容纳子步骤（与右键"移入上层"同口径）。</summary>
public class StepTreeOpsTests
{
    private static StepNode Step(string kind) => new() { Kind = kind };

    // ==== Locate：定位节点所在列表 + 归属容器 ====

    [Fact]
    public void Locate_root_node_returns_root_list_and_owner_null()
    {
        var a = Step(StepKinds.Delay);
        var root = new List<StepNode> { a };
        var found = StepTreeOps.Locate(root, a);
        Assert.NotNull(found);
        Assert.Same(root, found!.Value.List);
        Assert.Equal(0, found.Value.Index);
        Assert.Null(found.Value.Owner);
    }

    [Fact]
    public void Locate_nested_node_returns_owner_container()
    {
        var loop = Step(StepKinds.Loop);
        var inner = Step(StepKinds.Delay);
        loop.Children.Add(inner);
        var root = new List<StepNode> { loop };
        var found = StepTreeOps.Locate(root, inner);
        Assert.NotNull(found);
        Assert.Same(loop.Children, found!.Value.List);
        Assert.Same(loop, found.Value.Owner);
    }

    // ==== Move（↑↓ 键 / 右键上移下移）：同父列表内相邻交换 ====

    [Fact]
    public void Move_up_swaps_with_previous_sibling()
    {
        var a = Step(StepKinds.Delay);
        var b = Step(StepKinds.Calc);
        var root = new List<StepNode> { a, b };
        Assert.True(StepTreeOps.Move(root, b, -1));
        Assert.Same(b, root[0]);
        Assert.Same(a, root[1]);
    }

    [Fact]
    public void Move_down_swaps_with_next_sibling_inside_container()
    {
        var loop = Step(StepKinds.Loop);
        var a = Step(StepKinds.Delay);
        var b = Step(StepKinds.Calc);
        loop.Children.Add(a);
        loop.Children.Add(b);
        var root = new List<StepNode> { loop };
        Assert.True(StepTreeOps.Move(root, a, 1));
        Assert.Same(b, loop.Children[0]);
        Assert.Same(a, loop.Children[1]);
    }

    [Fact]
    public void Move_at_list_boundary_returns_false_and_keeps_order()
    {
        var a = Step(StepKinds.Delay);
        var b = Step(StepKinds.Calc);
        var root = new List<StepNode> { a, b };
        Assert.False(StepTreeOps.Move(root, a, -1));
        Assert.False(StepTreeOps.Move(root, b, 1));
        Assert.Same(a, root[0]);
        Assert.Same(b, root[1]);
    }

    // ==== MoveIntoNearestContainer：移入上方最近容器（右键/Tab 共用语义） ====

    [Fact]
    public void MoveInto_puts_node_into_nearest_loop_above()
    {
        var loop = Step(StepKinds.Loop);
        var mid = Step(StepKinds.Delay);
        var node = Step(StepKinds.Calc);
        var root = new List<StepNode> { loop, mid, node };
        Assert.True(StepTreeOps.MoveIntoNearestContainer(root, node));
        Assert.Equal(2, root.Count);          // node 已从根级移除
        Assert.Contains(node, loop.Children); // 落在 loop（上方最近容器）内
        Assert.Same(mid, root[1]);            // 中间的延时步不受影响
    }

    [Fact]
    public void MoveInto_returns_false_when_no_container_above()
    {
        var delay = Step(StepKinds.Delay);
        var node = Step(StepKinds.Calc);
        var root = new List<StepNode> { delay, node };
        Assert.False(StepTreeOps.MoveIntoNearestContainer(root, node));
        Assert.Equal(2, root.Count); // 未动
    }

    [Fact]
    public void MoveInto_prefers_nearest_container_not_first()
    {
        var outer = Step(StepKinds.Loop);
        var inner = Step(StepKinds.Condition);
        var node = Step(StepKinds.Calc);
        var root = new List<StepNode> { outer, inner, node };
        Assert.True(StepTreeOps.MoveIntoNearestContainer(root, node));
        Assert.Contains(node, inner.Children); // 上方最近的是条件判断，不是循环
        Assert.DoesNotContain(node, outer.Children);
    }

    [Fact]
    public void MoveInto_parallel_switches_screenshot_to_fast_mode()
    {
        var group = Step(StepKinds.Parallel);
        var shot = new StepNode { Kind = StepKinds.Screenshot, ScreenshotFastMode = false };
        var root = new List<StepNode> { group, shot };
        Assert.True(StepTreeOps.MoveIntoNearestContainer(root, shot));
        Assert.Contains(shot, group.Children);
        Assert.True(shot.ScreenshotFastMode); // 项3：截图步进并行组自动切快速捕获
    }

    [Fact]
    public void MoveInto_keeps_non_screenshot_untouched()
    {
        var group = Step(StepKinds.Parallel);
        var calc = Step(StepKinds.Calc);
        var root = new List<StepNode> { group, calc };
        Assert.True(StepTreeOps.MoveIntoNearestContainer(root, calc));
        Assert.Contains(calc, group.Children);
    }

    // ==== MoveOutOfContainer（新右键项）：移出父容器，插到容器之后 ====

    [Fact]
    public void MoveOut_moves_node_after_its_container()
    {
        var loop = Step(StepKinds.Loop);
        var a = Step(StepKinds.Delay);
        var b = Step(StepKinds.Calc);
        loop.Children.Add(a);
        loop.Children.Add(b);
        var tail = Step(StepKinds.Notification);
        var root = new List<StepNode> { loop, tail };
        Assert.True(StepTreeOps.MoveOutOfContainer(root, b));
        Assert.Equal(new[] { StepKinds.Loop, StepKinds.Calc, StepKinds.Notification }, root.Select(n => n.Kind));
        Assert.Same(loop, root[0]);
        Assert.Same(b, root[1]);  // 插在容器之后
        Assert.Same(tail, root[2]);
        Assert.DoesNotContain(b, loop.Children);
        Assert.Contains(a, loop.Children); // 兄弟节点不动
    }

    [Fact]
    public void MoveOut_returns_false_for_root_level_node()
    {
        var a = Step(StepKinds.Delay);
        var root = new List<StepNode> { a };
        Assert.False(StepTreeOps.MoveOutOfContainer(root, a));
        Assert.Same(a, root[0]);
    }

    [Fact]
    public void MoveOut_from_second_level_lands_beside_first_level_container()
    {
        var outer = Step(StepKinds.Loop);
        var inner = Step(StepKinds.Condition);
        var deep = Step(StepKinds.Calc);
        inner.Children.Add(deep);
        outer.Children.Add(inner);
        var root = new List<StepNode> { outer };
        Assert.True(StepTreeOps.MoveOutOfContainer(root, deep));
        Assert.Same(root[1], deep);          // 落在外层循环同级（容器之后）
        Assert.Empty(inner.Children);        // 已离开内层条件
    }

    [Fact]
    public void MoveOut_preserves_remaining_sibling_order()
    {
        var loop = Step(StepKinds.Loop);
        var a = Step(StepKinds.Delay);
        var b = Step(StepKinds.Calc);
        var c = Step(StepKinds.Notification);
        loop.Children.Add(a);
        loop.Children.Add(b);
        loop.Children.Add(c);
        var root = new List<StepNode> { loop };
        Assert.True(StepTreeOps.MoveOutOfContainer(root, b));
        Assert.Equal(new[] { a.Kind, c.Kind }, loop.Children.Select(n => n.Kind).ToArray());
    }
}
