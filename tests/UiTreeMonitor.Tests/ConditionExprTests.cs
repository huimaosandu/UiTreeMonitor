// 20261230 条件判断表达式版：StepNode.ConditionExpr（TriggerExpression 语法）——执行到才判断一次（if 结构），
// 与触发器（when：时限内轮询）区分。表达式非空=唯一条件源；旧字段 Left/Op/Right 兼容路径不动。
using System;
using System.Threading;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

namespace UiTreeMonitor.Tests;

public class ConditionExprTests
{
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

    private static void WaitDone(ManualResetEventSlim done)
    {
        Assert.True(done.Wait(TimeSpan.FromSeconds(15)), "任务未在 15s 内结束");
    }

    private static StepNode Set(string name, string value) => new() { Kind = StepKinds.SetVar, VarName = name, VarValue = value };

    [Fact]
    public void Expr_SingleCompare_Met_RunsChildren()
    {
        var hit = Set("hit", "1");
        var cond = new StepNode
        {
            Kind = StepKinds.Condition,
            ConditionExpr = "{v} == '1'",
            Children = { hit },
        };
        var task = new RecordingTask { Name = "表达式单比较", Steps = { Set("v", "1"), cond } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("1", runner.Variables["hit"]);
        Assert.Contains("满足", cond.RunResult);
    }

    [Fact]
    public void Expr_Composite_AndOr_Works()
    {
        var hit = Set("hit", "1");
        var cond = new StepNode
        {
            Kind = StepKinds.Condition,
            ConditionExpr = "({v} == '1') && ({w} 包含 'ok')",
            Children = { hit },
        };
        var task = new RecordingTask { Name = "复合表达式", Steps = { Set("v", "1"), Set("w", "ok2"), cond } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal("1", runner.Variables["hit"]);
    }

    [Fact]
    public void Expr_NotMet_SkipsChildren()
    {
        var cond = new StepNode
        {
            Kind = StepKinds.Condition,
            ConditionExpr = "{v} == '999'",
            Children = { Set("hit", "1") },
        };
        var task = new RecordingTask { Name = "表达式不满足", Steps = { Set("v", "1"), cond } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.False(runner.Variables.ContainsKey("hit"));
        Assert.Contains("不满足", cond.RunResult);
    }

    [Fact]
    public void Expr_NotMet_FallsToElse()
    {
        var elseHit = Set("elseHit", "1");
        var elseNode = new StepNode { Kind = StepKinds.Condition, CondRole = CondRoles.Else, Children = { elseHit } };
        var cond = new StepNode
        {
            Kind = StepKinds.Condition,
            ConditionExpr = "{v} == '999'",
            Children = { Set("ifHit", "1") },
        };
        var task = new RecordingTask { Name = "表达式回落else", Steps = { Set("v", "1"), cond, elseNode } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.False(runner.Variables.ContainsKey("ifHit"));
        Assert.Equal("1", runner.Variables["elseHit"]);
    }

    [Fact]
    public void Expr_SyntaxError_FailsClosed()
    {
        // 手改任务文件绕过保存校验：语法错误 fail-closed=任务失败（与触发器表达式同口径）
        var cond = new StepNode { Kind = StepKinds.Condition, ConditionExpr = "{v} ==" };
        var task = new RecordingTask { Name = "表达式语法错", Steps = { Set("v", "1"), cond } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
    }

    [Fact]
    public void Legacy_Fields_StillWork()
    {
        var hit = Set("hit", "1");
        var cond = new StepNode
        {
            Kind = StepKinds.Condition,
            ConditionLeft = "{v}", ConditionOp = ConditionOps.Equal, ConditionRight = "1",
            Children = { hit },
        };
        var task = new RecordingTask { Name = "旧字段兼容", Steps = { Set("v", "1"), cond } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal("1", runner.Variables["hit"]);
    }

    [Fact]
    public void Clone_Preserves_ConditionExpr()
    {
        var cond = new StepNode { Kind = StepKinds.Condition, ConditionExpr = "{v} == '1'" };
        Assert.Equal("{v} == '1'", cond.Clone().ConditionExpr);
    }

    [Fact]
    public void DisplayText_Shows_Expr()
    {
        var cond = new StepNode { Kind = StepKinds.Condition, ConditionExpr = "{v} == '1'" };
        Assert.Contains("{v} == '1'", cond.DisplayText);
    }

    [Fact]
    public void Json_MissingField_DefaultsEmpty()
    {
        var t = RecordingTask.FromJson("""{"name":"旧任务","steps":[{"kind":"condition"}]}""");
        Assert.NotNull(t);
        Assert.Equal("", t!.Steps[0].ConditionExpr);
    }
}

// 20261230 行式分支链编辑器：确认前结构校验单源（CondRoles.ValidateChain）——
// 1 行=只有 if；2 行=if+else；n 行=if + elif… + else（末行兜底）
public class CondChainValidationTests
{
    [Fact]
    public void Single_Row_Must_Be_If()
    {
        Assert.Null(CondRoles.ValidateChain([CondRoles.If]));
        Assert.NotNull(CondRoles.ValidateChain([CondRoles.ElseIf]));
        Assert.NotNull(CondRoles.ValidateChain([CondRoles.Else]));
    }

    [Fact]
    public void Two_Rows_If_Else()
    {
        Assert.Null(CondRoles.ValidateChain([CondRoles.If, CondRoles.Else]));
        // 两行不允许 if+elif（没有兜底）——用户拍板的结构契约
        Assert.NotNull(CondRoles.ValidateChain([CondRoles.If, CondRoles.ElseIf]));
    }

    [Fact]
    public void Three_Rows_If_Elif_Else()
    {
        Assert.Null(CondRoles.ValidateChain([CondRoles.If, CondRoles.ElseIf, CondRoles.Else]));
        Assert.NotNull(CondRoles.ValidateChain([CondRoles.If, CondRoles.Else, CondRoles.ElseIf])); // else 不在末行
        Assert.NotNull(CondRoles.ValidateChain([CondRoles.If, CondRoles.If, CondRoles.Else]));     // 中间混入 if
    }

    [Fact]
    public void Head_Must_Be_If()
    {
        Assert.NotNull(CondRoles.ValidateChain([CondRoles.ElseIf, CondRoles.Else]));
        Assert.NotNull(CondRoles.ValidateChain([]));
    }

    [Fact]
    public void Long_Chain_Middle_All_Elif()
    {
        Assert.Null(CondRoles.ValidateChain(
            [CondRoles.If, CondRoles.ElseIf, CondRoles.ElseIf, CondRoles.ElseIf, CondRoles.Else]));
        Assert.NotNull(CondRoles.ValidateChain(
            [CondRoles.If, CondRoles.ElseIf, CondRoles.Else, CondRoles.ElseIf, CondRoles.Else]));
    }
}
