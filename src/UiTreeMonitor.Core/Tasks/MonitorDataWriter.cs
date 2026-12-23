// 监控数据增量落盘（项3 加固，20261222 拍板）：采样线程只做 lock+入队（微秒级，不碰磁盘——
// "保存不影响监控速度"的契约所在），专职后台写线程按 定时/定量 双条件刷盘：
//   低频档表现为"采一个存一个"（定时 1s 兜底），高频档自动成批（定量 64 条生效）——
//   用户不选档，程序按实际采样节奏自适应（淘汰候选：用户选档=为引擎细节做选择题；
//   采样线程直写=IO 占采样线程拖慢监控）。
// 中断安全：任务 失败/停止/完成 三条出口 FlushSync 强制余量落盘；进程级崩溃丢失上界 ≤ 定时阈值。
// 失败语义：刷盘失败（如 CSV 被 Excel 占用）该批退回缓冲按次重试 + ⚠ 记日志（节流不刷屏），
// 不判任务失败、不静默降级；收尾 FlushSync 超时后调用线程兜底直写一次，仍未落盘=内存留底仍在。
// ★ 报告不在此通道：HTML 只在任务结束时从内存留底生成（用户拍板"定时定量只针对数据，不包括报告"）。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Threading;

namespace UiTreeMonitor.Core.Tasks;

/// <summary>监控采样数据增量写线程（每个启用自动保存的任务回放一个，Run() 起始创建并启动）。</summary>
public sealed class MonitorDataWriter : IDisposable
{
    /// <summary>定量触发：缓冲满 N 条即刷（批大小上界信号，防高频档内存无界增长）。</summary>
    public const int FlushSize = 64;
    /// <summary>定时触发：距上次刷盘 ≥ 该毫秒数即刷（数据落盘可见延迟上界 = 中断丢失上界）。</summary>
    public const int FlushIntervalMs = 1000;
    private const int WakePollMs = 200;           // 无信号时的轮询间隔（兜底定时触发）
    private const int FailLogThrottleMs = 10_000; // 失败日志节流（文件被长期占用时不刷屏）

    private readonly object _gate = new();
    private readonly List<MonitorStepSample> _buffer = new();
    private readonly List<MonitorStepSample> _failed = new(); // 刷盘失败退回的批次（每次唤醒优先重试）
    private readonly string _path;
    private readonly int _valueColumns;
    private readonly AutoResetEvent _wake = new(false);
    private Thread? _thread;
    private volatile bool _stop;
    private long _lastFailLogMs = -FailLogThrottleMs;
    private bool _headerWritten; // 首批写成功才置位（表头与数据同批，失败不丢表头状态）

    /// <summary>CSV 目标路径（运行起始时刻命名，回放期间随时可打开查看已落盘数据）。</summary>
    public string Path => _path;

    /// <summary>尚未落盘的样本数（收尾报告/诊断用）。</summary>
    public int Pending { get { lock (_gate) return _buffer.Count + _failed.Count; } }

    /// <summary>valueColumns = 值列数（任务内各监控步提取规则数的最大值，建文件时定死——
    /// 追加写不可变列；后续批次列数不足补空、超出截断，避免追加写时列错位）。</summary>
    public MonitorDataWriter(string path, int valueColumns)
    {
        _path = path;
        _valueColumns = Math.Max(1, valueColumns);
        // 防御：目标目录不存在就建（AppendAllText 不建目录；生产路径由 NewCsvPath 建过，这里兜住直用场景）
        var dir = System.IO.Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
    }

    public void Start()
    {
        if (_thread is not null) return;
        _thread = new Thread(Loop) { IsBackground = true, Name = "RecTask:DataWriter" };
        _thread.Start();
    }

    /// <summary>采样线程调用：一次 lock + 列表追加，不碰磁盘；唤醒写线程，刷不刷由它按 定时/定量 判定。</summary>
    public void Enqueue(MonitorStepSample sample)
    {
        lock (_gate) _buffer.Add(sample);
        try { _wake.Set(); } catch (ObjectDisposedException) { /* Dispose 后迟到的入队（理论上不会有） */ }
    }

    private void Loop()
    {
        var lastFlush = Stopwatch.StartNew();
        while (!_stop)
        {
            try { _wake.WaitOne(WakePollMs); }
            catch (ObjectDisposedException) { break; /* Dispose 与轮询竞速：直接退出（余量由 FlushSync 收） */ }
            List<MonitorStepSample> batch;
            lock (_gate)
            {
                var due = _failed.Count > 0                        // 失败批次：每次唤醒都重试（≤200ms 一次）
                          || _buffer.Count >= FlushSize            // 定量
                          || (_buffer.Count > 0 && lastFlush.ElapsedMilliseconds >= FlushIntervalMs); // 定时
                if (!due) continue;
                batch = TakeAllLocked();
            }
            if (TryWrite(batch, requeueOnFail: true))
                lastFlush.Restart();
            // 失败时不重置计时：_failed 非空已保证下次唤醒必然重试
        }
    }

    /// <summary>收尾：停写线程后由调用线程把余量兜底直写（收尾路径不与 定时/定量 条件竞争）。
    /// 返回 true=全部落盘；false=仍有余量（⚠ 已记日志；内存留底仍在，报告通道不受影响）。
    /// 注：Join 带超时——写线程若卡在文件 IO 上超时退出等待，余量批（缓冲内）仍由本方法收，
    /// 写线程手中在途批可能晚于余量批落盘（时间戳列保序可辨，极端罕见：磁盘卡死级故障）。</summary>
    public bool FlushSync(int maxWaitMs = 3000)
    {
        if (_thread is not null)
        {
            _stop = true;
            try { _wake.Set(); } catch (ObjectDisposedException) { }
            _thread.Join(maxWaitMs);
            _thread = null;
        }
        List<MonitorStepSample> remain;
        lock (_gate) remain = TakeAllLocked();
        if (remain.Count == 0) return true;
        if (TryWrite(remain, requeueOnFail: false)) return true;
        lock (_gate) _failed.InsertRange(0, remain); // 兜底直写也失败：退回，Pending 反映真相
        return false;
    }

    public void Dispose()
    {
        if (_thread is not null)
        {
            _stop = true;
            try { _wake.Set(); } catch (ObjectDisposedException) { }
            try { _thread.Join(1000); } catch { }
            _thread = null;
        }
        _wake.Dispose();
    }

    private bool TryWrite(List<MonitorStepSample> batch, bool requeueOnFail)
    {
        try
        {
            var sb = new StringBuilder(96 * batch.Count + 64);
            if (!_headerWritten)
                sb.Append(MonitorDataExport.CsvHeaderLine(_valueColumns));
            foreach (var s in batch)
                sb.Append(MonitorDataExport.CsvLine(s, _valueColumns));
            // Encoding.UTF8（静态实例带 BOM）：仅目标文件为空/新建首写时落 BOM，Excel 照常识别
            var flush = System.Diagnostics.Stopwatch.StartNew();
            File.AppendAllText(_path, sb.ToString(), Encoding.UTF8);
            Uia.ProfileProbe.Add("落盘.CSV刷盘", flush.ElapsedMilliseconds); // 3号埋伏：停顿窗与定时刷盘时刻逐次吻合——此段尖峰即直证
            _headerWritten = true;
            return true;
        }
        catch (Exception ex)
        {
            if (requeueOnFail)
            {
                lock (_gate) _failed.InsertRange(0, batch);
                ThrottledFailLog(ex);
            }
            return false;
        }
    }

    private void ThrottledFailLog(Exception ex)
    {
        var now = Environment.TickCount64;
        if (now - Interlocked.Read(ref _lastFailLogMs) < FailLogThrottleMs) return;
        Interlocked.Exchange(ref _lastFailLogMs, now);
        AppLog.Write("TASK", $"⚠ 监控 CSV 刷盘失败（批次退回缓冲重试，不影响任务；如文件被 Excel 占用，关闭后自动补上）: {ex.Message}");
    }

    /// <summary>取走全部待写样本（失败批在前保序）。调用方必须已持 _gate。</summary>
    private List<MonitorStepSample> TakeAllLocked()
    {
        var batch = new List<MonitorStepSample>(_failed.Count + _buffer.Count);
        batch.AddRange(_failed);
        batch.AddRange(_buffer);
        _failed.Clear();
        _buffer.Clear();
        return batch;
    }
}
