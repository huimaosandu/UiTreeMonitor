// 高速循环确认 + 实时日志节流的契约测试（2026-12-25）：
//   · TaskLoopChecks.FastestLoopIntervalMs：两启动入口（面板回放/右键热键启动）共用的
//     <10ms 循环检测——20261224 locatedResolver 漏传教训：入口各自实现=修复不沿共享契约落地
//   · RunLogBuffer：任意线程 Push、UI 定时器批量 Drain（5ms 档逐行刷 UI=步骤标注饿死，
//     20261225 实测：日志栏开时回放中 UIA 读树 159→561ms、界面卡住但任务能跑完）
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using Xunit;

public class TaskLoopChecksTests
{
    private static StepNode Loop(int intervalMs, bool enabled = true, params StepNode[] children) => new()
    {
        Kind = StepKinds.Loop,
        IsEnabled = enabled,
        LoopIntervalMs = intervalMs,
        Children = [.. children],
    };

    [Fact]
    public void LoopBelow10ms_ReturnsInterval()
    {
        var task = new RecordingTask { Steps = { Loop(5) } };
        Assert.Equal(5, TaskLoopChecks.FastestLoopIntervalMs(task));
    }

    [Fact]
    public void LoopIntervalZero_CountsAsFast() // 0=不补睡连拍，比 5ms 更凶，同样要确认
    {
        var task = new RecordingTask { Steps = { Loop(0) } };
        Assert.Equal(0, TaskLoopChecks.FastestLoopIntervalMs(task));
    }

    [Fact]
    public void LoopAtOrAbove10ms_ReturnsNull()
    {
        var task = new RecordingTask { Steps = { Loop(10), Loop(500) } };
        Assert.Null(TaskLoopChecks.FastestLoopIntervalMs(task));
    }

    [Fact]
    public void DisabledLoop_Ignored()
    {
        var task = new RecordingTask { Steps = { Loop(5, enabled: false) } };
        Assert.Null(TaskLoopChecks.FastestLoopIntervalMs(task));
    }

    [Fact]
    public void NestedLoop_FoundRecursively()
    {
        var task = new RecordingTask { Steps = { Loop(500, children: Loop(3)) } };
        Assert.Equal(3, TaskLoopChecks.FastestLoopIntervalMs(task));
    }

    [Fact]
    public void NoLoop_ReturnsNull()
    {
        var task = new RecordingTask { Steps = { new StepNode { Kind = StepKinds.Screenshot } } };
        Assert.Null(TaskLoopChecks.FastestLoopIntervalMs(task));
    }

    [Fact]
    public void MultipleLoops_ReturnsMinimum()
    {
        var task = new RecordingTask { Steps = { Loop(8), Loop(3) } };
        Assert.Equal(3, TaskLoopChecks.FastestLoopIntervalMs(task));
    }
}

public class RunLogBufferTests
{
    [Fact]
    public void Drain_JoinsPendingLines_InOrder_AndClears()
    {
        var b = new RunLogBuffer();
        b.Push("a\n");
        b.Push("b\n");
        Assert.Equal("a\nb\n", b.Drain());
        Assert.Equal(string.Empty, b.Drain()); // 取走即空
    }

    [Fact]
    public void Drain_EmptyBuffer_ReturnsEmptyString()
    {
        Assert.Equal(string.Empty, new RunLogBuffer().Drain());
    }

    [Fact]
    public void Push_FromMultipleThreads_NoLoss()
    {
        var b = new RunLogBuffer();
        Parallel.For(0, 4, _ => { for (var i = 0; i < 1000; i++) b.Push("x\n"); });
        var lines = b.Drain().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(4000, lines.Length); // AppLog 多线程写（回放/后台落盘/并行分支），一行不能丢
    }
}
