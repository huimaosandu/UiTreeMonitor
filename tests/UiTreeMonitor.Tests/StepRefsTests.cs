// 20261231 稳定步骤引用（C 方案）：{@id.Field}（如 {@3.Ok}）随节点 RefId 持久化，
// 插入/删除/移动步骤不改变原引用目标；旧位置型 {N.Field} 迁移为 {@id.Field}，运行器兼容旧写法。
using System.Collections.Generic;
using System.Threading;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

namespace UiTreeMonitor.Tests;

public class StepRefsTests
{
    private static StepNode Set(string name, string value, int refId = 0) =>
        new() { Kind = StepKinds.SetVar, VarName = name, VarValue = value, RefId = refId };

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

    [Fact]
    public void EnsureRefIds_AssignsUniqueIds_PreservesExisting()
    {
        var a = Set("a", "1", 10);
        var b = Set("b", "2");
        var child = Set("c", "3", 10); // 重复 Id → 重新分配
        var steps = new List<StepNode> { a, new StepNode { Kind = StepKinds.Loop, Children = { child } }, b };

        StepRefs.EnsureRefIds(steps);

        Assert.Equal(10, a.RefId);
        Assert.NotEqual(10, child.RefId);
        Assert.True(child.RefId > 0);
        Assert.True(b.RefId > 0);
        Assert.Equal(4, new HashSet<int> { a.RefId, b.RefId, steps[1].RefId, child.RefId }.Count);

        // 幂等：再跑一次不改任何已分配 Id
        var snapshot = (a.RefId, b.RefId, steps[1].RefId, child.RefId);
        StepRefs.EnsureRefIds(steps);
        Assert.Equal(snapshot, (a.RefId, b.RefId, steps[1].RefId, child.RefId));
    }

    [Fact]
    public void MigrateNumericRefs_ToStable_AllFields_AndLeavesVarsUnchanged()
    {
        var a = Set("a", "1");
        var b = new StepNode
        {
            Kind = StepKinds.Notification,
            NotifyTitle = "步骤 {1.Ok} 完成",
            NotifyText = "结果={1.Result} 变量={value_1} 已是稳定={@9.Ok}",
            PromptTitle = "{1.Ok}",
            PromptText = "{1.StartTime}",
            PromptDefault = "{1.EndTime}",
            CalcExpression = "{1.Ok}",
            ConditionExpr = "{1.Ok} == '1'",
            ConditionLeft = "{1.Result}",
            ConditionRight = "{1.Ok}",
            ScreenshotDir = @"C:\{1.Ok}",
            ScreenshotFile = "{1.Result}.png",
            GeneralTrigger = new GeneralTriggerSpec
            {
                Expression = "{1.Ok}",
                Conditions =
                {
                    new TriggerCondition { Source = TriggerSources.Var, Expression = "{1.Result}", Threshold = "{1.Ok}" },
                },
            },
            Action = new ActionRecord
            {
                PatternName = "Value",
                MethodName = "SetValue",
                Parameters = new object?[] { "写入 {1.Result}", 123, "{value_1}" },
            },
        };
        var steps = new List<StepNode> { a, b };

        var changed = StepRefs.MigrateNumericRefsToStable(steps);

        Assert.True(changed > 0);
        Assert.Equal("{@1.Ok}", b.PromptTitle);
        Assert.Equal("{@1.StartTime}", b.PromptText);
        Assert.Equal("{@1.EndTime}", b.PromptDefault);
        Assert.Equal("{@1.Ok}", b.CalcExpression);
        Assert.Equal("{@1.Ok} == '1'", b.ConditionExpr);
        Assert.Equal("{@1.Result}", b.ConditionLeft);
        Assert.Equal("{@1.Ok}", b.ConditionRight);
        Assert.Equal(@"C:\{@1.Ok}", b.ScreenshotDir);
        Assert.Equal("{@1.Result}.png", b.ScreenshotFile);
        Assert.Equal("步骤 {@1.Ok} 完成", b.NotifyTitle);
        Assert.Equal("结果={@1.Result} 变量={value_1} 已是稳定={@9.Ok}", b.NotifyText);
        Assert.Equal("{@1.Ok}", b.GeneralTrigger!.Expression);
        Assert.Equal("{@1.Result}", b.GeneralTrigger.Conditions[0].Expression);
        Assert.Equal("{@1.Ok}", b.GeneralTrigger.Conditions[0].Threshold);
        Assert.Equal("写入 {@1.Result}", b.Action!.Parameters![0]);
        Assert.Equal(123, b.Action.Parameters[1]);
        Assert.Equal("{value_1}", b.Action.Parameters[2]);
        // 幂等：已迁移不再变化
        Assert.Equal(0, StepRefs.MigrateNumericRefsToStable(steps));
    }

    [Fact]
    public void Runner_StableRef_FollowsStepAfterInsertAtFront()
    {
        // 步骤 A(RefId=1) 被 echo 用稳定引用 {@1.Ok} 指向；随后在根级最前面插入新步骤（A 位置从 1 变 2）
        var a = Set("a", "1", 1);
        var echo = Set("echo", "{@1.Ok}", 2);
        var task = new RecordingTask { Name = "稳定引用跟随", Steps = { a, echo } };
        task.Steps.Insert(0, Set("new", "x")); // RefId=0 → 运行前补 3

        var (runner, done) = RunTask(task);
        using var _ = runner;
        Assert.True(done.Wait(System.TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("True", runner.Variables["echo"]); // 仍指向原步骤 A（不是位置 1 的新步骤）
    }

    [Fact]
    public void Runner_StableRef_TargetDeleted_FailClosed()
    {
        var a = Set("a", "1", 1);
        var echo = Set("echo", "{@1.Ok}", 2);
        var task = new RecordingTask { Name = "稳定引用删除目标", Steps = { echo } };
        // 模拟删除被引用步骤：树里已没有 RefId=1 的节点
        var (runner, done) = RunTask(task);
        using var _ = runner;
        Assert.True(done.Wait(System.TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Contains("引用的步骤 @1 不存在", runner.Snapshot.LastError);
        Assert.False(runner.Variables.ContainsKey("echo"));
    }

    [Fact]
    public void Normalize_MigratesOldNumericRefs_ToStable_AndPreservesChainHeadTarget()
    {
        var a = Set("a", "1");
        var ifNode = new StepNode
        {
            Kind = StepKinds.Condition, CondRole = CondRoles.If,
            ConditionExpr = "{1.Ok}",
            Children = { Set("out", "if") },
        };
        var elseNode = new StepNode
        {
            Kind = StepKinds.Condition, CondRole = CondRoles.Else,
            Children = { Set("out", "else") },
        };
        var tail = Set("b", "{1.Ok}"); // 旧写法按旧位置：步骤 1 = a
        var steps = new List<StepNode> { a, ifNode, elseNode, tail };

        ConditionChain.Normalize(steps);

        Assert.Equal(3, steps.Count); // a + 条件结构容器 + tail
        var container = steps[1];
        var branchIf = container.Children[0];
        Assert.Equal("{@1.Ok}", branchIf.ConditionExpr);
        Assert.Equal("{@1.Ok}", tail.VarValue);
        Assert.True(branchIf.RefId > 0);
        Assert.NotEqual(branchIf.RefId, container.RefId); // 容器接管原链头 RefId，分支行另有稳定 Id
        Assert.NotEqual(branchIf.RefId, container.Children[1].RefId);
    }

    [Fact]
    public void DisplayProjection_ShowsCurrentStepNumbers_AndRoundTripsToStableIds()
    {
        // 触发器插到步骤 2 后：原截图（RefId=2）现在位于步骤 3；条件表达式存储的是稳定引用 {@2.Ok}
        var branch = new StepNode
        {
            Kind = StepKinds.ConditionBranch, RefId = 4, CondRole = CondRoles.If,
            ConditionExpr = "{@1.Ok} && {@2.Ok}",
        };
        var container = new StepNode { Kind = StepKinds.Condition, RefId = 3, Children = { branch } };
        var steps = new List<StepNode>
        {
            Set("a", "1", 1),
            new StepNode { Kind = StepKinds.Trigger, RefId = 8 },
            Set("shot", "x", 2),
            container,
        };

        StepRefs.EnsureRefIds(steps);
        StepRefs.ApplyDisplayMap(steps);

        // 树行显示：按当前步骤序号（截图在步骤 3）→ {@1.Ok} && {@3.Ok}
        Assert.Contains("{@1.Ok} && {@3.Ok}", branch.DisplayText);
        Assert.DoesNotContain("{@2.Ok}", branch.DisplayText);

        // 打开编辑弹窗：存储稳定引用 → 显示当前序号
        var idToPath = StepRefs.BuildIdToPath(steps);
        StepRefs.ProjectStableToPositional(container, idToPath);
        Assert.Equal("{@1.Ok} && {@3.Ok}", branch.ConditionExpr);

        // 关闭弹窗（确认/取消）：显示当前序号 → 回写存储稳定引用（仍指向 RefId=2 的截图）
        StepRefs.ProjectPositionalToStable(container, StepRefs.BuildPathToId(steps));
        Assert.Equal("{@1.Ok} && {@2.Ok}", branch.ConditionExpr);
    }
}
