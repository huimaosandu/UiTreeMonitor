using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

/// <summary>并行组步骤契约：模型（Clone/JSON/显示）+ Runner 执行（并发性、失败聚合、取消）。
/// 并发契约：子步骤各自 STA 线程同时执行，全部结束才继续；任一失败=组失败（聚合错误）。</summary>
public class ParallelStepTests
{
    private static StepNode MakeDelay(int ms) => new() { Kind = StepKinds.Delay, DelayMs = ms };

    private static StepNode MakeParallel(params StepNode[] children)
    {
        var node = new StepNode { Kind = StepKinds.Parallel };
        node.Children.AddRange(children);
        return node;
    }

    /// <summary>同步等待回放到终态（Runner 跑在后台 STA 线程）。</summary>
    private static TaskRunSnapshot RunToTerminal(RecordingTaskRunner runner)
    {
        var deadline = DateTime.Now.AddSeconds(10);
        runner.Start();
        while (runner.Snapshot.State is RecTaskRunState.Pending or RecTaskRunState.Running
               or RecTaskRunState.WaitingTrigger or RecTaskRunState.WaitingTimer)
        {
            if (DateTime.Now > deadline) throw new TimeoutException("回放 10 秒未到终态");
            Thread.Sleep(20);
        }
        return runner.Snapshot;
    }

    // ==== 模型契约 ====

    [Fact]
    public void Clone_Parallel_DeepCopiesChildren()
    {
        var node = MakeParallel(MakeDelay(100), MakeDelay(200));
        var copy = node.Clone();

        Assert.Equal(StepKinds.Parallel, copy.Kind);
        Assert.Equal(2, copy.Children.Count);
        Assert.NotSame(node.Children[0], copy.Children[0]); // 子步骤深拷贝（改副本不污染原树）
        Assert.Equal(100, copy.Children[0].DelayMs);
        Assert.Equal(200, copy.Children[1].DelayMs);
    }

    [Fact]
    public void JsonRoundTrip_Parallel_PreservesChildren()
    {
        var task = new RecordingTask
        {
            Name = "含并行组的任务",
            Steps = new List<StepNode> { MakeParallel(MakeDelay(100), MakeDelay(200)) },
        };
        var loaded = RecordingTask.FromJson(task.ToJson());

        Assert.NotNull(loaded);
        var node = Assert.Single(loaded!.Steps);
        Assert.Equal(StepKinds.Parallel, node.Kind);
        Assert.Equal(2, node.Children.Count);
        Assert.Equal(100, node.Children[0].DelayMs);
    }

    [Fact]
    public void DisplayText_Parallel_DescribesChildCount()
    {
        Assert.Contains("并行组", MakeParallel(MakeDelay(1)).DisplayText);
        Assert.Contains("1 个子步骤", MakeParallel(MakeDelay(1)).DisplayText);
        Assert.Contains("同时执行", MakeParallel(MakeDelay(1)).DisplayText);
    }

    // ==== Runner 执行契约 ====

    [Fact]
    public void Runner_Parallel_ChildrenRunConcurrently()
    {
        // 两个 800ms 延时并发跑：总耗时≈800ms；串行实现会是 ≥1600ms（留 400ms 调度余量断言）
        var node = MakeParallel(MakeDelay(800), MakeDelay(800));
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "并发性", Steps = new List<StepNode> { node } },
            _ => null);
        var sw = Stopwatch.StartNew();
        var snap = RunToTerminal(runner);
        sw.Stop();

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.True(sw.ElapsedMilliseconds < 1400,
            $"并行组耗时 {sw.ElapsedMilliseconds}ms——接近串行(1600ms+)说明子步骤没有并发执行");
        Assert.Contains("并行组完成", node.RunResult);
    }

    [Fact]
    public void Runner_Parallel_AllChildrenFinishBeforeGroupFails()
    {
        // 一个失败子步骤 + 一个 300ms 慢子步骤：失败不中断兄弟，等全部跑完才聚合失败
        var slow = MakeDelay(300);
        var bad = new StepNode { Kind = StepKinds.Calc, VarName = "x", CalcExpression = "" }; // 未配置表达式=该步失败
        var node = MakeParallel(slow, bad);
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "失败聚合", Steps = new List<StepNode> { node } },
            _ => null);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("并行组 1/2 个子步骤失败", snap.LastError);
        Assert.Contains("未配置表达式", snap.LastError);
        Assert.Equal("延时完成", slow.RunResult); // 失败没有中断兄弟步骤：慢子步骤跑完并记账
    }

    [Fact]
    public void Runner_Parallel_CancelStopsGroup()
    {
        var node = MakeParallel(MakeDelay(5_000), MakeDelay(5_000));
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "取消", Steps = new List<StepNode> { node } },
            _ => null);
        runner.Start();
        Thread.Sleep(300); // 让子线程进入延时等待
        runner.Stop();
        var deadline = DateTime.Now.AddSeconds(5);
        while (runner.Snapshot.State is RecTaskRunState.Pending or RecTaskRunState.Running)
        {
            if (DateTime.Now > deadline) throw new TimeoutException("停止后 5 秒未到终态");
            Thread.Sleep(20);
        }

        Assert.Equal(RecTaskRunState.Cancelled, runner.Snapshot.State);
    }

    [Fact]
    public void Runner_Parallel_EmptyGroupSkipsWithoutFailure()
    {
        var node = MakeParallel(); // 无子步骤（或全禁用）=跳过不是失败
        node.Children.Add(new StepNode { Kind = StepKinds.Delay, DelayMs = 100, IsEnabled = false });
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "空并行组", Steps = new List<StepNode> { node } },
            _ => null);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Contains("跳过", node.RunResult);
    }

    [Fact]
    public void Runner_Parallel_NestedInLoop_RunsEveryRound()
    {
        // 循环 ×2 内嵌并行组（每轮两个 100ms 延时并发）：循环正常滚两轮
        var group = MakeParallel(MakeDelay(100), MakeDelay(100));
        var loop = new StepNode { Kind = StepKinds.Loop, LoopCount = 2, LoopIntervalMs = 0 };
        loop.Children.Add(group);
        var runner = new RecordingTaskRunner(
            new RecordingTask { Name = "循环嵌套并行组", Steps = new List<StepNode> { loop } },
            _ => null);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Contains("2 轮", loop.RunResult);
        Assert.Contains("并行组完成", group.RunResult);
    }
}
