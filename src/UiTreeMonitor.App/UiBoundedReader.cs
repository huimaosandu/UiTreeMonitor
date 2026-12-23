// UI 线程有界跨进程读值（2026-12-23 方案B，AppHangB1 事故修复）：
// 纪律=「UI 线程禁止无界跨进程调用」。跨进程 UIA 读值 / PrintWindow 试截在目标进程 UI 线程
// 不响应时会无限阻塞调用方——放在 UI 线程上就是整个应用挂起（实测 15:02 现场烧杯拾取后
// 编辑弹窗读值卡死主窗，AppHangB1 被系统关闭）。本助手把 live 读值包进后台线程+超时等待：
// · 正常（几十 ms）行为不变；目标迟钝时最多等 timeoutMs，然后拿不到就按失败收场（fail-closed 明示）；
// · 后台读抛异常=原样重抛（不吞错、不降级）；
// · 注意 Wait(timeout) 只是等结果，读值线程不受超时影响——卡住的 COM 调用仍卡在那个后台线程里
//   （线程泄漏，可接受：一次事故一次线程，比挂死 UI 好）。
using System;
using System.Runtime.ExceptionServices;
using System.Threading.Tasks;

namespace UiTreeMonitor.App;

public static class UiBoundedReader
{
    /// <summary>默认超时：健康读值几十 ms、塌方尖峰 ≤1.6s（2026-12-23 实测），2s 覆盖尖峰、卡死快速失败。</summary>
    public const int DefaultTimeoutMs = 2000;

    /// <summary>有界执行 live：ok=true 返回其结果；ok=false=超时（Value 为 default）。异常原样重抛。</summary>
    public static (T? Value, bool Ok) Read<T>(Func<T> live, int timeoutMs = DefaultTimeoutMs)
    {
        var task = Task.Run(live);
        if (!task.Wait(timeoutMs))
            return (default, false);
        try
        {
            return (task.Result, true);
        }
        catch (AggregateException ae) when (ae.InnerExceptions.Count == 1)
        {
            ExceptionDispatchInfo.Capture(ae.InnerExceptions[0]).Throw(); // 保持原栈语义，不吞错
            throw; // 不可达（Throw 必抛）
        }
    }
}
