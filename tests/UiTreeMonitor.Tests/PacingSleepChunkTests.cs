using System;
using UiTreeMonitor.Core.Tasks;
using Xunit;

/// <summary>回放节拍补睡参数契约（SleepChunkMs）：恒在 [0,200]，永不为负。
/// 背景=20261224 冻结事故：DateTime 粗粒度时钟跳变让"距 deadline 的剩余毫秒"变负，
/// 旧实现 Math.Min(200, (int)x) 放行 -1 → Thread.Sleep(-1)=无限睡眠（Timeout.Infinite），
/// 回放线程冻死、协作取消（Stop→cts.Cancel）的检查点永不可达，"停止中…"只能杀进程。</summary>
public class PacingSleepChunkTests
{
    [Theory]
    [InlineData(-0.001)] // 时钟微跳刚跨过 deadline
    [InlineData(-1.0)]   // 现状直接映射 Thread.Sleep(-1)=无限睡眠（本次事故值）
    [InlineData(-1.7)]   // (int) 截断后恰为 -1 的来源区间 (-2,-1]
    [InlineData(-2.0)]   // 现状会抛 ArgumentOutOfRangeException
    [InlineData(-12.0)]  // 粗时钟一次跳一整格（~15.6ms 档）的量级
    public void SleepChunk_ClockJumpPastDeadline_ClampsToZero(double remainMs)
    {
        var chunk = RecordingTaskRunner.SleepChunkMs(remainMs);
        Assert.InRange(chunk, 0, 200);
    }

    [Theory]
    [InlineData(0.0)]
    [InlineData(1.5)]    // 5ms 档 coarse 睡的典型量级
    [InlineData(3.4)]
    [InlineData(200.0)]
    [InlineData(5000.0)] // 超上限截到 200
    public void SleepChunk_NormalRange_PassesThroughClampedTo200(double remainMs)
    {
        var chunk = RecordingTaskRunner.SleepChunkMs(remainMs);
        Assert.InRange(chunk, 0, 200);
        Assert.Equal(Math.Min(200, Math.Max(0, (int)remainMs)), chunk);
    }
}
