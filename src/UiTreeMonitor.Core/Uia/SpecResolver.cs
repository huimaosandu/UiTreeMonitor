// spec 快速定位：直接用 raw UIA walker 遍历（不包装 A11yElement）
//
// ★ 为什么不用 UiaSession：它的 GetFirstChild / GetNextSibling 每返回一个节点都会
//   `new DesktopElement(..., setMembers: true)`，实测约 10ms/节点。Edge 的 Copilot 树 229 个节点
//   就要 2.3 秒——回放每一步之前都要做一次定位，这就是"播放很慢"的根因。
//   这里只读几个必要属性（每个约 0.1ms），229 节点约 150-250ms；命中后只把**那一个**元素
//   包装成 A11yElement（10ms），交给 PatternActionRunner 执行。
using System;
using System.Collections.Generic;
using Axe.Windows.Core.Bases;
using UiTreeMonitor.Core.Sampler;
using UIAutomationClient;

namespace UiTreeMonitor.Core.Uia;

/// <summary>spec 查询条件（由 "spec:v1|autoId=…|name=…|type=…|class=…|rect=…|rid=…" 解析而来）。</summary>
public sealed class SpecQuery
{
    public string AutomationId { get; init; } = "";
    public string Name { get; init; } = "";
    public string ControlType { get; init; } = "";
    public string ClassName { get; init; } = "";
    public string RuntimeId { get; init; } = "";
    public bool HasRect { get; init; }
    public int RectLeft { get; init; }
    public int RectTop { get; init; }
}

/// <summary>单元素评分结果（纯逻辑，可单测）。</summary>
public readonly record struct SpecScore(int Value, bool NameMismatch);

/// <summary>在一个窗口（hwnd）子树里按 spec 评分查找元素（RuntimeId 优先，命中即返回）。</summary>
public static class SpecResolver
{
    private const int Threshold = 40;   // 最低分：autoId(50) 或 type+name(40) 级别
    private const int MaxNodes = 3000;

    /// <summary>按 spec 条件给一个候选元素打分（纯逻辑，可单测）。
    /// ★ NameMismatch：spec 记录过 Name 且候选 Name 非空但不同 —— 该候选只能当"疑似目标"，
    ///   不再像 v1 那样 -10 轻惩罚后放行（type+class+rect 能凑过阈值就会点错）。</summary>
    public static SpecScore Score(SpecQuery q, string autoId, string name, string type, string cls, bool rectHit)
    {
        var score = 0;
        var nameMismatch = false;
        if (q.AutomationId.Length > 0 && autoId == q.AutomationId) score += 50;
        if (q.ControlType.Length > 0 && type == q.ControlType) score += 20;
        if (q.Name.Length > 0 && name == q.Name) score += 20;
        else if (q.Name.Length > 0 && name.Length > 0) { score -= 10; nameMismatch = true; } // 名字不同：候选而非命中
        if (q.ClassName.Length > 0 && cls == q.ClassName) score += 5;
        if (rectHit) score += 15;
        return new SpecScore(score, nameMismatch);
    }

    /// <summary>查找并包装成 A11yElement；找不到返回 null，detail 带 visited/score 供日志排查。</summary>
    public static A11yElement? Find(IntPtr hwnd, SpecQuery q, out string detail)
    {
        detail = "";
        if (hwnd == IntPtr.Zero) return null;

        IUIAutomation? uia;
        try { uia = (IUIAutomation)new CUIAutomation(); } catch { return null; }

        IUIAutomationTreeWalker? walker;
        try { walker = uia.ControlViewWalker; } catch { return null; }

        IUIAutomationElement? root;
        try { root = uia.ElementFromHandle(hwnd); } catch { return null; }
        if (root is null || walker is null) return null;

        var bestEl = (IUIAutomationElement?)null;
        var bestScore = 0;
        var bestRectHit = false;
        // Name 不符的"疑似目标"：只在没有任何正格命中时，把它写进 detail 供人工判读（绝不直接返回）
        var nearMissScore = 0;
        var nearMissName = "";
        var nearMissAutoId = "";
        var nearMissRectHit = false;
        var visited = 0;
        var stack = new Stack<IUIAutomationElement>();
        stack.Push(root);

        while (stack.Count > 0 && visited < MaxNodes)
        {
            var el = stack.Pop();
            visited++;
            try
            {
                // RuntimeId 优先：同一元素实例内唯一，不受 Name/AutomationId 变化影响
                if (q.RuntimeId.Length > 0)
                {
                    var ids = el.GetRuntimeId();
                    if (ids is { Length: > 0 } && string.Join(".", ids) == q.RuntimeId)
                    {
                        detail = $"hit by runtimeId (visited={visited})";
                        return Wrap(el);
                    }
                }

                string autoId = "", name = "", cls = "";
                int ct = 0;
                try { autoId = el.CurrentAutomationId ?? ""; } catch { /* 元素销毁 */ }
                try { name = el.CurrentName ?? ""; } catch { }
                try { cls = el.CurrentClassName ?? ""; } catch { }
                try { ct = (int)el.CurrentControlType; } catch { }

                var type = TreeSampler.ControlTypeName(ct);
                var rectHit = false;
                if (q.HasRect)
                {
                    try
                    {
                        var r = el.CurrentBoundingRectangle;
                        if (r.right > r.left && Math.Abs(r.left - q.RectLeft) <= 40 && Math.Abs(r.top - q.RectTop) <= 40)
                            rectHit = true;
                    }
                    catch { /* 矩形读不到 */ }
                }
                var sc = Score(q, autoId, name, type, cls, rectHit);

                if (sc.NameMismatch)
                {
                    if (sc.Value > nearMissScore)
                    {
                        nearMissScore = sc.Value;
                        nearMissName = name;
                        nearMissAutoId = autoId;
                        nearMissRectHit = rectHit;
                    }
                }
                else if (sc.Value > bestScore)
                {
                    bestScore = sc.Value;
                    bestEl = el;
                    bestRectHit = rectHit;
                }
                if (sc.Value >= 90 && !sc.NameMismatch) break; // 满分（autoId+type+name）提前结束
            }
            catch { /* 元素已销毁，跳过 */ }

            try
            {
                var child = walker.GetFirstChildElement(el);
                while (child is not null)
                {
                    stack.Push(child);
                    child = walker.GetNextSiblingElement(child);
                }
            }
            catch { /* 子树遍历失败 */ }
        }

        if (bestEl is not null && bestScore >= Threshold)
        {
            detail = $"hit score={bestScore}{(bestRectHit ? "+rect" : "")} (visited={visited})";
            return Wrap(bestEl);
        }
        if (nearMissScore >= Threshold)
        {
            // ★ 疑似目标但 Name 已变：宁可失败也不要猜（这是"评分可错命中"漏洞的封堵）
            detail = $"no match (疑似目标但 Name 已变: 期望'{q.Name}' 实际'{nearMissName}' autoId='{nearMissAutoId}' score={nearMissScore}，visited={visited})";
            return null;
        }
        detail = $"no match (visited={visited}, bestScore={bestScore})";
        return null;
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

    /// <summary>spec:v2 定位：从窗口根按 path 层序号下行，逐层比对 sig（PathIdentity.Verify）。
    /// verified/weak → 返回目标元素（weak 时 detail/verdict 带弱相符原因，由调用方如实记账）；
    /// drifted → 一个元素都不返回，detail 带逐层差异 + 同窗候选清单（按叶子 autoId 或 type+name 找，≤5 个）。</summary>
    public static A11yElement? FindByPathSig(IntPtr hwnd, int[] path, string[] sigLayers, SpecQuery leaf,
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

        // 按 path 逐层下行，沿途收集实际身份
        var actual = new List<LayerIdentity> { ReadLayer(root) };
        var cur = root;
        for (var i = 1; i < path.Length; i++)
        {
            IUIAutomationElement? next = null;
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
            if (next is null)
            {
                // 实际层数不够：走不到目标 → 视为漂移（前缀判定结果一并带出供判读）
                var shortVerdict = PathIdentity.Verify(sigLayers, actual);
                verdict = shortVerdict with { Kind = PathVerifyKind.Drifted, DriftedAt = i };
                detail = $"path 下行在第 {i} 层中断（期望第 {path[i]} 个子元素，实际没有这么多）；{Describe(shortVerdict, sigLayers, actual)}{CandidatesSuffix(walker, root, leaf)}";
                return null;
            }
            actual.Add(ReadLayer(next));
            cur = next;
        }

        verdict = PathIdentity.Verify(sigLayers, actual);
        switch (verdict.Kind)
        {
            case PathVerifyKind.Verified:
                detail = $"path+sig verified（{verdict.VerifiedLayers} 层，跳过 {verdict.SkippedLayers} 层）";
                return Wrap(cur);
            case PathVerifyKind.Weak:
                detail = $"path+sig weak：{Describe(verdict, sigLayers, actual)}";
                return Wrap(cur);
            default:
                detail = $"path+sig drifted：{Describe(verdict, sigLayers, actual)}{CandidatesSuffix(walker, root, leaf)}";
                return null;
        }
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

    /// <summary>全桌面按 AutomationId 精确找元素（跨进程重启、窗口移动都不受影响）。
    /// UIA 内部按 provider 分发查询，不逐节点 walk，比逐窗口遍历快得多。
    /// ★ App 项目不能 new CUIAutomation（EmbedInteropTypes 限制），所以这个能力必须放在 Core。
    /// ★ 回放跑在后台 MTA 线程，不能用 WPF 的 AutomationElement（它要求 STA）——这里走 raw COM。
    /// ★ v2 的进程校验不做在这里（EmbedInteropTypes 下 FindAll 不可用），由调用方按进程名
    ///   枚举顶层窗口逐个 Find（见 MainWindow.ResolveBySpec）——比全桌面搜索更准。</summary>
    public static A11yElement? FindGlobalByAutomationId(string autoId, out string detail)
    {
        detail = "";
        if (string.IsNullOrEmpty(autoId)) return null;
        IUIAutomation? uia;
        try { uia = (IUIAutomation)new CUIAutomation(); }
        catch (Exception ex) { detail = $"CUIAutomation init failed: {ex.GetType().Name}"; return null; }
        try
        {
            // 30011 = UIA_AutomationIdPropertyId（不能引用静态常量类 UIA_PropertyIds，只能写字面量）
            var cond = uia.CreatePropertyCondition(30011, autoId);
            var root = uia.GetRootElement();
            // 7 = Subtree（Element 1 | Children 2 | Descendants 4），与录制监听的 scope 一致
            var hit = root.FindFirst((TreeScope)7, cond);
            if (hit is null) { detail = $"global autoId '{autoId}' not found"; return null; }
            var wrapped = Wrap(hit);
            detail = wrapped is null ? $"global hit for '{autoId}' but wrap failed" : $"hit by global autoId '{autoId}'";
            return wrapped;
        }
        catch (Exception ex)
        {
            detail = $"global search {ex.GetType().Name}: {ex.Message}";
            return null;
        }
    }
}
