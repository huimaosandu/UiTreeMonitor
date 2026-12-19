// spec 定位：直接用 raw UIA walker 遍历（不包装 A11yElement）
//
// ★ 为什么不用 UiaSession：它的 GetFirstChild / GetNextSibling 每返回一个节点都会
//   `new DesktopElement(..., setMembers: true)`，实测约 10ms/节点。Edge 的 Copilot 树 229 个节点
//   就要 2.3 秒——回放每一步之前都要做一次定位，这就是"播放很慢"的根因。
//   这里只读几个必要属性（每个约 0.1ms），229 节点约 150-250ms；命中后只把**那一个**元素
//   包装成 A11yElement（10ms），交给 PatternActionRunner 执行。
//
// ★ 契约（回放契约重构方案 §6.2）：只有两条定位通道，全部精确判定，零模糊兜底——
//   1) FindByPathSig：spec:v2 的逐层 path+sig 身份校验（verified/weak/drifted 三态）；
//   2) FindByRuntimeId：截图/触发器捕获 spec 的元素身份证精确匹配。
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

/// <summary>spec 定位器（path+sig 逐层校验 / RuntimeId 精确匹配）。</summary>
public static class SpecResolver
{
    private const int MaxNodes = 3000;

    /// <summary>rid 直锚加速的前置门槛（spec v3 阶段②，纯逻辑可单测）：
    /// path+sig 与 rid 齐备，且**叶子层 sig 可校验**（最后一层非 "-"）。叶子层不可校验时 rid 命中
    /// 无法验明正身（hwnd 回收误指铁律：rid 命中≠放行）→ 不走直锚，退回逐层三态判定。</summary>
    public static bool RidFastPathApplicable(bool hasPathSig, string rid, string[] sigLayers) =>
        hasPathSig && rid.Length > 0 && sigLayers is { Length: > 0 } && sigLayers[^1] != "-";

    /// <summary>spec:v2 定位：从窗口根按 path 层序号下行，逐层比对 sig（PathIdentity.Verify）。
    /// verified/weak → 返回目标元素（weak 时 detail/verdict 带弱相符原因，由调用方如实记账）；
    /// drifted → 一个元素都不返回，detail 带逐层差异 + 同窗候选清单（按叶子 autoId 或 type+name 找，≤5 个）。
    /// ★ 逐层重锚（回放契约重构方案 §6.2）：目标软件重启后子层顺序可能微调（如 Qt 的 SystemMenuBar
    ///   收进/弹出 TitleBar），序号会整体移位——此时按**身份哈希精确重锚**（本层子元素中 sig 全等的那一个，
    ///   不是模糊评分），命中则以 weak 记账继续下行；找不到或命中多个 → 真漂移，fail-closed。</summary>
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
        var resyncNotes = new List<string>();
        var cur = root;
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
                return Wrap(cur);
            case PathVerifyKind.Weak:
                detail = $"path+sig weak：{Describe(verdict, sigLayers, actual)}";
                return Wrap(cur);
            default:
                detail = $"path+sig drifted：{Describe(verdict, sigLayers, actual)}{CandidatesSuffix(walker, root, leaf)}";
                return null;
        }
    }

    /// <summary>RuntimeId 精确定位：在窗口子树 raw walk 逐节点比对元素身份证（"a.b.c"）。
    /// 服务截图/触发器捕获 spec（无逐层 path/sig，但捕获时刻存下了 rid）——命中即命中，
    /// 不命中即不命中，无任何模糊评分。detail 带 visited 供日志排查。
    /// ★ leafSigLayers 非空 = spec v3 阶段②的 rid 直锚模式（structure 步骤的加速锚）：
    ///   命中后**仍须过叶子层 sig 校验**（防 hwnd 回收误指——旧进程退出后 OS 可把同一 hwnd 值
    ///   发给新进程，旧 rid 会命中另一个控件）。叶子 sig 全等才放行（verdict=Verified）；
    ///   不等 → 返回 null（调用方退回逐层 path+sig 三态判定），绝不凭 rid 单独放行。</summary>
    public static A11yElement? FindByRuntimeId(IntPtr hwnd, string rid, out string detail, string[]? leafSigLayers = null)
    {
        detail = "";
        if (hwnd == IntPtr.Zero || rid.Length == 0) return null;

        IUIAutomation? uia;
        try { uia = (IUIAutomation)new CUIAutomation(); } catch { return null; }
        IUIAutomationTreeWalker? walker;
        try { walker = uia.ControlViewWalker; } catch { return null; }
        IUIAutomationElement? root;
        try { root = uia.ElementFromHandle(hwnd); } catch { return null; }
        if (root is null || walker is null) return null;

        var visited = 0;
        var stack = new Stack<IUIAutomationElement>();
        stack.Push(root);
        while (stack.Count > 0 && visited < MaxNodes)
        {
            var el = stack.Pop();
            visited++;
            try
            {
                var ids = el.GetRuntimeId();
                if (ids is { Length: > 0 } && string.Join(".", ids) == rid)
                {
                    // ★ rid 直锚模式（leafSigLayers 非空）：命中≠放行——叶子层 sig 校验拦 hwnd 回收误指
                    if (leafSigLayers is { Length: > 0 })
                    {
                        var actual = ReadLayer(el);
                        var leafMatch = PathIdentity.CompareLayer(leafSigLayers[^1], actual);
                        if (leafMatch != LayerMatch.Same)
                        {
                            detail = $"rid 命中但叶子 sig 不符（期望 {leafSigLayers[^1]}，实际 type={actual.Type} " +
                                     $"autoId='{actual.AutoId}' name='{actual.Name}'，match={leafMatch}，visited={visited}）→ 拒绝直锚，退回逐层判定";
                            return null;
                        }
                        detail = $"rid 直锚 + 叶子 sig 校验通过（加速锚 verified，visited={visited}）";
                    }
                    else
                    {
                        detail = $"hit by runtimeId (visited={visited})";
                    }
                    return Wrap(el);
                }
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
        detail = $"no match by runtimeId (visited={visited})";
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
