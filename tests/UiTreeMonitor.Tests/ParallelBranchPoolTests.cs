using System;
using System.Collections.Generic;
using System.Threading;
using UiTreeMonitor.Core.Tasks;
using Xunit;

/// <summary>并行分支槽位线程池契约（L2 改版 2026-12-24）：
/// ①同槽位跨 RunAll 恒在同一条长寿 STA 线程执行（WGC/COM 会话线程亲和的载体——
/// 旧实现每轮 new Thread 使子步骤 avg 0.61→3.07ms 丢 ~70 帧，且短命子 STA 建的
/// WGC 会话 ≤30ms 被判死、每轮重建 24ms 崩到 184/5000）；
/// ②RunAll 等全部分支结束才返回（与旧 Thread.Join 语义一致）；
/// ③分支异常分类上交（取消/失败），异常不杀死工作线程。</summary>
public class ParallelBranchPoolTests
{
    private static readonly CancellationTokenSource Cts = new();

    [Fact]
    public void RunAll_AllBranchesRun_AllSucceed()
    {
        using var pool = new ParallelBranchPool(Cts.Token, "t");
        var ran = new bool[3];
        var outcomes = pool.RunAll(new List<Action>
        {
            () => ran[0] = true,
            () => ran[1] = true,
            () => ran[2] = true,
        });

        Assert.All(ran, r => Assert.True(r));
        Assert.All(outcomes, o => Assert.Equal(ParallelBranchPool.BranchStatus.Succeeded, o.Status));
    }

    [Fact]
    public void RunAll_SameSlotReusesSameThreadAcrossCalls()
    {
        using var pool = new ParallelBranchPool(Cts.Token, "t");
        var ids1 = new int[2];
        var ids2 = new int[2];
        pool.RunAll(new List<Action> { () => ids1[0] = Thread.CurrentThread.ManagedThreadId,
                                       () => ids1[1] = Thread.CurrentThread.ManagedThreadId });
        pool.RunAll(new List<Action> { () => ids2[0] = Thread.CurrentThread.ManagedThreadId,
                                       () => ids2[1] = Thread.CurrentThread.ManagedThreadId });

        Assert.Equal(ids1[0], ids2[0]); // 槽位 0 恒同线程
        Assert.Equal(ids1[1], ids2[1]); // 槽位 1 恒同线程
    }

    [Fact]
    public void RunAll_SlotThreadsAreSta()
    {
        using var pool = new ParallelBranchPool(Cts.Token, "t");
        var apartments = new ApartmentState[2];
        pool.RunAll(new List<Action> { () => apartments[0] = Thread.CurrentThread.GetApartmentState(),
                                       () => apartments[1] = Thread.CurrentThread.GetApartmentState() });

        Assert.Equal(ApartmentState.STA, apartments[0]); // UIA COM + PatternActionRunner 要求 STA
        Assert.Equal(ApartmentState.STA, apartments[1]);
    }

    [Fact]
    public void RunAll_WaitsForSlowestBranchBeforeReturning()
    {
        using var pool = new ParallelBranchPool(Cts.Token, "t");
        var slowDone = false;
        pool.RunAll(new List<Action>
        {
            () => { Thread.Sleep(300); slowDone = true; },
            () => { },
        });

        Assert.True(slowDone); // 全部结束才继续（旧 Join 语义）
    }

    [Fact]
    public void RunAll_BranchException_MappedToFailedWithMessage()
    {
        using var pool = new ParallelBranchPool(Cts.Token, "t");
        var outcomes = pool.RunAll(new List<Action>
        {
            () => throw new InvalidOperationException("boom"),
            () => { },
        });

        Assert.Equal(ParallelBranchPool.BranchStatus.Failed, outcomes[0].Status);
        Assert.Contains("boom", outcomes[0].Error);
        Assert.Equal(ParallelBranchPool.BranchStatus.Succeeded, outcomes[1].Status);
    }

    [Fact]
    public void RunAll_BranchCancel_MappedToCancelled()
    {
        using var pool = new ParallelBranchPool(Cts.Token, "t");
        var outcomes = pool.RunAll(new List<Action>
        {
            () => throw new OperationCanceledException(),
            () => { },
        });

        Assert.Equal(ParallelBranchPool.BranchStatus.Cancelled, outcomes[0].Status);
    }

    [Fact]
    public void RunAll_ExceptionDoesNotKillWorker_NextCallStillWorks()
    {
        using var pool = new ParallelBranchPool(Cts.Token, "t");
        pool.RunAll(new List<Action> { () => throw new InvalidOperationException("first") });
        var ran = false;
        var outcomes = pool.RunAll(new List<Action> { () => ran = true });

        Assert.True(ran); // 工作线程存活
        Assert.Equal(ParallelBranchPool.BranchStatus.Succeeded, outcomes[0].Status);
    }

    [Fact]
    public void Dispose_JoinsWorkers_PoolStillGrowableFresh()
    {
        var pool = new ParallelBranchPool(Cts.Token, "t");
        var ids = new int[2];
        pool.RunAll(new List<Action> { () => ids[0] = 1, () => ids[1] = 2 });
        pool.Dispose(); // 完成后回收工作线程，不挂不抛

        using var fresh = new ParallelBranchPool(Cts.Token, "t2");
        var outcomes = fresh.RunAll(new List<Action> { () => { } });
        Assert.Equal(ParallelBranchPool.BranchStatus.Succeeded, outcomes[0].Status);
    }
}
