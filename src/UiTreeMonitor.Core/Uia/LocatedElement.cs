// 读路径定位结果（定位缓存 B 方案，2026-12-23）：包装元素 + rid 活性徽章 + raw 活读通道。
// 背景：读类步骤（监控/截图/触发器读值）循环里每拍全量定位（取窗根+树遍历+身份读值+包装）
// 实测 14~27ms/拍，且树遍历段偶发 50~200ms 尖峰。定位缓存让首拍全量、后续拍只验
// "缓存元素还活着且还是那个实例"（rid 活查 ~1ms），四段成本全免；周期全校验由
// 独立线程按梯度间隔兜位置漂移（LocateRefresh），采集节奏不受影响。
// ★ 新鲜度契约（2026-12-23 值冻结回归）：缓存的是"定位"（位置/身份），数据必须 live——
//   Axe 包装元素的属性/矩形是包装瞬间的快照，缓存续命后若继续读快照，值与截图矩形都会冻结
//   （实锤：145 样本唯一值 614.274）。凡带 raw 的条目一律 LiveRead/LiveRect 每拍活读；
//   无 raw（旧解析器/构造测试桩）才退回 Axe 快照路径。
using System;
using System.Collections.Generic;
using Axe.Windows.Core.Bases;
using UIAutomationClient;

namespace UiTreeMonitor.Core.Uia;

/// <summary>定位结果：A11yElement（结构/兜底用）+ 可选 rid 活性徽章（快校验用）+ 可选 raw 引用（活读用）。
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

    /// <summary>raw 引用（活读通道）。internal 注入——不进公共 ctor 签名，
    /// 免得 UIAutomationClient 互操作类型泄漏进不引用它的工程（测试工程 CS1748）。</summary>
    internal IUIAutomationElement? Raw { get; private set; }

    /// <summary>SpecResolver 专用：命中即挂 raw（链式，构造点一行完成）。</summary>
    internal LocatedElement AttachRaw(IUIAutomationElement? raw)
    {
        Raw = raw;
        return this;
    }

    /// <summary>捕获时是否拿到了 rid 徽章（false=无 rid 元素，快校验不可用）。</summary>
    public bool HasBadge => _liveRid is not null;

    /// <summary>定位命中的宿主顶层窗（FindLocatedByPathSig 的 hwnd——path+sig 第 0 层验证过的窗口，
    /// 2026-12-24 拍板：截图宿主窗只认它，pid 不进截图链路——被测进程重启换 pid 不影响已验证定位；
    /// 窗口大小检验由 CaptureWindowFrame 的 元素矩形⊂窗口矩形 判定承担）。
    /// 测试桩/不带 hwnd 的旧解析器为 Zero（调用方按宿主未确定 fail-closed）。</summary>
    public IntPtr HostHwnd { get; private set; }

    /// <summary>挂宿主窗句柄（链式，定位内核命中处一行完成）。</summary>
    internal LocatedElement AttachHwnd(IntPtr hwnd)
    {
        HostHwnd = hwnd;
        return this;
    }

    /// <summary>是否带 raw 引用（决定读值/截图矩形走活读还是 Axe 快照兜底）。</summary>
    public bool HasRaw => Raw is not null;

    /// <summary>活查徽章（每拍 1 次跨进程调用，~0.1–1ms）：元素活着且 RuntimeId 与命中时一致 → true；
    /// 元素已死（COM 异常）或 rid 取不到 → false。异常在此转 false——"死了"就是快校验的全部结论，
    /// 死因与漂移详情由随后的全量重定位日志交代。</summary>
    public bool BadgeAlive()
    {
        if (_liveRid is null) return false;
        try { return _liveRid() is not null; }
        catch { return false; }
    }

    /// <summary>活读监控属性（每拍跨进程直读 raw，值=此刻；LiveElementReader.ReadLive 同一内核）。
    /// 返回 null=本条目无 raw（调用方退回 Axe 快照路径）；非 null 时 Value/Error 按 ReadLive
    /// fail-closed 语义：读失败/不支持 → Value=null + Error 带原因，绝不落旧值冒充新数据。</summary>
    public (string? Value, string Error)? LiveRead(string property)
        => Raw is null ? null : LiveElementReader.ReadLive(Raw, property);

    /// <summary>活读包围矩形（同步截图用）：raw 在手时 CurrentBoundingRectangle 直读此刻位置；
    /// 无 raw 或读不到返回 null（调用方退回 Axe 快照矩形）。</summary>
    public (int Left, int Top, int Right, int Bottom)? LiveRect()
    {
        if (Raw is null) return null;
        var s = LiveElementReader.ReadRect(Raw);
        if (s is null) return null;
        var parts = s.Split(',');
        if (parts.Length != 4
            || !int.TryParse(parts[0], out var l) || !int.TryParse(parts[1], out var t)
            || !int.TryParse(parts[2], out var r) || !int.TryParse(parts[3], out var b))
            return null;
        return (l, t, r, b);
    }

    /// <summary>该属性是否走活读通道（LiveElementReader.ReadLive 支持集）。
    /// 集外属性（ControlType/ClassName/IsSelected 等 Axe 独占项）维持 Axe 路径不变——
    /// 这些是元素固有描述，快照不会"冻结出假值"。</summary>
    public static bool IsLiveSupported(string property) => LiveSupported.Contains(property);

    private static readonly HashSet<string> LiveSupported = new(StringComparer.Ordinal)
    {
        "Value", "ValuePattern.Value",
        "RangeValue", "RangeValuePattern.Value",
        "ToggleState", "TogglePattern.ToggleState",
        "Name", "IsEnabled", "ItemStatus", "HelpText",
    };
}
