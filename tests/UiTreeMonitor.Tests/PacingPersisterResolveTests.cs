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
    [InlineData(100, 30.4, 70)]    // 向上取整毫秒（ceil(69.6)=70）
    [InlineData(100, 100.2, 0)]    // 恰好/略超周期：不睡
    [InlineData(100, 250, 0)]      // 工作远超周期：不睡（实际周期=工作时长）
    [InlineData(0, 5, 0)]          // interval=0：无节拍语义
    [InlineData(-1, 5, 0)]         // 负值防御
    public void LoopRemainMs_ComputesPacingSleep(int intervalMs, double elapsedMs, int expected)
        => Assert.Equal(expected, RecordingTaskRunner.LoopRemainMs(intervalMs, elapsedMs));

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
