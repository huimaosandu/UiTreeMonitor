// E5 埋点探针（2026-12-23 拍距塌方实验，一次性脚手架——实验定案后整体移除）：
// 分段计时聚合。样本全量留内存（10s×20fps≈200 样本/段，开销可忽略）；
// 尖峰(≥SpikeMs)即时记一行（带线程号——判读"哪个线程卡住"）；任务终态 Summary 出各段 count/avg/p95/max。
// 判读表（实验设计）：PrintWindow 尖峰+定位快 → 目标离屏渲染阻塞（方案C 换 DXGI/WGC）；
// PrintWindow 快+定位尖峰 → 目标 UIA 提供方排队（方案C 或 UIA CacheRequest）；
// 两段都快但单轮工作仍塌 → 我方进程 GC/调度（查帧对象池/服务器 GC）。
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace UiTreeMonitor.Core.Uia;

public static class ProfileProbe
{
    /// <summary>尖峰阈值：超过即即时记一行（塌方段是 300-1500ms，50ms 阈值足够分辨且 20fps 健康轮不触发）。</summary>
    public const int SpikeMs = 50;
    // 亚毫秒段位（2026-12-24 10ms 档拆解）：样本存 double ms——旧 long 整毫秒会把 0.x ms 段全吞成 0
    private sealed class Seg { public readonly object Gate = new(); public readonly List<double> Samples = new(); }
    private static readonly ConcurrentDictionary<string, Seg> Segs = new();

    // ── 按拍捕获（2026-12-24 尖峰解剖）：AddMs 在武装线程上的每次记账顺带留一行明细，
    //    周期尖峰行据此附上"慢拍的段级账"——此前只有全程汇总，12-35ms 阵发尖峰全在 SpikeMs 盲区。
    [ThreadStatic] private static List<string>? _tlCapture;
    private const int CaptureCap = 48; // 单拍段数上限（防异常路径刷爆内存）

    /// <summary>武装当前线程的按拍捕获（循环轮首调用；只影响本线程）。</summary>
    public static void CaptureStart() => _tlCapture = new List<string>(16);

    /// <summary>收拍并出明细文案（"段=值"逗号串；未武装/无样本返回 null）。取走即清空。</summary>
    public static string? CaptureStopAndDump()
    {
        var l = _tlCapture;
        _tlCapture = null;
        return l is null || l.Count == 0 ? null : string.Join(", ", l);
    }

    /// <summary>包一层计时：action 执行毫秒数计入 name 段（原样返回结果，异常也记账）。</summary>
    public static T Measure<T>(string name, Func<T> action)
    {
        var sw = Stopwatch.StartNew();
        try { return action(); }
        finally { AddMs(name, sw.Elapsed.TotalMilliseconds); }
    }

    /// <summary>无返回值版：void 方法体也走段计时（卡点③埋点 2026-12-24 新增——此前 void 调用点只能手工 Stopwatch）。</summary>
    public static void Measure(string name, Action action)
    {
        var sw = Stopwatch.StartNew();
        try { action(); }
        finally { AddMs(name, sw.Elapsed.TotalMilliseconds); }
    }

    /// <summary>手工记账（call site 已有 Stopwatch 或需要包多语句时用）。整毫秒入参，兼容旧调用点。</summary>
    public static void Add(string name, long ms) => AddMs(name, ms);

    /// <summary>手工记账（亚毫秒精度：Stopwatch.Elapsed.TotalMilliseconds 直入）。</summary>
    public static void AddMs(string name, double ms)
    {
        var seg = Segs.GetOrAdd(name, _ => new Seg());
        lock (seg.Gate) seg.Samples.Add(ms);
        var cap = _tlCapture;
        if (cap is not null && cap.Count < CaptureCap) cap.Add($"{name}={ms:F1}");
        if (ms >= SpikeMs)
            AppLog.Write("TASK", $"埋点尖峰: {name} = {ms:F0}ms（线程 {Environment.CurrentManagedThreadId}）");
    }

    /// <summary>任务终态汇总：各段 count/avg/p95/max/尖峰数（avg 两位小数分辨亚毫秒段）。无样本返回空串。</summary>
    public static string Summary()
    {
        var lines = new List<string>();
        foreach (var kv in Segs.OrderBy(k => k.Key))
        {
            List<double> s;
            lock (kv.Value.Gate) s = new List<double>(kv.Value.Samples);
            if (s.Count == 0) continue;
            s.Sort();
            var n = s.Count;
            var p95 = s[Math.Min(n - 1, (int)(0.95 * n))];
            var spikes = s.Count(v => v >= SpikeMs);
            lines.Add($"{kv.Key}: n={n} avg={s.Average():F2}ms p95={p95:F1}ms max={s[n - 1]:F1}ms 尖峰{spikes}");
        }
        return string.Join(" | ", lines);
    }

    /// <summary>实验样本清零（同进程连跑多个任务时隔离）。</summary>
    public static void Reset()
    {
        foreach (var kv in Segs)
            lock (kv.Value.Gate) kv.Value.Samples.Clear();
    }
}
