// 20261231 条件结构容器化：一个条件结构=一个 Condition 容器（子级=ConditionBranch 分支行，分支行子级=动作步骤）。
// 覆盖：旧平铺链归一化、嵌套结构运行语义（if/else 命中与跳过记账）、非法裸分支 fail-closed、分支树操作约束。
using System.Collections.Generic;
using System.Threading;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

namespace UiTreeMonitor.Tests;

public class ConditionChainStructureTests
{
    private static StepNode Set(string name, string value) => new() { Kind = StepKinds.SetVar, VarName = name, VarValue = value };

    private static StepNode LegacyCond(string role, string expr, params StepNode[] children) => new()
    {
        Kind = StepKinds.Condition,
        CondRole = role,
        ConditionExpr = expr,
        Children = new List<StepNode>(children),
    };

    [Fact]
    public void Normalize_FlatChain_ToContainerWithBranchChildren()
    {
        var ifAction = Set("out", "if");
        var elseAction = Set("out", "else");
        var tail = new StepNode { Kind = StepKinds.Notification, NotifyText = "结束" };
        var steps = new List<StepNode>
        {
            Set("v", "1"),
            LegacyCond(CondRoles.If, "{v} == '1'", ifAction),
            LegacyCond(CondRoles.ElseIf, "{v} == '2'"),
            LegacyCond(CondRoles.Else, "", elseAction),
            tail,
        };

        ConditionChain.Normalize(steps);

        Assert.Equal(3, steps.Count); // SetVar + 条件结构容器 + 通知
        var container = steps[1];
        Assert.Equal(StepKinds.Condition, container.Kind);
        Assert.True(ConditionChain.IsContainer(container));
        Assert.Equal(3, container.Children.Count);
        Assert.All(container.Children, b => Assert.Equal(StepKinds.ConditionBranch, b.Kind));
        Assert.Equal(new[] { CondRoles.If, CondRoles.ElseIf, CondRoles.Else },
            new[] { container.Children[0].CondRole, container.Children[1].CondRole, container.Children[2].CondRole });
        Assert.Single(container.Children[0].Children);
        Assert.Same(ifAction, container.Children[0].Children[0]);
        Assert.Single(container.Children[2].Children);
        Assert.Same(elseAction, container.Children[2].Children[0]);
        Assert.Contains("条件结构", container.DisplayText);
        Assert.Same(tail, steps[2]);
    }

    [Fact]
    public void Normalize_SingleLegacyCondition_WrapsIntoOneIfBranch()
    {
        var steps = new List<StepNode>
        {
            Set("v", "1"),
            LegacyCond(CondRoles.If, "{v} == '1'", Set("hit", "1")),
        };
        ConditionChain.Normalize(steps);
        Assert.Equal(2, steps.Count);
        var container = steps[1];
        Assert.True(ConditionChain.IsContainer(container));
        var branch = Assert.Single(container.Children);
        Assert.Equal(CondRoles.If, branch.CondRole);
        Assert.Equal("{v} == '1'", branch.ConditionExpr);
        Assert.Single(branch.Children);
    }

    [Fact]
    public void Normalize_Idempotent()
    {
        var steps = new List<StepNode>
        {
            LegacyCond(CondRoles.If, "{v} == '1'", Set("hit", "1")),
            LegacyCond(CondRoles.Else, ""),
        };
        ConditionChain.Normalize(steps);
        var first = steps[0];
        var count = steps.Count;
        ConditionChain.Normalize(steps);
        Assert.Same(first, steps[0]);
        Assert.Equal(count, steps.Count);
        Assert.Equal(2, steps[0].Children.Count);
    }

    private static (RecordingTaskRunner Runner, ManualResetEventSlim Done) RunTask(RecordingTask task)
    {
        var done = new ManualResetEventSlim();
        var runner = new RecordingTaskRunner(task, _ => null);
        runner.StateChanged += s =>
        {
            if (s.State is RecTaskRunState.Completed or RecTaskRunState.Failed or RecTaskRunState.Cancelled)
                done.Set();
        };
        runner.Start();
        return (runner, done);
    }

    private static RecordingTask NestedTask(string idxVal)
    {
        var ifBranch = new StepNode
        {
            Kind = StepKinds.ConditionBranch, CondRole = CondRoles.If, ConditionExpr = "{idx} == '1'",
            Children = { Set("out", "if") },
        };
        var elseBranch = new StepNode
        {
            Kind = StepKinds.ConditionBranch, CondRole = CondRoles.Else,
            Children = { Set("out", "else") },
        };
        var container = new StepNode
        {
            Kind = StepKinds.Condition,
            Children = { ifBranch, elseBranch },
        };
        return new RecordingTask
        {
            Name = "嵌套条件结构测试",
            Steps = { Set("idx", idxVal), container },
        };
    }

    [Fact]
    public void Runner_NestedContainer_HitsElseWhenIfNotMet()
    {
        var task = NestedTask("0");
        var (runner, done) = RunTask(task);
        using var _ = runner;
        Assert.True(done.Wait(System.TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("else", runner.Variables["out"]);
        var container = task.Steps[1];
        Assert.Contains("兜底）命中", container.RunResult);
        Assert.Contains("已随 if 链跳过", container.Children[0].RunResult);
        Assert.Contains("满足", container.Children[1].RunResult);
    }

    [Fact]
    public void Runner_NestedContainer_HitsIfAndSkipsElse()
    {
        var task = NestedTask("1");
        var (runner, done) = RunTask(task);
        using var _ = runner;
        Assert.True(done.Wait(System.TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("if", runner.Variables["out"]);
        var container = task.Steps[1];
        Assert.Contains("满足，子步骤 1 个已执行", container.RunResult);
        Assert.Contains("满足", container.Children[0].RunResult);
        Assert.Contains("已随 if 链跳过", container.Children[1].RunResult);
    }

    [Fact]
    public void Runner_NestedContainer_FirstBranchNotIf_FailClosed()
    {
        var container = new StepNode
        {
            Kind = StepKinds.Condition,
            Children =
            {
                new StepNode { Kind = StepKinds.ConditionBranch, CondRole = CondRoles.Else, Children = { Set("out", "bad") } },
            },
        };
        var task = new RecordingTask { Name = "首行非if", Steps = { container } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        Assert.True(done.Wait(System.TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.False(runner.Variables.ContainsKey("out"));
        Assert.Contains("首行必须是 if", container.RunResult);
    }

    [Fact]
    public void StepTreeOps_BranchRowNotMovable_ActionMovesOutOfWholeStructure()
    {
        var action = Set("a", "1");
        var branch = new StepNode
        {
            Kind = StepKinds.ConditionBranch, CondRole = CondRoles.If,
            Children = { action },
        };
        var container = new StepNode { Kind = StepKinds.Condition, Children = { branch } };
        var tail = Set("b", "2");
        var steps = new List<StepNode> { container, tail };

        Assert.False(StepTreeOps.Move(steps, branch, 1));
        Assert.False(StepTreeOps.MoveOutOfContainer(steps, branch));
        Assert.True(StepTreeOps.MoveOutOfContainer(steps, action));
        // 分支内动作移出 → 越过整个条件结构插到容器之后（与容器同级）
        Assert.Equal(3, steps.Count);
        Assert.Same(container, steps[0]);
        Assert.Same(action, steps[1]);
        Assert.Same(tail, steps[2]);
        Assert.Empty(branch.Children);
    }
}
