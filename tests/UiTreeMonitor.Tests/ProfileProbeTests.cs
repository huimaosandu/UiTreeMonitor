// E5 埋点探针契约测试（2026-12-24 亚毫秒段位改造）：
//   · AddMs(double) 亚毫秒样本进汇总（旧 long 版整毫秒会把 0.x ms 全吞成 0——10ms 档拆解必需）
//   · Add(long) 旧调用点兼容（同一聚合通道）
//   · 尖峰(≥SpikeMs)计数进 Summary（即时行写盘不在此测）
//   · Reset 清零隔离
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
}
