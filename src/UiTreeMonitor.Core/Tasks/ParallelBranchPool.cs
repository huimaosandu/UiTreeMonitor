using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace UiTreeMonitor.Core.Tasks;

/// <summary>并行分支槽位线程池（L2 改版 2026-12-24）：每个槽位一条长寿 STA 工作线程。
/// 契约：①同槽位跨 RunAll 恒在同一条线程执行（WGC/COM 会话线程亲和的载体——旧实现每轮
/// new Thread+STA COM 初始化使子步骤 avg 0.61→3.07ms，5ms 档丢 ~70 帧；且短命子 STA 线程建的
/// WGC 会话 ≤30ms 即被 item.Closed 判死，每轮重建 24ms 崩到 184/5000）；②RunAll 等全部分支
/// 结束才返回（与旧 Thread.Join 语义一致）；③分支异常分类上交（取消/失败），不杀死工作线程；
/// ④StepSignalException 等任务级信号由调用方凭 Exception 自行分类（池子不认识任务语义）。</summary>
public sealed class ParallelBranchPool : IDisposable
{
    public enum BranchStatus { Succeeded, Cancelled, Failed }

    public sealed class Outcome
    {
        public BranchStatus Status { get; init; }
        public string? Error { get; init; }
        public Exception? Exception { get; init; } // 调用方分类任务级信号（如「停止任务」）
    }

    private sealed class Job
    {
        public Action? Work;
        public Outcome Outcome = SucceededOutcome;
        public readonly ManualResetEventSlim Done = new(false);
        public static readonly Outcome SucceededOutcome = new() { Status = BranchStatus.Succeeded };
    }

    private sealed class Slot
    {
        public readonly BlockingCollection<Job> Queue = new();
        public readonly Thread Thread;

        public Slot(int index, string poolName)
        {
            Thread = new Thread(WorkLoop)
            {
                IsBackground = true,
                Name = $"{poolName}:slot[{index + 1}]",
            };
            Thread.SetApartmentState(ApartmentState.STA); // UIA COM + PatternActionRunner 要求 STA
        }

        private void WorkLoop()
        {
            // CompleteAdding 后枚举结束=线程退出；分支异常不杀死线程（下一班照跑）
            foreach (var job in Queue.GetConsumingEnumerable())
            {                try
                {
                    job.Work();
                }
                catch (OperationCanceledException)
                {
                    job.Outcome = new Outcome { Status = BranchStatus.Cancelled };
                }
                catch (Exception ex)
                {
                    job.Outcome = new Outcome { Status = BranchStatus.Failed, Error = ex.Message, Exception = ex };
                }
                finally
                {
                    job.Done.Set();
                }
            }
        }
    }

    private readonly List<Slot> _slots = new();
    private readonly CancellationToken _cancellation;
    private readonly string _poolName;

    public ParallelBranchPool(CancellationToken cancellation, string poolName)
    {
        _cancellation = cancellation;
        _poolName = poolName;
    }

    /// <summary>派发 branches[i] → 槽位 i（同槽恒同线程），等全部分支结束才返回。</summary>
    public Outcome[] RunAll(IReadOnlyList<Action> branches)
    {
        EnsureSlots(branches.Count);
        var jobs = branches.Select(_ => new Job()).ToArray();
        for (var i = 0; i < branches.Count; i++)
        {
            var job = jobs[i];
            var slotIndex = i; // for 循环变量是共享的——lambda 必须捕获槽位副本
            job.Work = () =>
            {
                if (_cancellation.IsCancellationRequested)
                    _cancellation.ThrowIfCancellationRequested(); // 轮间取消：分支尚未开工即按取消记账
                branches[slotIndex]();
            };
            _slots[i].Queue.Add(job);
        }
        // 逐句柄等待（不能用 WaitAll：本方法跑在回放 STA 线程上，多句柄等待语义不可靠）；
        // 与旧 Thread.Join 语义等价：全部分支结束才继续
        foreach (var job in jobs) job.Done.Wait();
        return jobs.Select(j => j.Outcome).ToArray();
    }

    private void EnsureSlots(int width)
    {
        while (_slots.Count < width)
            lock (_slots) _slots.Add(StartSlot(_slots.Count));
    }

    private Slot StartSlot(int index)
    {
        var slot = new Slot(index, _poolName);
        slot.Thread.Start();
        return slot;
    }

    public void Dispose()
    {
        lock (_slots)
        {
            foreach (var slot in _slots)
            {
                slot.Queue.CompleteAdding();
                if (!slot.Thread.Join(2000))
                    AppLog.Write("TASK", $"ParallelBranchPool: 槽位线程 {slot.Thread.Name} 2s 未退出（分支可能卡在无令牌检查点的调用里），不阻断回收");
            }
            _slots.Clear();
        }
    }
}
