// 快速截图后台落盘队列（项C，2026-12-23）：零相位差链路的"后台段"调度器。
// ExecuteScreenshot 快速模式经 CaptureWindowFrame 内联取帧后 Enqueue 即返回——验黑+PNG 编码+写盘
// （实测 30-45ms/张）不占采集周期；单工作线程串行 PersistFrame（帧归它处置，失败写 SHOT 日志）。
// 任务终态 FlushAll 冲刷余量（完成/失败/停止三条出口都不丢帧；超时未清空时工作线程继续处理）。
using System;
using System.Collections.Generic;
using System.Threading;

namespace UiTreeMonitor.Core.Uia;

public static class ShotPersister
{
    private static readonly object _gate = new();
    private static readonly Queue<ScreenCapture.CaptureFrame> _queue = new();
    private static Thread? _worker;
    private static readonly AutoResetEvent _signal = new(false);
    private static long _pending; // 队列中+处理中帧数（FlushAll 退出条件）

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
                ScreenCapture.PersistFrame(frame); // 成功/失败都由 PersistFrame 内部释放帧并写日志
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
}
