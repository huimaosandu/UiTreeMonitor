using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Uia;
using Xunit;

/// <summary>直读路线（方案二+三）：锚定路径推导的纯逻辑契约。
/// COM 下行定位与 live 读取依赖真实窗口，由 E2E 覆盖；此处锁 快照树→子索引路径 的推导正确性。</summary>
public class LiveElementReaderTests
{
    private static ElementNode Node(int id, int parentId, params int[] children) => new()
    {
        Id = id, ParentId = parentId, Depth = 0,
        Children = children,
    };

    /// <summary>构造树：1(root) → 2 → [3, 4, 5]。验证 5 的路径 = [0, 2]（第2层的第3个子节点）。</summary>
    private static TreeSnapshot MakeTree() => new()
    {
        RootId = 1,
        Nodes = new Dictionary<int, ElementNode>
        {
            [1] = Node(1, -1, 2),
            [2] = Node(2, 1, 3, 4, 5),
            [3] = Node(3, 2),
            [4] = Node(4, 2),
            [5] = Node(5, 2),
        },
        Order = new[] { 1, 2, 3, 4, 5 },
    };

    [Fact]
    public void IndexPathOf_NestedNode_ReturnsChildIndexPath()
    {
        var path = LiveElementReader.IndexPathOf(MakeTree(), 5);
        Assert.Equal(new[] { 0, 2 }, path);
    }

    [Fact]
    public void IndexPathOf_Root_ReturnsEmpty()
    {
        Assert.Empty(LiveElementReader.IndexPathOf(MakeTree(), 1));
    }

    [Fact]
    public void IndexPathOf_NodeMissingFromParent_Children_ReturnsEmpty()
    {
        // 树被并发改坏：父 Children 里没有该子节点 → 空路径（调用方按锚定失败处理，不猜）
        var tree = new TreeSnapshot
        {
            RootId = 1,
            Nodes = new Dictionary<int, ElementNode>
            {
                [1] = Node(1, -1, 2),
                [2] = Node(2, 1, 3, 4), // 5 已从父 Children 移除
                [3] = Node(3, 2),
                [4] = Node(4, 2),
                [5] = Node(5, 2),
            },
            Order = new[] { 1, 2, 3, 4, 5 },
        };
        Assert.Empty(LiveElementReader.IndexPathOf(tree, 5));
    }

    [Fact]
    public void IndexPathOf_UnknownNodeId_ReturnsEmpty()
    {
        Assert.Empty(LiveElementReader.IndexPathOf(MakeTree(), 99));
    }
}
