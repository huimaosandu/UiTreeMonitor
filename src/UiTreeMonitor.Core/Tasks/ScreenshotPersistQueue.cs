// 同步截图的异步落盘队列（捕获内联、落盘后台）：监控节拍只承担像素捕获（PrintWindow+裁剪，
// 零相位差契约段），验黑+PNG 编码+写盘移出监控线程——落盘从未被要求同步完成，不该占节拍。
// 任务终态（完成/停止/出错/Dispose）必须 Flush 排空：最后一张图先于终态日志落盘。
using System;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using UiTreeMonitor.Core.Uia;

namespace UiTreeMonitor.Core.Tasks;

/// <summary>单消费者落盘队列。Enqueue 由监控线程调用（帧已在监控线程内联取好）；
/// Flush 由任务终态路径调用（停止入队并等 worker 排空，超时兜底）；日志走调用方委托（AppLog 线程安全）。
/// 仅同步截图槽使用；插入截图/回放截图步骤走同步 CaptureWindow 原路径，不经此队列。</summary>
public sealed class ScreenshotPersistQueue : IDisposable
{
    private readonly BlockingCollection<(ScreenCapture.CaptureFrame Frame, long Beat)> _queue = new();
    private readonly Task _worker;
    private readonly Action<string> _log;
    private int _completed; // 0=接受入队，1=已 CompleteAdding（Flush 幂等保护）

    public ScreenshotPersistQueue(Action<string> log)
    {
        _log = log;
        _worker = Task.Run(() =>
        {
            foreach (var (frame, beat) in _queue.GetConsumingEnumerable())
            {
                var (ok, file) = ScreenCapture.PersistFrame(frame);
                try { _log(ok ? $"同步截图 OK（第 {beat} 拍）→ {file}" : $"同步截图失败（第 {beat} 拍）: {file}"); }
                catch (Exception ex) { AppLog.Write("SHOT", $"截图落盘日志失败: {ex.Message}"); }
            }
        });
    }

    public void Enqueue(ScreenCapture.CaptureFrame frame, long beat) => _queue.TryAdd((frame, beat));

    /// <summary>停止入队并等待排空（worker 逐帧落盘）；重复调用安全。</summary>
    public void Flush(int timeoutMs = 5000)
    {
        if (Interlocked.Exchange(ref _completed, 1) == 0)
            _queue.CompleteAdding();
        if (_worker.Wait(timeoutMs)) return;
        AppLog.Write("SHOT", "截图落盘队列排空超时（有截图可能未写完）");
    }

    public void Dispose()
    {
        Flush(2000);
        _queue.Dispose();
    }
}
