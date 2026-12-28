// 快速截图后台落盘队列（项C，2026-12-23）：零相位差链路的"后台段"调度器。
// ExecuteScreenshot 快速模式经 CaptureWindowFrame 内联取帧后 Enqueue 即返回——验黑+PNG 编码+写盘
// （实测 30-45ms/张）不占采集周期；单工作线程串行 PersistFrame（帧归它处置，失败写 SHOT 日志）。
// 任务终态 FlushAll 冲刷余量（完成/失败/停止三条出口都不丢帧；超时未清空时工作线程继续处理）。
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;

namespace UiTreeMonitor.Core.Uia;

public static class ShotPersister
{
    private static readonly object _gate = new();
    private static readonly Queue<ScreenCapture.CaptureFrame> _queue = new();
    private static Thread? _worker;
    private static readonly AutoResetEvent _signal = new(false);
    private static long _pending; // 队列中+处理中帧数（FlushAll 退出条件）
    /// <summary>逐帧落盘结果（文件路径 → 是否成功）：聚合变量 {ok} 的"保存完成"判据（20261228——
    /// 截图步骤 Ok 在入队时刻落账，保存成败要等后台段；引用侧按此表等待/判定）。进程生命周期累积，
    /// 条目=文件路径级小对象，任务量级下可忽略。</summary>
    private static readonly Dictionary<string, bool> _results = new(StringComparer.Ordinal);

    /// <summary>帧入队即返回（绝不阻塞采集线程）；首次入队惰性起工作线程。</summary>
    public static void Enqueue(ScreenCapture.CaptureFrame frame)
    {
        lock (_gate)
        {
            _queue.Enqueue(frame);
            Interlocked.Increment(ref _pending);
            if (_worker is null)
            {
                _worker = new Thread(DrainLoop) { IsBackground = true, Name = "ShotPersister" };
                _worker.Start();
            }
        }
        _signal.Set();
    }

    private static void DrainLoop()
    {
        while (true)
        {
            _signal.WaitOne();
            // WaitOne 可能被之前积压的 Set 提前唤醒，循环抽干队列再回等
            while (TryDequeue(out var frame))
            {
                var (ok, _) = ScreenCapture.PersistFrame(frame); // 成功/失败都由 PersistFrame 内部释放帧并写日志
                lock (_gate) _results[frame.File] = ok; // 结果先记账再减 pending：等待方见到条目=已终态
                Interlocked.Decrement(ref _pending);
            }
        }
    }

    private static bool TryDequeue(out ScreenCapture.CaptureFrame frame)
    {
        lock (_gate)
        {
            if (_queue.Count > 0) { frame = _queue.Dequeue(); return true; }
        }
        frame = null!;
        return false;
    }

    /// <summary>任务终态冲刷：轮询等待队列清空。true=已全部落盘；false=超时（未落盘帧由工作线程继续处理，不丢）。</summary>
    public static bool FlushAll(TimeSpan timeout)
    {
        _signal.Set();
        var deadline = DateTime.UtcNow + timeout;
        while (Interlocked.Read(ref _pending) > 0 && DateTime.UtcNow < deadline)
            Thread.Sleep(20);
        return Interlocked.Read(ref _pending) == 0;
    }

    /// <summary>等待指定帧全部落盘并回是否都成功（聚合 {ok} 的"截图保存完成"判据，20261228）。
    /// Persisted=false=超时仍有帧未出结果（按失败口径由调用方 fail-closed）；Ok 只在全部出结果后有意义。
    /// 从未入过队（慢速同步落盘路线）的文件不在此表——调用方只应传入 Enqueue 过的文件。</summary>
    public static (bool Persisted, bool Ok) WaitForFiles(IReadOnlyCollection<string> files, TimeSpan timeout)
    {
        if (files.Count == 0) return (true, true);
        _signal.Set();
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            bool allDone; bool allOk;
            lock (_gate)
            {
                allDone = files.All(f => _results.ContainsKey(f));
                allOk = allDone && files.All(f => _results[f]);
            }
            if (allDone) return (true, allOk);
            if (DateTime.UtcNow >= deadline) return (false, false);
            Thread.Sleep(15);
        }
    }
}
