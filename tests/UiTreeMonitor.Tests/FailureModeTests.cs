// 20261230 任务失败模式：失败截止运行（默认，旧行为）/ 失败继续运行（失败步跳过，序列继续；收尾仍如实记失败）
using System;
using System.Threading;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

namespace UiTreeMonitor.Tests;

public class FailureModeTests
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

    /// <summary>确定性失败步：截图步骤未配置目标元素（fail-closed，不依赖解析器/环境）。</summary>
    private static StepNode FailingStep() => new() { Kind = StepKinds.Screenshot, ScreenshotDir = @"C:\tmp" };

    private static StepNode Set(string name, string value) => new() { Kind = StepKinds.SetVar, VarName = name, VarValue = value };

    [Fact]
    public void Default_Aborts_OnFirstFailure()
    {
        var s2 = Set("after", "1"); // 失败步之后：默认模式不得执行
        var task = new RecordingTask { Name = "失败截止", Steps = { FailingStep(), s2 } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Contains("失败", runner.Snapshot.LastError);
        Assert.False(runner.Variables.ContainsKey("after")); // 后续步骤没跑
    }

    [Fact]
    public void ContinueMode_SkipsFailedStep_AndRunsRest()
    {
        var s2 = Set("after", "1"); // 失败步之后：继续模式必须执行
        var fail = FailingStep();
        var task = new RecordingTask { Name = "失败继续", FailureContinue = true, Steps = { fail, s2 } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal("1", runner.Variables["after"]); // 后续步骤跑了
        Assert.Contains("失败", fail.RunResult);      // 失败步有记账
        // 收尾如实记失败（不洗成完成）
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Contains("1 个步骤失败（失败继续运行", runner.Snapshot.LastError);
    }

    [Fact]
    public void ContinueMode_InLoop_SkipsWithinEachRound()
    {
        var fail = FailingStep();
        var s = Set("hits", "1");
        var loop = new StepNode
        {
            Kind = StepKinds.Loop,
            LoopCount = 2,
            LoopIntervalMs = 0,
            Children = { fail, s },
        };
        var task = new RecordingTask { Name = "循环内继续", FailureContinue = true, Steps = { loop } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        // 循环体序列同一吸收通道：失败轮内失败步跳过、后续子步仍跑；循环跑满轮数后收尾记失败
        Assert.Equal(RecTaskRunState.Failed, runner.Snapshot.State);
        Assert.Contains("失败继续运行", runner.Snapshot.LastError);
    }

    [Fact]
    public void ContinueMode_AllSucceed_Completes()
    {
        var task = new RecordingTask { Name = "无失败", FailureContinue = true, Steps = { Set("a", "1") } };
        var (runner, done) = RunTask(task);
        using var _ = runner;
        WaitDone(done);
        Assert.Equal(RecTaskRunState.Completed, runner.Snapshot.State);
        Assert.Equal("1", runner.Variables["a"]);
    }

    [Fact]
    public void Json_MissingField_DefaultsToAbort()
    {
        // 旧任务 JSON 无 failureContinue 字段 → 反序列化保持初始器 false（失败截止=零变化）
        var json = """{"name":"旧任务","steps":[]}""";
        var t = RecordingTask.FromJson(json);
        Assert.NotNull(t);
        Assert.False(t!.FailureContinue);
    }
}
