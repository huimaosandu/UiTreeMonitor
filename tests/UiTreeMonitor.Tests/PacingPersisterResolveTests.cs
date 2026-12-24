// 20261223 性能批（项A/B/C）回归：
// A 节拍制补睡纯函数 · B 读路径定位 TTL 缓存 · C 快速截图后台落盘队列
using System;
using System.IO;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core.Models;
using UiTreeMonitor.Core.Tasks;
using UiTreeMonitor.Core.Uia;
using Xunit;

public class PacingPersisterResolveTests
{
    // ==== 项A：节拍制补睡量 ====

    [Theory]
    [InlineData(100, 30, 70)]      // 工作未超周期：补睡 周期−已耗时
    [InlineData(100, 30.4, 69.6)]  // 亚毫秒精确（2026-12-24 从 ceil 改版：混合自旋 deadline 判定本就亚毫秒，ceil 白送 ~+0.5ms 量化误差）
    [InlineData(100, 100.2, 0)]    // 恰好/略超周期：不睡
    [InlineData(100, 250, 0)]      // 工作远超周期：不睡（实际周期=工作时长）
    [InlineData(0, 5, 0)]          // interval=0：无节拍语义
    [InlineData(-1, 5, 0)]         // 负值防御
    public void LoopRemainMs_ComputesPacingSleep(int intervalMs, double elapsedMs, double expected)
        => Assert.Equal(expected, RecordingTaskRunner.LoopRemainMs(intervalMs, elapsedMs), precision: 9);

    // ==== 循环.周期 尖峰拆账（缝探针，2026-12-24）：10ms 档 CSV 拍距偶发 max 13 但分段埋点全干净 ====

    [Fact]
    public void LoopPeriodSpikeText_SplitsPeriodIntoChildSleepResidual()
    {
        // 13ms = 子步骤 0.7 + 补睡 9.3 + 残差 3.0（残差=环间隙，抢占/GC 载体所在）
        var text = RecordingTaskRunner.LoopPeriodSpikeText(13, 10, 0.7, 9.3);
        Assert.NotNull(text);
        Assert.Contains("周期 13.0ms", text);
        Assert.Contains("子步骤 0.7", text);
        Assert.Contains("补睡 9.3", text);
        Assert.Contains("残差 3.0ms", text);
    }

    [Theory]
    [InlineData(10, 10)]      // 贴间隔：不触发
    [InlineData(11, 10)]      // 恰在阈值（间隔+1）：不触发
    [InlineData(11.1, 10)]    // 刚过阈值：触发（Stopwatch 无量化，+1ms 级真超时也拆账）
    [InlineData(51, 50)]      // 50ms 档同规则
    public void LoopPeriodSpikeText_ThresholdAtIntervalPlus1(double periodMs, int intervalMs)
        => Assert.Equal(periodMs > intervalMs + 1, RecordingTaskRunner.LoopPeriodSpikeText(periodMs, intervalMs, 0.7, 9.3) is not null);

    [Fact]
    public void LoopPeriodSpikeText_ContinueRound_ShowsNAAndExcludesChildFromResidual()
    {
        var text = RecordingTaskRunner.LoopPeriodSpikeText(13, 10, -1, 9.3);
        Assert.Contains("子步骤 n/a", text);
        Assert.Contains("残差 3.7ms", text); // childMs=-1 按 0 计入减项，不产出负残差
    }

    [Fact]
    public void LoopPeriodSpikeText_NoInterval_UsesZeroFloor()
    {
        Assert.Null(RecordingTaskRunner.LoopPeriodSpikeText(0.5, 0, 0.5, 0)); // interval≤0：地板 0+1，未超不触发
        Assert.NotNull(RecordingTaskRunner.LoopPeriodSpikeText(1.1, 0, 0.5, 0)); // 超 0+1 触发
    }

    // ==== 混合自旋尾窗（2026-12-24，方案A）：粗睡+尾段自旋贴周期 ====

    [Theory]
    [InlineData(20, 2, 18, 2)]     // 常规：粗睡 remain−尾窗，尾窗自旋
    [InlineData(1, 2, 0, 1)]       // remain≤尾窗：全自旋（不粗睡——Sleep(≤2) 粒度过冲反而更大）
    [InlineData(0.5, 2, 0, 0.5)]   // 自适应 min(尾窗, remain)
    [InlineData(8.7, 0, 8, 0)]     // 尾窗=0：退回纯 Sleep 旧行为（尾窗截断由自旋环兜底）
    [InlineData(2, 2, 0, 2)]       // remain=尾窗：纯自旋边界
    public void LoopSplitSleep_AdaptiveTail(double remainMs, double spinTailMs, int coarse, double tail)
    {
        var (coarseMs, tailMs) = RecordingTaskRunner.LoopSplitSleep(remainMs, spinTailMs);
        Assert.Equal(coarse, coarseMs);
        Assert.Equal(tail, tailMs);
    }

    [Fact]
    public void LoopPacedWait_CoarseThenSpinUntilDeadline()
    {
        // 假钟（队列供给读数，无时序抖动）：deadline=0+10=10；粗睡 8 后钟到 8 → 自旋两拍到 10 退出
        var reads = new Queue<double>(new[] { 0.0, 8.0, 8.5, 9.5, 10.0 });
        var sleepArg = -1;
        RecordingTaskRunner.LoopPacedWait(remainMs: 10, coarseSleep: ms => sleepArg = ms,
            elapsedMs: () => reads.Dequeue(), spinTailMs: 2);
        Assert.Equal(8, sleepArg); // 粗睡量 = remain − 尾窗
        Assert.Empty(reads);       // 自旋环恰在 deadline 退出（不多读）
    }

    [Fact]
    public void LoopPacedWait_PureSpinWhenRemainWithinTail()
    {
        var reads = new Queue<double>(new[] { 0.0, 0.5, 1.0 });
        var sleepArg = -1;
        RecordingTaskRunner.LoopPacedWait(remainMs: 1, coarseSleep: ms => sleepArg = ms,
            elapsedMs: () => reads.Dequeue(), spinTailMs: 2);
        Assert.Equal(-1, sleepArg); // 未粗睡
        Assert.Empty(reads);
    }

    [Fact]
    public void LoopPacedWait_RealClock_LandsOnDeadline()
    {
        // 真钟冒烟：remain 30 / 尾窗 2 → 总补睡落 [28, 35]（自旋贴 deadline，不再有 Sleep 粒度正偏差）
        var sw = System.Diagnostics.Stopwatch.StartNew();
        RecordingTaskRunner.LoopPacedWait(remainMs: 30, coarseSleep: ms => Thread.Sleep(ms),
            elapsedMs: () => sw.Elapsed.TotalMilliseconds, spinTailMs: 2);
        var slept = sw.Elapsed.TotalMilliseconds;
        Assert.InRange(slept, 28, 35);
    }

    // ==== 方案A2（2026-12-24）：循环内截图每 N 拍一张（采样与截图频率解耦） ====

    [Theory]
    [InlineData(1, 5, true)]    // N=1：每拍（默认，行为不变）
    [InlineData(3, 1, true)]    // 第 1 拍恒拍
    [InlineData(3, 3, false)]   // N=3：第 2、3 拍跳过
    [InlineData(4, 3, true)]    // 第 N+1 拍命中
    [InlineData(7, 3, true)]    // 第 2N+1 拍命中
    [InlineData(0, 5, true)]    // round<1 = 循环外顶层级：恒拍
    [InlineData(-1, 5, true)]   // 防御：异常 round 恒拍
    [InlineData(4, 0, true)]    // 防御：N≤0 按每拍
    public void ScreenshotDueThisBeat_EveryN(int round, int everyN, bool expected)
        => Assert.Equal(expected, RecordingTaskRunner.ScreenshotDueThisBeat(round, everyN));

    // ==== 循环定位预热（2026-12-24）：冷进程首拍定位 ~130ms 移出 duration 墙钟预算 ====
    [Fact]
    public void Runner_LoopWarmup_ResolvesDistinctSpecsOnce_BeforeClock()
    {
        // 预热对去重后的 spec 各调一次 resolver；轮 1 命中预热缓存不再调 → 总调用数 = distinct spec 数
        var calls = new System.Collections.Generic.List<string>();
        var spec = "spec:v3|route=structure|proc=testapp|rid=42|name=深度|type=Edit";
        var runner = new RecordingTaskRunner(
            new RecordingTask
            {
                Name = "定位预热",
                Steps = new System.Collections.Generic.List<StepNode>
                {
                    new()
                    {
                        Kind = StepKinds.Loop,
                        LoopEndMode = LoopEndModes.Count,
                        LoopCount = 2,
                        LoopIntervalMs = 0,
                        Children = new System.Collections.Generic.List<StepNode> { MakeMonitor(spec, "v1") },
                    },
                },
            },
            s => { calls.Add(s); return new A11yElement(); });
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["v1"]);
        Assert.Single(calls); // 预热 1 次，轮 1/2 全部缓存命中——首拍定位成本已移出时钟
    }

    [Fact]
    public void Runner_LoopWarmup_ResolverThrows_DoesNotFailTask()
    {
        // 预热 best-effort：resolver 抛错被静默降级，轮 1 照常真实定位（fail-closed 不变）
        var calls = 0;
        var spec = "spec:v3|route=structure|proc=testapp|rid=42|name=深度|type=Edit";
        var runner = new RecordingTaskRunner(
            new RecordingTask
            {
                Name = "预热失败",
                Steps = new System.Collections.Generic.List<StepNode>
                {
                    new()
                    {
                        Kind = StepKinds.Loop,
                        LoopEndMode = LoopEndModes.Count,
                        LoopCount = 1,
                        LoopIntervalMs = 0,
                        Children = new System.Collections.Generic.List<StepNode> { MakeMonitor(spec, "v1") },
                    },
                },
            },
            s => { calls++; if (calls == 1) throw new InvalidOperationException("预热期目标未就绪"); return new A11yElement(); });
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State); // 轮 1 重试成功，任务完成
        Assert.Equal("False", runner.Variables["v1"]);
        Assert.Equal(2, calls); // 预热(抛错) + 轮 1 全量重定位
    }

    // ==== 项B：读路径定位 TTL 缓存 ====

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

    private static StepNode MakeMonitor(string spec, string varName) => new()
    {
        Kind = StepKinds.Monitor,
        Monitor = new MonitorStepSpec { ElementSpec = spec, ElementName = "深度", Property = "IsEnabled" },
        VarName = varName,
    };

    [Fact]
    public void Runner_ReadResolveCache_SameSpecWithinTtl_ResolverCalledOnce()
    {
        // 监控→截图 相邻同元素是主用例；两步监控同 spec 等价且纯 fake 可测：
        // 第二步在 150ms TTL 内 → 复用定位结果，resolver 只被真实调用一次
        var calls = 0;
        var spec = "spec:v3|route=structure|proc=testapp|rid=42|name=深度|type=Edit";
        var runner = new RecordingTaskRunner(
            new RecordingTask
            {
                Name = "读定位缓存",
                Steps = new System.Collections.Generic.List<StepNode>
                {
                    MakeMonitor(spec, "v1"),
                    MakeMonitor(spec, "v2"),
                },
            },
            _ => { calls++; return new A11yElement(); }); // fake：IsEnabled=False 可直读
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Completed, snap.State);
        Assert.Equal("False", runner.Variables["v1"]);
        Assert.Equal("False", runner.Variables["v2"]);
        Assert.Equal(1, calls); // 第二步缓存命中（两步间隔毫秒级 << 150ms TTL）
    }

    [Fact]
    public void Runner_ReadResolveCache_FailedResolve_NotCached()
    {
        // fail-closed：解析失败不缓存——每一步都真实重试（元素出现/恢复后立即能解析到）
        var calls = 0;
        var spec = "spec:v3|route=structure|proc=testapp|rid=42|name=深度|type=Edit";
        var runner = new RecordingTaskRunner(
            new RecordingTask
            {
                Name = "失败不缓存",
                Steps = new System.Collections.Generic.List<StepNode> { MakeMonitor(spec, "v1") },
            },
            _ => { calls++; return null; }); // 恒解析失败
        var snap = RunToTerminal(runner);

        Assert.Equal(RecTaskRunState.Failed, snap.State);
        Assert.Contains("目标元素未找到", snap.LastError);
        Assert.True(calls >= 1); // 真实调用过（且下一次任务/步骤不会被空结果短路）
    }

    // ==== 项C：快速截图后台落盘队列 ====

    [Fact]
    public void ShotPersister_Enqueue_FlushAll_WritesFile()
    {
        var dir = Path.Combine(Path.GetTempPath(), "uitm-shot-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(dir); // 真实链路由 CaptureWindowFrame 内联段创建；测试直构帧须自建
            using var bmp = new System.Drawing.Bitmap(8, 8);
            using (var g = System.Drawing.Graphics.FromImage(bmp))
                g.Clear(System.Drawing.Color.White); // 非黑帧（验黑判定通过）
            ShotPersister.Enqueue(new ScreenCapture.CaptureFrame(
                (System.Drawing.Bitmap)bmp.Clone(), Path.Combine(dir, "t.png"), DateTime.Now));

            Assert.True(ShotPersister.FlushAll(TimeSpan.FromSeconds(5)));
            Assert.True(File.Exists(Path.Combine(dir, "t.png")));
        }
        finally
        {
            try { Directory.Delete(dir, recursive: true); } catch { /* 临时目录清理失败不碍事 */ }
        }
    }
}
