// E5 埋点探针契约测试（2026-12-24 亚毫秒段位改造）：
//   · AddMs(double) 亚毫秒样本进汇总（旧 long 版整毫秒会把 0.x ms 全吞成 0——10ms 档拆解必需）
//   · Add(long) 旧调用点兼容（同一聚合通道）
//   · 尖峰(≥SpikeMs)计数进 Summary（即时行写盘不在此测）
//   · Reset 清零隔离
//   · 按拍捕获（2026-12-24 尖峰解剖）：武装后 AddMs 留明细、收拍出文案、取走即清空
using System;
using UiTreeMonitor.Core.Uia;
using Xunit;

public class ProfileProbeTests : IDisposable
{
    public void Dispose() => ProfileProbe.Reset(); // 静态全局：测试后清场，不污染其他测试

    [Fact]
    public void AddMs_SubMillisecond_SurvivesSummary()
    {
        ProfileProbe.Reset();
        ProfileProbe.AddMs("循环.子步骤", 0.3);
        ProfileProbe.AddMs("循环.子步骤", 0.5);
        var summary = ProfileProbe.Summary();
        Assert.Contains("循环.子步骤", summary);
        Assert.Contains("n=2", summary);
        Assert.Contains("avg=0.40ms", summary); // 旧 long 存储会得 avg=0.0ms
    }

    [Fact]
    public void Add_LongMs_StillAggregates()
    {
        ProfileProbe.Reset();
        ProfileProbe.Add("监控.定位+读值", 2);
        ProfileProbe.Add("监控.定位+读值", 4);
        var summary = ProfileProbe.Summary();
        Assert.Contains("监控.定位+读值: n=2 avg=3.00ms", summary);
        Assert.Contains("p95=4.0ms", summary);
    }

    [Fact]
    public void Measure_VoidOverload_RecordsSample_AndPropagatesException()
    {
        ProfileProbe.Reset();
        ProfileProbe.Measure("并行.分支体", () => Thread.Sleep(2)); // 正常路径：记进段
        Assert.Throws<InvalidOperationException>(() =>
            ProfileProbe.Measure("并行.分支体", () => throw new InvalidOperationException())); // 异常也记账（finally）
        var summary = ProfileProbe.Summary();
        Assert.Contains("并行.分支体: n=2", summary); // 异常样本不丢
    }

    [Fact]
    public void Spike_AtOrAboveThreshold_CountedInSummary()
    {
        ProfileProbe.Reset();
        ProfileProbe.AddMs("尖峰段", 60);
        ProfileProbe.AddMs("尖峰段", 0.2);
        Assert.Contains("尖峰1", ProfileProbe.Summary()); // SpikeMs=50：60 计、0.2 不计
    }

    [Fact]
    public void Reset_ClearsAllSegments()
    {
        ProfileProbe.Reset();
        ProfileProbe.AddMs("任一段", 1.5);
        ProfileProbe.Reset();
        Assert.Equal(string.Empty, ProfileProbe.Summary());
    }

    [Fact]
    public void Capture_UnarmedAdd_DumpsNull()
    {
        ProfileProbe.Reset();
        ProfileProbe.AddMs("无捕获段", 1.0);
        Assert.Null(ProfileProbe.CaptureStopAndDump()); // 未武装：不捕获、不出明细
    }

    [Fact]
    public void Capture_ArmedAdd_DumpHasSegmentAndValue_ThenClears()
    {
        ProfileProbe.Reset();
        ProfileProbe.CaptureStart();
        ProfileProbe.AddMs("截图.建目录", 0.5);
        ProfileProbe.AddMs("截图.取窗矩形", 44.0);
        var dump = ProfileProbe.CaptureStopAndDump();
        Assert.NotNull(dump);
        Assert.Contains("截图.建目录=0.5", dump);
        Assert.Contains("截图.取窗矩形=44.0", dump);
        Assert.Null(ProfileProbe.CaptureStopAndDump()); // 取走即清空（防串拍）
    }

    [Fact]
    public void Capture_BoundedList_DoesNotGrowUnbounded()
    {
        ProfileProbe.Reset();
        ProfileProbe.CaptureStart();
        for (var k = 0; k < 200; k++) ProfileProbe.AddMs("挤爆段", 0.1); // 远超 CaptureCap=48
        var dump = ProfileProbe.CaptureStopAndDump();
        Assert.NotNull(dump);
        Assert.True(dump!.Length < 2000, $"明细被截断在容量内（len={dump.Length}）");
    }

    [Fact]
    public void SpikeRuler_PositiveDuration_AfterWarmup()
    {
        UiTreeMonitor.Core.Tasks.RecordingTaskRunner.MeasureSpikeRulerMs(); // 预热 JIT，防首跑抖动
        var ms = UiTreeMonitor.Core.Tasks.RecordingTaskRunner.MeasureSpikeRulerMs();
        Assert.True(ms > 0, "标尺必有正耗时");
        Assert.True(ms < 100, $"标尺基线量级正常（实测 {ms:F1}ms，>100ms 说明测试机卡死）");
    }
}
