// 读路径定位结果（定位缓存 B 方案，2026-12-23）：包装元素 + rid 活性徽章。
// 背景：读类步骤（监控/截图/触发器读值）循环里每拍全量定位（取窗根+树遍历+身份读值+包装）
// 实测 14~27ms/拍，且树遍历段偶发 50~200ms 尖峰。定位缓存让首拍全量、后续拍只验
// "缓存元素还活着且还是那个实例"（rid 活查 ~1ms），四段成本全免；周期全校验由
// 独立线程按梯度间隔兜位置漂移（LocateRefresh），采集节奏不受影响。
using System;
using Axe.Windows.Core.Bases;

namespace UiTreeMonitor.Core.Uia;

/// <summary>定位结果：A11yElement（读值/截图用）+ 可选 rid 活性徽章（快校验用）。
/// HasBadge=false（元素拿不到 rid，或走了不带徽章的旧解析器）→ 快校验禁用，
/// 调用方退回原 150ms TTL 短缓存行为（fail-closed 不降级，只是不提速）。</summary>
public sealed class LocatedElement
{
    private readonly Func<string?>? _liveRid;

    /// <summary>已包装的目标元素（与 FindByPathSig 返回的同一产物）。</summary>
    public A11yElement Elem { get; }

    public LocatedElement(A11yElement elem, Func<string?>? liveRid)
    {
        Elem = elem;
        _liveRid = liveRid;
    }

    /// <summary>捕获时是否拿到了 rid 徽章（false=无 rid 元素，快校验不可用）。</summary>
    public bool HasBadge => _liveRid is not null;

    /// <summary>活查徽章（每拍 1 次跨进程调用，~0.1–1ms）：元素活着且 RuntimeId 与命中时一致 → true；
    /// 元素已死（COM 异常）或 rid 取不到 → false。异常在此转 false——"死了"就是快校验的全部结论，
    /// 死因与漂移详情由随后的全量重定位日志交代。</summary>
    public bool BadgeAlive()
    {
        if (_liveRid is null) return false;
        try { return _liveRid() is not null; }
        catch { return false; }
    }
}
