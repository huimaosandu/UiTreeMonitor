// spec 定位：直接用 raw UIA walker 遍历（不包装 A11yElement）
//
// ★ 为什么不用 UiaSession：它的 GetFirstChild / GetNextSibling 每返回一个节点都会
//   `new DesktopElement(..., setMembers: true)`，实测约 10ms/节点。Edge 的 Copilot 树 229 个节点
//   就要 2.3 秒——回放每一步之前都要做一次定位，这就是"播放很慢"的根因。
//   这里只读几个必要属性（每个约 0.1ms），229 节点约 150-250ms；命中后只把**那一个**元素
//   包装成 A11yElement（10ms），交给 PatternActionRunner 执行。
//
// ★ 契约（回放契约重构方案 §6.2；叶子契约 2026-12-21 拍板）：只有两条定位通道，全部精确判定，零模糊兜底——
//   1) FindByPathSig：spec:v2 的逐层 path+sig 身份校验（verified/weak/drifted 三态；中间层 weak 放行，
//      叶子层身份 = ControlType+Name，不符先重搜自愈、救不回 fail-closed——绝不拿同型的别人执行）。
//      ★ rid 定位通道已整体删除（2026-12-21 拍板）：rid 只是索引不是身份（hwnd 回收误指、重启即变），
//      FindByRuntimeId 与其唯一调用方（MainWindow 通道二）一并移除；旧 rid-only spec 显式失败提示重捕。
//   v1 的属性评分（Score/Find）与全桌面 autoId 搜索（FindGlobalByAutomationId）已删除——
//   "评分可错命中"正是"点错了也报✓"的来源。
using System;
using System.Collections.Generic;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core.Sampler;
using UIAutomationClient;

namespace UiTreeMonitor.Core.Uia;

/// <summary>spec:v2 漂移时同窗候选清单的叶子过滤条件（按 autoId 精确 或 type+name 全等找候选）。</summary>
public sealed class SpecQuery
{
    public string AutomationId { get; init; } = "";
    public string Name { get; init; } = "";
    public string ControlType { get; init; } = "";
}

/// <summary>spec 定位器（path+sig 逐层校验；捕获补建 BuildPathSigByPid；读值兜底 ReadPropertyRaw）。</summary>
public static class SpecResolver
{
    private const int MaxNodes = 3000;

    /// <summary>spec:v2 定位：从窗口根按 path 层序号下行，逐层比对 sig（PathIdentity.Verify）。
    /// verified/weak → 返回目标元素（weak 时 detail/verdict 带弱相符原因，由调用方如实记账）；
    /// drifted → 一个元素都不返回，detail 带逐层差异 + 同窗候选清单（按叶子 autoId 或 type+name 找，≤5 个）。
    /// ★ 逐层重锚（回放契约重构方案 §6.2）：目标软件重启后子层顺序可能微调（如 Qt 的 SystemMenuBar
    ///   收进/弹出 TitleBar），序号会整体移位——此时按**身份哈希精确重锚**（本层子元素中 sig 全等的那一个，
    ///   不是模糊评分），命中则以 weak 记账继续下行；找不到或命中多个 → 真漂移，fail-closed。
    /// ★ 叶子层身份契约（2026-12-21 拍板，对齐 uamcp fail-closed）：中间层 weak 放行不变；
    ///   **叶子层不再"属性弱相符放行"**——身份 = ControlType+Name（autoId 只是索引，PathIdentity.LeafIdentityPassed）。
    ///   type 对但 Name 变 = 目标已换人：先在已验证父容器子树内按 type+name 重搜自愈（唯一命中 → 重锚，
    ///   等效 uamcp rehomed；不用 rid——rid 只是索引）；0/多个命中 → fail-closed，detail 带录制 vs 现场身份。</summary>
    public static A11yElement? FindByPathSig(IntPtr hwnd, int[] path, string[] sigLayers, SpecQuery leaf,
        out PathVerdict verdict, out string detail)
    {
        var raw = FindRawByPathSig(hwnd, path, sigLayers, leaf, out verdict, out detail);
        return raw is null ? null : Wrap(raw);
    }

    /// <summary>path+sig 定位（raw 内核）：遍历/三态校验/重锚/叶子自愈全在这一个实现里，
    /// 包装由调用方决定——回放外壳（FindByPathSig）要 A11yElement 执行动作，
    /// 读值兜底（ReadPatternWithRawFallback）要 raw 元素直读属性（Axe 包装会丢值）。</summary>
    internal static IUIAutomationElement? FindRawByPathSig(IntPtr hwnd, int[] path, string[] sigLayers, SpecQuery leaf,
        out PathVerdict verdict, out string detail)
    {
        verdict = PathVerdict.Empty;
        detail = "";
        if (hwnd == IntPtr.Zero || path.Length == 0 || path.Length != sigLayers.Length) return null;

        IUIAutomation? uia;
        try { uia = (IUIAutomation)new CUIAutomation(); } catch { return null; }
        IUIAutomationTreeWalker? walker;
        try { walker = uia.ControlViewWalker; } catch { return null; }
        IUIAutomationElement? root;
        try { root = uia.ElementFromHandle(hwnd); } catch { return null; }
        if (root is null || walker is null) return null;

        // 按 path 逐层下行，沿途收集实际身份（parent 记已验证的叶子父容器——叶子重搜自愈的搜索范围）
        var actual = new List<LayerIdentity> { ReadLayer(root) };

        // ★ 窗口层（path[0]）也是 path+sig 链的一层（2026-12-22 拍板）：认窗不靠 list_windows+窗口名，
        //   靠 sig[0]（ControlType+Name 或 AutomationId+Name 任一组合全等即放行）。枚举窗口只是
        //   拿句柄的机械动作，身份校验在这里统一把关——不符 → 本窗否决，调用方试下一窗。
        if (!PathIdentity.WindowIdentityPassed(sigLayers[0], actual[0]))
        {
            var wl = actual[0];
            verdict = PathVerdict.Empty with
            {
                Kind = PathVerifyKind.Drifted,
                DriftedAt = 0,
                Reasons = new[] { $"窗口层 sig 不符（期望 sig={sigLayers[0]}，实际 type={wl.Type} autoId='{wl.AutoId}' name='{wl.Name}'）" },
            };
            detail = $"窗口不匹配：sig[0] 校验失败（{verdict.Reasons[0]}）";
            return null;
        }

        var resyncNotes = new List<string>();
        var cur = root;
        IUIAutomationElement? parent = null;
        for (var i = 1; i < path.Length; i++)
        {
            IUIAutomationElement? next = null;
            var nextIndex = path[i];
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

            // ★ 序号所指的子元素存在但身份不符（type 都不对，不是可弱化的属性差异）→ 先试身份重锚
            var indexHitTypeDiff = next is not null && sigLayers[i] != "-"
                && PathIdentity.CompareLayer(sigLayers[i], ReadLayer(next)) == LayerMatch.TypeDiff;
            if (next is not null && !indexHitTypeDiff)
            {
                parent = cur;
                actual.Add(ReadLayer(next));
                cur = next;
                continue;
            }

            // ★ 序号走不到（层被增删/移位）→ 逐层身份重锚：在本层**直接子元素**中找 sig 全等的那个。
            //   全等 = EncodeLayer 哈希完全一致（type/autoId/name 三段全对），不是评分近似；
            //   恰好一个 → 以 weak 记账继续；零个或多个 → 真漂移/身份歧义，fail-closed。
            IUIAutomationElement? reanchored = null;
            var reanchorIndex = -1;
            var matchCount = 0;
            if (sigLayers[i] != "-")
            {
                try
                {
                    var idx = 0;
                    var child = walker.GetFirstChildElement(cur);
                    while (child is not null)
                    {
                        if (PathIdentity.CompareLayer(sigLayers[i], ReadLayer(child)) == LayerMatch.Same)
                        {
                            matchCount++;
                            if (matchCount == 1) { reanchored = child; reanchorIndex = idx; }
                        }
                        idx++;
                        child = walker.GetNextSiblingElement(child);
                    }
                }
                catch { /* 子树枚举失败 */ }
            }
            if (reanchored is not null && matchCount == 1)
            {
                resyncNotes.Add($"第 {i} 层序号漂移（期望第 {path[i]} 个子元素，实际按身份重锚到第 {reanchorIndex} 个）");
                parent = cur;
                actual.Add(ReadLayer(reanchored));
                cur = reanchored;
                continue;
            }

            // 实际层数不够/身份对不上：走不到目标 → 漂移（前缀判定结果一并带出供判读）
            var shortVerdict = PathIdentity.Verify(sigLayers, actual);
            var resyncHint = matchCount > 1 ? $"；第 {i} 层身份重锚歧义（{matchCount} 个子元素 sig 全等，无法唯一定位）" : "";
            verdict = shortVerdict with { Kind = PathVerifyKind.Drifted, DriftedAt = i };
            detail = $"path 下行在第 {i} 层中断（期望第 {path[i]} 个子元素，实际没有这么多）{resyncHint}；{Describe(shortVerdict, sigLayers, actual)}{CandidatesSuffix(walker, root, leaf)}";
            return null;
        }

        // ★ 叶子层身份契约（2026-12-21 拍板）：叶子不再"属性弱相符放行"。
        //   AttrDiff（type 对、autoId/name 段哈希有差）时按明文身份判定：
        //   name 对 → 放行（autoId 只是索引，交给 Verify 记 weak 哈希账）；
        //   name 不对 → 目标已换人——先重搜自愈，救不回就 fail-closed，绝不拿同型的别人执行。
        var leafMatch = PathIdentity.CompareLayer(sigLayers[^1], actual[^1]);
        if (leafMatch == LayerMatch.AttrDiff
            && !PathIdentity.LeafIdentityPassed(leaf.Name, leaf.AutomationId, actual[^1]))
        {
            var rehomed = LeafRescue(walker, parent, leaf, out var rescueDetail);
            if (rehomed is not null)
            {
                verdict = new PathVerdict
                {
                    Kind = PathVerifyKind.Weak,
                    VerifiedLayers = actual.Count,
                    Reasons = new[] { rescueDetail },
                };
                detail = $"path+sig weak（叶子重锚自愈）：{rescueDetail}";
                return rehomed;
            }
            var leafFail = PathIdentity.Verify(sigLayers, actual) with
            {
                Kind = PathVerifyKind.Drifted,
                DriftedAt = sigLayers.Length - 1,
                Reasons = new[] { $"叶子身份不符（期望 name='{leaf.Name}' type={leaf.ControlType}，" +
                                  $"现场该位置 type={actual[^1].Type} autoId='{actual[^1].AutoId}' name='{actual[^1].Name}'）；{rescueDetail}" },
            };
            verdict = leafFail;
            detail = $"path+sig drifted：{leafFail.Reasons[0]}{CandidatesSuffix(walker, root, leaf)}";
            return null;
        }

        verdict = PathIdentity.Verify(sigLayers, actual);
        // ★ 发生过重锚 = 层序号已与录制时不同：verified 也降级为 weak（如实记账，绝不冒充全 verified）
        if (resyncNotes.Count > 0 && verdict.Kind == PathVerifyKind.Verified)
            verdict = verdict with { Kind = PathVerifyKind.Weak };
        var allReasons = verdict.Reasons.Concat(resyncNotes).ToList();
        verdict = verdict with { Reasons = allReasons };
        switch (verdict.Kind)
        {
            case PathVerifyKind.Verified:
                detail = $"path+sig verified（{verdict.VerifiedLayers} 层，跳过 {verdict.SkippedLayers} 层）";
                return cur;
            case PathVerifyKind.Weak:
                detail = $"path+sig weak：{Describe(verdict, sigLayers, actual)}";
                return cur;
            default:
                detail = $"path+sig drifted：{Describe(verdict, sigLayers, actual)}{CandidatesSuffix(walker, root, leaf)}";
                return null;
        }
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
            var uia = (IUIAutomation)new CUIAutomation();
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
            var leaf = new SpecQuery { AutomationId = f.AutomationId, Name = f.Name, ControlType = f.ControlType };
            foreach (var h in CandidateWindowsBySpec(f))
            {
                var raw = FindRawByPathSig(h, f.Path, f.Sig, leaf, out _, out _);
                if (raw is null) continue;
                var (value, error) = LiveElementReader.ReadLive(raw, property);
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

    /// <summary>叶子身份重搜自愈（2026-12-21 拍板，uamcp rehomed 同款语义）：叶子位置上的元素
    /// 身份已变（目标挪位/内容换人）时，在**已验证的父容器子树**内按 type+name（明文身份，非哈希）
    /// 重搜——唯一命中 → 重锚自愈；0 个（目标真没了，如录制按钮已被页面替换）或多个（身份歧义）
    /// → 不猜，返回 null 并把原因写进 detail。搜索上限 MaxNodes 防大子树拖垮回放。
    /// 不用 rid 兜底（2026-12-21 拍板：rid 只是索引，重启即变，不承担身份职责）。</summary>
    private static IUIAutomationElement? LeafRescue(IUIAutomationTreeWalker walker, IUIAutomationElement? parent,
        SpecQuery leaf, out string detail)
    {
        detail = "";
        if (parent is null) { detail = "叶子为窗口根自身，无父容器可重搜"; return null; }
        if (leaf.Name.Length == 0) { detail = "录制目标叶子无 Name（无明文身份可重搜）"; return null; }

        var matches = new List<string>();
        IUIAutomationElement? sole = null;
        var visited = 0;
        try
        {
            void Walk(IUIAutomationElement el, string pathSoFar)
            {
                if (visited >= MaxNodes) return;
                visited++;
                var l = ReadLayer(el);
                if (l.Type == leaf.ControlType && l.Name == leaf.Name)
                {
                    matches.Add($"path={pathSoFar} type={l.Type} name='{l.Name}'");
                    if (matches.Count == 1) sole = el;
                }
                if (visited >= MaxNodes || matches.Count > 1) return;
                var idx = 0;
                try
                {
                    var child = walker.GetFirstChildElement(el);
                    while (child is not null)
                    {
                        Walk(child, $"{pathSoFar}/{idx}");
                        idx++;
                        if (visited >= MaxNodes || matches.Count > 1) return;
                        child = walker.GetNextSiblingElement(child);
                    }
                }
                catch { /* 子树枚举失败 */ }
            }
            Walk(parent, "");
        }
        catch { /* 重搜失败不影响主结论 */ }

        switch (matches.Count)
        {
            case 1:
                detail = $"父容器子树内按 type+name 重搜唯一命中（{matches[0]}，visited={visited}）→ 重锚自愈";
                return sole;
            case 0:
                detail = $"父容器子树内按 type+name 重搜无命中（visited={visited}）——目标已不在该容器内";
                return null;
            default:
                detail = $"父容器子树内按 type+name 重搜命中 {matches.Count} 个，身份歧义不猜（{string.Join(" | ", matches)}，visited={visited}）";
                return null;
        }
    }

    /// <summary>把命中的 raw 元素包装成 A11yElement（PatternActionRunner 需要它）。只包装命中的一个。</summary>
    private static A11yElement? Wrap(IUIAutomationElement el)
    {
        try { return new Axe.Windows.Desktop.UIAutomation.DesktopElement(el, keepElement: true, setMembers: true); }
        catch { return null; }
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

    private static string Describe(PathVerdict v, string[] sigLayers, List<LayerIdentity> actual)
    {
        var head = v.Kind switch
        {
            PathVerifyKind.Weak => $"已验证 {v.VerifiedLayers} 层（跳过 {v.SkippedLayers} 层）",
            PathVerifyKind.Drifted => $"第 {v.DriftedAt} 层不符（期望 sig={sigLayers[v.DriftedAt]}，实际 type={actual[v.DriftedAt].Type} autoId='{actual[v.DriftedAt].AutoId}' name='{actual[v.DriftedAt].Name}'）",
            _ => "verified",
        };
        return v.Reasons.Count > 0 && v.Kind != PathVerifyKind.Drifted
            ? $"{head}；{string.Join("；", v.Reasons)}"
            : head;
    }

    /// <summary>漂移时的同窗候选清单（叶子 autoId 精确 或 type+name 全等，≤5 个），让失败一次就给出"该改到哪"。</summary>
    private static string CandidatesSuffix(IUIAutomationTreeWalker walker, IUIAutomationElement root, SpecQuery leaf)
    {
        var wantAutoId = leaf.AutomationId.Length > 0;
        var wantTypeName = leaf.ControlType.Length > 0 && leaf.Name.Length > 0;
        if (!wantAutoId && !wantTypeName) return "";

        var found = new List<string>();
        try
        {
            void Walk(IUIAutomationElement el, List<int> pathSoFar)
            {
                if (found.Count >= 5) return;
                var l = ReadLayer(el);
                var idMatch = wantAutoId && l.AutoId == leaf.AutomationId;
                var tnMatch = wantTypeName && l.Type == leaf.ControlType && l.Name == leaf.Name;
                if ((idMatch || tnMatch) && !ReferenceEquals(el, root))
                    found.Add($"path={string.Join("/", pathSoFar)} type={l.Type} autoId='{l.AutoId}' name='{l.Name}'");
                if (found.Count >= 5) return;
                var idx = 0;
                try
                {
                    var child = walker.GetFirstChildElement(el);
                    while (child is not null)
                    {
                        var childPath = new List<int>(pathSoFar) { idx++ };
                        Walk(child, childPath);
                        child = walker.GetNextSiblingElement(child);
                        if (found.Count >= 5) return;
                    }
                }
                catch { /* 子树枚举失败 */ }
            }
            Walk(root, new List<int> { 0 });
        }
        catch { /* 候选搜索失败不影响主结论 */ }
        return found.Count > 0 ? $"；同窗候选: [{string.Join(" | ", found)}]" : "";
    }
}
