// 20261230 步骤跳转（goto）：同层向后跳 / 跨层逃逸 / fail-closed 负例
using System;
using System.Threading;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

namespace UiTreeMonitor.Tests;

public class GotoStepTests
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

    private static StepNode Goto(StepNode target) => new() { Kind = StepKinds.Goto, TargetStepId = target.Id, TargetName = "目标" };

    [Fact]
    public void Goto_RootLevel_SkipsMiddleSteps()
    {
        var s1 = Set("a", "1");
        var s2 = Set("b", "2");   // 应被跳过
        var s3 = Set("c", "3");
        var jump = Goto(s3);
        var task = new RecordingTask { Name = "根级跳转", Steps = { s1, jump, s2, s3 } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("1", runner.Variables["a"]);
        Assert.Equal("3", runner.Variables["c"]);
        Assert.False(runner.Variables.ContainsKey("b")); // 中间步被跳过
        Assert.Contains("已发出跳转", jump.RunResult);
    }

    [Fact]
    public void Goto_InLoop_SkipsWithinEachRound()
    {
        var s1 = Set("a", "1");
        var s2 = Set("b", "2");   // 每轮都被跳过
        var s3 = Set("c", "3");
        var jump = Goto(s3);
        var loop = new StepNode
        {
            Kind = StepKinds.Loop, LoopCount = 3,
            Children = { s1, jump, s2, s3 },
        };
        var task = new RecordingTask { Name = "循环内跳转", Steps = { loop } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("3", runner.Variables["c"]);
        Assert.False(runner.Variables.ContainsKey("b"));
    }

    [Fact]
    public void Goto_EscapesContainer_ToRootTarget()
    {
        // 容器内跳到根层目标 = 提前结束容器、继续根层后续步骤（循环剩余轮次不再跑）
        var after = Set("after", "yes");
        var inner = Set("inner", "1");
        var jump = Goto(after);
        var loop = new StepNode { Kind = StepKinds.Loop, LoopCount = 100, Children = { inner, jump } };
        var task = new RecordingTask { Name = "跨层跳转", Steps = { loop, after } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("1", runner.Variables["inner"]); // 第一轮跑了跳转之前的步
        Assert.Equal("yes", runner.Variables["after"]);
    }

    [Fact]
    public void Goto_NoTarget_FailClosed()
    {
        var task = new RecordingTask { Name = "无目标跳转", Steps = { new StepNode { Kind = StepKinds.Goto } } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Contains("未配置目标", task.Steps[0].RunResult);
    }

    [Fact]
    public void Goto_BackwardJump_FailClosed()
    {
        // 运行期手改任务文件构造向前跳 = fail-closed（编辑器本就不允许配出来）
        var s1 = Set("a", "1");
        var jump = new StepNode { Kind = StepKinds.Goto, TargetStepId = s1.Id };
        var task = new RecordingTask { Name = "向前跳", Steps = { s1, jump, Set("z", "9") } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Contains("只允许向后跳转", runner.Snapshot.LastError);
    }

    [Fact]
    public void Goto_TargetNotSibling_FailClosed()
    {
        // 目标不在同层（跨层向下跳进容器内部）= fail-closed
        var inner = Set("inner", "1");
        var loop = new StepNode { Kind = StepKinds.Loop, LoopCount = 2, Children = { inner } };
        var jump = new StepNode { Kind = StepKinds.Goto, TargetStepId = inner.Id };
        var task = new RecordingTask { Name = "跨层向下跳", Steps = { jump, loop } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Contains("不与跳转步骤同层", runner.Snapshot.LastError);
    }

    [Fact]
    public void Parallel_RejectsGotoInSubtree()
    {
        var jump = Goto(Set("x", "1"));
        var loopInParallel = new StepNode { Kind = StepKinds.Loop, LoopCount = 1, Children = { jump } }; // 嵌在更深层也拦
        var task = new RecordingTask
        {
            Name = "并行拒绝跳转",
            Steps = { new StepNode { Kind = StepKinds.Parallel, Children = { loopInParallel } } },
        };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Contains("并行组内不支持步骤跳转", task.Steps[0].RunResult);
    }

    [Fact]
    public void Clone_Preserves_Target()
    {
        var target = Set("t", "1");
        var jump = Goto(target);
        var clone = jump.Clone();
        Assert.Equal(target.Id, clone.TargetStepId);
        Assert.Equal("目标", clone.TargetName);
    }

    [Fact]
    public void Goto_DisplayText()
    {
        var unconfigured = new StepNode { Kind = StepKinds.Goto };
        Assert.Contains("未配置", unconfigured.DisplayText);
        var configured = Goto(Set("t", "1"));
        Assert.Contains("跳转", configured.DisplayText);
    }
}
