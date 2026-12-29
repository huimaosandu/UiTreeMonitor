// spec 定位：直接用 raw UIA walker 遍历（不包装 A11yElement）
//
// ★ 为什么不用 UiaSession：它的 GetFirstChild / GetNextSibling 每返回一个节点都会
//   `new DesktopElement(..., setMembers: true)`，实测约 10ms/节点。Edge 的 Copilot 树 229 个节点
//   就要 2.3 秒——回放每一步之前都要做一次定位，这就是"播放很慢"的根因。
//   这里只读几个必要属性（每个约 0.1ms），229 节点约 150-250ms；命中后只把**那一个**元素
//   包装成 A11yElement（10ms），交给 PatternActionRunner 执行。
//
// ★ 契约（2026-12-22 拍板：确定性唯一）：定位只有一条通道 FindByPathSig——path 逐层下行 +
//   sig 逐层 IdentityPassed 判定（**全部层一个规则**：ControlType+Name 或 AutomationId+Name
//   任一组合全等即放行，段录空=通配，"-" 整层跳过）。无 weak 放行、无重锚自愈、无叶子重搜、
//   无 rid 通道——序号/身份任一漂移即 drifted fail-closed（宁可重录不猜目标）。
//   ★ 窗口层唯一例外（2026-12-29 拍板方案A）：标题哈希失配降级为线索放行+记账
//   （WindowIdentityPassed）——录制动作本身会改窗口标题（浏览器打字/开标签页），标题当
//   第 0 层致命门则回放必死（20261229 日志三批实锤）；type/autoId 锚全不符仍 fail-closed。
//   v1 的属性评分（Score/Find）、全桌面 autoId 搜索（FindGlobalByAutomationId）、
//   rid 定位通道（FindByRuntimeId）与三态 weak 语义均已删除。
using System;
using System.Collections.Generic;
using System.Diagnostics;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core.Sampler;
using UIAutomationClient;

namespace UiTreeMonitor.Core.Uia;

/// <summary>spec 定位器（path+sig 确定性逐层校验；捕获补建 BuildPathSigByPid；读值兜底 ReadPatternWithRawFallback）。</summary>
public static class SpecResolver
{
    private const int MaxNodes = 3000;

    /// <summary>spec:v2 定位：从窗口根按 path 层序号下行，**全部层统一 IdentityPassed 判定**
    /// （ControlType+Name 或 AutomationId+Name 组合全等；2026-12-22 拍板：确定性唯一——
    /// 无 weak 放行、无重锚/重搜自愈，任一层不符即 drifted fail-closed）。
    /// 仅 verified → 命中；drifted → 一个元素都不返回，detail 带断点层号与录制 vs 现场身份。</summary>
    public static A11yElement? FindByPathSig(IntPtr hwnd, int[] path, string[] sigLayers,
        out PathVerdict verdict, out string detail)
    {
        var raw = FindRawByPathSig(hwnd, path, sigLayers, out verdict, out detail);
        return raw is null ? null : ProfileProbe.Measure("定位.元素包装", () => Wrap(raw));
    }

    /// <summary>定位 + rid 活性徽章（读路径定位缓存 B 方案，2026-12-23）：与 FindByPathSig
    /// 同一内核（FindRawByPathSig，校验语义一字不差），命中后除包装 A11yElement 外再发一枚
    /// 徽章——闭包持有 raw 元素与命中时 RuntimeId，供循环拍活查"还活着且还是那个实例"。
    /// rid 捕获时取不到（空/异常）→ 徽章为 null（HasBadge=false，调用方退回短缓存行为）。</summary>
    public static LocatedElement? FindLocatedByPathSig(IntPtr hwnd, int[] path, string[] sigLayers,
        out PathVerdict verdict, out string detail)
    {
        var raw = FindRawByPathSig(hwnd, path, sigLayers, out verdict, out detail);
        if (raw is null) return null;
        var elem = ProfileProbe.Measure("定位.元素包装", () => Wrap(raw));
        if (elem is null) return null;
        // raw 随条目进缓存：值/矩形每拍 LiveRead 活读（新鲜度契约——Axe 包装只是结构壳，数据必须 live）；
        // hwnd 同条目带走（截图宿主窗——path+sig 第 0 层验证过的窗，2026-12-24 拍板 pid 不进截图链路）
        return new LocatedElement(elem, LiveRidBadge(raw)).AttachRaw(raw).AttachHwnd(hwnd);
    }

    /// <summary>活性徽章工厂：闭包持有 raw 元素与命中时 rid；每调用一次做一次 GetRuntimeId 活查
    /// （RuntimeId 是 UIA 运行时发给元素实例的身份编号——活着且未变=就是当初那个元素，一次调用出结论）。
    /// 命中时已取不到 rid → 返回 null 徽章（该元素不可快校验，退回短缓存）。</summary>
    private static Func<string?>? LiveRidBadge(IUIAutomationElement raw)
    {
        string? expected;
        try { expected = raw.GetRuntimeId() is { Length: > 0 } ids ? string.Join(".", ids) : null; }
        catch { expected = null; }
        if (expected is null) return null;
        return () =>
        {
            if (raw.GetRuntimeId() is not { Length: > 0 } ids) return null;
            var rid = string.Join(".", ids);
            return rid == expected ? rid : null;
        };
    }

    /// <summary>path+sig 定位（raw 内核，2026-12-22 拍板：**确定性唯一，全部层一个规则**）——
    /// 含窗口层在内逐层判定：元素层走 IdentityPassed（ControlType+Name 或 AutomationId+Name 任一
    /// 组合全等即放行，段录空=通配，"-" 整层跳过）；窗口层（sig[0]）走 WindowIdentityPassed
    /// （2026-12-29 拍板方案A：标题失配降级为线索放行+记账，type/autoId 锚全不符才 drifted）。
    /// ★ 没有 weak 放行、没有重锚自愈、没有叶子重搜：确定性优先于容错——序号/身份任一漂移就拒绝
    /// 执行该步（宁可重录不猜目标）。包装由调用方决定：回放外壳（FindByPathSig）要 A11yElement，
    /// 读值兜底（ReadPatternWithRawFallback）要 raw 元素直读属性（Axe 包装会丢值）。</summary>
    internal static IUIAutomationElement? FindRawByPathSig(IntPtr hwnd, int[] path, string[] sigLayers,
        out PathVerdict verdict, out string detail)
    {
        verdict = PathVerdict.Empty;
        detail = "";
        if (hwnd == IntPtr.Zero || path.Length == 0 || path.Length != sigLayers.Length) return null;

        IUIAutomation? uia;
        try { uia = UiaGateway.CreateUia(); } catch { return null; } // 20261222 收口：全仓唯一工厂
        IUIAutomationTreeWalker? walker;
        try { walker = uia.ControlViewWalker; } catch { return null; }
        IUIAutomationElement? root;
        try { root = ProfileProbe.Measure("定位.取窗根", () => uia.ElementFromHandle(hwnd)); } catch { return null; }
        if (root is null || walker is null) return null;

        // 窗口层（path[0]）：枚举窗口只是拿句柄的机械动作，身份校验从这里开始把关——
        // 标题失配放行+记账（方案A），type/autoId 锚全不符 → 本窗否决，调用方试下一窗
        var layer0 = ReadLayer(root);
        var (winOk, winNote) = PathIdentity.WindowIdentityPassed(sigLayers[0], layer0);
        var actual = new List<LayerIdentity> { layer0 };
        if (!winOk)
        {
            var wl = layer0;
            verdict = PathVerdict.Empty with
            {
                Kind = PathVerifyKind.Drifted,
                DriftedAt = 0,
                Reasons = new[] { $"第 0 层（窗口）身份不符（期望 sig={sigLayers[0]}，实际 type={wl.Type} autoId='{wl.AutoId}' name='{wl.Name}'）" },
            };
            detail = $"path+sig drifted：{verdict.Reasons[0]}";
            return null;
        }

        // 2 号埋伏（2026-12-23）：树遍历（walker 下行）与身份读值（ReadLayer 三属性）分开计时——
        // 两者都是跨进程调用，但卡点不同：遍历慢=目标树结构响应慢，读值慢=目标属性提供方慢。
        var walkMs = 0L;
        var idMs = 0L;
        void FlushProbe()
        {
            ProfileProbe.Add("定位.树遍历", walkMs);
            ProfileProbe.Add("定位.身份读值", idMs);
        }

        var cur = root;
        for (var i = 1; i < path.Length; i++)
        {
            IUIAutomationElement? next = null;
            var walk = Stopwatch.StartNew();
            try
            {
                var idx = 0;
                var child = walker.GetFirstChildElement(cur);
                while (child is not null && idx <= path[i])
                {
                    if (idx == path[i]) { next = child; break; }
                    idx++;
                    child = walker.GetNextSiblingElement(child);
                }
            }
            catch { /* 子树枚举失败 */ }
            walkMs += walk.ElapsedMilliseconds;

            if (next is null)
            {
                // 序号失效（层被增删/移位）→ drifted，不重锚不猜测
                FlushProbe();
                verdict = PathVerdict.Empty with
                {
                    Kind = PathVerifyKind.Drifted,
                    DriftedAt = i,
                    Reasons = new[] { $"第 {i} 层序号失效（期望第 {path[i]} 个子元素，实际没有这么多；期望 sig={sigLayers[i]}）" },
                };
                detail = $"path+sig drifted：{verdict.Reasons[0]}";
                return null;
            }

            var idRead = Stopwatch.StartNew();
            var layer = ReadLayer(next);
            idMs += idRead.ElapsedMilliseconds;
            actual.Add(layer);
            if (!PathIdentity.IdentityPassed(sigLayers[i], layer))
            {
                FlushProbe();
                verdict = PathVerdict.Empty with
                {
                    Kind = PathVerifyKind.Drifted,
                    DriftedAt = i,
                    Reasons = new[] { $"第 {i} 层身份不符（期望 sig={sigLayers[i]}，实际 type={layer.Type} autoId='{layer.AutoId}' name='{layer.Name}'）" },
                };
                detail = $"path+sig drifted：{verdict.Reasons[0]}";
                return null;
            }
            cur = next;
        }

        var skipped = sigLayers.Count(s => s == "-");
        FlushProbe();
        // 窗口层标题失配的记账（方案A）：如实进 Reasons 与 detail——放行不掩盖"标题已变"这个事实
        verdict = new PathVerdict
        {
            Kind = PathVerifyKind.Verified,
            VerifiedLayers = actual.Count,
            SkippedLayers = skipped,
            Reasons = winNote is null ? Array.Empty<string>() : new[] { winNote },
        };
        detail = $"path+sig verified（{actual.Count} 层，跳过 {skipped} 层）" + (winNote is null ? "" : $"；记账：{winNote}");
        return cur;
    }

    // ==== path+sig 构建（捕获侧）与 raw 读值兜底（回放侧） ====
    // ★ 2026-12-21 拍板：定位唯一方案 = path+sig。烧杯捕获的逐层身份补建收拢到 Core（raw COM
    //   walker，与回放 FindByPathSig 同一实现层）；rid 只在捕获瞬间（内存态、元素还活着）当
    //   "找到捕获元素"的索引用——不写入 spec（2026-12-22 拍板：UiTreeMonitor 任务持久化、
    //   被测软件重启是常态，rid 落盘即死数据），读值兜底也不从 rid 取 hwnd（重启必失效）。

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint pid);
    [System.Runtime.InteropServices.DllImport("user32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, System.Text.StringBuilder text, int count);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);
    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);
    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    /// <summary>读窗口标题（失败/无标题返回空串）。</summary>
    private static string GetTitleText(IntPtr h)
    {
        var sb = new System.Text.StringBuilder(256);
        return GetWindowText(h, sb, 256) > 0 ? sb.ToString() : "";
    }

    /// <summary>烧杯捕获的逐层身份补建（2026-12-21 拍板：定位唯一方案=path+sig）：
    /// 在目标进程的可见顶层窗子树中按 rid 精确找到捕获元素，记录 窗口根→元素 的层序号与逐层身份。
    /// 旧 WPF 补建以 (0,0) 坐标取窗（MouseCaptureResult X/Y 恒 0，SelectAction 不暴露光标）必败，
    /// 且失败静默降级 rid-only——均已废：补建失败返回 null，调用方 fail-closed 不插步骤，
    /// 绝不产出 rid-only spec。rid 只在这一步当索引（捕获瞬间、内存态、元素实例还活着）——
    /// 烧杯点击暴露的唯一句柄就是它，不用它连"捕获的是哪个元素"都无从谈起；
    /// 补建出的 path+sig 才是落盘身份，rid 不写入 spec（重启即死数据，2026-12-22 拍板）。</summary>
    public static (IntPtr Hwnd, string Title, int[] Path, string[] Sig)? BuildPathSigByPid(uint pid, string rid)
    {
        if (pid == 0 || string.IsNullOrEmpty(rid)) return null;
        (IntPtr Hwnd, string Title, int[] Path, string[] Sig)? hit = null;
        EnumWindows((h, _) =>
        {
            try
            {
                if (!IsWindowVisible(h)) return true;
                GetWindowThreadProcessId(h, out var owner);
                if (owner != pid) return true;
                var title = GetTitleText(h);
                if (FindPathSigByRid(h, rid, out var path, out var sig))
                {
                    hit = (h, title, path, sig);
                    return false; // 找到即停（第一个命中窗）
                }
            }
            catch { /* 单窗失败继续枚举 */ }
            return true;
        }, IntPtr.Zero);
        return hit;
    }

    /// <summary>在某窗口 ControlView 子树深搜 rid 命中元素，记录 根→元素 子索引路径（根=0）与逐层身份。</summary>
    private static bool FindPathSigByRid(IntPtr hwnd, string rid, out int[] path, out string[] sig)
    {
        path = Array.Empty<int>();
        sig = Array.Empty<string>();
        try
        {
            var uia = UiaGateway.CreateUia(); // 20261222 收口：全仓唯一工厂
            var walker = uia.ControlViewWalker;
            var root = uia.ElementFromHandle(hwnd);
            if (root is null) return false;

            var stack = new Stack<(IUIAutomationElement El, List<int> P, List<LayerIdentity> L)>();
            stack.Push((root, new List<int> { 0 }, new List<LayerIdentity> { ReadLayer(root) }));
            var visited = 0;
            while (stack.Count > 0 && visited < MaxNodes)
            {
                var (el, p, l) = stack.Pop();
                visited++;
                try
                {
                    if (el.GetRuntimeId() is { Length: > 0 } ids && string.Join(".", ids) == rid)
                    {
                        path = p.ToArray();
                        sig = PathIdentity.EncodeSig(l).Split(',');
                        return true;
                    }
                }
                catch { /* 元素已销毁，跳过 */ }
                var idx = 0;
                try
                {
                    var child = walker.GetFirstChildElement(el);
                    while (child is not null)
                    {
                        var cl = new List<LayerIdentity>(l) { ReadLayer(child) };
                        stack.Push((child, new List<int>(p) { idx }, cl));
                        idx++;
                        child = walker.GetNextSiblingElement(child);
                    }
                }
                catch { /* 子树枚举失败 */ }
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>回放读值兜底（2026-12-21，"监控 value=" 空值根因）：Wrap 的 Axe Patterns 缓存对
    /// Qt 等元素丢 ValuePattern 值，而悬停采集链（raw UIA 直读）一直拿得到——本方法按 spec 的
    /// path+sig **重新定位**：枚举可见顶层窗（机械动作），sig[0] 认窗（ControlType+Name 或
    /// AutomationId+Name 组合，2026-12-22 拍板），path+sig 从 path[1] 逐层下行认亲到 raw 元素后
    /// 直读属性，与悬停链同源。★ 整条链路都是 path+sig，不消费 pid/rid/标题等任何辅助线索。
    /// 走不到/身份不符/属性不支持 → null（调用方显式失败"属性不可读"，绝不静默落空值）。</summary>
    public static string? ReadPatternWithRawFallback(A11yElement el, string spec, string property)
    {
        var axe = Uia.EffectProbe.ReadPatternValue(el, property);
        if (axe is not null) return axe;
        try
        {
            var f = SpecV2.Parse(spec);
            if (!f.HasPathSig || f.Sig is null || f.Path is null) return null;
            foreach (var h in CandidateWindowsBySpec(f))
            {
                var raw = FindRawByPathSig(h, f.Path, f.Sig, out _, out _);
                if (raw is null) continue;
                var (value, error) = ProfileProbe.Measure("定位.兜底读值", () => LiveElementReader.ReadLive(raw, property));
                if (error.Length == 0) return value;
            }
            return null;
        }
        catch { return null; }
    }

    /// <summary>读值兜底的候选窗（2026-12-22 拍板：窗口 = path[0]，身份 = sig[0]）：
    /// 枚举全部可见顶层窗（排除本工具自身）——这只是拿句柄的机械动作，不做任何按标题/进程的
    /// 筛选或排序；认窗由 FindRawByPathSig 的 sig[0] 校验统一把关（不符毫秒级否决，试下一窗）。
    /// pid/进程名/标题都不参与定位——身份只有 path+sig 整条链。</summary>
    private static List<IntPtr> CandidateWindowsBySpec(SpecFields f)
    {
        var selfPid = (uint)Environment.ProcessId;
        var all = new List<IntPtr>();
        EnumWindows((h, _) =>
        {
            if (!IsWindowVisible(h)) return true;
            GetWindowThreadProcessId(h, out var owner);
            if (owner == 0 || owner == selfPid) return true;
            all.Add(h);
            return true;
        }, IntPtr.Zero);
        return all;
    }

    /// <summary>UIA COM 实例（pixels 路线 sig[0] 认窗共用；初始化失败 null）。</summary>
    internal static IUIAutomation? CreateUia()
    {
        try { return UiaGateway.CreateUia(); } catch { return null; } // 20261222 收口：全仓唯一工厂
    }

    /// <summary>把命中的 raw 元素包装成 A11yElement（PatternActionRunner 需要它）。只包装命中的一个。</summary>
    private static A11yElement? Wrap(IUIAutomationElement el)
    {
        try { return new Axe.Windows.Desktop.UIAutomation.DesktopElement(el, keepElement: true, setMembers: true); }
        catch { return null; }
    }

    /// <summary>读窗口层身份（pixels 录制端 sig[0] 用）——UIA COM 封装在 Core 内不外泄
    /// （互操作类型嵌入于本程序集，App 工程不可见）；失败 null，调用方 fail-closed。
    /// 录的就是窗口层普通身份（标题哈希在 Name 槽）——回放端按方案A窗口层判据判定，
    /// 标题变了不拒跑，录端无需特判。</summary>
    public static LayerIdentity? ReadWindowIdentity(IntPtr hwnd)
    {
        var uia = CreateUia();
        if (uia is null) return null;
        try
        {
            var el = uia.ElementFromHandle(hwnd);
            return el is null ? null : ReadLayer(el);
        }
        catch { return null; }
    }

    /// <summary>读窗口元素一层身份（pixels sig[0] 运行端逐窗把关用；元素取不到/属性炸按全空层——
    /// 调用方用 WindowIdentityPassed 判定，此处不猜不兜底）。</summary>
    internal static LayerIdentity ReadWindowLayer(IUIAutomation uia, IntPtr hwnd)
    {
        try
        {
            var el = uia.ElementFromHandle(hwnd);
            return el is null ? new LayerIdentity("", "", "") : ReadLayer(el);
        }
        catch { return new LayerIdentity("", "", ""); }
    }

    /// <summary>读一层身份（type 短名 / autoId / name）；属性读不到按空串算（弱化该层校验，不炸遍历）。</summary>
    private static LayerIdentity ReadLayer(IUIAutomationElement el)
    {
        string autoId = "", name = "";
        int ct = 0;
        try { autoId = el.CurrentAutomationId ?? ""; } catch { }
        try { name = el.CurrentName ?? ""; } catch { }
        try { ct = (int)el.CurrentControlType; } catch { }
        return new LayerIdentity(TreeSampler.ControlTypeName(ct), autoId, name);
    }
}
