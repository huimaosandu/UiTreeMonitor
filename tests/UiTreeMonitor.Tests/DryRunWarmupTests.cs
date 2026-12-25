// 循环首拍 dry-run 预拍的契约测试（2026-12-25，取代 2026-12-24 定向预热 WarmupLoopLocates）：
// 计时墙钟前对循环扁平化子步骤里的读类步骤（监控/截图/读值）真实执行一遍、产物全丢弃——
// 首拍一次性成本（元素包装冷启动 ~95ms、WGC 建会话 ~77ms、读路径 JIT）挪出循环时长窗口。
// 20261225 实测（logs/20261225_090353.log）：定向预热漏并行分支内的监控步，10ms 档首跑 496/500、次轮 500/500。
using System;
using System.Collections.Generic;
using System.Threading;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using UiTreeMonitor.Core.Uia;
using Xunit;

public class DryRunWarmupTests
{
    private static RecordingTask LoopTask(string name, int count, int intervalMs, params StepNode[] children) => new()
    {
        Name = name,
        Steps = new List<StepNode>
        {
            new()
            {
                Kind = StepKinds.Loop,
                LoopEndMode = LoopEndModes.Count,
                LoopCount = count,
                LoopIntervalMs = intervalMs,
                Children = new List<StepNode>(children),
            },
        },
    };

    /// <summary>同步等待回放到终态（Runner 跑在后台 STA 线程）。</summary>
    private static TaskRunSnapshot RunToTerminal(RecordingTaskRunner runner)
    {
        var deadline = DateTime.Now.AddSeconds(15);
        runner.Start();
        while (runner.Snapshot.State is RecTaskRunState.Pending or RecTaskRunState.Running
               or RecTaskRunState.WaitingTrigger or RecTaskRunState.WaitingTimer)
        {
            if (DateTime.Now > deadline) throw new TimeoutException("回放 15 秒未到终态");
            Thread.Sleep(20);
        }
        return runner.Snapshot;
    }

    [Fact]
    public void Runner_Loop_DryRunProbeSegmentPresent()
    {
        // 预拍 hook 在：跑完一个循环任务，埋点汇总里必须有 循环.预拍 段——
        // 没有它 = 预热被拆掉，冷进程首跑丢拍回归（20261225 实测 496/500）
        var runner = new RecordingTaskRunner(
            LoopTask("预拍埋点", 1, 0, new StepNode { Kind = StepKinds.Delay, DelayMs = 1 }),
            _ => null);
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Contains("循环.预拍", ProfileProbe.Summary());
    }

    [Fact]
    public void Runner_Loop_DryRun_TaskStillCompletesAndCountsRounds()
    {
        // 预拍不打扰正常回放：真拍照常读值/写变量/计轮（预拍绝不覆盖或干扰真拍产物）
        var node = new StepNode
        {
            Kind = StepKinds.Monitor,
            Monitor = new MonitorStepSpec { ElementSpec = "spec", ElementName = "深度", Property = "IsEnabled" },
            VarName = "v",
        };
        var runner = new RecordingTaskRunner(
            LoopTask("预拍不打扰回放", 3, 0, node),
            _ => new A11yElement());

        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["v"]); // fake 元素 IsEnabled=false 可直读，真拍写值不变
        Assert.Equal("3", runner.Variables["loopRounds"]);
    }

    [Fact]
    public void Runner_Loop_DryRun_ScreenshotRealFailureStillFails()
    {
        // 预拍 best-effort：dry 截图失败静默跳过；真拍失败照旧 fail-closed（预拍绝不把失败洗成成功）
        var shot = new StepNode
        {
            Kind = StepKinds.Screenshot,
            ScreenshotSpec = "spec",
            ScreenshotName = "目标",
            ScreenshotDir = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "dryrun-tests"),
        };
        var runner = new RecordingTaskRunner(
            LoopTask("截图真拍失败", 1, 0, shot),
            _ => new A11yElement()); // fake 元素无矩形 → 真拍在元素矩形判定处失败

        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("截图", snap.LastError);
    }

    [Fact]
    public void Runner_Loop_DryRun_ParallelGroupWarmedOnPoolThreads()
    {
        // 并行组预拍下沉池线程（2026-12-25 补）：loop > parallel(监控,监控)——dry 经 ParallelBranchPool
        // 派发到槽位 STA 线程真建池（线程创建/COM 初始化出墙钟），真拍照常完成且计轮正确。
        var monitor = new StepNode
        {
            Kind = StepKinds.Monitor,
            Monitor = new MonitorStepSpec { ElementSpec = "spec", ElementName = "深度", Property = "IsEnabled" },
            VarName = "v",
        };
        static StepNode Variant(StepNode src, string varName) { var copy = src.Clone(); copy.VarName = varName; return copy; }
        var group = new StepNode
        {
            Kind = StepKinds.Parallel,
            Children = new List<StepNode>
            {
                Variant(monitor, "v1"),
                Variant(monitor, "v2"),
            },
        };
        var runner = new RecordingTaskRunner(
            LoopTask("并行组预拍下沉池", 3, 0, group),
            _ => new A11yElement());

        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["v1"]); // 两分支真拍各写各的变量
        Assert.Equal("False", runner.Variables["v2"]);
        Assert.Equal("3", runner.Variables["loopRounds"]);
    }
}
