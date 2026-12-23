// 20261223 项2 回归：HTML 报告采样周期统计——相邻时间戳差分的 最小/平均/最大（乱序输入稳健）。
using System;
using System.Collections.Generic;
using UiTreeMonitor.Core.Tasks;
using Xunit;

public class MonitorReportStatsTests
{
    private static MonitorStepSample S(double msOffset) =>
        new(new DateTime(2026, 12, 23, 11, 0, 0).AddMilliseconds(msOffset), "value", new[] { "1" });

    [Fact]
    public void PeriodStats_ComputesMinMaxAvg()
    {
        // 差分 50 / 125-50=75 → min 50 / max 75 / avg 62.5
        var st = MonitorDataExport.PeriodStatsOf(new List<MonitorStepSample> { S(0), S(50), S(125) });
        Assert.NotNull(st);
        Assert.Equal(2, st!.Gaps);
        Assert.Equal(50, st.MinMs, 1);
        Assert.Equal(75, st.MaxMs, 1);
        Assert.Equal(62.5, st.AvgMs, 1);
    }

    [Fact]
    public void PeriodStats_LessThanTwoSamples_ReturnsNull()
    {
        Assert.Null(MonitorDataExport.PeriodStatsOf(new List<MonitorStepSample>()));
        Assert.Null(MonitorDataExport.PeriodStatsOf(new List<MonitorStepSample> { S(0) }));
    }

    [Fact]
    public void PeriodStats_UnorderedInput_SortedByTimestamp()
    {
        // 乱序输入按时间排序后差分：50/50 → 恒定周期
        var st = MonitorDataExport.PeriodStatsOf(new List<MonitorStepSample> { S(100), S(0), S(50) })!;
        Assert.Equal(2, st.Gaps);
        Assert.Equal(50, st.MinMs, 1);
        Assert.Equal(50, st.MaxMs, 1);
        Assert.Equal(50, st.AvgMs, 1);
    }

    [Fact]
    public void PeriodStatsText_FormatsMinMaxAvg()
    {
        var text = MonitorDataExport.PeriodStatsText(new List<MonitorStepSample> { S(0), S(50), S(125) });
        Assert.Contains("最小 50", text);
        Assert.Contains("平均 62.5", text);
        Assert.Contains("最大 75", text);
        Assert.Equal("", MonitorDataExport.PeriodStatsText(new List<MonitorStepSample> { S(0) }));
    }
}
