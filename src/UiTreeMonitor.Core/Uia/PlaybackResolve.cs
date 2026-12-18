using System;

namespace UiTreeMonitor.Core.Uia;

/// <summary>回放元素解析的诊断通道（线程内传递，避免改 resolver 委托签名波及两个构造点）。
/// 解析线程上顺序执行：ResolveBySpec 写入 → RecordingTaskRunner 紧接着读取，ThreadStatic 保证并发任务互不串线。</summary>
public static class PlaybackResolve
{
    [ThreadStatic] private static string? _detail;

    /// <summary>最近一次解析的结论（weak 原因 / drifted 详情 / 候选清单；无附加信息为空串）。</summary>
    public static string Detail => _detail ?? "";

    public static void SetDetail(string detail) => _detail = detail;
}
